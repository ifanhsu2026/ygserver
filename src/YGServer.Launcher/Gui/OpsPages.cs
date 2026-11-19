using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

namespace YGServer.Launcher.Gui;

/// <summary>页 1：服务运行概览、网络配置、数据文件夹选择与迁移、Windows 系统服务管理。</summary>
public sealed class OpsOverviewPage : IAdminPage
{
    private readonly LauncherOps _ops;
    private readonly AdminApiClient _api;
    private readonly MainForm _shell;
    private readonly Panel _root;

    private readonly Label _metricState = new() { Font = UiKit.FontMetric, ForeColor = UiKit.TextPrimary, AutoSize = true, Text = "—" };
    private readonly Label _metricStateSub = UiKit.MutedLabel("—");
    private readonly Label _metricQueue = new() { Font = UiKit.FontMetric, ForeColor = UiKit.TextPrimary, AutoSize = true, Text = "0 / 8" };
    private readonly Label _metricQueueSub = UiKit.MutedLabel("排队中 0");
    private readonly Label _metricCounts = new() { Font = UiKit.FontMetric, ForeColor = UiKit.TextPrimary, AutoSize = true, Text = "— / — / —" };
    private readonly Label _metricCountsSub = UiKit.MutedLabel("账号 / Agent / 模型");
    private readonly Label _metricDisk = new() { Font = UiKit.FontMetric, ForeColor = UiKit.TextPrimary, AutoSize = true, Text = "— GB" };
    private readonly Label _metricDiskSub = UiKit.MutedLabel("PDF / OCR 扩展状态");

    private readonly TextBox _txtDeployRoot;
    private readonly TextBox _txtDataDir;
    private readonly RadioButton _rbCopyData;
    private readonly RadioButton _rbMountOnly;

    private readonly NumericUpDown _numPort;
    private readonly CheckBox _chkLan;
    private readonly NumericUpDown _numHttpsPort;
    private readonly TextBox _txtCertPath;
    private readonly TextBox _txtCertPwd;

    private readonly Label _lblServiceInfo;
    private readonly Label _lblInitCode;

    public Control View => _root;

    public OpsOverviewPage(LauncherOps ops, AdminApiClient api, MainForm shell)
    {
        _ops = ops;
        _api = api;
        _shell = shell;

        _root = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = UiKit.PageBg };
        var stack = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 1,
            Padding = new Padding(0, 0, 8, 20),
        };
        stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        // 标题行
        var headerRow = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Margin = new Padding(0, 0, 0, 12) };
        headerRow.Controls.Add(UiKit.PageTitle("服务与数据目录管理"));
        var btnRefresh = UiKit.Btn("刷新状态", minWidth: 88, height: 32);
        btnRefresh.Click += async (_, _) => { await _shell.RefreshHeaderStatusAsync(); await RefreshPageAsync(); };
        headerRow.Controls.Add(btnRefresh);
        stack.Controls.Add(headerRow);

        // 指标四宫格
        var metricsGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 4,
            RowCount = 1,
            Margin = new Padding(0, 0, 0, 4),
        };
        for (var i = 0; i < 4; i++) metricsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));
        metricsGrid.Controls.Add(BuildMetricCard("运行状态", _metricState, _metricStateSub), 0, 0);
        metricsGrid.Controls.Add(BuildMetricCard("并发队列", _metricQueue, _metricQueueSub), 1, 0);
        metricsGrid.Controls.Add(BuildMetricCard("系统规模", _metricCounts, _metricCountsSub), 2, 0);
        metricsGrid.Controls.Add(BuildMetricCard("存储与扩展", _metricDisk, _metricDiskSub), 3, 0);
        stack.Controls.Add(metricsGrid);

        // 卡片 1：商业化三目录与数据文件夹动态选择
        var dataCard = UiKit.Card();
        dataCard.Dock = DockStyle.Top;
        dataCard.AutoSize = true;
        var dataLayout = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1 };
        dataLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        dataLayout.Controls.Add(UiKit.SectionTitle("数据文件夹选择与无损迁移（部署与数据分离）"));
        dataLayout.Controls.Add(UiKit.MutedLabel("程序升级只更新部署包目录（app / web / resources），数据库、用户项目资料、密钥、日志和自动备份均独立保存在所选数据文件夹中。"));

        var deployRow = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Margin = new Padding(0, 2, 0, 6) };
        _txtDeployRoot = UiKit.Input(_ops.Root, 520, readOnly: true);
        _txtDeployRoot.BackColor = Color.FromArgb(248, 250, 252);
        deployRow.Controls.Add(UiKit.LabeledField("当前部署包目录（只读）", _txtDeployRoot, 540));
        var btnOpenDeploy = UiKit.Btn("打开部署目录", minWidth: 112);
        btnOpenDeploy.Margin = new Padding(0, 20, 8, 0);
        btnOpenDeploy.Click += (_, _) => OpenFolder(_ops.Root);
        deployRow.Controls.Add(btnOpenDeploy);
        dataLayout.Controls.Add(deployRow);

        var pickRow = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Margin = new Padding(0, 0, 0, 6) };
        _txtDataDir = UiKit.Input(_ops.DataDir, 520);
        pickRow.Controls.Add(UiKit.LabeledField("目标数据文件夹路径（可自由选择任意磁盘子目录）", _txtDataDir, 540));
        var btnBrowseData = UiKit.Btn("📁 浏览选择文件夹…", minWidth: 150);
        btnBrowseData.Margin = new Padding(0, 20, 8, 0);
        btnBrowseData.Click += (_, _) =>
        {
            using var dlg = new FolderBrowserDialog
            {
                Description = "选择 YGServer 数据存储文件夹（不可选磁盘根目录或部署包内部子目录）",
                UseDescriptionForTitle = true,
                ShowNewFolderButton = true,
                SelectedPath = Directory.Exists(_txtDataDir.Text) ? _txtDataDir.Text : _ops.Root,
            };
            if (dlg.ShowDialog(_shell) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
                _txtDataDir.Text = dlg.SelectedPath;
        };
        pickRow.Controls.Add(btnBrowseData);
        dataLayout.Controls.Add(pickRow);

        _rbCopyData = new RadioButton
        {
            Text = "复制当前全部数据到新文件夹并切换（推荐：原子备份所有 SQLite 库与资料，零丢失迁移）",
            Checked = true,
            AutoSize = true,
            Margin = new Padding(0, 2, 0, 4),
        };
        _rbMountOnly = new RadioButton
        {
            Text = "直接挂载目标文件夹（不复制当前数据，使用目标文件夹内已有数据库或初始化全新空库）",
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 8),
        };
        dataLayout.Controls.Add(_rbCopyData);
        dataLayout.Controls.Add(_rbMountOnly);

        var dataBtnBar = new FlowLayoutPanel { AutoSize = true };
        var btnApplyData = UiKit.PrimaryBtn("应用数据文件夹设置", 156);
        btnApplyData.Click += async (_, _) =>
        {
            var target = _txtDataDir.Text.Trim();
            var modeDesc = _rbCopyData.Checked ? "复制现有全部数据并切换" : "直接挂载目标目录（不复制现有数据）";
            if (MessageBox.Show(_shell, $"确认将数据文件夹切换为：\n{target}\n\n方式：{modeDesc}\n若服务正在运行，将自动平滑重启以挂载新目录。",
                "确认切换数据文件夹", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
                return;
            await _shell.RunTopActionAsync("正在校验并切换数据文件夹…",
                () => _ops.SwitchDataDirectoryOfflineOrOnlineAsync(target, _rbCopyData.Checked, restartIfRunning: true));
        };
        dataBtnBar.Controls.Add(btnApplyData);
        dataLayout.Controls.Add(dataBtnBar);
        dataCard.Controls.Add(dataLayout);
        stack.Controls.Add(dataCard);

        // 卡片 2：端口、局域网与 HTTPS 证书配置
        var netCard = UiKit.Card();
        netCard.Dock = DockStyle.Top;
        netCard.AutoSize = true;
        var netLayout = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1 };
        netLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        netLayout.Controls.Add(UiKit.SectionTitle("网络端口与 HTTPS 证书配置"));
        netLayout.Controls.Add(UiKit.MutedLabel("支持明文 HTTP 端口（内网/反代回源）与独立 HTTPS 端口并存。修改网络配置后重启服务生效。"));

        var netRow1 = new FlowLayoutPanel { AutoSize = true, WrapContents = true };
        _numPort = new NumericUpDown { Minimum = 1, Maximum = 65535, Value = 8080, Font = UiKit.FontRegular };
        _numHttpsPort = new NumericUpDown { Minimum = 0, Maximum = 65535, Value = 0, Font = UiKit.FontRegular };
        _chkLan = new CheckBox { Text = "允许局域网 / 公网隧道访问（0.0.0.0 监听）", AutoSize = true, Margin = new Padding(6, 24, 16, 0) };
        netRow1.Controls.Add(UiKit.LabeledField("HTTP 端口", _numPort, 140));
        netRow1.Controls.Add(UiKit.LabeledField("独立 HTTPS 端口（0=不启用）", _numHttpsPort, 200));
        netRow1.Controls.Add(_chkLan);
        netLayout.Controls.Add(netRow1);

        var netRow2 = new FlowLayoutPanel { AutoSize = true, WrapContents = true };
        _txtCertPath = UiKit.Input("", 380);
        _txtCertPwd = UiKit.Input("", 200, password: true);
        var btnPickCert = UiKit.Btn("选择 PFX 证书…", minWidth: 120);
        btnPickCert.Margin = new Padding(0, 20, 12, 0);
        btnPickCert.Click += (_, _) =>
        {
            using var ofd = new OpenFileDialog { Filter = "PKCS#12 证书 (*.pfx;*.p12)|*.pfx;*.p12|所有文件 (*.*)|*.*", Title = "选择 HTTPS 证书文件" };
            if (ofd.ShowDialog(_shell) == DialogResult.OK) _txtCertPath.Text = ofd.FileName;
        };
        netRow2.Controls.Add(UiKit.LabeledField("HTTPS 证书路径 (.pfx)", _txtCertPath, 390));
        netRow2.Controls.Add(btnPickCert);
        netRow2.Controls.Add(UiKit.LabeledField("证书密码", _txtCertPwd, 210));
        netLayout.Controls.Add(netRow2);

        var netBtnRow = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 4, 0, 0) };
        var btnSaveNet = UiKit.Btn("仅保存配置", minWidth: 108);
        var btnSaveAndRestart = UiKit.PrimaryBtn("保存并重启服务生效", 160);
        btnSaveNet.Click += (_, _) => SaveNetworkConfig(restartAfter: false);
        btnSaveAndRestart.Click += (_, _) => SaveNetworkConfig(restartAfter: true);
        netBtnRow.Controls.Add(btnSaveAndRestart);
        netBtnRow.Controls.Add(btnSaveNet);
        netLayout.Controls.Add(netBtnRow);
        netCard.Controls.Add(netLayout);
        stack.Controls.Add(netCard);

        // 卡片 3：Windows 开机自启系统服务与管理员初始化
        var svcCard = UiKit.Card();
        svcCard.Dock = DockStyle.Top;
        svcCard.AutoSize = true;
        var svcLayout = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1 };
        svcLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        svcLayout.Controls.Add(UiKit.SectionTitle("Windows 系统服务（开机自启）与初始化管理"));
        _lblServiceInfo = UiKit.MutedLabel("正在读取 Windows 服务注册信息…");
        _lblInitCode = new Label { Font = UiKit.FontBold, ForeColor = UiKit.WarnAmber, AutoSize = true, Margin = new Padding(0, 2, 0, 8), Visible = false };
        svcLayout.Controls.Add(_lblServiceInfo);
        svcLayout.Controls.Add(_lblInitCode);

        var svcBtnRow = new FlowLayoutPanel { AutoSize = true, WrapContents = true };
        var btnInstallSvc = UiKit.PrimaryBtn("注册/更新开机自启系统服务", 196);
        var btnUninstallSvc = UiKit.Btn("卸载系统服务（保留数据）", minWidth: 176);
        var btnResetAdmin = UiKit.Btn("重置管理员并生成初始化码", minWidth: 184);

        btnInstallSvc.Click += async (_, _) =>
        {
            var cfg = BuildNetworkConfigFromInputs();
            await _shell.RunTopActionAsync("正在注册并启动 Windows 系统服务…", () => _ops.InstallWindowsServiceAsync(cfg));
        };
        btnUninstallSvc.Click += async (_, _) =>
        {
            if (MessageBox.Show(_shell, "确认卸载 Windows 开机自启服务？（所有数据将完好保留，后续仍可用“一键启动服务”直接运行）",
                "确认卸载服务", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            await _shell.RunTopActionAsync("正在卸载 Windows 系统服务…", () => _ops.UninstallWindowsServiceAsync(false));
        };
        btnResetAdmin.Click += async (_, _) =>
        {
            if (!await _shell.EnsureServiceRunningWithPromptAsync()) return;
            if (MessageBox.Show(_shell, "这会停用当前所有管理员账号并生成新的一次性初始化码（可在 /setup 创建新管理员），是否继续？",
                "确认重置管理员", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            var (ok, codeOrMsg) = await _ops.ResetAdminAsync();
            if (ok)
            {
                Clipboard.SetText(codeOrMsg);
                MessageBox.Show(_shell, $"新的一次性管理员初始化码（已自动复制到剪贴板）：\n\n{codeOrMsg}\n\n请点击“打开网页工作台”进入 /setup 创建新管理员。",
                    "初始化码已生成", MessageBoxButtons.OK, MessageBoxIcon.Information);
                await _shell.RefreshHeaderStatusAsync();
                await RefreshPageAsync();
            }
            else MessageBox.Show(_shell, codeOrMsg, "重置失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
        };

        svcBtnRow.Controls.AddRange(new Control[] { btnInstallSvc, btnUninstallSvc, btnResetAdmin });
        svcLayout.Controls.Add(svcBtnRow);
        svcCard.Controls.Add(svcLayout);
        stack.Controls.Add(svcCard);

        _root.Controls.Add(stack);
    }

    private static Panel BuildMetricCard(string caption, Label bigValue, Label subValue)
    {
        var c = UiKit.Card(new Padding(14, 12, 14, 12));
        c.Dock = DockStyle.Fill;
        c.Margin = new Padding(0, 0, 10, 10);
        c.Height = 100;
        var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
        t.Controls.Add(new Label { Text = caption, Font = UiKit.FontSmall, ForeColor = UiKit.TextMuted, AutoSize = true }, 0, 0);
        t.Controls.Add(bigValue, 0, 1);
        t.Controls.Add(subValue, 0, 2);
        c.Controls.Add(t);
        return c;
    }

    private LauncherConfig BuildNetworkConfigFromInputs()
    {
        var cfg = _ops.LoadConfig();
        cfg.Port = (int)_numPort.Value;
        cfg.HttpsPort = (int)_numHttpsPort.Value;
        cfg.Lan = _chkLan.Checked;
        cfg.CertPath = string.IsNullOrWhiteSpace(_txtCertPath.Text) ? null : _txtCertPath.Text.Trim();
        if (!string.IsNullOrEmpty(_txtCertPwd.Text))
            cfg.CertPassword = _txtCertPwd.Text;
        else if (string.IsNullOrWhiteSpace(_txtCertPath.Text))
            cfg.CertPassword = null;
        if (string.IsNullOrWhiteSpace(cfg.DataDir))
            cfg.DataDir = _ops.DataDir;
        return cfg;
    }

    private async void SaveNetworkConfig(bool restartAfter)
    {
        try
        {
            var cfg = BuildNetworkConfigFromInputs();
            _ops.SaveConfig(cfg);
            _shell.Notify("网络与证书配置已保存至 " + _ops.BootstrapConfigPath);
            if (restartAfter)
                await _shell.RunTopActionAsync("正在重启服务以应用新网络配置…", () => _ops.RestartAnyAsync());
            else
                await RefreshPageAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(_shell, ex.Message, "保存失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    public async Task RefreshPageAsync()
    {
        var cfg = _ops.LoadConfig();
        _txtDeployRoot.Text = _ops.Root;
        _txtDataDir.Text = _ops.DataDir;
        _numPort.Value = cfg.Port is >= 1 and <= 65535 ? cfg.Port : 8080;
        _numHttpsPort.Value = cfg.HttpsPort is >= 0 and <= 65535 ? cfg.HttpsPort : 0;
        _chkLan.Checked = cfg.Lan;
        _txtCertPath.Text = cfg.CertPath ?? "";
        _txtCertPwd.Text = cfg.CertPassword ?? "";

        var st = _shell.LastStatus ?? await _ops.ProbeStatusAsync();
        _metricState.Text = st.Healthy ? $"运行中 v{st.Version}" : "已停止";
        _metricState.ForeColor = st.Healthy ? UiKit.SuccessGreen : UiKit.WarnAmber;
        _metricStateSub.Text = st.HttpsUrl != null ? $"{st.BaseUrl} · {st.HttpsUrl}" : st.BaseUrl;

        _metricQueue.Text = $"{st.RunningRuns} / {st.GlobalLimit}";
        _metricQueueSub.Text = $"排队 {st.QueuedRuns} · 单用户上限 {st.PerUserLimit}";

        var (rex, _) = _ops.DetectPdfRenderer();
        var ocrInstalled = _ops.IsOcrInstalled();
        var ocrLabel = !ocrInstalled ? "未装" : (_ops.IsOcrUsable() ? "可用" : "缺解释器");
        try
        {
            var d = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(st.DataDir))!);
            _metricDisk.Text = $"{d.AvailableFreeSpace / 1024 / 1024 / 1024} / {d.TotalSize / 1024 / 1024 / 1024} GB";
        }
        catch { _metricDisk.Text = "— GB"; }
        _metricDiskSub.Text = $"PDF:{(rex != null ? "可用" : "未装")} · OCR:{ocrLabel}";

        if (st.Healthy)
        {
            try
            {
                var sys = await _api.GetAsync("/admin/system");
                if (sys != null)
                {
                    _metricCounts.Text = $"{UiKit.I(sys, "users")} / {UiKit.I(sys, "agents")} / {UiKit.I(sys, "models")}";
                    _metricCountsSub.Text = $"账号/Agent/模型 · 内存 {UiKit.I(sys, "memoryMb")} MB";
                }
            }
            catch { _metricCounts.Text = "— / — / —"; }
        }
        else
        {
            _metricCounts.Text = "离线";
            _metricCountsSub.Text = "启动服务后显示实时统计";
        }

        if (!st.ServiceInstalled)
            _lblServiceInfo.Text = "当前未注册 Windows 系统服务。您可以直接使用顶部“▶ 一键启动服务”免安装运行，或点击下方按钮注册为开机自启系统服务。";
        else if (!st.ServiceBinMatchesCurrent)
            _lblServiceInfo.Text = $"⚠ 检测到已注册的 YGServer 服务指向其它路径（{st.ServiceBinPath}）。点击“注册/更新开机自启系统服务”可切换到当前部署包目录！";
        else
            _lblServiceInfo.Text = $"✔ 已注册开机自启系统服务（{(st.ServiceRunning ? "运行中" : "已停止")}），路径：{st.ServiceBinPath}";

        if (!string.IsNullOrWhiteSpace(st.InitCode))
        {
            _lblInitCode.Visible = true;
            _lblInitCode.Text = $"🔑 尚未创建管理员账号，一次性初始化码：{st.InitCode}（访问 {st.BaseUrl}/setup 完成首次初始化）";
        }
        else
        {
            _lblInitCode.Visible = false;
        }
    }

    private static void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch { }
    }
}

/// <summary>页 2：版本升级、回退、数据库快照备份与恢复、扩展包安装、Doctor 自检与实时日志。</summary>
public sealed class MaintenancePage : IAdminPage
{
    private readonly LauncherOps _ops;
    private readonly MainForm _shell;
    private readonly Panel _root;

    private readonly TextBox _txtUpgradeSource;
    private readonly CheckBox _chkAllowDowngrade;
    private readonly ListBox _lstBackups;
    private readonly TextBox _txtConsoleLog;

    public Control View => _root;

    public MaintenancePage(LauncherOps ops, MainForm shell)
    {
        _ops = ops;
        _shell = shell;

        _root = new Panel { Dock = DockStyle.Fill, BackColor = UiKit.PageBg };
        var split = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Horizontal,
            SplitterDistance = 370,
            BackColor = UiKit.PageBg,
        };

        var topScroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        var topStack = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2 };
        topStack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        topStack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));

        // 左卡：升级与扩展包
        var upgCard = UiKit.Card();
        upgCard.Dock = DockStyle.Fill;
        upgCard.Margin = new Padding(0, 0, 8, 8);
        var upgLayout = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1 };
        upgLayout.Controls.Add(UiKit.SectionTitle("平滑升级与一键回退"));
        upgLayout.Controls.Add(UiKit.MutedLabel("可直接选择 YGServer-update-*.zip 升级压缩包或解压目录，自动完成预检、排空、快照备份、替换与健康检查。"));

        _txtUpgradeSource = UiKit.Input(_ops.UpdateDir, 360);
        upgLayout.Controls.Add(UiKit.LabeledField("升级包 (.zip) 或升级目录路径", _txtUpgradeSource, 420));

        var pickUpgRow = new FlowLayoutPanel { AutoSize = true, WrapContents = true };
        var btnPickZip = UiKit.Btn("选择升级包 (.zip)…", minWidth: 136);
        var btnPickDir = UiKit.Btn("选择文件夹…", minWidth: 108);
        btnPickZip.Click += (_, _) =>
        {
            using var ofd = new OpenFileDialog { Filter = "YGServer 升级包 (*.zip)|*.zip|所有文件 (*.*)|*.*", Title = "选择升级包 ZIP" };
            if (ofd.ShowDialog(_shell) == DialogResult.OK) _txtUpgradeSource.Text = ofd.FileName;
        };
        btnPickDir.Click += (_, _) =>
        {
            using var fbd = new FolderBrowserDialog { SelectedPath = _ops.UpdateDir };
            if (fbd.ShowDialog(_shell) == DialogResult.OK) _txtUpgradeSource.Text = fbd.SelectedPath;
        };
        pickUpgRow.Controls.Add(btnPickZip);
        pickUpgRow.Controls.Add(btnPickDir);
        upgLayout.Controls.Add(pickUpgRow);

        _chkAllowDowngrade = new CheckBox { Text = "允许版本降级安装", AutoSize = true, Margin = new Padding(0, 6, 0, 8) };
        upgLayout.Controls.Add(_chkAllowDowngrade);

        var upgActRow = new FlowLayoutPanel { AutoSize = true, WrapContents = true };
        var btnRunUpgrade = UiKit.PrimaryBtn("执行平滑升级", 128);
        var btnRollback = UiKit.DangerBtn("回退到升级前版本", 142);
        btnRunUpgrade.Click += async (_, _) =>
        {
            if (MessageBox.Show(_shell, $"确认使用以下路径执行升级？\n{_txtUpgradeSource.Text}\n\n数据目录将保持不变，升级失败会自动回滚。",
                "确认升级", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            await _shell.RunTopActionAsync("正在执行平滑升级…", () => _ops.UpgradeFromPackageOrDirAsync(_txtUpgradeSource.Text.Trim(), _chkAllowDowngrade.Checked));
        };
        btnRollback.Click += async (_, _) =>
        {
            if (MessageBox.Show(_shell, "确认回退到最近一次升级前的程序版本与数据库快照？", "确认回退", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            await _shell.RunTopActionAsync("正在执行版本回退…", () => _ops.RollbackAsync());
        };
        upgActRow.Controls.Add(btnRunUpgrade);
        upgActRow.Controls.Add(btnRollback);
        upgLayout.Controls.Add(upgActRow);

        upgLayout.Controls.Add(new Label { Text = "可选增强扩展包", Font = UiKit.FontBold, AutoSize = true, Margin = new Padding(0, 14, 0, 6) });
        var addonRow = new FlowLayoutPanel { AutoSize = true, WrapContents = true };
        var btnInstallPdf = UiKit.Btn("安装 PDF 渲染包", minWidth: 128);
        var btnInstallOcr = UiKit.Btn("安装中文 RapidOCR 包", minWidth: 156);
        btnInstallPdf.Click += async (_, _) => await _shell.RunTopActionAsync("正在安装 PDF 渲染器…", () => _ops.InstallRendererAsync());
        btnInstallOcr.Click += async (_, _) => await _shell.RunTopActionAsync("正在安装中文 RapidOCR 扩展…", () => _ops.InstallOcrAsync());
        addonRow.Controls.Add(btnInstallPdf);
        addonRow.Controls.Add(btnInstallOcr);
        upgLayout.Controls.Add(addonRow);
        upgCard.Controls.Add(upgLayout);

        // 右卡：快照备份与恢复
        var bkCard = UiKit.Card();
        bkCard.Dock = DockStyle.Fill;
        bkCard.Margin = new Padding(8, 0, 0, 8);
        var bkLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4 };
        bkLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        bkLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        bkLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        bkLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        bkLayout.Controls.Add(UiKit.SectionTitle("数据库快照备份与恢复"), 0, 0);
        bkLayout.Controls.Add(UiKit.MutedLabel("支持在线热备份（含用户库、共享项目库与密钥）。每日凌晨 02:00 自动备份。"), 0, 1);

        _lstBackups = new ListBox { Dock = DockStyle.Fill, Height = 160, Font = UiKit.FontSmall, BorderStyle = BorderStyle.FixedSingle };
        bkLayout.Controls.Add(_lstBackups, 0, 2);

        var bkBtnRow = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Margin = new Padding(0, 8, 0, 0) };
        var btnBackupNow = UiKit.PrimaryBtn("立即创建备份", 124);
        var btnRestoreSel = UiKit.DangerBtn("恢复选中备份", 120);
        var btnRestoreBrowse = UiKit.Btn("从其它目录恢复…", minWidth: 128);
        var btnOpenBackupDir = UiKit.Btn("打开备份目录", minWidth: 110);

        btnBackupNow.Click += async (_, _) =>
        {
            await _shell.RunTopActionAsync("正在创建数据库一致性快照…", () => _ops.BackupNowAsync());
        };
        btnRestoreSel.Click += async (_, _) =>
        {
            if (_lstBackups.SelectedItem is not string dir) { MessageBox.Show(_shell, "请先在列表中选择一份备份"); return; }
            if (MessageBox.Show(_shell, $"确认使用以下备份覆盖恢复当前数据库？\n{dir}\n\n（恢复前会自动保护性另存当前数据库）",
                "确认恢复数据", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            await _shell.RunTopActionAsync("正在恢复备份…", () => _ops.RestoreBackupAsync(dir));
        };
        btnRestoreBrowse.Click += async (_, _) =>
        {
            using var fbd = new FolderBrowserDialog { Description = "选择包含 system.db 的备份目录", UseDescriptionForTitle = true };
            if (fbd.ShowDialog(_shell) != DialogResult.OK) return;
            if (MessageBox.Show(_shell, $"确认从以下目录恢复数据？\n{fbd.SelectedPath}", "确认恢复", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            await _shell.RunTopActionAsync("正在恢复备份…", () => _ops.RestoreBackupAsync(fbd.SelectedPath));
        };
        btnOpenBackupDir.Click += (_, _) =>
        {
            try { Directory.CreateDirectory(_ops.BackupDir); Process.Start(new ProcessStartInfo(_ops.BackupDir) { UseShellExecute = true }); } catch { }
        };

        bkBtnRow.Controls.AddRange(new Control[] { btnBackupNow, btnRestoreSel, btnRestoreBrowse, btnOpenBackupDir });
        bkLayout.Controls.Add(bkBtnRow, 0, 3);
        bkCard.Controls.Add(bkLayout);

        topStack.Controls.Add(upgCard, 0, 0);
        topStack.Controls.Add(bkCard, 1, 0);
        topScroll.Controls.Add(topStack);
        split.Panel1.Controls.Add(topScroll);

        // 下半区：Doctor 自检与实时运行日志
        var logCard = UiKit.Card();
        logCard.Dock = DockStyle.Fill;
        var logLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        logLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        logLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var logHeader = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Margin = new Padding(0, 0, 0, 8) };
        logHeader.Controls.Add(UiKit.SectionTitle("环境自检 (Doctor) 与服务运行日志"));
        var btnDoctor = UiKit.PrimaryBtn("运行全面自检 (Doctor)", 168, 32);
        var btnRefreshLogs = UiKit.Btn("刷新最新日志", minWidth: 112, height: 32);
        var btnOpenLogsDir = UiKit.Btn("打开日志文件夹", minWidth: 120, height: 32);

        _txtConsoleLog = UiKit.MultiLineInput("", 220, mono: true, readOnly: true);

        btnDoctor.Click += async (_, _) =>
        {
            btnDoctor.Enabled = false;
            try
            {
                var (problems, report, file) = await _ops.RunDoctorAsync();
                _txtConsoleLog.Text = $"=== 环境完整性自检报告（发现 {problems} 项问题，已保存至 {file}）===\r\n" + report.Replace("\n", "\r\n");
                _shell.Notify(problems == 0 ? "Doctor 自检全部通过" : $"Doctor 自检发现 {problems} 项关注项", problems > 0);
            }
            finally { btnDoctor.Enabled = true; }
        };
        btnRefreshLogs.Click += (_, _) => LoadLogsText();
        btnOpenLogsDir.Click += (_, _) =>
        {
            try { Directory.CreateDirectory(_ops.LogsDir); Process.Start(new ProcessStartInfo(_ops.LogsDir) { UseShellExecute = true }); } catch { }
        };

        logHeader.Controls.AddRange(new Control[] { btnDoctor, btnRefreshLogs, btnOpenLogsDir });
        logLayout.Controls.Add(logHeader, 0, 0);
        logLayout.Controls.Add(_txtConsoleLog, 0, 1);
        logCard.Controls.Add(logLayout);
        split.Panel2.Controls.Add(logCard);

        _ops.OnLog += line =>
        {
            if (_txtConsoleLog.IsDisposed || !_txtConsoleLog.IsHandleCreated) return;
            _txtConsoleLog.BeginInvoke(() =>
            {
                _txtConsoleLog.AppendText(line + Environment.NewLine);
            });
        };

        _root.Controls.Add(split);
    }

    private void LoadLogsText()
    {
        _txtConsoleLog.Text = _ops.ReadLatestFileLogs(220).Replace("\r\n", "\n").Replace("\n", "\r\n");
        _txtConsoleLog.SelectionStart = _txtConsoleLog.TextLength;
        _txtConsoleLog.ScrollToCaret();
    }

    public Task RefreshPageAsync()
    {
        _lstBackups.Items.Clear();
        foreach (var d in _ops.ListBackupDirectories())
            _lstBackups.Items.Add(d);
        LoadLogsText();
        return Task.CompletedTask;
    }
}
