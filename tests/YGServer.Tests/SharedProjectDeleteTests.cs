using System.Net;
using YGServer.Host;
using YGServer.Kernel;

namespace YGServer.Tests;

/// <summary>
/// 共享项目删除 1.0.8 回归（1.0.7 曾要求先归档，按用户反馈简化为一步直达）：
/// ① 团队长未归档也能直接删——列表消失、详情 404、项目库目录清除、团队随之可删（联动）；
/// ② 非团队长拒删（非成员 404 不透露存在性、普通成员 403）。
/// </summary>
public sealed class SharedProjectDeleteTests : IClassFixture<HostFixture>
{
    readonly HostFixture _f;
    public SharedProjectDeleteTests(HostFixture f) { _f = f; }

    async Task<string> NewTeamWithOwner(string name)
    {
        var (_, st) = await _f.Admin.Get("/api/v1/admin/settings");
        st!["settings"]!["sharedProjectsEnabled"] = true;
        Assert.Equal(HttpStatusCode.OK, (await _f.Admin.Put("/api/v1/admin/settings", new { settings = st["settings"], search = st["search"] })).code);
        var (ct, jt) = await _f.Admin.Post("/api/v1/admin/teams", new { name });
        Assert.Equal(HttpStatusCode.OK, ct);
        var teamId = jt!["id"]!.GetValue<string>();
        var (_, me) = await _f.Admin.Get("/api/v1/me");
        var adminId = me!["id"]!.GetValue<string>();
        Assert.Equal(HttpStatusCode.OK, (await _f.Admin.Post($"/api/v1/admin/teams/{teamId}/roster", new { userId = adminId, role = "owner" })).code);
        return teamId;
    }

    async Task<string> NewSharedProject(string teamId, string name)
    {
        var (cp, jp) = await _f.Admin.Post("/api/v1/shared-projects", new { teamId, name, company = "公司", track = "", goal = "" });
        Assert.Equal(HttpStatusCode.OK, cp);
        return jp!["projectId"]!.GetValue<string>();
    }

    [Fact]
    public async Task 团队长未归档也能一步删除()
    {
        var tid = await NewTeamWithOwner("项目删除团队A");
        var pid = await NewSharedProject(tid, "直删项目A");
        var projectsRoot = Path.Combine(_f.Paths.Data, "projects", pid);
        Assert.True(Directory.Exists(projectsRoot));

        var (cd, _) = await _f.Admin.Delete($"/api/v1/shared-projects/{pid}");
        Assert.Equal(HttpStatusCode.OK, cd);
        Assert.Equal(HttpStatusCode.NotFound, (await _f.Admin.Get($"/api/v1/shared-projects/{pid}")).code);
        Assert.False(Directory.Exists(projectsRoot), "项目库目录应被删除");
    }

    [Fact]
    public async Task 非团队长拒删_403()
    {
        var tid = await NewTeamWithOwner("项目删除团队B");
        var pid = await NewSharedProject(tid, "非团队长项目B");
        // eve 不在团队里，对项目不可见 → 404（不透露存在性）
        Assert.Equal(HttpStatusCode.NotFound, (await _f.Eve.Delete($"/api/v1/shared-projects/{pid}")).code);
        // bob 加入项目为普通成员 → 可见但角色不足 → 403
        Assert.Equal(HttpStatusCode.OK, (await _f.Admin.Post($"/api/v1/admin/teams/{tid}/roster", new { userId = _f.BobId, role = "member" })).code);
        var (cm, _) = await _f.Admin.Patch($"/api/v1/shared-projects/{pid}/members", new { add = new[] { _f.BobId } });
        Assert.Equal(HttpStatusCode.OK, cm);
        Assert.Equal(HttpStatusCode.Forbidden, (await _f.Bob.Delete($"/api/v1/shared-projects/{pid}")).code);
    }

    [Fact]
    public async Task 归档后团队长可删_列表与库目录清除_团队联动可删()
    {
        var tid = await NewTeamWithOwner("项目删除团队C");
        var pid = await NewSharedProject(tid, "待删除项目C");
        var projectsRoot = Path.Combine(_f.Paths.Data, "projects", pid);
        Assert.True(Directory.Exists(projectsRoot), "共享项目库目录应已创建");

        // 一步直达删除（无需先归档）
        Assert.Equal(HttpStatusCode.OK, (await _f.Admin.Delete($"/api/v1/shared-projects/{pid}")).code);

        // 详情 404（元数据已删）；项目库目录已清除
        Assert.Equal(HttpStatusCode.NotFound, (await _f.Admin.Get($"/api/v1/shared-projects/{pid}")).code);
        Assert.False(Directory.Exists(projectsRoot), "项目库目录应被删除");
        var (_, list) = await _f.Admin.Get("/api/v1/shared-projects");
        Assert.DoesNotContain(pid, list!.Js());

        // 联动：该项目归档元数据没了 → 团队（无未归档项目）可直接删
        Assert.Equal(HttpStatusCode.OK, (await _f.Admin.Delete($"/api/v1/admin/teams/{tid}")).code);
    }
}
