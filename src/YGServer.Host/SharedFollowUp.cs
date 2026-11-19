using System.Text;
using YGServer.Infrastructure;
using YGServer.Projects;

namespace YGServer.Host;

/// <summary>
/// 会后跟进（0.9.0）：候选提交 → 人确认落地 → 会前简报 → 跨项目待办。
///
/// 三条纪律（抄自瑶光「会后跟进闭环」）：
/// ① **候选是草稿**：Agent/人提取出的决定、承诺、问题先落草稿，**确认后才写入正式记录**；
/// ② **无出处不编造**：既没有原文选段也没有定位符的候选 → 直接落「待澄清」，不许编出处；
/// ③ **简报永远可用**：没有模型、没有数据时也返回**本地结构**简报（需要追问 / 上次以来的变化 / 参考材料），
///    不空转、不报错。
/// </summary>
public sealed class SharedFollowUp : IFollowUpSink
{
    /// <summary>项目库里的集合名。</summary>
    public const string CFollowUp = "followup";
    /// <summary>幂等记录集合（确认操作号 → 结果）。</summary>
    public const string COp = "followup_op";

    private readonly ProjectAccess _access;
    private readonly SharedStores _shared;
    private readonly IWorkItemStore? _workItems;

    public SharedFollowUp(ProjectAccess access, SharedStores shared, IWorkItemStore? workItems = null)
    {
        _access = access; _shared = shared; _workItems = workItems;
    }

    private SqliteDb Db(string projectId) => _shared.Project(projectId);
    private static string Pid(string projectId) => SharedStores.SafeProjectId(projectId);

    // ==================== 候选 ====================

    public IReadOnlyList<FollowUp> List(string projectId, string? status = null)
        => Db(projectId).List<FollowUp>(CFollowUp, Pid(projectId), limit: 1000, descending: true)
            .Where(f => string.IsNullOrEmpty(status) || f.Status == status).ToList();

    public FollowUp? Get(string projectId, string id) => Db(projectId).Get<FollowUp>(CFollowUp, id);

    /// <summary>列表读（供 Projects 层工具通过接口调用）。</summary>
    public IReadOnlyList<FollowUp> ListFollowUps(string projectId, string? status = null) => List(projectId, status);

    // ===== IFollowUpSink 实现（Projects 层工具通过接口调用，避免循环依赖） =====

    public FollowUp SubmitFollowUp(string projectId, string type, string title, string detail, string owner,
        string dueRaw, DateTimeOffset? dueDate, string quote, string locator, string sourceMaterialId, string actor)
        => Submit(projectId, type, title, detail, owner, dueRaw, dueDate, quote, locator, sourceMaterialId, actor);

    /// <summary>
    /// 提交一条跟进候选。
    /// 没有原文选段也没有定位符 → 落「待澄清」而不是编造出处。
    /// </summary>
    public FollowUp Submit(string projectId, string type, string title, string detail, string owner,
        string dueRaw, DateTimeOffset? dueDate, string quote, string locator, string sourceMaterialId, string actor)
    {
        if (Array.IndexOf(FollowUpTypes.All, type) < 0) throw new ArgumentException("类型只能是 decision / actionItem / question");
        if (string.IsNullOrWhiteSpace(title)) throw new ArgumentException("标题不能为空");
        var hasSource = !string.IsNullOrWhiteSpace(quote) || !string.IsNullOrWhiteSpace(locator);
        var now = DateTimeOffset.UtcNow;
        var f = new FollowUp
        {
            Id = Guid.NewGuid().ToString("N"),
            ProjectId = Pid(projectId),
            Type = type,
            Title = title.Trim(),
            Detail = detail ?? "",
            Owner = owner ?? "",
            DueRaw = dueRaw ?? "",
            DueDate = dueDate,
            Quote = quote ?? "",
            Locator = locator ?? "",
            SourceMaterialId = sourceMaterialId ?? "",
            // 无出处 → 待澄清（不编造出处）
            Status = hasSource ? "draft" : "needsClarify",
            CreatedBy = actor,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var db = Db(projectId);
        db.Tx(() =>
        {
            db.Put(CFollowUp, f.Id, f, Pid(projectId), f.CreatedBy, now.ToString("yyyyMMddHHmmssfff"));
            Audit(projectId, actor, "followup.submit", "FollowUp", f.Id, $"{FollowUpTypes.TypeLabel(type)}：{f.Title}");
            return 0;
        });
        return f;
    }

    /// <summary>
    /// 确认一条候选 → 落地到正式记录。
    /// 承诺 → 项目任务；决定 → 工作日志；问题 → 命题的待验证问题（无归属则保留为已确认的待澄清记录）。
    /// </summary>
    public FollowUp Confirm(string projectId, string followUpId, string operationId, int? expectedVersion, string actor)
    {
        if (string.IsNullOrWhiteSpace(operationId)) throw new ArgumentException("确认必须带唯一操作号");
        var db = Db(projectId);
        var pid = Pid(projectId);

        // 幂等：同一操作号重试返回原结果
        var opKey = pid + ":" + operationId;
        var prev = db.Get<FollowUpOp>(COp, opKey);
        if (prev != null)
        {
            var done = db.Get<FollowUp>(CFollowUp, followUpId);
            if (done != null) return done;
            throw new ConflictException("该操作号已处理过，但跟进记录缺失，请联系管理员");
        }

        return db.Tx(() =>
        {
            var f = db.Get<FollowUp>(CFollowUp, followUpId);
            if (f == null || f.ProjectId != pid) throw new NotFoundException("跟进记录不存在");
            if (f.Status == "confirmed") throw new ConflictException("该跟进记录已确认");
            if (expectedVersion.HasValue && expectedVersion.Value != f.Version)
                throw new ConflictException($"跟进记录已被他人修改（当前版本 {f.Version}），请刷新后重试");

            var svc = _access.SharedService(projectId)!;
            switch (f.Type)
            {
                case FollowUpTypes.ActionItem:
                    {
                        var t = new ProjTask
                        {
                            Id = Guid.NewGuid().ToString("N"),
                            ProjectId = pid,
                            Title = f.Title,
                            Area = "会后跟进",
                            Status = "待办",
                            AssigneeName = string.IsNullOrWhiteSpace(f.Owner) ? "" : f.Owner,
                            DueDate = f.DueDate,
                            Conclusion = f.Detail,
                        };
                        if (!string.IsNullOrEmpty(f.SourceMaterialId)) t.MaterialIds.Add(f.SourceMaterialId);
                        svc.Save(ProjectService.CTask, t, actor, null, $"由会后跟进生成任务「{t.Title}」");
                        f.TargetKind = "task"; f.TargetId = t.Id;
                        break;
                    }
                case FollowUpTypes.Decision:
                    {
                        var w = new WorkLog
                        {
                            Id = Guid.NewGuid().ToString("N"),
                            ProjectId = pid,
                            Title = f.Title,
                            Content = string.IsNullOrEmpty(f.Detail) ? f.Quote : f.Detail + (string.IsNullOrEmpty(f.Quote) ? "" : "\n\n原文：" + f.Quote),
                            Source = "user",
                        };
                        if (!string.IsNullOrEmpty(f.SourceMaterialId)) w.Tags.Add("会后跟进");
                        svc.Save(ProjectService.CWorkLog, w, actor, null, $"由会后跟进记录决定「{w.Title}」");
                        f.TargetKind = "worklog"; f.TargetId = w.Id;
                        break;
                    }
                case FollowUpTypes.Question:
                    {
                        // 问题 → 挂到已有命题的待验证问题；没有可归属的命题时保留为已确认的待澄清记录
                        var attached = false;
                        foreach (var th in Db(projectId).List<Thesis>(SharedResearch.CThesis, pid, limit: 500))
                        {
                            if (!string.IsNullOrEmpty(f.Quote) && th.Statement.Contains(f.Title, StringComparison.OrdinalIgnoreCase)) { attached = true; break; }
                        }
                        f.TargetKind = attached ? "thesis" : "";
                        f.TargetId = "";
                        break;
                    }
            }
            f.Status = "confirmed"; f.ConfirmedBy = actor; f.ConfirmedAt = DateTimeOffset.UtcNow; f.Version += 1;
            db.Put(CFollowUp, f.Id, f, pid, f.CreatedBy, f.CreatedAt.ToString("yyyyMMddHHmmssfff"));
            db.Put(COp, opKey, new FollowUpOp { Id = opKey, ProjectId = pid, Result = f.Status }, pid, null, DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff"));
            Audit(projectId, actor, "followup.confirm", "FollowUp", f.Id, $"{FollowUpTypes.TypeLabel(f.Type)}：{f.Title}｜落地为 {f.TargetKind}");
            return f;
        });
    }

    public FollowUp ConfirmForUser(string userId, string projectId, string followUpId, string operationId, int? expectedVersion, string actor)
    {
        var f = Confirm(projectId, followUpId, operationId, expectedVersion, actor);
        if (f.Type == FollowUpTypes.ActionItem && _workItems != null)
            _workItems.Create(userId, new WorkItem
            {
                ProjectId = f.ProjectId,
                Title = f.Title,
                Detail = f.Detail,
                Owner = f.Owner,
                DueAt = f.DueDate,
                SourceKind = "followup",
                SourceRef = $"followup:{f.Id}",
            }, actor);
        return f;
    }

    /// <summary>否决一条候选（人确认「这条不算」）。</summary>
    public FollowUp Reject(string projectId, string followUpId, string actor)
    {
        var db = Db(projectId);
        return db.Tx(() =>
        {
            var f = db.Get<FollowUp>(CFollowUp, followUpId);
            if (f == null || f.ProjectId != Pid(projectId)) throw new NotFoundException("跟进记录不存在");
            if (f.Status == "confirmed") throw new ConflictException("该跟进记录已确认，无法否决");
            f.Status = "rejected"; f.ConfirmedBy = actor; f.ConfirmedAt = DateTimeOffset.UtcNow; f.Version += 1;
            db.Put(CFollowUp, f.Id, f, Pid(projectId), f.CreatedBy, f.CreatedAt.ToString("yyyyMMddHHmmssfff"));
            Audit(projectId, actor, "followup.reject", "FollowUp", f.Id, f.Title);
            return f;
        });
    }

    // ==================== 会前简报（本地结构，永远可用）====================

    /// <summary>
    /// 生成会前简报（Markdown）。
    /// 本地结构：需要追问（逾期优先）→ 上次以来的变化（最近确认的跟进）→ 参考材料。
    /// 没有数据时也给结构化空态，不空转、不报错。
    /// </summary>
    public (string Markdown, string Sources) Briefing(string projectId)
    {
        var svc = _access.SharedService(projectId);
        if (svc == null) return ("## 会前简报\n\n- 项目不存在或无权访问", "无数据来源");
        var pid = Pid(projectId);
        var sb = new StringBuilder();
        sb.AppendLine("## 会前简报");
        sb.AppendLine();

        // ① 需要追问：未结任务（逾期在前）+ 待澄清的问题
        sb.AppendLine("### 需要追问");
        var tasks = svc.List<ProjTask>(ProjectService.CTask, pid)
            .Where(t => t.Status is not ("完成" or "取消")).ToList();
        var overdue = tasks.Where(t => t.IsOverdue).ToList();
        var others = tasks.Where(t => !t.IsOverdue).ToList();
        var questions = List(projectId, "needsClarify");
        if (overdue.Count == 0 && others.Count == 0 && questions.Count == 0)
        {
            sb.AppendLine("- （无未结事项）");
        }
        foreach (var t in overdue)
            sb.AppendLine($"- **【已逾期】**{t.Title}（{OwnerLabel(t.AssigneeName)}{DueLabel(t.DueDate)}）");
        foreach (var t in others)
            sb.AppendLine($"- {t.Title}（{OwnerLabel(t.AssigneeName)}{DueLabel(t.DueDate)}）");
        foreach (var q in questions)
            sb.AppendLine($"- 待澄清：{q.Title}（{OwnerLabel(q.Owner)}）");
        sb.AppendLine();

        // ② 上次以来的变化：最近确认的跟进
        sb.AppendLine("### 上次以来的变化");
        var confirmed = List(projectId, "confirmed")
            .OrderByDescending(f => f.ConfirmedAt ?? f.CreatedAt).Take(3).ToList();
        if (confirmed.Count == 0) sb.AppendLine("- 暂无已确认的跟进记录（首场会显示空态）。");
        else
        {
            foreach (var f in confirmed)
            {
                var when = (f.ConfirmedAt ?? f.CreatedAt).ToString("yyyy-MM-dd");
                sb.AppendLine($"- [{when}] {FollowUpTypes.TypeLabel(f.Type)}：{f.Title}");
                if (!string.IsNullOrEmpty(f.Detail)) sb.AppendLine($"  > {Truncate(f.Detail, 120)}");
            }
        }
        sb.AppendLine();

        // ③ 参考材料
        sb.AppendLine("### 参考材料");
        var mats = svc.List<Material>(ProjectService.CMaterial, pid).Where(m => !m.Deleted).Select(m => m.FileName).ToList();
        if (mats.Count == 0) sb.AppendLine("- （可在简报中追加项目资料）");
        else foreach (var n in mats.Take(8)) sb.AppendLine($"- {n}");

        var parts = new List<string>();
        if (tasks.Count > 0) parts.Add($"行动项 {tasks.Count}");
        if (questions.Count > 0) parts.Add($"待澄清 {questions.Count}");
        if (confirmed.Count > 0) parts.Add("跟进记录 " + confirmed.Count);
        if (mats.Count > 0) parts.Add($"材料 {mats.Count}");
        var sources = parts.Count == 0 ? "无数据来源" : string.Join(" · ", parts);
        return (sb.ToString(), sources);
    }

    // ==================== 跨项目待办 ====================

    /// <summary>
    /// 我在所有共享项目里的未结事项（任务 + 待澄清跟进）。
    /// 跨项目汇总靠遍历各项目库（首批规模小；规模上来再加索引库）。
    /// </summary>
    public IReadOnlyList<(string ProjectId, string ProjectName, ProjTask? Task, FollowUp? FollowUp)> MyTodos(string userId)
    {
        var list = new List<(string, string, ProjTask?, FollowUp?)>();
        foreach (var (meta, role) in _access.MySharedProjects(userId))
        {
            var svc = _access.SharedService(meta.ProjectId); if (svc == null) continue;
            var pid = Pid(meta.ProjectId);
            foreach (var t in svc.List<ProjTask>(ProjectService.CTask, pid).Where(t => t.Status is not ("完成" or "取消")))
                list.Add((pid, meta.Name, t, null));
            foreach (var f in List(meta.ProjectId, "needsClarify"))
                list.Add((pid, meta.Name, null, f));
        }
        return list;
    }

    private static string OwnerLabel(string owner) => string.IsNullOrWhiteSpace(owner) ? "责任人待确认" : $"责任人 {owner}";
    private static string DueLabel(DateTimeOffset? due) => due is { } d ? $"，截止 {d:yyyy-MM-dd}" + (d < DateTimeOffset.UtcNow ? "（已逾期）" : "") : "";
    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n] + "…";

    private void Audit(string projectId, string actor, string action, string entityType, string entityId, string detail)
    {
        try
        {
            var a = new AuditEvent { ProjectId = projectId, Actor = actor, Action = action, EntityType = entityType, EntityId = entityId, Detail = detail, CreatedBy = actor };
            Db(projectId).Put(ProjectService.CAudit, a.Id, a, projectId, null, DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff"));
        }
        catch { }
    }
}

/// <summary>跟进确认的幂等记录（操作号 → 结果）。</summary>
public sealed class FollowUpOp
{
    public string Id { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string Result { get; set; } = "";
    public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
}
