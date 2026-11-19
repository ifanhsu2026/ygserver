namespace YGServer.Projects;

public sealed record Transition(string From, string To, bool RequiresReason);

public sealed record StageCheck(bool Allowed, List<string> Reasons)
{
    public static StageCheck Ok() => new(true, new());
}

/// <summary>阶段状态机（源自瑶光 VentureWorkflow.transitions，24 条合法转换）。</summary>
public static class VentureWorkflow
{
    public static readonly IReadOnlyList<Transition> Transitions = new List<Transition>
    {
        new(Stages.Sourcing, Stages.Screening, false), new(Stages.Screening, Stages.InternalPitch, false), new(Stages.InternalPitch, Stages.Diligence, false),
        new(Stages.Diligence, Stages.Ic, false), new(Stages.Ic, Stages.Closing, false), new(Stages.Closing, Stages.Invested, false),
        new(Stages.Invested, Stages.PostInvestment, false), new(Stages.PostInvestment, Stages.Review, false),
        new(Stages.Sourcing, Stages.Observing, false), new(Stages.Screening, Stages.Observing, false), new(Stages.InternalPitch, Stages.Observing, false),
        new(Stages.Diligence, Stages.Observing, false), new(Stages.Ic, Stages.Observing, false),
        new(Stages.Screening, Stages.Rejected, true), new(Stages.InternalPitch, Stages.Rejected, true), new(Stages.Diligence, Stages.Rejected, true),
        new(Stages.Ic, Stages.Rejected, true), new(Stages.Closing, Stages.Rejected, true),
        new(Stages.Observing, Stages.Screening, false), new(Stages.Observing, Stages.Rejected, true),
        new(Stages.Sourcing, Stages.Archived, false), new(Stages.Screening, Stages.Archived, false), new(Stages.Observing, Stages.Archived, false), new(Stages.Rejected, Stages.Archived, false),
    };

    public static Transition? Find(string from, string to) => Transitions.FirstOrDefault(t => t.From == from && t.To == to);
    public static IEnumerable<string> Targets(string from) => Transitions.Where(t => t.From == from).Select(t => t.To);
}

/// <summary>通用模板：状态可自由切换。</summary>
public static class GeneralWorkflow
{
    public static readonly string[] Statuses = { "planning", "active", "paused", "completed", "cancelled" };
}

/// <summary>标准版门槛：只依赖标准版自有数据（PRD §6.2）。</summary>
public static class StageGates
{
    public static StageCheck Evaluate(Project p, string to, string reason, ProjectData d)
    {
        var reasons = new List<string>();
        if (p.Template == "general")
        {
            if (Array.IndexOf(GeneralWorkflow.Statuses, to) < 0) reasons.Add($"未知状态：{to}");
            return new(reasons.Count == 0, reasons);
        }
        var rule = VentureWorkflow.Find(p.Stage, to);
        if (rule == null) { reasons.Add($"不允许的阶段转换：{Stages.Label(p.Stage)} → {Stages.Label(to)}"); return new(false, reasons); }
        if (rule.RequiresReason && string.IsNullOrWhiteSpace(reason)) reasons.Add($"转换到「{Stages.Label(to)}」必须填写原因");

        var blocking = d.Risks.Where(r => r.IsBlockingOpen).ToList();
        string BlockList() => string.Join("、", blocking.Select(r => $"{r.Category}：{PromptTrim(r.Description)}"));

        switch (p.Stage, to)
        {
            case (Stages.Screening, Stages.InternalPitch):
                if (!d.Screenings.Any(s => s.Outcome == "推进" && !string.IsNullOrWhiteSpace(s.Reason)))
                    reasons.Add("需要一条结论为「推进」且填写了理由的初筛记录");
                if (blocking.Count > 0) reasons.Add("存在未处理的阻断类红旗：" + BlockList());
                break;
            case (Stages.InternalPitch, Stages.Diligence):
                if (string.IsNullOrWhiteSpace(p.OneLinerOpinion)) reasons.Add("需要填写一句话观点");
                if (p.SupportPoints.Count(x => !string.IsNullOrWhiteSpace(x)) < 1) reasons.Add("需要至少 1 条支持论据");
                if (p.OpposePoints.Count(x => !string.IsNullOrWhiteSpace(x)) < 1) reasons.Add("需要至少 1 条反对理由");
                break;
            case (Stages.Diligence, Stages.Ic):
                if (!d.Materials.Any(m => !m.Deleted)) reasons.Add("资料库需要至少 1 份文档");
                if (blocking.Count > 0) reasons.Add("存在未处理的阻断类红旗：" + BlockList());
                var urgent = d.Tasks.Where(t => t.Priority == "紧急" && t.Status is not ("完成" or "取消")).ToList();
                if (urgent.Count > 0) reasons.Add("紧急尽调任务未全部关闭：" + string.Join("、", urgent.Select(t => t.Title)));
                break;
            case (Stages.Ic, Stages.Closing):
                var ic = d.IcResolutions.Where(r => r.Outcome is "通过" or "条件通过" && r.Date != null).ToList();
                if (ic.Count == 0) reasons.Add("需要一条结果为「通过/条件通过」且有日期的投委会决议");
                else if (!ic.Any(r => !string.IsNullOrEmpty(r.MaterialId) && d.Materials.Any(m => m.Id == r.MaterialId && !m.Deleted)))
                    reasons.Add("投委会决议需要关联一份决议材料");
                break;
            case (Stages.Closing, Stages.Invested):
                if (!d.Materials.Any(m => !m.Deleted && m.Category == "交易文件" && m.Signed)) reasons.Add("资料库「交易文件」分类下需要至少一份标记为「已签署」的文档");
                break;
        }
        return new(reasons.Count == 0, reasons);
    }

    private static string PromptTrim(string s) => s.Length <= 30 ? s : s[..30] + "…";
}

public sealed class ProjectData
{
    public List<RiskFlag> Risks { get; init; } = new();
    public List<ScreeningNote> Screenings { get; init; } = new();
    public List<ICResolution> IcResolutions { get; init; } = new();
    public List<Material> Materials { get; init; } = new();
    public List<ProjTask> Tasks { get; init; } = new();
}

public static class Templates
{
    public static readonly string[] AmountUnits = { "万元", "元", "百万", "亿", "万美元", "百万美元" };
    public static readonly string[] MaterialCategories = { "团队", "市场", "产品", "技术", "客户", "财务", "法务", "股权", "合规", "估值", "交易文件", "其他" };
    public static readonly string[] Priorities = { "low", "medium", "high", "urgent" };

    /// <summary>尽调清单模板（源自 DiligenceArea.template）。</summary>
    public static readonly Dictionary<string, string[]> DiligenceTemplate = new()
    {
        ["团队"] = new[] { "创始人背景调查", "核心团队履历核验", "期权池与激励核对" },
        ["市场"] = new[] { "市场规模测算复核", "竞品对标分析", "上下游访谈" },
        ["产品"] = new[] { "产品演示与试用", "路线图评审", "客户使用数据抽样" },
        ["技术"] = new[] { "技术架构评审", "代码/专利核查", "可复现性验证" },
        ["客户"] = new[] { "客户访谈 3+", "客户续约与流失分析", "渠道真实性核验" },
        ["财务"] = new[] { "三年报表核验", "收入确认政策审查", "现金流模型复核" },
        ["法务"] = new[] { "重大合同审阅", "诉讼与处罚检索", "知识产权归属核查" },
        ["股权"] = new[] { "股权结构穿透", "代持与对赌条款核查", "历史融资文件审阅" },
        ["合规"] = new[] { "牌照与资质核验", "数据合规审查", "监管变化影响评估" },
        ["估值"] = new[] { "可比公司估值", "回报情景测算", "条款清单复核" },
    };

    /// <summary>Agent 可写字段白名单。阶段字段只能走 request_stage_change。</summary>
    public static readonly HashSet<string> AgentWritable = new()
    {
        "oneLinerOpinion", "nextStep", "nextStepDue", "sector", "round", "stageNote", "supportPoints", "opposePoints",
        "description", "tags", "priority", "ownerName", "team", "companyName",
    };
}
