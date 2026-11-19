using System.Text.Json.Nodes;
using Xunit;
using YGServer.Host;
using YGServer.Infrastructure;
using YGServer.Projects;

namespace YGServer.Tests;

/// <summary>
/// 研究域（命题 / 证据 / 提案确认）的验收测试（0.8.0）。
///
/// 钉住三件事：
/// ① **签发权**：一般命题的结论成员自己可确认；重要/关键命题的结论与正式初筛结论必须团队长签发。
/// ② **幂等**：同一操作号重试返回原结果，不会重复落地结论。
/// ③ **版本冲突**：目标已被他人改动时拒绝确认，不覆盖别人的结果。
/// </summary>
public sealed class SharedResearchTests
{
    sealed class Env : IDisposable
    {
        public TempDir Tmp = new();
        public SharedStores Shared;
        public ProjectServices Personal;
        public ProjectAccess Access;
        public SharedProjectAdmin Admin;
        public SharedResearch Research;
        public MaterialExtractor Extractor = new();

        public Env()
        {
            var paths = new ServerPaths(Tmp.Path);
            Shared = new SharedStores(paths.Data);
            Personal = new ProjectServices(new UserStores(paths.Data), Extractor);
            Access = new ProjectAccess(Personal, Shared, Extractor);
            Admin = new SharedProjectAdmin(Access, Shared, Extractor);
            Research = new SharedResearch(Access, Shared);
        }
        public void Dispose() { Shared.Dispose(); Tmp.Dispose(); }
    }

    const string Lead = "11111111-1111-1111-1111-111111111111";
    const string Member = "22222222-2222-2222-2222-222222222222";
    const string Outsider = "33333333-3333-3333-3333-333333333333";

    static (Env e, SharedProjectMeta meta) Setup(Env e)
    {
        var team = e.Admin.CreateTeam("投资一部", "admin");
        e.Admin.AddRoster(team.Id, Lead, "lead", "admin");
        e.Admin.AddRoster(team.Id, Member, "member", "admin");
        var meta = e.Admin.CreateSharedProject(team.Id, "A 公司初筛", "A公司", "企业服务", "", Lead, Lead, "user:test");
        e.Admin.AddMembers(meta.ProjectId, new[] { Member }, Lead);
        return (e, meta);
    }

    [Fact]
    public void 成员可建命题_一般与重要都能建()
    {
        using var e = new Env();
        var (_, meta) = Setup(e);
        var t = e.Research.CreateThesis(meta.ProjectId, "客户", "头部客户续约率高", ThesisImportance.Important, Member, null, new List<string> { "续约口径是什么" }, "run:1");
        Assert.Equal("important", t.Importance);
        Assert.Equal(1, e.Research.ListTheses(meta.ProjectId).Count);
    }

    [Fact]
    public void 重要命题的结论_普通成员不能签发_团队长可以()
    {
        using var e = new Env();
        var (_, meta) = Setup(e);
        var thesis = e.Research.CreateThesis(meta.ProjectId, "客户", "头部客户续约率高", ThesisImportance.Important, Member, null, null, "run:1");

        var p = e.Research.SubmitProposal(meta.ProjectId, SharedResearch.KThesis,
            new JsonObject { ["thesisId"] = thesis.Id, ["currentJudgment"] = "成立" }.ToJsonString(),
            "结论：续约率 87%", thesis.Version, Member);

        // 普通成员确认 → 抛错（API 层映射为 403）
        Assert.Throws<ArgumentException>(() =>
            e.Research.ResolveProposal(meta.ProjectId, p.Id, "adopt", "op-1", null, isLead: false, Member));

        // 团队长确认 → 落地
        var done = e.Research.ResolveProposal(meta.ProjectId, p.Id, "adopt", "op-1", null, isLead: true, Lead);
        Assert.Equal(ProposalStatus.Adopted, done.Status);
        // 落地：命题的当前判断被写入
        var after = e.Research.GetThesis(meta.ProjectId, thesis.Id)!;
        Assert.Equal("成立", after.CurrentJudgment);
    }

    [Fact]
    public void 一般命题的结论_成员自己就能确认()
    {
        using var e = new Env();
        var (_, meta) = Setup(e);
        var thesis = e.Research.CreateThesis(meta.ProjectId, "竞争", "对手降价明显", ThesisImportance.Normal, Member, null, null, "run:1");
        var p = e.Research.SubmitProposal(meta.ProjectId, SharedResearch.KThesis,
            new JsonObject { ["thesisId"] = thesis.Id, ["currentJudgment"] = "部分成立" }.ToJsonString(),
            "结论：部分成立", thesis.Version, Member);
        var done = e.Research.ResolveProposal(meta.ProjectId, p.Id, "adopt", "op-x", null, isLead: false, Member);
        Assert.Equal(ProposalStatus.Adopted, done.Status);
        Assert.Equal("部分成立", e.Research.GetThesis(meta.ProjectId, thesis.Id)!.CurrentJudgment);
    }

    [Fact]
    public void 正式初筛结论_必须团队长签发()
    {
        using var e = new Env();
        var (_, meta) = Setup(e);
        var p = e.Research.SubmitProposal(meta.ProjectId, SharedResearch.KScreening,
            new JsonObject { ["conclusion"] = "观察", ["recommendation"] = "继续跟踪" }.ToJsonString(),
            "初筛建议：观察", 0, Member);
        Assert.Throws<ArgumentException>(() =>
            e.Research.ResolveProposal(meta.ProjectId, p.Id, "adopt", "op-s", null, isLead: false, Member));
        var done = e.Research.ResolveProposal(meta.ProjectId, p.Id, "adopt", "op-s", null, isLead: true, Lead);
        Assert.Equal(ProposalStatus.Adopted, done.Status);
    }

    [Fact]
    public void 幂等_同一操作号重试返回原结果_不重复落地()
    {
        using var e = new Env();
        var (_, meta) = Setup(e);
        var thesis = e.Research.CreateThesis(meta.ProjectId, "财务", "毛利在下滑", ThesisImportance.Normal, Member, null, null, "run:1");
        var p = e.Research.SubmitProposal(meta.ProjectId, SharedResearch.KThesis,
            new JsonObject { ["thesisId"] = thesis.Id, ["currentJudgment"] = "下滑 3pct" }.ToJsonString(),
            "结论：下滑 3pct", thesis.Version, Member);

        var first = e.Research.ResolveProposal(meta.ProjectId, p.Id, "adopt", "op-idem", null, isLead: false, Member);
        Assert.Equal(ProposalStatus.Adopted, first.Status);

        // 再来一次同一个操作号 → 返回原结果，不报错、不重复落地
        var again = e.Research.ResolveProposal(meta.ProjectId, p.Id, "adopt", "op-idem", null, isLead: false, Member);
        Assert.Equal(ProposalStatus.Adopted, again.Status);
        Assert.Equal(first.Version, again.Version);   // 版本没被再次推进
    }

    [Fact]
    public void 版本冲突_拒绝确认_不覆盖他人结果()
    {
        using var e = new Env();
        var (_, meta) = Setup(e);
        var thesis = e.Research.CreateThesis(meta.ProjectId, "客户", "客户集中度高", ThesisImportance.Normal, Member, null, null, "run:1");
        var p = e.Research.SubmitProposal(meta.ProjectId, SharedResearch.KThesis,
            new JsonObject { ["thesisId"] = thesis.Id }.ToJsonString(), "待确认", thesis.Version, Member);

        // 传入过期的期望版本 → 冲突
        Assert.Throws<ConflictException>(() =>
            e.Research.ResolveProposal(meta.ProjectId, p.Id, "adopt", "op-c", expectedVersion: 999, isLead: false, Member));
        // 提案仍是待确认（没被误处理）
        Assert.Equal(ProposalStatus.Pending, e.Research.GetProposal(meta.ProjectId, p.Id)!.Status);
    }

    [Fact]
    public void 证据必须带引用原文()
    {
        using var e = new Env();
        var (_, meta) = Setup(e);
        Assert.Throws<ArgumentException>(() =>
            e.Research.AddEvidence(meta.ProjectId, "", "support", "mat-1", 1, "pdf.p12", "", "", "", "run:1"));
        var ev = e.Research.AddEvidence(meta.ProjectId, "", "support", "mat-1", 1, "pdf.p12", "续约率 87%", "2024Q3", "", "run:1");
        Assert.Equal("pdf.p12", ev.Locator);
        Assert.Single(e.Research.ListEvidence(meta.ProjectId));
    }

    [Fact]
    public void 提案人可撤回自己的提案_他人不能撤()
    {
        using var e = new Env();
        var (_, meta) = Setup(e);
        var p = e.Research.SubmitProposal(meta.ProjectId, SharedResearch.KEvidence,
            new JsonObject { ["quote"] = "x" }.ToJsonString(), "预览", 0, Member);
        Assert.Throws<ArgumentException>(() => e.Research.WithdrawProposal(meta.ProjectId, p.Id, Lead));
        var w = e.Research.WithdrawProposal(meta.ProjectId, p.Id, Member);
        Assert.Equal(ProposalStatus.Withdrawn, w.Status);
    }

    [Fact]
    public void 重要性_只有团队长能调整()
    {
        using var e = new Env();
        var (_, meta) = Setup(e);
        var thesis = e.Research.CreateThesis(meta.ProjectId, "客户", "结论待定", ThesisImportance.Normal, Member, null, null, "run:1");
        // 普通成员调重要性 → 拒绝
        Assert.Throws<ArgumentException>(() =>
            e.Research.UpdateThesis(meta.ProjectId, thesis.Id, null, ThesisImportance.Critical, null, null, null, null, null, false, Member));
        // 团队长可以调
        var updated = e.Research.UpdateThesis(meta.ProjectId, thesis.Id, null, ThesisImportance.Critical, null, null, null, null, null, true, Lead);
        Assert.Equal(ThesisImportance.Critical, updated.Importance);
    }

    [Fact]
    public void 非成员看不到项目_解析不到()
    {
        using var e = new Env();
        var (_, meta) = Setup(e);
        Assert.Null(e.Access.Resolve(Outsider, meta.ProjectId));
        Assert.NotNull(e.Access.Resolve(Member, meta.ProjectId));
    }
}
