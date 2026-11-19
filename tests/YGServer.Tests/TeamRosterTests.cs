using System.Net;
using System.Text.Json.Nodes;
using YGServer.Host;
using YGServer.Kernel;

namespace YGServer.Tests;

/// <summary>
/// 团队名册 1.0.6 回归：
/// ① 团队可删除（名册一并清除；有进行中共享项目拒删，归档后可删）；
/// ② 同一账号可加入多个团队；同一团队重复加入=更新资格。
/// </summary>
public sealed class TeamRosterTests : IClassFixture<HostFixture>
{
    readonly HostFixture _f;
    public TeamRosterTests(HostFixture f) { _f = f; }

    /// <summary>团队端点受共享项目开关保护，先打开。</summary>
    async Task EnsureSharedOn()
    {
        var (_, st) = await _f.Admin.Get("/api/v1/admin/settings");
        st!["settings"]!["sharedProjectsEnabled"] = true;
        Assert.Equal(HttpStatusCode.OK, (await _f.Admin.Put("/api/v1/admin/settings", new { settings = st["settings"], search = st["search"] })).code);
    }

    async Task<string> NewTeam(string name)
    {
        var (c, j) = await _f.Admin.Post("/api/v1/admin/teams", new { name });
        Assert.Equal(HttpStatusCode.OK, c);
        return j!["id"]!.GetValue<string>();
    }

    [Fact]
    public async Task 删除团队_名册一并清除_再查404()
    {
        await EnsureSharedOn();
        var tid = await NewTeam("删除用团队A");
        var (_, me) = await _f.Admin.Get("/api/v1/me");
        var adminId = me!["id"]!.GetValue<string>();
        Assert.Equal(HttpStatusCode.OK, (await _f.Admin.Post($"/api/v1/admin/teams/{tid}/roster", new { userId = adminId, role = "owner" })).code);

        var (cd, rj) = await _f.Admin.Delete($"/api/v1/admin/teams/{tid}");
        Assert.Equal(HttpStatusCode.OK, cd);
        Assert.True(rj!["rostersRemoved"]!.GetValue<int>() >= 1);

        var (_, teams) = await _f.Admin.Get("/api/v1/admin/teams");
        Assert.DoesNotContain(tid, teams!.Js());
        Assert.Equal(HttpStatusCode.NotFound, (await _f.Admin.Get($"/api/v1/admin/teams/{tid}/roster")).code);
        // 重复删除 → 404
        Assert.Equal(HttpStatusCode.NotFound, (await _f.Admin.Delete($"/api/v1/admin/teams/{tid}")).code);
    }

    [Fact]
    public async Task 有进行中项目_拒删_归档后可删()
    {
        await EnsureSharedOn();
        var tid = await NewTeam("项目占用团队B");
        var (_, me) = await _f.Admin.Get("/api/v1/me");
        var adminId = me!["id"]!.GetValue<string>();
        Assert.Equal(HttpStatusCode.OK, (await _f.Admin.Post($"/api/v1/admin/teams/{tid}/roster", new { userId = adminId, role = "owner" })).code);
        var (cp, jp) = await _f.Admin.Post("/api/v1/shared-projects", new { teamId = tid, name = "占用项目", company = "公司", track = "", goal = "" });
        Assert.Equal(HttpStatusCode.OK, cp);
        var pid = jp!["projectId"]!.GetValue<string>();

        // 有进行中项目 → 409
        var (cd, dj) = await _f.Admin.Delete($"/api/v1/admin/teams/{tid}");
        Assert.Equal(HttpStatusCode.Conflict, cd);
        Assert.Contains("归档", dj!["message"]!.GetValue<string>());

        // 归档项目后可删
        Assert.Equal(HttpStatusCode.OK, (await _f.Admin.Post($"/api/v1/shared-projects/{pid}/archive", new { archived = true })).code);
        Assert.Equal(HttpStatusCode.OK, (await _f.Admin.Delete($"/api/v1/admin/teams/{tid}")).code);
    }

    [Fact]
    public async Task 一人可加入多个团队_重复加入等于更新资格()
    {
        await EnsureSharedOn();
        var (_, me) = await _f.Admin.Get("/api/v1/me");
        var adminId = me!["id"]!.GetValue<string>();
        var t1 = await NewTeam("多选团队C1");
        var t2 = await NewTeam("多选团队C2");

        // 同一账号加入两个团队
        Assert.Equal(HttpStatusCode.OK, (await _f.Admin.Post($"/api/v1/admin/teams/{t1}/roster", new { userId = adminId, role = "member" })).code);
        Assert.Equal(HttpStatusCode.OK, (await _f.Admin.Post($"/api/v1/admin/teams/{t2}/roster", new { userId = adminId, role = "member" })).code);
        var (_, r1) = await _f.Admin.Get($"/api/v1/admin/teams/{t1}/roster");
        var (_, r2) = await _f.Admin.Get($"/api/v1/admin/teams/{t2}/roster");
        Assert.Contains(r1!.AsArray(), e => e!["userId"]!.GetValue<string>() == adminId && e["status"]!.GetValue<string>() == "active");
        Assert.Contains(r2!.AsArray(), e => e!["userId"]!.GetValue<string>() == adminId && e["status"]!.GetValue<string>() == "active");

        // 同一团队重复加入 → 更新资格（不报错，角色变 lead）
        Assert.Equal(HttpStatusCode.OK, (await _f.Admin.Post($"/api/v1/admin/teams/{t1}/roster", new { userId = adminId, role = "lead" })).code);
        var (_, r1b) = await _f.Admin.Get($"/api/v1/admin/teams/{t1}/roster");
        Assert.Contains(r1b!.AsArray(), e => e!["userId"]!.GetValue<string>() == adminId && e["role"]!.GetValue<string>() == "lead" && e["status"]!.GetValue<string>() == "active");
    }
}
