using System.Text.Json;
using System.Text.Json.Nodes;
using YGServer.Infrastructure;
using YGServer.Projects;

namespace YGServer.Host;

/// <summary>
/// 研究域的写入侧：命题、证据与提案确认（0.8.0）。
///
/// 三条硬规则（都来自产品方案，改动前请先读）：
/// ① **谁可以签发**：一般命题的结论，成员自己可确认；**重要 / 关键命题**的结论、正式初筛结论
///    必须由**团队长签发**。团队长签发自己提交的草稿时，审计要同时记录「提案发起者」与「实际签发人」。
/// ② **幂等**：确认请求带唯一操作号，同一操作号重试返回**原结果**，不重复落地。
/// ③ **同事务**：提案状态变更 + 目标记录落地 + 审计 + 幂等记录，必须一次提交，
///    否则会出现「显示已采纳但结论没写进去」或「结论写进去了但状态还是待确认」。
/// </summary>
public sealed class SharedResearch : IResearchSink
{
    /// <summary>项目库里的集合名。</summary>
    public const string CThesis = "thesis";
    public const string CEvidence = "evidence";
    public const string CProposal = "proposal";
    public const string CProposalOp = "proposal_op";

    /// <summary>提案类型（首批支持三种）。</summary>
    public const string KThesis = "thesis", KEvidence = "evidence", KScreening = "screening";

    private readonly ProjectAccess _access;
    private readonly SharedStores _shared;

    public SharedResearch(ProjectAccess access, SharedStores shared) { _access = access; _shared = shared; }

    private SqliteDb Db(string projectId) => _shared.Project(projectId);
    private static string Pid(string projectId) => SharedStores.SafeProjectId(projectId);

    // ==================== 命题 ====================

    public IReadOnlyList<Thesis> ListTheses(string projectId)
        => Db(projectId).List<Thesis>(CThesis, Pid(projectId), limit: 1000, descending: true);

    public Thesis? GetThesis(string projectId, string thesisId) => Db(projectId).Get<Thesis>(CThesis, thesisId);

    public Thesis CreateThesis(string projectId, string domain, string statement, string importance, string ownerUserId,
        DateTimeOffset? dueAt, List<string> openQuestions, string actor)
    {
        if (string.IsNullOrWhiteSpace(statement)) throw new ArgumentException("命题陈述不能为空");
        if (Array.IndexOf(ThesisImportance.All, importance) < 0) throw new ArgumentException("重要性只能是 normal / important / critical");
        var now = DateTimeOffset.UtcNow;
        var t = new Thesis
        {
            Id = Guid.NewGuid().ToString("N"),
            ProjectId = Pid(projectId),
            Domain = domain?.Trim() ?? "",
            Statement = statement.Trim(),
            Importance = importance,
            OwnerUserId = ownerUserId ?? "",
            DueAt = dueAt,
            OpenQuestions = openQuestions ?? new List<string>(),
            Version = 1,
            CreatedBy = actor,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var db = Db(projectId);
        db.Tx(() =>
        {
            db.Put(CThesis, t.Id, t, Pid(projectId), t.OwnerUserId, now.ToString("yyyyMMddHHmmssfff"));
            Audit(projectId, actor, "thesis.create", "Thesis", t.Id, $"新建命题（{ThesisImportance.Label(t.Importance)}）：{t.Statement}");
            return 0;
        });
        return t;
    }

    /// <summary>改命题（重要性与结论判断都受团队长闸门约束）。版本不符 → 冲突。</summary>
    public Thesis UpdateThesis(string projectId, string thesisId, string? statement, string? importance,
        string? currentJudgment, string? ownerUserId, DateTimeOffset? dueAt, List<string>? openQuestions,
        int? expectedVersion, bool isLead, string actor)
    {
        var db = Db(projectId);
        return db.Tx(() =>
        {
            var t = db.Get<Thesis>(CThesis, thesisId);
            if (t == null || t.ProjectId != Pid(projectId)) throw new NotFoundException("命题不存在");
            if (expectedVersion.HasValue && expectedVersion.Value != t.Version)
                throw new ConflictException($"命题已被他人修改（当前版本 {t.Version}），请刷新后重试");
            // 重要性只有团队长能调整（方案 §2.2：重要性默认由成员提出，团队长可调整）
            if (importance != null && importance != t.Importance)
            {
                if (!isLead) throw new ArgumentException("只有团队长可以调整命题重要性");
                if (Array.IndexOf(ThesisImportance.All, importance) < 0) throw new ArgumentException("重要性取值非法");
                t.Importance = importance;
            }
            // 结论判断的第二道闸（方案 §2.2）：
            // **重要 / 关键命题的结论必须由团队长签发**；一般命题的结论成员自己可确认。
            // 只在接口层判是不够的 —— 这里是服务层第二道闸，任何绕过接口的调用路径同样被拦。
            if (currentJudgment != null && ThesisImportance.RequiresLeadSignoff(t.Importance) && !isLead)
                throw new ArgumentException("重要 / 关键命题的结论只能由团队长签发（一般命题可由成员自行确认）");
            if (statement != null) t.Statement = statement.Trim();
            if (currentJudgment != null) t.CurrentJudgment = currentJudgment;
            if (ownerUserId != null) t.OwnerUserId = ownerUserId;
            if (dueAt.HasValue) t.DueAt = dueAt;
            if (openQuestions != null) t.OpenQuestions = openQuestions;
            t.Version += 1; t.UpdatedAt = DateTimeOffset.UtcNow;
            db.Put(CThesis, t.Id, t, Pid(projectId), t.OwnerUserId, t.UpdatedAt.ToString("yyyyMMddHHmmssfff"));
            Audit(projectId, actor, "thesis.update", "Thesis", t.Id, $"更新命题「{t.Statement}」");
            return t;
        });
    }

    // ==================== 证据 ====================

    public IReadOnlyList<Evidence> ListEvidence(string projectId, string? thesisId = null)
        => Db(projectId).List<Evidence>(CEvidence, Pid(projectId), limit: 2000, descending: true)
            .Where(e => string.IsNullOrEmpty(thesisId) || e.ThesisId == thesisId).ToList();

    /// <summary>
    /// 加入证据。定位信息（资料版本 / 定位符 / 原文）必须给全 —— 证据的价值就在能回跳到原文。
    /// </summary>
    public Evidence AddEvidence(string projectId, string thesisId, string direction, string materialId,
        int materialVersion, string locator, string quote, string dataPeriod, string url, string actor)
    {
        if (direction is not ("support" or "refute")) throw new ArgumentException("证据方向只能是 support / refute");
        if (string.IsNullOrWhiteSpace(quote)) throw new ArgumentException("证据必须带引用原文");
        if (string.IsNullOrWhiteSpace(materialId) && string.IsNullOrWhiteSpace(url))
            throw new ArgumentException("证据必须指向项目资料或网页来源");
        var db = Db(projectId);
        var e = new Evidence
        {
            Id = Guid.NewGuid().ToString("N"),
            ProjectId = Pid(projectId),
            ThesisId = thesisId ?? "",
            Direction = direction,
            MaterialId = materialId ?? "",
            MaterialVersion = materialVersion,
            Locator = locator ?? "",
            Quote = quote,
            DataPeriod = dataPeriod ?? "",
            Url = url ?? "",
            ReviewStatus = "unreviewed",
            AddedBy = actor,
            AddedAt = DateTimeOffset.UtcNow,
            Version = 1,
        };
        db.Tx(() =>
        {
            db.Put(CEvidence, e.Id, e, Pid(projectId), e.ThesisId, e.AddedAt.ToString("yyyyMMddHHmmssfff"));
            Audit(projectId, actor, "evidence.add", "Evidence", e.Id, $"加入{(e.Direction == "support" ? "支持" : "反驳")}证据");
            return 0;
        });
        return e;
    }

    // ==================== 提案 ====================

    public IReadOnlyList<Proposal> ListProposals(string projectId, string? status = null)
        => Db(projectId).List<Proposal>(CProposal, Pid(projectId), limit: 1000, descending: true)
            .Where(p => string.IsNullOrEmpty(status) || p.Status == status).ToList();

    public Proposal? GetProposal(string projectId, string proposalId) => Db(projectId).Get<Proposal>(CProposal, proposalId);

    /// <summary>提交提案到共享待审区。草稿默认提交后即为 pending（可见于当前成员）。</summary>
    public Proposal SubmitProposal(string projectId, string kind, string payload, string preview,
        int targetVersion, string actor, string? sourceRunId = null)
    {
        if (kind is not (KThesis or KEvidence or KScreening)) throw new ArgumentException("首批只支持 thesis / evidence / screening 三类提案");
        var db = Db(projectId);
        var p = new Proposal
        {
            Id = Guid.NewGuid().ToString("N"),
            ProjectId = Pid(projectId),
            Kind = kind,
            Payload = payload ?? "{}",
            Preview = preview ?? "",
            SubmittedBy = actor,
            SourceRunId = sourceRunId,
            TargetVersion = targetVersion,
            Status = ProposalStatus.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            Version = 1,
        };
        db.Tx(() =>
        {
            db.Put(CProposal, p.Id, p, Pid(projectId), p.SubmittedBy, p.CreatedAt.ToString("yyyyMMddHHmmssfff"));
            Audit(projectId, actor, "proposal.submit", "Proposal", p.Id, $"提交提案（{kind}）");
            return 0;
        });
        return p;
    }

    /// <summary>提案人撤回自己尚未处理的提案。</summary>
    public Proposal WithdrawProposal(string projectId, string proposalId, string actor)
    {
        var db = Db(projectId);
        return db.Tx(() =>
        {
            var p = db.Get<Proposal>(CProposal, proposalId);
            if (p == null || p.ProjectId != Pid(projectId)) throw new NotFoundException("提案不存在");
            if (p.SubmittedBy != actor) throw new ArgumentException("只有提案发起人可以撤回");
            if (p.Status is not (ProposalStatus.Pending or ProposalStatus.Draft)) throw new ArgumentException("该提案已处理，无法撤回");
            p.Status = ProposalStatus.Withdrawn; p.ResolvedBy = actor; p.ResolvedAt = DateTimeOffset.UtcNow; p.Version += 1;
            db.Put(CProposal, p.Id, p, Pid(projectId), p.SubmittedBy, p.CreatedAt.ToString("yyyyMMddHHmmssfff"));
            Audit(projectId, actor, "proposal.withdraw", "Proposal", p.Id, "撤回提案");
            return p;
        });
    }

    /// <summary>
    /// 确认（采纳 / 拒绝）提案。
    /// </summary>
    /// <param name="operationId">唯一操作号：同一操作号重试返回原结果（幂等）。</param>
    /// <param name="expectedVersion">提案的期望版本：与当前版本不符 → 冲突。</param>
    /// <param name="isLead">确认人是否为团队长（决定能不能签发重要结论）。</param>
    public Proposal ResolveProposal(string projectId, string proposalId, string action, string operationId,
        int? expectedVersion, bool isLead, string actor)
    {
        if (action is not ("adopt" or "reject")) throw new ArgumentException("action 只能是 adopt / reject");
        if (string.IsNullOrWhiteSpace(operationId)) throw new ArgumentException("确认必须带唯一操作号");
        var db = Db(projectId);
        var pid = Pid(projectId);

        // 幂等：同一操作号直接返回原结果
        var opKey = pid + ":" + operationId;
        var prev = db.Get<ProposalOp>(CProposalOp, opKey);
        if (prev != null)
        {
            var done = db.Get<Proposal>(CProposal, proposalId);
            if (done != null) return done;
            throw new ConflictException("该操作号已处理过，但提案记录缺失，请联系管理员");
        }

        return db.Tx(() =>
        {
            var p = db.Get<Proposal>(CProposal, proposalId);
            if (p == null || p.ProjectId != pid) throw new NotFoundException("提案不存在");
            if (p.Status is ProposalStatus.Adopted or ProposalStatus.Rejected)
                throw new ConflictException("该提案已处理");
            if (expectedVersion.HasValue && expectedVersion.Value != p.Version)
                throw new ConflictException($"提案已被他人处理（当前版本 {p.Version}），请刷新后重试");

            // 签发权限：重要 / 关键命题的结论、正式初筛结论 → 团队长
            if (action == "adopt" && RequiresLeadSignoff(p, isLead))
                throw new ArgumentException("该结论需要团队长签发（重要命题结论 / 正式初筛结论）");

            if (action == "adopt") ApplyProposal(projectId, p, actor, db);

            p.Status = action == "adopt" ? ProposalStatus.Adopted : ProposalStatus.Rejected;
            p.ResolvedBy = actor; p.ResolvedAt = DateTimeOffset.UtcNow; p.OperationId = operationId; p.Version += 1;
            db.Put(CProposal, p.Id, p, pid, p.SubmittedBy, p.CreatedAt.ToString("yyyyMMddHHmmssfff"));
            db.Put(CProposalOp, opKey, new ProposalOp { Id = opKey, ProjectId = pid, Result = p.Status }, pid, null, DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff"));

            // 审计同时记录**提案发起者**与**实际签发人**（方案 §4.2）
            Audit(projectId, actor, "proposal." + action, "Proposal", p.Id,
                $"发起者 {p.SubmittedBy}｜签发人 {actor}｜提案 {p.Kind}");
            return p;
        });
    }

    /// <summary>该提案的采纳是否必须由团队长签发。</summary>
    public bool RequiresLeadSignoff(Proposal p, bool isLead)
    {
        if (isLead) return false;                     // 团队长本人签发，无需再判
        if (p.Kind == KScreening) return true;         // 正式初筛结论 → 团队长签发
        if (p.Kind == KThesis)
        {
            // 目标命题的重要性 ≥ important → 团队长签发
            var payload = SafePayload(p.Payload);
            var thesisId = payload.TryGetValue("thesisId", out var tid) ? tid?.ToString() ?? "" : "";
            if (!string.IsNullOrEmpty(thesisId))
            {
                var t = Db(p.ProjectId).Get<Thesis>(CThesis, thesisId);
                if (t != null) return ThesisImportance.RequiresLeadSignoff(t.Importance);
            }
            return false;                              // 命题不存在时按普通处理
        }
        return false;
    }

    /// <summary>提案采纳后把结论落地到目标记录。</summary>
    private void ApplyProposal(string projectId, Proposal p, string actor, SqliteDb db)
    {
        var payload = SafePayload(p.Payload);
        switch (p.Kind)
        {
            case KThesis:
                {
                    var thesisId = payload.TryGetValue("thesisId", out var v) ? v?.ToString() ?? "" : "";
                    if (string.IsNullOrEmpty(thesisId)) throw new ArgumentException("命题类提案缺少 thesisId");
                    var t = db.Get<Thesis>(CThesis, thesisId);
                    if (t == null) throw new NotFoundException("命题不存在");
                    // 命题重要性**不能随结论一起改**（方案 §2.2：重要性由团队长定）。
                    // 此前这里照单全收，于是普通成员可以对一条「一般命题」提交
                    // payload={currentJudgment, importance:"critical"} 的提案并自行采纳：
                    // 签发判定读的是**采纳前**的重要性（一般命题 → 不需团队长），
                    // 采纳后重要性却被改成 critical —— 等于用提案路径绕开了「重要结论必须团队长签发」。
                    if (payload.TryGetValue("importance", out _))
                        throw new ArgumentException("命题重要性只能由团队长调整，不能随结论一并改写");
                    if (payload.TryGetValue("currentJudgment", out var cj)) t.CurrentJudgment = cj?.ToString() ?? "";
                    t.Version += 1; t.UpdatedAt = DateTimeOffset.UtcNow;
                    db.Put(CThesis, t.Id, t, Pid(projectId), t.OwnerUserId, t.UpdatedAt.ToString("yyyyMMddHHmmssfff"));
                    break;
                }
            case KEvidence:
                {
                    var e = new Evidence
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        ProjectId = Pid(projectId),
                        ThesisId = payload.TryGetValue("thesisId", out var tid) ? tid?.ToString() ?? "" : "",
                        Direction = payload.TryGetValue("direction", out var dir) ? dir?.ToString() ?? "support" : "support",
                        MaterialId = payload.TryGetValue("materialId", out var mid) ? mid?.ToString() ?? "" : "",
                        MaterialVersion = payload.TryGetValue("materialVersion", out var mv) && int.TryParse(mv?.ToString(), out var mvi) ? mvi : 0,
                        Locator = payload.TryGetValue("locator", out var lo) ? lo?.ToString() ?? "" : "",
                        Quote = payload.TryGetValue("quote", out var qu) ? qu?.ToString() ?? "" : "",
                        DataPeriod = payload.TryGetValue("dataPeriod", out var dp) ? dp?.ToString() ?? "" : "",
                        Url = payload.TryGetValue("url", out var u) ? u?.ToString() ?? "" : "",
                        ReviewStatus = "reviewed",
                        AddedBy = actor,
                        AddedAt = DateTimeOffset.UtcNow,
                        Version = 1,
                    };
                    if (string.IsNullOrWhiteSpace(e.Quote)) throw new ArgumentException("证据必须带引用原文");
                    db.Put(CEvidence, e.Id, e, Pid(projectId), e.ThesisId, e.AddedAt.ToString("yyyyMMddHHmmssfff"));
                    break;
                }
            case KScreening:
                {
                    var rec = new JsonObject
                    {
                        ["conclusion"] = payload.TryGetValue("conclusion", out var c) ? c?.ToString() ?? "" : "",
                        ["recommendation"] = payload.TryGetValue("recommendation", out var r) ? r?.ToString() ?? "" : "",
                        ["rationale"] = payload.TryGetValue("rationale", out var ra) ? ra?.ToString() ?? "" : "",
                        ["outcome"] = payload.TryGetValue("recommendation", out r) ? r?.ToString() ?? "" : payload.TryGetValue("conclusion", out c) ? c?.ToString() ?? "" : "观察",
                        ["reason"] = payload.TryGetValue("rationale", out ra) ? ra?.ToString() ?? "" : "",
                        ["verifyQuestions"] = payload.TryGetValue("keyUnknowns", out var unknowns) ? new JsonArray((unknowns?.ToString() ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(x => (JsonNode)x).ToArray()) : new JsonArray(),
                        ["dimensions"] = payload.TryGetValue("dimensions", out var dims) ? dims?.DeepClone() : new JsonObject(),
                        ["confidence"] = payload.TryGetValue("confidence", out var conf) && double.TryParse(conf?.ToString(), out var cf) ? cf : 0.5,
                        ["meetingQuestions"] = payload.TryGetValue("meetingQuestions", out var mq) ? mq?.DeepClone() : new JsonArray(),
                        ["strategyFit"] = payload.TryGetValue("strategyFit", out var sf) && double.TryParse(sf?.ToString(), out var sfit) ? sfit : 0.5,
                        ["evidenceCoverage"] = payload.TryGetValue("evidenceCoverage", out var ec) ? ec?.ToString() ?? "" : "",
                        ["keyUnknowns"] = payload.TryGetValue("keyUnknowns", out var ku) ? ku?.ToString() ?? "" : "",
                        ["submittedBy"] = actor,
                        ["proposalId"] = p.Id,
                        ["at"] = DateTimeOffset.UtcNow.ToString("O"),
                    };
                    db.Put(ProjectService.CScreening, Guid.NewGuid().ToString("N"), rec, Pid(projectId), actor, DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff"));
                    break;
                }
        }
    }

    private static Dictionary<string, JsonNode?> SafePayload(string json)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(json)) return new Dictionary<string, JsonNode?>();
            var o = JsonNode.Parse(json) as JsonObject;
            if (o == null) return new Dictionary<string, JsonNode?>();
            return o.ToDictionary(kv => kv.Key, kv => (JsonNode?)kv.Value);
        }
        catch { return new Dictionary<string, JsonNode?>(); }
    }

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
