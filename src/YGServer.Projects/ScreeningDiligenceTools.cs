using System.Text;
using System.Text.Json.Nodes;
using YGServer.Kernel;

namespace YGServer.Projects;

sealed class SubmitScreeningAssessmentTool(IProjectScope scope) : ITool
{
    public string Name => "submit_screening_assessment";
    public string Description => "提交七维初筛评估到待审区：七维 0–5 分、置信度、验证问题、会面问题与策略匹配。只生成提案，不替团队长签发正式结论，不合成单一总分。";
    public JsonObject Schema => ProjectTools.WithPid(ToolArgs.Schema(new[] { "outcome" },
        ("outcome", "string", "建议结论：推进 / 观察 / 拒绝"),
        ("reason", "string", "结论理由与主要反方风险"),
        ("dimensions", "object", "七维评分：strategyFit/market/team/productTech/commercialization/valuationReturn/verifiability，均 0–5"),
        ("confidence", "number", "证据置信度 0–1"),
        ("strategyFit", "number", "策略匹配度 0–1"),
        ("verifyQuestions", "array", "后续验证问题列表"),
        ("meetingQuestions", "array", "会面与访谈问题列表"),
        ("evidenceCoverage", "string", "证据覆盖说明")));
    public ToolCategory Category => ToolCategory.WorkspaceWrite;

    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        var (_, pid, error) = ProjectTools.Resolve(scope, a, c);
        if (error != null) return Task.FromResult(error);
        if (c.Services?.GetService(typeof(IResearchSink)) is not IResearchSink sink)
            return Task.FromResult(ToolResult.Fail("当前环境未启用初筛评估", "unavailable"));
        var outcome = ToolArgs.Str(a, "outcome", "观察");
        if (outcome is not ("推进" or "观察" or "拒绝")) return Task.FromResult(ToolResult.Fail("结论只能是 推进/观察/拒绝", "invalid_arguments"));
        if (a["dimensions"] is not JsonObject dims || !dims.All(kv => ScreeningDimensions.All.Contains(kv.Key) && kv.Value is JsonValue v && v.TryGetValue<int>(out var score) && score is >= 0 and <= 5))
            return Task.FromResult(ToolResult.Fail("dimensions 必须是七维 0–5 分", "invalid_arguments"));
        // 七维必须**齐全**：缺维若按 0 分计入均分，只填一维（5 分）会被算成 5/7 → 误判「拒绝」，
        // 把「没填」当成「很差」，直接影响投决判断。
        var missing = ScreeningDimensions.All.Where(k => !dims.ContainsKey(k)).ToList();
        if (missing.Count > 0)
            return Task.FromResult(ToolResult.Fail($"dimensions 缺 {string.Join("、", missing.Select(ScreeningDimensions.Label))}：七维必须齐全，不允许用缺维的默认值拉低结论", "invalid_arguments"));
        var confidence = a["confidence"] is JsonValue cv && cv.TryGetValue<double>(out var cd) ? cd : 0.5;
        var fit = a["strategyFit"] is JsonValue fv && fv.TryGetValue<double>(out var fd) ? fd : 0.5;
        if (confidence is < 0 or > 1 || fit is < 0 or > 1) return Task.FromResult(ToolResult.Fail("confidence 与 strategyFit 必须为 0–1", "invalid_arguments"));
        static JsonArray Strings(JsonNode? node) => node is JsonArray arr ? new JsonArray(arr.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).Select(x => (JsonNode)x).ToArray()) : new JsonArray();
        var reason = ToolArgs.Str(a, "reason");
        var payload = new JsonObject
        {
            ["conclusion"] = outcome,
            ["recommendation"] = outcome,
            ["rationale"] = reason,
            ["dimensions"] = dims.DeepClone(),
            ["confidence"] = confidence,
            ["strategyFit"] = fit,
            ["meetingQuestions"] = Strings(a["meetingQuestions"]),
            ["keyUnknowns"] = string.Join("\n", Strings(a["verifyQuestions"]).Select(x => x?.ToString() ?? "")),
            ["evidenceCoverage"] = ToolArgs.Str(a, "evidenceCoverage"),
        };
        var proposal = sink.SubmitProposal(pid, "screening", payload.ToJsonString(), $"七维初筛：{outcome}｜{reason}", 0, ProjectTools.Actor(c), c.RunId.ToString());
        ProjectTools.Receipt(c, "submit_screening_assessment", pid, $"已提交七维初筛提案：{outcome}（待团队长签发）");
        return Task.FromResult(ToolResult.Ok($"已提交七维初筛提案（{outcome}），提案 ID={proposal.Id}。待团队长签发后才成为正式初筛记录。"));
    }
}

sealed class GetDiligenceMatrixTool(IProjectScope scope) : ITool
{
    public string Name => "get_diligence_matrix";
    public string Description => "读取项目十领域尽调矩阵：资料、证据、OCR 待处理、未结任务、逾期、阻断与缺失检查项。";
    public JsonObject Schema => ProjectTools.WithPid(ToolArgs.Schema(null));
    public ToolCategory Category => ToolCategory.ReadOnly;

    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        var (_, pid, error) = ProjectTools.Resolve(scope, a, c);
        if (error != null) return Task.FromResult(error);
        if (c.Services?.GetService(typeof(IDiligenceMatrix)) is not IDiligenceMatrix matrix)
            return Task.FromResult(ToolResult.Fail("当前环境未启用尽调矩阵", "unavailable"));
        var report = matrix.Get(c.UserId, pid);
        var sb = new StringBuilder();
        sb.AppendLine($"尽调矩阵：{report.ProjectName}｜已覆盖 {report.CoveredAreas}/10 领域｜缺失 {report.MissingAreas}｜阻断 {report.BlockingRisks}｜逾期 {report.OverdueTasks}");
        foreach (var area in report.Areas)
        {
            sb.AppendLine($"\n{area.Area}：资料 {area.MaterialCount}｜证据 {area.EvidenceCount}｜未结任务 {area.OpenTaskCount}｜逾期 {area.OverdueTaskCount}｜阻断 {area.BlockingRiskCount}｜需 OCR {area.OcrUnavailableCount}");
            if (area.MissingChecklist.Count > 0) sb.AppendLine("  缺失：" + string.Join("、", area.MissingChecklist));
        }
        return Task.FromResult(ToolResult.Ok(sb.ToString()));
    }
}

sealed class GenerateDiligenceTasksTool(IProjectScope scope) : ITool
{
    public string Name => "generate_diligence_tasks";
    public string Description => "按十领域尽调模板生成缺失检查任务，可选择 areas；已有同名任务自动去重。";
    public JsonObject Schema => ProjectTools.WithPid(ToolArgs.Schema(null,
        ("areas", "array", "只生成指定领域，默认全部缺失领域")));
    public ToolCategory Category => ToolCategory.WorkspaceWrite;

    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        var (svc, pid, error) = ProjectTools.Resolve(scope, a, c);
        if (error != null) return Task.FromResult(error);
        var areas = a["areas"] is JsonArray arr ? arr.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToList() : null;
        var created = svc!.GenerateDiligenceTasks(pid, ProjectTools.Actor(c), areas);
        ProjectTools.Receipt(c, "generate_diligence_tasks", pid, $"按尽调模板新增 {created.Count} 项任务");
        return Task.FromResult(ToolResult.Ok($"已按尽调模板新增 {created.Count} 项任务（同名任务已自动去重）。"));
    }
}
