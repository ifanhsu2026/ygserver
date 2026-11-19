using Microsoft.Extensions.DependencyInjection;
using Xunit;
using YGServer.Host;
using YGServer.Kernel;
using YGServer.Infrastructure;
using YGServer.Projects;

namespace YGServer.Tests;

public sealed class ConclusionReviewTests
{
    const string Lead = "11111111-1111-1111-1111-111111111111";
    const string Outsider = "33333333-3333-3333-3333-333333333333";

    sealed class Env : IDisposable
    {
        public TempDir Tmp = new();
        public SharedStores Shared;
        public ProjectAccess Access;
        public SharedProjectAdmin Admin;
        public SharedResearch Research;
        public ConclusionReview Review;

        public Env()
        {
            var paths = new ServerPaths(Tmp.Path);
            Shared = new SharedStores(paths.Data);
            var personal = new ProjectServices(new UserStores(paths.Data), new MaterialExtractor());
            Access = new ProjectAccess(personal, Shared, new MaterialExtractor());
            Admin = new SharedProjectAdmin(Access, Shared, new MaterialExtractor());
            Research = new SharedResearch(Access, Shared);
            Review = new ConclusionReview(Access, Shared, Research);
        }
        public void Dispose() { Shared.Dispose(); Tmp.Dispose(); }
    }

    static (Env e, SharedProjectMeta meta, Thesis thesis) Setup(Env e)
    {
        var team = e.Admin.CreateTeam("投资一部", "admin");
        e.Admin.AddRoster(team.Id, Lead, "lead", "admin");
        var meta = e.Admin.CreateSharedProject(team.Id, "复核公司", "复核公司", "企业服务", "", Lead, Lead, "user:test");
        var thesis = e.Research.CreateThesis(meta.ProjectId, "客户", "头部客户续约率高", ThesisImportance.Normal, Lead, null, null, "run:1");
        return (e, meta, thesis);
    }

    [Fact]
    public void 没有证据是待核实_只有旧支持是部分支持()
    {
        using var e = new Env();
        var (_, meta, thesis) = Setup(e);
        Assert.Equal(ConclusionStatus.Unverified, e.Review.Review(Lead, meta.ProjectId).Items[0].Status);

        e.Research.AddEvidence(meta.ProjectId, thesis.Id, "support", "m1", 1, "text_line.1", "续约率 92%", "2025", "", "run:1");
        thesis.CreatedAt = DateTimeOffset.UtcNow.AddDays(1);
        e.Shared.Project(meta.ProjectId).Put(SharedResearch.CThesis, thesis.Id, thesis, meta.ProjectId, thesis.OwnerUserId, thesis.UpdatedAt.ToString("yyyyMMddHHmmssfff"));
        var report = e.Review.Review(Lead, meta.ProjectId);
        Assert.Equal(ConclusionStatus.Partial, report.Items[0].Status);
    }

    [Fact]
    public void 后续支持才能判已解决()
    {
        using var e = new Env();
        var (_, meta, thesis) = Setup(e);
        e.Research.AddEvidence(meta.ProjectId, thesis.Id, "support", "m1", 1, "text_line.1", "续约率 92%", "2025", "", "run:1");
        var report = e.Review.Review(Lead, meta.ProjectId);
        Assert.Equal(ConclusionStatus.Resolved, report.Items[0].Status);
        Assert.True(report.Items[0].Evidence[0].AfterThesis);
    }

    [Fact]
    public void 反驳与支持并列时不自动选边()
    {
        using var e = new Env();
        var (_, meta, thesis) = Setup(e);
        e.Research.AddEvidence(meta.ProjectId, thesis.Id, "support", "m1", 1, "text_line.1", "续约率 92%", "2025", "", "run:1");
        e.Research.AddEvidence(meta.ProjectId, thesis.Id, "refute", "m2", 1, "text_line.2", "最大客户流失", "2026", "", "run:2");
        var report = e.Review.Review(Lead, meta.ProjectId);
        Assert.Equal(ConclusionStatus.Contradicted, report.Items[0].Status);
        Assert.Equal(2, report.Items[0].Evidence.Count);
    }

    [Fact]
    public void 快照只提示变化且不改正式结论_外部用户不可见()
    {
        using var e = new Env();
        var (_, meta, thesis) = Setup(e);
        Assert.Empty(e.Review.Review(Lead, meta.ProjectId).ChangedThesisIds);
        e.Research.AddEvidence(meta.ProjectId, thesis.Id, "support", "m1", 1, "text_line.1", "续约率 92%", "2025", "", "run:1");
        Assert.Contains(thesis.Id, e.Review.Review(Lead, meta.ProjectId).ChangedThesisIds);
        Assert.Empty(e.Review.Review(Lead, meta.ProjectId).ChangedThesisIds);
        Assert.Equal("", e.Research.GetThesis(meta.ProjectId, thesis.Id)!.CurrentJudgment);
        Assert.Throws<NotFoundException>(() => e.Review.Review(Outsider, meta.ProjectId));
    }

    sealed class Scope(ProjectAccess access) : IProjectScope
    {
        public ProjectService? Resolve(string userId, string projectId) => access.Resolve(userId, projectId);
        public IReadOnlyList<(ProjectService Service, Project Project)> ListVisible(string userId) => access.ListVisible(userId);
    }

    [Fact]
    public async Task Agent工具返回复核状态与证据定位()
    {
        using var e = new Env();
        var (_, meta, thesis) = Setup(e);
        e.Research.AddEvidence(meta.ProjectId, thesis.Id, "support", "m1", 1, "text_line.1", "续约率 92%", "2025", "", "run:1");
        var tool = ProjectTools.Create(new Scope(e.Access)).First(x => x.Name == "review_project_conclusions");
        var services = new ServiceCollection().AddSingleton<IConclusionReview>(e.Review).BuildServiceProvider();
        var result = await tool.ExecuteAsync(new System.Text.Json.Nodes.JsonObject(), new ToolContext { UserId = Lead, ProjectId = meta.ProjectId, RunId = Guid.NewGuid(), WorkspaceRoot = "", RunDir = "", Services = services }, default);
        Assert.True(result.IsSuccess, result.Output);
        Assert.Contains("已解决", result.Output);
        Assert.Contains("text_line.1", result.Output);
    }
}
