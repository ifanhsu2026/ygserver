using System.IO.Compression;
using System.Text.RegularExpressions;
using YGServer.Infrastructure;
using YGServer.Kernel;

namespace YGServer.Tests;

public sealed class TemplateChainRegressionTests
{
    private static string ResourcesRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !Directory.Exists(Path.Combine(d.FullName, "resources", "agents"))) d = d.Parent;
        return Path.Combine(d!.FullName, "resources");
    }

    [Fact]
    public void OfficialPolisher_中文标点规范化且保护URL()
    {
        Assert.Equal("关于 A： test； （ok）……", OfficialDocumentPolisher.Polish("关于 A: test; (ok)..."));
        Assert.Equal("“测试”", OfficialDocumentPolisher.Polish("\"测试\""));
        const string url = "https://example.com/a,b";
        const string linked = "资料见 " + url + " ，后续说明。";
        Assert.Equal(linked, OfficialDocumentPolisher.Polish(linked));
    }

    [Fact]
    public async Task GenerateDocument_officialAgent应用GB_T公文版式()
    {
        using var t = new TempDir();
        var tool = DocTools.Create(t.Path, false).Single(x => x.Name == "generate_document");
        var ctx = new ToolContext
        {
            UserId = "u",
            WorkspaceRoot = t.Path,
            RunDir = Path.Combine(t.Path, ".run"),
            Agent = new AgentDefinition { PresetKey = "official" },
        };
        const string content = """
        **一、总体情况**
        关于公司 funding: test; (ok)...
        **（一）经营情况**
        正文第一段。

        | 指标 | 数值 |
        |---|---:|
        | 收入 | 100 |
        """;
        var result = await tool.ExecuteAsync(new() { ["filename"] = "财务情况请示.docx", ["format"] = "docx", ["content"] = content }, ctx, default);
        Assert.True(result.IsSuccess, result.Output);
        Assert.Contains("GB/T 9704", result.Output);

        var path = Path.Combine(t.Path, "财务情况请示.docx");
        using var zip = ZipFile.OpenRead(path);
        var document = zip.GetEntry("word/document.xml")!;
        var settings = zip.GetEntry("word/settings.xml")!;
        var footer1 = zip.GetEntry("word/footer1.xml")!;
        var footer2 = zip.GetEntry("word/footer2.xml")!;
        Assert.NotNull(settings);
        Assert.NotNull(footer1);
        Assert.NotNull(footer2);

        var xml = await new StreamReader(document.Open()).ReadToEndAsync();
        var settingsXml = await new StreamReader(settings.Open()).ReadToEndAsync();
        var footerXml = await new StreamReader(footer1.Open()).ReadToEndAsync();
        Assert.Contains("w:top=\"2098\"", xml);
        Assert.Contains("w:right=\"1474\"", xml);
        Assert.Contains("w:bottom=\"1984\"", xml);
        Assert.Contains("w:left=\"1588\"", xml);
        Assert.Contains("w:evenAndOddHeaders", settingsXml);
        Assert.Contains("PAGE", footerXml);
        Assert.Contains("w:eastAsia=\"仿宋_GB2312\"", xml);
        Assert.Contains("w:eastAsia=\"黑体\"", xml);
        Assert.Contains("w:eastAsia=\"楷体_GB2312\"", xml);
        Assert.Matches(Regex.Escape("w:line=\"560\"") + ".*" + Regex.Escape("w:lineRule=\"exact\""), xml);
        Assert.Contains("关于公司 funding： test； （ok）……", xml);
        Assert.Contains("<w:tbl>", xml);
    }

    [Fact]
    public async Task GenerateDocument_pitchAgent禁止退回通用PPTX()
    {
        using var t = new TempDir();
        var tool = DocTools.Create(t.Path, false).Single(x => x.Name == "generate_document");
        var ctx = new ToolContext
        {
            UserId = "u",
            WorkspaceRoot = t.Path,
            RunDir = Path.Combine(t.Path, ".run"),
            Agent = new AgentDefinition { PresetKey = "pitch" },
        };
        var result = await tool.ExecuteAsync(new() { ["filename"] = "generic.pptx", ["format"] = "pptx", ["content"] = "# 标题\n\n内容" }, ctx, default);
        Assert.False(result.IsSuccess);
        Assert.Equal("template_required", result.ErrorCode);
    }

    [Fact]
    public void DeliveryChecker_投决PPTX必须保留原生图表和工作簿下限()
    {
        using var t = new TempDir();
        var pptx = Path.Combine(t.Path, "deck.pptx");
        using (var zip = ZipFile.Open(pptx, ZipArchiveMode.Create))
        {
            for (var i = 1; i <= 2; i++)
            {
                zip.CreateEntry($"ppt/charts/chart{i}.xml");
                zip.CreateEntry($"ppt/embeddings/Microsoft_Excel_Worksheet{i}.xlsx");
            }
        }
        var pass = DeliveryChecker.Check(new[] { pptx }, new[] { new CheckItem("pptx.charts.min", "2"), new CheckItem("pptx.workbooks.min", "2") });
        Assert.True(pass.Passed, pass.Summary);
        var fail = DeliveryChecker.Check(new[] { pptx }, new[] { new CheckItem("pptx.charts.min", "3"), new CheckItem("pptx.workbooks.min", "3") });
        Assert.False(fail.Passed);
        Assert.Equal(2, fail.FailCount);
    }

    [Fact]
    public void DeliveryChecker_真实红白灰模板通过投决机器验收()
    {
        var resources = new FileResources(ResourcesRoot());
        var checks = resources.AllStandards.Where(s => s.Id is "F-07" or "D-02").SelectMany(s => s.Checks).ToList();
        Assert.Contains(checks, c => c.Key == "pptx.charts.min" && c.Value == "3");
        Assert.Contains(checks, c => c.Key == "pptx.workbooks.min" && c.Value == "3");
        var template = Path.Combine(ResourcesRoot(), "templates", "投资决策汇报红白灰", "投资决策汇报_模板.pptx");

        var report = DeliveryChecker.Check(new[] { template }, checks);

        Assert.True(report.Passed, report.Summary);
    }
}
