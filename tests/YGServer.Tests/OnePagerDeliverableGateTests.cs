using System.Text;
using YGServer.Infrastructure;
using YGServer.Kernel;

namespace YGServer.Tests;

/// <summary>
/// 交付物收敛与页脚口径回归（1.0.18）。
///
/// 背景：2026-11-19 用户实机反馈两件事 —— ①「他怎么交付了那么多产物」：一轮交出 4 个附件，
/// 其中两个（缺料清单的 .html/.pdf）是**过程稿**，真正的交付物只有正文 HTML + 同版 PDF；
/// ②「末尾的那个资料来源，压缩简述，太多了」：页脚把四条「0 命中」的检索过程逐条抄进了来源栏，
/// 形式上没超 520 字配额，但对读者零信息量。
/// </summary>
public sealed class OnePagerDeliverableGateTests
{
    private const string DeficitText =
        "<p>本次任务未检索到任何「星火时空」原始资料，可核验的公司事实为零，故不产出投资判断。</p>";

    private static string Write(TempDir t, string name, string body)
    {
        var p = Path.Combine(t.Path, name);
        File.WriteAllText(p, body, Encoding.UTF8);
        return p;
    }

    /// <summary>有最终稿时，资料缺口稿（过程稿）不进交付物。</summary>
    [Fact]
    public void 最终交付物_过程稿不进交付列表()
    {
        using var t = new TempDir();
        var gapHtml = Write(t, "缺口清单.html", "<html><body>" + DeficitText + "</body></html>");
        var gapPdf = Write(t, "缺口清单.pdf", "%PDF-1.4\n1 0 obj<</Type /Pages /Count 1 /Kids[]>>endobj\n%%EOF");
        var finalHtml = Write(t, "正式稿.html", "<html><body><p>正文有真实内容。</p></body></html>");
        var finalPdf = Write(t, "正式稿.pdf", "%PDF-1.4\n1 0 obj<</Type /Pages /Count 1 /Kids[]>>endobj\n%%EOF");

        var finals = DeliveryAssessment.FinalArtifacts(new[] { gapHtml, gapPdf, finalHtml, finalPdf });

        Assert.DoesNotContain(gapHtml, finals);
        Assert.DoesNotContain(gapPdf, finals);
        Assert.Contains(finalHtml, finals);
        Assert.Contains(finalPdf, finals);
        Assert.Equal(2, finals.Count);
    }

    /// <summary>只有一组缺口稿时**必须全留** —— 否则用户什么都拿不到。</summary>
    [Fact]
    public void 最终交付物_只有一组缺口稿时全留()
    {
        using var t = new TempDir();
        var gapHtml = Write(t, "缺口清单.html", "<html><body>" + DeficitText + "</body></html>");
        var gapPdf = Write(t, "缺口清单.pdf", "%PDF-1.4\n1 0 obj<</Type /Pages /Count 1 /Kids[]>>endobj\n%%EOF");

        var finals = DeliveryAssessment.FinalArtifacts(new[] { gapHtml, gapPdf });
        Assert.Equal(2, finals.Count);
    }

    /// <summary>
    /// 全是缺口稿时取「最成型」的一组 —— 线上那轮就是这个形态：
    /// 「待补资料与核验清单.md/html/pdf」是草稿，「单页投资摘要固定格式.html/pdf」才是按模板出的最终稿。
    /// 两者内容都是「未披露/待填」占位（**都是缺口稿**），只按「是不是缺料稿」分不出主次，
    /// 得靠「有没有按一页纸模板出」。
    /// </summary>
    [Fact]
    public void 最终交付物_全是缺口稿时取最成型的一组()
    {
        using var t = new TempDir();
        var scratchHtml = Write(t, "待补资料与核验清单.html", "<html><body>" + DeficitText + "</body></html>");
        var scratchPdf = Write(t, "待补资料与核验清单.pdf", "%PDF-1.4\n1 0 obj<</Type /Pages /Count 1 /Kids[]>>endobj\n%%EOF");
        var finalHtml = Write(t, "单页投资摘要固定格式.html",
            "<html><body><b>二、核心竞争力</b><b>数据来源与日期</b><b>口径与待核</b>" + DeficitText + "</body></html>");
        var finalPdf = Write(t, "单页投资摘要固定格式.pdf", "%PDF-1.4\n1 0 obj<</Type /Pages /Count 1 /Kids[]>>endobj\n%%EOF");

        var finals = DeliveryAssessment.FinalArtifacts(new[] { scratchHtml, scratchPdf, finalHtml, finalPdf });

        Assert.Equal(2, finals.Count);
        Assert.Contains(finalHtml, finals);
        Assert.Contains(finalPdf, finals);
        Assert.DoesNotContain(scratchHtml, finals);
        Assert.DoesNotContain(scratchPdf, finals);
    }

    /// <summary>同 stem 内内容完全相同的文件只留一个（.md 与 .html 字节相同 → 只留 html）。</summary>
    [Fact]
    public void 最终交付物_同内容多格式只留一个()
    {
        using var t = new TempDir();
        var body = "<html><body><p>同一份内容</p></body></html>";
        var html = Write(t, "报告.html", body);
        var md = Write(t, "报告.md", body);   // 内容与 html 完全相同
        var pdf = Write(t, "报告.pdf", "%PDF-1.4\n1 0 obj<</Type /Pages /Count 1 /Kids[]>>endobj\n%%EOF");

        var finals = DeliveryAssessment.FinalArtifacts(new[] { md, html, pdf });
        Assert.Equal(2, finals.Count);
        Assert.Contains(html, finals);   // 代表文件取 HTML
        Assert.Contains(pdf, finals);    // PDF 与 HTML 内容不同，两份都留
        Assert.DoesNotContain(md, finals);
    }

    /// <summary>页脚来源段里的零结果检索记录要判失败（用户实机反馈的那一条）。</summary>
    [Fact]
    public void 页脚_零结果检索记录判失败()
    {
        using var t = new TempDir();
        var html = Write(t, "one.html",
            "<html><body><b>二、核心竞争力</b><b>数据来源与日期</b><b>口径与待核</b>"
            + "<div>跨会话研究库检索0命中（2026-11-19）；项目库无匹配（2026-11-19）</div>"
            + "<div>口径与待核：本页全部条目为待核字段。</div></body></html>");
        var report = DeliveryChecker.Check(new[] { html }, new[] { new CheckItem("pdf.footer.no_zero_hits", "true") });
        var r = report.Results.First();
        Assert.Equal("fail", r.Verdict);
        Assert.Contains("0命中", r.Detail);
    }

    /// <summary>「口径与待核」段里出现「未检索到」是合法的（那是待核说明），不能误伤。</summary>
    [Fact]
    public void 页脚_待核项里的未检索到不误伤()
    {
        using var t = new TempDir();
        var html = Write(t, "one.html",
            "<html><body><b>二、核心竞争力</b><b>数据来源与日期</b><b>口径与待核</b>"
            + "<div>公司公告（2025-11-19，第 3 页）</div>"
            + "<div>口径与待核：本次未检索到公开披露，需补工商与融资原始材料。</div></body></html>");
        var report = DeliveryChecker.Check(new[] { html }, new[] { new CheckItem("pdf.footer.no_zero_hits", "true") });
        Assert.Equal("pass", report.Results.First().Verdict);
    }

    /// <summary>没有页脚时如实报「无法判定」，不假装通过。</summary>
    [Fact]
    public void 页脚_没有页脚时报无法判定()
    {
        using var t = new TempDir();
        var html = Write(t, "one.html", "<html><body><p>没有页脚</p></body></html>");
        var report = DeliveryChecker.Check(new[] { html }, new[] { new CheckItem("pdf.footer.no_zero_hits", "true") });
        Assert.Equal("unknown", report.Results.First().Verdict);
    }

    /// <summary>新校验项要进白名单，否则会被「未实现的校验项」挡掉。</summary>
    [Fact]
    public void 新校验项_在白名单里且规范里有声明()
    {
        Assert.Contains("pdf.footer.no_zero_hits", CheckSpec.Keys);
        var root = ResourcesRoot();
        foreach (var id in new[] { "F/F-06.md", "N/N-12.md" })
        {
            var items = CheckSpec.Parse(File.ReadAllText(Path.Combine(root, "standards", id)));
            Assert.Contains(items, x => x.Key == "pdf.footer.no_zero_hits");
        }
    }

    private static string ResourcesRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !Directory.Exists(Path.Combine(d.FullName, "resources", "agents"))) d = d.Parent;
        return Path.Combine(d!.FullName, "resources");
    }
}
