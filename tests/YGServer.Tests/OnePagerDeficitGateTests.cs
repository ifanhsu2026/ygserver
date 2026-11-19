using System.Text;
using YGServer.Infrastructure;
using YGServer.Kernel;

namespace YGServer.Tests;

/// <summary>
/// 一页纸交付链的三处修复回归（1.0.17）。
///
/// 背景：2026-11-19 线上「星火时空一页纸」任务连续失败两次，逐层剥到源码定位到三处缺陷：
/// ① **验收器只检查集合里第一个产物** —— 一次交出多套产物时，后面那套从头到尾没被检查过；
/// ② **`generate_document` 把 .md 原文写成 .html** —— 产出「假 HTML」，所有文本类判定都打偏；
/// ③ **缺料没有合法出口** —— 目标标的一分钱资料都没有时，内容闸门必然全红且永远不可能通过，
///    把「模型拒绝编造」记成了「交付不合格」。
/// </summary>
public sealed class OnePagerDeficitGateTests
{
    /// <summary>① 多套产物时，每套各判各的，不能只看第一套。</summary>
    [Fact]
    public void 逐份判定_一次交两套产物时各判各的()
    {
        using var t = new TempDir();
        var a = Path.Combine(t.Path, "A.html");
        var b = Path.Combine(t.Path, "B.html");
        File.WriteAllText(a, "<html><body>" + new string('研', 3000) + "</body></html>", Encoding.UTF8);
        File.WriteAllText(b, "<html><body>" + new string('研', 100) + "</body></html>", Encoding.UTF8);

        var report = DeliveryChecker.Check(new[] { a, b }, new[] { new CheckItem("html.text.min_chars", "2800") });

        // 两套产物 → 两份结论，不再是「只有第一份被看」
        Assert.Equal(2, report.Results.Count);
        var ra = report.Results.First(r => r.Detail.Contains("【A】"));
        var rb = report.Results.First(r => r.Detail.Contains("【B】"));
        Assert.Equal("pass", ra.Verdict);
        Assert.Equal("fail", rb.Verdict);
    }

    /// <summary>① 同一套产物（同名 html + pdf）仍然只判一次。</summary>
    [Fact]
    public void 逐份判定_同一套产物的不同格式只判一次()
    {
        using var t = new TempDir();
        var html = Path.Combine(t.Path, "one.html");
        var pdf = Path.Combine(t.Path, "one.pdf");
        File.WriteAllText(html, "<html><body>" + new string('研', 3000) + "</body></html>", Encoding.UTF8);
        File.WriteAllText(pdf, "%PDF-1.4\n1 0 obj<</Type /Pages /Count 1 /Kids[]>>endobj\n%%EOF", Encoding.UTF8);

        var report = DeliveryChecker.Check(new[] { html, pdf }, new[] { new CheckItem("html.text.min_chars", "2800") });
        Assert.Single(report.Results);
        Assert.Equal("pass", report.Results[0].Verdict);
        // 只有一个产物组 → 不加【xxx】前缀（避免噪音）
        Assert.DoesNotContain("【", report.Results[0].Detail);
    }

    /// <summary>① 溢页失败信息必须带上「当前多少字 → 目标多少字」，否则模型不知道往哪压。</summary>
    [Fact]
    public void 溢页失败信息_带当前字数与目标区间()
    {
        using var t = new TempDir();
        var pdf = Path.Combine(t.Path, "two.pdf");
        var html = Path.Combine(t.Path, "two.html");
        File.WriteAllText(pdf, "%PDF-1.4\n1 0 obj<</Type /Pages /Count 2 /Kids[]>>endobj\n%%EOF", Encoding.UTF8);
        File.WriteAllText(html, "<html><body>" + new string('研', 3999) + "</body></html>", Encoding.UTF8);

        var items = new[] { new CheckItem("pdf.pages", "1"), new CheckItem("html.text.min_chars", "2800"), new CheckItem("html.text.max_chars", "3300") };
        var report = DeliveryChecker.Check(new[] { pdf, html }, items);
        var r = report.Results.First(x => x.Key == "pdf.pages");
        Assert.Equal("fail", r.Verdict);
        Assert.Contains("3999", r.Detail);       // 当前字数
        Assert.Contains("2800~3300", r.Detail); // 目标区间
    }

    /// <summary>② Markdown 源必须先转成 HTML，不能把原文当 HTML 用。</summary>
    [Fact]
    public void markdown源_解析时先转HTML_不产出假HTML()
    {
        using var t = new TempDir();
        var md = Path.Combine(t.Path, "a.md");
        File.WriteAllText(md, "# 标题\n\n**加粗**正文一段。\n", Encoding.UTF8);

        var ctx = new ToolContext { UserId = "u", WorkspaceRoot = t.Path, RunDir = t.Path, RootRunId = Guid.NewGuid() };
        var html = DocTools.ResolveHtmlSource(ctx, "a.md");
        Assert.NotNull(html);
        // 转换后的结果要是 HTML（含标签），而不是带 ** 的 Markdown 原文
        Assert.Contains("<", html!);
        Assert.DoesNotContain("**加粗**", html);
    }

    /// <summary>② HTML 源保持原样，不被二次转换。</summary>
    [Fact]
    public void html源_原样使用不被改写()
    {
        using var t = new TempDir();
        var html = Path.Combine(t.Path, "a.html");
        File.WriteAllText(html, "<html><body><p>已是 HTML</p></body></html>", Encoding.UTF8);

        var ctx = new ToolContext { UserId = "u", WorkspaceRoot = t.Path, RunDir = t.Path, RootRunId = Guid.NewGuid() };
        var got = DocTools.ResolveHtmlSource(ctx, "a.html");
        Assert.Equal("<html><body><p>已是 HTML</p></body></html>", got);
    }

    /// <summary>③ 缺料稿识别：强声明措辞命中；正常稿（含大量「未披露」占位）不能误伤。</summary>
    [Fact]
    public void 缺料识别_强声明命中_正常稿不误伤()
    {
        using var t = new TempDir();
        var deficit = Path.Combine(t.Path, "gap.html");
        File.WriteAllText(deficit,
            "<html><body><b>二、核心竞争力</b><b>数据来源与日期</b><b>口径与待核</b>"
            + "<p>本次任务未检索到任何「星火时空」原始资料，可核验的公司事实为零，故不产出投资判断。</p></body></html>",
            Encoding.UTF8);
        Assert.True(DeliveryAssessment.IsDeficitDraft(new[] { deficit }));

        // 瑶光优秀样本的形态：占位词很多，但没有「无可引用事实」的声明 → 不能判成缺料
        var normal = Path.Combine(t.Path, "ok.html");
        File.WriteAllText(normal,
            "<html><body><b>二、核心竞争力</b><b>数据来源与日期</b><b>口径与待核</b>"
            + "<p>技术代际差明显，授权发明专利 12 项，最新融资轮次与金额未披露，营收与毛利率见下表。</p></body></html>",
            Encoding.UTF8);
        Assert.False(DeliveryAssessment.IsDeficitDraft(new[] { normal }));
    }

    /// <summary>③ 全部产物都是缺料稿 → 判「资料不足」，不是「未通过」。</summary>
    [Fact]
    public void 缺料出口_验收状态为资料不足()
    {
        using var t = new TempDir();
        var gap = Path.Combine(t.Path, "gap.html");
        File.WriteAllText(gap, "<html><body><p>未检索到任何资料，事实为零，故不产出。</p></body></html>", Encoding.UTF8);

        var deficit = DeliveryAssessment.MaterialDeficit(new[] { gap });
        Assert.NotNull(deficit);

        var rec = AcceptanceAssessment.Build(
            new[] { "资料不足：本次交付为资料缺口稿" },
            new[] { gap }, "已交缺口清单", requested: true, workspaceRoot: t.Path, materialDeficit: true);
        Assert.Equal("blocked", rec.Status);
    }

    /// <summary>③ 只要还有一份不是缺料稿，就按正常交付判定（好稿不被缺口稿连累）。</summary>
    [Fact]
    public void 缺料出口_存在正常产物时不判资料不足()
    {
        using var t = new TempDir();
        var gap = Path.Combine(t.Path, "gap.html");
        var ok = Path.Combine(t.Path, "ok.html");
        File.WriteAllText(gap, "<html><body><p>未检索到任何资料，事实为零。</p></body></html>", Encoding.UTF8);
        File.WriteAllText(ok, "<html><body><p>正文有真实内容。</p></body></html>", Encoding.UTF8);
        Assert.Null(DeliveryAssessment.MaterialDeficit(new[] { gap, ok }));
    }

    /// <summary>③ 一页纸识别要看全部 HTML，不能只看第一个（一次运行可能交多套）。</summary>
    [Fact]
    public void 一页纸识别_看全部HTML()
    {
        using var t = new TempDir();
        var plain = Path.Combine(t.Path, "plain.html");
        var one = Path.Combine(t.Path, "one.html");
        File.WriteAllText(plain, "<html><body><p>普通报告</p></body></html>", Encoding.UTF8);
        File.WriteAllText(one, "<html><body><b>二、核心竞争力</b><b>数据来源与日期</b><b>口径与待核</b></body></html>", Encoding.UTF8);
        Assert.True(DeliveryAssessment.IsOnePager(new[] { plain, one }));
    }

    /// <summary>同一 (key, value) 的校验项只能出现一次（F-06 与 N-12 重叠 7 条）。</summary>
    [Fact]
    public void 合并校验项_种子集自身也要去重()
    {
        var items = new List<CheckItem>
        {
            new("pdf.pages", "1"),
            new("pdf.pages", "1"),              // 与上一条完全相同 → 只留一条
            new("pdf.text.min_chars", "2800"),
            new("pdf.text.min_chars", "2800"),  // 同上
            new("pdf.required", "数据来源与日期"),
        };
        var merged = CheckSpec.Merge(items, Array.Empty<CheckItem>());
        Assert.Single(merged.Where(x => x.Key == "pdf.pages"));
        Assert.Single(merged.Where(x => x.Key == "pdf.text.min_chars"));
        Assert.Equal(3, merged.Count);
    }

    /// <summary>F-06 与 N-12 的机器校验项重叠，合并后不得重复上报。</summary>
    [Fact]
    public void F06与N12重叠项_合并后不重复()
    {
        var root = ResourcesRoot();
        var f06 = CheckSpec.Parse(File.ReadAllText(Path.Combine(root, "standards", "F", "F-06.md")));
        var n12 = CheckSpec.Parse(File.ReadAllText(Path.Combine(root, "standards", "N", "N-12.md")));
        var merged = CheckSpec.Merge(f06.ToList(), n12);
        var dup = merged.GroupBy(x => (x.Key, x.Value)).Where(g => g.Count() > 1).ToList();
        Assert.Empty(dup);
        // 重叠项仍要保留一份（不能被去重成没有）
        Assert.Contains(merged, x => x.Key == "pdf.pages" && x.Value == "1");
        Assert.Contains(merged, x => x.Key == "pdf.text.min_chars" && x.Value == "2800");
    }

    private static string ResourcesRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !Directory.Exists(Path.Combine(d.FullName, "resources", "agents"))) d = d.Parent;
        return Path.Combine(d!.FullName, "resources");
    }
}
