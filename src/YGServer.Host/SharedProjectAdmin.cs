using YGServer.Infrastructure;
using YGServer.Projects;

namespace YGServer.Host;

/// <summary>
/// 共享项目的写入侧（0.7.0 起）：团队名册、共享项目、成员增减。
///
/// 事务边界（产品方案 §5.1「授权、项目写入和正式审计使用同一事务」）：
/// - **成员关系、项目数据、审计** 全在**项目库**里 → 同一个 <c>Tx</c> 提交，不可能出现「权限改了但记录没写」。
/// - 团队名册在**名册库**里，是跨项目的候选池，不参与访问判定，因此不要求与项目库同事务。
///
/// 权限：所有成员变更只允许**团队长**发起；成员关系变更时校验授权版本（乐观锁），
/// 版本不匹配返回冲突，避免两个团队长并发操作互相覆盖。
/// </summary>
public sealed class SharedProjectAdmin
{
    /// <summary>名册库里的集合名。</summary>
    public const string CTeam = "team";
    public const string CRoster = "roster";

    private readonly ProjectAccess _access;
    private readonly SharedStores _shared;
    private readonly IMaterialExtractor _ex;

    public SharedProjectAdmin(ProjectAccess access, SharedStores shared, IMaterialExtractor ex)
    { _access = access; _shared = shared; _ex = ex; }

    // ===== 团队名册 =====

    public Team CreateTeam(string name, string actor)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("团队名称不能为空");
        var t = new Team { Id = Guid.NewGuid().ToString("N"), Name = name.Trim(), CreatedBy = actor, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
        _shared.Roster.Put(CTeam, t.Id, t, null, null, t.CreatedAt.ToString("O"));
        return t;
    }

    public IReadOnlyList<Team> ListTeams() => _shared.Roster.List<Team>(CTeam, limit: 1000, descending: true);

    public Team? GetTeam(string teamId) => _shared.Roster.Get<Team>(CTeam, teamId);

    public Team? RenameTeam(string teamId, string name, string actor)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("团队名称不能为空");
        var t = GetTeam(teamId); if (t == null) return null;
        t.Name = name.Trim(); t.UpdatedAt = DateTimeOffset.UtcNow;
        _shared.Roster.Put(CTeam, t.Id, t, null, null, t.CreatedAt.ToString("O"));
        return t;
    }

    /// <summary>加入名册：指定账号在团队里的资格。同一账号重复加入视为更新角色。</summary>
    public RosterEntry AddRoster(string teamId, string userId, string role, string actor)
    {
        if (GetTeam(teamId) == null) throw new NotFoundException("团队不存在");
        if (role is not ("owner" or "lead" or "member")) throw new ArgumentException("资格只能是 owner / lead / member");
        var id = teamId + ":" + userId;
        var e = _shared.Roster.Get<RosterEntry>(CRoster, id) ?? new RosterEntry { Id = id, TeamId = teamId, UserId = userId, ChangedBy = actor };
        e.Role = role; e.Status = "active"; e.ChangedBy = actor; e.ChangedAt = DateTimeOffset.UtcNow;
        _shared.Roster.Put(CRoster, id, e, teamId, userId, e.ChangedAt.ToString("O"));
        return e;
    }

    public bool RemoveRoster(string teamId, string userId)
    {
        var id = teamId + ":" + userId;
        var e = _shared.Roster.Get<RosterEntry>(CRoster, id);
        if (e == null) return false;
        e.Status = "removed"; e.ChangedBy = ""; e.ChangedAt = DateTimeOffset.UtcNow;
        _shared.Roster.Put(CRoster, id, e, teamId, userId, e.ChangedAt.ToString("O"));
        return true;
    }

    public IReadOnlyList<RosterEntry> ListRoster(string teamId) => _shared.Roster.List<RosterEntry>(CRoster, teamId, limit: 1000);

    /// <summary>本团队可被选入项目的账号（名册里 active 的成员）。</summary>
    public IReadOnlyList<RosterEntry> EligibleMembers(string teamId) =>
        ListRoster(teamId).Where(e => e.Status == "active").ToList();

    // ===== 共享项目 =====

    /// <summary>
    /// 创建共享项目：名册库写元信息，项目库建项目实体 + 负责人成员关系 + 审计。
    /// 项目库里的写入在**同一个事务**里完成。
    /// </summary>
    /// <param name="ownerUserId">负责人（团队长）的**用户 ID（GUID）**。</param>
    /// <param name="creatorUserId">创建人的**用户 ID（GUID）** —— 成员关系表按 userId 建键，传审计串会写出幽灵成员。</param>
    /// <param name="actor">审计用的操作者标识（登录名或 "user:&lt;id&gt;"），只进审计字段。</param>
    public SharedProjectMeta CreateSharedProject(string teamId, string name, string company, string track, string goal, string ownerUserId, string creatorUserId, string actor)
    {
        if (GetTeam(teamId) == null) throw new NotFoundException("团队不存在");
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("项目名称不能为空");

        var meta = new SharedProjectMeta
        {
            ProjectId = Guid.NewGuid().ToString("N"),
            TeamId = teamId,
            Name = name.Trim(),
            Company = company?.Trim() ?? "",
            Track = track?.Trim() ?? "",
            Goal = goal?.Trim() ?? "",
            OwnerUserId = ownerUserId,
            CreatedBy = actor,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Version = 1,
        };

        var svc = _access.SharedService(meta.ProjectId)!;
        var db = _shared.Project(meta.ProjectId);
        // 项目库的写入（项目实体 + 负责人成员关系 + 审计）同事务
        db.Tx(() =>
        {
            var p = new Project
            {
                Id = meta.ProjectId,
                Name = meta.Name,
                Stage = Stages.Sourcing,
                Template = "venture-standard",
                CreatedBy = actor,
                CreatedAt = meta.CreatedAt,
                UpdatedAt = meta.CreatedAt,
                Version = 1,
            };
            db.Put(ProjectService.CProject, p.Id, p, null, p.Stage, meta.CreatedAt.ToString("yyyyMMddHHmmssfff"));
            var member = new ProjectMember
            {
                Id = meta.ProjectId + ":" + ownerUserId,
                ProjectId = meta.ProjectId,
                UserId = ownerUserId,
                Role = ProjectRoles.Lead,
                Status = MemberState.Active,
                AuthVersion = 1,
                JoinedAt = meta.CreatedAt,
            };
            db.Put(ProjectAccess.CMember, member.Id, member, meta.ProjectId, ownerUserId, member.JoinedAt.ToString("O"));
            // 创建人始终是成员：否则「指定他人为负责人」会让创建人当场失去该项目的任何权限，
            // 而访问控制只认 ProjectMember —— 这是个说不通的结果。
            //
            // 这里必须用**创建人的 userId（GUID）**，不能用审计串 actor：
            // 成员记录按 userId 建键（ProjectAccess.Member 用 "<projectId>:<userId>" 精确查找），
            // 之前误传 actor（登录名 / "user:<id>"）导致写出一条**永远匹配不上**的幽灵成员：
            // 线上共享项目里已经出现过（userId="admin"），成员数虚高，
            // 且当负责人≠创建人时，创建人其实拿不到任何项目权限。
            if (!string.Equals(ownerUserId, creatorUserId, StringComparison.Ordinal))
            {
                var self = new ProjectMember
                {
                    Id = meta.ProjectId + ":" + creatorUserId,
                    ProjectId = meta.ProjectId,
                    UserId = creatorUserId,
                    Role = ProjectRoles.Member,
                    Status = MemberState.Active,
                    AuthVersion = 1,
                    JoinedAt = meta.CreatedAt,
                };
                db.Put(ProjectAccess.CMember, self.Id, self, meta.ProjectId, creatorUserId, self.JoinedAt.ToString("O"));
            }
            svc.Audit(meta.ProjectId, actor, "project.create", "Project", p.Id, $"创建共享项目「{p.Name}」");
            return 0;
        });

        _shared.Roster.Put(ProjectAccess.CSharedMeta, meta.ProjectId, meta, teamId, null, meta.CreatedAt.ToString("O"));
        return meta;
    }

    public SharedProjectMeta? GetMeta(string projectId)
    {
        try { return _shared.Roster.Get<SharedProjectMeta>(ProjectAccess.CSharedMeta, SharedStores.SafeProjectId(projectId)); }
        catch (ArgumentException) { return null; }
    }

    /// <summary>
    /// 批量增减成员。**整体校验、整体生效**：任何一个人不合法（不在名册 / 已停用 / 不存在），
    /// 这次变更整体不生效（方案 A02：不得出现部分授权）。
    /// </summary>
    /// <param name="expectedVersion">期望的授权版本；不匹配则冲突（409），防止并发互相覆盖。</param>
    public IReadOnlyList<ProjectMember> AddMembers(string projectId, IReadOnlyList<string> userIds, string actor, int? expectedVersion = null)
    {
        var meta = RequireMeta(projectId);
        var svc = _access.SharedService(projectId)!;
        var db = _shared.Project(projectId);

        return db.Tx(() =>
        {
            // ① 整体校验：先全部查一遍，任何一条不合法就整批拒绝
            var roster = EligibleMembers(meta.TeamId).Select(e => e.UserId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var existing = db.List<ProjectMember>(ProjectAccess.CMember, projectId, limit: 5000).ToList();
            var active = existing.Where(m => MemberState.IsActive(m)).ToList();
            var curVersion = active.Count == 0 ? 1 : active.Max(m => m.AuthVersion);
            if (expectedVersion.HasValue && expectedVersion.Value != curVersion)
                throw new ConflictException($"授权版本已变化（当前 {curVersion}），请刷新后重试");

            var targets = userIds.Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var missing = targets.Where(u => !roster.Contains(u)).ToList();
            if (missing.Count > 0)
                throw new ArgumentException($"以下账号不在团队名册中，无法加入项目：{string.Join("、", missing)}");

            var added = new List<ProjectMember>();
            foreach (var uid in targets)
            {
                var id = projectId + ":" + uid;
                var m = db.Get<ProjectMember>(ProjectAccess.CMember, id);
                if (m != null && MemberState.IsActive(m)) continue;      // 已在项目里
                m ??= new ProjectMember { Id = id, ProjectId = projectId, UserId = uid, JoinedAt = DateTimeOffset.UtcNow };
                m.Role = ProjectRoles.Member;
                m.Status = MemberState.Active;
                m.RevokedAt = null;
                m.AuthVersion = curVersion + 1;
                db.Put(ProjectAccess.CMember, id, m, projectId, uid, m.JoinedAt.ToString("O"));
                added.Add(m);
                svc.Audit(projectId, actor, "member.add", "ProjectMember", id, $"加入成员 {uid}");
            }
            return (IReadOnlyList<ProjectMember>)added;
        });
    }

    /// <summary>移除成员：授权立即失效（该成员后续请求一律 404）。</summary>
    public bool RemoveMember(string projectId, string userId, string actor)
    {
        var meta = RequireMeta(projectId);
        var svc = _access.SharedService(projectId)!;
        var db = _shared.Project(projectId);
        var removed = db.Tx(() =>
        {
            var id = projectId + ":" + userId;
            var m = db.Get<ProjectMember>(ProjectAccess.CMember, id);
            if (m == null || !MemberState.IsActive(m)) return false;
            // 团队项目始终要有一位团队长（产品方案 §2.1）：移除团队长前必须先交接
            if (ProjectRoles.IsLead(m.Role))
                throw new ArgumentException("该成员是项目团队长，请先完成负责人交接再移除");
            m.Status = MemberState.Revoked;
            m.RevokedAt = DateTimeOffset.UtcNow;
            m.AuthVersion = m.AuthVersion + 1;
            db.Put(ProjectAccess.CMember, id, m, projectId, userId, m.JoinedAt.ToString("O"));
            svc.Audit(projectId, actor, "member.remove", "ProjectMember", id, $"移除成员 {userId}");
            return true;
        });
        // 撤权联动必须放在**事务提交之后**：否则事务回滚了、运行却已经被取消。
        if (removed) _access.OnMemberRevoked?.Invoke(projectId, userId);
        return removed;
    }

    /// <summary>负责人交接：原团队长降为成员，新负责人升为团队长（同事务）。</summary>
    public bool TransferOwner(string projectId, string newOwnerUserId, string actor)
    {
        var meta = RequireMeta(projectId);
        var svc = _access.SharedService(projectId)!;
        var db = _shared.Project(projectId);
        return db.Tx(() =>
        {
            var id = projectId + ":" + newOwnerUserId;
            var nm = db.Get<ProjectMember>(ProjectAccess.CMember, id);
            if (nm == null || !MemberState.IsActive(nm)) throw new ArgumentException("接任者不是当前项目成员");
            // 接任者须具备该团队的团队长资格（产品方案 §2.1「接任者须具备该团队的团队长资格」）
            var roster = EligibleMembers(meta.TeamId);
            if (!roster.Any(r => r.UserId == newOwnerUserId && (ProjectRoles.IsLead(r.Role) || r.Role == "owner")))
                throw new ArgumentException("接任者不具备该团队的团队长资格");
            var old = db.List<ProjectMember>(ProjectAccess.CMember, projectId, limit: 5000)
                .FirstOrDefault(m => MemberState.IsActive(m) && ProjectRoles.IsLead(m.Role));
            if (old != null && old.UserId != newOwnerUserId)
            {
                old.Role = ProjectRoles.Member; old.AuthVersion = old.AuthVersion + 1;
                db.Put(ProjectAccess.CMember, old.Id, old, projectId, old.UserId, old.JoinedAt.ToString("O"));
            }
            nm.Role = ProjectRoles.Lead; nm.AuthVersion = nm.AuthVersion + 1;
            db.Put(ProjectAccess.CMember, nm.Id, nm, projectId, nm.UserId, nm.JoinedAt.ToString("O"));
            svc.Audit(projectId, actor, "project.transfer", "ProjectMember", nm.Id, $"负责人交接给 {newOwnerUserId}");
            return true;
        });
    }

    /// <summary>归档项目：对当前成员提供历史回查；恢复研究需由团队长解除归档。</summary>
    public bool SetArchived(string projectId, bool archived, string actor)
    {
        var meta = RequireMeta(projectId);
        meta.Archived = archived; meta.UpdatedAt = DateTimeOffset.UtcNow; meta.Version++;
        _shared.Roster.Put(ProjectAccess.CSharedMeta, meta.ProjectId, meta, meta.TeamId, null, meta.CreatedAt.ToString("O"));
        var svc = _access.SharedService(projectId);
        if (svc != null) svc.Audit(projectId, actor, archived ? "project.archive" : "project.unarchive", "Project", projectId, archived ? "归档项目" : "解除归档");
        return true;
    }

    /// <summary>归档 / 解除归档团队。归档后该团队不能再建新项目（已有项目不受影响）。</summary>
    public Team? SetTeamArchived(string teamId, bool archived, string actor)
    {
        var t = GetTeam(teamId); if (t == null) return null;
        t.Status = archived ? "archived" : "active";
        t.UpdatedAt = DateTimeOffset.UtcNow;
        _shared.Roster.Put(CTeam, t.Id, t, null, null, t.CreatedAt.ToString("O"));
        return t;
    }

    /// <summary>团队名下的全部共享项目元数据（含已归档）。</summary>
    public IReadOnlyList<SharedProjectMeta> ProjectsOfTeam(string teamId) =>
        _shared.Roster.List<SharedProjectMeta>(ProjectAccess.CSharedMeta, teamId, limit: 1000);

    /// <summary>
    /// 删除团队并清空该团队的全部名册条目（硬删：团队没了，候选池条目无保留意义，操作进审计）。
    /// 有**未归档**共享项目的团队不允许删——项目的入口还在用这个团队；先归档全部项目再删。
    /// 只有归档项目的团队可删：归档项目数据保留，仅 TeamId 引用悬空（项目列表处已按空团队名兜底）。
    /// </summary>
    public int DeleteTeam(string teamId)
    {
        if (GetTeam(teamId) == null) throw new NotFoundException("团队不存在");
        if (ProjectsOfTeam(teamId).Any(p => !p.Archived))
            throw new InvalidOperationException("团队下还有进行中的共享项目，先把全部项目归档再删除团队");
        var removed = _shared.Roster.DeleteWhere(CRoster, teamId);
        _shared.Roster.Delete(CTeam, teamId);
        return removed;
    }

    // ===== 共享项目删除 =====

    /// <summary>
    /// 删除共享项目（一步直达，不要求先归档——1.0.8 按用户反馈简化）。
    /// 步骤：项目库事务清空（资料索引、九个集合、项目实体）→ 资料目录删除 → 库连接出缓存并关闭 →
    /// 残留库文件目录删除 → 名册库里的项目元数据删除。删除后「我参与的项目」「团队可删性检查」都自然消失。
    /// </summary>
    public void DeleteSharedProject(string projectId, string actor)
    {
        var meta = GetMeta(projectId) ?? throw new NotFoundException("共享项目不存在");
        var svc = _access.SharedService(projectId) ?? throw new NotFoundException("共享项目不存在");
        svc.Delete(meta.ProjectId, actor);                      // 事务清库 + 删 materials 目录
        _access.DropSharedService(projectId);                   // 关库连接、出缓存（Windows 文件锁）
        var dir = _shared.ProjectDir(projectId);
        if (Directory.Exists(dir)) Directory.Delete(dir, true); // 残留 project.db 一并清除
        _shared.Roster.Delete(ProjectAccess.CSharedMeta, SharedStores.SafeProjectId(projectId));
    }

    private SharedProjectMeta RequireMeta(string projectId)
    {
        var meta = GetMeta(projectId);
        if (meta == null) throw new NotFoundException("共享项目不存在");
        return meta;
    }
}
