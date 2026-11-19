using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Features;
using YGServer.Infrastructure;
using YGServer.Kernel;
using YGServer.Projects;

namespace YGServer.Host;

public static partial class Api
{
    public static UserAccount U(HttpContext c) => (UserAccount)c.Items["u"]!;
    public static SessionRecord S(HttpContext c) => (SessionRecord)c.Items["s"]!;
    public static T Svc<T>(this HttpContext c) where T : notnull => c.RequestServices.GetRequiredService<T>();

    /// <summary>
    /// 免认证的开放路径（绝对路径、全小写）。
    /// 注意：鉴权口径必须与路由一致 —— ASP.NET Core 的路由对字面量段用 OrdinalIgnoreCase 匹配，
    /// 也就是说 <c>/API/V1/me</c> 与 <c>/api/v1/me</c> 会分发到同一个端点。
    /// 因此**所有**路径比对都必须大小写不敏感，否则大小写变体就会整段绕过鉴权。
    /// </summary>
    public static readonly string[] OpenPaths = { "/api/v1/auth/login", "/api/v1/setup", "/api/v1/setup/status", "/api/v1/version" };

    /// <summary>固定时间比较（避免用 != 比较敏感值留下时序侧信道）。长度不同直接判否。</summary>
    public static bool FixedTimeEquals(string? a, string? b)
    {
        if (a == null || b == null) return false;
        var x = Encoding.UTF8.GetBytes(a); var y = Encoding.UTF8.GetBytes(b);
        return x.Length == y.Length && CryptographicOperations.FixedTimeEquals(x, y);
    }

    public static async Task WriteError(HttpContext ctx, int status, string code, string message, object? details = null)
    {
        ctx.Response.StatusCode = status; ctx.Response.ContentType = "application/json";
        await ctx.Response.WriteAsync(JsonSerializer.Serialize(new { code, message, traceId = ctx.TraceIdentifier, retryable = false, details }, Json.Options));
    }

    public static IResult Err(int status, string code, string message, object? details = null) =>
        Results.Json(new { code, message, retryable = false, details }, Json.Options, statusCode: status);

    public static object Me(UserAccount u, SessionRecord? s = null) => new { id = u.Id, login = u.Login, displayName = u.DisplayName, role = u.Role, prefs = u.Prefs, about = u.About, lastAgentId = u.LastAgentId, csrf = s?.Csrf };

    /// <summary>
    /// 统一的鉴权闸门，挂在 /api/v1 组上（嵌套组继承该过滤器）。
    /// 中间件只负责「解析会话并把身份填进 Items」，放行/拒绝一律在这里判定 ——
    /// 这样鉴权口径只有一处，也就不可能再出现「路由认得、鉴权不认」的大小写错位。
    /// </summary>
    static async ValueTask<object?> AuthGate(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        var c = ctx.HttpContext;
        var path = (c.Request.Path.Value ?? "").ToLowerInvariant();

        // /api/v1/control 有自己独立的闸门（环回 IP + 一次性 token，见 MapControl），这里放行
        if (path.StartsWith("/api/v1/control", StringComparison.Ordinal)) return await next(ctx);

        // 开放路径（免登录）
        if (OpenPaths.Contains(path.TrimEnd('/'), StringComparer.OrdinalIgnoreCase)) return await next(ctx);

        // 其余接口一律要求已登录
        if (c.Items["u"] is not UserAccount u) return Err(401, "unauthorized", "未登录或会话已失效");

        // 管理端要求管理员身份
        if (path.StartsWith("/api/v1/admin", StringComparison.Ordinal) && !u.IsAdmin)
            return Err(403, "forbidden", "需要管理员权限");

        // 写操作：CSRF token + Origin 双校验（本机桌面管理端经 Loopback + X-YG-Control 强令牌认证，不走浏览器 Cookie，无需 CSRF）
        if ((HttpMethods.IsPost(c.Request.Method) || HttpMethods.IsPut(c.Request.Method) || HttpMethods.IsPatch(c.Request.Method) || HttpMethods.IsDelete(c.Request.Method))
            && c.Items["local_control"] is not true)
        {
            if (c.Items["s"] is not SessionRecord s || !FixedTimeEquals(c.Request.Headers["X-CSRF-Token"].ToString(), s.Csrf))
                return Err(403, "csrf", "CSRF 校验失败");
            if (c.Request.Headers.TryGetValue("Origin", out var o) && Uri.TryCreate(o.ToString(), UriKind.Absolute, out var ou) && !string.Equals(ou.Authority, c.Request.Host.Value, StringComparison.OrdinalIgnoreCase))
                return Err(403, "csrf", "跨站请求被拒绝");
        }
        return await next(ctx);
    }

    public static void Map(WebApplication app, ServerPaths paths)
    {
        var g = app.MapGroup("/api/v1");
        g.AddEndpointFilter(AuthGate);
        g.MapGet("/version", () => Results.Ok(new { app = VersionInfo.App }));
        g.MapGet("/healthz", () => Results.Ok(new { status = "ok", version = VersionInfo.App }));
        app.MapGet("/healthz", () => Results.Ok(new { status = "ok", version = VersionInfo.App }));
        MapAuth(g, paths);
        MapChat(g, paths);
        MapProjects(g, paths);
        MapResourceCatalog(g);
        MapConclusionReview(g);
        MapScreeningDiligence(g);
        MapWorkItems(g);
        MapAdmin(g, paths);
        MapStorage(g);
        MapControl(g, paths);
    }

    // ===================== 认证 / 账号 =====================
    static void MapAuth(RouteGroupBuilder g, ServerPaths paths)
    {
        g.MapGet("/setup/status", (HttpContext c) => Results.Ok(new { needsSetup = !c.Svc<SystemStore>().HasAdmin() }));
        g.MapPost("/setup", (HttpContext c, SetupBody b) =>
        {
            var sys = c.Svc<SystemStore>();
            if (sys.HasAdmin()) return Err(409, "already_setup", "管理员已初始化");
            var f = Path.Combine(paths.ConfigDir, "init-code.txt");
            if (!File.Exists(f) || string.IsNullOrEmpty(b.Code) || !FixedTimeEquals(File.ReadAllText(f).Trim(), b.Code.Trim())) return Err(403, "bad_code", "初始化码不正确");
            if (string.IsNullOrWhiteSpace(b.Login)) return Err(400, "bad_request", "登录名不能为空");
            if (PasswordHasher.Validate(b.Password ?? "") is { } pe) return Err(400, "weak_password", pe);
            var login = b.Login.Trim();
            // reset-admin 只停用管理员、不释放登录名。若此时用同名登录名重建，必须复用同一条记录，
            // 否则会出现两条同 login 的账号，而登录解析可能命中旧的已停用账号，导致新管理员永远登不上。
            var u = sys.UserByLogin(login);
            var reuse = u != null;
            u ??= new UserAccount { Login = login, QuotaBytes = sys.Settings().DefaultQuotaBytes };
            u.Login = login;
            u.DisplayName = string.IsNullOrWhiteSpace(b.DisplayName) ? login : b.DisplayName.Trim();
            u.Role = "admin"; u.Status = "active";
            u.PasswordHash = PasswordHasher.Hash(b.Password!);
            if (u.QuotaBytes <= 0) u.QuotaBytes = sys.Settings().DefaultQuotaBytes;
            if (reuse) u.SessionVersion++;   // 复用旧记录时使可能残留的会话失效
            // 清掉同名且已停用的历史残留（修复前 reset-admin + 同名重建会留下重复账号），
            // 只处理非 active 的记录，避免误删另一个可用的同名账号。
            foreach (var dup in sys.Users().Where(x => x.Id != u.Id
                     && x.Login.Equals(login, StringComparison.OrdinalIgnoreCase) && x.Status != "active"))
                sys.DeleteUser(dup.Id);
            sys.SaveUser(u); Bootstrapper.SeedWorkspaceTemplate(paths, c.Svc<UserStores>(), u.Id); File.Delete(f); sys.AdminAudit("setup", "admin.create", u.Login);
            return Results.Ok(new { ok = true });
        });
        g.MapPost("/auth/login", (HttpContext c, LoginBody b) =>
        {
            var sys = c.Svc<SystemStore>(); var lim = c.Svc<LoginLimiter>();
            var key = (b.Login ?? "").Trim().ToLowerInvariant();
            var ip = c.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            if (lim.Locked(key, ip)) return Err(429, "locked", "登录失败次数过多，请稍后再试");
            var u = sys.UserByLogin(b.Login ?? "");
            var pwd = b.Password ?? "";
            if (u == null || u.Status != "active" || !PasswordHasher.Verify(pwd, u.PasswordHash))
            {
                lim.Fail(key, ip);
                // 账号不存在时也跑一次同等成本的 PBKDF2，否则两条路径的耗时差可用来枚举用户名
                if (u == null) PasswordHasher.DummyVerify(pwd);
                return Err(401, "bad_credentials", "账号或密码错误");
            }
            lim.Ok(key);
            var (token, s) = c.Svc<AuthService>().CreateSession(u, c.Request.Headers.UserAgent.ToString());
            c.Response.Cookies.Append(AuthService.Cookie, token, new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Strict, Secure = c.Request.IsHttps, Expires = s.ExpiresAt, Path = "/" });
            return Results.Ok(Me(u, s));
        });
        g.MapPost("/auth/logout", (HttpContext c) => { c.Svc<AuthService>().Revoke(S(c).Id); c.Response.Cookies.Delete(AuthService.Cookie); return Results.Ok(new { ok = true }); });
        g.MapGet("/me", (HttpContext c) => Results.Ok(Me(U(c), S(c))));
        g.MapPut("/me/password", (HttpContext c, PasswordBody b) =>
        {
            var u = U(c); var sys = c.Svc<SystemStore>();
            if (!PasswordHasher.Verify(b.Old ?? "", u.PasswordHash)) return Err(403, "bad_credentials", "旧密码不正确");
            if (PasswordHasher.Validate(b.New ?? "") is { } pe) return Err(400, "weak_password", pe);
            u.PasswordHash = PasswordHasher.Hash(b.New!); u.SessionVersion++; sys.SaveUser(u);
            var (token, s) = c.Svc<AuthService>().CreateSession(u, c.Request.Headers.UserAgent.ToString());
            c.Response.Cookies.Append(AuthService.Cookie, token, new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Strict, Secure = c.Request.IsHttps, Expires = s.ExpiresAt, Path = "/" });
            return Results.Ok(Me(u, s));
        });
        g.MapGet("/me/preferences", (HttpContext c) => Results.Ok(new { prefs = U(c).Prefs, displayName = U(c).DisplayName, about = U(c).About }));
        g.MapPut("/me/preferences", (HttpContext c, PrefsBody b) =>
        {
            var u = U(c);
            if (b.Prefs != null) u.Prefs = new UserPrefs { Theme = Pick(b.Prefs.Theme, "system", "light", "dark"), FontSize = Pick(b.Prefs.FontSize, "md", "sm", "lg"), Density = Pick(b.Prefs.Density, "normal", "compact", "comfortable"), Lang = Pick(b.Prefs.Lang, "zh-CN", "en") };
            if (!string.IsNullOrWhiteSpace(b.DisplayName)) u.DisplayName = b.DisplayName.Trim();
            if (b.About != null) u.About = b.About.Length > 4000 ? b.About[..4000] : b.About;
            c.Svc<SystemStore>().SaveUser(u);
            return Results.Ok(Me(u, S(c)));
        });
        g.MapGet("/me/sessions", (HttpContext c) => Results.Ok(c.Svc<AuthService>().SessionsOf(U(c).Id).Select(s => new { id = s.Id, userAgent = s.UserAgent, createdAt = s.CreatedAt, lastSeen = s.LastSeen, current = s.Id == S(c).Id })));
        g.MapDelete("/me/sessions/{id}", (HttpContext c, string id) =>
        {
            var a = c.Svc<AuthService>(); var s = a.SessionsOf(U(c).Id).FirstOrDefault(x => x.Id == id);
            if (s == null) return Err(404, "not_found", "会话不存在");
            a.Revoke(id); return Results.Ok(new { ok = true });
        });

        // 死链文件（失效附件/运行目录）：扫描只报告，由归属用户确认「删除 / 保留」
        g.MapGet("/me/orphans", (HttpContext c) =>
        {
            var paths = c.Svc<ServerPaths>(); var users = c.Svc<UserStores>();
            var st = OrphanScan.Load(paths, U(c).Id);
            return Results.Ok(st.Items.Select(i => new { path = i.Path, kind = i.Kind, size = i.Size, foundAt = i.FoundAt }).ToList());
        });
        g.MapPost("/me/orphans/resolve", (HttpContext c, JsonObject body) =>
        {
            var paths = c.Svc<ServerPaths>(); var users = c.Svc<UserStores>();
            var rel = body["path"]?.ToString() ?? "";
            if (string.IsNullOrWhiteSpace(rel)) return Err(400, "bad_request", "path 不能为空");
            var action = body["action"]?.ToString() ?? "";
            if (action == "delete")
            {
                if (!OrphanScan.DeleteItem(paths, users, U(c).Id, rel)) return Err(404, "not_found", "目录不存在或不在你的文件区内");
                return Results.Ok(new { ok = true, deleted = true });
            }
            if (action == "keep") { OrphanScan.KeepItem(paths, U(c).Id, rel); return Results.Ok(new { ok = true, deleted = false }); }
            return Err(400, "bad_request", "action 只能是 delete / keep");
        });
    }

    static string Pick(string? v, string def, params string[] others) => v != null && (v == def || others.Contains(v)) ? v : def;

    // ===================== 控制接口（仅本机 + 令牌，供启动器使用） =====================
    static void MapControl(RouteGroupBuilder g, ServerPaths paths)
    {
        var ctl = g.MapGroup("/control");
        ctl.AddEndpointFilter(async (ctx, next) =>
        {
            var c = ctx.HttpContext;
            if (!System.Net.IPAddress.IsLoopback(c.Connection.RemoteIpAddress ?? System.Net.IPAddress.None) || Bootstrapper.ControlToken == null ||
                c.Request.Headers["X-YG-Control"] != Bootstrapper.ControlToken) return Err(403, "forbidden", "仅限本机控制");
            return await next(ctx);
        });
        ctl.MapGet("/status", (HttpContext c) => Results.Ok(new { version = VersionInfo.App, liveRuns = c.Svc<RunManager>().LiveRuns.Count, draining = c.Svc<RunManager>().Draining, queue = c.Svc<RunManager>().QueueSnapshot() }));
        ctl.MapGet("/queue", (HttpContext c) => Results.Ok(c.Svc<RunManager>().QueueSnapshot()));
        ctl.MapPut("/queue", (HttpContext c, QueueConfigBody b) =>
        {
            var sys = c.Svc<SystemStore>(); var s = sys.Settings();
            if (b.GlobalRuns != null) s.GlobalRuns = Math.Clamp(b.GlobalRuns.Value, 1, 128);
            if (b.PerUserRuns != null) s.PerUserRuns = Math.Clamp(b.PerUserRuns.Value, 1, 16);
            sys.SaveSettings(s); sys.AdminAudit("local-control", "queue.update", $"global={s.GlobalRuns},perUser={s.PerUserRuns}");
            return Results.Ok(c.Svc<RunManager>().QueueSnapshot());
        });
        ctl.MapPost("/drain", async (HttpContext c, int? seconds) => Results.Ok(new { interrupted = await c.Svc<RunManager>().DrainAsync(TimeSpan.FromSeconds(Math.Clamp(seconds ?? 60, 0, 1800))) }));
        ctl.MapPost("/resume-accepting", (HttpContext c) => { c.Svc<RunManager>().ResumeAccepting(); return Results.Ok(new { ok = true }); });
        ctl.MapPost("/backup", (HttpContext c) => Results.Ok(new { dir = c.Svc<BackupService>().Snapshot("manual") }));
        ctl.MapPost("/shutdown", (HttpContext c) =>
        {
            var life = c.Svc<IHostApplicationLifetime>();
            _ = Task.Run(async () => { await Task.Delay(250); life.StopApplication(); });
            return Results.Ok(new { ok = true });
        });
        ctl.MapPost("/reset-admin", (HttpContext c) =>
        {
            var sys = c.Svc<SystemStore>(); var code = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
            foreach (var u in sys.Users().Where(u => u.IsAdmin)) { u.Status = "disabled"; u.SessionVersion++; sys.SaveUser(u); }
            File.WriteAllText(Path.Combine(paths.ConfigDir, "init-code.txt"), code); sys.AdminAudit("local", "admin.reset", "all");
            return Results.Ok(new { code });
        });
    }
}

public sealed record QueueConfigBody(int? GlobalRuns, int? PerUserRuns);
public sealed record SetupBody(string? Code, string? Login, string? DisplayName, string? Password);
public sealed record LoginBody(string? Login, string? Password);
public sealed record PasswordBody(string? Old, string? New);
public sealed record PrefsBody(UserPrefs? Prefs, string? DisplayName, string? About);
