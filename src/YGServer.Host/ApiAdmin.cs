using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using YGServer.Infrastructure;
using YGServer.Kernel;
using YGServer.Projects;

namespace YGServer.Host;

public static partial class Api
{
    static object ModelDto(ModelConfig m) => new
    {
        id = m.Id, name = m.Name, protocol = m.Protocol, baseUrl = m.BaseUrl, model = m.Model, apiKeyMask = SafeMask(m.ApiKey), hasKey = !string.IsNullOrEmpty(m.ApiKey),
        contextWindow = m.ContextWindow, maxOutput = m.MaxOutput, supportsTools = m.SupportsTools, supportsVision = m.SupportsVision, supportsReasoning = m.SupportsReasoning,
        concurrency = m.Concurrency, timeoutSec = m.TimeoutSec, fallbackModelId = m.FallbackModelId, enabled = m.Enabled, isDefault = m.IsDefault, extraHeaders = m.ExtraHeaders, extraBody = m.ExtraBody, updatedAt = m.UpdatedAt,
    };

    static string SafeMask(string stored) { try { return SecretProtector.Mask(SecretProtector.Unprotect(stored)); } catch { return "****"; } }

    /// <summary>
    /// 该主机是否属于「绝不可能是模型服务端」的地址段：链路本地（169.254.0.0/16，含云元数据 169.254.169.254）
    /// 与 0.0.0.0。
    /// 注意：**不能**一刀切禁掉 loopback / 内网段 —— 本产品的模型端点允许部署在内网或本机
    /// （例如 http://127.0.0.1:xxxx/v1），一刀切会把合法配置也挡掉。
    /// </summary>
    static bool IsBlockedHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return true;
        if (!System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var ip)) return false;   // 域名不解析（避免 DNS 副作用）
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal) return true;
            if (ip.IsIPv4MappedToIPv6) return IsBlockedHost(ip.MapToIPv4().ToString());
            return false;
        }
        var v = ip.MapToIPv4().GetAddressBytes();
        if (v[0] == 169 && v[1] == 254) return true;      // 169.254/16 链路本地（含云元数据）
        if (v[0] == 0) return true;                        // 0/8
        return false;
    }

    /// <summary>两个 URL 是否同源（scheme + host + port 完全一致）。</summary>
    static bool SameOrigin(Uri a, string? other)
    {
        if (string.IsNullOrWhiteSpace(other)) return false;
        if (!Uri.TryCreate(other, UriKind.Absolute, out var b)) return false;
        return string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase)
            && a.Port == b.Port;
    }

    static string? ValidateModel(ModelConfig m)
    {
        if (string.IsNullOrWhiteSpace(m.Name)) return "名称不能为空";
        if (m.Protocol is not ("openai" or "opencode" or "opencodego")) return "本版本只支持 openai / opencode / opencodego 协议（Anthropic 尚未实现）";
        if (!Uri.TryCreate(m.BaseUrl, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) return "Base URL 必须是 http/https 地址";
        if (string.IsNullOrWhiteSpace(m.Model)) return "模型 ID 不能为空";
        m.ContextWindow = Math.Clamp(m.ContextWindow, 4000, 4_000_000); m.MaxOutput = Math.Clamp(m.MaxOutput, 256, 200_000);
        m.Concurrency = Math.Clamp(m.Concurrency, 1, 64); m.TimeoutSec = Math.Clamp(m.TimeoutSec, 10, 3600);
        return null;
    }

    static object AgentDto(AgentDefinition a) => a;

    static string? ValidateAgent(AgentDefinition a, ModelCatalog models, bool publishing, IReadOnlyList<SoulDoc>? souls = null)
    {
        if (string.IsNullOrWhiteSpace(a.Name)) return "名称不能为空";
        if (a.Kind != "llm") return "本版本只支持 llm 类型的 Agent（外部 Agent 尚未实现）";
        if (a.Status is not ("draft" or "published" or "disabled")) return "状态无效";
        if (a.Visibility is not ("all" or "users" or "hidden")) return "可见范围无效";
        if (a.MaxToolIterations is < 1 or > 200) return "最大迭代数应在 1–200";
        // 性格同轴互斥：同一轴绑定两条会让 Agent 自相矛盾，保存期直接挡住
        if (souls != null && AgentCatalog.ValidateSouls(a, souls) is { } sc) return sc;
        if (publishing)
        {
            if (models.Default() == null && a.DefaultModelId == null && a.ModelIds.Count == 0) return "发布前需要为 Agent 绑定模型，或先配置一个默认模型";
            foreach (var id in a.ModelIds.Append(a.DefaultModelId ?? Guid.Empty).Where(i => i != Guid.Empty)) if (models.Raw(id) == null) return $"绑定的模型 {id} 不存在";
            if (a.BindingMode == ModelBindingMode.UserSelectable && a.ModelIds.Count == 0) return "“用户可选”模式需要至少一个候选模型";
        }
        return null;
    }

    static void MapAdmin(RouteGroupBuilder g, ServerPaths paths)
    {
        var a = g.MapGroup("/admin");
        // 管理端的独立兜底闸门：即使上层鉴权闸门被改坏，这里仍然要求「已登录 + 是管理员」。
        // 组过滤器会被嵌套组继承，因此这段对 /admin/** 的全部端点生效。
        a.AddEndpointFilter(async (ctx, next) =>
        {
            var c = ctx.HttpContext;
            if (c.Items["u"] is not UserAccount u) return Err(401, "unauthorized", "未登录或会话已失效");
            if (!u.IsAdmin) return Err(403, "forbidden", "需要管理员权限");
            return await next(ctx);
        });
        MapResourceAdmin(a);

        // ---- 模型 ----
        a.MapGet("/models", (HttpContext c) => Results.Ok(c.Svc<ModelCatalog>().All().Select(ModelDto)));
        a.MapPost("/models", (HttpContext c, ModelBody b) =>
        {
            var m = b.Model; m.Id = Guid.NewGuid(); if (ValidateModel(m) is { } e) return Err(400, "bad_request", e);
            c.Svc<ModelCatalog>().Save(m, b.ApiKey ?? ""); c.Svc<SystemStore>().AdminAudit(U(c).Login, "model.create", m.Name);
            return Results.Ok(ModelDto(c.Svc<ModelCatalog>().Raw(m.Id)!));
        });
        a.MapPut("/models/{id:guid}", (HttpContext c, Guid id, ModelBody b) =>
        {
            var cat = c.Svc<ModelCatalog>(); if (cat.Raw(id) == null) return Err(404, "not_found", "模型不存在");
            var m = b.Model; m.Id = id; if (ValidateModel(m) is { } e) return Err(400, "bad_request", e);
            // 停用模型前先确认没有已发布 Agent 会因此失去全部可用模型（否则该 Agent 会直接不可运行）。
            if (!m.Enabled)
            {
                var blockers = c.Svc<AgentCatalog>().All()
                    .Where(x => x.Status == "published" && (x.DefaultModelId == id || x.ModelIds.Contains(id)))
                    .Where(x => x.ModelIds.Count(y => y != id) + (x.DefaultModelId != null && x.DefaultModelId != id ? 1 : 0) == 0)
                    .Select(x => x.Name).ToList();
                if (blockers.Count > 0)
                    return Err(409, "in_use", "模型仍被已发布 Agent 引用，停用后这些 Agent 将无可用模型：" + string.Join("、", blockers), new { agents = blockers });
            }
            cat.Save(m, string.IsNullOrEmpty(b.ApiKey) ? null : b.ApiKey); c.Svc<SystemStore>().AdminAudit(U(c).Login, "model.update", m.Name);
            return Results.Ok(ModelDto(cat.Raw(id)!));
        });
        a.MapDelete("/models/{id:guid}", (HttpContext c, Guid id) =>
        {
            var cat = c.Svc<ModelCatalog>(); var m = cat.Raw(id); if (m == null) return Err(404, "not_found", "模型不存在");
            var refs = c.Svc<AgentCatalog>().All().Where(x => x.DefaultModelId == id || x.ModelIds.Contains(id)).Select(x => x.Name).ToList();
            if (refs.Count > 0) return Err(409, "in_use", "模型被以下 Agent 引用，只能停用不能删除：" + string.Join("、", refs), new { agents = refs });
            cat.Delete(id); c.Svc<SystemStore>().AdminAudit(U(c).Login, "model.delete", m.Name); return Results.Ok(new { ok = true });
        });
        a.MapPost("/models/{id:guid}/test", async (HttpContext c, Guid id) =>
        {
            var m = c.Svc<ModelCatalog>().Get(id); if (m == null) return Err(404, "not_found", "模型不存在");
            var r = await OpenAiGateway.TestAsync(m, c.RequestAborted);
            return Results.Ok(new { ok = r.All(x => x.ok), items = r.Select(x => new { item = x.item, ok = x.ok, detail = x.detail }) });
        });
        a.MapPost("/models/fetch-list", async (HttpContext c, FetchListBody b) =>
        {
            var key = b.ApiKey ?? ""; var url = b.BaseUrl ?? "";
            ModelConfig? stored = null;
            if (b.ModelId is Guid id && c.Svc<ModelCatalog>().Get(id) is { } m) stored = m;
            if (string.IsNullOrEmpty(url) && stored != null) url = stored.BaseUrl;
            // 出网限制：只允许 http/https 的绝对地址（模型端点本来就允许内网与 http），
            // 但链路本地（含云元数据）与 0/8 一律拒绝。
            if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return Err(400, "bad_request", "Base URL 无效");
            if (u.Scheme is not ("http" or "https")) return Err(400, "bad_request", "Base URL 必须是 http/https 地址");
            if (IsBlockedHost(u.Host)) return Err(403, "forbidden", "禁止访问链路本地或保留地址");
            // 密钥只允许发往它自己的主机：拿模型 A 的 Key 去请求另一个域名等于把密钥送出去
            if (string.IsNullOrEmpty(key) && stored != null) key = stored.ApiKey;
            if (!string.IsNullOrEmpty(key) && stored != null && !SameOrigin(u, stored.BaseUrl)) key = "";
            try { return Results.Ok(await OpenAiGateway.ListModelsAsync(u.ToString(), key, b.Protocol ?? stored?.Protocol, c.RequestAborted)); }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return Err(502, "upstream", "获取模型列表失败（上游返回异常）"); }
        });

        // ---- Agent ----
        a.MapGet("/agents", (HttpContext c) => Results.Ok(c.Svc<AgentCatalog>().All().OrderByDescending(x => x.IsMain).ThenBy(x => x.Name)));
        a.MapGet("/agents/{id:guid}", (HttpContext c, Guid id) => c.Svc<AgentCatalog>().Get(id) is { } x ? Results.Ok(x) : Err(404, "not_found", "Agent 不存在"));
        a.MapGet("/agents/meta", (HttpContext c) => Results.Ok(new
        {
            tools = c.Svc<ToolFactory>().Catalog.OrderBy(t => t.Name).Select(t => new { name = t.Name, description = t.Description, category = t.Category }),
            coreTools = OnDemandPolicy.CoreTools,
            alwaysDirect = OnDemandPolicy.AlwaysDirect,
            skills = c.Svc<IPromptResources>().AllSkills.Select(s => new { id = s.Id, name = s.Name, summary = s.Summary, category = s.Category, io = s.Io }),
            standards = c.Svc<IPromptResources>().AllStandards.Select(s => new { id = s.Id, name = s.Name, summary = s.Summary, prefix = s.Prefix, applies = s.Applies }),
            souls = c.Svc<IPromptResources>().Souls.Select(s => new { id = s.Id, name = s.Name, axis = s.Axis, summary = s.Summary, content = s.Content, source = s.Source }),
            combinations = c.Svc<IPromptResources>().Combinations.Select(x => new { code = x.Code, name = x.Name, scene = x.Scene, triggers = x.Triggers, methods = x.Methods, standards = x.Standards }),
            sublibraries = c.Svc<IPromptResources>().SubLibraries.Select(x => new { prefix = x.Prefix, name = x.Name, query = x.Query }),
            users = c.Svc<SystemStore>().Users().Select(u => new { id = u.Id, login = u.Login, name = u.DisplayName }),
        }));
        a.MapPost("/agents", (HttpContext c, AgentDefinition body) =>
        {
            body.Id = Guid.NewGuid(); body.IsTemporary = false; body.PresetKey = null; body.Version = 0;
            if (body.Status == "published") { if (ValidateAgent(body, c.Svc<ModelCatalog>(), true, c.Svc<IPromptResources>().Souls) is { } e1) return Err(400, "bad_request", e1); }
            else if (ValidateAgent(body, c.Svc<ModelCatalog>(), false, c.Svc<IPromptResources>().Souls) is { } e2) return Err(400, "bad_request", e2);
            var saved = c.Svc<AgentCatalog>().Save(body, U(c).Login); c.Svc<SystemStore>().AdminAudit(U(c).Login, "agent.create", saved.Name); return Results.Ok(saved);
        });
        a.MapPut("/agents/{id:guid}", (HttpContext c, Guid id, AgentDefinition body) =>
        {
            var cat = c.Svc<AgentCatalog>(); var old = cat.Get(id); if (old == null || old.IsTemporary) return Err(404, "not_found", "Agent 不存在");
            body.Id = id; body.IsTemporary = false; body.PresetKey = old.PresetKey;
            if (ValidateAgent(body, c.Svc<ModelCatalog>(), body.Status == "published", c.Svc<IPromptResources>().Souls) is { } e) return Err(400, "bad_request", e);
            var saved = cat.Save(body, U(c).Login); c.Svc<SystemStore>().AdminAudit(U(c).Login, "agent.update", saved.Name, $"v{saved.Version}"); return Results.Ok(saved);
        });
        a.MapPost("/agents/{id:guid}/publish", (HttpContext c, Guid id) =>
        {
            var cat = c.Svc<AgentCatalog>(); var x = cat.Get(id); if (x == null) return Err(404, "not_found", "Agent 不存在");
            x.Status = "published"; if (ValidateAgent(x, c.Svc<ModelCatalog>(), true, c.Svc<IPromptResources>().Souls) is { } e) return Err(400, "bad_request", e);
            cat.Save(x, U(c).Login); c.Svc<SystemStore>().AdminAudit(U(c).Login, "agent.publish", x.Name); return Results.Ok(x);
        });
        a.MapPost("/agents/{id:guid}/disable", (HttpContext c, Guid id) =>
        {
            var cat = c.Svc<AgentCatalog>(); var x = cat.Get(id); if (x == null) return Err(404, "not_found", "Agent 不存在");
            x.Status = "disabled"; cat.Save(x, U(c).Login); c.Svc<SystemStore>().AdminAudit(U(c).Login, "agent.disable", x.Name); return Results.Ok(x);
        });
        a.MapDelete("/agents/{id:guid}", (HttpContext c, Guid id) =>
        {
            var cat = c.Svc<AgentCatalog>(); var x = cat.Get(id); if (x == null) return Err(404, "not_found", "Agent 不存在");
            if (c.Svc<RunManager>().LiveRuns.Count > 0 && c.Svc<SystemStore>().Docs.List<RunRecord>(SystemStore.CRun, limit: 100000).Any(r => r.AgentId == id && r.Status is "queued" or "running")) return Err(409, "in_use", "该 Agent 有运行中的任务");
            cat.Delete(id); c.Svc<SystemStore>().AdminAudit(U(c).Login, "agent.delete", x.Name); return Results.Ok(new { ok = true });
        });
        a.MapPost("/agents/{id:guid}/reset-to-preset", (HttpContext c, Guid id) =>
        {
            var cat = c.Svc<AgentCatalog>(); var x = cat.Get(id); if (x == null || x.PresetKey == null) return Err(404, "not_found", "该 Agent 不是预置 Agent");
            var p = cat.PresetFromFile(paths.Resources, x.PresetKey); if (p == null) return Err(404, "not_found", "预置文件不存在");
            p.Id = id; p.Status = x.Status; cat.Save(p, U(c).Login); c.Svc<SystemStore>().AdminAudit(U(c).Login, "agent.reset", p.Name); return Results.Ok(p);
        });
        a.MapGet("/agents/temp-candidates", (HttpContext c) =>
        {
            var temps = c.Svc<AgentCatalog>().All(true).Where(x => x.IsTemporary).ToList();
            return Results.Ok(temps.GroupBy(t => t.Name).Select(gp => new { name = gp.Key, count = gp.Count(), latest = gp.OrderByDescending(x => x.UpdatedAt).First() }).OrderByDescending(x => x.count));
        });
        a.MapPost("/agents/{id:guid}/promote", (HttpContext c, Guid id) =>
        {
            var cat = c.Svc<AgentCatalog>(); var t = cat.Get(id); if (t == null || !t.IsTemporary) return Err(404, "not_found", "临时子 Agent 不存在");
            var n = Json.Deserialize<AgentDefinition>(Json.Serialize(t))!; n.Id = Guid.NewGuid(); n.IsTemporary = false; n.Status = "draft"; n.Visibility = "hidden"; n.CreatedByRunId = null;
            if (cat.All().Any(x => x.Name == n.Name)) n.Name += " (晋升)";
            cat.Save(n, U(c).Login); c.Svc<SystemStore>().AdminAudit(U(c).Login, "agent.promote", n.Name); return Results.Ok(n);
        });

        // ---- 账号 ----
        a.MapGet("/users", (HttpContext c) => Results.Ok(c.Svc<SystemStore>().Users().OrderBy(u => u.Login).Select(u => UserDto(c, u))));
        a.MapPost("/users", (HttpContext c, NewUserBody b) =>
        {
            var sys = c.Svc<SystemStore>();
            if (string.IsNullOrWhiteSpace(b.Login)) return Err(400, "bad_request", "登录名不能为空");
            if (sys.UserByLogin(b.Login!) != null) return Err(409, "conflict", "登录名已存在");
            var pwd = string.IsNullOrEmpty(b.Password) ? GenPassword() : b.Password!; var generated = string.IsNullOrEmpty(b.Password);
            if (!generated && PasswordHasher.Validate(pwd) is { } pe) return Err(400, "weak_password", pe);
            var u = new UserAccount { Uid = sys.GenerateUid(), Login = b.Login!.Trim(), DisplayName = string.IsNullOrWhiteSpace(b.DisplayName) ? b.Login.Trim() : b.DisplayName.Trim(), Role = b.Role == "admin" ? "admin" : "user", PasswordHash = PasswordHasher.Hash(pwd), QuotaBytes = b.QuotaBytes ?? 0 };
            sys.SaveUser(u); c.Svc<UserStores>().Docs(u.Id); Bootstrapper.SeedWorkspaceTemplate(paths, c.Svc<UserStores>(), u.Id); sys.AdminAudit(U(c).Login, "user.create", u.Login);
            return Results.Ok(new { user = UserDto(c, u), generatedPassword = generated ? pwd : null });
        });
        a.MapPut("/users/{id}", (HttpContext c, string id, UserPatch b) =>
        {
            var sys = c.Svc<SystemStore>(); var u = sys.User(id); if (u == null) return Err(404, "not_found", "用户不存在");
            if (!string.IsNullOrWhiteSpace(b.Login))
            {
                var nl = b.Login.Trim();
                if (sys.UserByLogin(nl) is { } other && other.Id != u.Id) return Err(409, "conflict", "登录名已存在");
                u.Login = nl;
            }
            if (!string.IsNullOrWhiteSpace(b.DisplayName)) u.DisplayName = b.DisplayName.Trim();
            if (b.Role is "admin" or "user")
            {
                if (u.Role == "admin" && b.Role == "user" && sys.Users().Count(x => x.IsAdmin && x.Status == "active") <= 1) return Err(409, "last_admin", "不能降级最后一个管理员");
                u.Role = b.Role;
            }
            if (b.QuotaBytes != null) u.QuotaBytes = Math.Max(0, b.QuotaBytes.Value);
            sys.SaveUser(u); sys.AdminAudit(U(c).Login, "user.update", u.Login); return Results.Ok(UserDto(c, u));
        });
        a.MapPost("/users/{id}/disable", (HttpContext c, string id) =>
        {
            var sys = c.Svc<SystemStore>(); var u = sys.User(id); if (u == null) return Err(404, "not_found", "用户不存在");
            if (u.IsAdmin && sys.Users().Count(x => x.IsAdmin && x.Status == "active") <= 1) return Err(409, "last_admin", "不能停用最后一个管理员");
            u.Status = "disabled"; u.SessionVersion++; sys.SaveUser(u); c.Svc<AuthService>().RevokeAll(u.Id);
            var cancelled = c.Svc<RunManager>().CancelUser(u.Id); sys.AdminAudit(U(c).Login, "user.disable", u.Login, $"取消运行 {cancelled}");
            return Results.Ok(new { ok = true, cancelledRuns = cancelled });
        });
        a.MapPost("/users/{id}/enable", (HttpContext c, string id) => { var sys = c.Svc<SystemStore>(); var u = sys.User(id); if (u == null) return Err(404, "not_found", "用户不存在"); u.Status = "active"; sys.SaveUser(u); sys.AdminAudit(U(c).Login, "user.enable", u.Login); return Results.Ok(UserDto(c, u)); });
        a.MapPost("/users/{id}/reset-password", (HttpContext c, string id, JsonObject? body) =>
        {
            var sys = c.Svc<SystemStore>(); var u = sys.User(id); if (u == null) return Err(404, "not_found", "用户不存在");
            var given = body == null ? "" : ToolArgs.Str(body, "password"); var pwd = given.Length > 0 ? given : GenPassword();
            if (given.Length > 0 && PasswordHasher.Validate(pwd) is { } pe) return Err(400, "weak_password", pe);
            u.PasswordHash = PasswordHasher.Hash(pwd); u.SessionVersion++; sys.SaveUser(u); c.Svc<AuthService>().RevokeAll(u.Id); sys.AdminAudit(U(c).Login, "user.reset_password", u.Login);
            return Results.Ok(new { generatedPassword = given.Length > 0 ? null : pwd });
        });
        a.MapPost("/users/{id}/logout", (HttpContext c, string id) => { var sys = c.Svc<SystemStore>(); var u = sys.User(id); if (u == null) return Err(404, "not_found", "用户不存在"); u.SessionVersion++; sys.SaveUser(u); c.Svc<AuthService>().RevokeAll(u.Id); return Results.Ok(new { ok = true }); });
        a.MapDelete("/users/{id}", (HttpContext c, string id) =>
        {
            var sys = c.Svc<SystemStore>(); var u = sys.User(id); if (u == null) return Err(404, "not_found", "用户不存在");
            if (u.Id == U(c).Id) return Err(409, "self_delete", "不能删除当前登录的账号");
            if (u.IsAdmin && sys.Users().Count(x => x.IsAdmin && x.Status == "active") <= 1) return Err(409, "last_admin", "不能删除最后一个管理员");
            c.Svc<AuthService>().RevokeAll(u.Id);
            var cancelled = c.Svc<RunManager>().CancelUser(u.Id);
            // 团队名册清理（共享项目未开启时循环为空）
            var sp = c.Svc<SharedProjectAdmin>(); var rosters = 0;
            foreach (var t in sp.ListTeams()) if (sp.RemoveRoster(t.Id, u.Id)) rosters++;
            var dataDir = c.Svc<UserStores>().UserRoot(u.Id);
            sys.DeleteUser(u.Id);
            // 数据目录（user.db 与工作区文件）留盘不删，便于误删找回；uid 不回收复用
            sys.AdminAudit(U(c).Login, "user.delete", u.Login, $"取消运行 {cancelled}；移出名册 {rosters} 个团队；数据目录留盘：{dataDir}");
            return Results.Ok(new { ok = true, cancelledRuns = cancelled, rostersRemoved = rosters, dataDirKept = dataDir });
        });

        // ---- 系统参数 ----
        a.MapGet("/settings", (HttpContext c) => Results.Ok(SettingsDto(c.Svc<SystemStore>().Settings())));
        a.MapPut("/settings", (HttpContext c, SettingsBody b) =>
        {
            var sys = c.Svc<SystemStore>(); var cur = sys.Settings(); var s = b.Settings;
            s.MaxIterations = Math.Clamp(s.MaxIterations, 1, 200); s.ContextInputLimit = Math.Clamp(s.ContextInputLimit, 4000, 2_000_000); s.IdleTimeoutSec = Math.Clamp(s.IdleTimeoutSec, 10, 3600);
            s.LoopThreshold = Math.Clamp(s.LoopThreshold, 0, 20); s.ResearchBudget = Math.Clamp(s.ResearchBudget, 0, 500); s.MaxDelegationDepth = Math.Clamp(s.MaxDelegationDepth, 0, 5);
            s.MaxParallelSubTasks = Math.Clamp(s.MaxParallelSubTasks, 1, 16); s.SubAgentTimeoutMinutes = Math.Clamp(s.SubAgentTimeoutMinutes, 1, 120);
            s.PerUserRuns = Math.Clamp(s.PerUserRuns, 1, 16); s.GlobalRuns = Math.Clamp(s.GlobalRuns, 1, 128);
            s.MaxFileBytes = Math.Clamp(s.MaxFileBytes, 1024 * 1024, 2L * 1024 * 1024 * 1024); s.DefaultQuotaBytes = Math.Max(100L * 1024 * 1024, s.DefaultQuotaBytes);
            var prov = (b.Search?.Provider ?? "none").ToLowerInvariant().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(p => p is "none" or "free" or "tavily" or "serpapi" or "searxng").ToList();
            var provider = prov.Count == 0 ? "none" : string.Join(",", prov.Distinct());
            var baseUrl = b.Search?.BaseUrl ?? cur.Search.BaseUrl;
            var urlErr = SearchEngine.ValidateBaseUrl(baseUrl);
            if (urlErr != null) return Err(400, "bad_request", urlErr);
            s.Search = new SearchSettings
            {
                Provider = provider, BaseUrl = baseUrl,
                ApiKeys = b.Search?.ApiKeys != null ? b.Search.ApiKeys.Where(k => k.Length > 0).Select(SecretProtector.Protect).ToList() : cur.Search.ApiKeys,
                SearchDepth = b.Search?.SearchDepth is "advanced" ? "advanced" : "basic",
                IncludeAnswer = b.Search?.IncludeAnswer ?? cur.Search.IncludeAnswer,
                IncludeRawContent = b.Search?.IncludeRawContent ?? cur.Search.IncludeRawContent,
                MaxResults = Math.Clamp(b.Search?.MaxResults ?? cur.Search.MaxResults, 1, 20),
                KeyCycleLimit = Math.Clamp(b.Search?.KeyCycleLimit ?? cur.Search.KeyCycleLimit, 1, 100000),
                ResearchLibrary = b.Search?.ResearchLibrary ?? cur.Search.ResearchLibrary,
            };
            sys.SaveSettings(s); sys.AdminAudit(U(c).Login, "settings.update", "system");
            return Results.Ok(SettingsDto(s));
        });

        // ---- 运行监控（仅元数据） ----
        a.MapGet("/runs", (HttpContext c, string? status) =>
        {
            var users = c.Svc<SystemStore>().Users().ToDictionary(u => u.Id, u => u.Login); var agents = c.Svc<AgentCatalog>().All(true).ToDictionary(x => x.Id, x => x.Name); var runs = c.Svc<RunManager>();
            return Results.Ok(c.Svc<SystemStore>().Docs.List<RunRecord>(SystemStore.CRun, key2: status, limit: 300, descending: true).Select(r => new
            { r.Id, user = users.GetValueOrDefault(r.UserId, "?"), agent = agents.GetValueOrDefault(r.AgentId, "?"), r.AgentVersion, r.Status, queuePosition = r.Status == "queued" && Guid.TryParse(r.Id, out var qg) ? runs.QueuePosition(qg) : null, r.StartedAt, r.EndedAt, r.InputTokens, r.OutputTokens, r.ErrorClass, r.AcceptanceStatus, r.CompletionLevel, r.AcceptanceIssues, live = Guid.TryParse(r.Id, out var g2) && runs.Live(g2) != null }));
        });
        a.MapPost("/runs/{id:guid}/cancel", (HttpContext c, Guid id) => { var ok = c.Svc<RunManager>().Cancel("", id, true); c.Svc<SystemStore>().AdminAudit(U(c).Login, "run.cancel", id.ToString()); return Results.Json(new { accepted = ok }, Json.Options, statusCode: 202); });

        a.MapGet("/usage", (HttpContext c) =>
        {
            var rows = c.Svc<SystemStore>().Docs.List<UsageRecord>(SystemStore.CUsage, limit: 20000, descending: true);
            var models = c.Svc<ModelCatalog>().All().ToDictionary(m => m.Id, m => m.Name); var users = c.Svc<SystemStore>().Users().ToDictionary(u => u.Id, u => u.Login);
            return Results.Ok(new
            {
                byModel = rows.GroupBy(r => r.ModelId).Select(x => new { model = x.Key is Guid k ? models.GetValueOrDefault(k, k.ToString()) : "?", input = x.Sum(r => r.Input), output = x.Sum(r => r.Output), runs = x.Sum(r => r.Runs) }),
                byUser = rows.GroupBy(r => r.UserId).Select(x => new { user = users.GetValueOrDefault(x.Key, "?"), input = x.Sum(r => r.Input), output = x.Sum(r => r.Output), runs = x.Sum(r => r.Runs) }),
                daily = rows.GroupBy(r => r.Date).Select(x => new { date = x.Key, input = x.Sum(r => r.Input), output = x.Sum(r => r.Output), runs = x.Sum(r => r.Runs) }).OrderByDescending(x => x.date).Take(30),
            });
        });

        a.MapGet("/audit", (HttpContext c) => Results.Ok(c.Svc<SystemStore>().Docs.List<AdminAuditRecord>(SystemStore.CAudit, limit: 300, descending: true)));

        a.MapGet("/system", (HttpContext c) =>
        {
            var proc = Process.GetCurrentProcess(); var sys = c.Svc<SystemStore>(); var drive = new DriveInfo(Path.GetPathRoot(paths.Data)!);
            var ocrDir = Path.Combine(paths.Addons, "ocr-rapidocr");
            var ocrReady = File.Exists(Path.Combine(ocrDir, "rapidocr_worker.py")) && Directory.Exists(Path.Combine(ocrDir, "python"));
            return Results.Ok(new
            {
                version = VersionInfo.Describe(paths), uptimeSeconds = (long)(DateTimeOffset.UtcNow - VersionInfo.StartedAt).TotalSeconds, memoryMb = proc.WorkingSet64 / 1024 / 1024,
                cpuSeconds = proc.TotalProcessorTime.TotalSeconds, diskFreeGb = drive.AvailableFreeSpace / 1024 / 1024 / 1024, diskTotalGb = drive.TotalSize / 1024 / 1024 / 1024,
                liveRuns = c.Svc<RunManager>().LiveRuns.Count, draining = c.Svc<RunManager>().Draining,
                runningRuns = c.Svc<RunManager>().RunningCount, queuedRuns = c.Svc<RunManager>().QueuedCount,
                globalRunLimit = c.Svc<RunManager>().GlobalRunLimit, perUserRunLimit = sys.Settings().PerUserRuns,
                users = sys.Users().Count, agents = c.Svc<AgentCatalog>().All().Count, models = c.Svc<ModelCatalog>().All().Count,
                addons = new { renderer = DocTools.FindRenderer(paths.Addons) != null, rendererSource = PdfRenderer.DescribeSource(paths.Addons), ocr = ocrReady },
                deploymentRoot = paths.Root, configFile = paths.BootstrapConfig, defaultDataDir = DeploymentLayout.DefaultDataDirectory(paths.Root),
                dataDir = paths.Data, logsDir = paths.Logs, backupDir = paths.Backup, os = Environment.OSVersion.ToString(),
                backups = Directory.Exists(paths.Backup) ? Directory.GetDirectories(paths.Backup).Select(Path.GetFileName).OrderByDescending(x => x).Take(10) : Enumerable.Empty<string?>(),
            });
        });
        a.MapPost("/backup", (HttpContext c) => { var dir = c.Svc<BackupService>().Snapshot("manual"); c.Svc<SystemStore>().AdminAudit(U(c).Login, "backup", dir); return Results.Ok(new { dir }); });
    }

    static object UserDto(HttpContext c, UserAccount u) => new { u.Id, u.Uid, u.Login, u.DisplayName, u.Role, u.Status, u.QuotaBytes, u.CreatedAt, usedBytes = new[] { "files", "materials", "attachments" }.Sum(d => DirSize(Path.Combine(c.Svc<UserStores>().UserRoot(u.Id), d))) };

    static object SettingsDto(SystemSettings s)
    {
        var copy = Json.Deserialize<SystemSettings>(Json.Serialize(s))!;
        copy.Search = new SearchSettings { Provider = s.Search.Provider, BaseUrl = s.Search.BaseUrl };
        return new
        {
            settings = copy,
            search = new
            {
                provider = s.Search.Provider, baseUrl = s.Search.BaseUrl, keyCount = s.Search.ApiKeys.Count, keyMasks = s.Search.ApiKeys.Select(SafeMask),
                searchDepth = s.Search.SearchDepth, includeAnswer = s.Search.IncludeAnswer, includeRawContent = s.Search.IncludeRawContent,
                maxResults = s.Search.MaxResults, keyCycleLimit = s.Search.KeyCycleLimit, researchLibrary = s.Search.ResearchLibrary,
            }
        };
    }

    static string GenPassword()
    {
        const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
        var b = System.Security.Cryptography.RandomNumberGenerator.GetBytes(14);
        return new string(b.Select(x => chars[x % chars.Length]).ToArray()) + "7a";
    }
}

public sealed record ModelBody(ModelConfig Model, string? ApiKey);
public sealed record FetchListBody(string? BaseUrl, string? ApiKey, Guid? ModelId, string? Protocol);
public sealed record NewUserBody(string? Login, string? DisplayName, string? Role, string? Password, long? QuotaBytes);
public sealed record UserPatch(string? Login, string? DisplayName, string? Role, long? QuotaBytes);
public sealed class SearchBody { public string? Provider { get; set; } public string? BaseUrl { get; set; } public List<string>? ApiKeys { get; set; } public string? SearchDepth { get; set; } public bool? IncludeAnswer { get; set; } public bool? IncludeRawContent { get; set; } public int? MaxResults { get; set; } public int? KeyCycleLimit { get; set; } public bool? ResearchLibrary { get; set; } }
public sealed record SettingsBody(SystemSettings Settings, SearchBody? Search);
