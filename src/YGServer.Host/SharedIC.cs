using YGServer.Infrastructure;
using YGServer.Projects;

namespace YGServer.Host;

/// <summary>
/// 投委会决议的写入侧（0.9.2）：Memo 分段、投票、成员意见、版本冻结。
///
/// 权限与流程：
/// - **团队长**才能建/编 Memo、设参与人、冻结、导出；**参与人**可以投票与提意见；一般成员可看。
/// - **冻结是终态**：draft → frozen，冻结后内容不可再改（"当时的口径"要留得住），并留下冻结标记与时间。
/// - 冻结时**同步落地**一条既有的投委会决议记录（`ICResolution`），阶段推进等既有流程照旧能读到。
/// </summary>
public sealed class SharedIC : IICSink
{
    /// <summary>项目库里的集合名。</summary>
    public const string CDecision = "icdecision";

    private readonly ProjectAccess _access;
    private readonly SharedStores _shared;

    public SharedIC(ProjectAccess access, SharedStores shared) { _access = access; _shared = shared; }

    private SqliteDb Db(string projectId) => _shared.Project(projectId);
    private static string Pid(string projectId) => SharedStores.SafeProjectId(projectId);

    public IReadOnlyList<ICDecision> List(string projectId)
        => Db(projectId).List<ICDecision>(CDecision, Pid(projectId), limit: 500, descending: true);

    public ICDecision? Get(string projectId, string id) => Db(projectId).Get<ICDecision>(CDecision, id);

    // ==================== 决议与 Memo ====================

    public ICDecision Create(string projectId, string title, DateTimeOffset? meetingDate, string actor)
    {
        var db = Db(projectId);
        var now = DateTimeOffset.UtcNow;
        var d = new ICDecision
        {
            Id = Guid.NewGuid().ToString("N"),
            ProjectId = Pid(projectId),
            Title = title?.Trim() ?? "",
            MeetingDate = meetingDate,
            Status = "draft",
            CreatedBy = actor,
            CreatedAt = now,
            UpdatedAt = now,
            Version = 1,
        };
        db.Tx(() =>
        {
            db.Put(CDecision, d.Id, d, Pid(projectId), actor, now.ToString("yyyyMMddHHmmssfff"));
            Audit(projectId, actor, "ic.create", "ICDecision", d.Id, $"新建投委会决议「{d.Title}」");
            return 0;
        });
        return d;
    }

    /// <summary>编辑 Memo 分段。已冻结的决议不可改。</summary>
    public ICDecision UpsertSection(string projectId, string decisionId, string? sectionId, string title, string body, bool fromAgent, string actor)
    {
        var db = Db(projectId);
        return db.Tx(() =>
        {
            var d = Get0(db, projectId, decisionId);
            EnsureDraft(d);
            var s = string.IsNullOrEmpty(sectionId) ? null : d.Sections.FirstOrDefault(x => x.Id == sectionId);
            if (s == null)
            {
                s = new ICMemoSection { Id = Guid.NewGuid().ToString("N") };
                d.Sections.Add(s);
            }
            s.Title = title?.Trim() ?? "";
            s.Body = body ?? "";
            s.FromAgent = fromAgent;
            d.UpdatedAt = DateTimeOffset.UtcNow; d.Version += 1;
            db.Put(CDecision, d.Id, d, Pid(projectId), d.CreatedBy, d.CreatedAt.ToString("yyyyMMddHHmmssfff"));
            Audit(projectId, actor, "ic.section", "ICDecision", d.Id, $"编辑 Memo 段「{s.Title}」");
            return d;
        });
    }

    public ICDecision RemoveSection(string projectId, string decisionId, string sectionId, string actor)
    {
        var db = Db(projectId);
        return db.Tx(() =>
        {
            var d = Get0(db, projectId, decisionId);
            EnsureDraft(d);
            d.Sections.RemoveAll(x => x.Id == sectionId);
            d.UpdatedAt = DateTimeOffset.UtcNow; d.Version += 1;
            db.Put(CDecision, d.Id, d, Pid(projectId), d.CreatedBy, d.CreatedAt.ToString("yyyyMMddHHmmssfff"));
            Audit(projectId, actor, "ic.section.remove", "ICDecision", d.Id, "删除 Memo 段");
            return d;
        });
    }

    /// <summary>设置参与人（可投票、可提意见的人）。</summary>
    public ICDecision SetParticipants(string projectId, string decisionId, List<string> userIds, string actor)
    {
        var db = Db(projectId);
        return db.Tx(() =>
        {
            var d = Get0(db, projectId, decisionId);
            EnsureDraft(d);
            d.Participants = (userIds ?? new List<string>()).Where(u => !string.IsNullOrWhiteSpace(u)).Distinct().ToList();
            d.UpdatedAt = DateTimeOffset.UtcNow; d.Version += 1;
            db.Put(CDecision, d.Id, d, Pid(projectId), d.CreatedBy, d.CreatedAt.ToString("yyyyMMddHHmmssfff"));
            Audit(projectId, actor, "ic.participants", "ICDecision", d.Id, $"设置参与人 {d.Participants.Count} 人");
            return d;
        });
    }

    // ==================== 投票与意见 ====================

    /// <summary>投票（每人一条，改票覆盖）。只有参与人可投。</summary>
    public ICDecision CastVote(string projectId, string decisionId, string userId, string userName, string vote, string condition, string reason, string actor)
    {
        if (Array.IndexOf(ICValues.Votes, vote) < 0) throw new ArgumentException("投票只能是 approve / reject / abstain / conditional");
        var db = Db(projectId);
        return db.Tx(() =>
        {
            var d = Get0(db, projectId, decisionId);
            if (d.IsFrozen) throw new ConflictException("该决议已冻结，不能再投票");
            if (!d.Participants.Contains(userId)) throw new ArgumentException("只有参与人可以投票");
            var v = d.Votes.FirstOrDefault(x => x.UserId == userId);
            if (v == null) { v = new ICVote { Id = Guid.NewGuid().ToString("N"), UserId = userId }; d.Votes.Add(v); }
            v.UserName = userName; v.Vote = vote; v.Condition = condition ?? ""; v.Reason = reason ?? ""; v.At = DateTimeOffset.UtcNow;
            d.UpdatedAt = DateTimeOffset.UtcNow; d.Version += 1;
            db.Put(CDecision, d.Id, d, Pid(projectId), d.CreatedBy, d.CreatedAt.ToString("yyyyMMddHHmmssfff"));
            Audit(projectId, actor, "ic.vote", "ICDecision", d.Id, $"{userName} 投票：{ICValues.VoteLabel(vote)}");
            return d;
        });
    }

    /// <summary>成员意见（可多条）。</summary>
    public ICDecision AddOpinion(string projectId, string decisionId, string userId, string memberName, string attitude, string opinion, string questions, string actor)
    {
        if (Array.IndexOf(ICValues.Attitudes, attitude) < 0) throw new ArgumentException("态度只能是 supportive / opposed / neutral / conditional");
        var db = Db(projectId);
        return db.Tx(() =>
        {
            var d = Get0(db, projectId, decisionId);
            if (d.IsFrozen) throw new ConflictException("该决议已冻结，不能再提交意见");
            var o = new ICMemberOpinion
            {
                Id = Guid.NewGuid().ToString("N"),
                UserId = userId,
                MemberName = memberName,
                Attitude = attitude,
                Opinion = opinion ?? "",
                Questions = questions ?? "",
                At = DateTimeOffset.UtcNow,
            };
            d.Opinions.Add(o);
            d.UpdatedAt = DateTimeOffset.UtcNow; d.Version += 1;
            db.Put(CDecision, d.Id, d, Pid(projectId), d.CreatedBy, d.CreatedAt.ToString("yyyyMMddHHmmssfff"));
            Audit(projectId, actor, "ic.opinion", "ICDecision", d.Id, $"{memberName} 提交意见");
            return d;
        });
    }

    // ==================== 冻结 ====================

    /// <summary>
    /// 冻结：draft → frozen。冻结后内容不可再改；冻结时确定结论并同步落地一条投委会决议记录。
    /// </summary>
    public ICDecision Freeze(string projectId, string decisionId, string outcome, string minutes, string actor)
    {
        if (string.IsNullOrWhiteSpace(outcome)) throw new ArgumentException("冻结时必须给出结论");
        var db = Db(projectId);
        var svc = _access.SharedService(projectId)!;
        return db.Tx(() =>
        {
            var d = Get0(db, projectId, decisionId);
            if (d.IsFrozen) throw new ConflictException("该决议已冻结");
            d.Status = "frozen";
            d.Outcome = outcome.Trim();
            if (!string.IsNullOrEmpty(minutes)) d.Minutes = minutes;
            d.FrozenAt = DateTimeOffset.UtcNow;
            d.UpdatedAt = DateTimeOffset.UtcNow; d.Version += 1;
            db.Put(CDecision, d.Id, d, Pid(projectId), d.CreatedBy, d.CreatedAt.ToString("yyyyMMddHHmmssfff"));

            // 同步落地一条既有决议记录 → 阶段推进等既有流程照旧读得到
            var res = new ICResolution
            {
                Id = Guid.NewGuid().ToString("N"),
                ProjectId = Pid(projectId),
                Outcome = d.Outcome,
                Date = d.MeetingDate ?? d.FrozenAt,
                Conditions = string.Join("；", d.Votes.Where(v => v.Vote == "conditional" && !string.IsNullOrWhiteSpace(v.Condition)).Select(v => v.Condition)),
                MaterialId = "",
            };
            svc.Save(ProjectService.CIc, res, actor, null, $"投委会决议「{d.Title}」结论：{d.Outcome}");
            Audit(projectId, actor, "ic.freeze", "ICDecision", d.Id, $"冻结决议「{d.Title}」→ {d.Outcome}（{d.FreezeBadge}）");
            return d;
        });
    }

    // ==================== 工具代理（Agent 写草稿分段） ====================

    /// <summary>
    /// 工具侧的写入口（<see cref="IICSink"/>）：Agent 只能写草稿分段，结论必须由人投票冻结产生。
    /// 宿主层实现与人类编辑走同一套校验（冻结后不可改、审计留痕）。
    /// </summary>
    public ICDecision UpsertMemoSection(string projectId, string decisionId, string? sectionId, string title, string body, bool fromAgent, string actor)
        => UpsertSection(projectId, decisionId, sectionId, title, body, fromAgent, actor);

    /// <summary>标记已导出（下载过 Memo）。</summary>
    public ICDecision MarkExported(string projectId, string decisionId, string actor)
    {
        var db = Db(projectId);
        return db.Tx(() =>
        {
            var d = Get0(db, projectId, decisionId);
            d.ExportedAt = DateTimeOffset.UtcNow;
            db.Put(CDecision, d.Id, d, Pid(projectId), d.CreatedBy, d.CreatedAt.ToString("yyyyMMddHHmmssfff"));
            Audit(projectId, actor, "ic.export", "ICDecision", d.Id, $"导出决议「{d.Title}」");
            return d;
        });
    }

    /// <summary>把决议渲染成 Markdown（Memo + 投票 + 意见 + 结论），用于导出/复制。</summary>
    public static string ToMarkdown(ICDecision d)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"# {d.Title}");
        if (d.MeetingDate is { } md) sb.AppendLine($"\n会议日期：{md:yyyy-MM-dd}");
        if (!string.IsNullOrEmpty(d.FreezeBadge)) sb.AppendLine($"\n> {d.FreezeBadge}（冻结后内容不可更改）");
        if (d.Sections.Count > 0)
        {
            sb.AppendLine();
            foreach (var s in d.Sections)
            {
                sb.AppendLine($"## {s.Title}");
                if (!string.IsNullOrEmpty(s.Body)) sb.AppendLine(s.Body);
                sb.AppendLine();
            }
        }
        if (d.Votes.Count > 0)
        {
            sb.AppendLine("## 投票");
            foreach (var v in d.Votes)
            {
                sb.AppendLine($"- {v.UserName}：{ICValues.VoteLabel(v.Vote)}"
                    + (string.IsNullOrEmpty(v.Condition) ? "" : $"（条件：{v.Condition}）")
                    + (string.IsNullOrEmpty(v.Reason) ? "" : $"（理由：{v.Reason}）"));
            }
            sb.AppendLine();
        }
        if (d.Opinions.Count > 0)
        {
            sb.AppendLine("## 成员意见");
            foreach (var o in d.Opinions)
            {
                sb.AppendLine($"- {o.MemberName}（{ICValues.AttitudeLabel(o.Attitude)}）：{o.Opinion}"
                    + (string.IsNullOrEmpty(o.Questions) ? "" : $"｜关注：{o.Questions}"));
            }
            sb.AppendLine();
        }
        if (!string.IsNullOrEmpty(d.Outcome)) sb.AppendLine($"## 结论\n\n**{d.Outcome}**");
        if (!string.IsNullOrEmpty(d.Minutes)) sb.AppendLine($"\n## 会议纪要\n\n{d.Minutes}");
        return sb.ToString();
    }

    private static ICDecision Get0(SqliteDb db, string projectId, string decisionId)
    {
        var d = db.Get<ICDecision>(CDecision, decisionId);
        if (d == null || d.ProjectId != Pid(projectId)) throw new NotFoundException("投委会决议不存在");
        return d;
    }

    private static void EnsureDraft(ICDecision d)
    {
        if (d.IsFrozen) throw new ConflictException("该决议已冻结，内容不可再改");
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
