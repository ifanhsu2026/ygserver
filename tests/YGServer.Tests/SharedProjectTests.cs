using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Xunit;
using YGServer.Host;
using YGServer.Infrastructure;
using YGServer.Kernel;
using YGServer.Projects;

namespace YGServer.Tests;

/// <summary>
/// 共享项目（团队协作）授权与事务的验收测试（0.7.0 第 2 弹 2a）。
///
/// 覆盖产品方案 §8 的关键用例：
/// A01（甲乙同见、未入选者不可见）、A02（批量加入整体校验、无部分授权）、
/// A03（跨项目隔离）、A06（授权版本冲突）、以及「授权与审计同事务」。
/// </summary>
public sealed class SharedProjectTests
{
    /// <summary>造一套共享项目环境（用户库 + 共享存储 + 授权服务 + 写入侧）。</summary>
    sealed class Env : IDisposable
    {
        public TempDir Tmp = new();
        public UserStores Users;
        public SharedStores Shared;
        public ProjectServices Personal;
        public ProjectAccess Access;
        public SharedProjectAdmin Admin;
        public MaterialExtractor Extractor = new();

        public Env()
        {
            var paths = new ServerPaths(Tmp.Path);
            Users = new UserStores(paths.Data);
            Shared = new SharedStores(paths.Data);
            Personal = new ProjectServices(Users, Extractor);
            Access = new ProjectAccess(Personal, Shared, Extractor);
            Admin = new SharedProjectAdmin(Access, Shared, Extractor);
        }
        public void Dispose() { Users.Dispose(); Shared.Dispose(); Tmp.Dispose(); }
    }

    /// <summary>造一个带会话上下文的 HttpContext（Api.U(c) 依赖 Items["u"]）。</summary>
    static HttpContext Ctx(string userId, string role = "user")
    {
        var c = new DefaultHttpContext();
        c.Items["u"] = new UserAccount { Id = userId, Login = userId, Role = role };
        c.Items["s"] = new SessionRecord { Id = "sess", UserId = userId, Csrf = "csrf" };
        return c;
    }

    [Fact]
    public void 事务_异常时整体回滚()
    {
        using var e = new Env();
        var ok = e.Admin.CreateTeam("投资一部", "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        Assert.NotNull(ok);

        // 直接用存储层验证事务语义：第二条写失败 → 第一条也不该留下
        var db = e.Shared.Roster;
        var threw = false;
        try
        {
            db.Tx<int>(() =>
            {
                db.Put("probe", "a", new { v = 1 }, null, null, "1");
                throw new InvalidOperationException("boom");
            });
        }
        catch (InvalidOperationException) { threw = true; }
        Assert.True(threw);
        Assert.Null(db.Get<object>("probe", "a"));   // 回滚生效

        // 正常路径：提交后能读到
        db.Tx<int>(() => { db.Put("probe", "b", new { v = 2 }, null, null, "2"); return 0; });
        Assert.NotNull(db.Get<object>("probe", "b"));
    }

    [Fact]
    public void 团队长可建共享项目_成员可见_未入选者不可见()
    {
        using var e = new Env();
        var team = e.Admin.CreateTeam("投资一部", "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        e.Admin.AddRoster(team.Id, "11111111-1111-1111-1111-111111111111", "lead", "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        e.Admin.AddRoster(team.Id, "22222222-2222-2222-2222-222222222222", "member", "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        e.Admin.AddRoster(team.Id, "33333333-3333-3333-3333-333333333333", "member", "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

        var meta = e.Admin.CreateSharedProject(team.Id, "A 公司初筛", "A公司", "企业服务", "看初筛", "11111111-1111-1111-1111-111111111111", "11111111-1111-1111-1111-111111111111", "user:test");
        var added = e.Admin.AddMembers(meta.ProjectId, new[] { "22222222-2222-2222-2222-222222222222" }, "11111111-1111-1111-1111-111111111111");
        Assert.Single(added);
        Assert.Equal(ProjectRoles.Member, added[0].Role);

        // 甲（团队长）可见
        var r1 = e.Access.Resolve(Ctx("11111111-1111-1111-1111-111111111111"), meta.ProjectId);
        Assert.NotNull(r1);
        Assert.True(r1!.IsLead);
        Assert.True(r1.Shared);

        // 乙（成员）可见，但不是团队长
        var r2 = e.Access.Resolve(Ctx("22222222-2222-2222-2222-222222222222"), meta.ProjectId);
        Assert.NotNull(r2);
        Assert.False(r2!.IsLead);

        // 丙（名册里有但没被选进项目）→ 不可见
        Assert.Null(e.Access.Resolve(Ctx("33333333-3333-3333-3333-333333333333"), meta.ProjectId));

        // 完全无关的人 → 不可见
        Assert.Null(e.Access.Resolve(Ctx("88888888-8888-8888-8888-888888888888"), meta.ProjectId));
    }

    [Fact]
    public void 移除成员后立即失效()
    {
        using var e = new Env();
        var team = e.Admin.CreateTeam("投资一部", "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        e.Admin.AddRoster(team.Id, "11111111-1111-1111-1111-111111111111", "lead", "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        e.Admin.AddRoster(team.Id, "22222222-2222-2222-2222-222222222222", "member", "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        var meta = e.Admin.CreateSharedProject(team.Id, "A 公司", "", "", "", "11111111-1111-1111-1111-111111111111", "11111111-1111-1111-1111-111111111111", "user:test");
        e.Admin.AddMembers(meta.ProjectId, new[] { "22222222-2222-2222-2222-222222222222" }, "11111111-1111-1111-1111-111111111111");

        Assert.NotNull(e.Access.Resolve(Ctx("22222222-2222-2222-2222-222222222222"), meta.ProjectId));
        Assert.True(e.Admin.RemoveMember(meta.ProjectId, "22222222-2222-2222-2222-222222222222", "11111111-1111-1111-1111-111111111111"));
        // 撤销后立即不可见（404 口径）
        Assert.Null(e.Access.Resolve(Ctx("22222222-2222-2222-2222-222222222222"), meta.ProjectId));
    }

    [Fact]
    public void 批量加入_不在名册者则整批拒绝_不部分生效()
    {
        using var e = new Env();
        var team = e.Admin.CreateTeam("投资一部", "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        e.Admin.AddRoster(team.Id, "11111111-1111-1111-1111-111111111111", "lead", "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        e.Admin.AddRoster(team.Id, "44444444-4444-4444-4444-444444444444", "member", "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        var meta = e.Admin.CreateSharedProject(team.Id, "A 公司", "", "", "", "11111111-1111-1111-1111-111111111111", "11111111-1111-1111-1111-111111111111", "user:test");

        // ok-user 在名册，ghost-user 不在 → 整批拒绝，ok-user 也不该被加进去
        var threw = false;
        try { e.Admin.AddMembers(meta.ProjectId, new[] { "44444444-4444-4444-4444-444444444444", "55555555-5555-5555-5555-555555555555" }, "11111111-1111-1111-1111-111111111111"); }
        catch (ArgumentException) { threw = true; }
        Assert.True(threw);
        Assert.Null(e.Access.Resolve(Ctx("44444444-4444-4444-4444-444444444444"), meta.ProjectId));
    }

    [Fact]
    public void 授权版本冲突_拒绝覆盖()
    {
        using var e = new Env();
        var team = e.Admin.CreateTeam("投资一部", "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        e.Admin.AddRoster(team.Id, "11111111-1111-1111-1111-111111111111", "lead", "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        e.Admin.AddRoster(team.Id, "66666666-6666-6666-6666-666666666666", "member", "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        e.Admin.AddRoster(team.Id, "77777777-7777-7777-7777-777777777777", "lead", "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        var meta = e.Admin.CreateSharedProject(team.Id, "A 公司", "", "", "", "11111111-1111-1111-1111-111111111111", "11111111-1111-1111-1111-111111111111", "user:test");
        e.Admin.AddMembers(meta.ProjectId, new[] { "66666666-6666-6666-6666-666666666666" }, "11111111-1111-1111-1111-111111111111");

        // 用过期的 expectedVersion → 冲突
        Assert.Throws<ConflictException>(() => e.Admin.AddMembers(meta.ProjectId, new[] { "77777777-7777-7777-7777-777777777777" }, "11111111-1111-1111-1111-111111111111", expectedVersion: 99));
        // 冲突后 m2 仍未被加入
        Assert.Null(e.Access.Resolve(Ctx("77777777-7777-7777-7777-777777777777"), meta.ProjectId));
    }

    [Fact]
    public void 两个共享项目彼此隔离()
    {
        using var e = new Env();
        var team = e.Admin.CreateTeam("投资一部", "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        e.Admin.AddRoster(team.Id, "11111111-1111-1111-1111-111111111111", "lead", "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        e.Admin.AddRoster(team.Id, "66666666-6666-6666-6666-666666666666", "member", "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        var a = e.Admin.CreateSharedProject(team.Id, "A 公司", "", "", "", "11111111-1111-1111-1111-111111111111", "11111111-1111-1111-1111-111111111111", "user:test");
        var b = e.Admin.CreateSharedProject(team.Id, "B 公司", "", "", "", "11111111-1111-1111-1111-111111111111", "11111111-1111-1111-1111-111111111111", "user:test");
        e.Admin.AddMembers(a.ProjectId, new[] { "66666666-6666-6666-6666-666666666666" }, "11111111-1111-1111-1111-111111111111");

        // m1 在 A 项目里，不在 B 项目里
        Assert.NotNull(e.Access.Resolve(Ctx("66666666-6666-6666-6666-666666666666"), a.ProjectId));
        Assert.Null(e.Access.Resolve(Ctx("66666666-6666-6666-6666-666666666666"), b.ProjectId));
        // 项目库确实是两个独立文件
        Assert.NotEqual(e.Shared.Project(a.ProjectId).Path, e.Shared.Project(b.ProjectId).Path);
    }

    [Fact]
    public void 负责人交接_新负责人获得团队长权限()
    {
        using var e = new Env();
        var team = e.Admin.CreateTeam("投资一部", "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        e.Admin.AddRoster(team.Id, "11111111-1111-1111-1111-111111111111", "lead", "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        e.Admin.AddRoster(team.Id, "77777777-7777-7777-7777-777777777777", "lead", "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        var meta = e.Admin.CreateSharedProject(team.Id, "A 公司", "", "", "", "11111111-1111-1111-1111-111111111111", "11111111-1111-1111-1111-111111111111", "user:test");
        e.Admin.AddMembers(meta.ProjectId, new[] { "77777777-7777-7777-7777-777777777777" }, "11111111-1111-1111-1111-111111111111");

        Assert.True(e.Admin.TransferOwner(meta.ProjectId, "77777777-7777-7777-7777-777777777777", "11111111-1111-1111-1111-111111111111"));
        Assert.True(e.Access.Resolve(Ctx("77777777-7777-7777-7777-777777777777"), meta.ProjectId)!.IsLead);
        Assert.False(e.Access.Resolve(Ctx("11111111-1111-1111-1111-111111111111"), meta.ProjectId)!.IsLead);
    }

    [Fact]
    public void 项目写入与审计同事务_撤权与审计一起落库()
    {
        using var e = new Env();
        var team = e.Admin.CreateTeam("投资一部", "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        e.Admin.AddRoster(team.Id, "11111111-1111-1111-1111-111111111111", "lead", "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        e.Admin.AddRoster(team.Id, "66666666-6666-6666-6666-666666666666", "member", "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        var meta = e.Admin.CreateSharedProject(team.Id, "A 公司", "", "", "", "11111111-1111-1111-1111-111111111111", "11111111-1111-1111-1111-111111111111", "user:test");
        e.Admin.AddMembers(meta.ProjectId, new[] { "66666666-6666-6666-6666-666666666666" }, "11111111-1111-1111-1111-111111111111");
        e.Admin.RemoveMember(meta.ProjectId, "66666666-6666-6666-6666-666666666666", "11111111-1111-1111-1111-111111111111");

        // 审计与成员关系在同一个库里 → 撤权时审计也落库（不存在「撤了但没记录」）
        var db = e.Shared.Project(meta.ProjectId);
        var audit = db.List<AuditEvent>(ProjectService.CAudit, meta.ProjectId, limit: 100);
        Assert.Contains(audit, x => x.Action == "member.add");
        Assert.Contains(audit, x => x.Action == "member.remove");
    }

    [Fact]
    public void 我参与的共享项目_只列自己参与的()
    {
        using var e = new Env();
        var team = e.Admin.CreateTeam("投资一部", "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        e.Admin.AddRoster(team.Id, "11111111-1111-1111-1111-111111111111", "lead", "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        e.Admin.AddRoster(team.Id, "66666666-6666-6666-6666-666666666666", "member", "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        var a = e.Admin.CreateSharedProject(team.Id, "A 公司", "", "", "", "11111111-1111-1111-1111-111111111111", "11111111-1111-1111-1111-111111111111", "user:test");
        e.Admin.CreateSharedProject(team.Id, "B 公司", "", "", "", "11111111-1111-1111-1111-111111111111", "11111111-1111-1111-1111-111111111111", "user:test");
        e.Admin.AddMembers(a.ProjectId, new[] { "66666666-6666-6666-6666-666666666666" }, "11111111-1111-1111-1111-111111111111");

        var mine = e.Access.MySharedProjects("66666666-6666-6666-6666-666666666666");
        Assert.Single(mine);
        Assert.Equal("A 公司", mine[0].Meta.Name);

        var leadMine = e.Access.MySharedProjects("11111111-1111-1111-1111-111111111111");
        Assert.Equal(2, leadMine.Count);
    }

    [Fact]
    public void 个人项目不受共享逻辑影响()
    {
        using var e = new Env();
        // 个人项目走原来的每用户库
        var personal = e.Personal.For("99999999-9999-9999-9999-999999999999");
        var p = personal.Create(new Project { Name = "个人项目" }, "99999999-9999-9999-9999-999999999999");
        var r = e.Access.Resolve(Ctx("99999999-9999-9999-9999-999999999999"), p.Id);
        Assert.NotNull(r);
        Assert.False(r!.Shared);
        // 别人看不见
        Assert.Null(e.Access.Resolve(Ctx("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"), p.Id));
    }

    [Fact]
    public void 创建人始终是成员_指定他人为负责人也不丢权限()
    {
        using var e = new Env();
        var team = e.Admin.CreateTeam("投资一部", "admin");
        e.Admin.AddRoster(team.Id, "11111111-1111-1111-1111-111111111111", "lead", "admin");
        e.Admin.AddRoster(team.Id, "22222222-2222-2222-2222-222222222222", "member", "admin");
        // 创建人是 member，但把负责人指定给别人
        var meta = e.Admin.CreateSharedProject(team.Id, "A 公司", "", "", "", "11111111-1111-1111-1111-111111111111", "22222222-2222-2222-2222-222222222222", "user:test");
        // 创建人仍然可见该项目（否则会当场失去全部权限，说不通）
        Assert.NotNull(e.Access.Resolve(Ctx("22222222-2222-2222-2222-222222222222"), meta.ProjectId));
        // 但不是团队长
        Assert.False(e.Access.Resolve(Ctx("22222222-2222-2222-2222-222222222222"), meta.ProjectId)!.IsLead);
    }

    [Fact]
    public void 团队长不能被直接移除_须先交接()
    {
        using var e = new Env();
        var team = e.Admin.CreateTeam("投资一部", "admin");
        e.Admin.AddRoster(team.Id, "11111111-1111-1111-1111-111111111111", "lead", "admin");
        e.Admin.AddRoster(team.Id, "22222222-2222-2222-2222-222222222222", "lead", "admin");
        var meta = e.Admin.CreateSharedProject(team.Id, "A 公司", "", "", "", "11111111-1111-1111-1111-111111111111", "11111111-1111-1111-1111-111111111111", "user:test");
        e.Admin.AddMembers(meta.ProjectId, new[] { "22222222-2222-2222-2222-222222222222" }, "11111111-1111-1111-1111-111111111111");

        // 移除团队长 → 拒绝
        Assert.Throws<ArgumentException>(() => e.Admin.RemoveMember(meta.ProjectId, "11111111-1111-1111-1111-111111111111", "11111111-1111-1111-1111-111111111111"));
        // 交接后原团队长可被移除
        Assert.True(e.Admin.TransferOwner(meta.ProjectId, "22222222-2222-2222-2222-222222222222", "11111111-1111-1111-1111-111111111111"));
        Assert.True(e.Admin.RemoveMember(meta.ProjectId, "11111111-1111-1111-1111-111111111111", "22222222-2222-2222-2222-222222222222"));
    }

    [Fact]
    public void 接任者须具备团队长资格()
    {
        using var e = new Env();
        var team = e.Admin.CreateTeam("投资一部", "admin");
        e.Admin.AddRoster(team.Id, "11111111-1111-1111-1111-111111111111", "lead", "admin");
        e.Admin.AddRoster(team.Id, "22222222-2222-2222-2222-222222222222", "member", "admin");
        var meta = e.Admin.CreateSharedProject(team.Id, "A 公司", "", "", "", "11111111-1111-1111-1111-111111111111", "11111111-1111-1111-1111-111111111111", "user:test");
        e.Admin.AddMembers(meta.ProjectId, new[] { "22222222-2222-2222-2222-222222222222" }, "11111111-1111-1111-1111-111111111111");
        // 2222 在名册里只是 member → 没有团队长资格 → 交接被拒
        Assert.Throws<ArgumentException>(() => e.Admin.TransferOwner(meta.ProjectId, "22222222-2222-2222-2222-222222222222", "11111111-1111-1111-1111-111111111111"));
    }
}
