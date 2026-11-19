using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Xunit;
using YGServer.Host;
using YGServer.Infrastructure;
using YGServer.Kernel;
using YGServer.Projects;

namespace YGServer.Tests;

/// <summary>
/// 共享项目作用域的验收测试（0.7.0 第 2 弹 2b）。
///
/// 核心保障：**项目可见性只有一个入口**（IProjectScope / ProjectAccess）。
/// 这里的用例把「成员看得到 / 看不到」「撤销即刻失效」「工具不越权」钉死。
/// </summary>
public sealed class SharedScopeTests
{
    sealed class Env : IDisposable
    {
        public TempDir Tmp = new();
        public UserStores Users;
        public SharedStores Shared;
        public ProjectServices Personal;
        public ProjectAccess Access;
        public SharedProjectAdmin Admin;
        public MaterialExtractor Extractor = new();
        public List<(string ProjectId, string UserId)> Revoked = new();

        public Env()
        {
            var paths = new ServerPaths(Tmp.Path);
            Users = new UserStores(paths.Data);
            Shared = new SharedStores(paths.Data);
            Personal = new ProjectServices(Users, Extractor);
            Access = new ProjectAccess(Personal, Shared, Extractor);
            Admin = new SharedProjectAdmin(Access, Shared, Extractor);
            Access.OnMemberRevoked = (pid, uid) => Revoked.Add((pid, uid));
        }
        public void Dispose() { Users.Dispose(); Shared.Dispose(); Tmp.Dispose(); }
    }

    const string Lead = "11111111-1111-1111-1111-111111111111";
    const string Member = "22222222-2222-2222-2222-222222222222";
    const string Outsider = "33333333-3333-3333-3333-333333333333";

    static (Env e, SharedProjectMeta meta) Setup(Env e)
    {
        var team = e.Admin.CreateTeam("投资一部", "admin");
        e.Admin.AddRoster(team.Id, Lead, "lead", "admin");
        e.Admin.AddRoster(team.Id, Member, "member", "admin");
        e.Admin.AddRoster(team.Id, Outsider, "member", "admin");
        var meta = e.Admin.CreateSharedProject(team.Id, "A 公司初筛", "A公司", "企业服务", "看初筛", Lead, Lead, "user:test");
        e.Admin.AddMembers(meta.ProjectId, new[] { Member }, Lead);
        return (e, meta);
    }

    [Fact]
    public void 成员可解析共享项目_非成员解析不到()
    {
        using var e = new Env();
        var (_, meta) = Setup(e);

        Assert.NotNull(e.Access.Resolve(Member, meta.ProjectId));   // 成员可见
        Assert.NotNull(e.Access.Resolve(Lead, meta.ProjectId));     // 团队长可见
        Assert.Null(e.Access.Resolve(Outsider, meta.ProjectId));    // 名册里有但没被选进项目 → 不可见
        Assert.Null(e.Access.Resolve("44444444-4444-4444-4444-444444444444", meta.ProjectId));
    }

    [Fact]
    public void 撤销成员后立即不可见_且触发撤权回调()
    {
        using var e = new Env();
        var (_, meta) = Setup(e);

        Assert.NotNull(e.Access.Resolve(Member, meta.ProjectId));
        Assert.True(e.Admin.RemoveMember(meta.ProjectId, Member, Lead));

        // 授权立即失效
        Assert.Null(e.Access.Resolve(Member, meta.ProjectId));
        // 撤权联动被触发（供宿主取消在途运行）
        Assert.Contains(e.Revoked, x => x.ProjectId == meta.ProjectId && x.UserId == Member);
    }

    [Fact]
    public void 工具层_非成员拿不到项目()
    {
        using var e = new Env();
        var (_, meta) = Setup(e);
        var scope = new UserScope(_ => e.Personal.For(_));   // 个人作用域（非成员不可见）
        var tool = ProjectTools.Create(scope).First(x => x.Name == "get_project");
        var ctx = new ToolContext { UserId = Member, WorkspaceRoot = e.Tmp.Path, RunDir = e.Tmp.Path, RootRunId = Guid.NewGuid(), ProjectId = meta.ProjectId };

        var r = tool.ExecuteAsync(new JsonObject { ["project_id"] = meta.ProjectId }, ctx, default).Result;
        Assert.False(r.IsSuccess);
        Assert.Equal("not_found", r.ErrorCode);
    }

    [Fact]
    public void 可见项目列表_含个人与共享()
    {
        using var e = new Env();
        var (_, meta) = Setup(e);
        // 成员另有一个个人项目
        var personal = e.Personal.For(Member);
        personal.Create(new Project { Name = "我的个人项目" }, Member);

        var visible = e.Access.ListVisible(Member);
        Assert.Equal(2, visible.Count);
        Assert.Contains(visible, x => x.Project.Id == meta.ProjectId);
        Assert.Contains(visible, x => x.Project.Name == "我的个人项目");

        // 未入选者看不到共享项目
        Assert.DoesNotContain(e.Access.ListVisible(Outsider), x => x.Project.Id == meta.ProjectId);
    }

    [Fact]
    public void 团队长判定_按项目内成员关系()
    {
        using var e = new Env();
        var (_, meta) = Setup(e);
        Assert.True(e.Access.IsLead(Lead, meta.ProjectId));
        Assert.False(e.Access.IsLead(Member, meta.ProjectId));
        Assert.False(e.Access.IsLead(Outsider, meta.ProjectId));
    }

    [Fact]
    public void 个人项目_本人可见他人不可见()
    {
        using var e = new Env();
        var p = e.Personal.For(Member).Create(new Project { Name = "个人项目" }, Member);
        Assert.NotNull(e.Access.Resolve(Member, p.Id));
        Assert.Null(e.Access.Resolve(Outsider, p.Id));
        // 个人项目：本人即负责人
        Assert.True(e.Access.IsLead(Member, p.Id));
    }
}
