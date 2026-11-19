using System.Globalization;
using System.Text.Json.Nodes;
using YGServer.Projects;

namespace YGServer.Host;

/// <summary>
/// 会后跟进（候选 → 人确认落地 → 会前简报 → 跨项目待办）的接口层。
///
/// 口径与 <c>ApiResearch.cs</c> / <c>ApiTeams.cs</c> 一致，不另起一套：
/// - **不可见 → 404**：项目不可见（个人项目、非成员、已撤销、根本不存在）一律 404，
///   不区分「不存在」和「无权」，避免泄露项目是否存在；
/// - **功能开关 → 403 feature_disabled**：与其它共享项目接口同闸门（共享项目没开就不该有跟进接口）；
/// - **参数不合法 → 400 / 版本冲突 → 409 / 记录不存在 → 404**：
///   由服务层抛 ArgumentException / ConflictException / NotFoundException，
///   宿主全局异常处理（Program.cs）统一映射，本文件不重复包 try/catch。
///
/// 三条纪律（与 <c>SharedFollowUp.cs</c> 一致，接口层不得自行放宽）：
/// ① **候选是草稿**：Agent/人提取出的决定、承诺、问题只是草稿，**确认后才写入正式记录**；
/// ② **无出处不编造**：既没有 quote 也没有 locator 的候选由服务端落「待澄清」，
///    **接口不自己判断这一条**，否则两处规则迟早漂移；
/// ③ **确认必须带 operationId**：重试同号不重复落地成两条任务。
/// </summary>
public static partial class Api
{
    /// <summary>跟进候选的合法状态（查询串过滤参数校验用）。</summary>
    static readonly string[] FollowUpStatuses =
    {
        "draft", "pending", "needsClarify", "confirmed", "rejected",
    };

    /// <summary>
    /// 解析当前用户可见的**共享项目**。
    /// 跟进只落在共享项目里（个人项目没有成员关系，也没有跟进库），
    /// 因此个人项目一律按「不可见」处理 → 404，不给「项目存在但用不了」这种半截信息。
    /// 返回规范化后的项目 ID；不可见返回 null → 调用方回 404。
    /// </summary>
    static string? ResolveFollowUpProject(HttpContext c, string id)
    {
        var access = c.Svc<ProjectAccess>();
        var res = access.Resolve(c, id);
        if (res == null || !res.Shared) return null;
        var meta = res.Meta;
        if (meta == null) return null;
        return meta.ProjectId;
    }

    /// <summary>
    /// 取截止时间（ISO 8601）。非法值抛 ArgumentException → 全局异常处理映射成 400，
    /// 比默默当成「没传」好 —— 否则用户以为改了期限其实没改。
    /// </summary>
    static DateTimeOffset? DueDateAt(JsonNode? n)
    {
        var s = Str(n);
        if (string.IsNullOrWhiteSpace(s)) return null;
        if (!DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            throw new ArgumentException("dueDate 不是合法的时间（ISO 8601）");
        return d;
    }

    static void MapFollowUp(RouteGroupBuilder g)
    {
        // ==================== 会后跟进：候选 / 确认 / 简报 / 我的待办 ====================

        // ---------- 候选列表 ----------

        g.MapGet("/shared-projects/{id}/followups", (HttpContext c, string id, string? status) =>
        {
            if (RequireSharedProjects(c) is { } r0) return r0;
            var projectId = ResolveFollowUpProject(c, id);
            if (projectId == null) return Err(404, "not_found", "项目不存在或无权访问");

            // status 是查询串（不是 JSON），直接取；空 = 不过滤
            var filter = string.IsNullOrWhiteSpace(status) ? null : status.Trim();
            if (filter != null && Array.IndexOf(FollowUpStatuses, filter) < 0)
                return Err(400, "bad_request", "status 取值非法（draft / pending / needsClarify / confirmed / rejected）");

            return Results.Ok(c.Svc<SharedFollowUp>().List(projectId, filter));
        });

        // ---------- 提交候选 ----------

        g.MapPost("/shared-projects/{id}/followups", (HttpContext c, string id, JsonObject body) =>
        {
            if (RequireSharedProjects(c) is { } r0) return r0;
            var projectId = ResolveFollowUpProject(c, id);
            if (projectId == null) return Err(404, "not_found", "项目不存在或无权访问");

            var type = Str(body["type"]) ?? "";
            if (Array.IndexOf(FollowUpTypes.All, type) < 0)
                return Err(400, "bad_request", "类型只能是 decision / actionItem / question");
            var title = Str(body["title"]) ?? "";
            if (string.IsNullOrWhiteSpace(title)) return Err(400, "bad_request", "标题不能为空");

            var detail = Str(body["detail"]) ?? "";
            // 责任人提取不到就留空 —— 服务端会显示「责任人待确认」，**不许编造**。
            var owner = Str(body["owner"]) ?? "";
            // 原话里的时间表述（如「周五前」）原样存；解析不出的规范化时间放 dueDate。
            var dueRaw = Str(body["dueRaw"]) ?? "";
            var dueDate = DueDateAt(body["dueDate"]);
            var quote = Str(body["quote"]) ?? "";
            var locator = Str(body["locator"]) ?? "";
            var sourceMaterialId = Str(body["sourceMaterialId"]) ?? "";

            // 注意：这里**不判断**「有没有 quote / locator」——服务端自己会落 needsClarify（不编造出处）。
            // 接口再判一遍就等于把这条纪律抄成第二份规则，迟早和源头的口径漂移。
            var f = c.Svc<SharedFollowUp>().Submit(projectId, type, title, detail, owner,
                dueRaw, dueDate, quote, locator, sourceMaterialId, Actor(c));
            return Results.Ok(f);
        });

        // ---------- 确认（落地到正式记录）----------

        g.MapPost("/shared-projects/{id}/followups/{fid}/confirm", (HttpContext c, string id, string fid, JsonObject body) =>
        {
            if (RequireSharedProjects(c) is { } r0) return r0;
            var projectId = ResolveFollowUpProject(c, id);
            if (projectId == null) return Err(404, "not_found", "项目不存在或无权访问");

            // 幂等号必填：没有它就没法保证「重试不重复落地成两条任务」
            var operationId = Str(body["operationId"]) ?? "";
            if (string.IsNullOrWhiteSpace(operationId)) return Err(400, "bad_request", "确认必须带唯一操作号");
            // 可选的乐观版本号：不匹配 → 服务层抛 ConflictException → 409（提示刷新重试）
            var expectedVersion = Int(body["expectedVersion"]);

            var f = c.Svc<SharedFollowUp>().Confirm(projectId, fid, operationId, expectedVersion, Actor(c));
            return Results.Ok(f);
        });

        // ---------- 否决 ----------

        g.MapPost("/shared-projects/{id}/followups/{fid}/reject", (HttpContext c, string id, string fid) =>
        {
            if (RequireSharedProjects(c) is { } r0) return r0;
            var projectId = ResolveFollowUpProject(c, id);
            if (projectId == null) return Err(404, "not_found", "项目不存在或无权访问");

            // 已确认的记录不能否决 → 服务层抛 ConflictException → 409
            var f = c.Svc<SharedFollowUp>().Reject(projectId, fid, Actor(c));
            return Results.Ok(f);
        });

        // ---------- 会前简报 ----------

        g.MapGet("/shared-projects/{id}/briefing", (HttpContext c, string id) =>
        {
            if (RequireSharedProjects(c) is { } r0) return r0;
            var projectId = ResolveFollowUpProject(c, id);
            if (projectId == null) return Err(404, "not_found", "项目不存在或无权访问");

            var (markdown, sources) = c.Svc<SharedFollowUp>().Briefing(projectId);
            return Results.Ok(new { markdown, sources });
        });

        // ---------- 我在所有共享项目里的未结事项 ----------

        g.MapGet("/my-todos", (HttpContext c) =>
        {
            if (RequireSharedProjects(c) is { } r0) return r0;

            var items = c.Svc<SharedFollowUp>().MyTodos(U(c).Id);
            // 排序：有期限的在前（逾期的自然排最前，因为它的截止时间更早），没期限的排最后。
            // 排序放接口层做：服务层只负责「取数」，呈现口径不写进数据层。
            var ordered = items
                .OrderBy(x => DueKey(x) == null ? 1 : 0)
                .ThenBy(x => DueKey(x))
                .ThenBy(x => x.ProjectName, StringComparer.Ordinal);

            return Results.Ok(ordered.Select(x => TodoDto(x)).ToList());
        });
    }

    /// <summary>跨项目待办项的截止时间：任务取任务期限，跟进取候选期限。</summary>
    static DateTimeOffset? DueKey((string ProjectId, string ProjectName, ProjTask? Task, FollowUp? FollowUp) x)
        => x.Task?.DueDate ?? x.FollowUp?.DueDate;

    /// <summary>
    /// 把「任务」和「跟进候选」压成**同一个结构**。
    /// 为什么必须同构：前端要在一个列表里渲染跨项目的未结事项，
    /// 如果两种源各有一套字段，就得写两套渲染分支，漏一处就是样式/跳转错乱。
    /// 统一成 { projectId, projectName, kind, title, owner, dueDate, status, ... } 之后，
    /// 前端只看 kind 决定「点进去是任务详情还是跟进详情」，其余字段一律同义。
    /// locator / quote 对任务留空 —— 任务没有原文出处，**不许拿结论冒充出处**。
    /// </summary>
    static object TodoDto((string ProjectId, string ProjectName, ProjTask? Task, FollowUp? FollowUp) x)
    {
        if (x.Task is { } t)
        {
            return new
            {
                id = t.Id,
                projectId = x.ProjectId,
                projectName = x.ProjectName,
                kind = "task",
                title = t.Title,
                owner = t.AssigneeName,
                dueDate = t.DueDate,
                status = t.Status,
                // 任务状态本来就是中文（待办 / 进行中 / 阻塞…），跟进状态是英文码，
                // 统一再给一个 statusLabel，前端只显示这个即可。
                statusLabel = t.Status,
                detail = t.Conclusion,
                locator = "",
                quote = "",
            };
        }

        var f = x.FollowUp!;
        return new
        {
            id = f.Id,
            projectId = x.ProjectId,
            projectName = x.ProjectName,
            kind = "followup",
            title = f.Title,
            owner = f.Owner,
            dueDate = f.DueDate,
            status = f.Status,
            statusLabel = FollowUpTypes.StatusLabel(f.Status),
            detail = f.Detail,
            locator = f.Locator,
            quote = f.Quote,
        };
    }
}
