using System.Drawing;
using System.Text.Json.Nodes;
using System.Windows.Forms;

namespace YGServer.Launcher.Gui;

/// <summary>页 9：账号管理与团队名册管理（完整对齐 Web AdminUsers.vue 与 AdminTeams.vue，并增强下拉选人入册）。</summary>
public sealed class UsersAndTeamsPage : IAdminPage
{
    private readonly LauncherOps _ops;
    private readonly AdminApiClient _api;
    private readonly MainForm _shell;
    private readonly Panel _root;

    private readonly DataGridView _gridUsers;
    private readonly DataGridView _gridTeams;
    private readonly DataGridView _gridRoster;
    private readonly ComboBox _cboAddRosterUser;
    private readonly ComboBox _cboAddRosterRole;
    private readonly Label _lblTeamHint;

    private List<JsonNode> _users = new();
    private List<JsonNode> _teams = new();

    public Control View => _root;

    public UsersAndTeamsPage(LauncherOps ops, AdminApiClient api, MainForm shell)
    {
        _ops = ops;
        _api = api;
        _shell = shell;

        _root = new Panel { Dock = DockStyle.Fill, BackColor = UiKit.PageBg };
        var tabs = new TabControl { Dock = DockStyle.Fill, Font = UiKit.FontRegular };

        // --- Tab 1: 账号管理 ---
        var tabUsers = new TabPage("系统账号管理") { BackColor = UiKit.PageBg, Padding = new Padding(8) };
        var layU = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
        layU.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layU.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layU.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var barU = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true, Margin = new Padding(0, 0, 0, 6) };
        var btnNewUser = UiKit.PrimaryBtn("+ 新建账号", 112);
        var btnToggleUser = UiKit.Btn("启用 / 停用", minWidth: 100);
        var btnResetPw = UiKit.Btn("重置密码", minWidth: 96);
        var btnForceLogout = UiKit.Btn("强制下线", minWidth: 96);
        var btnSwitchRole = UiKit.Btn("切换管理员角色", minWidth: 128);
        var btnSetQuota = UiKit.Btn("修改配额", minWidth: 96);
        var btnRefreshU = UiKit.Btn("刷新", minWidth: 72);

        btnNewUser.Click += async (_, _) => await CreateUserDialogAsync();
        btnToggleUser.Click += async (_, _) =>
        {
            if (SelectedUser() is not { } u || !await _shell.EnsureServiceRunningWithPromptAsync()) return;
            var active = UiKit.S(u, "status") == "active";
            try
            {
                await _api.PostAsync($"/admin/users/{UiKit.S(u, "id")}/{(active ? "disable" : "enable")}");
                await RefreshPageAsync();
            }
            catch (Exception ex) { MessageBox.Show(_shell, ex.Message, "操作失败", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
        btnResetPw.Click += async (_, _) =>
        {
            if (SelectedUser() is not { } u || !await _shell.EnsureServiceRunningWithPromptAsync()) return;
            var given = UiKit.PromptInput(_shell, $"重置密码：{UiKit.S(u, "login")}", "输入新密码（留空直接点确定将自动生成高强度一次性密码）：");
            if (given == null) return;
            try
            {
                var r = await _api.PostAsync($"/admin/users/{UiKit.S(u, "id")}/reset-password", new { password = given.Trim() });
                var gen = UiKit.S(r, "generatedPassword");
                if (!string.IsNullOrEmpty(gen))
                {
                    Clipboard.SetText(gen);
                    MessageBox.Show(_shell, $"账号 {UiKit.S(u, "login")} 的一次性密码（已自动复制到剪贴板）：\n\n{gen}", "密码已重置", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                else _shell.Notify("密码已重置");
            }
            catch (Exception ex) { MessageBox.Show(_shell, ex.Message, "重置失败", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
        btnForceLogout.Click += async (_, _) =>
        {
            if (SelectedUser() is not { } u || !await _shell.EnsureServiceRunningWithPromptAsync()) return;
            await _api.PostAsync($"/admin/users/{UiKit.S(u, "id")}/logout");
            _shell.Notify($"已使账号 {UiKit.S(u, "login")} 的全部会话立即下线");
        };
        btnSwitchRole.Click += async (_, _) =>
        {
            if (SelectedUser() is not { } u || !await _shell.EnsureServiceRunningWithPromptAsync()) return;
            var nextRole = UiKit.S(u, "role") == "admin" ? "user" : "admin";
            try
            {
                await _api.PutAsync($"/admin/users/{UiKit.S(u, "id")}", new { role = nextRole });
                await RefreshPageAsync();
            }
            catch (Exception ex) { MessageBox.Show(_shell, ex.Message, "角色变更被拒绝", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
        btnSetQuota.Click += async (_, _) =>
        {
            if (SelectedUser() is not { } u || !await _shell.EnsureServiceRunningWithPromptAsync()) return;
            var curGb = Math.Round(UiKit.L(u, "quotaBytes") / 1073741824.0, 1).ToString();
            var input = UiKit.PromptInput(_shell, "设置用户磁盘配额", "磁盘配额（GB，输入 0 使用系统默认配额）：", curGb);
            if (input == null || !double.TryParse(input.Trim(), out var gb) || gb < 0) return;
            await _api.PutAsync($"/admin/users/{UiKit.S(u, "id")}", new { quotaBytes = (long)Math.Round(gb * 1073741824) });
            await RefreshPageAsync();
        };
        btnRefreshU.Click += async (_, _) => await RefreshPageAsync();

        barU.Controls.AddRange(new Control[] { btnNewUser, btnToggleUser, btnResetPw, btnForceLogout, btnSwitchRole, btnSetQuota, btnRefreshU });
        layU.Controls.Add(barU, 0, 0);
        layU.Controls.Add(UiKit.MutedLabel("停用账号将立即吊销该用户所有登录会话并取消其在途运行任务；系统保留至少一名活跃管理员。"), 0, 1);

        var cardU = UiKit.Card(new Padding(1));
        cardU.Dock = DockStyle.Fill;
        _gridUsers = UiKit.Grid(
            ("登录名", "Login", 18),
            ("显示名", "DisplayName", 18),
            ("系统角色", "Role", 12),
            ("状态", "Status", 10),
            ("已用空间 / 配额", "Quota", 20),
            ("账号 ID (GUID)", "Id", 26));
        cardU.Controls.Add(_gridUsers);
        layU.Controls.Add(cardU, 0, 2);
        tabUsers.Controls.Add(layU);

        // --- Tab 2: 团队与名册管理 ---
        var tabTeams = new TabPage("团队与共享项目名册") { BackColor = UiKit.PageBg, Padding = new Padding(8) };
        var layT = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        layT.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layT.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        _lblTeamHint = UiKit.MutedLabel("名册决定谁有资格被加入该团队的共享项目；需在「监控·参数·审计 → 系统参数」开启“启用共享项目”总开关。");
        layT.Controls.Add(_lblTeamHint, 0, 0);

        var splitT = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical, SplitterDistance = 470 };

        // 左：团队列表
        var leftTeam = UiKit.Card(new Padding(10));
        leftTeam.Dock = DockStyle.Fill;
        var lt = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        lt.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        lt.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var barTeam = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Margin = new Padding(0, 0, 0, 6) };
        var btnNewTeam = UiKit.PrimaryBtn("+ 新建团队", 104, 30);
        var btnRenameTeam = UiKit.Btn("改名", minWidth: 68, height: 30);
        var btnArchiveTeam = UiKit.Btn("归档 / 恢复", minWidth: 96, height: 30);

        btnNewTeam.Click += async (_, _) =>
        {
            if (!await _shell.EnsureServiceRunningWithPromptAsync()) return;
            var name = UiKit.PromptInput(_shell, "新建团队", "请输入团队名称：");
            if (string.IsNullOrWhiteSpace(name)) return;
            try { await _api.PostAsync("/admin/teams", new { name = name.Trim() }); await RefreshPageAsync(); }
            catch (Exception ex) { MessageBox.Show(_shell, ex.Message, "创建团队失败", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
        btnRenameTeam.Click += async (_, _) =>
        {
            if (SelectedTeam() is not { } t || !await _shell.EnsureServiceRunningWithPromptAsync()) return;
            var name = UiKit.PromptInput(_shell, "修改团队名称", "团队新名称：", UiKit.S(t, "name"));
            if (string.IsNullOrWhiteSpace(name)) return;
            try { await _api.PatchAsync($"/admin/teams/{UiKit.S(t, "id")}", new { name = name.Trim() }); await RefreshPageAsync(); }
            catch (Exception ex) { MessageBox.Show(_shell, ex.Message); }
        };
        btnArchiveTeam.Click += async (_, _) =>
        {
            if (SelectedTeam() is not { } t || !await _shell.EnsureServiceRunningWithPromptAsync()) return;
            var arch = UiKit.S(t, "status") != "archived";
            try { await _api.PatchAsync($"/admin/teams/{UiKit.S(t, "id")}", new { archived = arch }); await RefreshPageAsync(); }
            catch (Exception ex) { MessageBox.Show(_shell, ex.Message); }
        };
        barTeam.Controls.AddRange(new Control[] { btnNewTeam, btnRenameTeam, btnArchiveTeam });
        lt.Controls.Add(barTeam, 0, 0);

        _gridTeams = UiKit.Grid(
            ("团队名称", "Name", 45),
            ("在册人数", "MemberCount", 25),
            ("状态", "Status", 30));
        _gridTeams.SelectionChanged += async (_, _) => await LoadRosterAsync();
        lt.Controls.Add(_gridTeams, 0, 1);
        leftTeam.Controls.Add(lt);

        // 右：名册成员
        var rightRoster = UiKit.Card(new Padding(10));
        rightRoster.Dock = DockStyle.Fill;
        var rt = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
        rt.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rt.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rt.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        rt.Controls.Add(UiKit.SectionTitle("选中团队名册成员"), 0, 0);
        var addRosterRow = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Margin = new Padding(0, 2, 0, 8) };
        _cboAddRosterUser = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 220, Margin = new Padding(0, 2, 8, 0) };
        _cboAddRosterRole = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 140, Margin = new Padding(0, 2, 8, 0) };
        _cboAddRosterRole.Items.AddRange(new object[]
        {
            new ComboOption("member", "普通成员"),
            new ComboOption("lead", "团队长"),
            new ComboOption("owner", "团队负责人"),
        });
        _cboAddRosterRole.SelectedIndex = 0;

        var btnAddMember = UiKit.PrimaryBtn("+ 加入名册", 104, 30);
        var btnRemoveMember = UiKit.DangerBtn("移出选中成员", 116, 30);

        btnAddMember.Click += async (_, _) =>
        {
            if (SelectedTeam() is not { } t || _cboAddRosterUser.SelectedItem is not ComboOption uOpt) return;
            var rOpt = _cboAddRosterRole.SelectedItem as ComboOption;
            try
            {
                await _api.PostAsync($"/admin/teams/{UiKit.S(t, "id")}/roster", new { userId = uOpt.Id, role = rOpt?.Id ?? "member" });
                await RefreshPageAsync();
            }
            catch (Exception ex) { MessageBox.Show(_shell, ex.Message, "加入名册失败", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
        btnRemoveMember.Click += async (_, _) =>
        {
            if (SelectedTeam() is not { } t || _gridRoster.CurrentRow?.DataBoundItem is not RosterRow r) return;
            if (MessageBox.Show(_shell, $"确认把「{r.User}」移出团队名册？", "移出成员", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            try
            {
                await _api.DeleteAsync($"/admin/teams/{UiKit.S(t, "id")}/roster/{r.UserId}");
                await RefreshPageAsync();
            }
            catch (Exception ex) { MessageBox.Show(_shell, ex.Message); }
        };

        addRosterRow.Controls.AddRange(new Control[] { _cboAddRosterUser, _cboAddRosterRole, btnAddMember, btnRemoveMember });
        rt.Controls.Add(addRosterRow, 0, 1);

        _gridRoster = UiKit.Grid(
            ("成员账号", "User", 35),
            ("团队资格", "Role", 25),
            ("名册状态", "Status", 20),
            ("变更人", "ChangedBy", 20));
        rt.Controls.Add(_gridRoster, 0, 2);
        rightRoster.Controls.Add(rt);

        splitT.Panel1.Controls.Add(leftTeam);
        splitT.Panel2.Controls.Add(rightRoster);
        layT.Controls.Add(splitT, 0, 1);
        tabTeams.Controls.Add(layT);

        tabs.TabPages.Add(tabUsers);
        tabs.TabPages.Add(tabTeams);
        _root.Controls.Add(tabs);
    }

    private JsonNode? SelectedUser() => _gridUsers.CurrentRow?.DataBoundItem is UserRow r ? r.Raw : null;
    private JsonNode? SelectedTeam() => _gridTeams.CurrentRow?.DataBoundItem is TeamRow r ? r.Raw : null;

    public async Task RefreshPageAsync()
    {
        if (_shell.LastStatus is { Healthy: false })
        {
            _gridUsers.DataSource = new List<UserRow>();
            _gridTeams.DataSource = new List<TeamRow>();
            _gridRoster.DataSource = new List<RosterRow>();
            return;
        }

        try
        {
            var uArr = await _api.GetAsync("/admin/users") as JsonArray;
            _users = uArr?.Where(x => x != null).Select(x => x!).ToList() ?? new();
            _gridUsers.DataSource = _users.Select(u =>
            {
                var used = UiKit.FmtBytes(UiKit.L(u, "usedBytes"));
                var quota = UiKit.L(u, "quotaBytes") > 0 ? UiKit.FmtBytes(UiKit.L(u, "quotaBytes")) : "系统默认";
                return new UserRow(
                    UiKit.S(u, "login"),
                    UiKit.S(u, "displayName"),
                    UiKit.S(u, "role") == "admin" ? "管理员" : "普通用户",
                    UiKit.S(u, "status") == "active" ? "正常" : "已停用",
                    $"{used} / {quota}",
                    UiKit.S(u, "id"),
                    u);
            }).ToList();

            _cboAddRosterUser.Items.Clear();
            foreach (var u in _users.Where(x => UiKit.S(x, "status") == "active"))
                _cboAddRosterUser.Items.Add(new ComboOption(UiKit.S(u, "id"), $"{UiKit.S(u, "displayName")} ({UiKit.S(u, "login")})"));
            if (_cboAddRosterUser.Items.Count > 0) _cboAddRosterUser.SelectedIndex = 0;

            try
            {
                var tArr = await _api.GetAsync("/admin/teams") as JsonArray;
                _teams = tArr?.Where(x => x != null).Select(x => x!).ToList() ?? new();
                _lblTeamHint.Text = "名册决定谁有资格被加入该团队的共享项目；团队长资格来自名册（lead / owner）。";
                _gridTeams.DataSource = _teams.Select(t => new TeamRow(
                    UiKit.S(t, "name"),
                    UiKit.I(t, "memberCount") + " 人",
                    UiKit.S(t, "status") == "active" ? "正常" : "已归档",
                    t!)).ToList();
                await LoadRosterAsync();
            }
            catch (Exception te)
            {
                _teams = new();
                _gridTeams.DataSource = new List<TeamRow>();
                _gridRoster.DataSource = new List<RosterRow>();
                _lblTeamHint.Text = $"提示：{te.Message}（可在“监控·参数·审计 → Harness 与系统参数”页勾选“启用共享项目”保存后开启团队管理）";
            }
        }
        catch (Exception ex) { _shell.Notify(ex.Message, true); }
    }

    private async Task LoadRosterAsync()
    {
        if (SelectedTeam() is not { } t) { _gridRoster.DataSource = new List<RosterRow>(); return; }
        try
        {
            var rArr = await _api.GetAsync($"/admin/teams/{UiKit.S(t, "id")}/roster") as JsonArray;
            var list = rArr?.Where(x => x != null).Select(x => x!).ToList() ?? new();
            _gridRoster.DataSource = list.Select(m => new RosterRow(
                $"{UiKit.S(m, "displayName")} ({UiKit.S(m, "login")})",
                UiKit.S(m, "role") switch { "owner" => "团队负责人", "lead" => "团队长", _ => "成员" },
                UiKit.S(m, "status") == "active" ? "在册" : "已移出",
                UiKit.S(m, "changedBy", "—"),
                UiKit.S(m, "userId"))).ToList();
        }
        catch { _gridRoster.DataSource = new List<RosterRow>(); }
    }

    private async Task CreateUserDialogAsync()
    {
        if (!await _shell.EnsureServiceRunningWithPromptAsync()) return;
        using var dlg = UiKit.DialogShell("新建系统账号", 520, 440);
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(18), ColumnCount = 1, RowCount = 2 };
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var form = new FlowLayoutPanel { Dock = DockStyle.Top, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true };
        var txtLogin = UiKit.Input("", 440);
        var txtDisplay = UiKit.Input("", 440);
        var cboRole = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 220 };
        cboRole.Items.AddRange(new object[] { new ComboOption("user", "普通用户"), new ComboOption("admin", "系统管理员") });
        cboRole.SelectedIndex = 0;
        var txtPwd = UiKit.Input("", 440, password: true);
        var numQuota = new NumericUpDown { Minimum = 0, Maximum = 10000, Value = 0, Width = 180 };

        form.Controls.Add(UiKit.LabeledField("登录名 *", txtLogin, 456));
        form.Controls.Add(UiKit.LabeledField("显示姓名", txtDisplay, 456));
        form.Controls.Add(UiKit.LabeledField("系统角色", cboRole, 240));
        form.Controls.Add(UiKit.LabeledField("初始密码（留空则自动生成一次性强密码）", txtPwd, 456));
        form.Controls.Add(UiKit.LabeledField("磁盘配额 GB（0 = 使用系统默认配额）", numQuota, 260));

        var bar = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Bottom };
        var btnOk = UiKit.PrimaryBtn("创建账号", 108);
        var btnCancel = UiKit.Btn("取消", minWidth: 80);
        btnCancel.Click += (_, _) => dlg.Close();
        btnOk.Click += async (_, _) =>
        {
            btnOk.Enabled = false;
            try
            {
                var r = await _api.PostAsync("/admin/users", new
                {
                    login = txtLogin.Text.Trim(),
                    displayName = txtDisplay.Text.Trim(),
                    role = (cboRole.SelectedItem as ComboOption)?.Id ?? "user",
                    password = string.IsNullOrWhiteSpace(txtPwd.Text) ? null : txtPwd.Text.Trim(),
                    quotaBytes = (long)numQuota.Value * 1073741824L,
                });
                var gen = UiKit.S(r, "generatedPassword");
                dlg.DialogResult = DialogResult.OK;
                dlg.Close();
                if (!string.IsNullOrEmpty(gen))
                {
                    Clipboard.SetText(gen);
                    MessageBox.Show(_shell, $"账号 {txtLogin.Text.Trim()} 创建成功！\n一次性初始密码（已自动复制到剪贴板）：\n\n{gen}",
                        "请交付一次性密码", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
            catch (Exception ex) { MessageBox.Show(dlg, ex.Message, "创建失败", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            finally { btnOk.Enabled = true; }
        };
        bar.Controls.Add(btnCancel);
        bar.Controls.Add(btnOk);

        root.Controls.Add(form, 0, 0);
        root.Controls.Add(bar, 0, 1);
        dlg.Controls.Add(root);

        if (dlg.ShowDialog(_shell) == DialogResult.OK)
            await RefreshPageAsync();
    }

    private sealed record UserRow(string Login, string DisplayName, string Role, string Status, string Quota, string Id, JsonNode Raw);
    private sealed record TeamRow(string Name, string MemberCount, string Status, JsonNode Raw);
    private sealed record RosterRow(string User, string Role, string Status, string ChangedBy, string UserId);
}

/// <summary>页 10：运行监控、Harness 与搜索降级链参数、Token 用量统计、管理员审计日志（完整对齐 Web AdminSystem.vue）。</summary>
public sealed class SystemMonitorAndSettingsPage : IAdminPage
{
    private static readonly (string key, string label, long defVal)[] SettingDefs =
    {
        ("maxIterations", "最大工具迭代数", 16),
        ("contextInputLimit", "上下文输入上限 (tokens)", 100000),
        ("idleTimeoutSec", "单请求空转超时 (秒)", 180),
        ("loopThreshold", "死循环阈值 (0=关闭)", 3),
        ("researchBudget", "检索动作预算 (0=关闭)", 32),
        ("maxDelegationDepth", "最大子 Agent 委派深度", 2),
        ("maxParallelSubTasks", "并行子任务上限", 3),
        ("subAgentTimeoutMinutes", "子 Agent 超时 (分钟)", 10),
        ("perUserRuns", "单用户同时运行上限", 2),
        ("globalRuns", "全局同时运行上限 (跨用户队列)", 8),
        ("backgroundTokenBudget", "无人值守任务树 Token 预算", 2000000),
    };

    private readonly LauncherOps _ops;
    private readonly AdminApiClient _api;
    private readonly MainForm _shell;
    private readonly Panel _root;

    private readonly DataGridView _gridRuns;
    private readonly DataGridView _gridUsageModel;
    private readonly DataGridView _gridUsageUser;
    private readonly DataGridView _gridUsageDaily;
    private readonly DataGridView _gridAudit;

    private readonly Dictionary<string, NumericUpDown> _numSettings = new();
    private readonly CheckBox _chkConvergence = new() { Text = "检索收敛强制收尾", AutoSize = true, Margin = new Padding(0, 4, 16, 4) };
    private readonly CheckBox _chkBreaker = new() { Text = "确定性断流熔断", AutoSize = true, Margin = new Padding(0, 4, 16, 4) };
    private readonly CheckBox _chkShowReason = new() { Text = "向用户展示模型思考过程", AutoSize = true, Margin = new Padding(0, 4, 16, 4) };
    private readonly CheckBox _chkSharedProj = new() { Text = "启用共享项目（团队协作）", AutoSize = true, Margin = new Padding(0, 4, 16, 4) };

    private readonly Dictionary<string, CheckBox> _chkSearchProv = new();
    private readonly TextBox _txtSearxUrl = UiKit.Input("", 360);
    private readonly TextBox _txtSearchKeys = UiKit.MultiLineInput("", 72, mono: true);
    private readonly Label _lblSearchMask = UiKit.MutedLabel("当前已存密钥：无");
    private readonly NumericUpDown _numSearchMax = new() { Minimum = 1, Maximum = 20, Value = 10, Width = 120 };
    private readonly NumericUpDown _numKeyCycle = new() { Minimum = 1, Maximum = 100000, Value = 100, Width = 140 };
    private readonly ComboBox _cboTavilyDepth = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 140 };
    private readonly CheckBox _chkIncAns = new() { Text = "附带 Tavily AI 摘要", AutoSize = true, Margin = new Padding(0, 4, 16, 4) };
    private readonly CheckBox _chkIncRaw = new() { Text = "返回原文进索引", AutoSize = true, Margin = new Padding(0, 4, 16, 4) };
    private readonly CheckBox _chkResLib = new() { Text = "沉淀进跨会话研究库", AutoSize = true, Margin = new Padding(0, 4, 16, 4) };
    private readonly NumericUpDown _numMaxFileMb = new() { Minimum = 1, Maximum = 2048, Value = 200, Width = 160 };
    private readonly NumericUpDown _numDefQuotaGb = new() { Minimum = 1, Maximum = 10000, Value = 10, Width = 160 };
    private JsonObject? _loadedRawSettings;

    public Control View => _root;

    public SystemMonitorAndSettingsPage(LauncherOps ops, AdminApiClient api, MainForm shell)
    {
        _ops = ops;
        _api = api;
        _shell = shell;

        _root = new Panel { Dock = DockStyle.Fill, BackColor = UiKit.PageBg };
        var tabs = new TabControl { Dock = DockStyle.Fill, Font = UiKit.FontRegular };

        // --- Tab 1: 运行监控 ---
        var tabRuns = new TabPage("实时运行与队列监控") { BackColor = UiKit.PageBg, Padding = new Padding(8) };
        var layR = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        layR.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layR.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var barR = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 0, 0, 8) };
        var btnCancelRun = UiKit.DangerBtn("强制取消选中运行", 148);
        var btnRefreshR = UiKit.Btn("刷新监控", minWidth: 96);
        btnCancelRun.Click += async (_, _) =>
        {
            if (_gridRuns.CurrentRow?.DataBoundItem is not RunRow r || !r.IsLive)
            {
                MessageBox.Show(_shell, "请选择一条正在运行或排队中的活跃任务。");
                return;
            }
            await _api.PostAsync($"/admin/runs/{r.Id}/cancel");
            _shell.Notify("已发送强制取消指令");
            await Task.Delay(500);
            await RefreshPageAsync();
        };
        btnRefreshR.Click += async (_, _) => await RefreshPageAsync();
        barR.Controls.Add(btnCancelRun);
        barR.Controls.Add(btnRefreshR);
        barR.Controls.Add(UiKit.MutedLabel("仅展示任务元数据与验收结论，遵循隐私原则不展示用户对话正文。"));
        layR.Controls.Add(barR, 0, 0);

        var cardR = UiKit.Card(new Padding(1));
        cardR.Dock = DockStyle.Fill;
        _gridRuns = UiKit.Grid(
            ("用户", "User", 12),
            ("Agent", "Agent", 15),
            ("状态", "Status", 14),
            ("队列位次", "QueuePos", 10),
            ("交付验收", "Acceptance", 13),
            ("开始时间", "StartedAt", 18),
            ("输入/输出 Token", "Tokens", 18));
        cardR.Controls.Add(_gridRuns);
        layR.Controls.Add(cardR, 0, 1);
        tabRuns.Controls.Add(layR);

        // --- Tab 2: Harness、搜索降级链与系统配额 ---
        var tabCfg = new TabPage("Harness 与系统参数") { BackColor = UiKit.PageBg, Padding = new Padding(8), AutoScroll = true };
        var cfgStack = new FlowLayoutPanel { Dock = DockStyle.Top, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true };

        var cardHarness = UiKit.Card();
        cardHarness.Width = 1020;
        cardHarness.AutoSize = true;
        var hLay = new FlowLayoutPanel { Dock = DockStyle.Top, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true };
        hLay.Controls.Add(UiKit.SectionTitle("Harness 内核默认参数与队列并发上限"));
        var numFlow = new FlowLayoutPanel { AutoSize = true, WrapContents = true, MaximumSize = new Size(980, 0) };
        foreach (var (k, lbl, defVal) in SettingDefs)
        {
            var nud = new NumericUpDown { Minimum = 0, Maximum = 100_000_000, Value = defVal };
            _numSettings[k] = nud;
            numFlow.Controls.Add(UiKit.LabeledField($"{lbl}（默认 {defVal}）", nud, 228));
        }
        hLay.Controls.Add(numFlow);

        var flagFlow = new FlowLayoutPanel { AutoSize = true, WrapContents = true };
        flagFlow.Controls.AddRange(new Control[] { _chkConvergence, _chkBreaker, _chkShowReason, _chkSharedProj });
        hLay.Controls.Add(flagFlow);

        var btnResetDefaults = UiKit.Btn("恢复瑶光基线默认值", minWidth: 156);
        btnResetDefaults.Click += (_, _) =>
        {
            foreach (var (k, _, defVal) in SettingDefs) _numSettings[k].Value = defVal;
            _chkConvergence.Checked = true;
            _chkBreaker.Checked = true;
        };
        hLay.Controls.Add(btnResetDefaults);
        cardHarness.Controls.Add(hLay);
        cfgStack.Controls.Add(cardHarness);

        var cardSearch = UiKit.Card();
        cardSearch.Width = 1020;
        cardSearch.AutoSize = true;
        var sLay = new FlowLayoutPanel { Dock = DockStyle.Top, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true };
        sLay.Controls.Add(UiKit.SectionTitle("联网搜索服务（多通道自动降级链）与磁盘配额"));
        var provFlow = new FlowLayoutPanel { AutoSize = true, WrapContents = true };
        foreach (var (pv, pl) in new[] { ("free", "免费通道（内置免 Key）"), ("tavily", "Tavily"), ("serpapi", "SerpAPI"), ("searxng", "SearXNG（自建）") })
        {
            var cb = new CheckBox { Text = pl, AutoSize = true, Margin = new Padding(0, 4, 18, 4) };
            _chkSearchProv[pv] = cb;
            provFlow.Controls.Add(cb);
        }
        sLay.Controls.Add(provFlow);

        var sRow1 = new FlowLayoutPanel { AutoSize = true, WrapContents = true };
        _cboTavilyDepth.Items.AddRange(new object[] { "basic", "advanced" });
        _cboTavilyDepth.SelectedIndex = 0;
        sRow1.Controls.Add(UiKit.LabeledField("SearXNG 地址（勾选 SearXNG 时填写）", _txtSearxUrl, 340));
        sRow1.Controls.Add(UiKit.LabeledField("单次返回条数", _numSearchMax, 140));
        sRow1.Controls.Add(UiKit.LabeledField("单 Key 循环上限", _numKeyCycle, 150));
        sRow1.Controls.Add(UiKit.LabeledField("Tavily 检索深度", _cboTavilyDepth, 150));
        sLay.Controls.Add(sRow1);

        sLay.Controls.Add(_lblSearchMask);
        var keyBoxWrap = new Panel { Width = 760, Height = 76, Margin = new Padding(0, 0, 0, 6) };
        keyBoxWrap.Controls.Add(_txtSearchKeys);
        sLay.Controls.Add(UiKit.MutedLabel("搜索 API Key（每行一个；留空表示保持现有密钥不修改）："));
        sLay.Controls.Add(keyBoxWrap);

        var sFlags = new FlowLayoutPanel { AutoSize = true, WrapContents = true };
        sFlags.Controls.AddRange(new Control[] { _chkIncAns, _chkIncRaw, _chkResLib });
        sLay.Controls.Add(sFlags);

        var quotaRow = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Margin = new Padding(0, 8, 0, 6) };
        quotaRow.Controls.Add(UiKit.LabeledField("单文件上传/读取上限 (MB)", _numMaxFileMb, 220));
        quotaRow.Controls.Add(UiKit.LabeledField("每用户默认磁盘配额 (GB)", _numDefQuotaGb, 220));
        sLay.Controls.Add(quotaRow);

        var btnSaveSettings = UiKit.PrimaryBtn("保存全部系统参数与搜索配置", 220, 38);
        btnSaveSettings.Click += async (_, _) => await SaveSettingsAsync();
        sLay.Controls.Add(btnSaveSettings);

        cardSearch.Controls.Add(sLay);
        cfgStack.Controls.Add(cardSearch);
        tabCfg.Controls.Add(cfgStack);

        // --- Tab 3: Token 用量统计 ---
        var tabUsage = new TabPage("Token 用量统计") { BackColor = UiKit.PageBg, Padding = new Padding(8) };
        var usageGridLay = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1 };
        for (var i = 0; i < 3; i++) usageGridLay.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
        _gridUsageModel = UiKit.Grid(("按模型", "Key", 45), ("输入/输出", "Tokens", 35), ("次数", "Runs", 20));
        _gridUsageUser = UiKit.Grid(("按用户", "Key", 45), ("输入/输出", "Tokens", 35), ("次数", "Runs", 20));
        _gridUsageDaily = UiKit.Grid(("近 30 天日期", "Key", 40), ("输入/输出", "Tokens", 40), ("次数", "Runs", 20));
        usageGridLay.Controls.Add(WrapGridCard(_gridUsageModel), 0, 0);
        usageGridLay.Controls.Add(WrapGridCard(_gridUsageUser), 1, 0);
        usageGridLay.Controls.Add(WrapGridCard(_gridUsageDaily), 2, 0);
        tabUsage.Controls.Add(usageGridLay);

        // --- Tab 4: 管理员审计日志 ---
        var tabAudit = new TabPage("管理员操作审计") { BackColor = UiKit.PageBg, Padding = new Padding(8) };
        _gridAudit = UiKit.Grid(
            ("时间", "At", 20),
            ("操作者", "Actor", 16),
            ("动作", "Action", 20),
            ("目标对象", "Target", 22),
            ("附加详情", "Detail", 26));
        tabAudit.Controls.Add(WrapGridCard(_gridAudit));

        tabs.TabPages.AddRange(new[] { tabRuns, tabCfg, tabUsage, tabAudit });
        _root.Controls.Add(tabs);
    }

    private static Panel WrapGridCard(DataGridView g)
    {
        var c = UiKit.Card(new Padding(1));
        c.Dock = DockStyle.Fill;
        c.Margin = new Padding(4);
        c.Controls.Add(g);
        return c;
    }

    public async Task RefreshPageAsync()
    {
        if (_shell.LastStatus is { Healthy: false }) return;
        try
        {
            var tRuns = _api.GetAsync("/admin/runs");
            var tCfg = _api.GetAsync("/admin/settings");
            var tUsage = _api.GetAsync("/admin/usage");
            var tAudit = _api.GetAsync("/admin/audit");
            await Task.WhenAll(tRuns, tCfg, tUsage, tAudit);

            if (tRuns.Result is JsonArray rArr)
            {
                _gridRuns.DataSource = rArr.Where(x => x != null).Select(r =>
                {
                    var st = UiKit.S(r, "status");
                    var err = UiKit.S(r, "errorClass");
                    var qpos = r?["queuePosition"]?.ToString();
                    var acc = UiKit.S(r, "acceptanceStatus") switch
                    {
                        "passed" => "通过",
                        "failed" => "未通过",
                        "pending" => "待验收",
                        "unknown" => "待核对",
                        _ => "—",
                    };
                    return new RunRow(
                        UiKit.S(r, "id"),
                        UiKit.S(r, "user"),
                        $"{UiKit.S(r, "agent")} v{UiKit.I(r, "agentVersion", 1)}",
                        string.IsNullOrEmpty(err) ? st : $"{st} ({err})",
                        string.IsNullOrEmpty(qpos) ? "—" : "#" + qpos,
                        acc,
                        UiKit.FmtTime(UiKit.S(r, "startedAt")),
                        $"{UiKit.L(r, "inputTokens")} / {UiKit.L(r, "outputTokens")}",
                        UiKit.B(r, "live"));
                }).ToList();
            }

            if (tCfg.Result is JsonObject cfgResp && cfgResp["settings"] is JsonObject sObj)
            {
                _loadedRawSettings = JsonNode.Parse(sObj.ToJsonString())!.AsObject();
                foreach (var (k, _, defVal) in SettingDefs)
                {
                    var v = UiKit.L(sObj, k, defVal);
                    _numSettings[k].Value = Math.Clamp(v, (long)_numSettings[k].Minimum, (long)_numSettings[k].Maximum);
                }
                _chkConvergence.Checked = UiKit.B(sObj, "convergenceEnforced", true);
                _chkBreaker.Checked = UiKit.B(sObj, "breakerEnabled", true);
                _chkShowReason.Checked = UiKit.B(sObj, "showReasoning", true);
                _chkSharedProj.Checked = UiKit.B(sObj, "sharedProjectsEnabled", false);
                _numMaxFileMb.Value = Math.Clamp(UiKit.L(sObj, "maxFileBytes", 209715200) / 1048576, 1, 2048);
                _numDefQuotaGb.Value = Math.Clamp(UiKit.L(sObj, "defaultQuotaBytes", 10737418240) / 1073741824, 1, 10000);

                var srch = cfgResp["search"];
                var provs = UiKit.S(srch, "provider", "none").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var (pk, cb) in _chkSearchProv) cb.Checked = provs.Contains(pk);
                _txtSearxUrl.Text = UiKit.S(srch, "baseUrl");
                _txtSearchKeys.Text = "";
                var masks = UiKit.StrList(srch, "keyMasks");
                _lblSearchMask.Text = "当前已存密钥：" + (masks.Count > 0 ? string.Join("、", masks) : "无");
                _numSearchMax.Value = Math.Clamp(UiKit.I(srch, "maxResults", 10), 1, 20);
                _numKeyCycle.Value = Math.Clamp(UiKit.I(srch, "keyCycleLimit", 100), 1, 100000);
                _cboTavilyDepth.SelectedItem = UiKit.S(srch, "searchDepth", "basic");
                _chkIncAns.Checked = UiKit.B(srch, "includeAnswer");
                _chkIncRaw.Checked = UiKit.B(srch, "includeRawContent");
                _chkResLib.Checked = UiKit.B(srch, "researchLibrary");
            }

            if (tUsage.Result is JsonObject uObj)
            {
                _gridUsageModel.DataSource = ParseUsageRows(uObj["byModel"] as JsonArray, "model");
                _gridUsageUser.DataSource = ParseUsageRows(uObj["byUser"] as JsonArray, "user");
                _gridUsageDaily.DataSource = ParseUsageRows(uObj["daily"] as JsonArray, "date");
            }

            if (tAudit.Result is JsonArray aArr)
            {
                _gridAudit.DataSource = aArr.Where(x => x != null).Select(a => new AuditRow(
                    UiKit.FmtTime(UiKit.S(a, "at")),
                    UiKit.S(a, "actor"),
                    UiKit.S(a, "action"),
                    UiKit.S(a, "target"),
                    UiKit.S(a, "detail"))).ToList();
            }
        }
        catch (Exception ex) { _shell.Notify(ex.Message, true); }
    }

    private static List<UsageRow> ParseUsageRows(JsonArray? arr, string keyName) =>
        arr?.Where(x => x != null).Select(x => new UsageRow(
            UiKit.S(x, keyName, "?"),
            $"{UiKit.L(x, "input")} / {UiKit.L(x, "output")}",
            UiKit.I(x, "runs") + " 次")).ToList() ?? new();

    private async Task SaveSettingsAsync()
    {
        if (!await _shell.EnsureServiceRunningWithPromptAsync()) return;
        try
        {
            var settings = _loadedRawSettings != null ? JsonNode.Parse(_loadedRawSettings.ToJsonString())!.AsObject() : new JsonObject();
            foreach (var (k, _, _) in SettingDefs)
                settings[k] = (long)_numSettings[k].Value;
            settings["convergenceEnforced"] = _chkConvergence.Checked;
            settings["breakerEnabled"] = _chkBreaker.Checked;
            settings["showReasoning"] = _chkShowReason.Checked;
            settings["sharedProjectsEnabled"] = _chkSharedProj.Checked;
            settings["maxFileBytes"] = (long)_numMaxFileMb.Value * 1048576L;
            settings["defaultQuotaBytes"] = (long)_numDefQuotaGb.Value * 1073741824L;

            var provList = _chkSearchProv.Where(kv => kv.Value.Checked).Select(kv => kv.Key).ToList();
            var rawKeys = _txtSearchKeys.Text.Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();

            await _api.PutAsync("/admin/settings", new
            {
                settings,
                search = new
                {
                    provider = provList.Count > 0 ? string.Join(",", provList) : "none",
                    baseUrl = _txtSearxUrl.Text.Trim(),
                    apiKeys = rawKeys.Count > 0 ? rawKeys : null,
                    searchDepth = _cboTavilyDepth.SelectedItem?.ToString() ?? "basic",
                    includeAnswer = _chkIncAns.Checked,
                    includeRawContent = _chkIncRaw.Checked,
                    maxResults = (int)_numSearchMax.Value,
                    keyCycleLimit = (int)_numKeyCycle.Value,
                    researchLibrary = _chkResLib.Checked,
                }
            });
            _shell.Notify("系统参数、队列上限与搜索配置已保存并即时生效");
            await _shell.RefreshHeaderStatusAsync();
            await RefreshPageAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(_shell, ex.Message, "保存系统参数失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private sealed record RunRow(string Id, string User, string Agent, string Status, string QueuePos, string Acceptance, string StartedAt, string Tokens, bool IsLive);
    private sealed record UsageRow(string Key, string Tokens, string Runs);
    private sealed record AuditRow(string At, string Actor, string Action, string Target, string Detail);
}
