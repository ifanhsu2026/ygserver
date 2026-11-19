namespace YGServer.Projects;

/// <summary>
/// 项目要素卡（0.9.5）：从对话产出里"嗅"出来的项目要素，**待人确认**后才落进项目。
///
/// 为什么要有这一层：
/// Agent 跑完一页纸研究，产出里其实已经带着公司名、赛道、轮次、估值、要投金额这些要素，
/// 但它们只躺在文本里 —— 要人再手工誊进台账，誊漏、誊错、誊不动是常态。
/// 所以让 Agent 把要素**主动交上来**，系统先把它们存成一张待确认卡，
/// 人看过、认了，才写进项目；没认的随时丢。
///
/// 三条纪律：
/// ① **要素不等于事实结论** —— 要素卡只是"这次产出里出现了这些字段"，签发权仍在人手里；
/// ② **必须有出处** —— 没有原文选段也没有产出文件的要素不收（无出处不编造）；
/// ③ **只补空字段** —— 关联已有项目时只填空字段，绝不覆盖人已经填好的值。
/// </summary>
public sealed class ProjectFacts : Entity
{
    /// <summary>待确认 / 已落地 / 已丢弃。</summary>
    public const string SPending = "pending";
    public const string SApplied = "applied";
    public const string SDiscarded = "discarded";

    /// <summary>要素卡的来源类型。</summary>
    public const string SourceAgent = "agent";   // Agent 主动调 submit_project_facts 交上来
    public const string SourceSearch = "search"; // 人工检索公司后系统自动开卡
    public const string SourceAuto = "auto";     // 运行收尾兜底自动开卡

    /// <summary>来源类型：agent / search / auto。给人一眼看出这张卡是**谁**开的。</summary>
    public string SourceKind { get; set; } = SourceAgent;

    /// <summary>来源：哪次运行、哪段对话、哪个 Agent 交的。</summary>
    public string SourceRunId { get; set; } = "";
    public string SourceConversationId { get; set; } = "";
    public string SourceAgentId { get; set; } = "";
    /// <summary>产出文件名（一页纸的 HTML / PDF 等），可空但不能与原文选段同时为空。</summary>
    public string SourceArtifact { get; set; } = "";
    /// <summary>原文选段：要素是从哪句话里读出来的。</summary>
    public string SourceQuote { get; set; } = "";

    // ===== 要素字段（口径与台账导入一致：BulkImportService.DefaultMapping） =====

    /// <summary>公司名称。建项目必须有，所以它是必填项。</summary>
    public string CompanyName { get; set; } = "";
    /// <summary>项目名（缺省时用公司名）。</summary>
    public string Name { get; set; } = "";
    public string Sector { get; set; } = "";
    public string Round { get; set; } = "";
    public double RaiseAmount { get; set; }
    public double Valuation { get; set; }
    public string AmountUnit { get; set; } = "万元";
    public string OwnerName { get; set; } = "";
    public string Team { get; set; } = "";
    public string OneLinerOpinion { get; set; } = "";
    public string Description { get; set; } = "";

    // ===== 落地状态 =====

    public string Status { get; set; } = SPending;
    /// <summary>link（补进已有项目）/ create（新建项目）。</summary>
    public string? ApplyMode { get; set; }
    /// <summary>落地到哪个项目。</summary>
    public string? AppliedProjectId { get; set; }
    /// <summary>落地时实际补了哪些字段（给人看"到底改了什么"）。</summary>
    public List<string> FilledFields { get; set; } = new();

    /// <summary>幂等键：同一份产出里的同一批要素重复提交不产生第二张卡。</summary>
    public string IdempotencyKey { get; set; } = "";
}

/// <summary>
/// 项目要素的写入能力（由宿主层实现，工具经 <c>ToolContext.Services</c> 取得）。
///
/// 与 <see cref="IICSink"/> 同一套解环思路：工具在 Projects 层、写入在 Host 层，
/// 直接引用会形成循环依赖，所以把接口下沉到这一层；取不到实现就如实提示不可用。
/// </summary>
public interface IProjectFactsSink
{
    /// <summary>
    /// 提交一张要素卡（待确认）。
    ///
    /// 口径：缺公司名 → 拒绝；没有出处（原文选段与产出文件都空）→ 拒绝；
    /// 金额/估值不是数字 → 拒绝并指明字段；同一幂等键重复提交 → 返回已存在的那张卡。
    /// </summary>
    ProjectFacts Submit(string userId, string? projectId, ProjectFacts facts, string actor);
}
