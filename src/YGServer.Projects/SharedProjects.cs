namespace YGServer.Projects;

/// <summary>
/// 共享项目的授权域模型（0.7.0 起）。
///
/// 分工（对应产品方案 §9.1「团队名册是候选条件，加入项目是访问条件」）：
/// - <see cref="Team"/> + <see cref="RosterEntry"/>：**团队名册**（全局，跨项目）—— 谁有资格被选进这个团队、谁是团队长。
/// - <see cref="SharedProjectMeta"/>：共享项目在全局的**元信息**（项目在哪个团队、负责人是谁）。
/// - <see cref="ProjectMember"/>：**实际授权**（项目内）—— 这个人能不能进这个项目、以什么角色进来。
///
/// 名册与授权分离：名册只决定「可被选」，成员关系才决定「可访问」。
/// </summary>

/// <summary>团队。Id 由服务端生成（GUID）。</summary>
public sealed class Team
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>active / archived</summary>
    public string Status { get; set; } = "active";
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>团队名册条目：某人在某团队里的资格。</summary>
public sealed class RosterEntry
{
    public string Id { get; set; } = "";
    public string TeamId { get; set; } = "";
    public string UserId { get; set; } = "";
    /// <summary>owner（团队负责人）/ lead（团队长）/ member（普通成员）</summary>
    public string Role { get; set; } = "member";
    /// <summary>active / removed</summary>
    public string Status { get; set; } = "active";
    public string ChangedBy { get; set; } = "";
    public DateTimeOffset ChangedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>共享项目的全局元信息（存在名册库，用来判断「这个项目是不是共享项目」）。</summary>
public sealed class SharedProjectMeta
{
    public string ProjectId { get; set; } = "";
    public string TeamId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Company { get; set; } = "";
    public string Track { get; set; } = "";
    public string Goal { get; set; } = "";
    /// <summary>团队长（项目负责人）的账号 ID。</summary>
    public string OwnerUserId { get; set; } = "";
    /// <summary>归档项目对当前成员提供历史回查；恢复研究需由团队长解除归档。</summary>
    public bool Archived { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>乐观版本号：成员增减等授权变更会递增，写入时校验。</summary>
    public int Version { get; set; } = 1;
}

/// <summary>项目成员（实际授权）。Id = "{projectId}:{userId}"。</summary>
public sealed class ProjectMember
{
    public string Id { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string UserId { get; set; } = "";
    /// <summary>lead（团队长）/ member（研究成员）</summary>
    public string Role { get; set; } = "member";
    /// <summary>active / revoked</summary>
    public string Status { get; set; } = "active";
    /// <summary>授权版本：每次成员变更递增。写事务提交前校验它，防止并发覆盖。</summary>
    public int AuthVersion { get; set; } = 1;
    public DateTimeOffset JoinedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? RevokedAt { get; set; }
}

/// <summary>项目角色在授权判定中的取值。</summary>
public static class ProjectRoles
{
    public const string Lead = "lead";
    public const string Member = "member";

    /// <summary>是否具备团队长权限（选人、移除成员、变更负责人、归档项目、审核重要结论、发布报告、推进阶段）。</summary>
    public static bool IsLead(string? role) => string.Equals(role, Lead, StringComparison.OrdinalIgnoreCase);
}

/// <summary>成员资格的查询与变更口径（宿主侧授权服务使用）。</summary>
public static class MemberState
{
    public const string Active = "active";
    public const string Revoked = "revoked";

    /// <summary>成员是否仍然有效（撤销后立即失效，不再具备任何项目权限）。</summary>
    public static bool IsActive(ProjectMember? m) =>
        m != null && string.Equals(m.Status, Active, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// 项目作用域解析（由宿主层实现）。
///
/// Projects 层不依赖宿主，所以抽象成接口：**可见性判定只有这一个入口**。
/// 所有项目工具、项目 API、运行入队、SSE、接续都必须经由它拿项目句柄，
/// 严禁别处自己判断「这个用户能不能看这个项目」—— 分散判断必然漏一处，
/// 而漏一处就是一个越权口子（产品方案 §5.2 列了 8 个必须校验的入口）。
/// </summary>
public interface IProjectScope
{
    /// <summary>
    /// 按 (用户, 项目) 解析项目服务。
    /// 共享项目 → 共享库（且必须是有效成员）；个人项目 → 该用户的库。
    /// **不可见时返回 null**，调用方据此回 404（不透露项目是否存在）。
    /// </summary>
    ProjectService? Resolve(string userId, string projectId);

    /// <summary>该用户可见的全部项目（个人项目 + 参与的共享项目）。</summary>
    IReadOnlyList<(ProjectService Service, Project Project)> ListVisible(string userId);
}

/// <summary>
/// 研究域：命题、证据与提案（共享项目专用，0.8.0）。
///
/// 为什么要这三层（产品方案 §3.3）：
/// - **命题（Thesis）**：团队要验证的判断，例如「头部客户续约率高」。它有负责人、重要性和当前判断。
/// - **证据（Evidence）**：挂在命题下的事实，支持或反驳，**必须能定位到来源**（资料版本 + 定位符 + 原文）。
/// - **提案（Proposal）**：任何人（包括 Agent）把结论提交到共享区的**待审流**；
///   采纳后才成为正式记录。草稿是个人可见的，提交后对当前成员可见、待有权者签发。
///
/// 签发口径（产品方案 §2.2 / §4.2）：
/// - 一般命题的结论 → 成员自己可确认；
/// - **重要 / 关键命题**的结论、正式初筛结论、阶段报告、投委会决议 → 必须由**团队长签发**；
/// - 团队长签发自己提交的草稿时，审计要**同时记录提案发起者与实际签发人**。
/// </summary>
public sealed class Thesis
{
    public string Id { get; set; } = "";
    public string ProjectId { get; set; } = "";
    /// <summary>领域（如「客户」「竞争」「财务」）。</summary>
    public string Domain { get; set; } = "";
    /// <summary>命题陈述（团队要验证的判断）。</summary>
    public string Statement { get; set; } = "";
    /// <summary>normal（一般）/ important（重要）/ critical（关键）—— 决定结论是否需要团队长签发。</summary>
    public string Importance { get; set; } = ThesisImportance.Normal;
    /// <summary>负责人账号 ID。</summary>
    public string OwnerUserId { get; set; } = "";
    /// <summary>复核期限。</summary>
    public DateTimeOffset? DueAt { get; set; }
    /// <summary>待验证问题（每条说明对判断的影响与建议验证方法）。</summary>
    public List<string> OpenQuestions { get; set; } = new();
    /// <summary>当前判断。</summary>
    public string CurrentJudgment { get; set; } = "";
    /// <summary>open / closed</summary>
    public string Status { get; set; } = "open";
    /// <summary>乐观版本号。</summary>
    public int Version { get; set; } = 1;
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>证据卡：支持或反驳某个命题，指向具体资料版本与原文位置。</summary>
public sealed class Evidence
{
    public string Id { get; set; } = "";
    public string ProjectId { get; set; } = "";
    /// <summary>所属命题 ID（可为空 = 尚未归入命题的散证据）。</summary>
    public string ThesisId { get; set; } = "";
    /// <summary>support（支持）/ refute（反驳）</summary>
    public string Direction { get; set; } = "support";
    /// <summary>来源资料 ID（网页来源则为空，用 Url 代替）。</summary>
    public string MaterialId { get; set; } = "";
    /// <summary>资料版本号（资料更新后旧证据仍指向旧版本）。</summary>
    public int MaterialVersion { get; set; }
    /// <summary>可回跳的定位符（pdf.p12 / xlsx.Sheet1!r12 / web.&lt;captureId&gt;）。</summary>
    public string Locator { get; set; } = "";
    /// <summary>引用原文选段。</summary>
    public string Quote { get; set; } = "";
    /// <summary>数据期间（如「2024Q3」）。</summary>
    public string DataPeriod { get; set; } = "";
    /// <summary>unreviewed / reviewed / needs_review</summary>
    public string ReviewStatus { get; set; } = "unreviewed";
    /// <summary>外部网页地址（网页来源用）。</summary>
    public string Url { get; set; } = "";
    public string AddedBy { get; set; } = "";
    public DateTimeOffset AddedAt { get; set; } = DateTimeOffset.UtcNow;
    public int Version { get; set; } = 1;
}

/// <summary>提案：把结论提交到共享区待审流的记录。</summary>
public sealed class Proposal
{
    public string Id { get; set; } = "";
    public string ProjectId { get; set; } = "";
    /// <summary>thesis / evidence / screening / report / task / risk</summary>
    public string Kind { get; set; } = "";
    /// <summary>提案内容（JSON 载荷，结构随 Kind 而定）。</summary>
    public string Payload { get; set; } = "{}";
    /// <summary>人类可读的预览（界面展示「确认时要看到什么」）。</summary>
    public string Preview { get; set; } = "";
    public string SubmittedBy { get; set; } = "";
    /// <summary>来源运行 ID（Agent 提交时记录）。</summary>
    public string? SourceRunId { get; set; }
    /// <summary>目标对象的版本号：确认时若目标已变 → 409 / needs_review。</summary>
    public int TargetVersion { get; set; }
    /// <summary>draft / pending / adopted / rejected / withdrawn / needs_review</summary>
    public string Status { get; set; } = "draft";
    public string? ResolvedBy { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
    /// <summary>确认操作的幂等号：同一操作号重试返回原结果。</summary>
    public string? OperationId { get; set; }
    public int Version { get; set; } = 1;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>提案确认的幂等记录（操作号 → 结果），落在共享项目库里，重启不丢。</summary>
public sealed class ProposalOp
{
    public string Id { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string Result { get; set; } = "";
    public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>命题重要性的取值与判定。</summary>
public static class ThesisImportance
{
    public const string Normal = "normal";
    public const string Important = "important";
    public const string Critical = "critical";

    /// <summary>合法取值集合。</summary>
    public static readonly string[] All = { Normal, Important, Critical };

    /// <summary>
    /// 该命题的结论是否**必须由团队长签发**。
    /// 重要及关键命题的结论一旦落定就会影响初筛判断，不能由提出者自己确认（产品方案 §2.2）。
    /// </summary>
    public static bool RequiresLeadSignoff(string? importance) =>
        importance is Important or Critical;

    public static string Label(string? importance) => importance switch
    {
        Important => "重要",
        Critical => "关键",
        _ => "一般",
    };
}

/// <summary>提案状态机的取值。</summary>
public static class ProposalStatus
{
    public const string Draft = "draft";
    public const string Pending = "pending";
    public const string Adopted = "adopted";
    public const string Rejected = "rejected";
    public const string Withdrawn = "withdrawn";
    public const string NeedsReview = "needs_review";

    public static string Label(string? s) => s switch
    {
        Draft => "草稿",
        Pending => "待确认",
        Adopted => "已采纳",
        Rejected => "已拒绝",
        Withdrawn => "已撤回",
        NeedsReview => "需复核",
        _ => s ?? "",
    };
}

/// <summary>
/// 研究域写入能力（由宿主层实现）。
///
/// 项目工具在 Projects 层、研究服务在 Host 层，直接引用会形成循环依赖，
/// 所以把接口下沉到这一层：工具通过 <c>ToolContext.Services</c> 取实现（取不到就如实提示不可用）。
/// </summary>
public interface IResearchSink
{
    /// <summary>新建命题。</summary>
    Thesis CreateThesis(string projectId, string domain, string statement, string importance,
        string ownerUserId, DateTimeOffset? dueAt, List<string> openQuestions, string actor);

    /// <summary>加入证据（必须能定位到来源：资料版本 + 定位符 + 原文）。</summary>
    Evidence AddEvidence(string projectId, string thesisId, string direction, string materialId,
        int materialVersion, string locator, string quote, string dataPeriod, string url, string actor);

    /// <summary>提交提案到共享待审区。</summary>
    Proposal SubmitProposal(string projectId, string kind, string payload, string preview,
        int targetVersion, string actor, string? sourceRunId);
}

/// <summary>
/// 会后跟进候选（0.9.0）。
///
/// 口径抄自瑶光的「会后跟进闭环」：
/// - **候选是草稿**：机器/Agent 提取出来的决定、承诺、问题一律先落草稿，**由人确认后才写入正式记录**；
/// - **无法定位出处的候选落「待澄清」而不是编造出处**（没有 quote 也没有 locator → needsClarify）；
/// - **回链原文**：每条候选都要带原文选段与定位符（靠 0.6.0 的定位能力），人能一键跳回纪要原话。
///
/// 确认后的落地：承诺 → 项目任务；决定 → 工作日志；问题 → 命题的待验证问题（无归属时保留为待澄清）。
/// </summary>
public sealed class FollowUp : ChildEntity
{
    /// <summary>decision（决定）/ actionItem（承诺）/ question（问题）</summary>
    public string Type { get; set; } = "actionItem";
    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";
    /// <summary>责任人（提取不到就留空，界面显示「待确认」——不得编造）。</summary>
    public string Owner { get; set; } = "";
    /// <summary>原话里的时间表述（如「周五前」）。</summary>
    public string DueRaw { get; set; } = "";
    public DateTimeOffset? DueDate { get; set; }
    /// <summary>出处原话（逐字摘录）。</summary>
    public string Quote { get; set; } = "";
    /// <summary>可回跳的定位符（如 pdf.p12）。</summary>
    public string Locator { get; set; } = "";
    /// <summary>来源纪要资料 ID。</summary>
    public string SourceMaterialId { get; set; } = "";
    /// <summary>draft（草稿）/ pending（待确认）/ needsClarify（待澄清）/ confirmed（已确认）/ rejected（已否决）</summary>
    public string Status { get; set; } = "draft";
    /// <summary>确认后落到哪个对象：task / worklog / thesis。</summary>
    public string TargetKind { get; set; } = "";
    public string TargetId { get; set; } = "";
    public string? ConfirmedBy { get; set; }
    public DateTimeOffset? ConfirmedAt { get; set; }
}

/// <summary>跟进候选的类型与状态取值。</summary>
public static class FollowUpTypes
{
    public const string Decision = "decision", ActionItem = "actionItem", Question = "question";

    public static readonly string[] All = { Decision, ActionItem, Question };

    public static string TypeLabel(string? t) => t switch
    {
        Decision => "决定",
        ActionItem => "承诺",
        Question => "问题",
        _ => t ?? "",
    };

    public static string StatusLabel(string? s) => s switch
    {
        "draft" => "草稿",
        "pending" => "待确认",
        "needsClarify" => "待澄清",
        "confirmed" => "已确认",
        "rejected" => "已否决",
        _ => s ?? "",
    };
}

/// <summary>会后跟进候选的写入能力（由宿主层实现，工具经 ToolContext.Services 取得）。</summary>
public interface IFollowUpSink
{
    /// <summary>
    /// 提交一条会后跟进候选（决定 / 承诺 / 问题）。
    /// 没有原文选段也没有定位符时，宿主层应如实落成「待澄清」，不许替它编出处。
    /// </summary>
    FollowUp SubmitFollowUp(string projectId, string type, string title, string detail, string owner,
        string dueRaw, DateTimeOffset? dueDate, string quote, string locator, string sourceMaterialId, string actor);

    /// <summary>读取本项目的跟进候选；status 为空表示不限状态。</summary>
    IReadOnlyList<FollowUp> ListFollowUps(string projectId, string? status);
}
