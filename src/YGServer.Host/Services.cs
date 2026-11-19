using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using YGServer.Infrastructure;
using YGServer.Kernel;
using YGServer.Projects;

namespace YGServer.Host;

public static class VersionInfo
{
    public static string App => typeof(VersionInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0] ?? "0.0.0";
    public static readonly DateTimeOffset StartedAt = DateTimeOffset.UtcNow;

    public static object Describe(ServerPaths p)
    {
        object? modules = null, resources = null; string? web = null;
        try { var m = Path.Combine(p.App, "app.manifest.json"); if (File.Exists(m)) modules = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(m)); } catch { }
        try { var m = Path.Combine(p.Resources, "resources.manifest.json"); if (File.Exists(m)) resources = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(m)); } catch { }
        try { var m = Path.Combine(p.Web, "version.json"); if (File.Exists(m)) web = File.ReadAllText(m); } catch { }
        return new { app = App, modules, resources, web, startedAt = StartedAt };
    }
}

/// <summary>
/// 项目访问的**唯一**判定入口（0.7.0 起）。
///
/// 产品方案 §5.2 列了 8 个必须校验授权的入口（项目 API / 入队 / 工具 / 模型 / 确认 / SSE / 文件流 / 接续）。
/// 分散判断必然漏掉一处 —— 漏掉一处就是一个越权口子。所以这里的规则是：
/// **所有入口的可见性判定都只经过本类**，别处不许自己判「这个用户能不能看这个项目」。
///
/// 双轨并存：
/// - 个人项目 → 继续走原来的每用户库（行为完全不变）；
/// - 共享项目 → 走 <c>data\projects\&lt;projectId&gt;\project.db</c>，成员资格由 ProjectMember 决定。
///
/// 判定口径（与产品方案 §5.3 一致）：
/// - 项目或对象**不可见** → 404（不透露它是否存在）；
/// - 可见但**角色权限不足** → 403。
/// </summary>
public sealed class ProjectAccess : IProjectScope
{
    private readonly ProjectServices _personal;
    private readonly SharedStores _shared;
    private readonly IMaterialExtractor _ex;
    private readonly ConcurrentDictionary<string, ProjectService> _sharedServices = new(StringComparer.Ordinal);

    /// <summary>名册库里共享项目元信息的集合名。</summary>
    public const string CSharedMeta = "sharedproject";
    /// <summary>项目库内成员集合名。</summary>
    public const string CMember = "member";

    public ProjectAccess(ProjectServices personal, SharedStores shared, IMaterialExtractor ex)
    { _personal = personal; _shared = shared; _ex = ex; }

    public SharedStores Shared => _shared;

    /// <summary>
    /// 成员被撤销时的回调（由宿主在启动时注册）：取消该成员在该项目下的在途运行与待确认请求。
    /// 撤权必须**立即生效** —— 方案 A04：正在排队/运行/等待人工确认的任务都要进入撤销终态，
    /// 后到的结果不得再写入项目。
    /// </summary>
    public Action<string, string>? OnMemberRevoked;

    /// <summary>共享项目服务实例（同一项目复用同一个实例）。</summary>
    public ProjectService? SharedService(string projectId)
    {
        try
        {
            var id = SharedStores.SafeProjectId(projectId);
            return _sharedServices.GetOrAdd(id, k => new ProjectService(_shared.Project(k), _shared.Project(k), _shared.ProjectMaterials(k), _ex));
        }
        catch (ArgumentException) { return null; }
    }

    /// <summary>该 ID 是不是共享项目（名册库里有元信息）。</summary>
    public bool IsShared(string projectId)
    {
        try { return _shared.Roster.Get<SharedProjectMeta>(CSharedMeta, SharedStores.SafeProjectId(projectId)) != null; }
        catch (ArgumentException) { return false; }
    }

    /// <summary>取项目内的成员关系（不含状态过滤）。</summary>
    public ProjectMember? Member(string projectId, string userId)
    {
        try
        {
            var id = SharedStores.SafeProjectId(projectId);
            return _shared.Project(id).Get<ProjectMember>(CMember, id + ":" + userId);
        }
        catch (ArgumentException) { return null; }
    }

    /// <summary>
    /// 把共享项目的 Service 与库连接移出缓存并关闭：删除项目前必须先调，
    /// 否则 Windows 上 project.db 被本进程锁住删不掉。
    /// </summary>
    public void DropSharedService(string projectId)
    {
        var id = SharedStores.SafeProjectId(projectId);
        if (_sharedServices.TryRemove(id, out _)) { }
        _shared.ForgetProject(id);
    }

    /// <summary>
    /// 解析当前用户对某项目的访问权。
    /// 返回 null = **不可见**（调用方应回 404）；返回但角色不足 = 调用方回 403。
    /// </summary>
    public ProjectAccessResult? Resolve(HttpContext c, string projectId)
    {
        var userId = Api.U(c).Id;
        if (IsShared(projectId))
        {
            var svc = SharedService(projectId); if (svc == null) return null;
            var meta = _shared.Roster.Get<SharedProjectMeta>(CSharedMeta, SharedStores.SafeProjectId(projectId));
            var member = Member(projectId, userId);
            // 成员被撤销 → 立即失效：不可见（404），连「曾经是成员」都不透露
            if (!MemberState.IsActive(member)) return null;
            return new ProjectAccessResult(svc, true, meta, member!.Role, ProjectRoles.IsLead(member.Role), member.AuthVersion);
        }
        // 个人项目：只有本人可见
        var personal = _personal.For(userId);
        if (personal.Find(projectId) == null) return null;
        return new ProjectAccessResult(personal, false, null, ProjectRoles.Lead, true, 0);
    }

    // ===== IProjectScope 实现（项目可见性的唯一入口） =====

    /// <summary>
    /// 按 (用户, 项目) 解析。共享项目要求**有效成员**；个人项目只对本人可见。
    /// 不可见一律返回 null（调用方回 404）。
    /// </summary>
    public ProjectService? Resolve(string userId, string projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId)) return null;
        if (IsShared(projectId))
        {
            var svc = SharedService(projectId); if (svc == null) return null;
            var m = Member(projectId, userId);
            if (!MemberState.IsActive(m)) return null;   // 撤销后立即不可见
            return svc;
        }
        var personal = _personal.For(userId);
        return personal.Find(projectId) == null ? null : personal;
    }

    /// <summary>
    /// 当前用户在该项目是否具备**团队长**权限。
    /// 个人项目：本人对自己创建的项目恒为团队长。
    /// 共享项目：以项目内的成员关系（Role=lead）为准。
    /// </summary>
    public bool IsLead(string userId, string projectId)
    {
        if (!IsShared(projectId)) return true;          // 个人项目：本人即负责人
        var m = Member(projectId, userId);
        return MemberState.IsActive(m) && ProjectRoles.IsLead(m.Role);
    }

    /// <summary>该用户可见的全部项目：个人项目 + 参与的共享项目。</summary>
    public IReadOnlyList<(ProjectService Service, Project Project)> ListVisible(string userId)
    {
        var list = new List<(ProjectService, Project)>();
        var personal = _personal.For(userId);
        foreach (var p in personal.ListProjects()) list.Add((personal, p));
        foreach (var (meta, role) in MySharedProjects(userId))
        {
            var svc = SharedService(meta.ProjectId); if (svc == null) continue;
            var p = svc.Find(meta.ProjectId); if (p == null) continue;
            list.Add((svc, p));
        }
        return list;
    }

    /// <summary>当前用户参与的共享项目（遍历各项目库查成员关系；首批规模小，够用）。</summary>
    public IReadOnlyList<(SharedProjectMeta Meta, string Role)> MySharedProjects(string userId)
    {
        var list = new List<(SharedProjectMeta, string)>();
        foreach (var pid in _shared.KnownProjectIds())
        {
            var m = Member(pid, userId); if (!MemberState.IsActive(m)) continue;
            var meta = _shared.Roster.Get<SharedProjectMeta>(CSharedMeta, pid); if (meta == null) continue;
            list.Add((meta, m!.Role));
        }
        return list;
    }
}

/// <summary>项目访问判定结果。</summary>
/// <param name="Service">该项目的服务句柄（共享项目指向项目库，个人项目指向用户库）。</param>
/// <param name="Shared">是否共享项目。</param>
/// <param name="Meta">共享项目元信息（个人项目为 null）。</param>
/// <param name="Role">当前用户在本项目的角色（个人项目恒为团队长）。</param>
/// <param name="IsLead">是否具备团队长权限。</param>
/// <param name="AuthVersion">当前授权版本（写操作提交前校验）。</param>
public sealed record ProjectAccessResult(
    ProjectService Service, bool Shared, SharedProjectMeta? Meta, string Role, bool IsLead, int AuthVersion);

/// <summary>每用户 ProjectService 缓存。</summary>
public sealed class ProjectServices
{
    private readonly UserStores _users; private readonly IMaterialExtractor _ex;
    private readonly ConcurrentDictionary<string, ProjectService> _m = new();
    public ProjectServices(UserStores users, IMaterialExtractor ex) { _users = users; _ex = ex; }
    public ProjectService For(string uid) => _m.GetOrAdd(uid, _ => new ProjectService(_users.Docs(uid), _users.Text(uid), Path.Combine(_users.UserRoot(uid), "materials"), _ex));
    public void Forget(string uid) => _m.TryRemove(uid, out _);
}

/// <summary>
/// 网页采集写入适配器：工具层（Infrastructure）不认识 Host 的 ProjectServices，
/// 只认 <see cref="IWebCaptureSink"/>。这里把写入落到**对应用户**的项目服务上，
/// 保证采集快照和项目资料存在同一个用户库里，别人看不到。
/// </summary>
public sealed class WebCaptureSink : IWebCaptureSink
{
    private readonly ProjectServices _projects;
    public WebCaptureSink(ProjectServices projects) { _projects = projects; }

    public void Capture(string userId, string projectId, WebCapture capture)
    {
        var svc = _projects.For(userId);
        svc.AddWebCapture(projectId, capture);
    }
}

/// <summary>数据库在线快照（每日自动 + 手动/升级前）。保留最近 N 份自动备份。</summary>
public sealed class BackupService
{
    private readonly ServerPaths _p; private readonly SystemStore _sys; private readonly UserStores _users; private readonly SharedStores _shared;
    public BackupService(ServerPaths p, SystemStore sys, UserStores users, SharedStores shared) { _p = p; _sys = sys; _users = users; _shared = shared; }

    public string Snapshot(string label, bool includeFiles = false)
    {
        var dir = Path.Combine(_p.Backup, $"{label}-{DateTime.Now:yyyyMMdd-HHmmss}");
        Directory.CreateDirectory(dir);
        _sys.Db.BackupTo(Path.Combine(dir, "system.db"));
        foreach (var uid in _users.KnownUserIds())
        {
            try { _users.DbFor(uid).BackupTo(Path.Combine(dir, "users", uid, "user.db")); } catch (ArgumentException) { }
        }
        // 共享项目（团队协作）：名册库 + 各项目库必须进备份，否则共享数据在恢复时会整片丢失。
        // 用 SQLite 的在线备份 API 而不是 File.Copy —— WAL 模式下直接复制 .db 会丢掉尚未 checkpoint 的数据。
        var sharedDir = Path.Combine(_p.Data, "shared");
        if (Directory.Exists(sharedDir))
            foreach (var f in Directory.GetFiles(sharedDir, "*.db"))
            {
                try { _shared.Roster.BackupTo(Path.Combine(dir, "shared", Path.GetFileName(f))); } catch { }
            }
        var projectsDir = Path.Combine(_p.Data, "projects");
        if (Directory.Exists(projectsDir))
            foreach (var pd in Directory.GetDirectories(projectsDir))
            {
                var pid = Path.GetFileName(pd); if (string.IsNullOrEmpty(pid)) continue;
                try { _shared.Project(pid).BackupTo(Path.Combine(dir, "projects", pid, "project.db")); } catch { }
                // 项目资料（材料版本）随 includeFiles 一起备，与个人资料口径一致
                if (includeFiles)
                {
                    foreach (var sub in new[] { "materials" })
                    {
                        var src = Path.Combine(pd, sub); if (Directory.Exists(src)) Copy(src, Path.Combine(dir, "projects", pid, sub));
                    }
                }
            }
        if (Directory.Exists(_p.ConfigDir)) Copy(_p.ConfigDir, Path.Combine(dir, "config"));
        var sec = Path.Combine(_p.Data, "secrets"); if (Directory.Exists(sec)) Copy(sec, Path.Combine(dir, "secrets"));
        if (includeFiles) foreach (var uid in _users.KnownUserIds()) foreach (var sub in new[] { "files", "materials" })
        { var src = Path.Combine(_users.UserRoot(uid), sub); if (Directory.Exists(src)) Copy(src, Path.Combine(dir, "users", uid, sub)); }
        File.WriteAllText(Path.Combine(dir, "backup.json"), Json.Serialize(new { at = DateTimeOffset.Now, version = VersionInfo.App, includeFiles }));
        return dir;
    }

    public void Prune(string prefix, int keep)
    {
        if (!Directory.Exists(_p.Backup)) return;
        foreach (var d in Directory.GetDirectories(_p.Backup, prefix + "-*").OrderByDescending(d => d).Skip(keep)) try { Directory.Delete(d, true); } catch { }
    }

    private static void Copy(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.GetFiles(src)) File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true);
        foreach (var d in Directory.GetDirectories(src)) Copy(d, Path.Combine(dst, Path.GetFileName(d)));
    }
}

/// <summary>启动任务：目录、预置 Agent、遗留运行标记 interrupted、首次初始化码、控制令牌、每日备份、过期会话/事件清理。</summary>
public sealed class Bootstrapper : BackgroundService
{
    private readonly ServerPaths _p; private readonly SystemStore _sys; private readonly AgentCatalog _agents; private readonly ModelCatalog _models;
    private readonly RunManager _runs; private readonly BackupService _backup; private readonly UserStores _users; private readonly IPromptResources _res; private readonly ILogger<Bootstrapper> _log;
    private readonly TaskTreeBudget _budget;
    public static string? ControlToken { get; private set; }

    public Bootstrapper(ServerPaths p, SystemStore sys, AgentCatalog agents, ModelCatalog models, RunManager runs, BackupService backup, UserStores users, IPromptResources res, ILogger<Bootstrapper> log, TaskTreeBudget budget)
    { _p = p; _sys = sys; _agents = agents; _models = models; _runs = runs; _backup = backup; _users = users; _res = res; _log = log; _budget = budget; }

    public override Task StartAsync(CancellationToken ct)
    {
        foreach (var d in new[] { _p.Data, _p.ConfigDir, _p.Logs, _p.Backup, _p.Update, Path.Combine(_p.Data, "secrets") }) Directory.CreateDirectory(d);
        var n = _agents.ImportPresets(_p.Resources, _models, _res, VersionInfo.App); if (n > 0) _log.LogInformation("已导入/同步 {N} 个预置 Agent（按预置声明发布）", n);
        // 1.0.5 账号 uid 迁移：给缺 uid 的存量账号补发固定标识（幂等）
        var uidN = _sys.EnsureUids(); if (uidN > 0) _log.LogInformation("已为 {N} 个存量账号补发固定 uid", uidN);
        var i = _runs.MarkInterrupted(); if (i > 0) _log.LogWarning("{N} 个遗留运行已标记为 interrupted", i);
        // 任务树预算：上次进程退出时遗留的在途预留转「待核对」，不直接释放
        var b = _budget.RecoverAll(); if (b > 0) _log.LogWarning("{N} 个任务预算作用域存在未结算的在途预留，已转待核对", b);
        if (!_sys.HasAdmin())
        {
            var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
            File.WriteAllText(Path.Combine(_p.ConfigDir, "init-code.txt"), code);
            _log.LogWarning("尚无管理员。一次性初始化码已写入 {File}，请访问 /setup 创建管理员", Path.Combine(_p.ConfigDir, "init-code.txt"));
        }
        ControlToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        File.WriteAllText(Path.Combine(_p.ConfigDir, "control.token"), ControlToken);
        SeedWorkspaceTemplates();
        return base.StartAsync(ct);
    }

    /// <summary>
    /// 把随包模板播种到各用户工作区的 assets/templates/；启动时补已有用户，/setup 与新增用户创建时立即播种。
    /// 规范（F-06 / F-07 / D-02）里的模板路径都相对工作区根目录（assets/templates/…），
    /// 没有播种的话 Agent 读模板必然落空。
    /// 只补缺失文件——用户已改过的模板保持原样（与 YaoGuang 启动播种同口径）。
    /// </summary>
    private void SeedWorkspaceTemplates()
    {
        foreach (var uid in _users.KnownUserIds())
        {
            var added = SeedWorkspaceTemplate(_p, _users, uid);
            if (added > 0) _log.LogInformation("已向用户 {Uid} 的工作区播种 {N} 个模板文件（assets/templates）", uid, added);
        }
    }

    internal static int SeedWorkspaceTemplate(ServerPaths paths, UserStores users, string uid)
    {
        var src = Path.Combine(paths.Resources, "templates");
        if (!Directory.Exists(src)) return 0;
        var dst = Path.Combine(users.UserRoot(uid), "files", "assets", "templates");
        // overwrite: true —— 官方模板同名覆盖（模板样式升级要能下发到已有用户，见 CopyMissing 说明）
        return CopyMissing(src, dst, overwrite: true);
    }

    /// <summary>
    /// 复制模板到工作区，**同名覆盖**（0.15.0 起）。
    ///
    /// 为什么改成覆盖：官方模板是**产品管控的固定版式**（规范里写明「优先复用模板中的 CSS 和结构」，
    /// 用户自改样式属于少见情况）。此前只补不覆盖，导致**模板样式升级永远到不了已有用户** ——
    /// 线上工作区留的是旧 CSS，随包修了也没用，产出的排版缺陷（如列表左侧空出一大块）照旧出现。
    /// 额外文件（用户自己加的）不删，只覆盖同名文件。
    /// </summary>
    private static int CopyMissing(string src, string dst, bool overwrite = false)
    {
        var added = 0;
        try
        {
            foreach (var f in Directory.EnumerateFiles(src))
            {
                var t = Path.Combine(dst, Path.GetFileName(f));
                if (File.Exists(t))
                {
                    if (!overwrite) continue;
                    // 内容相同就不动，避免无谓地改写时间戳（会让「HTML 比 PDF 旧」之类的判断失真）
                    try
                    {
                        if (SameContent(f, t)) continue;
                        File.Copy(f, t, true);
                        added++;
                    }
                    catch (IOException) { }
                    continue;
                }
                Directory.CreateDirectory(dst);
                File.Copy(f, t, false);
                added++;
            }
            foreach (var d in Directory.EnumerateDirectories(src))
            {
                var name = Path.GetFileName(d);
                added += CopyMissing(d, Path.Combine(dst, name), overwrite);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return added;
    }

    /// <summary>两个文件内容是否相同（按字节比）。</summary>
    private static bool SameContent(string a, string b)
    {
        try
        {
            var fa = new FileInfo(a); var fb = new FileInfo(b);
            if (fa.Length != fb.Length) return false;
            using var sa = File.OpenRead(a); using var sb = File.OpenRead(b);
            var ba = new byte[81920]; var bb = new byte[81920];
            while (true)
            {
                int ra = sa.Read(ba, 0, ba.Length); int rb = sb.Read(bb, 0, bb.Length);
                if (ra != rb) return false;
                if (ra == 0) return true;
                for (int i = 0; i < ra; i++) if (ba[i] != bb[i]) return false;
            }
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var lastBackupDay = "";
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var now = DateTime.Now;
                if (now.Hour >= 2 && now.ToString("yyyyMMdd") != lastBackupDay && !Directory.GetDirectories(_p.Backup, "auto-" + now.ToString("yyyyMMdd") + "-*").Any())
                { _backup.Snapshot("auto"); _backup.Prune("auto", 7); lastBackupDay = now.ToString("yyyyMMdd"); }
                foreach (var s in _sys.Docs.List<SessionRecord>(SystemStore.CSession, limit: 100000).Where(s => s.ExpiresAt < DateTimeOffset.UtcNow)) _sys.Docs.Delete(SystemStore.CSession, s.Id);
                PruneRunEvents();
                ScanOrphans();
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogError(ex, "后台维护失败"); }
            try { await Task.Delay(TimeSpan.FromMinutes(30), ct); } catch (OperationCanceledException) { }
        }
    }

    /// <summary>死链文件扫描（1.0.10）：失效附件/运行目录只报告不删，归属用户确认后再清。</summary>
    private void ScanOrphans()
    {
        foreach (var uid in _users.KnownUserIds())
        {
            try { OrphanScan.ScanUser(_p, _users, uid, _log); }
            catch (Exception ex) { _log.LogWarning(ex, "孤儿扫描失败：{Uid}", uid); }
        }
    }

    private void PruneRunEvents()
    {
        foreach (var uid in _users.KnownUserIds())
        {
            var runs = Path.Combine(_users.UserRoot(uid), "runs"); if (!Directory.Exists(runs)) continue;
            foreach (var f in Directory.EnumerateFiles(runs, "events.jsonl", SearchOption.AllDirectories))
                if (File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-7)) try { File.Delete(f); } catch { }
        }
    }
}

/// <summary>极简文件日志：logs/ygserver-yyyyMMdd.log，保留 30 天。不记录请求正文与密钥。</summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private readonly string _dir; private readonly object _g = new();
    public FileLoggerProvider(string dir) { _dir = dir; Directory.CreateDirectory(dir); try { foreach (var f in Directory.GetFiles(dir, "ygserver-*.log").Where(f => File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-30))) File.Delete(f); } catch { } }
    public ILogger CreateLogger(string category) => new L(this, category);
    public void Dispose() { }
    private void Write(string line) { lock (_g) { try { File.AppendAllText(Path.Combine(_dir, $"ygserver-{DateTime.Now:yyyyMMdd}.log"), line + Environment.NewLine); } catch { } } }
    private sealed class L(FileLoggerProvider p, string cat) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel l) => l >= LogLevel.Information;
        public void Log<TState>(LogLevel l, EventId e, TState s, Exception? ex, Func<TState, Exception?, string> f)
        { if (IsEnabled(l)) p.Write($"{DateTime.Now:HH:mm:ss.fff} [{l}] {cat}: {f(s, ex)}{(ex != null ? " | " + ex.GetType().Name + ": " + ex.Message : "")}"); }
    }
}
