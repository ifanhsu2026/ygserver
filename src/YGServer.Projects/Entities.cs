namespace YGServer.Projects;

public static class Stages
{
    public const string Sourcing = "sourcing", Screening = "screening", InternalPitch = "internalPitch", Diligence = "diligence", Ic = "ic",
        Closing = "closing", Invested = "invested", PostInvestment = "postInvestment", Review = "review",
        Observing = "observing", Rejected = "rejected", Archived = "archived";

    public static readonly string[] Pipeline = { Sourcing, Screening, InternalPitch, Diligence, Ic, Closing, Invested, PostInvestment, Review };

    public static readonly Dictionary<string, string> Labels = new()
    {
        [Sourcing] = "线索", [Screening] = "初筛", [InternalPitch] = "立项", [Diligence] = "尽调", [Ic] = "投委会", [Closing] = "TS/交割",
        [Invested] = "已投", [PostInvestment] = "投后", [Review] = "复盘", [Observing] = "观察", [Rejected] = "拒绝", [Archived] = "归档",
        ["planning"] = "计划中", ["active"] = "进行中", ["paused"] = "已暂停", ["completed"] = "已完成", ["cancelled"] = "已取消",
    };
    public static string Label(string s) => Labels.GetValueOrDefault(s, s);
}

public abstract class ChildEntity : Entity
{
    public string ProjectId { get; set; } = "";
}

public abstract class Entity
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>user:&lt;id&gt; 或 run:&lt;id&gt;</summary>
    public string CreatedBy { get; set; } = "";
    public int Version { get; set; } = 1;
}

public sealed class Project : Entity
{
    public string Name { get; set; } = "";
    public string Template { get; set; } = "venture-standard";
    public int TemplateVersion { get; set; } = 1;
    public string Stage { get; set; } = Stages.Sourcing;
    public string Priority { get; set; } = "medium";
    public string CompanyName { get; set; } = "";
    public string Sector { get; set; } = "";
    public string Round { get; set; } = "";
    public double RaiseAmount { get; set; }
    public double Valuation { get; set; }
    public string AmountUnit { get; set; } = "万元";
    public string OwnerName { get; set; } = "";
    public string Team { get; set; } = "";
    public string Description { get; set; } = "";
    public string OneLinerOpinion { get; set; } = "";
    public List<string> SupportPoints { get; set; } = new();
    public List<string> OpposePoints { get; set; } = new();
    public string NextStep { get; set; } = "";
    public DateTimeOffset? NextStepDue { get; set; }
    public string StageNote { get; set; } = "";
    public List<string> Tags { get; set; } = new();
    public DateTimeOffset? StartDate { get; set; }
    public DateTimeOffset? DueDate { get; set; }
}

public sealed class ScreeningNote : ChildEntity
{
    /// 推进 / 观察 / 拒绝
    public string Outcome { get; set; } = "观察";
    public string Reason { get; set; } = "";
    public List<string> VerifyQuestions { get; set; } = new();
    public Dictionary<string, int> Dimensions { get; set; } = new();
    public double Confidence { get; set; } = 0.5;
    public List<string> MeetingQuestions { get; set; } = new();
    public double StrategyFit { get; set; } = 0.5;
}

public sealed class ICResolution : ChildEntity
{
    /// 通过 / 条件通过 / 否决 / 暂缓
    public string Outcome { get; set; } = "暂缓";
    public DateTimeOffset? Date { get; set; }
    public string Conditions { get; set; } = "";
    public string? MaterialId { get; set; }
}

public sealed class Material : ChildEntity
{
    public string Title { get; set; } = "";
    public string FileName { get; set; } = "";
    public string Category { get; set; } = "其他";
    public string GroupId { get; set; } = Guid.NewGuid().ToString();
    public int DocVersion { get; set; } = 1;
    public string Sha256 { get; set; } = "";
    public long Size { get; set; }
    public string Mime { get; set; } = "";
    public string RelPath { get; set; } = "";
    /// pending / done / empty / failed / ocr_unavailable
    public string ExtractStatus { get; set; } = "pending";
    /// 本资料的定位种类：pdf_page / docx_para / xlsx_row / pptx_slide / text_line。
    /// 空串 = 旧资料（抽取于定位能力上线前），界面须显示「旧资料无定位」，不得假装有坐标。
    public string LocatorKind { get; set; } = "";
    public int ExtractedChars { get; set; }
    public bool Signed { get; set; }
    public string Note { get; set; } = "";
    public bool Deleted { get; set; }
}

public sealed class ProjTask : ChildEntity
{
    public string Title { get; set; } = "";
    public string Area { get; set; } = "";
    /// 紧急 / 高 / 普通 / 低
    public string Priority { get; set; } = "普通";
    /// 待办 / 进行中 / 阻塞 / 完成 / 取消
    public string Status { get; set; } = "待办";
    public string AssigneeName { get; set; } = "";
    public DateTimeOffset? DueDate { get; set; }
    public string Conclusion { get; set; } = "";
    public List<string> MaterialIds { get; set; } = new();
    public bool IsOverdue => DueDate is { } d && d < DateTimeOffset.UtcNow && Status is not ("完成" or "取消");
}

public sealed class Milestone : ChildEntity
{
    public string Title { get; set; } = "";
    public DateTimeOffset DueDate { get; set; }
    /// 待开始 / 进行中 / 已完成 / 已逾期
    public string Status { get; set; } = "待开始";
    public DateTimeOffset? CompletedAt { get; set; }
    public bool IsOverdue => Status != "已完成" && DueDate < DateTimeOffset.UtcNow;
}

public sealed class WorkLog : ChildEntity
{
    public string Title { get; set; } = "";
    public string Content { get; set; } = "";
    public List<string> Tags { get; set; } = new();
    /// user / agent
    public string Source { get; set; } = "user";
    public string? RunId { get; set; }
}

public static class RiskCategories
{
    public static readonly string[] Blocking = { "严重IP", "诚信", "股权", "客户真实性", "监管", "资金缺口", "技术不可复现" };
    public static readonly string[] All = Blocking.Append("其他").ToArray();
}

public sealed class RiskFlag : ChildEntity
{
    /// 严重 / 高 / 中 / 低
    public string Severity { get; set; } = "中";
    public string Category { get; set; } = "其他";
    public string Description { get; set; } = "";
    /// 未处理 / 已处理 / 已知悉接受
    public string Status { get; set; } = "未处理";
    public string ResolvedNote { get; set; } = "";
    public bool IsBlockingOpen => Status == "未处理" && Array.IndexOf(RiskCategories.Blocking, Category) >= 0;
}

public sealed class Report : ChildEntity
{
    public string Title { get; set; } = "";
    public string Content { get; set; } = "";
    public string Summary { get; set; } = "";
    public string ProgressSnapshot { get; set; } = "";
    public List<string> Risks { get; set; } = new();
    public List<string> Recommendations { get; set; } = new();
    public string GeneratedBy { get; set; } = "";
    public string? FileRef { get; set; }
}

public sealed class AuditEvent : ChildEntity
{
    public string Actor { get; set; } = "";
    public string Action { get; set; } = "";
    public string EntityType { get; set; } = "";
    public string EntityId { get; set; } = "";
    public string Detail { get; set; } = "";
    public string? RunId { get; set; }
}

public sealed class TeamMember : Entity
{
    public string Name { get; set; } = "";
    public string Team { get; set; } = "";
    public string Title { get; set; } = "";
    public bool Active { get; set; } = true;
}
