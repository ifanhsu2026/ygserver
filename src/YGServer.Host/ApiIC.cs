using System.Globalization;
using System.Text.Json.Nodes;
using YGServer.Projects;

namespace YGServer.Host;

/// <summary>
/// 投委会决议（Memo + 投票 + 成员意见 + 冻结）的接口层。
///
/// 口径与 <c>ApiResearch.cs</c> / <c>ApiFollowUp.cs</c> 一致，不另起一套：
/// - **不可见 → 404**：项目不可见（个人项目、非成员、已撤销、根本不存在）一律 404，
///   不区分「不存在」和「无权」，避免泄露项目是否存在；
/// - **功能开关 → 403 feature_disabled**：与其它共享项目接口同闸门（共享项目没开就不该有投委会接口）；
/// - **角色不足 → 403 forbidden**：团队长专属的操作（建决议 / 编 Memo / 设参与人 / 冻结）
///   在**调服务之前**判掉 —— 服务层只会抛 ArgumentException（映射成 400 bad_request），
///   那是「请求写错了」，而这里其实是「人没权限」，语义不同，客户端也没法据此提示去找团队长；
/// - **参数不合法 → 400 / 版本冲突 → 409 / 记录不存在 → 404**：
///   由服务层抛 ArgumentException / ConflictException / NotFoundException，
///   宿主全局异常处理（Program.cs）统一映射，本文件不重复包 try/catch。
///
/// 两条业务纪律：
/// ① **冻结是终态**：draft → frozen，冻结后内容不可再改（"当时的口径"要留得住），
///    这条由服务层的 EnsureDraft / ConflictException 兜底，接口层不自己判"能不能改"；
/// ② **投票人必须是参与人**：由服务层 CastVote 判（不在参与人名单里 → ArgumentException → 400），
///    接口层不抄一份参与人规则，避免两处口径漂移。
/// </summary>
public static partial class Api
{
    /// <summary>
    /// 解析当前用户可见的**共享项目**。
    /// 投委会决议只落在共享项目里（个人项目没有成员关系，也没有投委会），
    /// 因此个人项目一律按「不可见」处理 → 404，不给「项目存在但用不了」这种半截信息。
    /// 返回规范化后的项目 ID；不可见返回 null → 调用方回 404。
    /// </summary>
    static string? ResolveICProject(HttpContext c, string id)
    {
        var access = c.Svc<ProjectAccess>();
        var res = access.Resolve(c, id);
        if (res == null || !res.Shared) return null;
        var meta = res.Meta;
        if (meta == null) return null;
        return meta.ProjectId;
    }

    /// <summary>
    /// 团队长闸门。返回 null = 放行；非 null = 要回给调用方的 403。
    /// 团队长资格取自**项目名册里的 lead/owner 角色**（<see cref="ProjectAccess.IsLead"/>），
    /// 与系统管理员无关 —— 系统管理员若只是普通成员身份，用他在项目里的角色。
    /// </summary>
    static IResult? RequireICLead(HttpContext c, string projectId)
    {
        if (c.Svc<ProjectAccess>().IsLead(U(c).Id, projectId)) return null;
        return Err(403, "forbidden", "只有项目团队长可以执行此操作");
    }

    /// <summary>取会议时间（ISO 8601）。非法值抛 ArgumentException → 全局异常处理映射成 400，
    /// 比默默当成「没传」好 —— 否则用户以为设了会期其实没设。</summary>
    static DateTimeOffset? ICMeetingAt(JsonNode? n)
    {
        var s = Str(n);
        if (string.IsNullOrWhiteSpace(s)) return null;
        if (!DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            throw new ArgumentException("meetingDate 不是合法的时间（ISO 8601）");
        return d;
    }

    /// <summary>当前登录用户的展示名（优先 DisplayName，缺了退回 Login）。</summary>
    static string ICUserName(HttpContext c)
    {
        var u = U(c);
        return string.IsNullOrWhiteSpace(u.DisplayName) ? u.Login : u.DisplayName;
    }

    /// <summary>
    /// 导出文件名里的标题清洗：去掉文件系统不允许的字符，并限长。
    /// 标题是用户随手写的，可能带斜杠 / 冒号 / 换行，直接拼进文件名会生成不出（或串目录）的路径。
    /// </summary>
    static string ICFileSafe(string? title)
    {
        var bad = new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|', '\r', '\n', '\t' };
        var s = new string((title ?? "").Select(ch => bad.Contains(ch) ? '_' : ch).ToArray()).Trim();
        if (s.Length == 0) s = "投委会决议";
        if (s.Length > 60) s = s[..60];
        return s;
    }

    static void MapIC(RouteGroupBuilder g)
    {
        // ==================== 投委会决议：Memo / 投票 / 意见 / 冻结 / 导出 ====================

        // ---------- 决议列表 ----------

        g.MapGet("/shared-projects/{id}/ic-decisions", (HttpContext c, string id) =>
        {
            if (RequireSharedProjects(c) is { } r0) return r0;
            var projectId = ResolveICProject(c, id);
            if (projectId == null) return Err(404, "not_found", "项目不存在或无权访问");
            return Results.Ok(c.Svc<SharedIC>().List(projectId));
        });

        // ---------- 新建决议（团队长）----------

        g.MapPost("/shared-projects/{id}/ic-decisions", (HttpContext c, string id, JsonObject body) =>
        {
            if (RequireSharedProjects(c) is { } r0) return r0;
            var projectId = ResolveICProject(c, id);
            if (projectId == null) return Err(404, "not_found", "项目不存在或无权访问");
            if (RequireICLead(c, projectId) is { } r1) return r1;

            var title = Str(body["title"]) ?? "";
            if (string.IsNullOrWhiteSpace(title)) return Err(400, "bad_request", "决议标题不能为空");
            var meetingDate = ICMeetingAt(body["meetingDate"]);

            var d = c.Svc<SharedIC>().Create(projectId, title, meetingDate, Actor(c));
            return Results.Ok(d);
        });

        // ---------- 决议详情 ----------

        g.MapGet("/shared-projects/{id}/ic-decisions/{did}", (HttpContext c, string id, string did) =>
        {
            if (RequireSharedProjects(c) is { } r0) return r0;
            var projectId = ResolveICProject(c, id);
            if (projectId == null) return Err(404, "not_found", "项目不存在或无权访问");

            var d = c.Svc<SharedIC>().Get(projectId, did);
            if (d == null) return Err(404, "not_found", "投委会决议不存在");
            return Results.Ok(d);
        });

        // ---------- 编辑 Memo 分段（团队长）----------
        // op=upsert：sectionId 给了就改那一条，没给就新增一条；op=remove：删掉 sectionId 那条。
        // 注意：冻结后能不能改**由服务层判**（EnsureDraft → ConflictException → 409），接口不自己判。

        g.MapPatch("/shared-projects/{id}/ic-decisions/{did}/sections", (HttpContext c, string id, string did, JsonObject body) =>
        {
            if (RequireSharedProjects(c) is { } r0) return r0;
            var projectId = ResolveICProject(c, id);
            if (projectId == null) return Err(404, "not_found", "项目不存在或无权访问");
            if (RequireICLead(c, projectId) is { } r1) return r1;

            var ic = c.Svc<SharedIC>();
            var op = Str(body["op"]) ?? "upsert";

            if (op == "remove")
            {
                var sid = Str(body["sectionId"]) ?? "";
                if (string.IsNullOrWhiteSpace(sid)) return Err(400, "bad_request", "删除 Memo 段需要提供 sectionId");
                return Results.Ok(ic.RemoveSection(projectId, did, sid, Actor(c)));
            }
            if (op != "upsert") return Err(400, "bad_request", "op 只能是 upsert / remove");

            // sectionId 缺省 = 新增一段（服务层自己生成 Id）
            var sectionId = Str(body["sectionId"]);
            var title = Str(body["title"]) ?? "";
            var text = Str(body["body"]) ?? "";
            // fromAgent 标出「这段是 Agent 生成的」，人改过的要标出来，避免把草稿当结论
            var fromAgent = Bool(body["fromAgent"]);

            return Results.Ok(ic.UpsertSection(projectId, did, sectionId, title, text, fromAgent, Actor(c)));
        });

        // ---------- 设参与人（团队长）----------

        g.MapPatch("/shared-projects/{id}/ic-decisions/{did}/participants", (HttpContext c, string id, string did, JsonObject body) =>
        {
            if (RequireSharedProjects(c) is { } r0) return r0;
            var projectId = ResolveICProject(c, id);
            if (projectId == null) return Err(404, "not_found", "项目不存在或无权访问");
            if (RequireICLead(c, projectId) is { } r1) return r1;

            // userIds 必须是数组：传错类型就报 400，而不是默默当成「清空参与人」
            // （默默清空会把「拉人开会」变成「把人都踢了」，是事故而不是小错）。
            var userIds = StringList(body["userIds"]);
            if (userIds == null) return Err(400, "bad_request", "userIds 必须是数组");

            return Results.Ok(c.Svc<SharedIC>().SetParticipants(projectId, did, userIds, Actor(c)));
        });

        // ---------- 投票 ----------
        // 只有参与人能投票：由服务层 CastVote 判（不在名单里 → ArgumentException → 400）。

        g.MapPost("/shared-projects/{id}/ic-decisions/{did}/vote", (HttpContext c, string id, string did, JsonObject body) =>
        {
            if (RequireSharedProjects(c) is { } r0) return r0;
            var projectId = ResolveICProject(c, id);
            if (projectId == null) return Err(404, "not_found", "项目不存在或无权访问");

            var vote = Str(body["vote"]) ?? "";
            if (Array.IndexOf(ICValues.Votes, vote) < 0)
                return Err(400, "bad_request", "投票只能是 approve / reject / abstain / conditional");
            var condition = Str(body["condition"]) ?? "";
            var reason = Str(body["reason"]) ?? "";

            var u = U(c);
            var d = c.Svc<SharedIC>().CastVote(projectId, did, u.Id, ICUserName(c), vote, condition, reason, Actor(c));
            return Results.Ok(d);
        });

        // ---------- 提交成员意见 ----------
        // 意见只要求是项目成员（一般成员也能提）；冻结后不可再提由服务层判（→409）。

        g.MapPost("/shared-projects/{id}/ic-decisions/{did}/opinions", (HttpContext c, string id, string did, JsonObject body) =>
        {
            if (RequireSharedProjects(c) is { } r0) return r0;
            var projectId = ResolveICProject(c, id);
            if (projectId == null) return Err(404, "not_found", "项目不存在或无权访问");

            var attitude = Str(body["attitude"]) ?? "";
            if (Array.IndexOf(ICValues.Attitudes, attitude) < 0)
                return Err(400, "bad_request", "态度只能是 supportive / opposed / neutral / conditional");
            var opinion = Str(body["opinion"]) ?? "";
            var questions = Str(body["questions"]) ?? "";

            var u = U(c);
            var d = c.Svc<SharedIC>().AddOpinion(projectId, did, u.Id, ICUserName(c), attitude, opinion, questions, Actor(c));
            return Results.Ok(d);
        });

        // ---------- 冻结（团队长）----------
        // 冻结是终态：冻结后 Memo / 投票 / 意见都不可再改（"当时的口径"要留得住）。

        g.MapPost("/shared-projects/{id}/ic-decisions/{did}/freeze", (HttpContext c, string id, string did, JsonObject body) =>
        {
            if (RequireSharedProjects(c) is { } r0) return r0;
            var projectId = ResolveICProject(c, id);
            if (projectId == null) return Err(404, "not_found", "项目不存在或无权访问");
            if (RequireICLead(c, projectId) is { } r1) return r1;

            var outcome = Str(body["outcome"]) ?? "";
            if (string.IsNullOrWhiteSpace(outcome)) return Err(400, "bad_request", "冻结时必须给出结论");
            // 结论取值是封闭集合（通过 / 条件通过 / 否决 / 暂缓）：这是要抄进决议记录、
            // 显示在冻结标记旁边的字，打错一个字就会变成另一种决定，所以在这里就挡住。
            if (Array.IndexOf(ICValues.Outcomes, outcome) < 0)
                return Err(400, "bad_request", "结论只能是 通过 / 条件通过 / 否决 / 暂缓");
            var minutes = Str(body["minutes"]) ?? "";

            var d = c.Svc<SharedIC>().Freeze(projectId, did, outcome, minutes, Actor(c));
            return Results.Ok(d);
        });

        // ---------- 导出 Markdown ----------
        // 导出前先记账（MarkExported）：导出这个动作本身要留痕，便于事后核对"当时的口径"发出去过没有。

        g.MapGet("/shared-projects/{id}/ic-decisions/{did}/export", (HttpContext c, string id, string did) =>
        {
            if (RequireSharedProjects(c) is { } r0) return r0;
            var projectId = ResolveICProject(c, id);
            if (projectId == null) return Err(404, "not_found", "项目不存在或无权访问");

            var ic = c.Svc<SharedIC>();
            if (ic.Get(projectId, did) == null) return Err(404, "not_found", "投委会决议不存在");

            // 先记账再出内容：导出的内容就是冻结那一刻的口径，记账与出内容必须是同一次操作
            var marked = ic.MarkExported(projectId, did, Actor(c));
            var md = SharedIC.ToMarkdown(marked);

            // 文件名：ASCII 兜底 + UTF-8 正式名（中文标题在旧客户端上会乱码，所以两份都给）
            var fileName = "IC-" + ICFileSafe(marked.Title) + ".md";
            var asciiName = new string(fileName.Select(ch => ch <= 127 ? ch : '_').ToArray());
            c.Response.Headers["Content-Disposition"] =
                $"attachment; filename=\"{asciiName}\"; filename*=UTF-8''{Uri.EscapeDataString(fileName)}";

            return Results.Text(md, "text/markdown; charset=utf-8");
        });
    }
}
