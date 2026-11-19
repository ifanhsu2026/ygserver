using Xunit;
using System.Text.RegularExpressions;
using YGServer.Infrastructure;
using YGServer.Kernel;

namespace YGServer.Tests;

/// <summary>
/// 一页纸排版与页脚口径的回归测试（1.0.12）。
///
/// 线上真实反馈的两点：
/// ① 「核心竞争力 / 退出路径 / 战略对齐 / 风险与应对」这些 **&lt;ol&gt; 列表小节左侧空出一大块** ——
///    模板 CSS 只设了 `ol,ul{margin-left:3.2mm}`，没重置浏览器默认的 `padding-left:40px`（约 10mm），
///    两者叠加后列表整体右缩，左侧空一块。已修模板 CSS。
/// ② **页脚（数据来源与日期 / 口径与待核）写得太长** —— 逐条检索记录被抄了进去，
///    挤占版面还不可读。已加页脚配额（来源 ≤6 条、待核 ≤5 条、每条 ≤60 字、合计 ≤520 字）
///    与可执行校验 `pdf.footer.max_chars`。
/// </summary>
public sealed class OnepagerLayoutTests
{
    static string ResourcesRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !Directory.Exists(Path.Combine(d.FullName, "resources", "agents"))) d = d.Parent;
        return Path.Combine(d!.FullName, "resources");
    }

    /// <summary>模板 CSS 必须重置列表的 padding-left，否则列表小节左侧会空出一大块。</summary>
    [Fact]
    public void 模板CSS_列表缩进已重置()
    {
        var css = File.ReadAllText(Path.Combine(ResourcesRoot(), "templates", "单页投资摘要固定格式", "单页投资摘要固定格式.css"));
        // 出现 ol,ul 规则时，必须同时重置 margin-left 与 padding-left
        foreach (Match m in Regex.Matches(css, @"ol,ul\{([^}]*)\}"))
        {
            var body = m.Groups[1].Value;
            Assert.True(body.Contains("padding-left"), $"ol/ul 规则缺 padding-left 重置：{{{body}}}");
            Assert.True(body.Contains("margin-left:0"), $"ol/ul 规则应把 margin-left 归零（否则与 padding 叠加）：{{{body}}}");
        }
        Assert.DoesNotContain("ol,ul{margin-left:3.2mm;}", css);   // 旧写法（只设 margin）不得残留
        Assert.DoesNotContain("ol,ul{margin-left:3.3mm;}", css);   // print media 里的旧写法
    }

    /// <summary>规范必须写明页脚配额（否则模型不知道要写短）。</summary>
    [Fact]
    public void 规范_写明页脚配额()
    {
        var n12 = File.ReadAllText(Path.Combine(ResourcesRoot(), "standards", "N", "N-12.md"));
        Assert.Contains("至多 6 条", n12);
        Assert.Contains("至多 5 条", n12);
        Assert.Contains("≤520 字", n12);
    }

    /// <summary>页脚超过上限要被判失败（这是让模型把页脚写短的执行力）。</summary>
    [Fact]
    public void 页脚超上限_判失败_并给出压缩指引()
    {
        var items = CheckSpec.Parse(File.ReadAllText(Path.Combine(ResourcesRoot(), "standards", "N", "N-12.md")));
        var item = items.FirstOrDefault(i => i.Key == "pdf.footer.max_chars");
        Assert.NotNull(item);
        Assert.Equal("520", item!.Value);

        using var tmp = new TempDir();
        var html = Path.Combine(tmp.Path, "x.html");
        var body = new System.Text.StringBuilder();
        body.Append("<html><body><div>正文内容</div>");
        body.Append("<div>数据来源与日期</div><div>");
        for (int i = 0; i < 40; i++) body.Append("[1] 百度百科 2026-01-19 检索；https://example.com/a ").Append(i).Append('；');
        body.Append("</div></body></html>");
        File.WriteAllText(html, body.ToString());

        var r = DeliveryChecker.Check(new[] { html }, new[] { item }).Results.First(x => x.Key == "pdf.footer.max_chars");
        Assert.Equal("fail", r.Verdict);
        Assert.Contains("页脚", r.Detail);
    }

    /// <summary>页脚简洁时必须放行（不能把合格产物误杀）。</summary>
    [Fact]
    public void 页脚简洁_判通过()
    {
        var items = CheckSpec.Parse(File.ReadAllText(Path.Combine(ResourcesRoot(), "standards", "N", "N-12.md")));
        var item = items.First(i => i.Key == "pdf.footer.max_chars");

        using var tmp = new TempDir();
        var html = Path.Combine(tmp.Path, "x.html");
        File.WriteAllText(html, "<html><body><div>正文</div><div>数据来源与日期</div><div>[1] 机构 2026-01-19 定位A；[2] 机构 2026-02-20 定位B。</div></body></html>");
        var r = DeliveryChecker.Check(new[] { html }, new[] { item }).Results.First(x => x.Key == "pdf.footer.max_chars");
        Assert.Equal("pass", r.Verdict);
    }

    /// <summary>整页上限必须收紧到能装下一页（Windows 雅黑下约 3800 字符）。</summary>
    [Fact]
    public void 规范_整页上限已收紧到4000()
    {
        var n12 = File.ReadAllText(Path.Combine(ResourcesRoot(), "standards", "N", "N-12.md"));
        Assert.Contains("html.text.max_chars = 4000", n12);
        Assert.Contains("雅黑", n12);   // 必须写明跨平台字体度量差异
    }
}
