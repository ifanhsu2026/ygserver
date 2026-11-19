using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

namespace YGServer.Launcher.Gui;

/// <summary>
/// YGServer 商业化桌面可视化管理主窗口：
/// 顶部提供常驻一键直接启动/停止/重启服务与快捷入口；
/// 左侧集成部署运维 + 网页管理端全部 10 大管理中心。
/// </summary>
public sealed class MainForm : Form
{
    private readonly LauncherOps _ops;
    private readonly AdminApiClient _api;

    private readonly Label _statusDot;
    private readonly Label _statusTitle;
    private readonly Label _statusDetail;
    private readonly Button _btnQuickStart;
    private readonly Button _btnStop;
    private readonly Button _btnRestart;
    private readonly Button _btnOpenWeb;
    private readonly Button _btnOpenData;
    private readonly Label _footerNotice;

    private readonly Panel _contentHost;
    private readonly Dictionary<string, Button> _navButtons = new();
    private readonly Dictionary<string, IAdminPage> _pages = new();
    private string _activeKey = "";
    private bool _busy;
    private readonly System.Windows.Forms.Timer _pollTimer;

    public RuntimeStatus? LastStatus { get; private set; }

    public MainForm(LauncherOps ops)
    {
        _ops = ops;
        _api = new AdminApiClient(ops);

        Text = $"YGServer 可视化管理中心 v{LauncherOps.VersionString()}";
        Size = new Size(1340, 850);
        MinimumSize = new Size(1060, 680);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = UiKit.PageBg;
        Font = UiKit.FontRegular;

        // 1. 顶部全局一键控制栏
        var topBar = new Panel
        {
            Dock = DockStyle.Top,
            Height = 72,
            BackColor = Color.White,
            Padding = new Padding(20, 12, 20, 12),
        };
        topBar.Paint += (_, e) =>
        {
            using var pen = new Pen(UiKit.BorderColor, 1);
            e.Graphics.DrawLine(pen, 0, topBar.Height - 1, topBar.Width, topBar.Height - 1);
        };

        var statusFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Left,
            AutoSize = true,
            WrapContents = false,
            FlowDirection = FlowDirection.LeftToRight,
            Padding = new Padding(0, 4, 0, 0),
        };

        _statusDot = new Label
        {
            Text = "●",
            Font = new Font("Microsoft YaHei UI", 14f, FontStyle.Bold),
            ForeColor = UiKit.TextMuted,
            AutoSize = true,
            Margin = new Padding(0, 2, 6, 0),
        };

        var statusTextCol = new TableLayoutPanel { ColumnCount = 1, RowCount = 2, AutoSize = true, Margin = new Padding(0) };
        _statusTitle = new Label { Text = "正在检测 YGServer 服务状态…", Font = UiKit.FontSection, ForeColor = UiKit.TextPrimary, AutoSize = true };
        _statusDetail = new Label { Text = $"部署目录：{_ops.Root}", Font = UiKit.FontSmall, ForeColor = UiKit.TextMuted, AutoSize = true };
        statusTextCol.Controls.Add(_statusTitle, 0, 0);
        statusTextCol.Controls.Add(_statusDetail, 0, 1);

        statusFlow.Controls.Add(_statusDot);
        statusFlow.Controls.Add(statusTextCol);

        var actionFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Right,
            AutoSize = true,
            WrapContents = false,
            FlowDirection = FlowDirection.LeftToRight,
            Padding = new Padding(0, 4, 0, 0),
        };

        _btnQuickStart = UiKit.SuccessBtn("▶ 一键启动服务", 142, 38);
        _btnStop = UiKit.DangerBtn("■ 停止", 84, 38);
        _btnRestart = UiKit.Btn("↻ 重启", minWidth: 84, height: 38);
        _btnOpenWeb = UiKit.PrimaryBtn("🌐 打开网页工作台", 146, 38);
        _btnOpenData = UiKit.Btn("📂 数据目录", minWidth: 104, height: 38);

        _btnQuickStart.Click += async (_, _) => await RunTopActionAsync("正在一键启动 YGServer 服务…", () => _ops.StartQuickAsync());
        _btnStop.Click += async (_, _) => await RunTopActionAsync("正在停止服务…", () => _ops.StopAnyAsync());
        _btnRestart.Click += async (_, _) => await RunTopActionAsync("正在重启服务…", () => _ops.RestartAnyAsync());
        _btnOpenWeb.Click += async (_, _) =>
        {
            if (LastStatus is { Healthy: false })
            {
                var r = MessageBox.Show(this, "服务当前尚未启动，是否现在一键启动服务并打开网页工作台？", "一键启动并打开", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (r == DialogResult.Yes)
                    await RunTopActionAsync("正在一键启动服务…", () => _ops.StartQuickAsync());
                else
                    return;
            }
            OpenUrl(_ops.BaseUrl());
        };
        _btnOpenData.Click += (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(_ops.DataDir);
                Process.Start(new ProcessStartInfo(_ops.DataDir) { UseShellExecute = true });
            }
            catch (Exception ex) { Notify("无法打开目录：" + ex.Message, true); }
        };

        actionFlow.Controls.AddRange(new Control[] { _btnQuickStart, _btnStop, _btnRestart, _btnOpenWeb, _btnOpenData });
        topBar.Controls.Add(actionFlow);
        topBar.Controls.Add(statusFlow);

        // 2. 底部通知状态栏
        var bottomBar = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 32,
            BackColor = Color.White,
            Padding = new Padding(16, 6, 16, 4),
        };
        bottomBar.Paint += (_, e) =>
        {
            using var pen = new Pen(UiKit.BorderColor, 1);
            e.Graphics.DrawLine(pen, 0, 0, bottomBar.Width, 0);
        };
        _footerNotice = new Label
        {
            Dock = DockStyle.Fill,
            Text = $"就绪 · 部署包目录：{_ops.Root} · 当前数据目录：{_ops.DataDir}",
            Font = UiKit.FontSmall,
            ForeColor = UiKit.TextMuted,
        };
        bottomBar.Controls.Add(_footerNotice);

        // 3. 左侧深海蓝导航菜单
        var sidebar = new Panel
        {
            Dock = DockStyle.Left,
            Width = 216,
            BackColor = UiKit.SidebarBg,
            Padding = new Padding(10, 14, 10, 14),
            AutoScroll = true,
        };

        var navStack = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = true,
        };

        var brandTitle = new Label
        {
            Text = "YGServer 管理台",
            Font = new Font("Microsoft YaHei UI", 12f, FontStyle.Bold),
            ForeColor = Color.White,
            AutoSize = true,
            Margin = new Padding(8, 2, 0, 2),
        };
        var brandSub = new Label
        {
            Text = $"商业正式版 v{LauncherOps.VersionString()}",
            Font = UiKit.FontSmall,
            ForeColor = Color.FromArgb(148, 163, 184),
            AutoSize = true,
            Margin = new Padding(8, 0, 0, 14),
        };
        navStack.Controls.Add(brandTitle);
        navStack.Controls.Add(brandSub);

        AddNavGroupCaption(navStack, "部署与服务运维");
        AddNavItem(navStack, "ops", "⚙  服务与数据目录");
        AddNavItem(navStack, "maint", "📦  升级·备份·自检");

        AddNavGroupCaption(navStack, "AI 内核与知识规范");
        AddNavItem(navStack, "models", "🧠  模型池管理");
        AddNavItem(navStack, "agents", "🤖  Agent 管理");
        AddNavItem(navStack, "standards", "📏  规范库管理");
        AddNavItem(navStack, "skills", "🛠  技能库管理");
        AddNavItem(navStack, "souls", "🎭  性格库 (Soul)");
        AddNavItem(navStack, "combos", "🔗  组合库管理");

        AddNavGroupCaption(navStack, "组织权限与系统治理");
        AddNavItem(navStack, "users", "👥  账号与团队名册");
        AddNavItem(navStack, "system", "📊  监控·参数·审计");

        sidebar.Controls.Add(navStack);

        // 4. 右侧主内容区
        _contentHost = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = UiKit.PageBg,
            Padding = new Padding(20, 18, 20, 14),
        };

        // 注册全部 10 个功能页
        _pages["ops"] = new OpsOverviewPage(_ops, _api, this);
        _pages["maint"] = new MaintenancePage(_ops, this);
        _pages["models"] = new ModelsAdminPage(_ops, _api, this);
        _pages["agents"] = new AgentsAdminPage(_ops, _api, this);
        _pages["standards"] = new StandardsAdminPage(_ops, _api, this);
        _pages["skills"] = new SkillsAdminPage(_ops, _api, this);
        _pages["souls"] = new SoulsAdminPage(_ops, _api, this);
        _pages["combos"] = new CombinationsAdminPage(_ops, _api, this);
        _pages["users"] = new UsersAndTeamsPage(_ops, _api, this);
        _pages["system"] = new SystemMonitorAndSettingsPage(_ops, _api, this);

        // 注意 WinForms Dock 添加顺序：先加 Fill，再加 Left/Top/Bottom
        Controls.Add(_contentHost);
        Controls.Add(sidebar);
        Controls.Add(topBar);
        Controls.Add(bottomBar);

        _pollTimer = new System.Windows.Forms.Timer { Interval = 4000 };
        _pollTimer.Tick += async (_, _) =>
        {
            if (!_busy) await RefreshHeaderStatusAsync();
        };

        Shown += async (_, _) =>
        {
            await RefreshHeaderStatusAsync();
            await SwitchPageAsync("ops");
            _pollTimer.Start();
        };

        FormClosed += (_, _) => _pollTimer.Stop();
    }

    private void AddNavGroupCaption(FlowLayoutPanel host, string caption)
    {
        host.Controls.Add(new Label
        {
            Text = caption,
            Font = new Font("Microsoft YaHei UI", 8f, FontStyle.Bold),
            ForeColor = Color.FromArgb(120, 138, 165),
            AutoSize = true,
            Margin = new Padding(8, 10, 0, 4),
        });
    }

    private void AddNavItem(FlowLayoutPanel host, string key, string title)
    {
        var b = new Button
        {
            Text = title,
            Width = 192,
            Height = 38,
            TextAlign = ContentAlignment.MiddleLeft,
            FlatStyle = FlatStyle.Flat,
            Font = UiKit.FontRegular,
            BackColor = UiKit.SidebarBg,
            ForeColor = Color.FromArgb(215, 226, 242),
            Padding = new Padding(10, 0, 0, 0),
            Margin = new Padding(0, 1, 0, 2),
            Cursor = Cursors.Hand,
        };
        b.FlatAppearance.BorderSize = 0;
        b.FlatAppearance.MouseOverBackColor = UiKit.SidebarHover;
        b.Click += async (_, _) => await SwitchPageAsync(key);
        _navButtons[key] = b;
        host.Controls.Add(b);
    }

    public async Task SwitchPageAsync(string key)
    {
        if (!_pages.TryGetValue(key, out var page)) return;
        _activeKey = key;
        foreach (var (k, b) in _navButtons)
        {
            var active = k == key;
            b.BackColor = active ? UiKit.SidebarActive : UiKit.SidebarBg;
            b.ForeColor = active ? Color.White : Color.FromArgb(215, 226, 242);
            b.Font = active ? UiKit.FontBold : UiKit.FontRegular;
        }

        _contentHost.SuspendLayout();
        _contentHost.Controls.Clear();
        page.View.Dock = DockStyle.Fill;
        _contentHost.Controls.Add(page.View);
        _contentHost.ResumeLayout();

        await page.RefreshPageAsync();
    }

    public async Task RefreshHeaderStatusAsync()
    {
        try
        {
            var st = await _ops.ProbeStatusAsync();
            LastStatus = st;

            if (st.Healthy)
            {
                _statusDot.ForeColor = UiKit.SuccessGreen;
                var mode = st.ServiceRunning
                    ? "Windows 系统服务运行中"
                    : (st.DirectHostPid != null ? $"直接启动运行中 (PID {st.DirectHostPid})" : "运行中");
                _statusTitle.Text = $"{mode} · v{st.Version} · {st.BaseUrl}";
                _statusDetail.Text = $"任务队列：运行中 {st.RunningRuns}/{st.GlobalLimit}，排队 {st.QueuedRuns} · 数据目录：{st.DataDir}";
                _btnQuickStart.Enabled = false;
                _btnQuickStart.Text = "● 服务运行中";
                _btnQuickStart.BackColor = Color.FromArgb(209, 250, 229);
                _btnQuickStart.ForeColor = Color.FromArgb(21, 128, 61);
                _btnStop.Enabled = true;
                _btnRestart.Enabled = true;
            }
            else
            {
                _statusDot.ForeColor = UiKit.WarnAmber;
                var svcHint = st.ServiceInstalled ? "（系统服务已停止）" : "（免安装便携就绪）";
                _statusTitle.Text = $"服务未启动 {svcHint} — 点击右侧“▶ 一键启动服务”立即运行";
                _statusDetail.Text = $"目标监听：{st.BaseUrl} · 数据目录：{st.DataDir}";
                _btnQuickStart.Enabled = true;
                _btnQuickStart.Text = "▶ 一键启动服务";
                _btnQuickStart.BackColor = UiKit.SuccessGreen;
                _btnQuickStart.ForeColor = Color.White;
                _btnStop.Enabled = st.ServiceRunning || st.DirectHostPid != null;
                _btnRestart.Enabled = true;
            }
        }
        catch (Exception ex)
        {
            _statusDot.ForeColor = UiKit.DangerRed;
            _statusTitle.Text = "状态检测异常";
            _statusDetail.Text = ex.Message;
        }
    }

    public async Task RunTopActionAsync(string progressMsg, Func<Task<(bool ok, string message)>> action)
    {
        if (_busy) return;
        _busy = true;
        UseWaitCursor = true;
        Notify(progressMsg);
        _btnQuickStart.Enabled = false;
        _btnStop.Enabled = false;
        _btnRestart.Enabled = false;
        try
        {
            var (ok, msg) = await action();
            Notify(msg, !ok);
            if (!ok) MessageBox.Show(this, msg, "操作提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        catch (Exception ex)
        {
            Notify(ex.Message, true);
            MessageBox.Show(this, ex.Message, "执行异常", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _busy = false;
            UseWaitCursor = false;
            await RefreshHeaderStatusAsync();
            if (_pages.TryGetValue(_activeKey, out var page))
                await page.RefreshPageAsync();
        }
    }

    public async Task<bool> EnsureServiceRunningWithPromptAsync()
    {
        await RefreshHeaderStatusAsync();
        if (LastStatus is { Healthy: true }) return true;
        var ans = MessageBox.Show(this,
            "该管理操作需要连接本机 YGServer 服务，当前服务尚未启动。\n\n是否立即一键启动服务？",
            "一键启动服务", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (ans != DialogResult.Yes) return false;
        await RunTopActionAsync("正在一键启动 YGServer 服务…", () => _ops.StartQuickAsync());
        return LastStatus is { Healthy: true };
    }

    public void Notify(string message, bool isError = false)
    {
        if (InvokeRequired) { BeginInvoke(() => Notify(message, isError)); return; }
        _footerNotice.ForeColor = isError ? UiKit.DangerRed : UiKit.TextMuted;
        _footerNotice.Text = $"{DateTime.Now:HH:mm:ss} · {message}";
    }

    public static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { }
    }
}
