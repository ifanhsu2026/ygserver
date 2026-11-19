using System.Diagnostics;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text;
using YGServer.Kernel;

namespace YGServer.Launcher;

/// <summary>
/// YGServer.exe：双模商业化管理程序
/// - 无参数双击运行：启动原生 WinForms 可视化管理中心（一键启动服务 + 全量网页管理端能力）；
/// - 命令行参数运行：兼容全部自动化部署与运维子命令。
/// </summary>
public static class Program
{
    private const int AttachParentProcess = -1;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AllocConsole();

    [STAThread]
    public static int Main(string[] args)
    {
#if WINDOWS_GUI
        if (args.Length == 0 || (args.Length == 1 && args[0].Equals("gui", StringComparison.OrdinalIgnoreCase)))
        {
            var guiOps = new LauncherOps(allowSelfSignedTls: EnvOn("YGSERVER_INSECURE_CONTROL_TLS"));
            System.Windows.Forms.Application.SetHighDpiMode(System.Windows.Forms.HighDpiMode.PerMonitorV2);
            System.Windows.Forms.Application.EnableVisualStyles();
            System.Windows.Forms.Application.SetCompatibleTextRenderingDefault(false);
            System.Windows.Forms.Application.Run(new Gui.MainForm(guiOps));
            return 0;
        }

        if (OperatingSystem.IsWindows() && !Console.IsOutputRedirected && !Console.IsErrorRedirected)
        {
            if (!AttachConsole(AttachParentProcess))
            {
                if (!args[0].Equals("apply-restart", StringComparison.OrdinalIgnoreCase))
                    AllocConsole();
            }
        }
#endif
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        return RunCliAsync(args).GetAwaiter().GetResult();
    }

    private static async Task<int> RunCliAsync(string[] args)
    {
        var ops = new LauncherOps(allowSelfSignedTls: EnvOn("YGSERVER_INSECURE_CONTROL_TLS"));
        ops.OnLog += m => Console.WriteLine(m);

        try
        {
            if (args.Length == 0 || args[0].Equals("--cli", StringComparison.OrdinalIgnoreCase))
                return await InteractiveCliMenuAsync(ops);

            var cmd = args[0].ToLowerInvariant();
            var o = ParseOpts(args.Skip(1).ToArray());
            if (o.ContainsKey("insecure-tls")) ops.AllowSelfSignedTls = true;

            switch (cmd)
            {
                case "install":
                {
                    var cfg = ops.LoadConfig();
                    if (int.TryParse(o.GetValueOrDefault("port"), out var p)) cfg.Port = p;
                    if (int.TryParse(o.GetValueOrDefault("https-port"), out var hp)) cfg.HttpsPort = hp;
                    if (o.ContainsKey("lan")) cfg.Lan = true;
                    if (o.TryGetValue("data", out var d)) cfg.DataDir = d;
                    if (o.TryGetValue("cert", out var cert)) cfg.CertPath = cert;
                    if (o.TryGetValue("cert-password", out var cpw)) cfg.CertPassword = cpw;
                    var (ok, msg) = await ops.InstallWindowsServiceAsync(cfg, o.ContainsKey("with-renderer"));
                    return ok ? Ok(msg) : Fail(msg);
                }
                case "start":
                {
                    var (ok, msg) = await ops.StartQuickAsync();
                    return ok ? Ok(msg) : Fail(msg);
                }
                case "stop":
                {
                    var (ok, msg) = await ops.StopAnyAsync();
                    return ok ? Ok(msg) : Fail(msg);
                }
                case "restart":
                {
                    var (ok, msg) = await ops.RestartAnyAsync();
                    return ok ? Ok(msg) : Fail(msg);
                }
                case "apply-restart":
                    return await ops.ApplyRestartWithAutoRevertAsync();
                case "set-data":
                {
                    var target = o.GetValueOrDefault("dir") ?? (args.Length > 1 && !args[1].StartsWith("--") ? args[1] : "");
                    var copy = !o.ContainsKey("no-copy");
                    var (ok, msg) = await ops.SwitchDataDirectoryOfflineOrOnlineAsync(target, copy, !o.ContainsKey("no-restart"));
                    return ok ? Ok(msg) : Fail(msg);
                }
                case "status":
                    return await PrintStatusAsync(ops);
                case "run":
                    return RunForegroundConsole(ops);
                case "queue":
                    return await QueueAsync(ops, o);
                case "upgrade":
                {
                    var (ok, msg) = await ops.UpgradeFromPackageOrDirAsync(
                        o.GetValueOrDefault("from") ?? ops.UpdateDir,
                        o.ContainsKey("allow-downgrade"));
                    return ok ? Ok(msg) : Fail(msg);
                }
                case "rollback":
                {
                    var (ok, msg) = await ops.RollbackAsync();
                    return ok ? Ok(msg) : Fail(msg);
                }
                case "backup":
                {
                    var (ok, msg) = await ops.BackupNowAsync();
                    return ok ? Ok("备份完成：" + msg) : Fail(msg);
                }
                case "restore":
                {
                    var dir = args.Length > 1 ? args[1] : "";
                    var (ok, msg) = await ops.RestoreBackupAsync(dir);
                    return ok ? Ok(msg) : Fail(msg);
                }
                case "reset-admin":
                {
                    if (!o.ContainsKey("yes"))
                    {
                        Console.Write("这会停用现有的全部管理员账号并生成新初始化码。输入 YES 确认：");
                        if (Console.ReadLine()?.Trim() != "YES") return Fail("已取消");
                    }
                    var (ok, code) = await ops.ResetAdminAsync();
                    return ok ? Ok($"初始化码：{code}；请访问 {ops.BaseUrl()}/setup 创建新管理员") : Fail(code);
                }
                case "uninstall":
                {
                    var purge = o.ContainsKey("purge-data");
                    if (purge && !o.ContainsKey("yes"))
                    {
                        Console.Write($"将永久删除数据目录 {ops.DataDir}。输入 DELETE 确认：");
                        if (Console.ReadLine()?.Trim() != "DELETE") purge = false;
                    }
                    var (ok, msg) = await ops.UninstallWindowsServiceAsync(purge);
                    return ok ? Ok(msg) : Fail(msg);
                }
                case "doctor":
                {
                    var (problems, report, file) = await ops.RunDoctorAsync();
                    Console.WriteLine(report);
                    Console.WriteLine($"自检报告：{file}");
                    return problems == 0 ? 0 : 1;
                }
                case "addon":
                    return await AddonCliAsync(ops, args);
                case "make-manifest":
                    return MakeManifest(args);
                default:
                    PrintHelp();
                    return 1;
            }
        }
        catch (Exception e)
        {
            return Fail("操作失败：" + e.Message);
        }
    }

    private static void PrintHelp() => Console.WriteLine("""
        用法：
          YGServer.exe                        打开桌面可视化管理中心（推荐：一键启动 + 全量管理）
          YGServer.exe --cli                  进入命令行交互菜单
          YGServer.exe start | stop | restart 一键直接启动 / 停止 / 重启服务
          YGServer.exe install [--data D:\YGserver\data] [--port 8080] [--https-port 8443] [--lan] [--cert x.pfx] [--cert-password ***]
          YGServer.exe set-data <目标数据目录> [--no-copy] [--no-restart]
          YGServer.exe status | run | doctor
          YGServer.exe queue [--global-runs N] [--per-user-runs N]
          YGServer.exe upgrade [--from <升级包.zip或目录>] [--allow-downgrade]
          YGServer.exe rollback
          YGServer.exe backup | restore <备份目录>
          YGServer.exe reset-admin [--yes]
          YGServer.exe uninstall [--purge-data]
          YGServer.exe addon install renderer-chromium | ocr-rapidocr
        """);

    private static async Task<int> PrintStatusAsync(LauncherOps ops)
    {
        var s = await ops.ProbeStatusAsync();
        Console.WriteLine($"部署包目录：{s.DeploymentRoot}");
        Console.WriteLine($"引导配置文件：{s.ConfigFile}");
        Console.WriteLine($"当前数据目录：{s.DataDir}");
        Console.WriteLine($"健康检查 ({s.BaseUrl})：{(s.Healthy ? $"运行中 v{s.Version}" : "未运行")}");
        Console.WriteLine($"Windows 服务：{(s.ServiceInstalled ? (s.ServiceRunning ? "运行中" : "已停止") : "未注册")}");
        if (s.DirectHostPid != null) Console.WriteLine($"直接托管进程：PID {s.DirectHostPid}");
        if (s.Healthy) Console.WriteLine($"任务队列：运行中 {s.RunningRuns}/{s.GlobalLimit}，排队 {s.QueuedRuns}");
        return 0;
    }

    private static int RunForegroundConsole(LauncherOps ops)
    {
        var host = Path.Combine(ops.AppDir, "YGServer.Host.exe");
        if (!File.Exists(host)) return Fail($"找不到 {host}，请确认已解压完整部署包");
        ops.EnsureDirectoriesAndBootstrapConfig();
        Console.WriteLine($"以前台进程启动 YGServer（数据目录：{ops.DataDir}）；按 Ctrl+C 停止服务。");
        var psi = new ProcessStartInfo(host) { WorkingDirectory = ops.Root, UseShellExecute = false };
        psi.Environment["YGSERVER_ROOT"] = ops.Root;
        using var p = Process.Start(psi);
        if (p == null) return Fail("服务进程启动失败");
        p.WaitForExit();
        return p.ExitCode == 0 ? 0 : Fail($"服务已退出，代码 {p.ExitCode}");
    }

    private static async Task<int> QueueAsync(LauncherOps ops, Dictionary<string, string> o)
    {
        int? global = null, perUser = null;
        if (o.TryGetValue("global-runs", out var g))
        {
            if (!int.TryParse(g, out var gv) || gv < 1) return Fail("--global-runs 必须是正整数");
            global = gv;
        }
        if (o.TryGetValue("per-user-runs", out var u))
        {
            if (!int.TryParse(u, out var uv) || uv < 1) return Fail("--per-user-runs 必须是正整数");
            perUser = uv;
        }
        if (global != null || perUser != null)
        {
            using var c = ops.CreateControlHttpClient();
            using var resp = await c.PutAsJsonAsync(ops.BaseUrl() + "/api/v1/control/queue", new { globalRuns = global, perUserRuns = perUser });
            if (!resp.IsSuccessStatusCode) return Fail("队列上限保存失败：" + await resp.Content.ReadAsStringAsync());
        }
        var q = await ops.ControlRequestAsync("GET", "/queue");
        if (q == null) return Fail("无法读取队列状态：服务未运行");
        var v = q.Value;
        Console.WriteLine($"全局同时运行：{v.GetProperty("runningRuns").GetInt32()} / {v.GetProperty("globalLimit").GetInt32()}");
        Console.WriteLine($"跨用户排队中：{v.GetProperty("queuedRuns").GetInt32()} 个");
        Console.WriteLine($"单用户同时运行上限：{v.GetProperty("perUserLimit").GetInt32()} 个");
        return 0;
    }

    private static async Task<int> AddonCliAsync(LauncherOps ops, string[] args)
    {
        var verb = args.Length > 1 ? args[1].ToLowerInvariant() : "";
        var name = args.Length > 2 && !args[2].StartsWith("--") ? args[2].ToLowerInvariant() : "";
        if (name.Length == 0) name = verb is "install" or "add" ? "" : verb;
        if (name is "ocr-rapidocr" or "ocr" or "rapidocr")
        {
            var (ok, m) = await ops.InstallOcrAsync();
            return ok ? Ok(m) : Fail(m);
        }
        if (name is "renderer-chromium" or "renderer" or "chromium")
        {
            var (ok, m) = await ops.InstallRendererAsync();
            return ok ? Ok(m) : Fail(m);
        }
        return Fail("用法：YGServer.exe addon install renderer-chromium | ocr-rapidocr");
    }

    private static int MakeManifest(string[] a)
    {
        if (a.Length < 4) return Fail("用法：make-manifest <目录> <版本> <输出文件> [--abi N] [--schema N]");
        var o = ParseOpts(a.Skip(4).ToArray());
        var m = Manifest.Build(a[1], a[2]);
        if (int.TryParse(o.GetValueOrDefault("abi"), out var abi)) { m.Abi = abi; foreach (var x in m.Modules) x.Abi = abi; }
        if (int.TryParse(o.GetValueOrDefault("schema"), out var sc)) m.SchemaVersion = sc;
        File.WriteAllText(a[3], Json.Serialize(m));
        return Ok($"已生成清单：{m.Files.Count} 个文件");
    }

    private static async Task<int> InteractiveCliMenuAsync(LauncherOps ops)
    {
        while (true)
        {
            Console.WriteLine("\n===== YGServer 命令行运维菜单 =====\n1 一键直接启动服务  2 停止服务  3 重启服务  4 查看状态\n5 注册开机自启系统服务  6 升级  7 回退  8 快照备份  9 自检\n0 退出");
            Console.Write("请选择：");
            var c = Console.ReadLine()?.Trim();
            switch (c)
            {
                case "1": var s1 = await ops.StartQuickAsync(); Console.WriteLine(s1.message); break;
                case "2": var s2 = await ops.StopAnyAsync(); Console.WriteLine(s2.message); break;
                case "3": var s3 = await ops.RestartAnyAsync(); Console.WriteLine(s3.message); break;
                case "4": await PrintStatusAsync(ops); break;
                case "5": var s5 = await ops.InstallWindowsServiceAsync(); Console.WriteLine(s5.message); break;
                case "6": var s6 = await ops.UpgradeFromPackageOrDirAsync(ops.UpdateDir, false); Console.WriteLine(s6.message); break;
                case "7": var s7 = await ops.RollbackAsync(); Console.WriteLine(s7.message); break;
                case "8": var s8 = await ops.BackupNowAsync(); Console.WriteLine(s8.message); break;
                case "9": var d = await ops.RunDoctorAsync(); Console.WriteLine(d.reportText); break;
                case "0": return 0;
            }
        }
    }

    private static bool EnvOn(string name) =>
        Environment.GetEnvironmentVariable(name) is "1" or "true" or "TRUE" or "yes" or "YES";

    private static int Ok(string m) { Console.WriteLine("✔ " + m); return 0; }
    private static int Fail(string m) { Console.Error.WriteLine("✘ " + m); return 1; }

    private static Dictionary<string, string> ParseOpts(string[] a)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < a.Length; i++)
            if (a[i].StartsWith("--"))
            {
                var k = a[i][2..];
                d[k] = i + 1 < a.Length && !a[i + 1].StartsWith("--") ? a[++i] : "true";
            }
        return d;
    }
}
