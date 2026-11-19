using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using YGServer.Host;
using YGServer.Infrastructure;
using YGServer.Kernel;
using YGServer.Projects;

namespace YGServer.Tests;

public sealed class ScreeningDiligenceTests
{
    const string Lead = "11111111-1111-1111-1111-111111111111";
    const string Outsider = "33333333-3333-3333-3333-333333333333";

    sealed class Env : IDisposable
    {
        public TempDir Tmp = new();
        public UserStores Users;
        public SharedStores Shared;
        public ProjectServices Personal;
        public ProjectAccess Access;
        public SharedProjectAdmin Admin;
        public SharedResearch Research;
        public DiligenceMatrix Matrix;

        public Env()
        {
            var paths = new ServerPaths(Tmp.Path);
            Users = new UserStores(paths.Data);
            Shared = new SharedStores(paths.Data);
            Personal = new ProjectServices(Users, new MaterialExtractor());
            Access = new ProjectAccess(Personal, Shared, new MaterialExtractor());
            Admin = new SharedProjectAdmin(Access, Shared, new MaterialExtractor());
            Research = new SharedResearch(Access, Shared);
            Matrix = new DiligenceMatrix(Access, Research);
        }
        public void Dispose() { Shared.Dispose(); Users.Dispose(); Tmp.Dispose(); }
    }

    static SharedProjectMeta SharedProject(Env e)
    {
        var team = e.Admin.CreateTeam("投资一部", "admin");
        e.Admin.AddRoster(team.Id, Lead, "lead", "admin");
        return e.Admin.CreateSharedProject(team.Id, "初筛公司", "初筛公司", "企业服务", "", Lead, Lead, "user:test");
    }

    [Fact]
    public void 七维评分给建议但不合成单一总分()
    {
        var note = new ScreeningNote { Dimensions = ScreeningDimensions.All.ToDictionary(k => k, _ => 5) };
        var advance = ScreeningEvaluation.Evaluate(note, Array.Empty<RiskFlag>());
        Assert.Equal("推进", advance.SuggestedOutcome);
        Assert.True(advance.GatePassed);
        Assert.Empty(advance.LowDimensions);

        var blocked = ScreeningEvaluation.Evaluate(note, new[] { new RiskFlag { Category = "资金缺口", Status = "未处理" } });
        Assert.Equal("观察", blocked.SuggestedOutcome);
        Assert.False(blocked.GatePassed);
        Assert.Contains("资金缺口", blocked.BlockingRedFlags);

        note.Dimensions = ScreeningDimensions.All.ToDictionary(k => k, _ => 0);
        var reject = ScreeningEvaluation.Evaluate(note, Array.Empty<RiskFlag>());
        Assert.Equal("拒绝", reject.SuggestedOutcome);
        Assert.Contains(ScreeningDimensions.Market, reject.LowDimensions);
    }

    [Fact]
    public void 七维提案经团队长签发后保存完整评分()
    {
        using var e = new Env();
        var meta = SharedProject(e);
        var tool = ProjectTools.Create(new Scope(e.Access)).First(x => x.Name == "submit_screening_assessment");
        var services = new ServiceCollection().AddSingleton<IResearchSink>(e.Research).BuildServiceProvider();
        var dimensions = new JsonObject(ScreeningDimensions.All.Select(k => KeyValuePair.Create<string, JsonNode?>(k, 5)));
        var args = new JsonObject
        {
            ["outcome"] = "推进", ["reason"] = "客户与产品证据充分",
            ["dimensions"] = dimensions, ["confidence"] = 0.8, ["strategyFit"] = 0.7,
            ["verifyQuestions"] = new JsonArray("续约率口径"), ["meetingQuestions"] = new JsonArray("创始人是否全职"),
            ["evidenceCoverage"] = "客户、产品已覆盖",
        };
        var result = tool.ExecuteAsync(args, new ToolContext { UserId = Lead, ProjectId = meta.ProjectId, RunId = Guid.NewGuid(), WorkspaceRoot = "", RunDir = "", Services = services }, default).GetAwaiter().GetResult();
        Assert.True(result.IsSuccess, result.Output);
        var proposal = Assert.Single(e.Research.ListProposals(meta.ProjectId));
        e.Research.ResolveProposal(meta.ProjectId, proposal.Id, "adopt", "op-screening", null, true, Lead);
        var note = Assert.Single(e.Access.Resolve(Lead, meta.ProjectId)!.List<ScreeningNote>(ProjectService.CScreening, meta.ProjectId));
        Assert.Equal(5, note.Dimensions[ScreeningDimensions.Market]);
        Assert.Equal(0.8, note.Confidence);
        Assert.Equal("创始人是否全职", Assert.Single(note.MeetingQuestions));
        Assert.Equal("推进", note.Outcome);
    }

    [Fact]
    public void 尽调矩阵汇总资料证据任务和缺失()
    {
        using var e = new Env();
        var meta = SharedProject(e);
        using (var content = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("市场规模 100 亿元")))
        {
            var (material, _) = e.Access.Resolve(Lead, meta.ProjectId)!.AddMaterialAsync(meta.ProjectId, "市场.txt", content, "市场", "user:1").GetAwaiter().GetResult();
            e.Access.Resolve(Lead, meta.ProjectId)!.ExtractAsync(meta.ProjectId, material.Id).GetAwaiter().GetResult();
            e.Research.AddEvidence(meta.ProjectId, "", "support", material.Id, 1, "text_line.1", "市场规模 100 亿元", "2025", "", "run:1");
        }
        e.Access.Resolve(Lead, meta.ProjectId)!.GenerateDiligenceTasks(meta.ProjectId, "user:1", new[] { "市场" });
        var report = e.Matrix.Get(Lead, meta.ProjectId);
        var market = report.Areas.Single(a => a.Area == "市场");
        Assert.True(market.Covered);
        Assert.Equal(1, market.MaterialCount);
        Assert.Equal(1, market.EvidenceCount);
        Assert.Equal(3, market.OpenTaskCount);
        Assert.Empty(market.MissingChecklist);
        Assert.Equal(9, report.MissingAreas);
        Assert.Throws<NotFoundException>(() => e.Matrix.Get(Outsider, meta.ProjectId));
    }

    [Fact]
    public void 尽调任务生成自动去重()
    {
        using var e = new Env();
        var project = e.Personal.For(Lead).Create(new Project { Name = "去重公司" }, "user:1");
        var first = e.Personal.For(Lead).GenerateDiligenceTasks(project.Id, "user:1", new[] { "市场" });
        var second = e.Personal.For(Lead).GenerateDiligenceTasks(project.Id, "user:1", new[] { "市场" });
        Assert.Equal(3, first.Count);
        Assert.Empty(second);
    }

    sealed class Scope(ProjectAccess access) : IProjectScope
    {
        public ProjectService? Resolve(string userId, string projectId) => access.Resolve(userId, projectId);
        public IReadOnlyList<(ProjectService Service, Project Project)> ListVisible(string userId) => access.ListVisible(userId);
    }
}
