using System.Text;
using System.Text.Json.Nodes;
using YGServer.Kernel;

namespace YGServer.Projects;

sealed class ConclusionReviewTool(IProjectScope scope) : ITool
{
    public string Name => "review_project_conclusions";
    public string Description => "按项目复核命题：给出已解决/部分支持/有冲突/待核实及证据定位。只有命题建立后的支持证据才能判已解决；反驳与支持并列，不自动选边，也不修改正式结论。";
    public JsonObject Schema => ProjectTools.WithPid(ToolArgs.Schema(null));
    public ToolCategory Category => ToolCategory.ReadOnly;

    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        var (_, pid, error) = ProjectTools.Resolve(scope, a, c);
        if (error != null) return Task.FromResult(error);
        if (c.Services?.GetService(typeof(IConclusionReview)) is not IConclusionReview review)
            return Task.FromResult(ToolResult.Fail("当前环境未启用结论复核", "unavailable"));
        try
        {
            var report = review.Review(c.UserId, pid);
            var sb = new StringBuilder();
            sb.AppendLine($"结论复核：{report.ProjectName}（{report.GeneratedAt:yyyy-MM-dd HH:mm}）");
            if (report.ChangedThesisIds.Count > 0) sb.AppendLine($"自上次复核发生变化：{report.ChangedThesisIds.Count} 项");
            if (report.Items.Count == 0) sb.AppendLine("该项目暂无命题，无结论可复核。");
            foreach (var item in report.Items)
            {
                sb.AppendLine($"\n## {item.Statement} —— {ConclusionStatus.Label(item.Status)}");
                sb.AppendLine($"当前判断：{(string.IsNullOrWhiteSpace(item.CurrentJudgment) ? "（未填写）" : item.CurrentJudgment)}");
                sb.AppendLine($"判定依据：{item.Basis}");
                foreach (var line in item.Evidence)
                {
                    sb.AppendLine($"- [{line.Direction}]{(line.AfterThesis ? "（后续）" : "（命题当时点）")} {line.Quote}｜定位：{line.Locator}｜版本：v{line.MaterialVersion}");
                }
            }
            sb.AppendLine("\n覆盖说明：" + report.CoverageNote);
            return Task.FromResult(ToolResult.Ok(sb.ToString()));
        }
        catch (NotFoundException) { return Task.FromResult(ToolResult.Fail("项目不存在或无权访问", "not_found")); }
        catch (Exception e) { return Task.FromResult(ToolResult.Fail("结论复核失败：" + e.Message, "review_failed")); }
    }
}
