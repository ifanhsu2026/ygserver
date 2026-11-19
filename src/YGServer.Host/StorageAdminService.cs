using System.Diagnostics;
using YGServer.Infrastructure;
using YGServer.Kernel;
using YGServer.Projects;

namespace YGServer.Host;

/// <summary>
/// 商业化存储与数据目录管理服务：
/// - 查询部署目录 / 配置文件 / 数据目录 / 磁盘空间概况；
/// - 安全浏览服务端目录与新建文件夹（供网页管理端选择数据目录）；
/// - 在线原子快照迁移或切换数据目录，并在切换后自动协调服务重启。
/// </summary>
public sealed class StorageAdminService
{
    private static readonly HashSet<string> SkipSystemDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "$RECYCLE.BIN", "System Volume Information", "Recovery", "PerfLogs", "$WinREAgent", "Config.Msi"
    };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ServerPaths _paths;
    private readonly SystemStore _sys;
    private readonly UserStores _users;
    private readonly SharedStores _shared;
    private readonly RunManager _runs;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<StorageAdminService> _log;

    public StorageAdminService(
        ServerPaths paths,
        SystemStore sys,
        UserStores users,
        SharedStores shared,
        RunManager runs,
        IHostApplicationLifetime lifetime,
        ILogger<StorageAdminService> log)
    {
        _paths = paths;
        _sys = sys;
        _users = users;
        _shared = shared;
        _runs = runs;
        _lifetime = lifetime;
        _log = log;
    }

    public object GetOverview()
    {
        var cfg = ServerConfig.Load(_paths);
        var drive = SafeDrive(_paths.Data);
        return new
        {
            deploymentRoot = _paths.Root,
            configFile = _paths.BootstrapConfig,
            activeConfigFile = _paths.Config,
            dataDir = _paths.Data,
            configuredDataDir = cfg.DataDir,
            defaultDataDir = DeploymentLayout.DefaultDataDirectory(_paths.Root),
            logsDir = _paths.Logs,
            backupDir = _paths.Backup,
            diskFreeBytes = drive?.AvailableFreeSpace ?? 0,
            diskTotalBytes = drive?.TotalSize ?? 0,
            diskFreeGb = (drive?.AvailableFreeSpace ?? 0) / 1024 / 1024 / 1024,
            diskTotalGb = (drive?.TotalSize ?? 0) / 1024 / 1024 / 1024,
            dataUsedBytes = EstimateActiveDataBytes(_paths.Data),
            hasSystemDb = File.Exists(Path.Combine(_paths.Data, "system.db")),
            drives = ListDrives(),
        };
    }

    public object Browse(string? rawPath)
    {
        var drives = ListDrives();
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return new
            {
                path = "",
                parent = (string?)null,
                canSelect = false,
                validationError = "请先进入一个盘符并选择具体文件夹",
                hasSystemDb = false,
                drives,
                directories = drives.Select(d => new
                {
                    name = string.IsNullOrEmpty(d.label) ? d.root : $"{d.root} ({d.label})",
                    path = d.root,
                    hasSystemDb = false,
                    selectable = false,
                    validationError = "磁盘根目录不可直接作为数据目录，请点进子文件夹",
                }).ToList(),
            };
        }

        string full;
        try { full = DeploymentLayout.TrimTrailingSeparator(Path.GetFullPath(rawPath.Trim())); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ArgumentException("目录路径格式无效");
        }

        if (!Directory.Exists(full))
            throw new NotFoundException($"目录不存在：{full}");

        var parentInfo = Directory.GetParent(full);
        var parent = parentInfo?.FullName;
        var currentErr = DeploymentLayout.ValidateDataDirectory(_paths.Root, full, _paths.Data, false);
        var items = new List<object>();

        try
        {
            foreach (var dir in Directory.EnumerateDirectories(full).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(dir);
                if (string.IsNullOrEmpty(name) || SkipSystemDirs.Contains(name)) continue;
                try
                {
                    var attr = File.GetAttributes(dir);
                    if ((attr & FileAttributes.ReparsePoint) != 0) continue;
                }
                catch { continue; }

                var subErr = DeploymentLayout.ValidateDataDirectory(_paths.Root, dir, _paths.Data, false);
                var hasDb = false;
                try { hasDb = File.Exists(Path.Combine(dir, "system.db")); } catch { }
                items.Add(new
                {
                    name,
                    path = DeploymentLayout.TrimTrailingSeparator(dir),
                    hasSystemDb = hasDb,
                    selectable = subErr == null,
                    validationError = subErr,
                });
            }
        }
        catch (UnauthorizedAccessException)
        {
            throw new ArgumentException($"无权限读取目录：{full}");
        }

        var selfHasDb = false;
        try { selfHasDb = File.Exists(Path.Combine(full, "system.db")); } catch { }

        return new
        {
            path = full,
            parent = parent ?? "",
            canSelect = currentErr == null,
            validationError = currentErr,
            hasSystemDb = selfHasDb,
            isCurrent = DeploymentLayout.PathsEqual(full, _paths.Data),
            drives,
            directories = items,
        };
    }

    public object CreateDirectory(string? rawPath)
    {
        var err = DeploymentLayout.ValidateDataDirectory(_paths.Root, rawPath);
        if (err != null) throw new ArgumentException(err);
        var full = DeploymentLayout.NormalizeDataDirectory(_paths.Root, rawPath);
        try
        {
            Directory.CreateDirectory(full);
            EnsureWritable(full);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ArgumentException($"无法创建或写入目录 {full}：{e.Message}");
        }
        return Browse(full);
    }

    public async Task<object> SwitchDataDirectoryAsync(string? rawTarget, bool copyCurrent, bool restartNow, string actor, CancellationToken ct = default)
    {
        var err = DeploymentLayout.ValidateDataDirectory(_paths.Root, rawTarget, _paths.Data, copyCurrent);
        if (err != null) throw new ArgumentException(err);

        var target = DeploymentLayout.NormalizeDataDirectory(_paths.Root, rawTarget);
        var previous = _paths.Data;
        var samePath = DeploymentLayout.PathsEqual(previous, target);

        if (!await _gate.WaitAsync(TimeSpan.FromSeconds(5), ct))
            throw new ConflictException("正在执行另一项存储目录变更操作，请稍候重试");

        var drained = false;
        try
        {
            Directory.CreateDirectory(target);
            foreach (var sub in new[] { "config", "secrets", "logs", "backup", "budget" })
                Directory.CreateDirectory(Path.Combine(target, sub));
            EnsureWritable(target);

            var targetHasDb = File.Exists(Path.Combine(target, "system.db"));
            var copiedFiles = 0;

            if (copyCurrent && !samePath)
            {
                var neededBytes = EstimateActiveDataBytes(previous) + 256L * 1024 * 1024;
                var targetDrive = SafeDrive(target);
                if (targetDrive != null && targetDrive.AvailableFreeSpace < neededBytes)
                    throw new ArgumentException($"目标磁盘可用空间不足（需要至少 {neededBytes / 1024 / 1024} MB，当前剩余 {targetDrive.AvailableFreeSpace / 1024 / 1024} MB）");

                await _runs.DrainAsync(TimeSpan.FromSeconds(60));
                drained = true;

                copiedFiles = CopyActiveDataOnline(previous, target);
                targetHasDb = File.Exists(Path.Combine(target, "system.db"));
            }

            GrantWindowsServiceAccess(target);

            // 保存前先留一份可回滚配置副本
            var cfg = ServerConfig.Load(_paths);
            var prevCfgJson = File.Exists(_paths.BootstrapConfig)
                ? File.ReadAllText(_paths.BootstrapConfig)
                : (File.Exists(_paths.Config) ? File.ReadAllText(_paths.Config) : Json.Serialize(cfg));

            var prevBackupPath = _paths.BootstrapConfig + ".prev";
            Directory.CreateDirectory(Path.GetDirectoryName(_paths.BootstrapConfig)!);
            File.WriteAllText(prevBackupPath, prevCfgJson);

            cfg.DataDir = DeploymentLayout.PathsEqual(target, DeploymentLayout.DefaultDataDirectory(_paths.Root))
                ? target
                : target;

            if (!string.IsNullOrWhiteSpace(cfg.CertPath))
            {
                var certName = Path.GetFileName(cfg.CertPath);
                var migratedCert = Path.Combine(DeploymentLayout.ConfigDirectory(target), certName);
                if (DeploymentLayout.IsWithin(previous, cfg.CertPath) && File.Exists(migratedCert))
                    cfg.CertPath = migratedCert;
            }

            cfg.Save(_paths);
            _sys.AdminAudit(actor, "storage.data_dir.update", target, $"from={previous};copy={copyCurrent};restart={restartNow}");
            _log.LogInformation("数据目录已由 {Actor} 配置为 {Target}（原目录 {Previous}，复制迁移={Copy}，立即重启={Restart}）",
                actor, target, previous, copyCurrent, restartNow);

            if (drained && !restartNow)
            {
                _runs.ResumeAccepting();
                drained = false;
            }

            var willRestart = restartNow && !samePath;
            if (willRestart)
            {
                ScheduleServiceRestart();
            }

            return new
            {
                ok = true,
                previousDataDir = previous,
                dataDir = target,
                configFile = _paths.BootstrapConfig,
                copied = copyCurrent && !samePath,
                copiedFiles,
                hasSystemDb = targetHasDb,
                restarting = willRestart,
                requiresRestart = !samePath && !willRestart,
            };
        }
        catch
        {
            if (drained) _runs.ResumeAccepting();
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    private int CopyActiveDataOnline(string sourceData, string targetData)
    {
        var count = 0;

        // 1. 使用 SQLite 在线备份 API 原子快照全部数据库（包含尚未 checkpoint 的 WAL 内容）
        _sys.Db.BackupTo(Path.Combine(targetData, "system.db"));
        count++;

        foreach (var uid in _users.KnownUserIds())
        {
            try
            {
                Directory.CreateDirectory(Path.Combine(targetData, "users", uid));
                _users.DbFor(uid).BackupTo(Path.Combine(targetData, "users", uid, "user.db"));
                count++;
            }
            catch (ArgumentException) { }
        }

        var sharedDir = Path.Combine(sourceData, "shared");
        if (Directory.Exists(sharedDir))
        {
            Directory.CreateDirectory(Path.Combine(targetData, "shared"));
            foreach (var f in Directory.GetFiles(sharedDir, "*.db"))
            {
                try
                {
                    _shared.Roster.BackupTo(Path.Combine(targetData, "shared", Path.GetFileName(f)));
                    count++;
                }
                catch { }
            }
        }

        var projectsDir = Path.Combine(sourceData, "projects");
        if (Directory.Exists(projectsDir))
        {
            foreach (var pd in Directory.GetDirectories(projectsDir))
            {
                var pid = Path.GetFileName(pd);
                if (string.IsNullOrEmpty(pid)) continue;
                try
                {
                    Directory.CreateDirectory(Path.Combine(targetData, "projects", pid));
                    _shared.Project(pid).BackupTo(Path.Combine(targetData, "projects", pid, "project.db"));
                    count++;
                }
                catch { }
            }
        }

        // 2. 复制非 SQLite 数据库附属文件（用户工作区、资料、附件、记忆、运行记录、共享资料、密钥、证书、预算）
        foreach (var sub in new[] { "users", "projects", "secrets", "budget", "config" })
        {
            var srcSub = Path.Combine(sourceData, sub);
            if (!Directory.Exists(srcSub)) continue;
            count += CopyNonDbTree(srcSub, Path.Combine(targetData, sub), skipServerJson: sub == "config");
        }

        return count;
    }

    private static int CopyNonDbTree(string src, string dst, bool skipServerJson)
    {
        var copied = 0;
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.GetFiles(src))
        {
            var name = Path.GetFileName(f);
            if (name.EndsWith(".db", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".db-wal", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".db-shm", StringComparison.OrdinalIgnoreCase))
                continue;
            if (skipServerJson && (name.Equals("server.json", StringComparison.OrdinalIgnoreCase)
                || name.Equals("control.token", StringComparison.OrdinalIgnoreCase)))
                continue;
            File.Copy(f, Path.Combine(dst, name), true);
            copied++;
        }
        foreach (var d in Directory.GetDirectories(src))
        {
            copied += CopyNonDbTree(d, Path.Combine(dst, Path.GetFileName(d)), false);
        }
        return copied;
    }

    private void ScheduleServiceRestart()
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(750);
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    var launcher = Path.Combine(_paths.Root, "YGServer.exe");
                    if (File.Exists(launcher) && IsWindowsServiceRunning())
                    {
                        Process.Start(new ProcessStartInfo(launcher)
                        {
                            ArgumentList = { "apply-restart" },
                            WorkingDirectory = _paths.Root,
                            UseShellExecute = false,
                            CreateNoWindow = true,
                        });
                        return;
                    }
                }
                _lifetime.StopApplication();
            }
            catch (Exception e)
            {
                _log.LogError(e, "触发数据目录切换后的服务重启失败");
            }
        });
    }

    private static bool IsWindowsServiceRunning()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var psi = new ProcessStartInfo("sc.exe", "query YGServer")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            if (p == null) return false;
            var outp = p.StandardOutput.ReadToEnd();
            p.WaitForExit(3000);
            return p.ExitCode == 0 && outp.Contains("RUNNING", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static void GrantWindowsServiceAccess(string dir)
    {
        if (!OperatingSystem.IsWindows() || !Directory.Exists(dir)) return;
        foreach (var acct in new[] { "NT AUTHORITY\\LocalService:(OI)(CI)M", "NT SERVICE\\YGServer:(OI)(CI)M" })
        {
            try
            {
                var psi = new ProcessStartInfo("icacls.exe")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                psi.ArgumentList.Add(dir);
                psi.ArgumentList.Add("/grant");
                psi.ArgumentList.Add(acct);
                using var p = Process.Start(psi);
                p?.WaitForExit(5000);
            }
            catch { }
        }
    }

    private static void EnsureWritable(string dir)
    {
        var probe = Path.Combine(dir, ".yg-write-probe-" + Guid.NewGuid().ToString("N")[..8]);
        File.WriteAllText(probe, "ok");
        File.Delete(probe);
    }

    private static DriveInfo? SafeDrive(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            return string.IsNullOrEmpty(root) ? null : new DriveInfo(root);
        }
        catch { return null; }
    }

    private static List<(string root, string label, long freeBytes, long totalBytes)> RawDrives()
    {
        var list = new List<(string, string, long, long)>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (!d.IsReady) continue;
                var label = "";
                try { label = d.VolumeLabel; } catch { }
                list.Add((DeploymentLayout.TrimTrailingSeparator(d.RootDirectory.FullName), label, d.AvailableFreeSpace, d.TotalSize));
            }
            catch { }
        }
        return list;
    }

    private static List<DriveDto> ListDrives() =>
        RawDrives().Select(d => new DriveDto(
            d.root,
            d.label,
            d.freeBytes,
            d.totalBytes,
            d.freeBytes / 1024 / 1024 / 1024,
            d.totalBytes / 1024 / 1024 / 1024)).ToList();

    private static long EstimateActiveDataBytes(string dataDir)
    {
        if (!Directory.Exists(dataDir)) return 0;
        long sum = 0;
        try
        {
            foreach (var f in Directory.GetFiles(dataDir))
                try { sum += new FileInfo(f).Length; } catch { }
            foreach (var sub in new[] { "users", "projects", "shared", "secrets", "config", "budget" })
                sum += DirBytes(Path.Combine(dataDir, sub));
        }
        catch { }
        return sum;
    }

    private static long DirBytes(string dir)
    {
        if (!Directory.Exists(dir)) return 0;
        long total = 0;
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                try { total += new FileInfo(f).Length; } catch { }
        }
        catch { }
        return total;
    }

    public sealed record DriveDto(string root, string label, long freeBytes, long totalBytes, long freeGb, long totalGb);
}
