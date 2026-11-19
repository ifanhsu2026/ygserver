using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using YGServer.Projects;

namespace YGServer.Host;

/// <summary>
/// 研究域（命题 / 证据 / 提案）的接口层。
///
/// 口径与 <c>ApiTeams.cs</c> 完全一致，不要另起一套：
/// - **不可见 → 404**：项目不可见（个人项目、非成员、已撤销、根本不存在）一律 404，
///   不区分「不存在」和「无权」，避免泄露项目是否存在；
/// - **可见但角色不够 → 403**：成员能改一般字段，但**命题重要性**、**重要结论的签发**
///   只认团队长（团队长 = 项目成员关系里的 lead，与系统管理员无关）。
/// - **参数不合法 → 400 / 版本冲突 → 409**：由服务层抛 ArgumentException / ConflictException，
///   宿主全局异常处理（Program.cs）统一映射，本文件不重复包 try/catch。
///
/// 为什么要「提前判 403」：服务层在「需要团队长签发但确认人不是团队长」时抛的是
/// ArgumentException，映射出来是 **400 bad_request** —— 那是「请求写错了」，
/// 而这里其实是「人没权限」，两者语义不同，客户端也没法据此提示用户去找人签发。
/// 所以在调用服务之前先用 <see cref="SharedResearch.RequiresLeadSignoff"/> 判一次。
/// </summary>
public static partial class Api
{
    /// <summary>
    /// 研究域只落在**共享项目**里（个人项目没有成员关系，也没有共享待审区）。
    /// 返回规范化后的项目 ID；不可见一律返回 null → 调用方回 404。
    /// </summary>
    static string? ResolveResearchProject(HttpContext c, string id)
    {
        var access = c.Svc<ProjectAccess>();
        var res = access.Resolve(c, id);
        if (res == null || !res.Shared) return null;
        var meta = res.Meta;
        if (meta == null) return null;
        return meta.ProjectId;
    }

    /// <summary>
    /// 取字符串字段。**JSON null 与缺字段等价**（都算「没传」，返回 null 表示不改），
    /// 空串也按没传处理，避免把「清空」和「没改」混为一谈。
    /// </summary>
    static string? Str(JsonNode? n)
    {
        if (n is null) return null;
        if (n is JsonValue v && v.GetValueKind() == JsonValueKind.Null) return null;
        var s = n.ToString();
        return string.IsNullOrEmpty(s) ? null : s;
    }

    /// <summary>取整数字段（JSON 数字或数字字符串）；取不到返回 null（由调用方决定默认值）。</summary>
    static int? Int(JsonNode? n)
    {
        if (n is null) return null;
        if (n is JsonValue v && v.GetValueKind() == JsonValueKind.Null) return null;
        return int.TryParse(n.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : null;
    }

    /// <summary>取字符串数组字段；不是数组就当没传（返回 null = 不改）。</summary>
    static List<string>? StringList(JsonNode? n)
    {
        if (n is not JsonArray arr) return null;
        return arr.Select(x => Str(x) ?? "").Where(x => x.Length > 0).ToList();
    }

    /// <summary>
    /// 取截止时间（ISO 8601）。非法值抛 ArgumentException → 全局异常处理映射成 400，
    /// 比默默当成「没传」好 —— 否则用户以为改了期限其实没改。
    /// </summary>
    static DateTimeOffset? DueAt(JsonNode? n)
    {
        var s = Str(n);
        if (string.IsNullOrWhiteSpace(s)) return null;
        if (!DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            throw new ArgumentException("dueAt 不是合法的时间（ISO 8601）");
        return d;
    }

    /// <summary>
    /// 提案载荷：允许传**对象**或**字符串**。
    /// 对象 → 序列化成 JSON 文本；字符串 → 原样使用（Agent 侧常直接给一段 JSON 文本）。
    /// </summary>
    static string PayloadOf(JsonNode? n)
    {
        if (n is null) return "{}";
        if (n is JsonValue v)
        {
            if (v.GetValueKind() == JsonValueKind.Null) return "{}";
            return v.ToString() ?? "{}";
        }
        return n.ToJsonString();
    }

    static void MapResearch(RouteGroupBuilder g)
    {
        // ==================== 研究域：命题 / 证据 / 提案 ====================

        // ---------- 命题 ----------

        g.MapGet("/shared-projects/{id}/theses", (HttpContext c, string id) =>
        {
            if (RequireSharedProjects(c) is { } r1) return r1;
            var projectId = ResolveResearchProject(c, id);
            if (projectId == null) return Err(404, "not_found", "项目不存在或无权访问");
            return Results.Ok(c.Svc<SharedResearch>().ListTheses(projectId));
        });

        g.MapPost("/shared-projects/{id}/theses", (HttpContext c, string id, JsonObject body) =>
        {
            if (RequireSharedProjects(c) is { } r1) return r1;
            var projectId = ResolveResearchProject(c, id);
            if (projectId == null) return Err(404, "not_found", "项目不存在或无权访问");

            var statement = Str(body["statement"]) ?? "";
            if (string.IsNullOrWhiteSpace(statement)) return Err(400, "bad_request", "命题陈述不能为空");
            var domain = Str(body["domain"]) ?? "";
            var importance = Str(body["importance"]) ?? ThesisImportance.Normal;
            if (Array.IndexOf(ThesisImportance.All, importance) < 0)
                return Err(400, "bad_request", "重要性只能是 normal / important / critical");
            // 负责人默认是提交人
            var ownerUserId = Str(body["ownerUserId"]) ?? U(c).Id;
            var dueAt = DueAt(body["dueAt"]);
            var openQuestions = StringList(body["openQuestions"]) ?? new List<string>();

            var thesis = c.Svc<SharedResearch>().CreateThesis(projectId, domain, statement, importance, ownerUserId, dueAt, openQuestions, Actor(c));
            return Results.Ok(thesis);
        });

        g.MapPatch("/shared-projects/{id}/theses/{tid}", (HttpContext c, string id, string tid, JsonObject body) =>
        {
            if (RequireSharedProjects(c) is { } r1) return r1;
            var projectId = ResolveResearchProject(c, id);
            if (projectId == null) return Err(404, "not_found", "项目不存在或无权访问");

            var research = c.Svc<SharedResearch>();
            var access = c.Svc<ProjectAccess>();
            var isLead = access.IsLead(U(c).Id, projectId);

            var thesis = research.GetThesis(projectId, tid);
            if (thesis == null) return Err(404, "not_found", "命题不存在");

            var statement = Str(body["statement"]);
            var currentJudgment = Str(body["currentJudgment"]);
            var ownerUserId = Str(body["ownerUserId"]);
            var importance = Str(body["importance"]);
            var openQuestions = StringList(body["openQuestions"]);
            var dueAt = DueAt(body["dueAt"]);
            var expectedVersion = Int(body["expectedVersion"]);

            // 重要性只有团队长能调（与「重要结论必须团队长签发」是同一个道理：
            // 重要 / 关键命题的判断会影响初筛，不能由普通成员单方面抬高或降低）。
            // 这里提前判 403；服务层的 isLead 仍然传下去，作为第二道闸门。
            if (importance != null && !string.Equals(importance, thesis.Importance, StringComparison.OrdinalIgnoreCase) && !isLead)
                return Err(403, "forbidden", "只有团队长可以调整命题重要性");

            // 结论判断同样要闸（方案 §2.2）：重要 / 关键命题的结论必须由团队长签发，
            // 一般命题的结论成员自己可确认。此前只有提案流走了签发判定，
            // 而 PATCH 直改 currentJudgment 没有任何门槛 —— 普通成员可单方面落定正式结论。
            if (currentJudgment != null && ThesisImportance.RequiresLeadSignoff(thesis.Importance) && !isLead)
                return Err(403, "forbidden", "重要 / 关键命题的结论只能由团队长签发（一般命题可由成员自行确认）");

            var updated = research.UpdateThesis(projectId, tid, statement, importance, currentJudgment, ownerUserId, dueAt, openQuestions, expectedVersion, isLead, Actor(c));
            return Results.Ok(updated);
        });

        // ---------- 证据 ----------

        g.MapGet("/shared-projects/{id}/evidence", (HttpContext c, string id, string? thesisId) =>
        {
            if (RequireSharedProjects(c) is { } r1) return r1;
            var projectId = ResolveResearchProject(c, id);
            if (projectId == null) return Err(404, "not_found", "项目不存在或无权访问");
            // thesisId 过滤放在服务端（同一张表按命题筛，避免把全量证据拉回客户端再筛）
            return Results.Ok(c.Svc<SharedResearch>().ListEvidence(projectId, string.IsNullOrWhiteSpace(thesisId) ? null : thesisId));
        });

        g.MapPost("/shared-projects/{id}/evidence", (HttpContext c, string id, JsonObject body) =>
        {
            if (RequireSharedProjects(c) is { } r1) return r1;
            var projectId = ResolveResearchProject(c, id);
            if (projectId == null) return Err(404, "not_found", "项目不存在或无权访问");

            var thesisId = Str(body["thesisId"]) ?? "";
            var direction = Str(body["direction"]) ?? "";
            if (direction is not ("support" or "refute")) return Err(400, "bad_request", "证据方向只能是 support / refute");
            var materialId = Str(body["materialId"]) ?? "";
            var url = Str(body["url"]) ?? "";
            // 证据的价值在于能回跳到来源：既不能没有引用原文，也不能既无资料也无链接
            var quote = Str(body["quote"]) ?? "";
            if (string.IsNullOrWhiteSpace(quote)) return Err(400, "bad_request", "证据必须带引用原文");
            if (string.IsNullOrWhiteSpace(materialId) && string.IsNullOrWhiteSpace(url))
                return Err(400, "bad_request", "证据必须指向项目资料或网页来源");
            var materialVersion = Int(body["materialVersion"]) ?? 0;
            var locator = Str(body["locator"]) ?? "";
            var dataPeriod = Str(body["dataPeriod"]) ?? "";

            var evidence = c.Svc<SharedResearch>().AddEvidence(projectId, thesisId, direction, materialId, materialVersion, locator, quote, dataPeriod, url, Actor(c));
            return Results.Ok(evidence);
        });

        // ---------- 提案 ----------

        g.MapGet("/shared-projects/{id}/proposals", (HttpContext c, string id, string? status) =>
        {
            if (RequireSharedProjects(c) is { } r1) return r1;
            var projectId = ResolveResearchProject(c, id);
            if (projectId == null) return Err(404, "not_found", "项目不存在或无权访问");
            // status 是查询串（不是 JSON），直接取；空 = 不过滤
            var filter = string.IsNullOrWhiteSpace(status) ? null : status;
            if (filter != null && !ProposalStatuses.Contains(filter))
                return Err(400, "bad_request", "status 取值非法（draft / pending / adopted / rejected / withdrawn / needs_review）");
            return Results.Ok(c.Svc<SharedResearch>().ListProposals(projectId, filter));
        });

        g.MapPost("/shared-projects/{id}/proposals", (HttpContext c, string id, JsonObject body) =>
        {
            if (RequireSharedProjects(c) is { } r1) return r1;
            var projectId = ResolveResearchProject(c, id);
            if (projectId == null) return Err(404, "not_found", "项目不存在或无权访问");

            var kind = Str(body["kind"]) ?? "";
            if (kind is not ("thesis" or "evidence" or "screening"))
                return Err(400, "bad_request", "首批只支持 thesis / evidence / screening 三类提案");
            var payload = PayloadOf(body["payload"]);
            var preview = Str(body["preview"]) ?? "";
            var targetVersion = Int(body["targetVersion"]) ?? 0;
            // Agent 侧提交时带上来源运行 ID，审计里能追到是哪次运行提的
            var sourceRunId = Str(body["sourceRunId"]);

            var proposal = c.Svc<SharedResearch>().SubmitProposal(projectId, kind, payload, preview, targetVersion, Actor(c), sourceRunId);
            return Results.Ok(proposal);
        });

        g.MapPost("/shared-projects/{id}/proposals/{pid}/withdraw", (HttpContext c, string id, string pid) =>
        {
            if (RequireSharedProjects(c) is { } r1) return r1;
            var projectId = ResolveResearchProject(c, id);
            if (projectId == null) return Err(404, "not_found", "项目不存在或无权访问");

            var research = c.Svc<SharedResearch>();
            var proposal = research.GetProposal(projectId, pid);
            if (proposal == null) return Err(404, "not_found", "提案不存在");
            // 撤回是提案人自己的事：别人来撤 → 403（服务层只会抛 ArgumentException → 400，语义不对）
            if (!string.Equals(proposal.SubmittedBy, Actor(c), StringComparison.Ordinal))
                return Err(403, "forbidden", "只有提案发起人可以撤回提案");

            var withdrawn = research.WithdrawProposal(projectId, pid, Actor(c));
            return Results.Ok(withdrawn);
        });

        g.MapPost("/shared-projects/{id}/proposals/{pid}/resolve", (HttpContext c, string id, string pid, JsonObject body) =>
        {
            if (RequireSharedProjects(c) is { } r1) return r1;
            var projectId = ResolveResearchProject(c, id);
            if (projectId == null) return Err(404, "not_found", "项目不存在或无权访问");

            var action = Str(body["action"]) ?? "";
            if (action is not ("adopt" or "reject")) return Err(400, "bad_request", "action 只能是 adopt / reject");
            // 幂等号必填：没有它就没法保证「重试不重复落地」
            var operationId = Str(body["operationId"]) ?? "";
            if (string.IsNullOrWhiteSpace(operationId)) return Err(400, "bad_request", "确认必须带唯一操作号");
            var expectedVersion = Int(body["expectedVersion"]);

            var research = c.Svc<SharedResearch>();
            var access = c.Svc<ProjectAccess>();
            var isLead = access.IsLead(U(c).Id, projectId);

            // 提前判 403：重要 / 关键命题的结论、正式初筛结论必须由团队长签发。
            // 服务层在这种情况下抛 ArgumentException（→400），语义不对，这里提前挡掉。
            var proposal = research.GetProposal(projectId, pid);
            if (proposal != null && action == "adopt" && research.RequiresLeadSignoff(proposal, isLead))
                return Err(403, "forbidden", "该结论需要团队长签发（重要命题结论 / 正式初筛结论）");

            var resolved = research.ResolveProposal(projectId, pid, action, operationId, expectedVersion, isLead, Actor(c));
            return Results.Ok(resolved);
        });
    }

    /// <summary>提案状态的合法取值（过滤参数校验用）。</summary>
    static readonly string[] ProposalStatuses =
    {
        ProposalStatus.Draft, ProposalStatus.Pending, ProposalStatus.Adopted,
        ProposalStatus.Rejected, ProposalStatus.Withdrawn, ProposalStatus.NeedsReview,
    };
}
