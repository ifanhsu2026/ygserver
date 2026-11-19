using System.Drawing;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows.Forms;

namespace YGServer.Launcher.Gui;

/// <summary>页 5：规范库与五维子库管理（完整对齐 Web AdminStandards.vue）。</summary>
public sealed class StandardsAdminPage : IAdminPage
{
    private readonly LauncherOps _ops;
    private readonly AdminApiClient _api;
    private readonly MainForm _shell;
    private readonly Panel _root;
    private readonly ComboBox _cboPrefix;
    private readonly TextBox _txtSearch;
    private readonly DataGridView _grid;
    private readonly TextBox _txtPreview;
    private List<JsonNode> _items = new();

    public Control View => _root;

    public StandardsAdminPage(LauncherOps ops, AdminApiClient api, MainForm shell)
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
        bar.Controls.Add(UiKit.PageTitle("规范库管理"));

        _cboPrefix = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 140, Margin = new Padding(4, 3, 8, 0) };
        _cboPrefix.Items.AddRange(new object[]
        {
            new ComboOption("", "全部维度"),
            new ComboOption("N", "N · 内容规范"),
            new ComboOption("X", "X · 表达规范"),
            new ComboOption("F", "F · 格式规范"),
            new ComboOption("E", "E · 证据规范"),
            new ComboOption("D", "D · 交付规范"),
        });
        _cboPrefix.SelectedIndex = 0;
        _cboPrefix.SelectedIndexChanged += async (_, _) => await RefreshPageAsync();

        _txtSearch = UiKit.Input("", 220);
        _txtSearch.PlaceholderText = "搜索编号/名称/适用范围…";
        _txtSearch.Margin = new Padding(0, 3, 8, 0);
        var btnSearch = UiKit.Btn("查询", minWidth: 72);
        var btnEdit = UiKit.PrimaryBtn("编辑选中规范", 124);
        var btnSublibs = UiKit.Btn("查看五维子库口径", minWidth: 140);
        var btnRefresh = UiKit.Btn("刷新", minWidth: 72);

        btnSearch.Click += async (_, _) => await RefreshPageAsync();
        _txtSearch.KeyDown += async (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; await RefreshPageAsync(); } };
        btnEdit.Click += async (_, _) => { if (Selected() is { } s) await OpenEditorAsync(s); };
        btnSublibs.Click += async (_, _) => await ShowSublibrariesDialogAsync();
        btnRefresh.Click += async (_, _) => await RefreshPageAsync();

        bar.Controls.AddRange(new Control[] { _cboPrefix, _txtSearch, btnSearch, btnEdit, btnSublibs, btnRefresh });
        layout.Controls.Add(bar, 0, 0);
        layout.Controls.Add(UiKit.MutedLabel("规范定义交付物质量门槛；正文中的「## 机器校验项」在保存时自动解析为可执行验收标准。"), 0, 1);

        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical, SplitterDistance = 580 };
        var leftCard = UiKit.Card(new Padding(1));
        leftCard.Dock = DockStyle.Fill;
        _grid = UiKit.Grid(
            ("编号", "Id", 14),
            ("名称", "Name", 28),
            ("适用范围", "Applies", 24),
            ("机器校验", "CheckCount", 14),
            ("摘要", "Summary", 32));
        _grid.SelectionChanged += async (_, _) => await LoadPreviewAsync();
        _grid.CellDoubleClick += async (_, e) => { if (e.RowIndex >= 0 && Selected() is { } s) await OpenEditorAsync(s); };
        leftCard.Controls.Add(_grid);

        var rightCard = UiKit.Card(new Padding(10));
        rightCard.Dock = DockStyle.Fill;
        var rightLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        rightLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rightLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        rightLayout.Controls.Add(UiKit.SectionTitle("规范全文与机器校验项预览"), 0, 0);
        _txtPreview = UiKit.MultiLineInput("选择左侧一条规范查看正文与机器校验项…", 400, mono: true, readOnly: true);
        rightLayout.Controls.Add(_txtPreview, 0, 1);
        rightCard.Controls.Add(rightLayout);

        split.Panel1.Controls.Add(leftCard);
        split.Panel2.Controls.Add(rightCard);
        layout.Controls.Add(split, 0, 2);

        _root.Controls.Add(layout);
    }

    private JsonNode? Selected() =>
        _grid.CurrentRow?.DataBoundItem is StandardRow r ? r.Raw : null;

    public async Task RefreshPageAsync()
    {
        if (_shell.LastStatus is { Healthy: false })
        {
            _grid.DataSource = new List<StandardRow>();
            return;
        }
        try
        {
            var p = new List<string>();
            var pfx = (_cboPrefix.SelectedItem as ComboOption)?.Id ?? "";
            if (!string.IsNullOrEmpty(pfx)) p.Add("prefix=" + Uri.EscapeDataString(pfx));
            if (!string.IsNullOrWhiteSpace(_txtSearch.Text)) p.Add("q=" + Uri.EscapeDataString(_txtSearch.Text.Trim()));
            var url = "/admin/resources/standards" + (p.Count > 0 ? "?" + string.Join("&", p) : "");

            var arr = await _api.GetAsync(url) as JsonArray;
            _items = arr?.Where(x => x != null).Select(x => x!).ToList() ?? new();
            _grid.DataSource = _items.Select(s =>
            {
                var checks = (s["checks"] as JsonArray)?.Count ?? 0;
                return new StandardRow(
                    UiKit.S(s, "id"),
                    UiKit.S(s, "name"),
                    UiKit.S(s, "applies"),
                    checks > 0 ? $"{checks} 项" : "—",
                    UiKit.S(s, "summary"),
                    s);
            }).ToList();
            await LoadPreviewAsync();
        }
        catch (Exception ex) { _shell.Notify(ex.Message, true); }
    }

    private async Task LoadPreviewAsync()
    {
        var s = Selected();
        if (s == null) { _txtPreview.Text = ""; return; }
        try
        {
            var id = UiKit.S(s, "id");
            var d = await _api.GetAsync("/admin/resources/standards/" + Uri.EscapeDataString(id));
            var sb = new StringBuilder();
            sb.AppendLine($"【{id}】{UiKit.S(d, "name")}");
            sb.AppendLine($"适用范围：{UiKit.S(d, "applies")}");
            sb.AppendLine($"摘要：{UiKit.S(d, "summary")}");
            if (d?["checks"] is JsonArray checks && checks.Count > 0)
            {
                sb.AppendLine("可执行机器校验项：");
                foreach (var c in checks)
                    sb.AppendLine($"  • {UiKit.S(c, "key")} = {UiKit.S(c, "value")}");
            }
            var tpls = UiKit.StrList(d, "templates");
            if (tpls.Count > 0) sb.AppendLine("关联模板：" + string.Join("、", tpls));
            sb.AppendLine(new string('-', 56));
            sb.AppendLine(UiKit.S(d, "body"));
            _txtPreview.Text = sb.ToString().Replace("\r\n", "\n").Replace("\n", "\r\n");
        }
        catch (Exception ex) { _txtPreview.Text = ex.Message; }
    }

    private async Task OpenEditorAsync(JsonNode item)
    {
        if (!await _shell.EnsureServiceRunningWithPromptAsync()) return;
        var id = UiKit.S(item, "id");
        var detail = await _api.GetAsync("/admin/resources/standards/" + Uri.EscapeDataString(id));

        using var dlg = UiKit.DialogShell($"编辑规范：{id}", 820, 660);
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16), ColumnCount = 1, RowCount = 5 };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var row1 = new FlowLayoutPanel { AutoSize = true };
        var txtName = UiKit.Input(UiKit.S(detail, "name"), 360);
        var txtApplies = UiKit.Input(UiKit.S(detail, "applies"), 360);
        row1.Controls.Add(UiKit.LabeledField("规范名称 *", txtName, 376));
        row1.Controls.Add(UiKit.LabeledField("适用范围", txtApplies, 376));

        var txtSummary = UiKit.Input(UiKit.S(detail, "summary"), 756);
        var txtBody = UiKit.MultiLineInput(UiKit.S(detail, "body").Replace("\r\n", "\n").Replace("\n", "\r\n"), 360, mono: true);

        var bar = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Bottom, Margin = new Padding(0, 8, 0, 0) };
        var btnSave = UiKit.PrimaryBtn("保存规范（自动解析校验项）", 196);
        var btnCancel = UiKit.Btn("取消", minWidth: 80);
        btnCancel.Click += (_, _) => dlg.Close();
        btnSave.Click += async (_, _) =>
        {
            btnSave.Enabled = false;
            try
            {
                await _api.PutAsync("/admin/resources/standards/" + Uri.EscapeDataString(id), new
                {
                    name = txtName.Text.Trim(),
                    applies = txtApplies.Text.Trim(),
                    summary = txtSummary.Text.Trim(),
                    body = txtBody.Text.Replace("\r\n", "\n"),
                });
                dlg.DialogResult = DialogResult.OK;
                dlg.Close();
            }
            catch (Exception ex) { MessageBox.Show(dlg, ex.Message, "保存失败", MessageBoxButtons.OK, MessageBoxIcon.Error); }
            finally { btnSave.Enabled = true; }
        };
        bar.Controls.Add(btnCancel);
        bar.Controls.Add(btnSave);

        root.Controls.Add(row1, 0, 0);
        root.Controls.Add(UiKit.LabeledField("一句话摘要（注入绑定规范清单）", txtSummary, 770), 0, 1);
        root.Controls.Add(UiKit.SectionTitle("规范正文（Markdown，含 ## 机器校验项）"), 0, 2);
        root.Controls.Add(txtBody, 0, 3);
        root.Controls.Add(bar, 0, 4);
        dlg.Controls.Add(root);

        if (dlg.ShowDialog(_shell) == DialogResult.OK)
        {
            _shell.Notify($"规范 {id} 已保存");
            await RefreshPageAsync();
        }
    }

    private async Task ShowSublibrariesDialogAsync()
    {
        if (!await _shell.EnsureServiceRunningWithPromptAsync()) return;
        var subs = await _api.GetAsync("/admin/resources/sublibraries") as JsonArray;
        using var dlg = UiKit.DialogShell("五维规范子库（面向用户的提问与分类口径）", 760, 560);
        var tabs = new TabControl { Dock = DockStyle.Fill, Font = UiKit.FontRegular };
        if (subs != null)
        {
            foreach (var s in subs)
            {
                var pfx = UiKit.S(s, "prefix");
                var tp = new TabPage($"{pfx} · {UiKit.S(s, "name")}") { Padding = new Padding(12), BackColor = Color.White };
                var detail = await _api.GetAsync("/admin/resources/sublibraries/" + Uri.EscapeDataString(pfx));
                var text = $"面向用户的核心提问：{UiKit.S(detail, "query")}\r\n" + new string('-', 50) + "\r\n"
                    + UiKit.S(detail, "body").Replace("\r\n", "\n").Replace("\n", "\r\n");
                tp.Controls.Add(UiKit.MultiLineInput(text, 420, readOnly: true));
                tabs.TabPages.Add(tp);
            }
        }
        dlg.Controls.Add(tabs);
        dlg.ShowDialog(_shell);
    }

    private sealed record StandardRow(string Id, string Name, string Applies, string CheckCount, string Summary, JsonNode Raw);
}

/// <summary>页 6：技能库 / 元方法管理（完整对齐 Web AdminSkills.vue）。</summary>
public sealed class SkillsAdminPage : IAdminPage
{
    private readonly LauncherOps _ops;
    private readonly AdminApiClient _api;
    private readonly MainForm _shell;
    private readonly Panel _root;
    private readonly ComboBox _cboPrefix;
    private readonly TextBox _txtSearch;
    private readonly DataGridView _grid;
    private readonly TextBox _txtPreview;

    public Control View => _root;

    public SkillsAdminPage(LauncherOps ops, AdminApiClient api, MainForm shell)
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
        bar.Controls.Add(UiKit.PageTitle("技能库（元方法）管理"));

        _cboPrefix = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 140, Margin = new Padding(4, 3, 8, 0) };
        _cboPrefix.Items.AddRange(new object[]
        {
            new ComboOption("", "全部分类"),
            new ComboOption("G", "G · 获取"),
            new ComboOption("R", "R · 阅读"),
            new ComboOption("A", "A · 分析"),
            new ComboOption("W", "W · 生成"),
            new ComboOption("Q", "Q · 检查"),
        });
        _cboPrefix.SelectedIndex = 0;
        _cboPrefix.SelectedIndexChanged += async (_, _) => await RefreshPageAsync();

        _txtSearch = UiKit.Input("", 220);
        _txtSearch.PlaceholderText = "搜索名称/分类/摘要…";
        _txtSearch.Margin = new Padding(0, 3, 8, 0);
        var btnSearch = UiKit.Btn("查询", minWidth: 72);
        var btnEdit = UiKit.PrimaryBtn("编辑选中技能", 124);
        var btnRefresh = UiKit.Btn("刷新", minWidth: 72);

        btnSearch.Click += async (_, _) => await RefreshPageAsync();
        _txtSearch.KeyDown += async (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; await RefreshPageAsync(); } };
        btnEdit.Click += async (_, _) => { if (Selected() is { } s) await OpenEditorAsync(s); };
        btnRefresh.Click += async (_, _) => await RefreshPageAsync();

        bar.Controls.AddRange(new Control[] { _cboPrefix, _txtSearch, btnSearch, btnEdit, btnRefresh });
        layout.Controls.Add(bar, 0, 0);
        layout.Controls.Add(UiKit.MutedLabel("元方法定义“怎么做”，Agent 绑定技能编号后可通过 read_skill 按需分页读取具体步骤。"), 0, 1);

        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical, SplitterDistance = 580 };
        var leftCard = UiKit.Card(new Padding(1));
        leftCard.Dock = DockStyle.Fill;
        _grid = UiKit.Grid(
            ("编号", "Id", 14),
            ("名称", "Name", 26),
            ("分类", "Category", 16),
            ("输入输出", "Io", 20),
            ("摘要", "Summary", 34));
        _grid.SelectionChanged += async (_, _) => await LoadPreviewAsync();
        _grid.CellDoubleClick += async (_, e) => { if (e.RowIndex >= 0 && Selected() is { } s) await OpenEditorAsync(s); };
        leftCard.Controls.Add(_grid);

        var rightCard = UiKit.Card(new Padding(10));
        rightCard.Dock = DockStyle.Fill;
        var rightLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        rightLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rightLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        rightLayout.Controls.Add(UiKit.SectionTitle("技能方法全文预览"), 0, 0);
        _txtPreview = UiKit.MultiLineInput("选择左侧一条技能查看正文…", 400, mono: true, readOnly: true);
        rightLayout.Controls.Add(_txtPreview, 0, 1);
        rightCard.Controls.Add(rightLayout);

        split.Panel1.Controls.Add(leftCard);
        split.Panel2.Controls.Add(rightCard);
        layout.Controls.Add(split, 0, 2);

        _root.Controls.Add(layout);
    }

    private JsonNode? Selected() =>
        _grid.CurrentRow?.DataBoundItem is SkillRow r ? r.Raw : null;

    public async Task RefreshPageAsync()
    {
        if (_shell.LastStatus is { Healthy: false })
        {
            _grid.DataSource = new List<SkillRow>();
            return;
        }
        try
        {
            var p = new List<string>();
            var pfx = (_cboPrefix.SelectedItem as ComboOption)?.Id ?? "";
            if (!string.IsNullOrEmpty(pfx)) p.Add("prefix=" + Uri.EscapeDataString(pfx));
            if (!string.IsNullOrWhiteSpace(_txtSearch.Text)) p.Add("q=" + Uri.EscapeDataString(_txtSearch.Text.Trim()));
            var url = "/admin/resources/skills" + (p.Count > 0 ? "?" + string.Join("&", p) : "");

            var arr = await _api.GetAsync(url) as JsonArray;
            var list = arr?.Where(x => x != null).Select(x => x!).ToList() ?? new();
            _grid.DataSource = list.Select(s => new SkillRow(
                UiKit.S(s, "id"),
                UiKit.S(s, "name"),
                UiKit.S(s, "category"),
                UiKit.S(s, "io"),
                UiKit.S(s, "summary"),
                s)).ToList();
            await LoadPreviewAsync();
        }
        catch (Exception ex) { _shell.Notify(ex.Message, true); }
    }

    private async Task LoadPreviewAsync()
    {
        var s = Selected();
        if (s == null) { _txtPreview.Text = ""; return; }
        try
        {
            var id = UiKit.S(s, "id");
            var d = await _api.GetAsync("/admin/resources/skills/" + Uri.EscapeDataString(id));
            _txtPreview.Text = ($"【{id}】{UiKit.S(d, "name")}（{UiKit.S(d, "category")}）\n输入输出：{UiKit.S(d, "io")}\n摘要：{UiKit.S(d, "summary")}\n"
                + new string('-', 56) + "\n" + UiKit.S(d, "body")).Replace("\r\n", "\n").Replace("\n", "\r\n");
        }
        catch (Exception ex) { _txtPreview.Text = ex.Message; }
    }

    private async Task OpenEditorAsync(JsonNode item)
    {
        if (!await _shell.EnsureServiceRunningWithPromptAsync()) return;
        var id = UiKit.S(item, "id");
        var detail = await _api.GetAsync("/admin/resources/skills/" + Uri.EscapeDataString(id));

        using var dlg = UiKit.DialogShell($"编辑技能：{id}", 800, 650);
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16), ColumnCount = 1, RowCount = 5 };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var row1 = new FlowLayoutPanel { AutoSize = true };
        var txtName = UiKit.Input(UiKit.S(detail, "name"), 360);
        var txtCat = UiKit.Input(UiKit.S(detail, "category"), 360);
        row1.Controls.Add(UiKit.LabeledField("技能名称 *", txtName, 372));
        row1.Controls.Add(UiKit.LabeledField("分类", txtCat, 372));

        var row2 = new FlowLayoutPanel { AutoSize = true };
        var txtIo = UiKit.Input(UiKit.S(detail, "io"), 360);
        var txtSummary = UiKit.Input(UiKit.S(detail, "summary"), 360);
        row2.Controls.Add(UiKit.LabeledField("输入输出说明", txtIo, 372));
        row2.Controls.Add(UiKit.LabeledField("摘要", txtSummary, 372));

        var txtBody = UiKit.MultiLineInput(UiKit.S(detail, "body").Replace("\r\n", "\n").Replace("\n", "\r\n"), 360, mono: true);

        var bar = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Bottom, Margin = new Padding(0, 8, 0, 0) };
        var btnSave = UiKit.PrimaryBtn("保存技能", 120);
        var btnCancel = UiKit.Btn("取消", minWidth: 80);
        btnCancel.Click += (_, _) => dlg.Close();
        btnSave.Click += async (_, _) =>
        {
            btnSave.Enabled = false;
            try
            {
                await _api.PutAsync("/admin/resources/skills/" + Uri.EscapeDataString(id), new
                {
                    name = txtName.Text.Trim(),
                    category = txtCat.Text.Trim(),
                    io = txtIo.Text.Trim(),
                    summary = txtSummary.Text.Trim(),
                    body = txtBody.Text.Replace("\r\n", "\n"),
                });
                dlg.DialogResult = DialogResult.OK;
                dlg.Close();
            }
            catch (Exception ex) { MessageBox.Show(dlg, ex.Message, "保存失败", MessageBoxButtons.OK, MessageBoxIcon.Error); }
            finally { btnSave.Enabled = true; }
        };
        bar.Controls.Add(btnCancel);
        bar.Controls.Add(btnSave);

        root.Controls.Add(row1, 0, 0);
        root.Controls.Add(row2, 0, 1);
        root.Controls.Add(UiKit.SectionTitle("正文（Markdown）"), 0, 2);
        root.Controls.Add(txtBody, 0, 3);
        root.Controls.Add(bar, 0, 4);
        dlg.Controls.Add(root);

        if (dlg.ShowDialog(_shell) == DialogResult.OK)
        {
            _shell.Notify($"技能 {id} 已保存");
            await RefreshPageAsync();
        }
    }

    private sealed record SkillRow(string Id, string Name, string Category, string Io, string Summary, JsonNode Raw);
}

/// <summary>页 7：性格库 (Soul) 四正交轴管理（完整对齐 Web AdminSouls.vue）。</summary>
public sealed class SoulsAdminPage : IAdminPage
{
    private readonly LauncherOps _ops;
    private readonly AdminApiClient _api;
    private readonly MainForm _shell;
    private readonly Panel _root;
    private readonly ComboBox _cboAxis;
    private readonly DataGridView _grid;
    private readonly TextBox _txtPreview;
    private List<JsonNode> _all = new();

    public Control View => _root;

    public SoulsAdminPage(LauncherOps ops, AdminApiClient api, MainForm shell)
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
        bar.Controls.Add(UiKit.PageTitle("性格库 (Soul) 管理"));

        _cboAxis = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 150, Margin = new Padding(4, 3, 8, 0) };
        _cboAxis.Items.AddRange(new object[]
        {
            new ComboOption("", "全部性格轴"),
            new ComboOption("drive", "驱动轴 (drive)"),
            new ComboOption("style", "风格轴 (style)"),
            new ComboOption("risk", "风险轴 (risk)"),
            new ComboOption("free", "自由轴 (free)"),
        });
        _cboAxis.SelectedIndex = 0;
        _cboAxis.SelectedIndexChanged += (_, _) => BindFiltered();

        var btnAdd = UiKit.PrimaryBtn("+ 新增性格", 112);
        var btnEdit = UiKit.Btn("编辑性格", minWidth: 96);
        var btnToggle = UiKit.Btn("启用 / 停用", minWidth: 100);
        var btnDel = UiKit.DangerBtn("删除", 76);
        var btnRefresh = UiKit.Btn("刷新", minWidth: 72);

        btnAdd.Click += async (_, _) => await OpenEditorAsync(null);
        btnEdit.Click += async (_, _) => { if (Selected() is { } s) await OpenEditorAsync(s); };
        btnToggle.Click += async (_, _) =>
        {
            if (Selected() is not { } s) return;
            if (!await _shell.EnsureServiceRunningWithPromptAsync()) return;
            try
            {
                await _api.PutAsync("/admin/resources/souls/" + Uri.EscapeDataString(UiKit.S(s, "id")), new
                {
                    name = UiKit.S(s, "name"),
                    axis = UiKit.S(s, "axis"),
                    summary = UiKit.S(s, "summary"),
                    content = UiKit.S(s, "content"),
                    enabled = !UiKit.B(s, "enabled", true),
                });
                await RefreshPageAsync();
            }
            catch (Exception ex) { MessageBox.Show(_shell, ex.Message); }
        };
        btnDel.Click += async (_, _) =>
        {
            if (Selected() is not { } s) return;
            if (!await _shell.EnsureServiceRunningWithPromptAsync()) return;
            if (MessageBox.Show(_shell, $"确认删除性格条目「{UiKit.S(s, "name")}」？", "确认删除", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            try { await _api.DeleteAsync("/admin/resources/souls/" + Uri.EscapeDataString(UiKit.S(s, "id"))); await RefreshPageAsync(); }
            catch (Exception ex) { MessageBox.Show(_shell, ex.Message); }
        };
        btnRefresh.Click += async (_, _) => await RefreshPageAsync();

        bar.Controls.AddRange(new Control[] { _cboAxis, btnAdd, btnEdit, btnToggle, btnDel, btnRefresh });
        layout.Controls.Add(bar, 0, 0);
        layout.Controls.Add(UiKit.MutedLabel("性格是每轮对话常驻生效的行为倾向；同一正交轴在一个 Agent 上只能绑定一条（同轴互斥）。"), 0, 1);

        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical, SplitterDistance = 600 };
        var leftCard = UiKit.Card(new Padding(1));
        leftCard.Dock = DockStyle.Fill;
        _grid = UiKit.Grid(
            ("编号", "Id", 18),
            ("名称", "Name", 22),
            ("性格轴", "AxisLabel", 14),
            ("来源", "Source", 12),
            ("状态", "Status", 12),
            ("摘要", "Summary", 32));
        _grid.SelectionChanged += (_, _) =>
        {
            var s = Selected();
            _txtPreview.Text = s == null ? "" : UiKit.S(s, "content").Replace("\r\n", "\n").Replace("\n", "\r\n");
        };
        _grid.CellDoubleClick += async (_, e) => { if (e.RowIndex >= 0 && Selected() is { } s) await OpenEditorAsync(s); };
        leftCard.Controls.Add(_grid);

        var rightCard = UiKit.Card(new Padding(10));
        rightCard.Dock = DockStyle.Fill;
        var rl = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        rl.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rl.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        rl.Controls.Add(UiKit.SectionTitle("性格提示词全文"), 0, 0);
        _txtPreview = UiKit.MultiLineInput("", 360, readOnly: true);
        rl.Controls.Add(_txtPreview, 0, 1);
        rightCard.Controls.Add(rl);

        split.Panel1.Controls.Add(leftCard);
        split.Panel2.Controls.Add(rightCard);
        layout.Controls.Add(split, 0, 2);
        _root.Controls.Add(layout);
    }

    private JsonNode? Selected() =>
        _grid.CurrentRow?.DataBoundItem is SoulRow r ? r.Raw : null;

    private void BindFiltered()
    {
        var axis = (_cboAxis.SelectedItem as ComboOption)?.Id ?? "";
        var filtered = string.IsNullOrEmpty(axis)
            ? _all
            : _all.Where(x => UiKit.S(x, "axis").Equals(axis, StringComparison.OrdinalIgnoreCase)).ToList();

        _grid.DataSource = filtered.Select(s => new SoulRow(
            UiKit.S(s, "id"),
            UiKit.S(s, "name"),
            UiKit.S(s, "axisLabel", UiKit.S(s, "axis")),
            UiKit.S(s, "source") switch { "builtin" => "内置", "user" => "自建", var v => v } + (UiKit.B(s, "edited") ? "·已改" : ""),
            UiKit.B(s, "enabled", true) ? "启用" : "停用",
            UiKit.S(s, "summary"),
            s)).ToList();
    }

    public async Task RefreshPageAsync()
    {
        if (_shell.LastStatus is { Healthy: false })
        {
            _grid.DataSource = new List<SoulRow>();
            return;
        }
        try
        {
            var arr = await _api.GetAsync("/admin/resources/souls") as JsonArray;
            _all = arr?.Where(x => x != null).Select(x => x!).ToList() ?? new();
            BindFiltered();
        }
        catch (Exception ex) { _shell.Notify(ex.Message, true); }
    }

    private async Task OpenEditorAsync(JsonNode? editing)
    {
        if (!await _shell.EnsureServiceRunningWithPromptAsync()) return;
        using var dlg = UiKit.DialogShell(editing == null ? "新增性格条目" : $"编辑性格：{UiKit.S(editing, "id")}", 700, 560);
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16), ColumnCount = 1, RowCount = 5 };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var row1 = new FlowLayoutPanel { AutoSize = true };
        var txtName = UiKit.Input(UiKit.S(editing, "name"), 360);
        var cbAxis = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 200 };
        cbAxis.Items.AddRange(new object[]
        {
            new ComboOption("drive", "驱动 (drive)"),
            new ComboOption("style", "风格 (style)"),
            new ComboOption("risk", "风险 (risk)"),
            new ComboOption("free", "自由 (free)"),
        });
        var curAx = UiKit.S(editing, "axis", "drive");
        for (var i = 0; i < cbAxis.Items.Count; i++)
            if (cbAxis.Items[i] is ComboOption o && o.Id == curAx) cbAxis.SelectedIndex = i;
        if (cbAxis.SelectedIndex < 0) cbAxis.SelectedIndex = 0;
        row1.Controls.Add(UiKit.LabeledField("名称 *", txtName, 380));
        row1.Controls.Add(UiKit.LabeledField("性格轴", cbAxis, 220));

        var txtSummary = UiKit.Input(UiKit.S(editing, "summary"), 620);
        var chkEnabled = new CheckBox { Text = "启用该性格条目", Checked = UiKit.B(editing, "enabled", true), AutoSize = true };
        var txtContent = UiKit.MultiLineInput(UiKit.S(editing, "content").Replace("\r\n", "\n").Replace("\n", "\r\n"), 280);

        var bar = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Bottom, Margin = new Padding(0, 8, 0, 0) };
        var btnSave = UiKit.PrimaryBtn("保存", 104);
        var btnCancel = UiKit.Btn("取消", minWidth: 80);
        btnCancel.Click += (_, _) => dlg.Close();
        btnSave.Click += async (_, _) =>
        {
            btnSave.Enabled = false;
            try
            {
                var body = new
                {
                    name = txtName.Text.Trim(),
                    axis = (cbAxis.SelectedItem as ComboOption)?.Id ?? "drive",
                    summary = txtSummary.Text.Trim(),
                    content = txtContent.Text.Replace("\r\n", "\n"),
                    enabled = chkEnabled.Checked,
                };
                if (editing == null)
                    await _api.PostAsync("/admin/resources/souls", body);
                else
                    await _api.PutAsync("/admin/resources/souls/" + Uri.EscapeDataString(UiKit.S(editing, "id")), body);
                dlg.DialogResult = DialogResult.OK;
                dlg.Close();
            }
            catch (Exception ex) { MessageBox.Show(dlg, ex.Message, "保存失败", MessageBoxButtons.OK, MessageBoxIcon.Error); }
            finally { btnSave.Enabled = true; }
        };
        bar.Controls.Add(btnCancel);
        bar.Controls.Add(btnSave);

        root.Controls.Add(row1, 0, 0);
        root.Controls.Add(UiKit.LabeledField("摘要", txtSummary, 640), 0, 1);
        root.Controls.Add(chkEnabled, 0, 2);
        root.Controls.Add(txtContent, 0, 3);
        root.Controls.Add(bar, 0, 4);
        dlg.Controls.Add(root);

        if (dlg.ShowDialog(_shell) == DialogResult.OK)
        {
            _shell.Notify("性格条目已保存");
            await RefreshPageAsync();
        }
    }

    private sealed record SoulRow(string Id, string Name, string AxisLabel, string Source, string Status, string Summary, JsonNode Raw);
}

/// <summary>页 8：组合库管理（完整对齐 Web AdminCombinations.vue，含方法序列排序与规范多选）。</summary>
public sealed class CombinationsAdminPage : IAdminPage
{
    private readonly LauncherOps _ops;
    private readonly AdminApiClient _api;
    private readonly MainForm _shell;
    private readonly Panel _root;
    private readonly TextBox _txtSearch;
    private readonly DataGridView _grid;

    public Control View => _root;

    public CombinationsAdminPage(LauncherOps ops, AdminApiClient api, MainForm shell)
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
        bar.Controls.Add(UiKit.PageTitle("组合库管理"));
        _txtSearch = UiKit.Input("", 240);
        _txtSearch.PlaceholderText = "搜索名称 / 场景 / 触发词…";
        _txtSearch.Margin = new Padding(6, 3, 8, 0);
        var btnSearch = UiKit.Btn("查询", minWidth: 72);
        var btnEdit = UiKit.PrimaryBtn("编辑选中组合", 124);
        var btnRefresh = UiKit.Btn("刷新", minWidth: 72);

        btnSearch.Click += async (_, _) => await RefreshPageAsync();
        _txtSearch.KeyDown += async (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; await RefreshPageAsync(); } };
        btnEdit.Click += async (_, _) => { if (Selected() is { } c) await OpenEditorAsync(c); };
        btnRefresh.Click += async (_, _) => await RefreshPageAsync();

        bar.Controls.AddRange(new Control[] { _txtSearch, btnSearch, btnEdit, btnRefresh });
        layout.Controls.Add(bar, 0, 0);
        layout.Controls.Add(UiKit.MutedLabel("组合把「触发词 → 有序方法序列 → 适用规范集合」固定为标准工作流，供总管与专项 Agent 直接调用。"), 0, 1);

        var card = UiKit.Card(new Padding(1));
        card.Dock = DockStyle.Fill;
        _grid = UiKit.Grid(
            ("编号", "Code", 10),
            ("组合名称", "Name", 18),
            ("适用场景", "Scene", 22),
            ("触发词", "Triggers", 18),
            ("方法序列（按执行顺序）", "Methods", 22),
            ("绑定规范", "Standards", 18));
        _grid.CellDoubleClick += async (_, e) => { if (e.RowIndex >= 0 && Selected() is { } c) await OpenEditorAsync(c); };
        card.Controls.Add(_grid);
        layout.Controls.Add(card, 0, 2);

        _root.Controls.Add(layout);
    }

    private JsonNode? Selected() =>
        _grid.CurrentRow?.DataBoundItem is ComboRow r ? r.Raw : null;

    public async Task RefreshPageAsync()
    {
        if (_shell.LastStatus is { Healthy: false })
        {
            _grid.DataSource = new List<ComboRow>();
            return;
        }
        try
        {
            var q = string.IsNullOrWhiteSpace(_txtSearch.Text) ? "" : "?q=" + Uri.EscapeDataString(_txtSearch.Text.Trim());
            var arr = await _api.GetAsync("/admin/resources/combinations" + q) as JsonArray;
            var list = arr?.Where(x => x != null).Select(x => x!).ToList() ?? new();
            _grid.DataSource = list.Select(x => new ComboRow(
                UiKit.S(x, "code"),
                UiKit.S(x, "name"),
                UiKit.S(x, "scene"),
                string.Join("、", UiKit.StrList(x, "triggers")),
                string.Join(" → ", UiKit.StrList(x, "methods")),
                string.Join("、", UiKit.StrList(x, "standards")),
                x)).ToList();
        }
        catch (Exception ex) { _shell.Notify(ex.Message, true); }
    }

    private async Task OpenEditorAsync(JsonNode item)
    {
        if (!await _shell.EnsureServiceRunningWithPromptAsync()) return;
        var code = UiKit.S(item, "code");
        var skills = (await _api.GetAsync("/admin/resources/skills") as JsonArray)?.Where(x => x != null).Select(x => x!).ToList() ?? new();
        var stds = (await _api.GetAsync("/admin/resources/standards") as JsonArray)?.Where(x => x != null).Select(x => x!).ToList() ?? new();

        using var dlg = UiKit.DialogShell($"编辑工作流组合：{code}", 840, 640);
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16), ColumnCount = 1, RowCount = 4 };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var row1 = new FlowLayoutPanel { AutoSize = true };
        var txtName = UiKit.Input(UiKit.S(item, "name"), 360);
        var txtScene = UiKit.Input(UiKit.S(item, "scene"), 400);
        row1.Controls.Add(UiKit.LabeledField("名称 *", txtName, 376));
        row1.Controls.Add(UiKit.LabeledField("适用场景", txtScene, 412));

        var txtTriggers = UiKit.Input(string.Join("，", UiKit.StrList(item, "triggers")), 780);

        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical, SplitterDistance = 420 };

        // 左：有序方法序列管理（可选池 + 已选序列 + 上移/下移/移除）
        var mPanel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(0, 0, 6, 0) };
        mPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        mPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        mPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        mPanel.Controls.Add(UiKit.SectionTitle("方法序列（按自上而下顺序执行）"), 0, 0);

        var skillMap = skills.ToDictionary(s => UiKit.S(s, "id"), s => $"{UiKit.S(s, "id")} {UiKit.S(s, "name")}", StringComparer.OrdinalIgnoreCase);
        var lstMethods = new ListBox { Dock = DockStyle.Fill, Font = UiKit.FontRegular, BorderStyle = BorderStyle.FixedSingle };
        foreach (var mid in UiKit.StrList(item, "methods"))
            lstMethods.Items.Add(new ComboOption(mid, skillMap.TryGetValue(mid, out var lbl) ? lbl : mid));

        var addMethodRow = new FlowLayoutPanel { AutoSize = true, WrapContents = true };
        var cboAddSkill = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 210 };
        foreach (var s in skills)
            cboAddSkill.Items.Add(new ComboOption(UiKit.S(s, "id"), $"{UiKit.S(s, "id")} {UiKit.S(s, "name")}"));
        if (cboAddSkill.Items.Count > 0) cboAddSkill.SelectedIndex = 0;

        var btnAddM = UiKit.Btn("+ 加入", minWidth: 68, height: 28);
        var btnUpM = UiKit.Btn("↑", minWidth: 38, height: 28);
        var btnDownM = UiKit.Btn("↓", minWidth: 38, height: 28);
        var btnRemM = UiKit.Btn("移除", minWidth: 58, height: 28);

        btnAddM.Click += (_, _) =>
        {
            if (cboAddSkill.SelectedItem is ComboOption opt)
            {
                for (var i = 0; i < lstMethods.Items.Count; i++)
                    if (lstMethods.Items[i] is ComboOption e && e.Id == opt.Id) return;
                lstMethods.Items.Add(opt);
            }
        };
        btnUpM.Click += (_, _) =>
        {
            var idx = lstMethods.SelectedIndex;
            if (idx > 0 && lstMethods.Items[idx] is { } v) { lstMethods.Items.RemoveAt(idx); lstMethods.Items.Insert(idx - 1, v); lstMethods.SelectedIndex = idx - 1; }
        };
        btnDownM.Click += (_, _) =>
        {
            var idx = lstMethods.SelectedIndex;
            if (idx >= 0 && idx < lstMethods.Items.Count - 1 && lstMethods.Items[idx] is { } v) { lstMethods.Items.RemoveAt(idx); lstMethods.Items.Insert(idx + 1, v); lstMethods.SelectedIndex = idx + 1; }
        };
        btnRemM.Click += (_, _) => { if (lstMethods.SelectedIndex >= 0) lstMethods.Items.RemoveAt(lstMethods.SelectedIndex); };

        addMethodRow.Controls.AddRange(new Control[] { cboAddSkill, btnAddM, btnUpM, btnDownM, btnRemM });
        mPanel.Controls.Add(addMethodRow, 0, 1);
        mPanel.Controls.Add(lstMethods, 0, 2);

        // 右：适用规范勾选
        var sPanel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Padding = new Padding(6, 0, 0, 0) };
        sPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        sPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        sPanel.Controls.Add(UiKit.SectionTitle("适用规范集合"), 0, 0);
        var clbStds = new CheckedListBox { Dock = DockStyle.Fill, CheckOnClick = true, BorderStyle = BorderStyle.FixedSingle };
        var curStds = UiKit.StrList(item, "standards").ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var s in stds)
        {
            var sid = UiKit.S(s, "id");
            clbStds.Items.Add(new ComboOption(sid, $"{sid} {UiKit.S(s, "name")}"), curStds.Contains(sid));
        }
        sPanel.Controls.Add(clbStds, 0, 1);

        split.Panel1.Controls.Add(mPanel);
        split.Panel2.Controls.Add(sPanel);

        var bar = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Bottom, Margin = new Padding(0, 8, 0, 0) };
        var btnSave = UiKit.PrimaryBtn("保存组合", 112);
        var btnCancel = UiKit.Btn("取消", minWidth: 80);
        btnCancel.Click += (_, _) => dlg.Close();
        btnSave.Click += async (_, _) =>
        {
            btnSave.Enabled = false;
            try
            {
                var triggers = txtTriggers.Text.Split(new[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var methods = lstMethods.Items.Cast<ComboOption>().Select(x => x.Id).ToList();
                var standards = clbStds.CheckedItems.Cast<ComboOption>().Select(x => x.Id).ToList();
                await _api.PutAsync("/admin/resources/combinations/" + Uri.EscapeDataString(code), new
                {
                    name = txtName.Text.Trim(),
                    scene = txtScene.Text.Trim(),
                    triggers,
                    methods,
                    standards,
                });
                dlg.DialogResult = DialogResult.OK;
                dlg.Close();
            }
            catch (Exception ex) { MessageBox.Show(dlg, ex.Message, "保存失败", MessageBoxButtons.OK, MessageBoxIcon.Error); }
            finally { btnSave.Enabled = true; }
        };
        bar.Controls.Add(btnCancel);
        bar.Controls.Add(btnSave);

        root.Controls.Add(row1, 0, 0);
        root.Controls.Add(UiKit.LabeledField("触发词（逗号分隔）", txtTriggers, 796), 0, 1);
        root.Controls.Add(split, 0, 2);
        root.Controls.Add(bar, 0, 3);
        dlg.Controls.Add(root);

        if (dlg.ShowDialog(_shell) == DialogResult.OK)
        {
            _shell.Notify($"组合 {code} 已保存");
            await RefreshPageAsync();
        }
    }

    private sealed record ComboRow(string Code, string Name, string Scene, string Triggers, string Methods, string Standards, JsonNode Raw);
}
