using System.Text.RegularExpressions;
using UglyToad.PdfPig.DocumentLayoutAnalysis;
using YGServer.Host;
using YGServer.Infrastructure;
using YGServer.Kernel;

namespace YGServer.Tests;

/// <summary>
/// PDF 版面回归：@page 边距注入会把「固定格式」模板的版面整体挤偏。
///
/// 现象（用户实机反馈）：一页纸 PDF 里列表小节（核心竞争力 / 退出路径 / 战略对齐 / 风险与应对）
/// 左侧空出一大块、整版偏右、多出一页。根因是固定格式模板靠 @page{margin:0} + .page 自身 padding 定版，
/// 而渲染前又把 @page 覆盖成 margin:18mm —— 两个边距叠加，内容右移约 16mm 并超出可打印宽度。
/// </summary>
public sealed class PdfPageLayoutRegressionTests
{
    private static string ResourcesRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !Directory.Exists(Path.Combine(d.FullName, "resources", "agents"))) d = d.Parent;
        return Path.Combine(d!.FullName, "resources");
    }

    [Fact]
    public void 注入page规则_覆盖尺寸但保留模板原边距()
    {
        var html = "<html><head><style>@page{size:A4 portrait;margin:0;}</style></head><body>x</body></html>";
        var outp = PdfRenderer.InjectPageCss(html, PageFormats.A4Portrait);
        Assert.Contains("size: 210mm 297mm", outp);
        Assert.Contains("margin: 0", outp);
        Assert.DoesNotContain("margin: 18mm", outp);
    }

    [Fact]
    public void 没有page规则时才注入默认边距()
    {
        var outp = PdfRenderer.InjectPageCss("<html><body>x</body></html>", PageFormats.A4Portrait);
        Assert.Contains("size: 210mm 297mm", outp);
        Assert.Contains("margin: 18mm", outp);
    }

    [Fact]
    public void 显式指定横向版式_仍保留模板边距()
    {
        var html = "<html><head><style>@page{size:A4 portrait;margin:0;}</style></head><body>x</body></html>";
        var outp = PdfRenderer.InjectPageCss(html, PageFormats.A4Landscape);
        Assert.Contains("size: 297mm 210mm", outp);
        Assert.Contains("margin: 0", outp);
        Assert.DoesNotContain("margin: 18mm", outp);
    }

    [Fact]
    public void 保留既有规则时原样返回()
    {
        var html = "<html><head><style>@page{size:A4 portrait;margin:0;}</style></head><body>x</body></html>";
        Assert.Equal(html, PdfRenderer.InjectPageCss(html, PageFormats.A4Portrait, preserveExisting: true));
    }

    /// <summary>
    /// 端到端：模拟 Agent 调用 generate_document 时显式传 page_format（preserveExisting=false），
    /// 用真实浏览器渲染一页纸模板，断言小节标题没有被右移、列表项没有额外缩进、仍是单页 A4。
    /// </summary>
    [Fact]
    public async Task 一页纸模板_显式指定版式后版面不被右移()
    {
        var browser = Environment.GetEnvironmentVariable("YGSERVER_TEST_BROWSER");
        if (string.IsNullOrEmpty(browser)) return;
        using var t = new TempDir();
        var root = Path.Combine(ResourcesRoot(), "templates", "单页投资摘要固定格式");
        var html = Regex.Replace(File.ReadAllText(Path.Combine(root, "单页投资摘要固定格式_模板.html")), @"\{\{[^}]+\}\}", "待核");
        // 必须走 generate_document：模板样式（含 @page{margin:0}）是在这一步内联进 HTML 的。
        // 直接读模板 HTML 文件没有样式，也就没有 @page，渲染器会按普通文档注入 18mm 边距 —— 那正是旧 bug 的表现。
        var tool = DocTools.Create(t.Path, false, Path.Combine(ResourcesRoot(), "templates")).Single(x => x.Name == "generate_document");
        var ctx = new ToolContext { UserId = "u", WorkspaceRoot = t.Path, RunDir = Path.Combine(t.Path, ".run") };
        var result = await tool.ExecuteAsync(new() { ["filename"] = "one.html", ["format"] = "html", ["content"] = html }, ctx, default);
        Assert.True(result.IsSuccess, result.Output);
        var htmlPath = Path.Combine(t.Path, "one.html");
        var pdfPath = Path.Combine(t.Path, "one.pdf");
        // preserveExisting=false：等价于 Agent 传了 page_format=a4_portrait 的情形。
        var (ok, error) = await PdfRenderer.RenderAsync(browser, htmlPath, pdfPath, PageFormats.A4Portrait, default, preserveExistingPage: false);
        Assert.True(ok, error);
        using var document = UglyToad.PdfPig.PdfDocument.Open(pdfPath);
        var pages = document.GetPages().ToList();
        Assert.Single(pages);
        Assert.True(Math.Abs(pages[0].Width - 595.28) <= 4 && Math.Abs(pages[0].Height - 841.89) <= 4);

        var words = pages[0].GetWords().ToList();
        var title = words.FirstOrDefault(w => w.Text.Contains("核心竞争力"));
        Assert.NotNull(title);
        // 正常版式：页面左边距 8mm + .page 内边距，小节标题左边界约 30pt。
        // 边距被叠加时会右移到 70pt 以上 —— 这正是用户圈出的「左侧空出一大块 / 整版偏右」。
        Assert.True(title!.BoundingBox.Left < 60, $"小节标题左边界应为约 30pt，实际 {title.BoundingBox.Left:F1}pt（版面被右移）");

        // 标题正下方第一个词是该小节的列表首项，不应比标题更靠右（此前列表会多出约 9~10mm 缩进）。
        var below = words.Where(w => w.BoundingBox.Top < title.BoundingBox.Top - 2)
            .OrderByDescending(w => w.BoundingBox.Top).ToList();
        Assert.NotEmpty(below);
        var first = below[0];
        Assert.True(first.BoundingBox.Left - title.BoundingBox.Left < 40,
            $"列表首项左边界 {first.BoundingBox.Left:F1}pt 比标题 {title.BoundingBox.Left:F1}pt 右移过多（列表缩进异常）");
    }
}
