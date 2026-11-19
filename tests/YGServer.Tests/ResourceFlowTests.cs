using System.Net;
using System.Text.Json.Nodes;
using Xunit;
using YGServer.Kernel;

namespace YGServer.Tests;

public sealed class ResourceFlowTests : IClassFixture<HostFixture>
{
    readonly HostFixture _f;
    public ResourceFlowTests(HostFixture f) { _f = f; }

    [Fact]
    public async Task 资料目录接口与Agent工具都能检索并读取()
    {
        var bob = _f.Bob;
        var (_, created) = await bob.Post("/api/v1/projects", new { name = "目录研究公司", companyName = "目录研究公司" });
        var pid = created!["project"]!["id"]!.GetValue<string>();
        var (code, uploaded) = await bob.Upload($"/api/v1/projects/{pid}/materials", "客户.txt", "客户续约率 92%，今年新增 3 家大客户", new() { ["category"] = "客户" });
        Assert.Equal(HttpStatusCode.Created, code);
        var mid = uploaded!["material"]!["id"]!.GetValue<string>();

        JsonNode? found = null;
        for (var i = 0; i < 40; i++)
        {
            (_, found) = await bob.Get($"/api/v1/resources/search?q={Uri.EscapeDataString("续约率")}&projectId={pid}");
            if (found!["items"]!.AsArray().Count > 0) break;
            await Task.Delay(100);
        }
        var item = found!["items"]!.AsArray().Single(x => x!["type"]!.GetValue<string>() == "material");
        var reference = item["ref"]!.GetValue<string>();
        var (_, read) = await bob.Get($"/api/v1/resources/{Uri.EscapeDataString(reference)}");
        Assert.Contains("新增 3 家", read!["excerpt"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.NotFound, (await _f.Eve.Get($"/api/v1/resources/search?q=续约率&projectId={pid}")).code);

        var conv = await _f.NewConv(bob, pid);
        _f.Gw.Script = (r, n) => r.Messages.Any(m => m.Role == Role.Tool)
            ? FakeGateway.Text("已完成资料检索。")
            : FakeGateway.Call("search_resources", "{\"query\":\"续约率\"}");
        var run = await _f.StartRun(bob, conv, "查一下这个项目的客户续约情况");
        var events = await bob.Events(run);
        Assert.Contains(events, e => e.type == "tool.finished" && e.data["name"]!.GetValue<string>() == "search_resources" && e.data["status"]!.GetValue<string>() == "succeeded");
    }
}
