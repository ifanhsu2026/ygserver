using System.Text.Json.Nodes;
using Xunit;
using YGServer.Infrastructure;
using YGServer.Kernel;

namespace YGServer.Tests;

public sealed class OnepagerContentTests
{
    static string ResourcesRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !Directory.Exists(Path.Combine(d.FullName, "resources", "agents"))) d = d.Parent;
        return Path.Combine(d!.FullName, "resources");
    }

    [Fact]
    public void 固定单页使用独立深度规范并带来源页脚()
    {
        var agent = JsonNode.Parse(File.ReadAllText(Path.Combine(ResourcesRoot(), "agents", "onepager.json")))!;
        Assert.Contains("N-12", agent["standardIds"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.DoesNotContain("N-01", agent["standardIds"]!.AsArray().Select(x => x!.GetValue<string>()));

        var standard = File.ReadAllText(Path.Combine(ResourcesRoot(), "standards", "N", "N-12.md"));
        Assert.DoesNotContain("全页正文总量约 ≤950", standard);
        Assert.Contains("2800–3300", standard);
        Assert.Contains("数据来源与日期", standard);
        Assert.Contains("口径与待核", standard);

        var template = File.ReadAllText(Path.Combine(ResourcesRoot(), "templates", "单页投资摘要固定格式", "单页投资摘要固定格式_模板.html"));
        Assert.Contains("{{资料来源与日期}}", template);
        Assert.Contains("{{口径与待核}}", template);
    }

    [Fact]
    public void 固定格式机器校验包含内容深度来源和字号()
    {
        var body = File.ReadAllText(Path.Combine(ResourcesRoot(), "standards", "F", "F-06.md"));
        var items = CheckSpec.Parse(body);
        Assert.Contains(items, x => x.Key == "pdf.text.min_chars" && x.Value == "2800");
        Assert.Contains(items, x => x.Key == "html.font.min_px" && x.Value == "7");
        Assert.Contains(items, x => x.Key == "pdf.required" && x.Value == "数据来源与日期");
        Assert.Contains(items, x => x.Key == "pdf.required" && x.Value == "口径与待核");
    }

    [Fact]
    public void 正文长度校验统计可见文字而不是CSS()
    {
        using var t = new TempDir();
        var html = Path.Combine(t.Path, "one.html");
        var pdf = Path.Combine(t.Path, "one.pdf");
        File.WriteAllText(html, "<style>body{font-size:8px}</style><body>" + new string('研', 3000) + "</body>");
        File.WriteAllText(pdf, "%PDF-1.4");
        var report = DeliveryChecker.Check(new[] { pdf }, new[] { new CheckItem("pdf.text.min_chars", "2800") });
        var result = Assert.Single(report.Results);
        Assert.Equal("pass", result.Verdict);
        Assert.Contains("3000", result.Detail);
    }

    [Fact]
    public void 字号校验拒绝把表格压到不可读大小()
    {
        using var t = new TempDir();
        var html = Path.Combine(t.Path, "one.html");
        File.WriteAllText(html, "<style>:root{--body-size:7.1px;--table-size:6.5px}</style><body>x</body>");
        var report = DeliveryChecker.Check(new[] { html }, new[] { new CheckItem("html.font.min_px", "7") });
        var result = Assert.Single(report.Results);
        Assert.Equal("fail", result.Verdict);
        Assert.Contains("6.5", result.Detail);
    }
}
