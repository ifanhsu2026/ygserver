using YGServer.Projects;

namespace YGServer.Host;

public sealed class DiligenceMatrix : IDiligenceMatrix
{
    private readonly ProjectAccess _access;
    private readonly SharedResearch _research;

    public DiligenceMatrix(ProjectAccess access, SharedResearch research) { _access = access; _research = research; }

    public DiligenceMatrixReport Get(string userId, string projectId)
    {
        var svc = _access.Resolve(userId, projectId) ?? throw new NotFoundException("项目不存在");
        var project = svc.Require(projectId);
        var materials = svc.List<Material>(ProjectService.CMaterial, projectId).Where(m => !m.Deleted).ToList();
        var tasks = svc.List<ProjTask>(ProjectService.CTask, projectId).ToList();
        var risks = svc.List<RiskFlag>(ProjectService.CRisk, projectId).ToList();
        IReadOnlyList<Evidence> evidence = _access.IsShared(projectId) ? _research.ListEvidence(projectId) : Array.Empty<Evidence>();
        var taskTitles = tasks.Select(t => t.Title).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var report = new DiligenceMatrixReport
        {
            ProjectId = projectId,
            ProjectName = project.Name,
            OpenTasks = tasks.Count(t => t.Status is not ("完成" or "取消")),
            OverdueTasks = tasks.Count(t => t.IsOverdue),
            BlockingRisks = risks.Count(r => r.IsBlockingOpen),
            OcrUnavailableMaterials = materials.Count(m => m.ExtractStatus == "ocr_unavailable"),
        };

        foreach (var (area, checklist) in Templates.DiligenceTemplate)
        {
            var docs = materials.Where(m => m.Category == area).ToList();
            var ids = docs.Select(m => m.Id).ToHashSet();
            var areaTasks = tasks.Where(t => t.Area == area).ToList();
            report.Areas.Add(new DiligenceAreaStat
            {
                Area = area,
                MaterialCount = docs.Count,
                EvidenceCount = evidence.Count(e => ids.Contains(e.MaterialId)),
                ExtractPendingCount = docs.Count(m => m.ExtractStatus == "pending"),
                OcrUnavailableCount = docs.Count(m => m.ExtractStatus == "ocr_unavailable"),
                OpenTaskCount = areaTasks.Count(t => t.Status is not ("完成" or "取消")),
                OverdueTaskCount = areaTasks.Count(t => t.IsOverdue),
                BlockingRiskCount = risks.Count(r => r.IsBlockingOpen && (r.Category == area || r.Description.Contains(area, StringComparison.OrdinalIgnoreCase))),
                MissingChecklist = checklist.Where(title => !taskTitles.Contains(title)).ToList(),
            });
        }
        report.CoveredAreas = report.Areas.Count(a => a.Covered);
        report.MissingAreas = report.Areas.Count - report.CoveredAreas;
        return report;
    }
}
