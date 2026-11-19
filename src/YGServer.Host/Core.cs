using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using YGServer.Infrastructure;
using YGServer.Kernel;

namespace YGServer.Host;

public sealed class ServerPaths
{
    public string Root { get; }
    public string App => Path.Combine(Root, "app");
    public string Web => Path.Combine(Root, "web");
    public string Resources => Path.Combine(Root, "resources");
    public string Addons => Path.Combine(Root, "addons");
    public string Data { get; set; }
    public string ConfigDir => DeploymentLayout.ConfigDirectory(Data);
    public string Logs => DeploymentLayout.LogsDirectory(Data);
    public string Backup => DeploymentLayout.BackupDirectory(Data);
    public string Update => Path.Combine(Root, "update");
    public string BootstrapConfig => DeploymentLayout.BootstrapConfigFile(Root);
    public string Config => DeploymentLayout.ResolveConfigFile(Root);

    public ServerPaths(string root)
    {
        Root = DeploymentLayout.TrimTrailingSeparator(Path.GetFullPath(root));
        Data = DeploymentLayout.DefaultDataDirectory(Root);
    }

    /// <summary>安装根目录：环境变量 YGSERVER_ROOT 优先；否则取程序目录（app\）的上一级。</summary>
    public static ServerPaths Detect()
    {
        var env = Environment.GetEnvironmentVariable("YGSERVER_ROOT");
        if (!string.IsNullOrEmpty(env)) return new(env);
        var baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var parent = Directory.GetParent(baseDir)?.FullName ?? baseDir;
        return new(Path.GetFileName(baseDir).Equals("app", StringComparison.OrdinalIgnoreCase) ? parent : baseDir);
    }
}

public sealed class ServerConfig
{
    public int Port { get; set; } = 8080;
    public bool Lan { get; set; }
    public string? CertPath { get; set; }
    public string? CertPassword { get; set; }
    /// <summary>
    /// 额外的 HTTPS 监听端口（0 = 不开）。
    ///
    /// 有了它就能**同时**保留明文 HTTP（内网 / 反代回源）与 HTTPS（对外）两个入口：
    /// 之前只要配了 certPath，cfg.Port 就会**从 HTTP 整个换成 HTTPS**，
    /// 依赖明文回源的既有链路（比如 frp 的 http 代理）会被直接打断。
    /// 典型用法：{"port":8080,"lan":true,"httpsPort":8443,"certPath":"...","certPassword":"..."}
    /// </summary>
    public int HttpsPort { get; set; }
    public string? DataDir { get; set; }
    /// <summary>
    /// OCR 子进程使用的 Python 解释器**绝对路径**。
    ///
    /// 服务以 LocalService 账户运行时机器级 PATH 里没有 python（python 只在交互式用户的
    /// 用户级 PATH 下），不显式写死路径就必然「找不到文件」，扫描版 PDF 与图片的文字抽取全废。
    /// 由 YGServer.exe 安装 OCR 扩展包时写入，Doctor 自检按同一份解析逻辑复核。
    /// </summary>
    public string? OcrPython { get; set; }
    /// <summary>单次请求体/上传上限（字节）。0 = 用默认 256 MB。</summary>
    public long MaxUploadBytes { get; set; }
    public static ServerConfig Load(ServerPaths p)
    {
        try { return File.Exists(p.Config) ? JsonSerializer.Deserialize<ServerConfig>(File.ReadAllText(p.Config), Json.Options) ?? new() : new(); }
        catch (JsonException) { return new(); }
    }
    public void Save(ServerPaths p)
    {
        var file = p.BootstrapConfig;
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, Json.Serialize(this));
    }
}

public sealed class UserPrefs { public string Theme { get; set; } = "system"; public string FontSize { get; set; } = "md"; public string Density { get; set; } = "normal"; public string Lang { get; set; } = "zh-CN"; }

public sealed class UserAccount
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    /// <summary>
    /// 对外展示的固定用户标识：创建（或存量迁移）时由系统生成 8 位唯一串，**一经生成永不更改**。
    /// 登录名与显示名是可改的业务字段；外部对账、台账、名册引用一律以 uid 为准。
    /// </summary>
    public string Uid { get; set; } = "";
    public string Login { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Role { get; set; } = "user";
    public string PasswordHash { get; set; } = "";
    public string Status { get; set; } = "active";
    public int SessionVersion { get; set; } = 1;
    public long QuotaBytes { get; set; }
    public string About { get; set; } = "";
    public string LastAgentId { get; set; } = "";
    public UserPrefs Prefs { get; set; } = new();
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public bool IsAdmin => Role == "admin";
}

public sealed class SessionRecord
{
    public string Id { get; set; } = "";
    public string UserId { get; set; } = "";
    public string Csrf { get; set; } = "";
    public string UserAgent { get; set; } = "";
    public int UserSessionVersion { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset LastSeen { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class SystemSettings
{
    public int MaxIterations { get; set; } = 16;
    public int ContextInputLimit { get; set; } = 100_000;
    public int IdleTimeoutSec { get; set; } = 180;
    public int LoopThreshold { get; set; } = 3;
    public bool ConvergenceEnforced { get; set; } = true;
    public bool BreakerEnabled { get; set; } = true;
    public int ResearchBudget { get; set; } = 32;
    public long BackgroundTokenBudget { get; set; } = 2_000_000;
    public int MaxDelegationDepth { get; set; } = 2;
    public int MaxParallelSubTasks { get; set; } = 3;
    public int SubAgentTimeoutMinutes { get; set; } = 10;
    public Guid? FallbackModelId { get; set; }
    public int PerUserRuns { get; set; } = 2;
    public int GlobalRuns { get; set; } = 8;
    public long MaxFileBytes { get; set; } = 200L * 1024 * 1024;
    public long DefaultQuotaBytes { get; set; } = 10L * 1024 * 1024 * 1024;
    public bool ShowReasoning { get; set; } = true;
    /// <summary>
    /// 共享项目（团队协作）总开关。**默认关闭** —— 按产品方案 §6 的上线顺序，
    /// 先在关闭状态下验证兼容性，再按团队灰度开启。
    /// </summary>
    public bool SharedProjectsEnabled { get; set; } = false;
    public SearchSettings Search { get; set; } = new();
}

public static class PasswordHasher
{
    public static int Iterations = 600_000;
    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var h = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(h)}";
    }
    public static bool Verify(string password, string stored)
    {
        var p = stored.Split('$');
        if (p.Length != 4 || p[0] != "pbkdf2") return false;
        var h = Rfc2898DeriveBytes.Pbkdf2(password, Convert.FromBase64String(p[2]), int.Parse(p[1]), HashAlgorithmName.SHA256, 32);
        return CryptographicOperations.FixedTimeEquals(h, Convert.FromBase64String(p[3]));
    }
    public static string? Validate(string password)
    {
        if (password.Length < 10) return "密码至少 10 位";
        var kinds = new[] { password.Any(char.IsLower), password.Any(char.IsUpper), password.Any(char.IsDigit), password.Any(c => !char.IsLetterOrDigit(c)) }.Count(x => x);
        return kinds < 2 ? "密码需包含至少两类字符（大写/小写/数字/符号）" : null;
    }

    /// <summary>
    /// 账号不存在时也跑一次同等成本的 PBKDF2。
    /// 否则「用户存在但密码错」要跑 60 万轮、「用户不存在」立即返回 —— 两条路径的耗时差
    /// 足以让攻击者用响应时间枚举出哪些账号真实存在。
    /// </summary>
    private static readonly string DummyHash = Hash("ygserver-dummy-password-never-matches-any-account");
    public static void DummyVerify(string password) => Verify(password, DummyHash);
}

/// <summary>system.db：用户、会话、模型、Agent、系统参数、审计、运行索引、用量。</summary>
public sealed class SystemStore : IDisposable
{
    public SqliteDb Db { get; }
    public IDocStore Docs => Db;
    public SystemStore(string dataDir) { Db = new SqliteDb(Path.Combine(dataDir, "system.db")); }

    public const string CUser = "user", CSession = "session", CModel = "model", CAgent = "agent", CSettings = "settings", CAudit = "admin_audit", CRun = "run_index", CIdem = "idem", CUsage = "usage";
    public const string CResSkill = "res_skill", CResStandard = "res_standard", CResCombo = "res_combo", CResSoul = "res_soul";

    public IReadOnlyList<UserAccount> Users() => Docs.List<UserAccount>(CUser, limit: 10000);
    public UserAccount? User(string id) => Docs.Get<UserAccount>(CUser, id);
    // 同名账号可能因 reset-admin 后重建而产生多条（reset-admin 只停用、不释放登录名）：
    // 优先返回 active 的，其次取最新创建的，避免解析到已停用的旧记录导致永远登录不上。
    public UserAccount? UserByLogin(string login) =>
        Docs.List<UserAccount>(CUser, key2: login.ToLowerInvariant(), limit: 1000)
            .OrderByDescending(u => u.Status == "active")
            .ThenByDescending(u => u.CreatedAt)
            .FirstOrDefault();
    public void SaveUser(UserAccount u) => Docs.Put(CUser, u.Id, u, null, u.Login.ToLowerInvariant(), u.CreatedAt.ToString("O"));
    public bool DeleteUser(string id) => Docs.Delete(CUser, id);
    public bool HasAdmin() => Users().Any(u => u.IsAdmin && u.Status == "active");

    /// <summary>生成一个不与现有账号冲突的 8 位 uid（创建新账号用）。</summary>
    public string GenerateUid()
    {
        var taken = Users().Where(x => !string.IsNullOrEmpty(x.Uid)).Select(x => x.Uid).ToHashSet(StringComparer.Ordinal);
        string s;
        do { s = Guid.NewGuid().ToString("N")[..8]; } while (!taken.Add(s));
        return s;
    }

    /// <summary>
    /// 给缺 uid 的存量账号补发唯一 uid（1.0.5 迁移：uid 一经生成永不更改，登录名/显示名才可改）。
    /// 启动时执行，幂等；返回补发数量。
    /// </summary>
    public int EnsureUids()
    {
        var n = 0;
        foreach (var u in Users())
        {
            if (!string.IsNullOrEmpty(u.Uid)) continue;
            u.Uid = GenerateUid();
            SaveUser(u); n++;
        }
        return n;
    }

    public SystemSettings Settings()
    {
        var s = Docs.Get<SystemSettings>(CSettings, "system") ?? new SystemSettings();
        return s;
    }
    public void SaveSettings(SystemSettings s) => Docs.Put(CSettings, "system", s);

    public void AdminAudit(string actor, string action, string target, string detail = "") =>
        Docs.Put(CAudit, Guid.NewGuid().ToString(), new AdminAuditRecord { Actor = actor, Action = action, Target = target, Detail = detail }, null, null, DateTimeOffset.UtcNow.ToString("O"));

    public void Dispose() => Db.Dispose();
}

public sealed class AdminAuditRecord { public string Actor { get; set; } = ""; public string Action { get; set; } = ""; public string Target { get; set; } = ""; public string Detail { get; set; } = ""; public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow; }

public sealed class ModelCatalog : IModelCatalog
{
    private readonly SystemStore _s;
    public ModelCatalog(SystemStore s) { _s = s; }
    public IReadOnlyList<ModelConfig> All() => _s.Docs.List<ModelConfig>(SystemStore.CModel, limit: 1000);
    public ModelConfig? Raw(Guid id) => _s.Docs.Get<ModelConfig>(SystemStore.CModel, id.ToString());
    public ModelConfig? Get(Guid id) { var m = Raw(id); return m == null ? null : Decrypt(m); }
    public ModelConfig? Default() { var all = All(); var m = all.FirstOrDefault(x => x.IsDefault && x.Enabled) ?? all.FirstOrDefault(x => x.Enabled); return m == null ? null : Decrypt(m); }
    private static ModelConfig Decrypt(ModelConfig m)
    {
        var c = Json.Deserialize<ModelConfig>(Json.Serialize(m))!;
        c.ApiKey = SecretProtector.Unprotect(m.ApiKey); return c;
    }
    public ModelConfig Save(ModelConfig m, string? plainKey)
    {
        var old = Raw(m.Id);
        m.ApiKey = plainKey != null ? SecretProtector.Protect(plainKey) : (old?.ApiKey ?? "");
        m.UpdatedAt = DateTimeOffset.UtcNow;
        if (m.IsDefault) foreach (var o in All().Where(o => o.Id != m.Id && o.IsDefault)) { o.IsDefault = false; _s.Docs.Put(SystemStore.CModel, o.Id.ToString(), o); }
        _s.Docs.Put(SystemStore.CModel, m.Id.ToString(), m, null, null, m.Name);
        return m;
    }
    public bool Delete(Guid id) => _s.Docs.Delete(SystemStore.CModel, id.ToString());
}

public sealed class AgentCatalog : IAgentCatalog
{    private readonly SystemStore _s;
    public AgentCatalog(SystemStore s) { _s = s; }
    public IReadOnlyList<AgentDefinition> All(bool includeTemporary = false) =>
        _s.Docs.List<AgentDefinition>(SystemStore.CAgent, limit: 2000).Where(a => includeTemporary || !a.IsTemporary).ToList();
    public AgentDefinition? Get(Guid id) => _s.Docs.Get<AgentDefinition>(SystemStore.CAgent, id.ToString());
    public AgentDefinition? FindByName(string name) => _s.Docs.List<AgentDefinition>(SystemStore.CAgent, limit: 2000).FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    public IReadOnlyList<AgentDefinition> Delegatable() => All().Where(a => a.Status == "published" && !a.IsMain).ToList();
    public AgentDefinition SaveTemporary(AgentDefinition a) { a.IsTemporary = true; Save(a, "run"); return a; }
    public AgentDefinition Save(AgentDefinition a, string actor)
    {
        var old = Get(a.Id);
        a.Version = (old?.Version ?? 0) + 1; a.UpdatedAt = DateTimeOffset.UtcNow; a.UpdatedBy = actor;
        _s.Docs.Put(SystemStore.CAgent, a.Id.ToString(), a, a.IsTemporary ? "temp" : "perm", a.Status, a.Name);
        return a;
    }
    public bool Delete(Guid id) => _s.Docs.Delete(SystemStore.CAgent, id.ToString());

    /// <summary>Agent 保存期校验：Soul 同轴互斥。</summary>
    public static string? ValidateSouls(AgentDefinition a, IReadOnlyList<SoulDoc> souls)
    {
        if (a.SoulIds == null || a.SoulIds.Count == 0) return null;
        var picked = new List<SoulDoc>();
        foreach (var id in a.SoulIds)
        {
            var s = souls.FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (s == null) return $"绑定的性格条目 {id} 不存在";
            picked.Add(s);
        }
        var conflicts = SoulGuard.Conflicts(picked);
        return conflicts.Count > 0 ? "同一性格轴只能绑定一条（" + string.Join("；", conflicts) + "）" : null;
    }
    public IReadOnlyList<AgentDefinition> VisibleTo(UserAccount u) => All().Where(a => a.Status == "published" && a.Visibility != "hidden" &&
        (a.Visibility == "all" || a.VisibleToUsers.Contains(Guid.Parse(u.Id)))).OrderByDescending(a => a.IsMain).ThenBy(a => a.Name).ToList();

    /// <summary>
    /// 首次启动导入 resources/agents/*.json（按 PresetKey 去重，之后以数据库为准）。
    /// 资源库升级后，仍由系统维护的预置 Agent 按新预置完整对齐（包括移除已退役的绑定）；
    /// 人工编辑过的 Agent 只补齐新增绑定，不删除或覆盖人工修改。
    ///
    /// 发布状态：预置 Agent 以 JSON 里声明的 <c>status</c> 为准（出厂即 published，
    /// 免去管理员逐个点「发布」）。若数据库里仍是 draft，只有在**该记录仍由系统预置维护**
    /// （UpdatedBy 为 preset / preset-sync）时才会被升级为 published；管理员或用户手动停用过的
    /// （UpdatedBy 是具体账号）不会被自动改回来。
    /// </summary>
    public int ImportPresets(string resourcesRoot, ModelCatalog models, IPromptResources res, string presetVersion = "")
    {
        var dir = Path.Combine(resourcesRoot, "agents"); if (!Directory.Exists(dir)) return 0;
        var n = 0; var existing = All(true).Where(a => a.PresetKey != null).ToDictionary(a => a.PresetKey!, a => a);
        var souls = res.Souls.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var f in Directory.GetFiles(dir, "*.json").OrderBy(f => f))
        {
            var a = Json.Deserialize<AgentDefinition>(File.ReadAllText(f)); if (a?.PresetKey == null) continue;
            var wantStatus = a.Status == "published" ? "published" : "draft";
            if (!existing.TryGetValue(a.PresetKey, out var cur))
            {
                a.Id = Guid.NewGuid(); a.Status = wantStatus; a.PresetVersion = presetVersion; Save(a, "preset"); n++;
                continue;
            }
            if (!string.IsNullOrEmpty(presetVersion) && cur.PresetVersion == presetVersion) continue;
            var changed = false;
            var owned = IsPresetOwned(cur);
            bool Replace(List<string> current, List<string> wanted)
            {
                if (current.Count == wanted.Count && current.Zip(wanted).All(x => x.First.Equals(x.Second, StringComparison.OrdinalIgnoreCase))) return false;
                current.Clear(); current.AddRange(wanted); return true;
            }
            if (owned)
            {
                if (Replace(cur.SkillIds, a.SkillIds)) changed = true;
                if (Replace(cur.StandardIds, a.StandardIds)) changed = true;
                if (Replace(cur.EnabledToolIds, a.EnabledToolIds)) changed = true;
                if (Replace(cur.DirectToolIds, a.DirectToolIds)) changed = true;
                if (Replace(cur.SoulIds, a.SoulIds)) changed = true;
                if (cur.OnDemandTools != a.OnDemandTools) { cur.OnDemandTools = a.OnDemandTools; changed = true; }
                // 思考档位随预置走（预置维护的照单全收）
                if (!string.Equals(cur.Params.ReasoningEffort, a.Params.ReasoningEffort, StringComparison.Ordinal)) { cur.Params.ReasoningEffort = a.Params.ReasoningEffort; changed = true; }
            }
            else
            {
                foreach (var id in a.SkillIds) if (!cur.SkillIds.Contains(id, StringComparer.OrdinalIgnoreCase)) { cur.SkillIds.Add(id); changed = true; }
                foreach (var id in a.StandardIds) if (!cur.StandardIds.Contains(id, StringComparer.OrdinalIgnoreCase)) { cur.StandardIds.Add(id); changed = true; }
                foreach (var t in a.EnabledToolIds) if (!cur.EnabledToolIds.Contains(t, StringComparer.OrdinalIgnoreCase)) { cur.EnabledToolIds.Add(t); changed = true; }
                foreach (var t in a.DirectToolIds) if (!cur.DirectToolIds.Contains(t, StringComparer.OrdinalIgnoreCase)) { cur.DirectToolIds.Add(t); changed = true; }
                if (a.OnDemandTools && !cur.OnDemandTools) { cur.OnDemandTools = true; changed = true; }
                // 人工编辑过的 Agent 只在空缺时补默认思考档，不覆盖管理员调过的值
                if (string.IsNullOrWhiteSpace(cur.Params.ReasoningEffort) && !string.IsNullOrWhiteSpace(a.Params.ReasoningEffort)) { cur.Params.ReasoningEffort = a.Params.ReasoningEffort; changed = true; }
                foreach (var id in a.SoulIds)
                {
                    if (cur.SoulIds.Contains(id, StringComparer.OrdinalIgnoreCase)) continue;
                    if (!souls.TryGetValue(id, out var s)) continue;
                    if (cur.SoulIds.Any(e => souls.TryGetValue(e, out var x) && x.Axis.Equals(s.Axis, StringComparison.OrdinalIgnoreCase))) continue;
                    cur.SoulIds.Add(id); changed = true;
                }
            }
            if ((owned || string.IsNullOrWhiteSpace(cur.Soul)) && !string.IsNullOrWhiteSpace(a.Soul) && cur.Soul != a.Soul) { cur.Soul = a.Soul; changed = true; }
            // 出厂即发布：仅在记录仍由系统预置维护时改状态，不覆盖人工停用
            if (wantStatus == "published" && cur.Status != "published" && IsPresetOwned(cur)) { cur.Status = "published"; changed = true; }
            if (changed || cur.PresetVersion != presetVersion) { cur.PresetVersion = presetVersion; Save(cur, "preset-sync"); n++; }
        }
        return n;
    }

    /// <summary>该 Agent 是否仍由系统预置维护（从未被人工编辑/发布/停用过）。</summary>
    private static bool IsPresetOwned(AgentDefinition a) =>
        string.IsNullOrEmpty(a.UpdatedBy) || a.UpdatedBy is "preset" or "preset-sync";

    public AgentDefinition? PresetFromFile(string resourcesRoot, string presetKey)
    {
        var dir = Path.Combine(resourcesRoot, "agents"); if (!Directory.Exists(dir)) return null;
        foreach (var f in Directory.GetFiles(dir, "*.json")) { var a = Json.Deserialize<AgentDefinition>(File.ReadAllText(f)); if (a?.PresetKey == presetKey) return a; }
        return null;
    }
}

/// <summary>
/// 登录限流：账号维度 + IP 维度双限。
/// 原实现只按 login 名计数，且登录端点完全未认证 —— 任何人只要对某个已知账号连错 5 次，
/// 就能把对方（包括管理员）**永久锁死**（每 5 分钟可再触发一次），同时没有任何 IP 维度，
/// 撞库可以横向铺开到大量账号（每账号 5 次机会）。现在两维度独立计数，任一维度超限即锁定。
/// </summary>
public sealed class LoginLimiter
{
    private sealed record Entry(int Fails, DateTimeOffset ExpiresAt, bool Locked);
    private readonly ConcurrentDictionary<string, Entry> _byAccount = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Entry> _byIp = new(StringComparer.Ordinal);

    private const int AccountThreshold = 5;      // 账号维度：5 次失败锁 5 分钟
    private const int AccountWindowMinutes = 5;
    private const int IpThreshold = 30;          // IP 维度：1 分钟内 30 次失败锁 1 分钟（防撞库铺开）
    private const int IpWindowMinutes = 1;

    public bool Locked(string account, string ip)
    {
        var now = DateTimeOffset.UtcNow;
        return IsLocked(_byAccount, account, now) || IsLocked(_byIp, ip, now);
    }

    private static bool IsLocked(ConcurrentDictionary<string, Entry> d, string key, DateTimeOffset now)
        => d.TryGetValue(key, out var e) && e.Locked && e.ExpiresAt > now;

    public void Fail(string account, string ip)
    {
        Bump(_byAccount, account, AccountThreshold, AccountWindowMinutes);
        Bump(_byIp, ip, IpThreshold, IpWindowMinutes);
    }

    private static void Bump(ConcurrentDictionary<string, Entry> d, string key, int threshold, int windowMinutes)
    {
        var now = DateTimeOffset.UtcNow;
        d.AddOrUpdate(key,
            _ => new Entry(1, now.AddMinutes(windowMinutes), false),
            (_, e) =>
            {
                if (e.ExpiresAt <= now) return new Entry(1, now.AddMinutes(windowMinutes), false);       // 上一轮已过期 → 重新计数
                var fails = e.Fails + 1;
                return fails >= threshold ? new Entry(0, now.AddMinutes(windowMinutes), true) : new Entry(fails, e.ExpiresAt, false);
            });
    }

    /// <summary>登录成功：清掉该账号的失败计数（IP 维度的计数保留，避免用正确密码刷掉 IP 限制）。</summary>
    public void Ok(string account) => _byAccount.TryRemove(account, out _);

    /// <summary>
    /// 清理过期条目。条目只在登录成功时按账号移除，未认证端点可以用随机用户名把字典撑爆
    /// （原实现的过期条目永不清理）。
    /// </summary>
    public int PruneExpired()
    {
        var now = DateTimeOffset.UtcNow; var n = 0;
        foreach (var kv in _byAccount) if (kv.Value.ExpiresAt <= now && _byAccount.TryRemove(kv.Key, out _)) n++;
        foreach (var kv in _byIp) if (kv.Value.ExpiresAt <= now && _byIp.TryRemove(kv.Key, out _)) n++;
        return n;
    }
}

public sealed class AuthService
{
    public const string Cookie = "ygs";
    private readonly SystemStore _s;
    public AuthService(SystemStore s) { _s = s; }
    public static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    public (string token, SessionRecord s) CreateSession(UserAccount u, string ua)
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        var s = new SessionRecord { Id = Hash(token), UserId = u.Id, Csrf = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(), UserAgent = ua.Length > 200 ? ua[..200] : ua, UserSessionVersion = u.SessionVersion, ExpiresAt = DateTimeOffset.UtcNow.AddDays(7) };
        _s.Docs.Put(SystemStore.CSession, s.Id, s, u.Id, null, s.CreatedAt.ToString("O"));
        return (token, s);
    }

    public (UserAccount user, SessionRecord session)? Resolve(string? token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        var s = _s.Docs.Get<SessionRecord>(SystemStore.CSession, Hash(token)); if (s == null) return null;
        if (s.ExpiresAt < DateTimeOffset.UtcNow) { _s.Docs.Delete(SystemStore.CSession, s.Id); return null; }
        var u = _s.User(s.UserId);
        if (u == null || u.Status != "active" || u.SessionVersion != s.UserSessionVersion) return null;
        if ((DateTimeOffset.UtcNow - s.LastSeen).TotalMinutes > 5) { s.LastSeen = DateTimeOffset.UtcNow; _s.Docs.Put(SystemStore.CSession, s.Id, s, u.Id, null, s.CreatedAt.ToString("O")); }
        return (u, s);
    }

    public void Revoke(string sessionId) => _s.Docs.Delete(SystemStore.CSession, sessionId);
    public IReadOnlyList<SessionRecord> SessionsOf(string userId) => _s.Docs.List<SessionRecord>(SystemStore.CSession, userId);
    public void RevokeAll(string userId) { foreach (var s in SessionsOf(userId)) Revoke(s.Id); }
}

/// <summary>
/// 资源覆盖存储：管理端对规范 / 技能 / 组合 / Soul 的编辑版本存 system.db。
/// 随包文件是真源，但管理员的编辑必须优先于它，且不被升级覆盖掉。
/// </summary>
public sealed class SystemResourceStore : IResourceStore
{
    private readonly SystemStore _s;
    public SystemResourceStore(SystemStore s) { _s = s; }

    public IReadOnlyDictionary<string, SkillDoc> SkillOverrides() =>
        _s.Docs.List<SkillDoc>(SystemStore.CResSkill, limit: 5000).ToDictionary(x => x.Id, x => x, StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, StandardDoc> StandardOverrides() =>
        _s.Docs.List<StandardDoc>(SystemStore.CResStandard, limit: 5000).ToDictionary(x => x.Id, x => x, StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, CombinationDoc> CombinationOverrides() =>
        _s.Docs.List<CombinationDoc>(SystemStore.CResCombo, limit: 5000).ToDictionary(x => x.Code, x => x, StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, SoulDoc> SoulOverrides() =>
        _s.Docs.List<SoulDoc>(SystemStore.CResSoul, limit: 5000).ToDictionary(x => x.Id, x => x, StringComparer.OrdinalIgnoreCase);

    public void SaveSkill(SkillDoc d) => _s.Docs.Put(SystemStore.CResSkill, d.Id, d);
    public void SaveStandard(StandardDoc d) => _s.Docs.Put(SystemStore.CResStandard, d.Id, d);
    public void SaveCombination(CombinationDoc d) => _s.Docs.Put(SystemStore.CResCombo, d.Code, d);
    public void SaveSoul(SoulDoc d) => _s.Docs.Put(SystemStore.CResSoul, d.Id, d);
    public bool DeleteSoul(string id) => _s.Docs.Delete(SystemStore.CResSoul, id);
}