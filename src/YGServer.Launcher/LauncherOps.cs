using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using YGServer.Kernel;

namespace YGServer.Launcher;

public sealed class LauncherConfig
{
    public int Port { get; set; } = 8080;
    public bool Lan { get; set; }
    public int HttpsPort { get; set; }
    public string? CertPath { get; set; }
    public string? CertPassword { get; set; }
    public string? DataDir { get; set; }
    /// <summary>OCR 子进程使用的 Python 解释器绝对路径（安装 OCR 扩展包时自动写入）。</summary>
    public string? OcrPython { get; set; }
    public long MaxUploadBytes { get; set; }
}

public sealed record RuntimeStatus(
    bool Healthy,
    string Version,
    bool ServiceInstalled,
    bool ServiceRunning,
    string? ServiceBinPath,
    bool ServiceBinMatchesCurrent,
    int? DirectHostPid,
    string BaseUrl,
    string? HttpsUrl,
    string DeploymentRoot,
    string ConfigFile,
    string DataDir,
    string LogsDir,
    string BackupDir,
    int RunningRuns,
    int QueuedRuns,
    int GlobalLimit,
    int PerUserLimit,
    bool Draining,
    string? InitCode);

/// <summary>
/// 桌面可视化管理端与命令行共用的核心运维服务：
/// 支持三目录结构（source / deployment / data）、一键免安装直接启动服务或管理系统服务、
/// 数据目录在线/离线安全迁移、ZIP 升级/回退、快照备份/恢复、Doctor 自检与扩展包管理。
/// </summary>
public sealed class LauncherOps
{
    public const string ServiceName = "YGServer";

    private readonly ConcurrentQueue<string> _consoleBuffer = new();
    private Process? _managedHostProcess;
    public bool AllowSelfSignedTls { get; set; }

    public string Root { get; }
    public string AppDir => Path.Combine(Root, "app");
    public string WebDir => Path.Combine(Root, "web");
    public string ResourcesDir => Path.Combine(Root, "resources");
    public string AddonsDir => Path.Combine(Root, "addons");
    public string UpdateDir => Path.Combine(Root, "update");
    public string BootstrapConfigPath => DeploymentLayout.BootstrapConfigFile(Root);
    public string ActiveConfigPath => DeploymentLayout.ResolveConfigFile(Root);

    public string DataDir => DeploymentLayout.NormalizeDataDirectory(Root, LoadConfig().DataDir);
    public string DataConfigDir => DeploymentLayout.ConfigDirectory(DataDir);
    public string LogsDir => DeploymentLayout.LogsDirectory(DataDir);
    public string BackupDir => DeploymentLayout.BackupDirectory(DataDir);
    public string ControlTokenPath => Path.Combine(DataConfigDir, "control.token");
    public string InitCodePath => Path.Combine(DataConfigDir, "init-code.txt");

    public event Action<string>? OnLog;

    public LauncherOps(string? root = null, bool allowSelfSignedTls = false)
    {
        var detected = root
            ?? Environment.GetEnvironmentVariable("YGSERVER_ROOT")
            ?? AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        Root = DeploymentLayout.TrimTrailingSeparator(Path.GetFullPath(detected));
        AllowSelfSignedTls = allowSelfSignedTls;
    }

    public void EmitLog(string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        _consoleBuffer.Enqueue(line);
        while (_consoleBuffer.Count > 600 && _consoleBuffer.TryDequeue(out _)) { }
        OnLog?.Invoke(line);
    }

    public IReadOnlyList<string> RecentBufferedLogs() => _consoleBuffer.ToArray();

    public LauncherConfig LoadConfig()
    {
        try
        {
            var f = ActiveConfigPath;
            if (!File.Exists(f)) return new LauncherConfig();
            return JsonSerializer.Deserialize<LauncherConfig>(File.ReadAllText(f), Json.Options) ?? new LauncherConfig();
        }
        catch
        {
            return new LauncherConfig();
        }
    }

    public void SaveConfig(LauncherConfig cfg)
    {
        var f = BootstrapConfigPath;
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        File.WriteAllText(f, Json.Serialize(cfg));
    }

    public string BaseUrl()
    {
        var c = LoadConfig();
        var cert = DeploymentLayout.ResolveCertPath(Root, DataDir, c.CertPath);
        var mainPortIsHttps = !string.IsNullOrEmpty(cert) && File.Exists(cert) && (c.HttpsPort <= 0 || c.HttpsPort == c.Port);
        return $"{(mainPortIsHttps ? "https" : "http")}://127.0.0.1:{(c.Port > 0 ? c.Port : 8080)}";
    }

    public string? HttpsUrl()
    {
        var c = LoadConfig();
        var cert = DeploymentLayout.ResolveCertPath(Root, DataDir, c.CertPath);
        if (string.IsNullOrEmpty(cert) || !File.Exists(cert)) return null;
        var p = c.HttpsPort > 0 ? c.HttpsPort : c.Port;
        return $"https://127.0.0.1:{p}";
    }

    public HttpClient CreateControlHttpClient(TimeSpan? timeout = null)
    {
        var h = new HttpClientHandler();
        var url = BaseUrl();
        if (AllowSelfSignedTls || url.StartsWith("https://127.0.0.1:", StringComparison.OrdinalIgnoreCase))
            h.ServerCertificateCustomValidationCallback = (_, _, _, _) => true;
        var c = new HttpClient(h) { Timeout = timeout ?? TimeSpan.FromSeconds(30) };
        if (File.Exists(ControlTokenPath))
        {
            try { c.DefaultRequestHeaders.Add("X-YG-Control", File.ReadAllText(ControlTokenPath).Trim()); } catch { }
        }
        return c;
    }

    public async Task<JsonElement?> ControlRequestAsync(string method, string path, object? body = null, TimeSpan? timeout = null)
    {
        try
        {
            using var c = CreateControlHttpClient(timeout);
            using var req = new HttpRequestMessage(new HttpMethod(method), BaseUrl() + "/api/v1/control" + path);
            if (body != null) req.Content = JsonContent.Create(body);
            using var resp = await c.SendAsync(req);
            if (!resp.IsSuccessStatusCode) return null;
            var txt = await resp.Content.ReadAsStringAsync();
            return string.IsNullOrWhiteSpace(txt) ? null : JsonDocument.Parse(txt).RootElement.Clone();
        }
        catch
        {
            return null;
        }
    }

    public async Task<bool> WaitHealthyAsync(int seconds)
    {
        for (var i = 0; i < seconds * 2; i++)
        {
            try
            {
                using var c = CreateControlHttpClient(TimeSpan.FromSeconds(2));
                using var r = await c.GetAsync(BaseUrl() + "/healthz");
                if (r.IsSuccessStatusCode) return true;
            }
            catch { }
            await Task.Delay(500);
        }
        return false;
    }

    public async Task<RuntimeStatus> ProbeStatusAsync()
    {
        var (svcInstalled, svcRunning, svcBin) = QueryWindowsServiceInfo();
        var hostExe = Path.Combine(AppDir, "YGServer.Host.exe");
        var binMatches = svcInstalled && !string.IsNullOrEmpty(svcBin)
            && svcBin.Contains(hostExe, StringComparison.OrdinalIgnoreCase);

        int? directPid = null;
        if (OperatingSystem.IsWindows())
        {
            try
            {
                var procs = Process.GetProcessesByName("YGServer.Host");
                if (procs.Length > 0 && !svcRunning) directPid = procs[0].Id;
                foreach (var p in procs) p.Dispose();
            }
            catch { }
        }

        var healthy = false;
        var version = Manifest.Load(Path.Combine(AppDir, "app.manifest.json"))?.Version ?? VersionString();
        int runningRuns = 0, queuedRuns = 0, globalLimit = 8, perUserLimit = 2;
        var draining = false;

        try
        {
            using var c = CreateControlHttpClient(TimeSpan.FromSeconds(2));
            using var hr = await c.GetAsync(BaseUrl() + "/healthz");
            if (hr.IsSuccessStatusCode)
            {
                healthy = true;
                var hj = JsonDocument.Parse(await hr.Content.ReadAsStringAsync()).RootElement;
                if (hj.TryGetProperty("version", out var vp) && vp.GetString() is { } vs) version = vs;
            }
        }
        catch { }

        if (healthy)
        {
            var ctl = await ControlRequestAsync("GET", "/status", timeout: TimeSpan.FromSeconds(3));
            if (ctl is { } st)
            {
                if (st.TryGetProperty("draining", out var dr)) draining = dr.GetBoolean();
                if (st.TryGetProperty("queue", out var q))
                {
                    if (q.TryGetProperty("runningRuns", out var rr)) runningRuns = rr.GetInt32();
                    if (q.TryGetProperty("queuedRuns", out var qr)) queuedRuns = qr.GetInt32();
                    if (q.TryGetProperty("globalLimit", out var gl)) globalLimit = gl.GetInt32();
                    if (q.TryGetProperty("perUserLimit", out var pl)) perUserLimit = pl.GetInt32();
                }
            }
        }

        string? initCode = null;
        try { if (File.Exists(InitCodePath)) initCode = File.ReadAllText(InitCodePath).Trim(); } catch { }

        return new RuntimeStatus(
            healthy,
            version,
            svcInstalled,
            svcRunning,
            svcBin,
            binMatches,
            directPid,
            BaseUrl(),
            HttpsUrl(),
            Root,
            BootstrapConfigPath,
            DataDir,
            LogsDir,
            BackupDir,
            runningRuns,
            queuedRuns,
            globalLimit,
            perUserLimit,
            draining,
            initCode);
    }

    /// <summary>
    /// 一键直接启动服务（商业化核心入口）：
    /// 1. 若已在运行则直接返回成功；
    /// 2. 自动补齐 config/server.json 与数据目录结构；
    /// 3. 若已注册指向当前目录的 Windows 服务且具备管理员权限，优先启动系统服务；
    /// 4. 否则无需管理员权限、无需注册系统服务，直接以后台托管进程拉起 YGServer.Host.exe 并实时捕获日志。
    /// </summary>
    public async Task<(bool ok, string message)> StartQuickAsync()
    {
        if (await WaitHealthyAsync(1))
            return (true, $"服务已在运行中（{BaseUrl()}）");

        var hostExe = Path.Combine(AppDir, "YGServer.Host.exe");
        if (OperatingSystem.IsWindows() && !File.Exists(hostExe))
            return (false, $"找不到服务端主程序：{hostExe}，请确认部署包完整");

        EnsureDirectoriesAndBootstrapConfig();

        var cfg = LoadConfig();
        var port = cfg.Port > 0 ? cfg.Port : 8080;
        if (IsTcpPortInUse(port))
            return (false, $"端口 {port} 已被其它程序占用，请在“服务与数据目录”页修改端口后再启动");

        var (svcInstalled, _, svcBin) = QueryWindowsServiceInfo();
        var binMatches = svcInstalled && !string.IsNullOrEmpty(svcBin) && svcBin.Contains(hostExe, StringComparison.OrdinalIgnoreCase);

        if (OperatingSystem.IsWindows() && binMatches && IsAdministrator())
        {
            EmitLog("检测到已注册的 YGServer 系统服务，正在通过 Windows 服务管理器启动…");
            if (Sc("start"))
            {
                if (await WaitHealthyAsync(35))
                {
                    EmitLog($"✔ Windows 服务已启动并就绪：{BaseUrl()}");
                    return (true, $"系统服务已启动：{BaseUrl()}");
                }
                return (false, $"Windows 服务已触发启动，但健康检查超时，请查看日志：{LogsDir}");
            }
        }

        EmitLog($"正在直接启动 YGServer 后台服务进程（端口 {port}，数据目录 {DataDir}）…");
        try
        {
            var psi = new ProcessStartInfo(hostExe)
            {
                WorkingDirectory = Root,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            psi.Environment["YGSERVER_ROOT"] = Root;
            var proc = Process.Start(psi);
            if (proc == null) return (false, "无法启动 YGServer.Host.exe 进程");

            _managedHostProcess = proc;
            proc.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) EmitLog("[Host] " + e.Data); };
            proc.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) EmitLog("[Host] " + e.Data); };
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            if (await WaitHealthyAsync(35))
            {
                EmitLog($"✔ 服务已直接启动并就绪（PID {proc.Id}）：{BaseUrl()}");
                return (true, $"服务已一键启动（PID {proc.Id}）：{BaseUrl()}");
            }

            var exited = proc.HasExited ? $"（进程已退出，代码 {proc.ExitCode}）" : "";
            return (false, $"服务进程未能通过健康检查{exited}，请查看右侧/下方运行日志");
        }
        catch (Exception e)
        {
            EmitLog("✘ 直接启动失败：" + e.Message);
            return (false, "直接启动失败：" + e.Message);
        }
    }

    public async Task<(bool ok, string message)> StopAnyAsync()
    {
        var (svcInstalled, svcRunning, _) = QueryWindowsServiceInfo();
        if (svcInstalled && svcRunning)
        {
            if (!IsAdministrator())
                return RunElevatedSelf("stop", "停止系统服务");

            EmitLog("正在停止 YGServer Windows 系统服务…");
            if (!await StopServiceAndWaitGoneAsync("停止服务"))
                return (false, "Windows 服务未能完全停止，请检查是否有阻塞进程");
            EmitLog("✔ Windows 系统服务已停止");
            return (true, "系统服务已停止");
        }

        // 停止直接启动的进程
        EmitLog("正在请求后台服务优雅停机…");
        await ControlRequestAsync("POST", "/shutdown", timeout: TimeSpan.FromSeconds(5));
        if (await WaitProcessGoneAsync(15))
        {
            EmitLog("✔ 后台服务进程已优雅退出");
            return (true, "服务已停止");
        }

        if (OperatingSystem.IsWindows())
        {
            try
            {
                foreach (var p in Process.GetProcessesByName("YGServer.Host"))
                {
                    try { p.Kill(entireProcessTree: true); } catch { }
                    p.Dispose();
                }
            }
            catch { }
        }

        var gone = await WaitProcessGoneAsync(5);
        EmitLog(gone ? "✔ 服务进程已终止" : "✘ 仍有 YGServer.Host 进程未退出");
        return gone ? (true, "服务已停止") : (false, "无法结束 YGServer.Host 进程，可能需要管理员权限");
    }

    public async Task<(bool ok, string message)> RestartAnyAsync()
    {
        var (svcInstalled, svcRunning, _) = QueryWindowsServiceInfo();
        var stopRes = await StopAnyAsync();
        if (!stopRes.ok) return stopRes;
        await Task.Delay(800);
        if (svcInstalled && svcRunning && IsAdministrator())
        {
            Sc("start");
            var ok = await WaitHealthyAsync(35);
            return ok ? (true, $"系统服务已重启：{BaseUrl()}") : (false, "重启后健康检查未通过，请查看日志");
        }
        return await StartQuickAsync();
    }

    /// <summary>供宿主切换数据目录后异步调用：等待停机 → 重启服务 → 若健康检查失败自动回滚配置。</summary>
    public async Task<int> ApplyRestartWithAutoRevertAsync()
    {
        var (svcInstalled, _, _) = QueryWindowsServiceInfo();
        if (svcInstalled && IsAdministrator())
        {
            await StopServiceAndWaitGoneAsync("配置变更重启");
            Sc("start");
            if (await WaitHealthyAsync(45)) return 0;

            var prev = BootstrapConfigPath + ".prev";
            if (File.Exists(prev))
            {
                await StopServiceAndWaitGoneAsync("健康检查失败回滚配置");
                File.Copy(prev, BootstrapConfigPath, true);
                Sc("start");
                await WaitHealthyAsync(30);
            }
            return 1;
        }

        await WaitProcessGoneAsync(20);
        var (ok, _) = await StartQuickAsync();
        return ok ? 0 : 1;
    }

    public async Task<(bool ok, string message)> SwitchDataDirectoryOfflineOrOnlineAsync(string targetDir, bool copyCurrent, bool restartIfRunning = true)
    {
        var err = DeploymentLayout.ValidateDataDirectory(Root, targetDir, DataDir, copyCurrent);
        if (err != null) return (false, err);

        var normalized = DeploymentLayout.NormalizeDataDirectory(Root, targetDir);
        var previous = DataDir;

        // 如果服务正在运行，直接走服务端在线原子备份切换接口
        if (await WaitHealthyAsync(1))
        {
            try
            {
                using var http = CreateControlHttpClient(TimeSpan.FromMinutes(10));
                using var resp = await http.PostAsJsonAsync(BaseUrl() + "/api/v1/admin/storage/data-dir", new
                {
                    dataDir = normalized,
                    copyCurrent,
                    restartNow = false,
                });
                var text = await resp.Content.ReadAsStringAsync();
                if (!resp.IsSuccessStatusCode)
                    return (false, ExtractApiError(text) ?? $"在线切换失败：HTTP {(int)resp.StatusCode}");

                EmitLog($"✔ 已在线完成数据目录配置：{normalized}");
                if (restartIfRunning && !DeploymentLayout.PathsEqual(previous, normalized))
                {
                    EmitLog("正在重启服务以挂载新数据目录…");
                    var rs = await RestartAnyAsync();
                    if (!rs.ok) return (false, $"数据已就绪但重启失败：{rs.message}");
                }
                return (true, $"数据目录已切换并生效：{normalized}");
            }
            catch (Exception e)
            {
                return (false, "在线切换数据目录异常：" + e.Message);
            }
        }

        // 离线模式：确认无残留宿主进程后安全复制 SQLite 数据库（含 wal/shm）与附属资料
        if (!await WaitProcessGoneAsync(5))
            return (false, "检测到 YGServer.Host 进程仍在退出中，请稍候再试");

        try
        {
            Directory.CreateDirectory(normalized);
            foreach (var sub in new[] { "config", "secrets", "logs", "backup", "budget" })
                Directory.CreateDirectory(Path.Combine(normalized, sub));

            var probe = Path.Combine(normalized, ".yg-probe-" + Guid.NewGuid().ToString("N")[..6]);
            File.WriteAllText(probe, "ok");
            File.Delete(probe);

            if (copyCurrent && !DeploymentLayout.PathsEqual(previous, normalized) && Directory.Exists(previous))
            {
                EmitLog($"正在复制现有数据从 {previous} 到 {normalized} …");
                CopyDataOffline(previous, normalized);
            }

            HardenDirectory(normalized);

            var cfg = LoadConfig();
            cfg.DataDir = normalized;
            if (!string.IsNullOrWhiteSpace(cfg.CertPath) && DeploymentLayout.IsWithin(previous, cfg.CertPath))
            {
                var migratedCert = Path.Combine(DeploymentLayout.ConfigDirectory(normalized), Path.GetFileName(cfg.CertPath));
                if (File.Exists(migratedCert)) cfg.CertPath = migratedCert;
            }
            SaveConfig(cfg);
            EmitLog($"✔ 数据目录已更新为：{normalized}");
            return (true, $"数据目录已更新为：{normalized}");
        }
        catch (Exception e)
        {
            return (false, "离线切换数据目录失败：" + e.Message);
        }
    }

    public async Task<(bool ok, string message)> InstallWindowsServiceAsync(LauncherConfig? overrideCfg = null, bool withRenderer = false)
    {
        if (!IsAdministrator())
            return RunElevatedSelf(BuildInstallArgs(overrideCfg ?? LoadConfig()), "注册系统服务");

        var host = Path.Combine(AppDir, "YGServer.Host.exe");
        if (OperatingSystem.IsWindows() && !File.Exists(host))
            return (false, $"找不到 {host}，请确认部署包解压完整");

        EmitLog("[1/6] 校验程序与资源清单…");
        var mf = Manifest.Load(Path.Combine(AppDir, "app.manifest.json"));
        if (mf != null)
        {
            var bad = mf.Verify(AppDir);
            if (bad.Count > 0) return (false, "程序文件校验失败：" + string.Join("；", bad.Take(5)));
        }
        var rf = Manifest.Load(Path.Combine(ResourcesDir, "resources.manifest.json"));
        if (rf != null)
        {
            var bad = rf.Verify(ResourcesDir);
            if (bad.Count > 0) return (false, "资源文件校验失败：" + string.Join("；", bad.Take(5)));
        }

        var cfg = overrideCfg ?? LoadConfig();
        if (cfg.Port <= 0) cfg.Port = 8080;
        var targetData = DeploymentLayout.NormalizeDataDirectory(Root, cfg.DataDir);
        var valErr = DeploymentLayout.ValidateDataDirectory(Root, targetData);
        if (valErr != null) return (false, valErr);
        cfg.DataDir = targetData;

        // 若当前有直接启动的 Host 进程，先优雅停掉以免占住端口
        if (!ServiceExists() && !await WaitProcessGoneAsync(1))
        {
            EmitLog("检测到正在运行的直接启动服务进程，先平滑停止以切换为系统服务…");
            await StopAnyAsync();
        }

        EmitLog($"[2/6] 创建配置与数据目录（{targetData}）…");
        SaveConfig(cfg);
        EnsureDirectoriesAndBootstrapConfig();

        EmitLog("[3/6] 注册 Windows 开机自启服务…");
        if (OperatingSystem.IsWindows())
        {
            if (ServiceExists())
            {
                await StopServiceAndWaitGoneAsync("更新系统服务配置");
                RunProc("sc.exe", "config", ServiceName, "binPath=", $"\"{host}\" --service", "start=", "auto");
            }
            else
            {
                var (c, outp) = RunProc("sc.exe", "create", ServiceName, "binPath=", $"\"{host}\" --service",
                    "start=", "auto", "DisplayName=", "YGServer Agent 服务", "obj=", "NT AUTHORITY\\LocalService");
                if (c != 0) return (false, "注册服务失败：" + outp.Trim());
            }
            RunProc("sc.exe", "description", ServiceName, "YGServer：商业化 Agent 内核与投研项目管理服务");
            RunProc("sc.exe", "failure", ServiceName, "reset=", "86400", "actions=", "restart/60000/restart/60000/restart/60000");
            HardenDirectory(targetData);
            HardenDirectory(LogsDir);
            HardenDirectory(BackupDir);
        }

        EmitLog("[4/6] 配置防火墙规则…");
        if (OperatingSystem.IsWindows())
        {
            RunProc("netsh.exe", "advfirewall", "firewall", "delete", "rule", "name=YGServer");
            if (cfg.Lan)
                RunProc("netsh.exe", "advfirewall", "firewall", "add", "rule", "name=YGServer", "dir=in", "action=allow", "protocol=TCP", $"localport={cfg.Port}");
            if (cfg.Lan && cfg.HttpsPort > 0)
            {
                RunProc("netsh.exe", "advfirewall", "firewall", "delete", "rule", $"name=YGServer HTTPS {cfg.HttpsPort}");
                RunProc("netsh.exe", "advfirewall", "firewall", "add", "rule", $"name=YGServer HTTPS {cfg.HttpsPort}", "dir=in", "action=allow", "protocol=TCP", $"localport={cfg.HttpsPort}");
            }
        }

        EmitLog("[5/6] 启动系统服务并执行健康检查…");
        if (!Sc("start")) return (false, $"服务启动失败，请查看日志目录 {LogsDir}");
        if (OperatingSystem.IsWindows() && !await WaitHealthyAsync(60))
            return (false, $"服务未能在 60 秒内就绪，请执行自检并检查日志 {LogsDir}");

        if (withRenderer) await InstallRendererAsync();

        EmitLog($"[6/6] ✔ 系统服务部署完成：{BaseUrl()}");
        return (true, $"系统服务已安装并启动：{BaseUrl()}");
    }

    public async Task<(bool ok, string message)> UninstallWindowsServiceAsync(bool purgeData = false)
    {
        if (!IsAdministrator())
            return RunElevatedSelf(purgeData ? "uninstall --purge-data" : "uninstall", "卸载系统服务");

        await StopServiceAndWaitGoneAsync("卸载服务");
        if (OperatingSystem.IsWindows())
        {
            RunProc("sc.exe", "delete", ServiceName);
            RunProc("netsh.exe", "advfirewall", "firewall", "delete", "rule", "name=YGServer");
        }
        if (purgeData)
        {
            if (Directory.Exists(DataDir)) Directory.Delete(DataDir, true);
        }
        EmitLog("✔ Windows 系统服务已卸载" + (purgeData ? "，数据目录已清除" : "（数据目录完好保留）"));
        return (true, "系统服务已卸载" + (purgeData ? "，数据已清除" : "（数据已保留）"));
    }

    /// <summary>支持直接传入 .zip 升级包文件或解压后的升级目录。</summary>
    public async Task<(bool ok, string message)> UpgradeFromPackageOrDirAsync(string fromPath, bool allowDowngrade)
    {
        if (string.IsNullOrWhiteSpace(fromPath)) fromPath = UpdateDir;
        string? tempExtractDir = null;
        try
        {
            var sourceDir = fromPath;
            if (File.Exists(fromPath) && fromPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                tempExtractDir = Path.Combine(UpdateDir, "_zip_" + DateTime.Now.ToString("yyyyMMddHHmmss"));
                EmitLog($"正在解压升级包 {Path.GetFileName(fromPath)} …");
                Directory.CreateDirectory(tempExtractDir);
                ZipFile.ExtractToDirectory(fromPath, tempExtractDir, true);
                sourceDir = tempExtractDir;
            }

            if (!Directory.Exists(sourceDir))
                return (false, $"找不到升级源：{fromPath}");

            string[] parts = { "app", "web", "resources", "runtime" };
            var src = parts.Any(p => Directory.Exists(Path.Combine(sourceDir, p)))
                ? sourceDir
                : Directory.GetDirectories(sourceDir).FirstOrDefault(d => parts.Any(p => Directory.Exists(Path.Combine(d, p)))) ?? sourceDir;

            var present = parts.Where(p => Directory.Exists(Path.Combine(src, p))).ToList();
            if (present.Count == 0)
                return (false, "所选路径中没有找到有效的升级内容（app / web / resources）");

            var (svcInstalled, svcRunning, _) = QueryWindowsServiceInfo();
            if (svcInstalled && !IsAdministrator())
                return (false, "系统服务模式下升级需要管理员权限，请右键以管理员身份运行 YGServer.exe");

            EmitLog($"[1/6] 预检升级内容：{string.Join("、", present)}");
            var cur = Manifest.Load(Path.Combine(AppDir, "app.manifest.json"));
            foreach (var p in present)
            {
                var m = Manifest.Load(Path.Combine(src, p, p == "app" ? "app.manifest.json" : p == "resources" ? "resources.manifest.json" : "none"));
                if (m == null)
                {
                    if (p is "app" or "resources") return (false, $"{p} 缺少完整性清单 manifest，拒绝升级");
                    continue;
                }
                var bad = m.Verify(Path.Combine(src, p));
                if (bad.Count > 0) return (false, $"{p} 文件校验未通过（未停服、未改动）：" + string.Join("；", bad.Take(5)));
                if (p == "app" && cur != null)
                {
                    if (m.SchemaVersion < cur.SchemaVersion)
                        return (false, "升级包数据库 Schema 版本低于当前版本，不支持降级");
                    if (!allowDowngrade && CompareVersions(m.Version, cur.Version) < 0)
                        return (false, $"检测到版本降级（{cur.Version} → {m.Version}），如需强制降级请勾选允许降级");
                }
            }

            var wasHealthy = await WaitHealthyAsync(1);
            EmitLog("[2/6] 排空运行中任务…");
            await ControlRequestAsync("POST", "/drain?seconds=300", timeout: TimeSpan.FromMinutes(6));

            EmitLog("[3/6] 创建数据库一致性快照…");
            var snap = await ControlRequestAsync("POST", "/backup", timeout: TimeSpan.FromMinutes(5));
            var snapDir = snap?.GetProperty("dir").GetString();

            EmitLog("[4/6] 停止服务并等待句柄释放…");
            var stopRes = await StopAnyAsync();
            if (!stopRes.ok) return (false, "升级前停服失败，已安全中止：" + stopRes.message);

            Directory.CreateDirectory(BackupDir);
            var bk = Path.Combine(BackupDir, "upgrade-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            var files = Path.Combine(bk, "files");
            Directory.CreateDirectory(files);

            if (snapDir == null)
            {
                snapDir = Path.Combine(bk, "db");
                Directory.CreateDirectory(snapDir);
                CopyDbsOffline(DataDir, snapDir);
            }

            EmitLog("[5/6] 归档旧部署组件并写入新版本…");
            foreach (var p in present)
            {
                var live = Path.Combine(Root, p);
                var dest = Path.Combine(files, p);
                // 归档目标可能已存在（例如上一轮升级失败留下的残留）：先清掉再 Move。
                // 否则 Directory.Move 会抛异常（旧内容原地保留），而后续 CopyDirRecursive 往
                // 已存在的 live 里复制，最终会把「app\app\、app\data\、app\update\」这种嵌套
                // 结构写进线上目录 —— 线上就因此回退后服务起不来。
                if (Directory.Exists(dest)) Directory.Delete(dest, true);
                if (Directory.Exists(live)) Directory.Move(live, dest);
                // 写入前清空目标目录，避免上一版的残留文件混进新版本
                if (Directory.Exists(live)) Directory.Delete(live, true);
                CopyDirRecursive(Path.Combine(src, p), live);
            }
            File.WriteAllText(Path.Combine(BackupDir, "last-upgrade.json"),
                JsonSerializer.Serialize(new { backup = bk, snapshot = snapDir, parts = present, at = DateTimeOffset.Now }));

            EmitLog("[6/6] 重启服务并执行健康检查…");
            bool healthyNow;
            if (svcInstalled && svcRunning)
            {
                Sc("start");
                healthyNow = !OperatingSystem.IsWindows() || await WaitHealthyAsync(90);
            }
            else if (wasHealthy)
            {
                var st = await StartQuickAsync();
                healthyNow = st.ok;
            }
            else
            {
                healthyNow = true;
            }

            if (!healthyNow)
            {
                EmitLog("✘ 新版本健康检查未通过，正在自动回退至升级前版本…");
                await RollbackAsync();
                return (false, "升级后健康检查失败，已自动回退到旧版本与数据库快照");
            }

            if (tempExtractDir == null) ArchivePackageDirs(src, present, bk);

            // **恢复受理新任务**：升级前排空（drain）只负责等旧任务跑完，不会自动恢复受理。
            // 不在这里恢复的话，升级完成后服务会一直停在 draining —— 用户发任何任务都会被
            // 拒成「服务正在升级维护，暂不受理新任务」，且没有任何自愈手段（只能重启或手工
            // 调 /control/resume-accepting）。线上就踩过这个坑：升级后所有新任务全部卡住。
            try
            {
                await ControlRequestAsync("POST", "/resume-accepting", timeout: TimeSpan.FromSeconds(30));
                EmitLog("已恢复受理新任务");
            }
            catch (Exception e) { EmitLog("⚠ 恢复受理新任务失败（服务可能仍不接受新任务）：" + e.Message); }

            EmitLog($"✔ 升级完成！备份保存在 {bk}");
            return (true, $"升级完成，旧版本备份在 {bk}");
        }
        finally
        {
            if (tempExtractDir != null && Directory.Exists(tempExtractDir))
            {
                try { Directory.Delete(tempExtractDir, true); } catch { }
            }
        }
    }

    public async Task<(bool ok, string message)> RollbackAsync()
    {
        var f = Path.Combine(BackupDir, "last-upgrade.json");
        var legacyF = Path.Combine(Root, "backup", "last-upgrade.json");
        if (!File.Exists(f) && File.Exists(legacyF)) f = legacyF;
        if (!File.Exists(f)) return (false, "没有找到可回退的升级记录（last-upgrade.json）");

        var j = JsonDocument.Parse(File.ReadAllText(f)).RootElement;
        var bk = j.GetProperty("backup").GetString()!;
        var snap = j.GetProperty("snapshot").GetString()!;
        var parts = j.GetProperty("parts").EnumerateArray().Select(x => x.GetString()!).ToList();

        var (svcInstalled, svcRunning, _) = QueryWindowsServiceInfo();
        var wasHealthy = await WaitHealthyAsync(1);
        var stopRes = await StopAnyAsync();
        if (!stopRes.ok) return (false, "回退前停服失败：" + stopRes.message);

        foreach (var p in parts)
        {
            var old = Path.Combine(bk, "files", p);
            if (!Directory.Exists(old)) continue;
            var live = Path.Combine(Root, p);
            var failed = Path.Combine(bk, "failed-" + p);
            if (Directory.Exists(live))
            {
                if (Directory.Exists(failed)) Directory.Delete(failed, true);
                Directory.Move(live, failed);
            }
            // 回退同样要保证目标目录干净：上一轮失败留下的嵌套结构不能被原样复制回来
            if (Directory.Exists(live)) Directory.Delete(live, true);
            CopyDirRecursive(old, live);
        }

        if (Directory.Exists(snap)) CopyDbsOffline(snap, DataDir);
        File.Move(f, f + ".done", true);

        if (svcInstalled && svcRunning)
        {
            Sc("start");
            if (OperatingSystem.IsWindows() && !await WaitHealthyAsync(60))
                return (false, "回退后服务仍未就绪，请运行自检");
        }
        else if (wasHealthy)
        {
            await StartQuickAsync();
        }

        EmitLog("✔ 已回退至升级前的程序与数据库快照");
        return (true, "已成功回退到升级前版本与数据库快照");
    }

    public async Task<(bool ok, string message)> BackupNowAsync()
    {
        var r = await ControlRequestAsync("POST", "/backup", timeout: TimeSpan.FromMinutes(5));
        if (r is { } j && j.TryGetProperty("dir", out var d))
        {
            var path = d.GetString() ?? "";
            EmitLog("✔ 在线备份完成：" + path);
            return (true, path);
        }

        // 离线兜底备份
        if (!await WaitProcessGoneAsync(2))
            return (false, "无法连接服务控制接口进行在线备份，请确认服务正常响应后再试");

        var offlineDir = Path.Combine(BackupDir, "offline-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        Directory.CreateDirectory(offlineDir);
        CopyDbsOffline(DataDir, offlineDir);
        var sec = DeploymentLayout.SecretsDirectory(DataDir);
        if (Directory.Exists(sec)) CopyDirRecursive(sec, Path.Combine(offlineDir, "secrets"));
        var cfg = DeploymentLayout.ConfigDirectory(DataDir);
        if (Directory.Exists(cfg)) CopyDirRecursive(cfg, Path.Combine(offlineDir, "config"));
        EmitLog("✔ 离线备份完成：" + offlineDir);
        return (true, offlineDir);
    }

    public async Task<(bool ok, string message)> RestoreBackupAsync(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir) || !File.Exists(Path.Combine(dir, "system.db")))
            return (false, "请选择包含 system.db 的有效备份文件夹");

        var (svcInstalled, svcRunning, _) = QueryWindowsServiceInfo();
        var wasHealthy = await WaitHealthyAsync(1);
        var stopRes = await StopAnyAsync();
        if (!stopRes.ok) return (false, "恢复备份前无法停止服务：" + stopRes.message);

        var pre = Path.Combine(BackupDir, "pre-restore-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        Directory.CreateDirectory(pre);
        CopyDbsOffline(DataDir, pre);
        CopyDbsOffline(dir, DataDir);

        var sec = Path.Combine(dir, "secrets");
        if (Directory.Exists(sec)) CopyDirRecursive(sec, DeploymentLayout.SecretsDirectory(DataDir));

        if (svcInstalled && svcRunning)
        {
            Sc("start");
            await WaitHealthyAsync(35);
        }
        else if (wasHealthy)
        {
            await StartQuickAsync();
        }

        EmitLog($"✔ 已从备份恢复数据（恢复前状态已自动另存至 {pre}）");
        return (true, $"恢复成功！恢复前的数据库已保护性备份至：{pre}");
    }

    public async Task<(bool ok, string codeOrMessage)> ResetAdminAsync()
    {
        var r = await ControlRequestAsync("POST", "/reset-admin");
        if (r == null) return (false, "服务当前未运行，请先点击“一键启动服务”后再重置管理员");
        var code = r.Value.GetProperty("code").GetString() ?? "";
        EmitLog($"✔ 已生成新的一次性管理员初始化码：{code}");
        return (true, code);
    }

    public async Task<(int problems, string reportText, string reportPath)> RunDoctorAsync()
    {
        var sb = new StringBuilder();
        var problems = 0;
        void L(string s, bool bad = false)
        {
            sb.AppendLine((bad ? "[问题] " : "[正常] ") + s);
            if (bad) problems++;
        }

        L($"部署包目录：{Root}");
        L($"引导配置文件：{BootstrapConfigPath}（{(File.Exists(BootstrapConfigPath) ? "已生成" : File.Exists(ActiveConfigPath) ? "使用兼容路径 " + ActiveConfigPath : "默认配置")}）");
        L($"数据文件夹：{DataDir}（{(Directory.Exists(DataDir) ? "存在" : "尚未初始化")}）");

        foreach (var d in new[] { "app", "web", "resources" })
        {
            var exists = Directory.Exists(Path.Combine(Root, d));
            L($"部署组件 {d}：{(exists ? "完整存在" : "缺失")}", !exists);
        }

        var m = Manifest.Load(Path.Combine(AppDir, "app.manifest.json"));
        if (m == null) L("app.manifest.json 缺失（无法校验程序完整性）", true);
        else
        {
            var bad = m.Verify(AppDir);
            L($"程序版本 {m.Version}，完整性校验：{(bad.Count == 0 ? "通过" : string.Join("；", bad.Take(5)))}", bad.Count > 0);
        }

        var rm = Manifest.Load(Path.Combine(ResourcesDir, "resources.manifest.json"));
        if (rm != null)
        {
            var bad = rm.Verify(ResourcesDir);
            L($"资源版本 {rm.Version}，完整性校验：{(bad.Count == 0 ? "通过" : string.Join("；", bad.Take(5)))}", bad.Count > 0);
        }

        try
        {
            Directory.CreateDirectory(DataDir);
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(DataDir))!);
            L($"数据盘可用空间：{drive.AvailableFreeSpace / 1024 / 1024 / 1024} GB / 共 {drive.TotalSize / 1024 / 1024 / 1024} GB",
                drive.AvailableFreeSpace < 1L * 1024 * 1024 * 1024);
        }
        catch (Exception e) { L($"数据盘检查失败：{e.Message}", true); }

        var (svcInstalled, svcRunning, svcBin) = QueryWindowsServiceInfo();
        if (OperatingSystem.IsWindows())
            L($"Windows 系统服务：{(svcInstalled ? (svcRunning ? "已安装且运行中" : "已安装（当前已停止）") : "未注册（可使用 EXE 一键直接启动模式）")}");
        else
            L("系统环境：非 Windows 平台（开发校验模式）");

        var health = await WaitHealthyAsync(3);
        L($"HTTP 健康检查 ({BaseUrl()}/healthz)：{(health ? "通过" : "当前未运行")}", OperatingSystem.IsWindows() && svcRunning && !health);

        var (rex, rsrc) = DetectPdfRenderer();
        L("PDF 渲染引擎：" + (rex != null ? $"{rsrc}可用（{Path.GetFileName(rex)}）" : "未检测到（PDF 将降级为 HTML；可安装 PDF 渲染扩展包）"));

        var ocr = await CheckOcrAsync();
        L("中文 OCR 扩展：" + ocr.Summary, !ocr.Usable);
        if (!ocr.Usable && !string.IsNullOrWhiteSpace(ocr.Detail)) L("　↳ " + ocr.Detail, true);
        if (!string.IsNullOrWhiteSpace(ocr.AclWarning)) L("　↳ " + ocr.AclWarning, true);

        Directory.CreateDirectory(LogsDir);
        var f = Path.Combine(LogsDir, $"doctor-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
        File.WriteAllText(f, sb.ToString());
        return (problems, sb.ToString(), f);
    }

    public (string? exePath, string source) DetectPdfRenderer()
    {
        var rdir = Path.Combine(AddonsDir, "renderer-chromium");
        if (Directory.Exists(rdir))
        {
            var rex = Directory.EnumerateFiles(rdir, "chrome-headless-shell.exe", SearchOption.AllDirectories).FirstOrDefault()
                ?? Directory.EnumerateFiles(rdir, "chrome.exe", SearchOption.AllDirectories).FirstOrDefault();
            if (rex != null) return (rex, "随包渲染器");
        }
        var sys = SystemBrowser();
        return sys != null ? (sys, "系统浏览器") : (null, "");
    }

    public bool IsOcrInstalled()
    {
        var ocrDir = Path.Combine(AddonsDir, "ocr-rapidocr");
        return File.Exists(Path.Combine(ocrDir, "rapidocr_worker.py")) && Directory.Exists(Path.Combine(ocrDir, "python"));
    }

    /// <summary>
    /// OCR 是否真的可用（扩展包齐全 **且** 解释器可定位）。
    /// 不启动外部进程，够 UI 实时刷新用；深度校验见 <see cref="CheckOcrAsync"/>。
    /// </summary>
    public bool IsOcrUsable()
    {
        if (!IsOcrInstalled()) return false;
        var ocrDir = Path.Combine(AddonsDir, "ocr-rapidocr");
        return OcrPythonResolver.Resolve(ocrDir, LoadConfig().OcrPython) != null;
    }

    /// <summary>OCR 自检结果。</summary>
    public sealed record OcrCheckResult(bool Installed, bool Usable, string Summary, string? Detail, string? PythonExecutable, string? AclWarning);

    /// <summary>
    /// OCR 真校验：**不是**只看扩展包目录在不在，而是用**服务将来会用的那个解释器**
    /// 真跑一次依赖导入。
    ///
    /// 之前只判目录存在就报「已安装（支持图片与扫描 PDF 识别）」，
    /// 而服务以 LocalService 账户运行时机器级 PATH 里根本没有 python，
    /// OCR 实际 100% 不可用 —— 自检绿灯把故障完全掩盖了。
    /// </summary>
    public async Task<OcrCheckResult> CheckOcrAsync()
    {
        var ocrDir = Path.Combine(AddonsDir, "ocr-rapidocr");
        var packages = Path.Combine(ocrDir, "python");
        var worker = Path.Combine(ocrDir, "rapidocr_worker.py");
        if (!File.Exists(worker) || !Directory.Exists(packages))
            return new OcrCheckResult(false, false, "未安装（可按需一键安装 RapidOCR 扩展包）", "缺少 rapidocr_worker.py 或 python 依赖目录", null, null);

        var cfg = LoadConfig();
        var python = OcrPythonResolver.Resolve(ocrDir, cfg.OcrPython);
        if (python == null)
            return new OcrCheckResult(true, false,
                "已安装但不可用：未找到 Python 解释器（服务账户 PATH 中没有 python）",
                "服务以 LocalService 账户运行时，机器级 PATH 不含 python；请重新安装「中文 RapidOCR 扩展包」以写入解释器路径，或在 config/server.json 中配置 ocrPython", null, null);

        var (code, output) = await Task.Run(() => RunProcWithTimeout(python, 300_000, "-c",
            $"import sys;sys.path.insert(0,r'{packages}');import rapidocr_onnxruntime,pymupdf,onnxruntime;print('OCR imports OK')"));
        if (code != 0)
            return new OcrCheckResult(true, false, $"已安装但不可用：依赖校验失败（解释器 {python}）", output.Trim(), python, null);

        var acl = CheckServiceAccountAccess(python);
        return new OcrCheckResult(true, true, $"可用（解释器 {python}，依赖校验通过）", null, python, acl);
    }

    /// <summary>检查解释器所在路径对服务账户是否可读（Windows 专属，失败只提示不阻断）。</summary>
    private static string? CheckServiceAccountAccess(string pythonExe)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var dir = Path.GetDirectoryName(pythonExe);
            if (string.IsNullOrWhiteSpace(dir)) return null;
            var (code, output) = RunProc("icacls.exe", dir);
            if (code != 0) return null;
            var ok = new[] { "Everyone", "BUILTIN\\Users", "Authenticated Users", "NT SERVICE\\YGServer", "NT AUTHORITY\\Authenticated Users" };
            return ok.Any(o => output.Contains(o, StringComparison.OrdinalIgnoreCase))
                ? null
                : "注意：解释器所在目录未授予通用读取/执行权限，服务账户（LocalService）可能无法启动它";
        }
        catch { return null; }
    }

    /// <summary>带超时的外部进程执行（Doctor 自检不能被挂死）。</summary>
    private static (int code, string output) RunProcWithTimeout(string file, int timeoutMs, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(file)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p == null) return (-1, "无法启动外部进程：" + file);
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(true); } catch { }
                return (-2, $"执行超时（{timeoutMs / 1000} 秒）");
            }
            return (p.ExitCode, outTask.Result + errTask.Result);
        }
        catch (Exception e) { return (-1, e.Message); }
    }

    public Task<(bool ok, string message)> InstallOcrAsync()
    {
        return Task.Run(() =>
        {
            var dir = Path.Combine(AddonsDir, "ocr-rapidocr");
            var packages = Path.Combine(dir, "python");
            var runtime = Path.Combine(dir, "runtime");
            var worker = Path.Combine(ResourcesDir, "ocr", "rapidocr_worker.py");
            if (!File.Exists(worker)) return (false, "随包 OCR worker 缺失：" + worker);
            Directory.CreateDirectory(packages);
            File.Copy(worker, Path.Combine(dir, "rapidocr_worker.py"), true);

            // 解释器必须用**绝对路径**装：服务跑在 LocalService 账户下，机器级 PATH 里没有 python。
            var python = OcrPythonResolver.ResolveFromPath();
            if (python == null) python = OcrPythonResolver.Resolve(dir, LoadConfig().OcrPython);
            if (python == null) return (false, "未找到 Python 3，请先在服务器安装 Python 3.11+ 并加入 PATH");
            var ver = RunProc(python, "--version");
            if (ver.code != 0) return (false, "Python 解释器不可用：" + python + " → " + ver.output.Trim());

            EmitLog("[1/3] 正在隔离安装 RapidOCR / ONNX Runtime / PyMuPDF …");
            var installed = RunProc(python, "-m", "pip", "install", "--target", packages, "--disable-pip-version-check", "rapidocr_onnxruntime==1.2.3", "pymupdf==2.1");
            if (!string.IsNullOrWhiteSpace(installed.output)) EmitLog(installed.output.Trim());
            if (installed.code != 0) return (false, "OCR 依赖下载安装失败：" + installed.output.Trim());

            // 服务账户（LocalService）读不到任何用户目录（C:\Users\<用户> 默认不给 Users 组权限），
            // 所以必须把 Python 运行时**复制进扩展包目录**（部署目录对服务账户有 RX 权限）。
            EmitLog("[2/3] 复制 Python 运行时到扩展包目录（服务账户只能读部署目录）…");
            var (rtOk, rtMsg) = CopyPythonRuntime(python, runtime);
            if (!rtOk) return (false, "Python 运行时复制失败：" + rtMsg);
            var runtimePython = Path.Combine(runtime, "python.exe");
            if (!File.Exists(runtimePython)) return (false, "扩展包内解释器缺失：" + runtimePython);

            EmitLog("[3/3] 用扩展包内解释器校验 OCR 运行环境（与服务账户完全一致）…");
            var env = new Dictionary<string, string> { ["PYTHONPATH"] = packages, ["PYTHONUTF8"] = "1" };
            var (ckCode, ckOut) = RunProcWithEnv(runtimePython, env, 300_000,
                "-c", "import sys;sys.path.insert(0,r'" + packages + "');import rapidocr_onnxruntime,pymupdf,onnxruntime;print('OCR imports OK')");
            if (ckCode != 0) return (false, "OCR 校验未通过（用扩展包内解释器）：" + ckOut.Trim());

            // 把解释器绝对路径写进配置：服务账户的 PATH 里没有 python，必须显式落盘
            var cfg = LoadConfig();
            cfg.OcrPython = runtimePython;
            try { SaveConfig(cfg); }
            catch (Exception e) { EmitLog("⚠ 解释器路径写入 config 失败（服务可能仍无法调用 OCR）：" + e.Message); }

            EmitLog("✔ 中文 OCR 扩展安装完成：" + dir + "（服务可用解释器 " + runtimePython + "）");
            return (true, "OCR 扩展包已安装完成，图片与扫描 PDF 将自动启用识别");
        });
    }

    /// <summary>
    /// 把本机 Python 运行时复制到目标目录（解释器 + 标准库 + 扩展模块，跳过 site-packages）。
    /// 目的：让服务账户（LocalService）能在部署目录内直接执行解释器，不依赖任何用户目录或 PATH。
    /// </summary>
    private static (bool ok, string message) CopyPythonRuntime(string pythonExe, string targetDir)
    {
        try
        {
            var root = Path.GetDirectoryName(Path.GetFullPath(pythonExe));
            if (root == null || !Directory.Exists(root)) return (false, "无法定位 Python 安装目录：" + root);
            Directory.CreateDirectory(targetDir);
            foreach (var f in new[] { "python.exe", "pythonw.exe" })
            {
                var src = Path.Combine(root, f);
                if (File.Exists(src)) File.Copy(src, Path.Combine(targetDir, f), true);
            }
            foreach (var pat in new[] { "python3*.dll", "vcruntime*.dll", "python3*.zip" })
                foreach (var f in Directory.EnumerateFiles(root, pat))
                    File.Copy(f, Path.Combine(targetDir, Path.GetFileName(f)), true);
            foreach (var d in new[] { "Lib", "DLLs" })
            {
                var src = Path.Combine(root, d);
                if (Directory.Exists(src)) CopyTree(src, Path.Combine(targetDir, d), new[] { "site-packages" });
            }
            if (!File.Exists(Path.Combine(targetDir, "python.exe"))) return (false, "复制后缺少 python.exe");
            return (true, "已复制到 " + targetDir);
        }
        catch (Exception e) { return (false, e.Message); }
    }

    private static void CopyTree(string src, string dst, string[] skipNames)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.EnumerateFiles(src))
        {
            var rel = Path.GetRelativePath(src, f);
            if (skipNames.Any(s => rel.StartsWith(s, StringComparison.OrdinalIgnoreCase))) continue;
            var target = Path.Combine(dst, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(f, target, true);
        }
        foreach (var d in Directory.EnumerateDirectories(src))
        {
            var rel = Path.GetRelativePath(src, d);
            if (skipNames.Any(s => rel.StartsWith(s, StringComparison.OrdinalIgnoreCase))) continue;
            CopyTree(d, Path.Combine(dst, rel), skipNames);
        }
    }

    /// <summary>带环境变量与超时的外部进程执行。</summary>
    private static (int code, string output) RunProcWithEnv(string file, Dictionary<string, string> env, int timeoutMs, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(file)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            foreach (var kv in env) psi.Environment[kv.Key] = kv.Value;
            using var p = Process.Start(psi);
            if (p == null) return (-1, "无法启动外部进程：" + file);
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(true); } catch { }
                return (-2, $"执行超时（{timeoutMs / 1000} 秒）");
            }
            return (p.ExitCode, outTask.Result + errTask.Result);
        }
        catch (Exception e) { return (-1, e.Message); }
    }

    public async Task<(bool ok, string message)> InstallRendererAsync()
    {
        var dir = Path.Combine(AddonsDir, "renderer-chromium");
        var sys = SystemBrowser();
        if (sys != null) EmitLog($"已检测到系统浏览器：{sys}（可直接用于 PDF 渲染）");
        const string idx = "https://googlechromelabs.github.io/chrome-for-testing/last-known-good-versions-with-downloads.json";
        EmitLog("[1/3] 查询 Chromium Headless Shell 稳定版…");
        string url, version;
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(20) };
        try
        {
            var j = JsonDocument.Parse(await http.GetStringAsync(idx)).RootElement;
            var stable = j.GetProperty("channels").GetProperty("Stable");
            version = stable.GetProperty("version").GetString() ?? "?";
            url = stable.GetProperty("downloads").GetProperty("chrome-headless-shell").EnumerateArray()
                .First(x => x.GetProperty("platform").GetString() == "win64").GetProperty("url").GetString() ?? "";
        }
        catch (Exception e)
        {
            return sys != null
                ? (true, $"在线查询失败（{e.Message}），已自动使用系统浏览器 {sys}")
                : (false, "查询渲染器下载地址失败：" + e.Message);
        }
        if (url.Length == 0) return sys != null ? (true, "已使用系统浏览器 " + sys) : (false, "未找到 win64 下载地址");

        EmitLog($"[2/3] 正在下载 chrome-headless-shell {version} …");
        var tmp = Path.Combine(Path.GetTempPath(), "ygs-renderer-" + Guid.NewGuid().ToString("N")[..8] + ".zip");
        try
        {
            using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            if (!resp.IsSuccessStatusCode) return (false, $"下载失败：HTTP {(int)resp.StatusCode}");
            await using (var src = await resp.Content.ReadAsStreamAsync())
            await using (var dst = File.Create(tmp))
            {
                await src.CopyToAsync(dst);
            }
            EmitLog($"[3/3] 正在解压到 {dir} …");
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            Directory.CreateDirectory(dir);
            ZipFile.ExtractToDirectory(tmp, dir);
        }
        catch (Exception e)
        {
            return sys != null ? (true, $"随包渲染器下载失败（{e.Message}），已自动回退使用系统浏览器 {sys}") : (false, "安装失败：" + e.Message);
        }
        finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch { } }

        var exe = DetectPdfRenderer().exePath;
        if (exe == null) return (false, "解压完成但未找到渲染器可执行文件");
        EmitLog("✔ PDF 渲染器安装成功：" + exe);
        return (true, "已安装 PDF 渲染器：" + exe);
    }

    public string ReadLatestFileLogs(int maxLines = 250)
    {
        var sb = new StringBuilder();
        var buf = RecentBufferedLogs();
        if (buf.Count > 0)
        {
            sb.AppendLine("=== 桌面管理端会话日志 ===");
            foreach (var l in buf.TakeLast(120)) sb.AppendLine(l);
            sb.AppendLine();
        }

        var dirs = new[] { LogsDir, Path.Combine(Root, "logs") }.Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var d in dirs)
        {
            if (!Directory.Exists(d)) continue;
            var latest = Directory.GetFiles(d, "ygserver-*.log").OrderByDescending(x => x).FirstOrDefault();
            if (latest == null) continue;
            try
            {
                sb.AppendLine($"=== 服务端日志文件：{latest} ===");
                using var fs = new FileStream(latest, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var sr = new StreamReader(fs, Encoding.UTF8);
                var lines = new Queue<string>(maxLines + 1);
                while (sr.ReadLine() is { } line)
                {
                    lines.Enqueue(line);
                    if (lines.Count > maxLines) lines.Dequeue();
                }
                foreach (var l in lines) sb.AppendLine(l);
                break;
            }
            catch { }
        }
        return sb.Length == 0 ? "暂无日志记录。" : sb.ToString();
    }

    public IReadOnlyList<string> ListBackupDirectories()
    {
        var list = new List<string>();
        foreach (var bdir in new[] { BackupDir, Path.Combine(Root, "backup") }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(bdir)) continue;
            foreach (var d in Directory.GetDirectories(bdir))
                if (File.Exists(Path.Combine(d, "system.db")))
                    list.Add(d);
        }
        return list.OrderByDescending(Path.GetFileName).ToList();
    }

    public void EnsureDirectoriesAndBootstrapConfig()
    {
        var cfg = LoadConfig();
        if (string.IsNullOrWhiteSpace(cfg.DataDir))
            cfg.DataDir = DeploymentLayout.DefaultDataDirectory(Root);
        if (!File.Exists(BootstrapConfigPath))
            SaveConfig(cfg);

        var data = DataDir;
        foreach (var d in new[]
        {
            data,
            DeploymentLayout.ConfigDirectory(data),
            DeploymentLayout.SecretsDirectory(data),
            DeploymentLayout.LogsDirectory(data),
            DeploymentLayout.BackupDirectory(data),
            DeploymentLayout.BudgetDirectory(data),
            UpdateDir,
            AddonsDir,
        })
        {
            Directory.CreateDirectory(d);
        }
    }

    public static bool IsAdministrator()
    {
        if (!OperatingSystem.IsWindows()) return true;
        using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
        return new System.Security.Principal.WindowsPrincipal(id).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }

    public static string? SystemBrowser()
    {
        if (!OperatingSystem.IsWindows()) return null;
        foreach (var c in new[]
        {
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
        })
            if (File.Exists(c)) return c;
        return null;
    }

    public static (int code, string output) RunProc(string file, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(file)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p == null) return (-1, "无法启动外部进程：" + file);
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            p.WaitForExit();
            return (p.ExitCode, outTask.Result + errTask.Result);
        }
        catch (Exception e)
        {
            return (-1, e.Message);
        }
    }

    public bool ServiceExists() => OperatingSystem.IsWindows() && RunProc("sc.exe", "query", ServiceName).code == 0;

    public (bool installed, bool running, string? binPath) QueryWindowsServiceInfo()
    {
        if (!OperatingSystem.IsWindows()) return (false, false, null);
        var (code, outp) = RunProc("sc.exe", "query", ServiceName);
        if (code != 0) return (false, false, null);
        var running = outp.Contains("RUNNING", StringComparison.OrdinalIgnoreCase);
        var (c2, qc) = RunProc("sc.exe", "qc", ServiceName);
        string? bin = null;
        if (c2 == 0)
        {
            foreach (var line in qc.Split('\n'))
            {
                var idx = line.IndexOf("BINARY_PATH_NAME", StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                {
                    var colon = line.IndexOf(':', idx);
                    if (colon >= 0) bin = line[(colon + 1)..].Trim();
                    break;
                }
            }
        }
        return (true, running, bin);
    }

    public bool Sc(string verb)
    {
        if (!OperatingSystem.IsWindows()) return true;
        var (code, o) = RunProc("sc.exe", verb, ServiceName);
        return code == 0 || o.Contains("1056") || o.Contains("1062");
    }

    public async Task<bool> StopServiceAndWaitGoneAsync(string reason)
    {
        if (!Sc("stop"))
        {
            EmitLog($"✘ {reason}：sc stop 失败");
            return false;
        }
        for (var i = 0; i < 30; i++)
        {
            if (ServiceStopped()) break;
            await Task.Delay(500);
        }
        if (!ServiceStopped()) return false;
        return await WaitProcessGoneAsync(40);
    }

    public bool ServiceStopped()
    {
        if (!OperatingSystem.IsWindows()) return true;
        var (code, o) = RunProc("sc.exe", "query", ServiceName);
        return code != 0 || o.Contains("STOPPED", StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<bool> WaitProcessGoneAsync(int timeoutSeconds)
    {
        if (!OperatingSystem.IsWindows()) return true;
        for (var i = 0; i < timeoutSeconds * 2; i++)
        {
            var procs = Process.GetProcessesByName("YGServer.Host");
            var any = procs.Length > 0;
            foreach (var p in procs) p.Dispose();
            if (!any) return true;
            await Task.Delay(500);
        }
        var rest = Process.GetProcessesByName("YGServer.Host");
        var left = rest.Length;
        foreach (var p in rest) p.Dispose();
        return left == 0;
    }

    public static void HardenDirectory(string dir)
    {
        if (!OperatingSystem.IsWindows() || !Directory.Exists(dir)) return;
        RunProc("icacls.exe", dir, "/grant",
            "Administrators:(OI)(CI)F", "SYSTEM:(OI)(CI)F", "NT AUTHORITY\\LocalService:(OI)(CI)M");
        RunProc("icacls.exe", dir, "/grant", $"NT SERVICE\\{ServiceName}:(OI)(CI)M");
    }

    public static void CopyDataOffline(string fromData, string toData)
    {
        CopyDbsOffline(fromData, toData);
        foreach (var sub in new[] { "users", "projects", "shared", "secrets", "config", "budget" })
        {
            var src = Path.Combine(fromData, sub);
            if (!Directory.Exists(src)) continue;
            CopyNonDbFiles(src, Path.Combine(toData, sub), skipControlToken: sub == "config");
        }
    }

    public static void CopyDbsOffline(string from, string to)
    {
        CopyDbFile(from, to, "system.db");
        var users = Path.Combine(from, "users");
        if (Directory.Exists(users))
        {
            foreach (var u in Directory.GetDirectories(users))
            {
                var td = Path.Combine(to, "users", Path.GetFileName(u));
                Directory.CreateDirectory(td);
                CopyDbFile(u, td, "user.db");
            }
        }
        var shared = Path.Combine(from, "shared");
        if (Directory.Exists(shared))
        {
            foreach (var f in Directory.GetFiles(shared, "*.db"))
                CopyDbFile(shared, Path.Combine(to, "shared"), Path.GetFileName(f));
        }
        var projects = Path.Combine(from, "projects");
        if (Directory.Exists(projects))
        {
            foreach (var p in Directory.GetDirectories(projects))
            {
                var td = Path.Combine(to, "projects", Path.GetFileName(p));
                Directory.CreateDirectory(td);
                CopyDbFile(p, td, "project.db");
            }
        }
    }

    public static void CopyDbFile(string fromDir, string toDir, string name)
    {
        var s = Path.Combine(fromDir, name);
        if (!File.Exists(s)) return;
        if (DeploymentLayout.PathsEqual(fromDir, toDir)) return;
        Directory.CreateDirectory(toDir);
        foreach (var x in new[] { "-wal", "-shm" })
        {
            var t = Path.Combine(toDir, name + x);
            if (File.Exists(t)) try { File.Delete(t); } catch { }
        }
        File.Copy(s, Path.Combine(toDir, name), true);
        foreach (var x in new[] { "-wal", "-shm" })
        {
            var sw = Path.Combine(fromDir, name + x);
            if (File.Exists(sw)) try { File.Copy(sw, Path.Combine(toDir, name + x), true); } catch { }
        }
    }

    private static void CopyNonDbFiles(string src, string dst, bool skipControlToken)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.GetFiles(src))
        {
            var name = Path.GetFileName(f);
            if (name.EndsWith(".db", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".db-wal", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".db-shm", StringComparison.OrdinalIgnoreCase))
                continue;
            if (skipControlToken && (name.Equals("control.token", StringComparison.OrdinalIgnoreCase)
                || name.Equals("server.json", StringComparison.OrdinalIgnoreCase)))
                continue;
            File.Copy(f, Path.Combine(dst, name), true);
        }
        foreach (var d in Directory.GetDirectories(src))
            CopyNonDbFiles(d, Path.Combine(dst, Path.GetFileName(d)), false);
    }

    public static void CopyDirRecursive(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.GetFiles(src)) File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true);
        foreach (var d in Directory.GetDirectories(src)) CopyDirRecursive(d, Path.Combine(dst, Path.GetFileName(d)));
    }

    private static void ArchivePackageDirs(string src, List<string> present, string bk)
    {
        var dest = Path.Combine(bk, "package");
        foreach (var p in present)
        {
            var s = Path.Combine(src, p);
            if (!Directory.Exists(s)) continue;
            try
            {
                Directory.CreateDirectory(dest);
                var d = Path.Combine(dest, p);
                if (Directory.Exists(d)) Directory.Delete(d, true);
                Directory.Move(s, d);
            }
            catch { }
        }
    }

    public static int CompareVersions(string a, string b)
    {
        var pa = a.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var pb = b.Split('.', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < Math.Max(pa.Length, pb.Length); i++)
        {
            var x = i < pa.Length ? pa[i] : "0";
            var y = i < pb.Length ? pb[i] : "0";
            if (int.TryParse(x, out var xi) && int.TryParse(y, out var yi))
            {
                if (xi != yi) return xi < yi ? -1 : 1;
                continue;
            }
            var c = string.CompareOrdinal(x, y);
            if (c != 0) return c < 0 ? -1 : 1;
        }
        return 0;
    }

    private static bool IsTcpPortInUse(int port)
    {
        try
        {
            return System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties()
                .GetActiveTcpListeners().Any(x => x.Port == port);
        }
        catch { return false; }
    }

    private static string BuildInstallArgs(LauncherConfig c)
    {
        var parts = new List<string> { "install", "--port", (c.Port > 0 ? c.Port : 8080).ToString() };
        if (c.Lan) parts.Add("--lan");
        if (!string.IsNullOrWhiteSpace(c.DataDir)) { parts.Add("--data"); parts.Add($"\"{c.DataDir}\""); }
        if (c.HttpsPort > 0) { parts.Add("--https-port"); parts.Add(c.HttpsPort.ToString()); }
        if (!string.IsNullOrWhiteSpace(c.CertPath)) { parts.Add("--cert"); parts.Add($"\"{c.CertPath}\""); }
        if (!string.IsNullOrWhiteSpace(c.CertPassword)) { parts.Add("--cert-password"); parts.Add($"\"{c.CertPassword}\""); }
        return string.Join(" ", parts);
    }

    private (bool ok, string message) RunElevatedSelf(string arguments, string actionLabel)
    {
        if (!OperatingSystem.IsWindows()) return (false, "仅支持 Windows");
        var exe = Environment.ProcessPath ?? Path.Combine(Root, "YGServer.exe");
        try
        {
            var psi = new ProcessStartInfo(exe, arguments)
            {
                WorkingDirectory = Root,
                UseShellExecute = true,
                Verb = "runas",
            };
            using var p = Process.Start(psi);
            if (p == null) return (false, $"未能提权执行{actionLabel}");
            p.WaitForExit();
            return p.ExitCode == 0
                ? (true, $"{actionLabel}已完成")
                : (false, $"{actionLabel}退出码 {p.ExitCode}，请检查日志");
        }
        catch (Exception e)
        {
            return (false, $"已取消或无法提权执行{actionLabel}：{e.Message}");
        }
    }

    private static string? ExtractApiError(string raw)
    {
        try
        {
            var j = JsonDocument.Parse(raw).RootElement;
            if (j.TryGetProperty("message", out var m)) return m.GetString();
        }
        catch { }
        return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
    }

    public static string VersionString() =>
        typeof(LauncherOps).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
}
