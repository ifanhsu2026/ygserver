using System.Text;
using YGServer.Infrastructure;
using YGServer.Projects;

namespace YGServer.Host;

/// <summary>
/// 项目级 KPI 与结项复盘（0.9.2）。
///
/// 方案 §7 的「投后 KPI 和复盘」原本指**组合层**（基金/机构的投后经营指标）。
/// YGServer 没有基金与组合概念（那是瑶光那一侧），硬做组合 KPI 不成立，
/// 所以这里落地成**项目维度**的等价物：
/// - **KPI**：这个项目推进到哪一步、证据够不够、还有什么没收口 —— 回答「这个项目现在什么状态」；
/// - **复盘**：结项时把初筛结论、投委会决议、命题与证据、未决问题与遗留任务汇成一份可导出的复盘 —— 回答「这个项目怎么走到这儿的」。
///
/// 复盘只用已有事实汇总，**不生成新结论** —— 结论仍由人签发。
/// </summary>
public sealed class SharedProjectKpi
{
    private readonly ProjectAccess _access;
    private readonly SharedStores _shared;

    public SharedProjectKpi(ProjectAccess access, SharedStores shared) { _access = access; _shared = shared; }

    /// <summary>项目 KPI（概览卡片用）。</summary>
    public object Kpi(string projectId)
    {
        var svc = _access.SharedService(projectId);
        if (svc == null) return new { };
        var pid = SharedStores.SafeProjectId(projectId);
        var db = _shared.Project(projectId);

        var tasks = svc.List<ProjTask>(ProjectService.CTask, pid);
        var theses = db.List<Thesis>(SharedResearch.CThesis, pid, limit: 500);
        var evidences = db.List<Evidence>(SharedResearch.CEvidence, pid, limit: 2000);
        var proposals = db.List<Proposal>(SharedResearch.CProposal, pid, limit: 500);
        var decisions = db.List<ICDecision>(SharedIC.CDecision, pid, limit: 500);
        var followups = db.List<FollowUp>(SharedFollowUp.CFollowUp, pid, limit: 500);
        var materials = svc.List<Material>(ProjectService.CMaterial, pid).Where(m => !m.Deleted).ToList();
        var screening = svc.List<ScreeningNote>(ProjectService.CScreening, pid);
        var risks = svc.List<RiskFlag>(ProjectService.CRisk, pid);

        return new
        {
            // 阶段与门槛
            stage = svc.Find(pid)?.Stage ?? "",
            stageLabel = Stages.Label(svc.Find(pid)?.Stage ?? ""),
            progress = svc.Progress(pid),
            // 证据覆盖
            evidenceCount = evidences.Count,
            thesisCount = theses.Count,
            thesisByImportance = theses.GroupBy(t => t.Importance)
                .ToDictionary(g => g.Key, g => g.Count()),
            thesisOpen = theses.Count(t => t.Status != "closed"),
            evidenceWithoutThesis = evidences.Count(e => string.IsNullOrEmpty(e.ThesisId)),
            materials = materials.Count,
            materialExtractPending = materials.Count(m => m.ExtractStatus == "pending"),
            materialExtractFailed = materials.Count(m => m.ExtractStatus is "failed" or "ocr_unavailable"),
            // 待办与未收口
            taskOpen = tasks.Count(t => t.Status is not ("完成" or "取消")),
            taskOverdue = tasks.Count(t => t.IsOverdue),
            proposalPending = proposals.Count(p => p.Status == "pending"),
            proposalNeedsReview = proposals.Count(p => p.Status == "needs_review"),
            followupNeedsClarify = followups.Count(f => f.Status == "needsClarify"),
            openBlockingRisks = risks.Count(r => r.IsBlockingOpen),
            // 结论
            screeningCount = screening.Count,
            screeningLatest = screening.Count == 0 ? null : screening.OrderByDescending(s => s.CreatedAt).First().Outcome,
            icDecisionCount = decisions.Count,
            icFrozen = decisions.Count(d => d.IsFrozen),
            icLatestOutcome = decisions.Count == 0 ? null : decisions.OrderByDescending(d => d.FrozenAt ?? d.CreatedAt).First().Outcome,
        };
    }

    /// <summary>
    /// 生成结项复盘（Markdown）：结论回顾、证据基础、未决问题、遗留任务。
    /// 只汇总**已有**记录，不下新结论。
    /// </summary>
    public (string Markdown, object Kpi) Review(string projectId)
    {
        var svc = _access.SharedService(projectId);
        if (svc == null) return ("## 项目复盘\n\n- 项目不存在或无权访问", new { });
        var pid = SharedStores.SafeProjectId(projectId);
        var db = _shared.Project(projectId);
        var p = svc.Find(pid);

        var sb = new StringBuilder();
        sb.AppendLine($"# 项目复盘：{p?.Name ?? ""}");
        if (!string.IsNullOrEmpty(p?.CompanyName)) sb.AppendLine($"\n公司：{p.CompanyName}");
        sb.AppendLine($"阶段：{Stages.Label(p?.Stage ?? "")}｜生成时间：{DateTimeOffset.Now:yyyy-MM-dd HH:mm}");

        // ① 结论回顾
        sb.AppendLine("\n## 一、结论回顾");
        var screening = svc.List<ScreeningNote>(ProjectService.CScreening, pid)
            .OrderByDescending(s => s.CreatedAt).ToList();
        var decisions = db.List<ICDecision>(SharedIC.CDecision, pid, limit: 500)
            .Where(d => d.IsFrozen).OrderByDescending(d => d.FrozenAt).ToList();
        if (screening.Count == 0 && decisions.Count == 0) sb.AppendLine("- 尚无正式结论（初筛记录与投委会决议均为空）");
        foreach (var s in screening) sb.AppendLine($"- 初筛（{s.CreatedAt:yyyy-MM-dd}）：**{s.Outcome}**{(string.IsNullOrEmpty(s.Reason) ? "" : $" —— {s.Reason}")}");
        foreach (var d in decisions) sb.AppendLine($"- 投委会（{(d.FrozenAt ?? d.CreatedAt):yyyy-MM-dd}）：**{d.Outcome}**（{d.FreezeBadge}）");
        foreach (var s in screening.Where(s => s.VerifyQuestions != null && s.VerifyQuestions.Count > 0))
            foreach (var q in s.VerifyQuestions) sb.AppendLine($"  - 待验证：{q}");

        // ② 证据基础
        sb.AppendLine("\n## 二、证据基础");
        var theses = db.List<Thesis>(SharedResearch.CThesis, pid, limit: 500);
        var evidences = db.List<Evidence>(SharedResearch.CEvidence, pid, limit: 2000);
        sb.AppendLine($"命题 {theses.Count} 条（未收口 {theses.Count(t => t.Status != "closed")}），证据 {evidences.Count} 条，资料 {svc.List<Material>(ProjectService.CMaterial, pid).Count(m => !m.Deleted)} 份");
        foreach (var t in theses)
        {
            var es = evidences.Where(e => e.ThesisId == t.Id).ToList();
            var support = es.Count(e => e.Direction == "support");
            var refute = es.Count(e => e.Direction == "refute");
            sb.AppendLine($"- **{t.Statement}**（{ThesisImportance.Label(t.Importance)}，支持 {support} / 反驳 {refute}）"
                + (string.IsNullOrEmpty(t.CurrentJudgment) ? " 尚无判断" : $" → {t.CurrentJudgment}"));
        }
        if (evidences.Count(e => string.IsNullOrEmpty(e.ThesisId)) > 0)
            sb.AppendLine($"- 另有 {evidences.Count(e => string.IsNullOrEmpty(e.ThesisId))} 条证据未归入命题");

        // ③ 未决问题
        sb.AppendLine("\n## 三、未决问题");
        var pendingProposals = db.List<Proposal>(SharedResearch.CProposal, pid, limit: 500).Where(x => x.Status is "pending" or "needs_review").ToList();
        var needClarify = db.List<FollowUp>(SharedFollowUp.CFollowUp, pid, limit: 500).Where(f => f.Status == "needsClarify").ToList();
        var openRisks = svc.List<RiskFlag>(ProjectService.CRisk, pid).Where(r => r.IsBlockingOpen).ToList();
        if (pendingProposals.Count == 0 && needClarify.Count == 0 && openRisks.Count == 0) sb.AppendLine("- （无）");
        foreach (var pr in pendingProposals) sb.AppendLine($"- 待确认提案：{pr.Preview}");
        foreach (var f in needClarify) sb.AppendLine($"- 待澄清跟进：{f.Title}");
        foreach (var r in openRisks) sb.AppendLine($"- 阻断类红旗（{r.Category}）：{r.Description}");

        // ④ 遗留任务
        sb.AppendLine("\n## 四、遗留任务");
        var openTasks = svc.List<ProjTask>(ProjectService.CTask, pid).Where(t => t.Status is not ("完成" or "取消")).ToList();
        if (openTasks.Count == 0) sb.AppendLine("- （无）");
        foreach (var t in openTasks)
        {
            var who = string.IsNullOrWhiteSpace(t.AssigneeName) ? "责任人待确认" : t.AssigneeName;
            var due = t.DueDate is { } dd ? $"，截止 {dd:yyyy-MM-dd}" : "";
            var late = t.IsOverdue ? "，**已逾期**" : "";
            sb.AppendLine($"- {t.Title}（{who}{due}{late}）");
        }

        return (sb.ToString(), Kpi(projectId));
    }
}
