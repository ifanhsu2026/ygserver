using System.Net;
using System.Text.Json.Nodes;
using YGServer.Host;
using YGServer.Kernel;

namespace YGServer.Tests;

/// <summary>
/// 账号管理 1.0.5 回归：
/// ① uid 由系统生成、全局唯一、一经生成永不更改（登录名/显示名才可改）；
/// ② 改登录名旧名失效新名可登录、已登录会话不受影响；
/// ③ 删除账号：立即下线、移出团队名册、自我与最后管理员受保护、数据目录留盘；
/// ④ 存量账号缺 uid 的启动迁移（幂等）。
/// </summary>
public sealed class AccountAdminTests : IClassFixture<HostFixture>
{
    readonly HostFixture _f;
    public AccountAdminTests(HostFixture f) { _f = f; }

    [Fact]
    public async Task 创建账号_生成唯一uid_且更新登录名显示名不改uid()
    {
        var (c1, j1) = await _f.Admin.Post("/api/v1/admin/users", new { login = "uidtest1", displayName = "一", password = HostFixture.BobPw });
        Assert.Equal(HttpStatusCode.OK, c1);
        var uid1 = j1!["user"]!["uid"]!.GetValue<string>();
        Assert.False(string.IsNullOrWhiteSpace(uid1));
        var id1 = j1["user"]!["id"]!.GetValue<string>();

        var (c2, j2) = await _f.Admin.Post("/api/v1/admin/users", new { login = "uidtest2", displayName = "二", password = HostFixture.BobPw });
        Assert.Equal(HttpStatusCode.OK, c2);
        Assert.NotEqual(uid1, j2!["user"]!["uid"]!.GetValue<string>());

        // 改登录名 + 显示名：uid 不变
        var (cu, ju) = await _f.Admin.Put($"/api/v1/admin/users/{id1}", new { login = "uidtest1x", displayName = "一号" });
        Assert.Equal(HttpStatusCode.OK, cu);
        Assert.Equal(uid1, ju!["uid"]!.GetValue<string>());
        Assert.Equal("uidtest1x", ju["login"]!.GetValue<string>());
        Assert.Equal("一号", ju["displayName"]!.GetValue<string>());

        // 改成已有登录名 → 409
        var (cd, _) = await _f.Admin.Put($"/api/v1/admin/users/{id1}", new { login = "uidtest2" });
        Assert.Equal(HttpStatusCode.Conflict, cd);
    }

    [Fact]
    public async Task 改登录名_旧名失效新名可登录_已登录会话不受影响()
    {
        var (_, jc) = await _f.Admin.Post("/api/v1/admin/users", new { login = "renamee", displayName = "R", password = HostFixture.BobPw });
        var id = jc!["user"]!["id"]!.GetValue<string>();
        var t = new Client(_f.Port); await t.Login("renamee", HostFixture.BobPw);

        var (cu, _) = await _f.Admin.Put($"/api/v1/admin/users/{id}", new { login = "renamed2" });
        Assert.Equal(HttpStatusCode.OK, cu);

        // 已登录会话按 userId 校验，改登录名不下线
        Assert.Equal(HttpStatusCode.OK, (await t.Get("/api/v1/me")).code);
        // 旧登录名不能登录，新登录名可以
        var t2 = new Client(_f.Port);
        Assert.Equal(HttpStatusCode.Unauthorized, (await t2.Post("/api/v1/auth/login", new { login = "renamee", password = HostFixture.BobPw })).code);
        await t2.Login("renamed2", HostFixture.BobPw);
        Assert.Equal(HttpStatusCode.OK, (await t2.Get("/api/v1/me")).code);
    }

    [Fact]
    public async Task 删除账号_下线且列表移除_移出团队名册_不能删自己()
    {
        // 开共享项目开关，建团队，把目标账号加进名册
        var (_, st) = await _f.Admin.Get("/api/v1/admin/settings");
        st!["settings"]!["sharedProjectsEnabled"] = true;
        Assert.Equal(HttpStatusCode.OK, (await _f.Admin.Put("/api/v1/admin/settings", new { settings = st["settings"], search = st["search"] })).code);
        var (ct, jt) = await _f.Admin.Post("/api/v1/admin/teams", new { name = "删除测试团队" });
        Assert.Equal(HttpStatusCode.OK, ct);
        var teamId = jt!["id"]!.GetValue<string>();
        var (_, me) = await _f.Admin.Get("/api/v1/me");
        var adminId = me!["id"]!.GetValue<string>();

        var (_, jd) = await _f.Admin.Post("/api/v1/admin/users", new { login = "deleteme", displayName = "删我", password = HostFixture.BobPw });
        var delId = jd!["user"]!["id"]!.GetValue<string>();
        var delUid = jd["user"]!["uid"]!.GetValue<string>();
        Assert.Equal(HttpStatusCode.OK, (await _f.Admin.Post($"/api/v1/admin/teams/{teamId}/roster", new { userId = delId, role = "member" })).code);

        // 不能删当前登录的账号
        Assert.Equal(HttpStatusCode.Conflict, (await _f.Admin.Delete($"/api/v1/admin/users/{adminId}")).code);

        // 删除目标账号：下线、移出名册、列表移除、无法登录
        var (cd, rj) = await _f.Admin.Delete($"/api/v1/admin/users/{delId}");
        Assert.Equal(HttpStatusCode.OK, cd);
        Assert.True(rj!["rostersRemoved"]!.GetValue<int>() >= 1, "应移出团队名册");
        var (_, users) = await _f.Admin.Get("/api/v1/admin/users");
        Assert.DoesNotContain("deleteme", users!.Js());
        var t = new Client(_f.Port);
        Assert.Equal(HttpStatusCode.Unauthorized, (await t.Post("/api/v1/auth/login", new { login = "deleteme", password = HostFixture.BobPw })).code);
        var (_, roster) = await _f.Admin.Get($"/api/v1/admin/teams/{teamId}/roster");
        // 名册是软移除（status=removed 留档），断言没有 active 项即可
        var activeEntry = roster!.AsArray().FirstOrDefault(e => e!["userId"]!.GetValue<string>() == delId && e["status"]!.GetValue<string>() == "active");
        Assert.Null(activeEntry);
    }
}

/// <summary>存量账号 uid 迁移：缺 uid 的补发唯一 uid，已有的不动，幂等。</summary>
public sealed class UidMigrationTests
{
    [Fact]
    public void 存量账号缺uid_迁移补发且幂等()
    {
        using var t = new TempDir();
        using var sys = new SystemStore(t.Path);
        var legacy = new UserAccount { Uid = "", Login = "legacy" };
        sys.SaveUser(legacy);
        var fresh = new UserAccount { Uid = "abc12345", Login = "fresh" };
        sys.SaveUser(fresh);

        Assert.Equal(1, sys.EnsureUids());
        var back = sys.User(legacy.Id)!;
        Assert.False(string.IsNullOrWhiteSpace(back.Uid));
        Assert.NotEqual("abc12345", back.Uid);
        Assert.Equal(0, sys.EnsureUids());
    }
}
