using System.Net;
using Xunit;
using YGServer.Kernel;

namespace YGServer.Tests;

/// <summary>
/// 项目要素嗅探的**完整链路**集成测试（0.9.5）：
/// Agent 真的跑一次 → 调 submit_project_facts → 要素卡落库 → 人确认 → 项目建出来。
///
/// 这条链路上有三处曾经静默失效过（工具没进白名单、sink 拿不到、容器没透传），
/// 所以必须用「真跑一次 Agent」来钉，光调服务层测不出来。
/// </summary>
public sealed class ProjectFactsFlowTests : IClassFixture<HostFixture>
{
    readonly HostFixture _f;
    public ProjectFactsFlowTests(HostFixture f) { _f = f; }

    [Fact]
    public async Task Agent交上来的要素卡_接口能看到_确认后能落进项目()
    {
        var bob = _f.Bob;
        var conv = await _f.NewConv(bob);      // 不绑项目：研究可能没挂项目
        _f.Gw.Script = (r, n) => r.Messages.Any(m => m.Role == Role.Tool)
            ? FakeGateway.Text("已提交项目要素，请确认。")
            : FakeGateway.Call("submit_project_facts",
                "{\"company_name\":\"中科卫星\",\"name\":\"中科卫星 A 轮\",\"sector\":\"商业航天\",\"round\":\"A 轮\","
                + "\"raise_amount\":5000,\"valuation\":30000,\"amount_unit\":\"万元\",\"owner_name\":\"张三\","
                + "\"one_liner_opinion\":\"低轨星座组网需求确定\","
                + "\"source_quote\":\"本轮计划融资 5000 万元，投前估值 3 亿元\",\"source_artifact\":\"中科卫星_单页投资摘要固定格式.html\"}");

        var run = await _f.StartRun(bob, conv, "研究一下中科卫星，输出一页纸");
        var ev = await bob.Events(run);
        Assert.Contains(ev, e => e.type == "receipt" && e.data["summary"]!.GetValue<string>().Contains("中科卫星"));

        // 要素卡落库了，且是「待确认」
        var (code, list) = await bob.Get("/api/v1/project-facts");
        Assert.Equal(HttpStatusCode.OK, code);
        var card = list!.AsArray().First(x => x!["companyName"]!.GetValue<string>() == "中科卫星");
        Assert.Equal("pending", card["status"]!.GetValue<string>());
        var cardId = card["id"]!.GetValue<string>();

        // 字段清单带中文标签，出处也在
        Assert.Contains(card["fields"]!.AsArray(), f => f!["label"]!.GetValue<string>() == "赛道");
        Assert.Contains(card["fields"]!.AsArray(), f => f!["label"]!.GetValue<string>() == "融资金额");
        Assert.False(string.IsNullOrWhiteSpace(card["sourceQuote"]!.GetValue<string>()));

        // 没有同名项目 → 建议新建
        Assert.Empty(card["candidates"]!.AsArray());

        // 人确认 → 新建项目
        var (c2, applied) = await bob.Post($"/api/v1/project-facts/{cardId}/apply", new { mode = "create" });
        Assert.Equal(HttpStatusCode.OK, c2);
        var pid = applied!["projectId"]!.GetValue<string>();

        var (c3, pj) = await bob.Get($"/api/v1/projects/{pid}");
        Assert.Equal(HttpStatusCode.OK, c3);
        Assert.Equal("中科卫星", pj!["project"]!["companyName"]!.GetValue<string>());
        Assert.Equal("商业航天", pj!["project"]!["sector"]!.GetValue<string>());
        Assert.Equal(5000, pj!["project"]!["raiseAmount"]!.GetValue<double>());

        // 处理过的卡状态变 applied，不能再处理
        var (c4, after) = await bob.Get($"/api/v1/project-facts");
        var done = after!.AsArray().First(x => x!["id"]!.GetValue<string>() == cardId);
        Assert.Equal("applied", done["status"]!.GetValue<string>());
        var (c5, _) = await bob.Post($"/api/v1/project-facts/{cardId}/apply", new { mode = "create" });
        Assert.Equal(HttpStatusCode.Conflict, c5);
    }

    [Fact]
    public async Task 只有产出文件也能通过完整Agent链路提交()
    {
        var bob = _f.Bob;
        var conv = await _f.NewConv(bob);
        _f.Gw.Script = (r, n) => r.Messages.Any(m => m.Role == Role.Tool)
            ? FakeGateway.Text("已提交项目要素，请确认。")
            : FakeGateway.Call("submit_project_facts",
                "{\"company_name\":\"云帆机器人\",\"sector\":\"工业机器人\","
                + "\"source_artifact\":\"云帆机器人_一页纸.html\"}");

        var run = await _f.StartRun(bob, conv, "根据产出文件整理云帆机器人的项目要素");
        await bob.Events(run);

        var (code, list) = await bob.Get("/api/v1/project-facts");
        Assert.Equal(HttpStatusCode.OK, code);
        var card = list!.AsArray().First(x => x!["companyName"]!.GetValue<string>() == "云帆机器人");
        Assert.Equal("云帆机器人_一页纸.html", card["sourceArtifact"]!.GetValue<string>());
        Assert.Equal("pending", card["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task 同名已有项目_建议关联_确认后只补空字段()
    {
        var bob = _f.Bob;
        // 先建一个只有公司名和赛道的项目（赛道已填、其余空着）
        var (cp, pj) = await bob.Post("/api/v1/projects", new { name = "蓝海科技 A 轮", companyName = "蓝海科技", sector = "已填的赛道" });
        var pid = pj!["project"]!["id"]!.GetValue<string>();

        var conv = await _f.NewConv(bob);
        _f.Gw.Script = (r, n) => r.Messages.Any(m => m.Role == Role.Tool)
            ? FakeGateway.Text("已提交。")
            : FakeGateway.Call("submit_project_facts",
                "{\"company_name\":\"蓝海科技\",\"sector\":\"商业航天\",\"round\":\"A 轮\",\"raise_amount\":5000,\"amount_unit\":\"万元\","
                + "\"source_quote\":\"本轮计划融资 5000 万元\"}");
        var run = await _f.StartRun(bob, conv, "研究一下蓝海科技");
        await bob.Events(run);

        var (_, list) = await bob.Get("/api/v1/project-facts");
        var card = list!.AsArray().First(x => x!["companyName"]!.GetValue<string>() == "蓝海科技");
        var cardId = card["id"]!.GetValue<string>();

        // 按公司名匹配到唯一候选
        Assert.Single(card["candidates"]!.AsArray());
        Assert.Equal(pid, card["candidates"]![0]!["id"]!.GetValue<string>());

        // 关联落地：只补空字段，已填的赛道不能被覆盖
        var (c2, applied) = await bob.Post($"/api/v1/project-facts/{cardId}/apply", new { mode = "link", targetProjectId = pid });
        Assert.Equal(HttpStatusCode.OK, c2);
        Assert.Equal(pid, applied!["projectId"]!.GetValue<string>());

        var (_, after) = await bob.Get($"/api/v1/projects/{pid}");
        Assert.Equal("已填的赛道", after!["project"]!["sector"]!.GetValue<string>());
        Assert.Equal("A 轮", after!["project"]!["round"]!.GetValue<string>());
        Assert.Equal(5000, after!["project"]!["raiseAmount"]!.GetValue<double>());
    }
}
