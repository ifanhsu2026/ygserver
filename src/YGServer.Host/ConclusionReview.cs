using YGServer.Infrastructure;
using YGServer.Projects;

namespace YGServer.Host;

public sealed class ConclusionReview : IConclusionReview
{
    private sealed class Snapshot
    {
        public Dictionary<string, string> Statuses { get; set; } = new();
        public DateTimeOffset At { get; set; }
    }

    private const string CSnapshot = "conclusion_snapshot";
    private readonly ProjectAccess _access;
    private readonly SharedStores _shared;
    private readonly SharedResearch _research;

    public ConclusionReview(ProjectAccess access, SharedStores shared, SharedResearch research)
    {
        _access = access; _shared = shared; _research = research;
    }

    public ConclusionReviewReport Review(string userId, string projectId)
    {
        if (!_access.IsShared(projectId)) throw new ArgumentException("结论复核目前用于共享项目");
        var svc = _access.Resolve(userId, projectId) ?? throw new NotFoundException("项目不存在");
        var project = svc.Require(projectId);
        var theses = _research.ListTheses(projectId);
        var evidence = _research.ListEvidence(projectId);
        var report = new ConclusionReviewReport
        {
            ProjectId = projectId,
            ProjectName = project.Name,
            GeneratedAt = DateTimeOffset.UtcNow,
            CoverageNote = "本次复核基于项目命题与证据卡的时间、方向和来源定位；只生成复核建议，不自动修改正式结论。",
        };
        var statuses = new Dictionary<string, string>();

        foreach (var thesis in theses)
        {
            var lines = evidence.Where(e => e.ThesisId == thesis.Id).Select(e => new ConclusionEvidenceLine
            {
                Id = e.Id,
                Direction = e.Direction,
                Quote = e.Quote,
                Locator = e.Locator,
                Url = e.Url,
                MaterialVersion = e.MaterialVersion,
                AddedAt = e.AddedAt,
                AfterThesis = e.AddedAt > thesis.CreatedAt,
            }).ToList();
            var hasRefute = lines.Any(x => x.Direction == "refute");
            var hasLaterSupport = lines.Any(x => x.Direction == "support" && x.AfterThesis);
            var hasSupport = lines.Any(x => x.Direction == "support");
            var status = hasRefute ? ConclusionStatus.Contradicted
                : hasLaterSupport ? ConclusionStatus.Resolved
                : hasSupport ? ConclusionStatus.Partial
                : ConclusionStatus.Unverified;
            statuses[thesis.Id] = status;
            report.Items.Add(new ConclusionReviewItem
            {
                ThesisId = thesis.Id,
                Statement = thesis.Statement,
                CurrentJudgment = thesis.CurrentJudgment,
                Status = status,
                Basis = status switch
                {
                    ConclusionStatus.Contradicted => "存在反驳证据，与支持证据并列，不自动选边",
                    ConclusionStatus.Resolved => "命题建立后有支持性证据跟进",
                    ConclusionStatus.Partial => "仅有命题建立时点或更早的支持证据，无后续跟进",
                    _ => "暂无支持性证据，无法判断进展",
                },
                Evidence = lines,
            });
        }

        var db = _shared.Project(projectId);
        var previous = db.Get<Snapshot>(CSnapshot, "current");
        if (previous != null)
        {
            report.ChangedThesisIds = statuses.Keys.Union(previous.Statuses.Keys)
                .Where(id => !previous.Statuses.TryGetValue(id, out var old) || old != statuses[id])
                .OrderBy(id => id).ToList();
        }
        db.Put(CSnapshot, "current", new Snapshot { Statuses = statuses, At = report.GeneratedAt }, projectId, null, report.GeneratedAt.ToString("yyyyMMddHHmmssfff"));
        return report;
    }
}
