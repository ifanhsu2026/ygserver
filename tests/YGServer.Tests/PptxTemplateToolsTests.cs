using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using YGServer.Infrastructure;
using YGServer.Kernel;

namespace YGServer.Tests;

public sealed class PptxTemplateToolsTests
{
    private const string TemplateRelative = "assets/templates/投资决策汇报红白灰/投资决策汇报_模板.pptx";

    private static string ResourcesRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !Directory.Exists(Path.Combine(d.FullName, "resources", "agents"))) d = d.Parent;
        return Path.Combine(d!.FullName, "resources");
    }

    private static (ToolContext Ctx, IReadOnlyDictionary<string, ITool> Tools) Setup(string root)
    {
        var target = Path.Combine(root, TemplateRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(Path.Combine(ResourcesRoot(), "templates", "投资决策汇报红白灰", "投资决策汇报_模板.pptx"), target);
        var ctx = new ToolContext { UserId = "u", WorkspaceRoot = root, RunDir = Path.Combine(root, ".run") };
        return (ctx, PptxTemplateTools.Create().ToDictionary(x => x.Name));
    }

    [Fact]
    public async Task Inspect_真实模板给出页型对象与原生图表()
    {
        using var t = new TempDir(); var (ctx, tools) = Setup(t.Path);
        var result = await tools["inspect_pptx_template"].ExecuteAsync(new() { ["template_path"] = TemplateRelative }, ctx, default);
        Assert.True(result.IsSuccess, result.Output);
        var doc = JsonNode.Parse(result.Output)!;
        Assert.Equal(15, doc["slides"]!.AsArray().Count);
        Assert.Contains(doc["slides"]!.AsArray(), s => s!["objects"]!.AsArray().Any(o => o!["series"] != null));
        Assert.Contains(doc["slides"]!.AsArray(), s => s!["objects"]!.AsArray().Any(o => o!["table"] != null));
        Assert.All(doc["slides"]!.AsArray().SelectMany(s => s!["objects"]!.AsArray()), o => Assert.False(string.IsNullOrEmpty(o!["shape_id"]!.GetValue<string>())));
    }

    [Fact]
    public async Task Apply_真实模板保留页型并同步图表工作簿()
    {
        using var t = new TempDir(); var (ctx, tools) = Setup(t.Path);
        var input = Path.Combine(t.Path, TemplateRelative);
        var originalHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(input)));
        var inspected = await tools["inspect_pptx_template"].ExecuteAsync(new() { ["template_path"] = TemplateRelative }, ctx, default);
        var doc = JsonNode.Parse(inspected.Output)!;
        var firstText = doc["slides"]![0]!["objects"]!.AsArray().First(o => o!["text"]!.GetValue<string>().Length > 0);
        var chartSlide = doc["slides"]!.AsArray().First(s => s!["objects"]!.AsArray().Any(o => o!["series"] != null));
        var chart = chartSlide!["objects"]!.AsArray().First(o => o!["series"] != null)!;
        var originalSeries = chart["series"]!.AsArray();
        var categories = originalSeries[0]!["categories"]!.AsArray().Select((x, i) => i == originalSeries[0]!["categories"]!.AsArray().Count - 1 ? "2026E" : x!.GetValue<string>()).ToList();
        var series = new JsonArray();
        foreach (var old in originalSeries)
        {
            var count = old!["values"]!.AsArray().Count;
            series.Add(new JsonObject
            {
                ["name"] = "测试系列-" + old["name"]!.GetValue<string>(),
                ["values"] = new JsonArray(Enumerable.Range(0, count).Select(i => (JsonNode)JsonValue.Create(i + 1.25)).ToArray()),
            });
        }
        var edits = new JsonArray
        {
            new JsonObject
            {
                ["slide"] = 1,
                ["texts"] = new JsonObject { [firstText!["shape_id"]!.GetValue<string>()] = "模板审查测试项目" },
                ["notes"] = "来源：模板工具自动化测试",
            },
            new JsonObject
            {
                ["slide"] = chartSlide["slide"]!.GetValue<int>(),
                ["charts"] = new JsonObject
                {
                    [chart["shape_id"]!.GetValue<string>()] = new JsonObject
                    {
                        ["categories"] = new JsonArray(categories.Select(x => (JsonNode)JsonValue.Create(x)).ToArray()),
                        ["series"] = series,
                    },
                },
            },
        };
        var outputRelative = "outputs/模板审查测试.pptx";
        var applied = await tools["apply_pptx_template"].ExecuteAsync(new()
        {
            ["template_path"] = TemplateRelative,
            ["filename"] = outputRelative,
            ["patch"] = new JsonObject { ["slides"] = edits },
        }, ctx, default);
        Assert.True(applied.IsSuccess, applied.Output);
        var output = Path.Combine(t.Path, outputRelative);
        Assert.Contains("15 页", applied.Output);
        Assert.Contains("3 个原生图表、3 个嵌入工作簿", applied.Output);
        Assert.Equal(originalHash, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(input))));
        Assert.NotEqual(originalHash, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(output))));

        var reread = await tools["inspect_pptx_template"].ExecuteAsync(new() { ["template_path"] = outputRelative }, ctx, default);
        Assert.True(reread.IsSuccess, reread.Output);
        Assert.Contains("模板审查测试项目", reread.Output);
        Assert.Contains("2026E", reread.Output);
        Assert.Contains("测试系列-", reread.Output);

        using var zip = ZipFile.OpenRead(output);
        Assert.Equal(15, zip.Entries.Count(e => RegexSlide(e.FullName)));
        Assert.Equal(3, zip.Entries.Count(e => e.FullName.StartsWith("ppt/embeddings/") && e.FullName.EndsWith(".xlsx")));
        var workbookTexts = new List<string>();
        foreach (var workbook in zip.Entries.Where(e => e.FullName.StartsWith("ppt/embeddings/") && e.FullName.EndsWith(".xlsx")))
        {
            using var stream = workbook.Open(); using var ms = new MemoryStream(); await stream.CopyToAsync(ms);
            using var workbookZip = new ZipArchive(ms, ZipArchiveMode.Read);
            using var reader = new StreamReader(workbookZip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
            workbookTexts.Add(reader.ReadToEnd());
        }
        Assert.Contains(workbookTexts, x => x.Contains("2026E") && x.Contains("测试系列-"));
    }

    [Fact]
    public async Task Apply_拒绝越界和覆盖已有文件()
    {
        using var t = new TempDir(); var (ctx, tools) = Setup(t.Path);
        var denied = await tools["apply_pptx_template"].ExecuteAsync(new()
        {
            ["template_path"] = TemplateRelative, ["filename"] = "../outside.pptx", ["patch"] = new JsonObject { ["slides"] = new JsonArray() },
        }, ctx, default);
        Assert.Equal("path_denied", denied.ErrorCode);
        File.WriteAllBytes(Path.Combine(t.Path, "existing.pptx"), new byte[] { 1 });
        var conflict = await tools["apply_pptx_template"].ExecuteAsync(new()
        {
            ["template_path"] = TemplateRelative, ["filename"] = "existing.pptx", ["patch"] = new JsonObject { ["slides"] = new JsonArray() },
        }, ctx, default);
        Assert.Equal("conflict", conflict.ErrorCode);
        Assert.Single(File.ReadAllBytes(Path.Combine(t.Path, "existing.pptx")));
    }

    private static bool RegexSlide(string name) => System.Text.RegularExpressions.Regex.IsMatch(name, @"^ppt/slides/slide\d+\.xml$");
}
