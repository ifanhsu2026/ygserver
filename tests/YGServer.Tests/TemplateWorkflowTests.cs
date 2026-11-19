using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using YGServer.Host;
using YGServer.Infrastructure;
using YGServer.Kernel;

namespace YGServer.Tests;

public sealed class TemplateWorkflowTests
{
    private static string ResourcesRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !Directory.Exists(Path.Combine(d.FullName, "resources", "agents"))) d = d.Parent;
        return Path.Combine(d!.FullName, "resources");
    }

    [Fact]
    public void Pdf_默认保留模板Page规则_显式版式仍可覆盖()
    {
        var root = Path.Combine(ResourcesRoot(), "templates", "单页投资摘要固定格式");
        var html = File.ReadAllText(Path.Combine(root, "单页投资摘要固定格式_模板.html"));
        var templatesRoot = Path.Combine(ResourcesRoot(), "templates");
        var inlined = TemplateStyleInliner.Inline(html, Path.Combine(Path.GetTempPath(), "none"), templatesRoot).Html;
        Assert.Equal(inlined, PdfRenderer.InjectPageCss(inlined, PageFormats.A4Portrait, preserveExisting: true));
        var overridden = PdfRenderer.InjectPageCss(inlined, PageFormats.A4Portrait);
        // 显式覆盖尺寸，但保留模板自己的 margin:0 —— 注入 18mm 会把整版挤偏、溢出到第二页。
        Assert.Contains("size: 210mm 297mm", overridden);
        Assert.Contains("margin: 0", overridden);
        Assert.DoesNotContain("margin: 18mm", overridden);
        var generic = PdfRenderer.InjectPageCss("<html><body>x</body></html>", PageFormats.A4Portrait, preserveExisting: true);
        Assert.Contains("size: 210mm 297mm", generic);
    }

    [Fact]
    public async Task Pdf_真实单页模板经GenerateDocument产出一页A4()
    {
        var browser = Environment.GetEnvironmentVariable("YGSERVER_TEST_BROWSER");
        if (string.IsNullOrEmpty(browser)) return;
        using var t = new TempDir();
        var root = Path.Combine(ResourcesRoot(), "templates", "单页投资摘要固定格式");
        var html = Regex.Replace(File.ReadAllText(Path.Combine(root, "单页投资摘要固定格式_模板.html")), @"\{\{[^}]+\}\}", "待核");
        var tool = DocTools.Create(t.Path, false, Path.Combine(ResourcesRoot(), "templates")).Single(x => x.Name == "generate_document");
        var ctx = new ToolContext { UserId = "u", WorkspaceRoot = t.Path, RunDir = Path.Combine(t.Path, ".run") };
        var result = await tool.ExecuteAsync(new() { ["filename"] = "one.html", ["format"] = "html", ["content"] = html }, ctx, default);
        Assert.True(result.IsSuccess, result.Output);
        var htmlPath = Path.Combine(t.Path, "one.html");
        var pdfPath = Path.Combine(t.Path, "one.pdf");
        var (ok, error) = await PdfRenderer.RenderAsync(browser, htmlPath, pdfPath, PageFormats.A4Portrait, default, preserveExistingPage: true);
        Assert.True(ok, error);
        using var document = UglyToad.PdfPig.PdfDocument.Open(pdfPath);
        var pages = document.GetPages().ToList();
        Assert.Single(pages);
        Assert.True(Math.Abs(pages[0].Width - 595.28) <= 4 && Math.Abs(pages[0].Height - 841.89) <= 4);
    }

    [Fact]
    public void PresetSync_系统预置完整对齐_人工修改不被覆盖()
    {
        using var t = new TempDir(); using var sys = new SystemStore(t.Path);
        var models = new ModelCatalog(sys); var agents = new AgentCatalog(sys); var res = new FileResources(ResourcesRoot());
        agents.ImportPresets(ResourcesRoot(), models, res, "old");
        var one = agents.All().Single(x => x.PresetKey == "onepager");
        one.StandardIds = new() { "F-01" }; one.Soul = "系统旧版"; agents.Save(one, "preset-sync");
        agents.ImportPresets(ResourcesRoot(), models, res, "new");
        one = agents.Get(one.Id)!;
        Assert.Equal(new[] { "N-12", "X-01", "F-06", "E-01", "D-01" }, one.StandardIds);
        Assert.DoesNotContain("F-01", one.StandardIds);
        Assert.Equal(agents.PresetFromFile(ResourcesRoot(), "onepager")!.Soul, one.Soul);

        one.StandardIds = new() { "CUSTOM" }; one.Soul = "人工定制"; agents.Save(one, "administrator");
        agents.ImportPresets(ResourcesRoot(), models, res, "latest");
        one = agents.Get(one.Id)!;
        Assert.Contains("CUSTOM", one.StandardIds);
        Assert.Equal("人工定制", one.Soul);
    }
}

public sealed class WorkspaceTemplateSeedingTests : IClassFixture<HostFixture>
{
    private readonly HostFixture _f;
    public WorkspaceTemplateSeedingTests(HostFixture f) => _f = f;

    [Fact]
    public async Task 初始化和后建用户都立即获得模板_投决Agent获得模板工具()
    {
        var me = await _f.Admin.Get("/api/v1/me");
        AssertTemplateFiles(me.json!["id"]!.GetValue<string>());
        var created = await _f.Admin.Post("/api/v1/admin/users", new { login = "template-" + Guid.NewGuid().ToString("N"), password = HostFixture.BobPw });
        Assert.Equal(System.Net.HttpStatusCode.OK, created.code);
        AssertTemplateFiles(created.json!["user"]!["id"]!.GetValue<string>());

        var meta = await _f.Admin.Get("/api/v1/admin/agents/meta");
        var tools = meta.json!["tools"]!.AsArray().Select(x => x!["name"]!.GetValue<string>()).ToList();
        Assert.Contains("inspect_pptx_template", tools);
        Assert.Contains("apply_pptx_template", tools);
        var agents = await _f.Admin.Get("/api/v1/admin/agents");
        var pitch = agents.json!.AsArray().Single(x => x!["presetKey"]!.GetValue<string>() == "pitch");
        Assert.Contains("inspect_pptx_template", pitch["enabledToolIds"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Contains("apply_pptx_template", pitch["enabledToolIds"]!.AsArray().Select(x => x!.GetValue<string>()));
    }

    private void AssertTemplateFiles(string uid)
    {
        var root = Path.Combine(_f.App.Services.GetRequiredService<UserStores>().UserRoot(uid), "files", "assets", "templates");
        Assert.True(File.Exists(Path.Combine(root, "单页投资摘要固定格式", "单页投资摘要固定格式_模板.html")));
        Assert.True(File.Exists(Path.Combine(root, "投资决策汇报红白灰", "投资决策汇报_模板.pptx")));
    }
}
