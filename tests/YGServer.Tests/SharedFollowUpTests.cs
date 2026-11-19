using Xunit;
using YGServer.Host;
using YGServer.Infrastructure;
using YGServer.Projects;

namespace YGServer.Tests;

/// <summary>
/// 会后跟进（0.9.0）的验收测试。
///
/// 钉住三条纪律（抄自瑶光「会后跟进闭环」）：
/// ① 候选是草稿，确认后才写入正式记录；
/// ② 无出处（既没原文也没定位符）落「待澄清」而不是编造出处；
/// ③ 简报永远可用 —— 没数据也返回本地结构，不空转。
/// </summary>
public sealed class SharedFollowUpTests
{
    sealed class Env : IDisposable
    {
        public TempDir Tmp = new();
        public SharedStores Shared;
        public ProjectServices Personal;
        public ProjectAccess Access;
        public SharedProjectAdmin Admin;
        public SharedFollowUp FollowUp;
        public MaterialExtractor Extractor = new();

        public Env()
        {
            var paths = new ServerPaths(Tmp.Path);
            Shared = new SharedStores(paths.Data);
            Personal = new ProjectServices(new UserStores(paths.Data), Extractor);
            Access = new ProjectAccess(Personal, Shared, Extractor);
            Admin = new SharedProjectAdmin(Access, Shared, Extractor);
            FollowUp = new SharedFollowUp(Access, Shared);
        }
        public void Dispose() { Shared.Dispose(); Tmp.Dispose(); }
    }

    const string Lead = "11111111-1111-1111-1111-111111111111";
    const string Member = "22222222-2222-2222-2222-222222222222";

    static (Env e, SharedProjectMeta meta) Setup(Env e)
    {
        var team = e.Admin.CreateTeam("投资一部", "admin");
        e.Admin.AddRoster(team.Id, Lead, "lead", "admin");
        e.Admin.AddRoster(team.Id, Member, "member", "admin");
        var meta = e.Admin.CreateSharedProject(team.Id, "A 公司初筛", "A公司", "", "", Lead, Lead, "user:test");
        e.Admin.AddMembers(meta.ProjectId, new[] { Member }, Lead);
        return (e, meta);
    }

    [Fact]
    public void 有出处的候选落草稿_无出处的落待澄清()
    {
        using var e = new Env();
        var (_, meta) = Setup(e);
        var withSource = e.FollowUp.Submit(meta.ProjectId, FollowUpTypes.ActionItem, "补客户续约口径", "口径不同", "小王",
            "周五前", DateTimeOffset.UtcNow.AddDays(3), "续约口径按自然年算", "pdf.p12", "mat-1", "run:1");
        Assert.Equal("draft", withSource.Status);

        var noSource = e.FollowUp.Submit(meta.ProjectId, FollowUpTypes.Question, "客户集中度多少", "", "", "",
            null, "", "", "", "run:1");
        Assert.Equal("needsClarify", noSource.Status);   // 无出处 → 待澄清，不编造出处
    }

    [Fact]
    public void 确认承诺_落地为项目任务()
    {
        using var e = new Env();
        var (_, meta) = Setup(e);
        var f = e.FollowUp.Submit(meta.ProjectId, FollowUpTypes.ActionItem, "补客户续约口径", "按自然年重算", "小王",
            "周五前", DateTimeOffset.UtcNow.AddDays(3), "续约口径按自然年算", "pdf.p12", "mat-1", "run:1");

        // 确认前：没有任务
        var svc = e.Access.SharedService(meta.ProjectId)!;
        Assert.Empty(svc.List<ProjTask>(ProjectService.CTask, meta.ProjectId));

        var done = e.FollowUp.Confirm(meta.ProjectId, f.Id, "op-1", null, Lead);
        Assert.Equal("confirmed", done.Status);
        Assert.Equal("task", done.TargetKind);

        // 确认后：任务落地了
        var tasks = svc.List<ProjTask>(ProjectService.CTask, meta.ProjectId);
        Assert.Single(tasks);
        Assert.Equal("补客户续约口径", tasks[0].Title);
        Assert.Equal("小王", tasks[0].AssigneeName);
        Assert.Contains("mat-1", tasks[0].MaterialIds);   // 回链来源资料
    }

    [Fact]
    public void 确认决定_落地为工作日志()
    {
        using var e = new Env();
        var (_, meta) = Setup(e);
        var f = e.FollowUp.Submit(meta.ProjectId, FollowUpTypes.Decision, "本轮先不做老业务", "尽调资源不够", "负责人",
            "", null, "本轮先不做老业务", "pdf.p3", "mat-1", "run:1");
        var done = e.FollowUp.Confirm(meta.ProjectId, f.Id, "op-d", null, Lead);
        Assert.Equal("worklog", done.TargetKind);
        var svc = e.Access.SharedService(meta.ProjectId)!;
        var logs = svc.List<WorkLog>(ProjectService.CWorkLog, meta.ProjectId);
        Assert.Single(logs);
        Assert.Contains("本轮先不做老业务", logs[0].Content);
    }

    [Fact]
    public void 幂等_同一操作号重试不会生成两条任务()
    {
        using var e = new Env();
        var (_, meta) = Setup(e);
        var f = e.FollowUp.Submit(meta.ProjectId, FollowUpTypes.ActionItem, "补口径", "", "小王", "", null, "原话", "pdf.p1", "", "run:1");
        e.FollowUp.Confirm(meta.ProjectId, f.Id, "op-same", null, Lead);
        var again = e.FollowUp.Confirm(meta.ProjectId, f.Id, "op-same", null, Lead);
        Assert.Equal("confirmed", again.Status);

        var svc = e.Access.SharedService(meta.ProjectId)!;
        Assert.Single(svc.List<ProjTask>(ProjectService.CTask, meta.ProjectId));   // 只生成一条
    }

    [Fact]
    public void 版本冲突_拒绝确认()
    {
        using var e = new Env();
        var (_, meta) = Setup(e);
        var f = e.FollowUp.Submit(meta.ProjectId, FollowUpTypes.ActionItem, "补口径", "", "", "", null, "原话", "pdf.p1", "", "run:1");
        Assert.Throws<ConflictException>(() => e.FollowUp.Confirm(meta.ProjectId, f.Id, "op-c", 999, Lead));
        Assert.Equal("draft", e.FollowUp.Get(meta.ProjectId, f.Id)!.Status);   // 没被误处理
    }

    [Fact]
    public void 简报_永远可用_且按逾期优先()
    {
        using var e = new Env();
        var (_, meta) = Setup(e);
        // 空态
        var (md0, src0) = e.FollowUp.Briefing(meta.ProjectId);
        Assert.Contains("会前简报", md0);
        Assert.Contains("无未结事项", md0);
        Assert.Equal("无数据来源", src0);

        // 一个逾期任务 + 一个待澄清候选
        var svc = e.Access.SharedService(meta.ProjectId)!;
        svc.Save(ProjectService.CTask, new ProjTask
        {
            Id = Guid.NewGuid().ToString("N"), ProjectId = meta.ProjectId, Title = "过期的活",
            Status = "待办", AssigneeName = "小李", DueDate = DateTimeOffset.UtcNow.AddDays(-2),
        }, "admin", null, "测试任务");
        e.FollowUp.Submit(meta.ProjectId, FollowUpTypes.Question, "客户集中度多少", "", "", "", null, "", "", "", "run:1");

        var (md, src) = e.FollowUp.Briefing(meta.ProjectId);
        Assert.Contains("需要追问", md);
        Assert.Contains("已逾期", md);
        Assert.Contains("待澄清", md);
        Assert.Contains("行动项", src);
    }

    [Fact]
    public void 我的待办_跨项目汇总()
    {
        using var e = new Env();
        var (_, meta) = Setup(e);
        var svc = e.Access.SharedService(meta.ProjectId)!;
        svc.Save(ProjectService.CTask, new ProjTask
        {
            Id = Guid.NewGuid().ToString("N"), ProjectId = meta.ProjectId, Title = "我的未结任务",
            Status = "待办", AssigneeName = "小张",
        }, "admin", null, "测试任务");
        e.FollowUp.Submit(meta.ProjectId, FollowUpTypes.Question, "待澄清的问题", "", "", "", null, "", "", "", "run:1");

        var todos = e.FollowUp.MyTodos(Member);
        Assert.Equal(2, todos.Count);
        Assert.All(todos, x => Assert.Equal(meta.ProjectId, x.ProjectId));
        // 无关的人看不到
        Assert.Empty(e.FollowUp.MyTodos("33333333-3333-3333-3333-333333333333"));
    }
}
