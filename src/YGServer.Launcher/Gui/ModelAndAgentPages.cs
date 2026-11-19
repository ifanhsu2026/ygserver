using System.Drawing;
using System.Text.Json.Nodes;
using System.Windows.Forms;

namespace YGServer.Launcher.Gui;

/// <summary>页 3：模型池管理（完整对齐 Web AdminModels.vue，含 openai / opencode / opencodego、拉取列表、连通性测试）。</summary>
public sealed class ModelsAdminPage : IAdminPage
{
    private const string OpenCodeGoUrl = "https://opencode.ai/inference/go/openai/v1";

    private readonly LauncherOps _ops;
    private readonly AdminApiClient _api;
    private readonly MainForm _shell;
    private readonly Panel _root;
    private readonly DataGridView _grid;
    private List<JsonNode> _items = new();

    public Control View => _root;

    public ModelsAdminPage(LauncherOps ops, AdminApiClient api, MainForm shell)
    {
        _ops = ops;
        _api = api;
        _shell = shell;

        _root = new Panel { Dock = DockStyle.Fill, BackColor = UiKit.PageBg };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true, Margin = new Padding(0, 0, 0, 6) };
        bar.Controls.Add(UiKit.PageTitle("模型池管理"));
        var btnAdd = UiKit.PrimaryBtn("+ 新增模型", 112);
        var btnEdit = UiKit.Btn("编辑模型", minWidth: 96);
        var btnTest = UiKit.Btn("连通性测试", minWidth: 108);
        var btnToggle = UiKit.Btn("启用 / 停用", minWidth: 104);
        var btnDel = UiKit.DangerBtn("删除", 80);
        var btnRefresh = UiKit.Btn("刷新", minWidth: 76);

        btnAdd.Click += async (_, _) => await OpenEditorAsync(null);
        btnEdit.Click += async (_, _) => { if (SelectedModel() is { } m) await OpenEditorAsync(m); };
        btnTest.Click += async (_, _) => { if (SelectedModel() is { } m) await TestModelAsync(m); };
        btnToggle.Click += async (_, _) => { if (SelectedModel() is { } m) await ToggleModelAsync(m); };
        btnDel.Click += async (_, _) => { if (SelectedModel() is { } m) await DeleteModelAsync(m); };
        btnRefresh.Click += async (_, _) => await RefreshPageAsync();

        bar.Controls.AddRange(new Control[] { btnAdd, btnEdit, btnTest, btnToggle, btnDel, btnRefresh });
        layout.Controls.Add(bar, 0, 0);
        layout.Controls.Add(UiKit.MutedLabel("管理全局大模型接入配置与密钥（密钥采用系统加密存储，只写不回显明文；双击行可快速编辑）。"), 0, 1);

        var card = UiKit.Card(new Padding(1));
        card.Dock = DockStyle.Fill;
        _grid = UiKit.Grid(
            ("名称", "Name", 18),
            ("协议", "Protocol", 11),
            ("模型 ID", "Model", 18),
            ("端点地址", "BaseUrl", 24),
            ("密钥", "KeyMask", 11),
            ("能力与窗口", "Caps", 14),
            ("状态", "Status", 9));
        _grid.CellDoubleClick += async (_, e) => { if (e.RowIndex >= 0 && SelectedModel() is { } m) await OpenEditorAsync(m); };
        card.Controls.Add(_grid);
        layout.Controls.Add(card, 0, 2);

        _root.Controls.Add(layout);
    }

    private JsonNode? SelectedModel()
    {
        if (_grid.CurrentRow?.DataBoundItem is ModelRow r && r.Raw != null) return r.Raw;
        return null;
    }

    public async Task RefreshPageAsync()
    {
        if (_shell.LastStatus is { Healthy: false })
        {
            _grid.DataSource = new List<ModelRow>();
            _shell.Notify("服务当前未运行，点击顶部“▶ 一键启动服务”即可加载并管理模型池");
            return;
        }
        try
        {
            var arr = await _api.GetAsync("/admin/models") as JsonArray;
            _items = arr?.Where(x => x != null).Select(x => x!).ToList() ?? new();
            _grid.DataSource = _items.Select(m =>
            {
                var caps = new List<string> { $"{UiKit.I(m, "contextWindow", 128000) / 1000}K" };
                if (UiKit.B(m, "supportsTools")) caps.Add("工具");
                if (UiKit.B(m, "supportsReasoning")) caps.Add("推理");
                if (UiKit.B(m, "supportsVision")) caps.Add("视觉");
                var name = UiKit.S(m, "name") + (UiKit.B(m, "isDefault") ? " [默认]" : "");
                return new ModelRow(
                    name,
                    UiKit.S(m, "protocol"),
                    UiKit.S(m, "model"),
                    UiKit.S(m, "baseUrl"),
                    UiKit.B(m, "hasKey") ? UiKit.S(m, "apiKeyMask", "****") : "（无）",
                    string.Join(" · ", caps),
                    UiKit.B(m, "enabled", true) ? "启用" : "停用",
                    m);
            }).ToList();
        }
        catch (Exception ex) { _shell.Notify(ex.Message, true); }
    }

    private async Task OpenEditorAsync(JsonNode? editing)
    {
        if (!await _shell.EnsureServiceRunningWithPromptAsync()) return;

        using var dlg = UiKit.DialogShell(editing == null ? "新增大模型" : $"编辑模型：{UiKit.S(editing, "name")}", 680, 580);
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(18), ColumnCount = 1, RowCount = 2 };
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var formScroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        var form = new FlowLayoutPanel { Dock = DockStyle.Top, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true };

        var row1 = new FlowLayoutPanel { AutoSize = true };
        var txtName = UiKit.Input(UiKit.S(editing, "name"), 360);
        var cboProto = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Font = UiKit.FontRegular, Width = 200 };
        cboProto.Items.AddRange(new object[] { "openai", "opencode", "opencodego" });
        cboProto.SelectedItem = UiKit.S(editing, "protocol", "openai");
        row1.Controls.Add(UiKit.LabeledField("显示名称 *", txtName, 380));
        row1.Controls.Add(UiKit.LabeledField("接口协议", cboProto, 210));
        form.Controls.Add(row1);

        var txtBaseUrl = UiKit.Input(UiKit.S(editing, "baseUrl"), 590);
        cboProto.SelectedIndexChanged += (_, _) =>
        {
            if (cboProto.SelectedItem?.ToString() == "opencodego" && string.IsNullOrWhiteSpace(txtBaseUrl.Text))
                txtBaseUrl.Text = OpenCodeGoUrl;
        };
        form.Controls.Add(UiKit.LabeledField("Base URL（如 https://api.example.com/v1）*", txtBaseUrl, 604));

        var txtApiKey = UiKit.Input("", 590, password: true);
        form.Controls.Add(UiKit.LabeledField(editing == null ? "API Key" : $"API Key（留空保持不变，当前：{UiKit.S(editing, "apiKeyMask", "无")}）", txtApiKey, 604));

        var rowModel = new FlowLayoutPanel { AutoSize = true };
        var cboModelId = new ComboBox { Text = UiKit.S(editing, "model"), Font = UiKit.FontRegular, Width = 420 };
        var btnFetch = UiKit.Btn("获取上游模型列表", minWidth: 150);
        btnFetch.Margin = new Padding(0, 20, 0, 0);
        btnFetch.Click += async (_, _) =>
        {
            btnFetch.Enabled = false;
            try
            {
                var list = await _api.PostAsync("/admin/models/fetch-list", new
                {
                    baseUrl = txtBaseUrl.Text.Trim(),
                    apiKey = string.IsNullOrWhiteSpace(txtApiKey.Text) ? null : txtApiKey.Text.Trim(),
                    modelId = editing != null ? UiKit.S(editing, "id") : null,
                    protocol = cboProto.SelectedItem?.ToString() ?? "openai",
                }) as JsonArray;
                cboModelId.Items.Clear();
                if (list != null)
                {
                    foreach (var x in list) if (x != null) cboModelId.Items.Add(x.ToString());
                    if (cboModelId.Items.Count > 0 && string.IsNullOrWhiteSpace(cboModelId.Text))
                        cboModelId.SelectedIndex = 0;
                    cboModelId.DroppedDown = cboModelId.Items.Count > 0;
                }
            }
            catch (Exception ex) { MessageBox.Show(dlg, ex.Message, "获取列表失败", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            finally { btnFetch.Enabled = true; }
        };
        rowModel.Controls.Add(UiKit.LabeledField("模型 ID *", cboModelId, 434));
        rowModel.Controls.Add(btnFetch);
        form.Controls.Add(rowModel);

        var rowNums = new FlowLayoutPanel { AutoSize = true };
        var numCtx = new NumericUpDown { Minimum = 4000, Maximum = 4000000, Increment = 4096, Value = Math.Clamp(UiKit.I(editing, "contextWindow", 128000), 4000, 4000000) };
        var numOut = new NumericUpDown { Minimum = 256, Maximum = 200000, Increment = 1024, Value = Math.Clamp(UiKit.I(editing, "maxOutput", 8192), 256, 200000) };
        var numConc = new NumericUpDown { Minimum = 1, Maximum = 64, Value = Math.Clamp(UiKit.I(editing, "concurrency", 4), 1, 64) };
        var numTimeout = new NumericUpDown { Minimum = 10, Maximum = 3600, Value = Math.Clamp(UiKit.I(editing, "timeoutSec", 300), 10, 3600) };
        rowNums.Controls.Add(UiKit.LabeledField("上下文窗口", numCtx, 140));
        rowNums.Controls.Add(UiKit.LabeledField("最大输出", numOut, 140));
        rowNums.Controls.Add(UiKit.LabeledField("并发上限", numConc, 130));
        rowNums.Controls.Add(UiKit.LabeledField("超时(秒)", numTimeout, 136));
        form.Controls.Add(rowNums);

        var rowFlags = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Margin = new Padding(0, 4, 0, 8) };
        var chkTools = new CheckBox { Text = "支持工具调用", Checked = UiKit.B(editing, "supportsTools", true), AutoSize = true, Margin = new Padding(0, 0, 14, 4) };
        var chkReason = new CheckBox { Text = "支持推理档位", Checked = UiKit.B(editing, "supportsReasoning", false), AutoSize = true, Margin = new Padding(0, 0, 14, 4) };
        var chkVision = new CheckBox { Text = "支持多模态视觉", Checked = UiKit.B(editing, "supportsVision", false), AutoSize = true, Margin = new Padding(0, 0, 14, 4) };
        var chkEnabled = new CheckBox { Text = "启用", Checked = UiKit.B(editing, "enabled", true), AutoSize = true, Margin = new Padding(0, 0, 14, 4) };
        var chkDefault = new CheckBox { Text = "设为全局默认模型", Checked = UiKit.B(editing, "isDefault", false), AutoSize = true };
        rowFlags.Controls.AddRange(new Control[] { chkTools, chkReason, chkVision, chkEnabled, chkDefault });
        form.Controls.Add(rowFlags);

        var cboFallback = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Font = UiKit.FontRegular, Width = 360 };
        cboFallback.Items.Add(new ComboOption("", "不配置备用模型"));
        var curEditId = UiKit.S(editing, "id");
        var curFallback = UiKit.S(editing, "fallbackModelId");
        foreach (var m in _items)
        {
            var mid = UiKit.S(m, "id");
            if (mid == curEditId) continue;
            var opt = new ComboOption(mid, UiKit.S(m, "name"));
            cboFallback.Items.Add(opt);
            if (mid == curFallback) cboFallback.SelectedItem = opt;
        }
        if (cboFallback.SelectedIndex < 0) cboFallback.SelectedIndex = 0;
        form.Controls.Add(UiKit.LabeledField("备用模型（断流熔断时自动切换）", cboFallback, 380));

        formScroll.Controls.Add(form);

        var btnBar = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Bottom };
        var btnSave = UiKit.PrimaryBtn("保存模型", 108);
        var btnCancel = UiKit.Btn("取消", minWidth: 84);
        btnCancel.Click += (_, _) => dlg.Close();
        btnSave.Click += async (_, _) =>
        {
            btnSave.Enabled = false;
            try
            {
                var fbId = (cboFallback.SelectedItem as ComboOption)?.Id;
                var payload = new
                {
                    model = new
                    {
                        name = txtName.Text.Trim(),
                        protocol = cboProto.SelectedItem?.ToString() ?? "openai",
                        baseUrl = txtBaseUrl.Text.Trim(),
                        model = cboModelId.Text.Trim(),
                        contextWindow = (int)numCtx.Value,
                        maxOutput = (int)numOut.Value,
                        concurrency = (int)numConc.Value,
                        timeoutSec = (int)numTimeout.Value,
                        supportsTools = chkTools.Checked,
                        supportsReasoning = chkReason.Checked,
                        supportsVision = chkVision.Checked,
                        enabled = chkEnabled.Checked,
                        isDefault = chkDefault.Checked,
                        fallbackModelId = string.IsNullOrEmpty(fbId) ? (string?)null : fbId,
                    },
                    apiKey = string.IsNullOrWhiteSpace(txtApiKey.Text) ? null : txtApiKey.Text.Trim(),
                };
                if (editing == null)
                    await _api.PostAsync("/admin/models", payload);
                else
                    await _api.PutAsync($"/admin/models/{curEditId}", payload);

                dlg.DialogResult = DialogResult.OK;
                dlg.Close();
            }
            catch (Exception ex) { MessageBox.Show(dlg, ex.Message, "保存失败", MessageBoxButtons.OK, MessageBoxIcon.Error); }
            finally { btnSave.Enabled = true; }
        };
        btnBar.Controls.Add(btnCancel);
        btnBar.Controls.Add(btnSave);

        root.Controls.Add(formScroll, 0, 0);
        root.Controls.Add(btnBar, 0, 1);
        dlg.Controls.Add(root);

        if (dlg.ShowDialog(_shell) == DialogResult.OK)
        {
            _shell.Notify("模型配置已保存");
            await RefreshPageAsync();
        }
    }

    private async Task TestModelAsync(JsonNode m)
    {
        if (!await _shell.EnsureServiceRunningWithPromptAsync()) return;
        _shell.Notify($"正在测试模型「{UiKit.S(m, "name")}」连通性…");
        try
        {
            var res = await _api.PostAsync($"/admin/models/{UiKit.S(m, "id")}/test");
            var lines = new List<string>();
            if (res?["items"] is JsonArray arr)
            {
                foreach (var x in arr)
                    lines.Add($"{(UiKit.B(x, "ok") ? "✔ 通过" : "✘ 失败")}  {UiKit.S(x, "item")}：{UiKit.S(x, "detail")}");
            }
            var allOk = UiKit.B(res, "ok");
            MessageBox.Show(_shell, string.Join("\n\n", lines), $"连通性测试：{UiKit.S(m, "name")}",
                MessageBoxButtons.OK, allOk ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }
        catch (Exception ex)
        {
            MessageBox.Show(_shell, ex.Message, "测试失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async Task ToggleModelAsync(JsonNode m)
    {
        if (!await _shell.EnsureServiceRunningWithPromptAsync()) return;
        try
        {
            var clone = JsonNode.Parse(m.ToJsonString())!.AsObject();
            clone["enabled"] = !UiKit.B(m, "enabled", true);
            await _api.PutAsync($"/admin/models/{UiKit.S(m, "id")}", new { model = clone, apiKey = (string?)null });
            await RefreshPageAsync();
        }
        catch (Exception ex) { MessageBox.Show(_shell, ex.Message, "状态变更被拒绝", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }

    private async Task DeleteModelAsync(JsonNode m)
    {
        if (!await _shell.EnsureServiceRunningWithPromptAsync()) return;
        if (MessageBox.Show(_shell, $"确认删除模型「{UiKit.S(m, "name")}」？", "确认删除", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        try
        {
            await _api.DeleteAsync($"/admin/models/{UiKit.S(m, "id")}");
            await RefreshPageAsync();
        }
        catch (Exception ex) { MessageBox.Show(_shell, ex.Message, "删除被拒绝", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }

    private sealed record ModelRow(string Name, string Protocol, string Model, string BaseUrl, string KeyMask, string Caps, string Status, JsonNode Raw);
}

/// <summary>页 4：Agent 管理（含正式 Agent 5 页签完整编辑器 + 临时子 Agent 候选晋升）。</summary>
public sealed class AgentsAdminPage : IAdminPage
{
    private readonly LauncherOps _ops;
    private readonly AdminApiClient _api;
    private readonly MainForm _shell;
    private readonly Panel _root;
    private readonly DataGridView _gridAgents;
    private readonly DataGridView _gridTemps;

    private List<JsonNode> _agents = new();
    private List<JsonNode> _models = new();
    private List<JsonNode> _temps = new();
    private JsonNode? _meta;
    private List<JsonNode> _souls = new();

    public Control View => _root;

    public AgentsAdminPage(LauncherOps ops, AdminApiClient api, MainForm shell)
    {
        _ops = ops;
        _api = api;
        _shell = shell;

        _root = new Panel { Dock = DockStyle.Fill, BackColor = UiKit.PageBg };
        var tabs = new TabControl { Dock = DockStyle.Fill, Font = UiKit.FontRegular };

        // Tab 1: 正式 Agent
        var tabAgents = new TabPage("正式 Agent 管理") { BackColor = UiKit.PageBg, Padding = new Padding(8) };
        var layA = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        layA.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layA.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var barA = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true, Margin = new Padding(0, 0, 0, 8) };
        var btnAdd = UiKit.PrimaryBtn("+ 新增 Agent", 120);
        var btnEdit = UiKit.Btn("编辑配置", minWidth: 96);
        var btnPub = UiKit.Btn("发布", UiKit.SuccessGreen, Color.White, 76);
        var btnDis = UiKit.Btn("停用", minWidth: 76);
        var btnReset = UiKit.Btn("恢复预置", minWidth: 96);
        var btnDel = UiKit.DangerBtn("删除", 76);
        var btnRefresh = UiKit.Btn("刷新", minWidth: 76);

        btnAdd.Click += async (_, _) => await OpenAgentEditorAsync(null);
        btnEdit.Click += async (_, _) => { if (SelectedAgent() is { } a) await OpenAgentEditorAsync(a); };
        btnPub.Click += async (_, _) => { if (SelectedAgent() is { } a) await AgentActionAsync(a, "publish"); };
        btnDis.Click += async (_, _) => { if (SelectedAgent() is { } a) await AgentActionAsync(a, "disable"); };
        btnReset.Click += async (_, _) =>
        {
            if (SelectedAgent() is not { } a) return;
            if (string.IsNullOrEmpty(UiKit.S(a, "presetKey"))) { MessageBox.Show(_shell, "该 Agent 为自建 Agent，非系统预置。"); return; }
            if (MessageBox.Show(_shell, $"确认将「{UiKit.S(a, "name")}」恢复为随包预置配置？当前自定义修改将被覆盖。", "恢复预置", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                await AgentActionAsync(a, "reset-to-preset");
        };
        btnDel.Click += async (_, _) =>
        {
            if (SelectedAgent() is not { } a) return;
            if (MessageBox.Show(_shell, $"确认删除 Agent「{UiKit.S(a, "name")}」？", "确认删除", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            try { await _api.DeleteAsync($"/admin/agents/{UiKit.S(a, "id")}"); await RefreshPageAsync(); }
            catch (Exception ex) { MessageBox.Show(_shell, ex.Message, "删除失败", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        };
        btnRefresh.Click += async (_, _) => await RefreshPageAsync();

        barA.Controls.AddRange(new Control[] { btnAdd, btnEdit, btnPub, btnDis, btnReset, btnDel, btnRefresh });
        layA.Controls.Add(barA, 0, 0);

        var cardA = UiKit.Card(new Padding(1));
        cardA.Dock = DockStyle.Fill;
        _gridAgents = UiKit.Grid(
            ("名称", "Name", 16),
            ("角色标识", "Tags", 13),
            ("来源", "Source", 8),
            ("状态", "Status", 9),
            ("可见范围", "Visibility", 10),
            ("绑定模型", "ModelLabel", 15),
            ("版本", "Version", 7),
            ("职责描述", "Description", 25));
        _gridAgents.CellDoubleClick += async (_, e) => { if (e.RowIndex >= 0 && SelectedAgent() is { } a) await OpenAgentEditorAsync(a); };
        cardA.Controls.Add(_gridAgents);
        layA.Controls.Add(cardA, 0, 1);
        tabAgents.Controls.Add(layA);

        // Tab 2: 临时子 Agent 候选晋升
        var tabTemps = new TabPage("临时子 Agent 候选晋升") { BackColor = UiKit.PageBg, Padding = new Padding(8) };
        var layT = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        layT.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layT.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var barT = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Margin = new Padding(0, 0, 0, 8) };
        var btnPromote = UiKit.PrimaryBtn("晋升选中项为草稿 Agent", 180);
        btnPromote.Click += async (_, _) =>
        {
            if (_gridTemps.CurrentRow?.DataBoundItem is not TempAgentRow r) return;
            try
            {
                await _api.PostAsync($"/admin/agents/{r.LatestId}/promote");
                _shell.Notify($"已将「{r.Name}」晋升为正式草稿 Agent");
                await RefreshPageAsync();
            }
            catch (Exception ex) { MessageBox.Show(_shell, ex.Message, "晋升失败", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        };
        barT.Controls.Add(btnPromote);
        barT.Controls.Add(UiKit.MutedLabel("主 Agent 在复杂任务中临时组装过的子 Agent，高频使用的可人工晋升沉淀为正式 Agent。"));
        layT.Controls.Add(barT, 0, 0);

        var cardT = UiKit.Card(new Padding(1));
        cardT.Dock = DockStyle.Fill;
        _gridTemps = UiKit.Grid(
            ("候选子 Agent 名称", "Name", 24),
            ("使用次数", "Count", 12),
            ("最近更新时间", "UpdatedAt", 18),
            ("职责描述", "Description", 46));
        cardT.Controls.Add(_gridTemps);
        layT.Controls.Add(cardT, 0, 1);
        tabTemps.Controls.Add(layT);

        tabs.TabPages.Add(tabAgents);
        tabs.TabPages.Add(tabTemps);
        _root.Controls.Add(tabs);
    }

    private JsonNode? SelectedAgent() =>
        _gridAgents.CurrentRow?.DataBoundItem is AgentRow r ? r.Raw : null;

    private async Task AgentActionAsync(JsonNode a, string verb)
    {
        if (!await _shell.EnsureServiceRunningWithPromptAsync()) return;
        try
        {
            await _api.PostAsync($"/admin/agents/{UiKit.S(a, "id")}/{verb}");
            _shell.Notify($"操作已完成：{UiKit.S(a, "name")}");
            await RefreshPageAsync();
        }
        catch (Exception ex) { MessageBox.Show(_shell, ex.Message, "操作未通过校验", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }

    public async Task RefreshPageAsync()
    {
        if (_shell.LastStatus is { Healthy: false })
        {
            _gridAgents.DataSource = new List<AgentRow>();
            _gridTemps.DataSource = new List<TempAgentRow>();
            return;
        }
        try
        {
            var tMeta = _api.GetAsync("/admin/agents/meta");
            var tAgents = _api.GetAsync("/admin/agents");
            var tModels = _api.GetAsync("/admin/models");
            var tTemps = _api.GetAsync("/admin/agents/temp-candidates");
            var tSouls = _api.GetAsync("/admin/resources/souls");
            await Task.WhenAll(tMeta, tAgents, tModels, tTemps, tSouls);

            _meta = tMeta.Result;
            _agents = (tAgents.Result as JsonArray)?.Where(x => x != null).Select(x => x!).ToList() ?? new();
            _models = (tModels.Result as JsonArray)?.Where(x => x != null).Select(x => x!).ToList() ?? new();
            _temps = (tTemps.Result as JsonArray)?.Where(x => x != null).Select(x => x!).ToList() ?? new();
            _souls = (tSouls.Result as JsonArray)?.Where(x => x != null).Select(x => x!).ToList() ?? new();

            var modelNames = _models.ToDictionary(m => UiKit.S(m, "id"), m => UiKit.S(m, "name"));

            _gridAgents.DataSource = _agents.Select(a =>
            {
                var tags = new List<string>();
                if (UiKit.B(a, "isMain")) tags.Add("主Agent");
                if (UiKit.B(a, "projectAware")) tags.Add("项目感知");
                if (UiKit.B(a, "onDemandTools")) tags.Add("按需工具");
                var st = UiKit.S(a, "status") switch { "published" => "已发布", "disabled" => "已停用", _ => "草稿" };
                var vis = UiKit.S(a, "visibility") switch { "all" => "所有人", "users" => "指定用户", _ => "仅被委派" };
                var bindMode = UiKit.S(a, "bindingMode");
                var mids = UiKit.StrList(a, "modelIds");
                var defMid = UiKit.S(a, "defaultModelId");
                var modelLabel = bindMode.Equals("userSelectable", StringComparison.OrdinalIgnoreCase)
                    ? $"用户可选({mids.Count})"
                    : (modelNames.TryGetValue(!string.IsNullOrEmpty(defMid) ? defMid : mids.FirstOrDefault() ?? "", out var mn) ? mn : "跟随默认模型");

                return new AgentRow(
                    UiKit.S(a, "name"),
                    tags.Count > 0 ? string.Join(" · ", tags) : "标准",
                    string.IsNullOrEmpty(UiKit.S(a, "presetKey")) ? "自建" : "预置",
                    st,
                    vis,
                    modelLabel,
                    "v" + UiKit.I(a, "version", 1),
                    UiKit.S(a, "description"),
                    a);
            }).ToList();

            _gridTemps.DataSource = _temps.Select(t =>
            {
                var latest = t["latest"];
                return new TempAgentRow(
                    UiKit.S(t, "name"),
                    UiKit.I(t, "count") + " 次",
                    UiKit.FmtTime(UiKit.S(latest, "updatedAt")),
                    UiKit.S(latest, "description"),
                    UiKit.S(latest, "id"));
            }).ToList();
        }
        catch (Exception ex) { _shell.Notify(ex.Message, true); }
    }

    private async Task OpenAgentEditorAsync(JsonNode? editing)
    {
        if (!await _shell.EnsureServiceRunningWithPromptAsync()) return;
        if (_meta == null) await RefreshPageAsync();

        using var dlg = UiKit.DialogShell(editing == null ? "新增 Agent" : $"编辑 Agent：{UiKit.S(editing, "name")}（v{UiKit.I(editing, "version", 1)}）", 920, 700);
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(14), ColumnCount = 1, RowCount = 2 };
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var tabs = new TabControl { Dock = DockStyle.Fill, Font = UiKit.FontRegular };

        // --- Tab 1: 基本 ---
        var tBasic = new TabPage("1. 基本与可见性") { BackColor = Color.White, Padding = new Padding(14), AutoScroll = true };
        var fBasic = new FlowLayoutPanel { Dock = DockStyle.Top, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true };
        var txtName = UiKit.Input(UiKit.S(editing, "name"), 500);
        var txtDesc = UiKit.Input(UiKit.S(editing, "description"), 760);
        var chkMain = new CheckBox { Text = "主 Agent（允许委派任务与临时组装子 Agent）", Checked = UiKit.B(editing, "isMain"), AutoSize = true, Margin = new Padding(0, 4, 0, 4) };
        var chkProj = new CheckBox { Text = "项目感知（开放创投项目工具并自动注入项目快照）", Checked = UiKit.B(editing, "projectAware"), AutoSize = true, Margin = new Padding(0, 0, 0, 8) };

        var rowVis = new FlowLayoutPanel { AutoSize = true };
        var cboVis = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 220 };
        cboVis.Items.AddRange(new object[] { new ComboOption("all", "所有人可见"), new ComboOption("users", "仅指定用户可见"), new ComboOption("hidden", "隐藏（仅作为子 Agent 被委派）") });
        SelectComboById(cboVis, UiKit.S(editing, "visibility", "all"));

        var cboStatus = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 180 };
        cboStatus.Items.AddRange(new object[] { new ComboOption("draft", "草稿"), new ComboOption("published", "已发布"), new ComboOption("disabled", "已停用") });
        SelectComboById(cboStatus, UiKit.S(editing, "status", "draft"));
        rowVis.Controls.Add(UiKit.LabeledField("可见范围", cboVis, 240));
        rowVis.Controls.Add(UiKit.LabeledField("当前状态", cboStatus, 200));

        var clbUsers = new CheckedListBox { Width = 520, Height = 150, CheckOnClick = true, BorderStyle = BorderStyle.FixedSingle };
        var visUsers = UiKit.StrList(editing, "visibleToUsers").ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (_meta?["users"] is JsonArray uArr)
        {
            foreach (var u in uArr)
            {
                var uid = UiKit.S(u, "id");
                clbUsers.Items.Add(new ComboOption(uid, $"{UiKit.S(u, "name")} ({UiKit.S(u, "login")})"), visUsers.Contains(uid));
            }
        }
        fBasic.Controls.Add(UiKit.LabeledField("Agent 名称 *", txtName, 520));
        fBasic.Controls.Add(UiKit.LabeledField("职责描述（供用户选择与主 Agent 路由检索）", txtDesc, 780));
        fBasic.Controls.Add(chkMain);
        fBasic.Controls.Add(chkProj);
        fBasic.Controls.Add(rowVis);
        fBasic.Controls.Add(UiKit.LabeledField("指定可见用户（当可见范围选“仅指定用户可见”时生效）", clbUsers, 540));
        tBasic.Controls.Add(fBasic);

        // --- Tab 2: 提示词与性格 ---
        var tPrompt = new TabPage("2. 提示词与性格 (Soul)") { BackColor = Color.White, Padding = new Padding(14) };
        var layPrompt = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4 };
        layPrompt.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layPrompt.RowStyles.Add(new RowStyle(SizeType.Percent, 65));
        layPrompt.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layPrompt.RowStyles.Add(new RowStyle(SizeType.Percent, 35));

        var axisRow = new FlowLayoutPanel { AutoSize = true, WrapContents = true };
        var curSouls = UiKit.StrList(editing, "soulIds").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var axisCombos = new Dictionary<string, ComboBox>();
        foreach (var (axisKey, axisLabel) in new[] { ("drive", "驱动轴"), ("style", "风格轴"), ("risk", "风险轴"), ("free", "自由轴") })
        {
            var cb = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 190 };
            cb.Items.Add(new ComboOption("", "（不绑定）"));
            foreach (var s in _souls.Where(x => UiKit.S(x, "axis").Equals(axisKey, StringComparison.OrdinalIgnoreCase) && UiKit.B(x, "enabled", true)))
            {
                var sid = UiKit.S(s, "id");
                var opt = new ComboOption(sid, $"{UiKit.S(s, "name")}");
                cb.Items.Add(opt);
                if (curSouls.Contains(sid)) cb.SelectedItem = opt;
            }
            if (cb.SelectedIndex < 0) cb.SelectedIndex = 0;
            axisCombos[axisKey] = cb;
            axisRow.Controls.Add(UiKit.LabeledField($"性格 · {axisLabel}（同轴互斥）", cb, 202));
        }
        layPrompt.Controls.Add(axisRow, 0, 0);

        var txtSoul = UiKit.MultiLineInput(UiKit.S(editing, "soul").Replace("\r\n", "\n").Replace("\n", "\r\n"), 220);
        var pnlSoul = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        pnlSoul.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        pnlSoul.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        pnlSoul.Controls.Add(UiKit.SectionTitle("角色核心提示词 (Soul)"), 0, 0);
        pnlSoul.Controls.Add(txtSoul, 0, 1);
        layPrompt.Controls.Add(pnlSoul, 0, 1);

        layPrompt.Controls.Add(UiKit.SectionTitle("完成门验收标准（每行一条，可选）"), 0, 2);
        var txtCriteria = UiKit.MultiLineInput(string.Join("\r\n", UiKit.StrList(editing, "acceptanceCriteria")), 100);
        layPrompt.Controls.Add(txtCriteria, 0, 3);
        tPrompt.Controls.Add(layPrompt);

        // --- Tab 3: 能力（工具 / 按需直调 / 技能 / 规范） ---
        var tCap = new TabPage("3. 工具·技能·规范绑定") { BackColor = Color.White, Padding = new Padding(12) };
        var layCap = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2 };
        layCap.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        layCap.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        layCap.RowStyles.Add(new RowStyle(SizeType.Percent, 52));
        layCap.RowStyles.Add(new RowStyle(SizeType.Percent, 48));

        var enabledSet = UiKit.StrList(editing, "enabledToolIds").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var directSet = UiKit.StrList(editing, "directToolIds").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var coreSet = new HashSet<string>(
            UiKit.StrList(_meta, "coreTools").Concat(UiKit.StrList(_meta, "alwaysDirect")),
            StringComparer.OrdinalIgnoreCase);

        var clbTools = new CheckedListBox { Dock = DockStyle.Fill, CheckOnClick = true, BorderStyle = BorderStyle.FixedSingle };
        var clbDirect = new CheckedListBox { Dock = DockStyle.Fill, CheckOnClick = true, BorderStyle = BorderStyle.FixedSingle };
        if (_meta?["tools"] is JsonArray tArr)
        {
            foreach (var t in tArr)
            {
                var tName = UiKit.S(t, "name");
                var cat = UiKit.S(t, "category");
                clbTools.Items.Add(new ComboOption(tName, $"[{cat}] {tName} — {UiKit.S(t, "description")}"), enabledSet.Contains(tName));
                if (!coreSet.Contains(tName))
                    clbDirect.Items.Add(new ComboOption(tName, tName), directSet.Contains(tName));
            }
        }

        var boxTools = BuildChecklistBox("启用工具白名单 (EnabledToolIds)", clbTools);
        var chkOnDemand = new CheckBox { Text = "启用按需工具模式（减少常驻上下文开销，勾选下方需额外保持直调的工具）", Checked = UiKit.B(editing, "onDemandTools"), AutoSize = true };
        var boxDirect = BuildChecklistBox("额外直调工具（核心与交付工具已默认常驻直调）", clbDirect, chkOnDemand);

        var skillSet = UiKit.StrList(editing, "skillIds").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var clbSkills = new CheckedListBox { Dock = DockStyle.Fill, CheckOnClick = true, BorderStyle = BorderStyle.FixedSingle };
        if (_meta?["skills"] is JsonArray skArr)
        {
            foreach (var s in skArr)
            {
                var sid = UiKit.S(s, "id");
                clbSkills.Items.Add(new ComboOption(sid, $"{sid} {UiKit.S(s, "name")} — {UiKit.S(s, "summary")}"), skillSet.Contains(sid));
            }
        }

        var stdSet = UiKit.StrList(editing, "standardIds").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var clbStds = new CheckedListBox { Dock = DockStyle.Fill, CheckOnClick = true, BorderStyle = BorderStyle.FixedSingle };
        if (_meta?["standards"] is JsonArray stArr)
        {
            foreach (var s in stArr)
            {
                var sid = UiKit.S(s, "id");
                clbStds.Items.Add(new ComboOption(sid, $"{sid} {UiKit.S(s, "name")}（{UiKit.S(s, "applies")}）"), stdSet.Contains(sid));
            }
        }

        layCap.Controls.Add(boxTools, 0, 0);
        layCap.Controls.Add(boxDirect, 1, 0);
        layCap.Controls.Add(BuildChecklistBox("绑定元方法 / 技能 (SkillIds)", clbSkills), 0, 1);
        layCap.Controls.Add(BuildChecklistBox("绑定内容与交付规范 (StandardIds)", clbStds), 1, 1);
        tCap.Controls.Add(layCap);

        // --- Tab 4: 模型与执行控制 ---
        var tModelRun = new TabPage("4. 模型绑定与执行阈值") { BackColor = Color.White, Padding = new Padding(16), AutoScroll = true };
        var fMR = new FlowLayoutPanel { Dock = DockStyle.Top, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true };

        var cboBindMode = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
        cboBindMode.Items.AddRange(new object[] { new ComboOption("fixed", "固定模型（管理员指定）"), new ComboOption("userSelectable", "允许用户在候选模型中切换") });
        SelectComboById(cboBindMode, UiKit.S(editing, "bindingMode", "fixed"));

        var cboDefModel = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 360 };
        cboDefModel.Items.Add(new ComboOption("", "跟随系统全局默认模型"));
        var curDefMid = UiKit.S(editing, "defaultModelId");
        var curMids = UiKit.StrList(editing, "modelIds").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var clbModels = new CheckedListBox { Width = 520, Height = 150, CheckOnClick = true, BorderStyle = BorderStyle.FixedSingle };
        foreach (var m in _models)
        {
            var mid = UiKit.S(m, "id");
            var opt = new ComboOption(mid, $"{UiKit.S(m, "name")} ({UiKit.S(m, "model")})");
            cboDefModel.Items.Add(opt);
            if (mid == curDefMid) cboDefModel.SelectedItem = opt;
            clbModels.Items.Add(opt, curMids.Contains(mid));
        }
        if (cboDefModel.SelectedIndex < 0) cboDefModel.SelectedIndex = 0;

        var rowExec = new FlowLayoutPanel { AutoSize = true };
        var txtMaxIter = UiKit.Input(editing?["maxToolIterations"]?.ToString() ?? "", 150);
        var txtIdle = UiKit.Input(editing?["idleTimeoutSec"]?.ToString() ?? "", 150);
        var txtLoop = UiKit.Input(editing?["loopThreshold"]?.ToString() ?? "", 150);
        rowExec.Controls.Add(UiKit.LabeledField("最大迭代数（空=系统默认）", txtMaxIter, 180));
        rowExec.Controls.Add(UiKit.LabeledField("空转超时秒（空=系统默认）", txtIdle, 180));
        rowExec.Controls.Add(UiKit.LabeledField("死循环阈值（空=系统默认）", txtLoop, 180));

        fMR.Controls.Add(UiKit.LabeledField("模型绑定模式", cboBindMode, 280));
        fMR.Controls.Add(UiKit.LabeledField("默认使用模型", cboDefModel, 380));
        fMR.Controls.Add(UiKit.LabeledField("候选模型池（用户可选模式下必填）", clbModels, 540));
        fMR.Controls.Add(UiKit.SectionTitle("单 Agent 执行阈值覆盖"));
        fMR.Controls.Add(rowExec);
        tModelRun.Controls.Add(fMR);

        tabs.TabPages.AddRange(new[] { tBasic, tPrompt, tCap, tModelRun });

        var btnBar = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Bottom };
        var btnSave = UiKit.PrimaryBtn("保存 Agent", 116);
        var btnSavePub = UiKit.SuccessBtn("保存并直接发布", 136, 34);
        var btnCancel = UiKit.Btn("取消", minWidth: 84);

        async Task SubmitAsync(string? forceStatus)
        {
            btnSave.Enabled = false;
            btnSavePub.Enabled = false;
            try
            {
                var soulIds = axisCombos.Values
                    .Select(c => (c.SelectedItem as ComboOption)?.Id ?? "")
                    .Where(x => x.Length > 0).ToList();

                var chk = await _api.PostAsync("/admin/resources/souls/check", new { soulIds });
                if (chk != null && !UiKit.B(chk, "ok", true))
                {
                    var conflicts = string.Join("；", UiKit.StrList(chk, "conflicts"));
                    MessageBox.Show(dlg, string.IsNullOrEmpty(conflicts) ? "性格绑定校验未通过" : conflicts, "性格互斥校验", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                var baseObj = editing != null ? JsonNode.Parse(editing.ToJsonString())!.AsObject() : new JsonObject();
                baseObj["name"] = txtName.Text.Trim();
                baseObj["description"] = txtDesc.Text.Trim();
                baseObj["kind"] = "llm";
                baseObj["isMain"] = chkMain.Checked;
                baseObj["projectAware"] = chkProj.Checked;
                baseObj["visibility"] = (cboVis.SelectedItem as ComboOption)?.Id ?? "all";
                baseObj["status"] = forceStatus ?? (cboStatus.SelectedItem as ComboOption)?.Id ?? "draft";
                baseObj["visibleToUsers"] = CheckedIdsJson(clbUsers);
                baseObj["soul"] = txtSoul.Text.Replace("\r\n", "\n");
                baseObj["soulIds"] = ToJsonArray(soulIds);
                baseObj["acceptanceCriteria"] = ToJsonArray(txtCriteria.Text.Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0));
                baseObj["enabledToolIds"] = CheckedIdsJson(clbTools);
                baseObj["onDemandTools"] = chkOnDemand.Checked;
                baseObj["directToolIds"] = CheckedIdsJson(clbDirect);
                baseObj["skillIds"] = CheckedIdsJson(clbSkills);
                baseObj["standardIds"] = CheckedIdsJson(clbStds);
                baseObj["bindingMode"] = (cboBindMode.SelectedItem as ComboOption)?.Id ?? "fixed";
                var defId = (cboDefModel.SelectedItem as ComboOption)?.Id;
                baseObj["defaultModelId"] = string.IsNullOrEmpty(defId) ? null : defId;
                baseObj["modelIds"] = CheckedIdsJson(clbModels);
                baseObj["maxToolIterations"] = int.TryParse(txtMaxIter.Text.Trim(), out var mi) && mi > 0 ? mi : null;
                baseObj["idleTimeoutSec"] = int.TryParse(txtIdle.Text.Trim(), out var idl) && idl > 0 ? idl : null;
                baseObj["loopThreshold"] = int.TryParse(txtLoop.Text.Trim(), out var lp) && lp >= 0 ? lp : null;

                if (editing == null)
                    await _api.PostAsync("/admin/agents", baseObj);
                else
                    await _api.PutAsync($"/admin/agents/{UiKit.S(editing, "id")}", baseObj);

                dlg.DialogResult = DialogResult.OK;
                dlg.Close();
            }
            catch (Exception ex) { MessageBox.Show(dlg, ex.Message, "保存失败", MessageBoxButtons.OK, MessageBoxIcon.Error); }
            finally { btnSave.Enabled = true; btnSavePub.Enabled = true; }
        }

        btnSave.Click += async (_, _) => await SubmitAsync(null);
        btnSavePub.Click += async (_, _) => await SubmitAsync("published");
        btnCancel.Click += (_, _) => dlg.Close();

        btnBar.Controls.Add(btnCancel);
        btnBar.Controls.Add(btnSave);
        btnBar.Controls.Add(btnSavePub);

        root.Controls.Add(tabs, 0, 0);
        root.Controls.Add(btnBar, 0, 1);
        dlg.Controls.Add(root);

        if (dlg.ShowDialog(_shell) == DialogResult.OK)
        {
            _shell.Notify("Agent 配置已保存");
            await RefreshPageAsync();
        }
    }

    private static Control BuildChecklistBox(string title, CheckedListBox clb, Control? extraHeader = null)
    {
        var p = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = extraHeader != null ? 3 : 2, Padding = new Padding(4) };
        p.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        if (extraHeader != null) p.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        p.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var head = new FlowLayoutPanel { AutoSize = true };
        head.Controls.Add(new Label { Text = title, Font = UiKit.FontBold, AutoSize = true, Margin = new Padding(0, 4, 8, 2) });
        var btnAll = new LinkLabel { Text = "全选", AutoSize = true, Margin = new Padding(0, 6, 6, 0) };
        var btnNone = new LinkLabel { Text = "清空", AutoSize = true, Margin = new Padding(0, 6, 0, 0) };
        btnAll.LinkClicked += (_, _) => { for (var i = 0; i < clb.Items.Count; i++) clb.SetItemChecked(i, true); };
        btnNone.LinkClicked += (_, _) => { for (var i = 0; i < clb.Items.Count; i++) clb.SetItemChecked(i, false); };
        head.Controls.Add(btnAll);
        head.Controls.Add(btnNone);

        var row = 0;
        p.Controls.Add(head, 0, row++);
        if (extraHeader != null) p.Controls.Add(extraHeader, 0, row++);
        p.Controls.Add(clb, 0, row);
        return p;
    }

    private static void SelectComboById(ComboBox cb, string id)
    {
        for (var i = 0; i < cb.Items.Count; i++)
        {
            if (cb.Items[i] is ComboOption opt && opt.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
            {
                cb.SelectedIndex = i;
                return;
            }
        }
        if (cb.Items.Count > 0) cb.SelectedIndex = 0;
    }

    private static JsonArray CheckedIdsJson(CheckedListBox clb)
    {
        var arr = new JsonArray();
        foreach (var item in clb.CheckedItems)
            if (item is ComboOption opt && !string.IsNullOrEmpty(opt.Id))
                arr.Add(opt.Id);
        return arr;
    }

    private static JsonArray ToJsonArray(IEnumerable<string> vals)
    {
        var arr = new JsonArray();
        foreach (var v in vals) arr.Add(v);
        return arr;
    }

    private sealed record AgentRow(string Name, string Tags, string Source, string Status, string Visibility, string ModelLabel, string Version, string Description, JsonNode Raw);
    private sealed record TempAgentRow(string Name, string Count, string UpdatedAt, string Description, string LatestId);
}

public sealed record ComboOption(string Id, string Label)
{
    public override string ToString() => Label;
}
