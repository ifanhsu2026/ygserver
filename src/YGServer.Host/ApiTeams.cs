using System.Text.Json.Nodes;
using YGServer.Projects;

namespace YGServer.Host;

/// <summary>
/// 团队协作（共享项目）的接口层。
///
/// 三层口径（与产品方案 §5.2 / §5.3 一致）：
/// - **不可见 → 404**：项目/对象对当前用户不可见时不透露它是否存在；可见但角色不够 → 403。
/// - **访问控制只认 ProjectMember**：团队名册只是「可被选」的候选池，不构成访问权。
/// - **团队长 ≠ 系统管理员**：团队长资格来自名册里的 lead/owner 角色，与全局管理员无关；
///   系统管理员若以普通成员身份被加入项目，就用项目里给的角色。
/// </summary>
public static partial class Api
{
    /// <summary>
    /// 共享项目的总闸门。开关关闭时一律 403 feature_disabled。
    /// 按产品方案 §6 的上线顺序，功能默认关闭（先在关闭状态下验证兼容性，再灰度开启），
    /// 所以「功能没开」和「这个人没权限」必须区分成两种 403：前者是配置问题，后者是人的问题。
    /// </summary>
    static IResult? RequireSharedProjects(HttpContext c)
    {
        if (c.Svc<SystemStore>().Settings().SharedProjectsEnabled) return null;
        return Err(403, "feature_disabled", "共享项目功能未启用");
    }

    /// <summary>管理端口径：团队名册只由系统管理员维护（与 ApiAdmin 的闸门同口径）。</summary>
    static IResult? RequireAdmin(HttpContext c)
    {
        if (c.Items["u"] is UserAccount u && u.IsAdmin) return null;
        return Err(403, "forbidden", "需要管理员权限");
    }

    /// <summary>账号 ID → 账号。名册里只存账号 ID，界面要显示姓名/登录名。</summary>
    static Dictionary<string, UserAccount> AccountMap(HttpContext c) =>
        c.Svc<SystemStore>().Users().ToDictionary(u => u.Id, StringComparer.Ordinal);

    static object RosterDto(Dictionary<string, UserAccount> accounts, RosterEntry e)
    {
        accounts.TryGetValue(e.UserId, out var u);
        return new
        {
            id = e.Id, teamId = e.TeamId, userId = e.UserId,
            displayName = u?.DisplayName ?? "", login = u?.Login ?? "",
            role = e.Role, status = e.Status, changedBy = e.ChangedBy, changedAt = e.ChangedAt,
        };
    }

    static object MemberDto(Dictionary<string, UserAccount> accounts, ProjectMember m)
    {
        accounts.TryGetValue(m.UserId, out var u);
        return new
        {
            id = m.Id, projectId = m.ProjectId, userId = m.UserId,
            displayName = u?.DisplayName ?? "", login = u?.Login ?? "",
            role = m.Role, status = m.Status, isLead = ProjectRoles.IsLead(m.Role),
            joinedAt = m.JoinedAt, revokedAt = m.RevokedAt, authVersion = m.AuthVersion,
        };
    }

    static object SharedProjectDto(SharedProjectMeta meta, string teamName, string myRole, bool isLead, int memberCount) => new
    {
        projectId = meta.ProjectId, name = meta.Name, teamId = meta.TeamId, teamName,
        company = meta.Company, track = meta.Track, goal = meta.Goal,
        ownerUserId = meta.OwnerUserId, archived = meta.Archived, version = meta.Version,
        createdAt = meta.CreatedAt, updatedAt = meta.UpdatedAt,
        myRole, isLead, memberCount,
    };

    /// <summary>项目内的成员关系（含已撤销的）。项目 ID 非法时返回空表而不是抛错。</summary>
    static List<ProjectMember> SharedMembers(HttpContext c, string projectId)
    {
        try { return c.Svc<ProjectAccess>().Shared.Project(projectId).List<ProjectMember>(ProjectAccess.CMember, projectId, limit: 5000).ToList(); }
        catch (ArgumentException) { return new List<ProjectMember>(); }
    }

    /// <summary>当前账号在这个项目里的角色；不是有效成员时返回空串（不可见 → 由调用方回 404）。</summary>
    static string RoleOf(List<ProjectMember> members, string userId) =>
        members.FirstOrDefault(m => m.UserId == userId && MemberState.IsActive(m))?.Role ?? "";

    /// <summary>当前授权版本（与 SharedProjectAdmin.AddMembers 的口径一致：取有效成员里的最大值）。</summary>
    static int AuthVersionOf(List<ProjectMember> members) =>
        members.Where(m => MemberState.IsActive(m)).Select(m => m.AuthVersion).DefaultIfEmpty(1).Max();

    static void MapTeams(RouteGroupBuilder g)
    {
        // ==================== 管理端：团队名册（只有系统管理员）====================

        g.MapGet("/admin/teams", (HttpContext c) =>
        {
            if (RequireAdmin(c) is { } r1) return r1;
            if (RequireSharedProjects(c) is { } r2) return r2;
            var admin = c.Svc<SharedProjectAdmin>();
            return Results.Ok(admin.ListTeams().Select(t => new
            {
                id = t.Id, name = t.Name, status = t.Status, createdAt = t.CreatedAt,
                // 名册里 active 的人数（被移除的不算）
                memberCount = admin.ListRoster(t.Id).Count(e => e.Status == "active"),
            }).ToList());
        });

        g.MapPost("/admin/teams", (HttpContext c, JsonObject body) =>
        {
            if (RequireAdmin(c) is { } r1) return r1;
            if (RequireSharedProjects(c) is { } r2) return r2;
            var name = body["name"]?.ToString() ?? "";
            if (string.IsNullOrWhiteSpace(name)) return Err(400, "bad_request", "团队名称不能为空");
            var t = c.Svc<SharedProjectAdmin>().CreateTeam(name, Actor(c));
            c.Svc<SystemStore>().AdminAudit(U(c).Login, "team.create", t.Name);
            return Results.Ok(new { id = t.Id, name = t.Name, status = t.Status, createdAt = t.CreatedAt, memberCount = 0 });
        });

        g.MapPatch("/admin/teams/{id}", (HttpContext c, string id, JsonObject body) =>
        {
            if (RequireAdmin(c) is { } r1) return r1;
            if (RequireSharedProjects(c) is { } r2) return r2;
            var admin = c.Svc<SharedProjectAdmin>();
            var team = admin.GetTeam(id); if (team == null) return Err(404, "not_found", "团队不存在");
            var name = body["name"]?.ToString();
            if (name != null)
            {
                if (string.IsNullOrWhiteSpace(name)) return Err(400, "bad_request", "团队名称不能为空");
                team = admin.RenameTeam(id, name, Actor(c)) ?? team;
            }
            // 归档：SharedProjectAdmin 目前没有团队状态变更入口，这里直接改状态并存回名册库。
            // 根治要在 SharedProjectAdmin 里加 SetTeamArchived（该文件不在本次可改范围）。
            if (body["archived"] is JsonValue av && av.TryGetValue<bool>(out var archived))
            {
                team.Status = archived ? "archived" : "active";
                team.UpdatedAt = DateTimeOffset.UtcNow;
                c.Svc<ProjectAccess>().Shared.Roster.Put(SharedProjectAdmin.CTeam, team.Id, team, null, null, team.CreatedAt.ToString("O"));
                c.Svc<SystemStore>().AdminAudit(U(c).Login, archived ? "team.archive" : "team.unarchive", team.Name);
            }
            return Results.Ok(new { id = team.Id, name = team.Name, status = team.Status, createdAt = team.CreatedAt });
        });

        g.MapGet("/admin/teams/{id}/roster", (HttpContext c, string id) =>
        {
            if (RequireAdmin(c) is { } r1) return r1;
            if (RequireSharedProjects(c) is { } r2) return r2;
            var admin = c.Svc<SharedProjectAdmin>();
            if (admin.GetTeam(id) == null) return Err(404, "not_found", "团队不存在");
            var accounts = AccountMap(c);
            // 含被移除的条目（标 status），界面要能看出「谁被移出过」
            return Results.Ok(admin.ListRoster(id).Select(e => RosterDto(accounts, e)).ToList());
        });

        g.MapPost("/admin/teams/{id}/roster", (HttpContext c, string id, JsonObject body) =>
        {
            if (RequireAdmin(c) is { } r1) return r1;
            if (RequireSharedProjects(c) is { } r2) return r2;
            var userId = body["userId"]?.ToString() ?? "";
            var role = body["role"]?.ToString() ?? "";
            if (string.IsNullOrWhiteSpace(userId)) return Err(400, "bad_request", "账号 ID 不能为空");
            if (c.Svc<SystemStore>().User(userId) == null) return Err(400, "bad_request", "账号不存在");
            // 团队不存在 → NotFoundException → 404；角色非法 → ArgumentException → 400
            var e = c.Svc<SharedProjectAdmin>().AddRoster(id, userId, role, Actor(c));
            c.Svc<SystemStore>().AdminAudit(U(c).Login, "roster.add", $"{id}:{userId}", role);
            return Results.Ok(RosterDto(AccountMap(c), e));
        });

        g.MapDelete("/admin/teams/{id}/roster/{userId}", (HttpContext c, string id, string userId) =>
        {
            if (RequireAdmin(c) is { } r1) return r1;
            if (RequireSharedProjects(c) is { } r2) return r2;
            var admin = c.Svc<SharedProjectAdmin>();
            if (admin.GetTeam(id) == null) return Err(404, "not_found", "团队不存在");
            if (!admin.RemoveRoster(id, userId)) return Err(404, "not_found", "该账号不在团队名册中");
            c.Svc<SystemStore>().AdminAudit(U(c).Login, "roster.remove", $"{id}:{userId}");
            return Results.Ok(new { ok = true });
        });

        g.MapDelete("/admin/teams/{id}", (HttpContext c, string id) =>
        {
            if (RequireAdmin(c) is { } r1) return r1;
            if (RequireSharedProjects(c) is { } r2) return r2;
            var admin = c.Svc<SharedProjectAdmin>();
            try
            {
                var removed = admin.DeleteTeam(id);
                c.Svc<SystemStore>().AdminAudit(U(c).Login, "team.delete", id, $"清除名册条目 {removed}");
                return Results.Ok(new { ok = true, rostersRemoved = removed });
            }
            catch (InvalidOperationException e) { return Err(409, "team_in_use", e.Message); }
        });

        g.MapGet("/admin/teams/{id}/eligible-members", (HttpContext c, string id) =>
        {
            if (RequireAdmin(c) is { } r1) return r1;
            if (RequireSharedProjects(c) is { } r2) return r2;
            var admin = c.Svc<SharedProjectAdmin>();
            if (admin.GetTeam(id) == null) return Err(404, "not_found", "团队不存在");
            var accounts = AccountMap(c);
            return Results.Ok(admin.EligibleMembers(id).Select(e =>
            {
                accounts.TryGetValue(e.UserId, out var u);
                return new
                {
                    userId = e.UserId, displayName = u?.DisplayName ?? "", login = u?.Login ?? "",
                    role = e.Role, status = e.Status,
                    // 团队长资格来自名册里的 lead/owner，与系统管理员身份无关
                    isTeamLead = e.Role is "lead" or "owner",
                };
            }).ToList());
        });

        // ---------- 团队长可用：我在哪些团队 / 本团队的可选账号 ----------

        /// <summary>我在名册里的团队（普通成员也要能看到自己所属的团队，否则没法建项目）。</summary>
        g.MapGet("/my-teams", (HttpContext c) =>
        {
            if (RequireSharedProjects(c) is { } r0) return r0;
            var admin = c.Svc<SharedProjectAdmin>();
            var me = U(c).Id;
            var accounts = AccountMap(c);
            var rows = new List<object>();
            foreach (var team in admin.ListTeams())
            {
                var mine = admin.ListRoster(team.Id).FirstOrDefault(e => e.UserId == me && e.Status == "active");
                if (mine == null) continue;
                accounts.TryGetValue(me, out var u);
                rows.Add(new
                {
                    teamId = team.Id, teamName = team.Name, status = team.Status,
                    role = mine.Role, isTeamLead = mine.Role is "lead" or "owner",
                    memberCount = admin.EligibleMembers(team.Id).Count,
                    displayName = u?.DisplayName ?? "", login = u?.Login ?? "",
                });
            }
            return Results.Ok(rows);
        });

        /// <summary>
        /// 本团队的可选账号（团队长选人用，产品方案 §5.3）。
        /// 团队长资格来自名册，与系统管理员身份无关。
        /// </summary>
        g.MapGet("/teams/{teamId}/eligible-members", (HttpContext c, string teamId) =>
        {
            if (RequireSharedProjects(c) is { } r0) return r0;
            var admin = c.Svc<SharedProjectAdmin>();
            if (admin.GetTeam(teamId) == null) return Err(404, "not_found", "团队不存在");
            var me = U(c).Id;
            var accounts = AccountMap(c);
            // 名册管理是管理员的事；普通团队长只能查「自己团队的可选账号」
            if (!U(c).IsAdmin)
            {
                var mine = admin.ListRoster(teamId).FirstOrDefault(e => e.UserId == me && e.Status == "active");
                if (mine == null || mine.Role is not ("lead" or "owner")) return Err(403, "forbidden", "只有该团队的团队长可以查看候选账号");
            }
            return Results.Ok(admin.EligibleMembers(teamId).Select(e =>
            {
                accounts.TryGetValue(e.UserId, out var u);
                return new
                {
                    userId = e.UserId, displayName = u?.DisplayName ?? "", login = u?.Login ?? "",
                    role = e.Role, status = e.Status,
                    isTeamLead = e.Role is "lead" or "owner",
                };
            }).ToList());
        });

        // ==================== 共享项目（项目成员可见）====================

        g.MapGet("/shared-projects", (HttpContext c) =>
        {
            if (RequireSharedProjects(c) is { } r1) return r1;
            var admin = c.Svc<SharedProjectAdmin>();
            // 只列「我参与的」：系统管理员不自动看到全部，他不是成员就看不到
            var items = c.Svc<ProjectAccess>().MySharedProjects(U(c).Id).Select(x =>
            {
                var teamName = admin.GetTeam(x.Meta.TeamId)?.Name ?? "";
                var count = SharedMembers(c, x.Meta.ProjectId).Count(m => MemberState.IsActive(m));
                return SharedProjectDto(x.Meta, teamName, x.Role, ProjectRoles.IsLead(x.Role), count);
            }).ToList();
            return Results.Ok(items);
        });

        g.MapPost("/shared-projects", (HttpContext c, JsonObject body) =>
        {
            if (RequireSharedProjects(c) is { } r1) return r1;
            var admin = c.Svc<SharedProjectAdmin>();
            var teamId = body["teamId"]?.ToString() ?? "";
            var name = body["name"]?.ToString() ?? "";
            if (string.IsNullOrWhiteSpace(teamId)) return Err(400, "bad_request", "团队 ID 不能为空");
            if (string.IsNullOrWhiteSpace(name)) return Err(400, "bad_request", "项目名称不能为空");
            var team = admin.GetTeam(teamId);
            if (team == null) return Err(404, "not_found", "团队不存在");
            if (team.Status == "archived") return Err(403, "forbidden", "团队已归档，无法新建共享项目");

            var me = U(c).Id;
            var roster = admin.ListRoster(teamId);
            // 发起人必须是该团队的团队长（lead/owner）—— 团队长资格来自名册，与系统管理员无关
            var mine = roster.FirstOrDefault(e => e.UserId == me && e.Status == "active");
            if (mine == null || mine.Role is not ("lead" or "owner")) return Err(403, "forbidden", "只有该团队的团队长可以创建共享项目");

            var ownerUserId = body["ownerUserId"]?.ToString() ?? "";
            if (string.IsNullOrWhiteSpace(ownerUserId)) ownerUserId = me;
            // 负责人会直接成为项目团队长，必须在名册里（否则等于绕过名册直接授予项目权限）
            else if (!roster.Any(e => e.UserId == ownerUserId && e.Status == "active")) return Err(400, "bad_request", "负责人不在该团队名册中");

            // creatorUserId 必须是**用户 ID（GUID）**，不是审计串 —— 成员关系表按 userId 建键，
            // 传错类型会写出一条永远匹配不上的「幽灵成员」（0.14.0 线上已出现过）。
            var meta = admin.CreateSharedProject(teamId, name, body["company"]?.ToString() ?? "", body["track"]?.ToString() ?? "", body["goal"]?.ToString() ?? "", ownerUserId, me, Actor(c));
            // CreateSharedProject 目前没把负责人写进元信息（OwnerUserId 恒为空），这里补写一次，
            // 否则详情接口返回的负责人永远是空的。根治要在 SharedProjectAdmin 里补（不在本次可改范围）。
            if (!string.Equals(meta.OwnerUserId, ownerUserId, StringComparison.Ordinal))
            {
                meta.OwnerUserId = ownerUserId;
                c.Svc<ProjectAccess>().Shared.Roster.Put(ProjectAccess.CSharedMeta, meta.ProjectId, meta, meta.TeamId, null, meta.CreatedAt.ToString("O"));
            }
            var members = SharedMembers(c, meta.ProjectId);
            var myRole = RoleOf(members, me);
            return Results.Ok(SharedProjectDto(meta, team.Name, myRole, ProjectRoles.IsLead(myRole), members.Count(m => MemberState.IsActive(m))));
        });

        g.MapGet("/shared-projects/{id}", (HttpContext c, string id) =>
        {
            if (RequireSharedProjects(c) is { } r1) return r1;
            var access = c.Svc<ProjectAccess>();
            var res = access.Resolve(c, id);
            // 不可见（含个人项目、非成员、已撤销）→ 404，不透露它是否存在
            if (res == null || !res.Shared || res.Meta == null) return Err(404, "not_found", "共享项目不存在");
            var meta = res.Meta;
            var members = SharedMembers(c, meta.ProjectId);
            var teamName = c.Svc<SharedProjectAdmin>().GetTeam(meta.TeamId)?.Name ?? "";
            return Results.Ok(SharedProjectDto(meta, teamName, res.Role, res.IsLead, members.Count(m => MemberState.IsActive(m))));
        });

        g.MapGet("/shared-projects/{id}/members", (HttpContext c, string id) =>
        {
            if (RequireSharedProjects(c) is { } r1) return r1;
            var access = c.Svc<ProjectAccess>();
            var res = access.Resolve(c, id);
            if (res == null || !res.Shared || res.Meta == null) return Err(404, "not_found", "共享项目不存在");
            var accounts = AccountMap(c);
            // 成员名单对所有成员可见（团队长看全部，普通成员也能看名单）
            var members = SharedMembers(c, res.Meta.ProjectId);
            return Results.Ok(members.Select(m => MemberDto(accounts, m)).ToList());
        });

        g.MapPatch("/shared-projects/{id}/members", (HttpContext c, string id, JsonObject body) =>
        {
            if (RequireSharedProjects(c) is { } r1) return r1;
            var access = c.Svc<ProjectAccess>();
            var res = access.Resolve(c, id);
            if (res == null || !res.Shared || res.Meta == null) return Err(404, "not_found", "共享项目不存在");
            // 只有项目团队长能改成员（团队长 = 项目里的 lead 角色，与系统管理员无关）
            if (!res.IsLead) return Err(403, "forbidden", "只有项目团队长可以调整成员");
            var pid = res.Meta.ProjectId;

            var add = (body["add"] as JsonArray)?.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToList() ?? new List<string>();
            var remove = (body["remove"] as JsonArray)?.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToList() ?? new List<string>();
            int? expectedVersion = body["expectedVersion"] is JsonValue ev && ev.TryGetValue<int>(out var v) ? v : null;
            var admin = c.Svc<SharedProjectAdmin>();

            // 整体生效：加人与减人放在同一个事务里，任一步失败整体回滚（不得出现部分授权）
            access.Shared.Project(pid).Tx(() =>
            {
                if (remove.Count > 0)
                {
                    var cur = SharedMembers(c, pid);
                    var active = cur.Where(m => MemberState.IsActive(m)).ToList();
                    var ids = active.Select(m => m.UserId).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var missing = remove.Where(u => !ids.Contains(u)).ToList();
                    if (missing.Count > 0) throw new ArgumentException("以下账号不是当前项目成员：" + string.Join("、", missing));
                    // 团队项目始终要有一位负责成员管理的团队长，移除团队长必须先交接
                    var leads = active.Where(m => ProjectRoles.IsLead(m.Role)).Select(m => m.UserId).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var hitLead = remove.Where(u => leads.Contains(u)).ToList();
                    if (hitLead.Count > 0) throw new ArgumentException("不能移除项目团队长：" + string.Join("、", hitLead) + "，请先交接负责人");
                }
                // AddMembers 内部先整体校验名册资格、校验授权版本，再一次性提交
                admin.AddMembers(pid, add, Actor(c), expectedVersion);
                foreach (var u in remove) admin.RemoveMember(pid, u, Actor(c));
                return 0;
            });

            var accounts = AccountMap(c);
            var members = SharedMembers(c, pid);
            return Results.Ok(new
            {
                ok = true,
                authVersion = AuthVersionOf(members),
                members = members.Select(m => MemberDto(accounts, m)).ToList(),
            });
        });

        g.MapPost("/shared-projects/{id}/transfer", (HttpContext c, string id, JsonObject body) =>
        {
            if (RequireSharedProjects(c) is { } r1) return r1;
            var access = c.Svc<ProjectAccess>();
            var res = access.Resolve(c, id);
            if (res == null || !res.Shared || res.Meta == null) return Err(404, "not_found", "共享项目不存在");
            if (!res.IsLead) return Err(403, "forbidden", "只有项目团队长可以交接负责人");
            var newOwner = body["newOwnerUserId"]?.ToString() ?? "";
            if (string.IsNullOrWhiteSpace(newOwner)) return Err(400, "bad_request", "接任者账号 ID 不能为空");
            // 接任者须具备该团队的团队长资格（产品方案 §2.1）——资格来自名册
            var admin = c.Svc<SharedProjectAdmin>();
            var roster = admin.ListRoster(res.Meta.TeamId);
            if (!roster.Any(e => e.UserId == newOwner && e.Status == "active" && e.Role is "lead" or "owner"))
                return Err(400, "bad_request", "接任者须具备该团队的团队长资格");
            // 接任者不是当前项目成员 → ArgumentException → 400
            admin.TransferOwner(res.Meta.ProjectId, newOwner, Actor(c));
            return Results.Ok(new { ok = true, newOwnerUserId = newOwner });
        });

        g.MapPost("/shared-projects/{id}/archive", (HttpContext c, string id, JsonObject body) =>
        {
            if (RequireSharedProjects(c) is { } r1) return r1;
            var access = c.Svc<ProjectAccess>();
            var res = access.Resolve(c, id);
            if (res == null || !res.Shared || res.Meta == null) return Err(404, "not_found", "共享项目不存在");
            if (!res.IsLead) return Err(403, "forbidden", "只有项目团队长可以归档项目");
            if (body["archived"] is not JsonValue av) return Err(400, "bad_request", "缺少 archived 字段");
            if (!av.TryGetValue<bool>(out var archived)) return Err(400, "bad_request", "archived 必须是布尔值");
            c.Svc<SharedProjectAdmin>().SetArchived(res.Meta.ProjectId, archived, Actor(c));
            return Results.Ok(new { ok = true, archived });
        });

        // 删除共享项目：只有项目团队长可删（与归档同权）；一步直达，不要求先归档
        g.MapDelete("/shared-projects/{id}", (HttpContext c, string id) =>
        {
            if (RequireSharedProjects(c) is { } r1) return r1;
            var access = c.Svc<ProjectAccess>();
            var res = access.Resolve(c, id);
            if (res == null || !res.Shared || res.Meta == null) return Err(404, "not_found", "共享项目不存在");
            if (!res.IsLead) return Err(403, "forbidden", "只有项目团队长可以删除项目");
            try
            {
                c.Svc<SharedProjectAdmin>().DeleteSharedProject(id, Actor(c));
                c.Svc<SystemStore>().AdminAudit(U(c).Login, "shared_project.delete", res.Meta.Name, res.Meta.ProjectId);
                return Results.Ok(new { ok = true });
            }
            catch (InvalidOperationException e) { return Err(409, "archive_required", e.Message); }
        });
    }
}
