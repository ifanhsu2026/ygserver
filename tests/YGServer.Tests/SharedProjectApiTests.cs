using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using YGServer.Host;
using YGServer.Infrastructure;
using YGServer.Projects;

namespace YGServer.Tests;

/// <summary>
/// 共享项目的 HTTP 层集成测试（0.7.1 第 2 弹 2b）。
///
/// 与 <see cref="SharedScopeTests"/>（服务层）互补：这里起**真的 Web 应用**、走**真的 HTTP 请求**，
/// 证明授权判定在真实接口上生效，而不只是服务层自洽。
/// </summary>
public sealed class SharedProjectApiTests : IClassFixture<HostFixture>
{
    readonly HostFixture F;
    public SharedProjectApiTests(HostFixture f) { F = f; }

    [Fact]
    public async Task 共享项目_成员可读_未入选者404_团队长才能改阶段()
    {
        var sys = F.App.Services.GetRequiredService<SystemStore>();
        var access = F.App.Services.GetRequiredService<ProjectAccess>();
        var adminSvc = F.App.Services.GetRequiredService<SharedProjectAdmin>();

        var adminId = sys.Users().First(u => u.IsAdmin).Id;

        // ① 开关关闭时：即使已登录、即使身份正确，也必须 403 feature_disabled
        var stOff = sys.Settings(); stOff.SharedProjectsEnabled = false; sys.SaveSettings(stOff);
        var (offCode, offJ) = await F.Bob.Post("/api/v1/shared-projects", new { teamId = "x", name = "y" });
        Assert.Equal(HttpStatusCode.Forbidden, offCode);
        Assert.Equal("feature_disabled", offJ!["code"]!.GetValue<string>());

        // ② 打开开关继续测（生产按方案 §6 灰度开启）
        var st = sys.Settings(); st.SharedProjectsEnabled = true; sys.SaveSettings(st);

        try
        {
            var bobId = F.BobId;
            var team = adminSvc.CreateTeam("集成测试团队", adminId);
            adminSvc.AddRoster(team.Id, adminId, "owner", adminId);
            adminSvc.AddRoster(team.Id, bobId, "lead", adminId);
            adminSvc.AddRoster(team.Id, F.EveId, "member", adminId);   // Eve 在名册里，但不是团队长

            // 团队长（名册 lead）可以建项目
            var (code, j) = await F.Bob.Post("/api/v1/shared-projects", new { teamId = team.Id, name = "集成测试项目", company = "测试公司" });
            Assert.Equal(HttpStatusCode.OK, code);
            var pid = j!["projectId"]!.GetValue<string>();

            // 成员本人可见
            var (okCode, okJ) = await F.Bob.Get($"/api/v1/shared-projects/{pid}");
            Assert.Equal(HttpStatusCode.OK, okCode);
            Assert.Equal("集成测试项目", okJ!["name"]!.GetValue<string>());

            // 未被选入项目的其他用户 → 404（不可见，不透露存在）
            var (nf, _) = await F.Eve.Get($"/api/v1/shared-projects/{pid}");
            Assert.Equal(HttpStatusCode.NotFound, nf);

            // 未入选者连列表里也看不到（列表返回的是数组）
            var (_, list) = await F.Eve.Get("/api/v1/shared-projects");
            Assert.DoesNotContain(list!.AsArray(), x => x!["projectId"]!.GetValue<string>() == pid);

            // 未入选者调项目接口 → 404（不可见优先于权限不足）
            var (nfStage, _) = await F.Eve.Get($"/api/v1/projects/{pid}/stage/check?to=screening");
            Assert.Equal(HttpStatusCode.NotFound, nfStage);

            // 把 Eve 加入项目后 → 可见
            var (addCode, _) = await F.Bob.Patch($"/api/v1/shared-projects/{pid}/members", new { add = new[] { F.EveId } });
            Assert.Equal(HttpStatusCode.OK, addCode);
            var (nowOk, _) = await F.Eve.Get($"/api/v1/shared-projects/{pid}");
            Assert.Equal(HttpStatusCode.OK, nowOk);

            // 已是成员但不是团队长 → 推进阶段校验 403
            var (forbidden, _) = await F.Eve.Get($"/api/v1/projects/{pid}/stage/check?to=screening");
            Assert.Equal(HttpStatusCode.Forbidden, forbidden);

            // 撤销后立即失效 → 404
            var (rmCode, _) = await F.Bob.Patch($"/api/v1/shared-projects/{pid}/members", new { remove = new[] { F.EveId } });
            Assert.Equal(HttpStatusCode.OK, rmCode);
            var (gone, _) = await F.Eve.Get($"/api/v1/shared-projects/{pid}");
            Assert.Equal(HttpStatusCode.NotFound, gone);
        }
        finally
        {
            var st2 = sys.Settings(); st2.SharedProjectsEnabled = false; sys.SaveSettings(st2);
        }
    }
}
