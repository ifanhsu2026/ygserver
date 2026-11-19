using Xunit;
using YGServer.Host;
using YGServer.Infrastructure;
using YGServer.Projects;

namespace YGServer.Tests;

/// <summary>
/// 投委会（Memo + 投票 + 意见 + 版本冻结）与项目 KPI/复盘的验收测试（0.9.2）。
///
/// 钉住：
/// ① 冻结是终态 —— 冻结后不可改内容、不可再投票/提意见；
/// ② 冻结时落地一条既有投委会决议记录（阶段推进流程照旧读得到）；
/// ③ 只有参与人能投票；
/// ④ 复盘只汇总已有事实，不下新结论。
/// </summary>
public sealed class ICDecisionTests
{
    sealed class Env : IDisposable
    {
        public TempDir Tmp = new();
        public SharedStores Shared;
        public ProjectServices Personal;
        public ProjectAccess Access;
        public SharedProjectAdmin Admin;
        public SharedIC IC;
        public SharedFollowUp FollowUp;
        public SharedProjectKpi Kpi;
        public MaterialExtractor Extractor = new();

        public Env()
        {
            var paths = new ServerPaths(Tmp.Path);
            Shared = new SharedStores(paths.Data);
            Personal = new ProjectServices(new UserStores(paths.Data), Extractor);
            Access = new ProjectAccess(Personal, Shared, Extractor);
            Admin = new SharedProjectAdmin(Access, Shared, Extractor);
            IC = new SharedIC(Access, Shared);
            FollowUp = new SharedFollowUp(Access, Shared);
            Kpi = new SharedProjectKpi(Access, Shared);
        }
        public void Dispose() { Shared.Dispose(); Tmp.Dispose(); }
    }

    const string Lead = "11111111-1111-1111-1111-111111111111";
    const string Member = "22222222-2222-2222-2222-222222222222";

    static (Env e, SharedProjectMeta meta) Setup(Env e)
    {
        var team = e.Admin.CreateTeam("投研一部", "admin");
        e.Admin.AddRoster(team.Id, Lead, "lead", "admin");
        e.Admin.AddRoster(team.Id, Member, "member", "admin");
        var meta = e.Admin.CreateSharedProject(team.Id, "A 公司初筛", "A公司", "", "", Lead, Lead, "user:test");
        e.Admin.AddMembers(meta.ProjectId, new[] { Member }, Lead);
        return (e, meta);
    }

    [Fact]
    public void 团队长可建决议与编辑Memo()
    {
        using var e = new Env();
        var (_, meta) = Setup(e);
        var d = e.IC.Create(meta.ProjectId, "A 公司投委会", DateTimeOffset.Now.AddDays(1), Lead);
        Assert.Equal("draft", d.Status);

        var d2 = e.IC.UpsertSection(meta.ProjectId, d.Id, null, "公司概况", "主营企业软件，2024 年收入 3 亿", fromAgent: true, Lead);
        Assert.Single(d2.Sections);
        Assert.True(d2.Sections[0].FromAgent);

        // 改同一段（传 sectionId）
        var d3 = e.IC.UpsertSection(meta.ProjectId, d.Id, d2.Sections[0].Id, "公司概况", "改过的正文", fromAgent: false, Lead);
        Assert.Single(d3.Sections);
        Assert.Equal("改过的正文", d3.Sections[0].Body);
    }

    [Fact]
    public void 只有参与人能投票()
    {
        using var e = new Env();
        var (_, meta) = Setup(e);
        var d = e.IC.Create(meta.ProjectId, "投委会", null, Lead);
        e.IC.SetParticipants(meta.ProjectId, d.Id, new List<string> { Lead }, Lead);

        // 非参与人投票 → 拒绝
        Assert.Throws<ArgumentException>(() =>
            e.IC.CastVote(meta.ProjectId, d.Id, Member, "成员", "approve", "", "", Member));
        // 参与人投票 → 成功
        var d2 = e.IC.CastVote(meta.ProjectId, d.Id, Lead, "负责人", "approve", "", "", Lead);
        Assert.Single(d2.Votes);
        Assert.Equal("approve", d2.Votes[0].Vote);
    }

    [Fact]
    public void 冻结后不可再改_且落地既有决议记录()
    {
        using var e = new Env();
        var (_, meta) = Setup(e);
        var d = e.IC.Create(meta.ProjectId, "投委会", null, Lead);
        e.IC.SetParticipants(meta.ProjectId, d.Id, new List<string> { Lead }, Lead);
        e.IC.UpsertSection(meta.ProjectId, d.Id, null, "结论", "推进", true, Lead);
        e.IC.CastVote(meta.ProjectId, d.Id, Lead, "负责人", "approve", "", "", Lead);

        var frozen = e.IC.Freeze(meta.ProjectId, d.Id, "条件通过", "会议纪要：先补材料", Lead);
        Assert.Equal("frozen", frozen.Status);
        Assert.NotNull(frozen.FrozenAt);
        Assert.Contains("冻结@", frozen.FreezeBadge);

        // 冻结后：改 Memo / 再投票 / 再提意见 都被拒
        Assert.Throws<ConflictException>(() => e.IC.UpsertSection(meta.ProjectId, d.Id, null, "新段", "x", true, Lead));
        Assert.Throws<ConflictException>(() => e.IC.CastVote(meta.ProjectId, d.Id, Lead, "负责人", "reject", "", "", Lead));
        Assert.Throws<ConflictException>(() => e.IC.AddOpinion(meta.ProjectId, d.Id, Lead, "负责人", "opposed", "不同意", "", Lead));

        // 冻结时落地了一条既有投委会决议记录（阶段推进流程读得到）
        var svc = e.Access.SharedService(meta.ProjectId)!;
        var resolutions = svc.List<ICResolution>(ProjectService.CIc, meta.ProjectId);
        Assert.Single(resolutions);
        Assert.Equal("条件通过", resolutions[0].Outcome);
    }

    [Fact]
    public void 冻结必须给结论()
    {
        using var e = new Env();
        var (_, meta) = Setup(e);
        var d = e.IC.Create(meta.ProjectId, "投委会", null, Lead);
        Assert.Throws<ArgumentException>(() => e.IC.Freeze(meta.ProjectId, d.Id, "", "", Lead));
    }

    [Fact]
    public void 成员意见可多条()
    {
        using var e = new Env();
        var (_, meta) = Setup(e);
        var d = e.IC.Create(meta.ProjectId, "投委会", null, Lead);
        var d2 = e.IC.AddOpinion(meta.ProjectId, d.Id, Member, "成员甲", "conditional", "有条件同意", "客户集中度待核实", Member);
        var d3 = e.IC.AddOpinion(meta.ProjectId, d.Id, Member, "成员乙", "supportive", "同意", "", Member);
        Assert.Equal(2, d3.Opinions.Count);
        Assert.Contains(d3.Opinions, o => o.Questions.Contains("客户集中度"));
    }

    [Fact]
    public void 导出Markdown含Memo投票意见结论()
    {
        using var e = new Env();
        var (_, meta) = Setup(e);
        var d = e.IC.Create(meta.ProjectId, "投委会", null, Lead);
        e.IC.SetParticipants(meta.ProjectId, d.Id, new List<string> { Lead }, Lead);
        e.IC.UpsertSection(meta.ProjectId, d.Id, null, "公司概况", "主营企业软件", true, Lead);
        e.IC.CastVote(meta.ProjectId, d.Id, Lead, "负责人", "conditional", "补材料", "", Lead);
        e.IC.AddOpinion(meta.ProjectId, d.Id, Member, "成员甲", "opposed", "不同意", "数据存疑", Member);
        e.IC.Freeze(meta.ProjectId, d.Id, "条件通过", "纪要", Lead);

        var md = SharedIC.ToMarkdown(e.IC.Get(meta.ProjectId, d.Id)!);
        Assert.Contains("公司概况", md);
        Assert.Contains("条件批准", md);
        Assert.Contains("成员甲", md);
        Assert.Contains("条件通过", md);
        Assert.Contains("冻结@", md);
    }

    [Fact]
    public void KPI与复盘_汇总已有事实()
    {
        using var e = new Env();
        var (_, meta) = Setup(e);
        var svc = e.Access.SharedService(meta.ProjectId)!;

        // 造一点事实：一个未结任务 + 一条待澄清跟进
        svc.Save(ProjectService.CTask, new ProjTask
        {
            Id = Guid.NewGuid().ToString("N"), ProjectId = meta.ProjectId, Title = "补客户续约口径",
            Status = "待办", AssigneeName = "小王", DueDate = DateTimeOffset.Now.AddDays(-1),
        }, "admin", null, "测试任务");
        e.FollowUp.Submit(meta.ProjectId, FollowUpTypes.Question, "客户集中度多少", "", "", "", null, "", "", "", "run:1");

        var kpi = e.Kpi.Kpi(meta.ProjectId);
        var (md, _) = e.Kpi.Review(meta.ProjectId);
        Assert.Contains("项目复盘", md);
        Assert.Contains("补客户续约口径", md);
        Assert.Contains("已逾期", md);
        Assert.Contains("待澄清", md);
        Assert.NotNull(kpi);
    }
}
