namespace YGServer.Projects;

/// <summary>
/// 投委会决议（0.9.2）：结构化 Memo + 投票 + 成员意见 + 版本冻结。
///
/// 口径抄自瑶光的投委会（ICDecision）：
/// - **Memo 是结构化的**：若干「标题 + 正文」分段，可由 Agent 生成草稿、由人编辑；
/// - **状态只有 draft → frozen**：冻结后不可再改（冻结时刻即"当时的口径"），并留下冻结标记；
/// - **投票**（同意 / 反对 / 弃权 / 条件批准）带条件与理由；
/// - **成员意见**（支持 / 反对 / 中立 / 条件支持）带主要意见与关注问题；
/// - **冻结时同步落地**一条既有的投委会决议记录（`ICResolution`），阶段推进流程照旧能读到。
/// </summary>
public sealed class ICMemoSection
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    /// <summary>是否由 Agent 生成（人编辑过的要标出来，避免把草稿当结论）。</summary>
    public bool FromAgent { get; set; }
}

/// <summary>投委会成员意见。</summary>
public sealed class ICMemberOpinion
{
    public string Id { get; set; } = "";
    /// <summary>成员姓名（成员被移出团队不影响历史意见）。</summary>
    public string MemberName { get; set; } = "";
    /// <summary>supportive 支持 / opposed 反对 / neutral 中立 / conditional 条件支持</summary>
    public string Attitude { get; set; } = "neutral";
    /// <summary>主要意见。</summary>
    public string Opinion { get; set; } = "";
    /// <summary>关注问题。</summary>
    public string Questions { get; set; } = "";
    public string UserId { get; set; } = "";
    public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>投委会投票。</summary>
public sealed class ICVote
{
    public string Id { get; set; } = "";
    public string UserId { get; set; } = "";
    public string UserName { get; set; } = "";
    /// <summary>approve 同意 / reject 反对 / abstain 弃权 / conditional 条件批准</summary>
    public string Vote { get; set; } = "abstain";
    /// <summary>条件批准的条件。</summary>
    public string Condition { get; set; } = "";
    /// <summary>异议 / 理由。</summary>
    public string Reason { get; set; } = "";
    public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>投委会决议（挂在项目下）。</summary>
public sealed class ICDecision : ChildEntity
{
    public string Title { get; set; } = "";
    public DateTimeOffset? MeetingDate { get; set; }
    /// <summary>draft 草稿 / frozen 已冻结</summary>
    public string Status { get; set; } = "draft";
    /// <summary>结构化 Memo 分段。</summary>
    public List<ICMemoSection> Sections { get; set; } = new();
    /// <summary>参与人账号 ID。</summary>
    public List<string> Participants { get; set; } = new();
    public List<ICVote> Votes { get; set; } = new();
    public List<ICMemberOpinion> Opinions { get; set; } = new();
    /// <summary>决议结论：通过 / 条件通过 / 否决 / 暂缓（冻结时确定）。</summary>
    public string Outcome { get; set; } = "";
    /// <summary>会议纪要。</summary>
    public string Minutes { get; set; } = "";
    public DateTimeOffset? FrozenAt { get; set; }
    public DateTimeOffset? ExportedAt { get; set; }

    /// <summary>冻结标记（如「冻结@20260118-0030」），用于报告与下载文件上标注口径时点。</summary>
    public string FreezeBadge => FrozenAt is { } f ? "冻结@" + f.ToString("yyyyMMdd-HHmm") : "";

    /// <summary>是否已冻结（冻结后不可再改内容）。</summary>
    public bool IsFrozen => string.Equals(Status, "frozen", StringComparison.OrdinalIgnoreCase);
}

/// <summary>投委会的取值字典。</summary>
public static class ICValues
{
    public static readonly string[] Votes = { "approve", "reject", "abstain", "conditional" };
    public static readonly string[] Attitudes = { "supportive", "opposed", "neutral", "conditional" };
    public static readonly string[] Outcomes = { "通过", "条件通过", "否决", "暂缓" };

    public static string VoteLabel(string? v) => v switch
    {
        "approve" => "同意",
        "reject" => "反对",
        "conditional" => "条件批准",
        "abstain" => "弃权",
        _ => v ?? "",
    };

    public static string AttitudeLabel(string? a) => a switch
    {
        "supportive" => "支持",
        "opposed" => "反对",
        "conditional" => "条件支持",
        "neutral" => "中立",
        _ => a ?? "",
    };
}
