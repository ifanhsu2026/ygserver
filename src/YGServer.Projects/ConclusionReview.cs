namespace YGServer.Projects;

public static class ConclusionStatus
{
    public const string Resolved = "resolved";
    public const string Partial = "partial";
    public const string Contradicted = "contradicted";
    public const string Unverified = "unverified";

    public static string Label(string status) => status switch
    {
        Resolved => "已解决",
        Partial => "部分支持",
        Contradicted => "有冲突",
        _ => "待核实",
    };
}

public sealed class ConclusionEvidenceLine
{
    public string Id { get; set; } = "";
    public string Direction { get; set; } = "";
    public string Quote { get; set; } = "";
    public string Locator { get; set; } = "";
    public string Url { get; set; } = "";
    public int MaterialVersion { get; set; }
    public DateTimeOffset AddedAt { get; set; }
    public bool AfterThesis { get; set; }
}

public sealed class ConclusionReviewItem
{
    public string ThesisId { get; set; } = "";
    public string Statement { get; set; } = "";
    public string CurrentJudgment { get; set; } = "";
    public string Status { get; set; } = "";
    public string Basis { get; set; } = "";
    public List<ConclusionEvidenceLine> Evidence { get; set; } = new();
}

public sealed class ConclusionReviewReport
{
    public string ProjectId { get; set; } = "";
    public string ProjectName { get; set; } = "";
    public DateTimeOffset GeneratedAt { get; set; }
    public List<ConclusionReviewItem> Items { get; set; } = new();
    public List<string> ChangedThesisIds { get; set; } = new();
    public string CoverageNote { get; set; } = "";
}

public interface IConclusionReview
{
    ConclusionReviewReport Review(string userId, string projectId);
}
