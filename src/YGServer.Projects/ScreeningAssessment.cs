namespace YGServer.Projects;

public static class ScreeningDimensions
{
    public const string StrategyFit = "strategyFit";
    public const string Market = "market";
    public const string Team = "team";
    public const string ProductTech = "productTech";
    public const string Commercialization = "commercialization";
    public const string ValuationReturn = "valuationReturn";
    public const string Verifiability = "verifiability";

    public static readonly string[] All = { StrategyFit, Market, Team, ProductTech, Commercialization, ValuationReturn, Verifiability };

    public static string Label(string key) => key switch
    {
        StrategyFit => "策略匹配",
        Market => "市场空间",
        Team => "团队",
        ProductTech => "产品技术",
        Commercialization => "商业化",
        ValuationReturn => "估值回报",
        Verifiability => "可验证性",
        _ => key,
    };
}

public sealed class ScreeningEvaluation
{
    public string SuggestedOutcome { get; set; } = "观察";
    public bool GatePassed { get; set; }
    public List<string> LowDimensions { get; set; } = new();
    public List<string> BlockingRedFlags { get; set; } = new();
    /// <summary>未填的维度（七维必须齐全才有结论）。为空表示维度齐全。</summary>
    public List<string> MissingDimensions { get; set; } = new();
    [System.Text.Json.Serialization.JsonIgnore]
    public double AverageScore { get; set; }

    public static ScreeningEvaluation Evaluate(ScreeningNote note, IEnumerable<RiskFlag> risks)
    {
        var blocking = risks.Where(r => r.IsBlockingOpen).Select(r => r.Category).Distinct().ToList();
        var scores = ScreeningDimensions.All.Select(k => note.Dimensions.TryGetValue(k, out var v) ? v : 0).ToList();
        var average = scores.Average();
        // 七维是否齐全。**不齐全不给结论** —— 缺维若按 0 分计入均分，
        // 只填一维（5 分）会被算成 5/7=0.71 → 误判「拒绝」，把「没填」当成「很差」。
        // 这类静默的默认值会直接影响投决判断，必须显式暴露为「维度不全」。
        var missing = ScreeningDimensions.All.Where(k => !note.Dimensions.ContainsKey(k)).ToList();
        var complete = missing.Count == 0;
        return new ScreeningEvaluation
        {
            // 维度不全时不给建议结论（宁可空着，也不要给一个被默认值污染的结论）
            SuggestedOutcome = !complete ? "" : blocking.Count > 0 ? "观察" : average >= 2.5 ? "推进" : average >= 1.5 ? "观察" : "拒绝",
            GatePassed = blocking.Count == 0,
            // 低维清单只看**已填**的维度：把没填的维度列成短板会误导人
            LowDimensions = complete
                ? ScreeningDimensions.All.Where(k => (note.Dimensions.TryGetValue(k, out var v) ? v : 0) <= 2).ToList()
                : ScreeningDimensions.All.Where(k => note.Dimensions.TryGetValue(k, out var v) && v <= 2).ToList(),
            BlockingRedFlags = blocking,
            AverageScore = complete ? average : 0,
            MissingDimensions = missing,
        };
    }
}

public sealed class DiligenceAreaStat
{
    public string Area { get; set; } = "";
    public int MaterialCount { get; set; }
    public int EvidenceCount { get; set; }
    public int ExtractPendingCount { get; set; }
    public int OcrUnavailableCount { get; set; }
    public int OpenTaskCount { get; set; }
    public int OverdueTaskCount { get; set; }
    public int BlockingRiskCount { get; set; }
    public List<string> MissingChecklist { get; set; } = new();
    public bool Covered => MaterialCount > 0;
}

public sealed class DiligenceMatrixReport
{
    public string ProjectId { get; set; } = "";
    public string ProjectName { get; set; } = "";
    public List<DiligenceAreaStat> Areas { get; set; } = new();
    public int CoveredAreas { get; set; }
    public int MissingAreas { get; set; }
    public int OpenTasks { get; set; }
    public int OverdueTasks { get; set; }
    public int BlockingRisks { get; set; }
    public int OcrUnavailableMaterials { get; set; }
}

public interface IDiligenceMatrix
{
    DiligenceMatrixReport Get(string userId, string projectId);
}
