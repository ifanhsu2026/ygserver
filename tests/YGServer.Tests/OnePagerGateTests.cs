using System.Text;
using YGServer.Kernel;

namespace YGServer.Tests;

/// <summary>
/// 一页纸交付闸门回归。
///
/// 线上真实踩过的坑：用户在「主agent」对话里让模型出一页纸，而主agent 只绑了 E-01/D-01，
/// **没绑 N-12** → 交付校验项一条都没跑 → 2 页稿、1009 字页脚一律判 passed。
/// 现在改成按**交付物形态**自动补闸门：只要交付的是一页纸，就必须过 N-12 那套校验项。
/// </summary>
public sealed class OnePagerGateTests
{
    [Fact]
    public void 形态识别_一页纸产物才算_普通HTML不算()
    {
        using var t = new TempDir();
        var one = Path.Combine(t.Path, "one.html");
        File.WriteAllText(one, "<html><body><b>二、核心竞争力</b><b>数据来源与日期</b><b>口径与待核</b></body></html>", Encoding.UTF8);
        Assert.True(DeliveryAssessment.IsOnePager(new[] { one }));

        var plain = Path.Combine(t.Path, "plain.html");
        File.WriteAllText(plain, "<html><body><p>普通报告</p></body></html>", Encoding.UTF8);
        Assert.False(DeliveryAssessment.IsOnePager(new[] { plain }));

        Assert.False(DeliveryAssessment.IsOnePager(Array.Empty<string>()));
    }

    [Fact]
    public void 合并校验项_已有不覆盖_同键不同值都保留()
    {
        var items = new List<CheckItem>
        {
            new("pdf.pages", "2"),
            new("pdf.required", "三、股权结构"),
        };
        var extra = new List<CheckItem>
        {
            new("pdf.pages", "1"),      // 同键不同值 → 两份都在（模型自己的声明不被覆盖）
            new("pdf.required", "三、股权结构"), // 完全相同 → 不重复
            new("pdf.required", "二、核心竞争力"), // 同键新值 → 补上
            new("pdf.footer.max_chars", "520"),
        };
        var merged = CheckSpec.Merge(items, extra);
        Assert.Equal(5, merged.Count);
        Assert.Equal(2, merged.Count(x => x.Key == "pdf.pages"));
        Assert.Equal(2, merged.Count(x => x.Key == "pdf.required"));
        Assert.Single(merged.Where(x => x.Key == "pdf.footer.max_chars"));
    }

    [Fact]
    public void 规范N12自带一页纸闸门_页数与页脚配额都在()
    {
        // 从随包规范解析，确认「按形态补闸门」补进来的是真闸门，而不是空补。
        var root = ResourcesRoot();
        var body = File.ReadAllText(Path.Combine(root, "standards", "N", "N-12.md"));
        var items = CheckSpec.Parse(body);
        Assert.Contains(items, x => x.Key == "pdf.pages" && x.Value == "1");
        Assert.Contains(items, x => x.Key == "pdf.footer.max_chars" && x.Value == "520");
        Assert.Contains(items, x => x.Key == "html.text.max_chars");
    }

    [Fact]
    public void 页脚超配额的一页纸_判定为失败()
    {
        using var t = new TempDir();
        var html = Path.Combine(t.Path, "one.html");
        var longFooter = new string('测', 600);
        File.WriteAllText(html,
            $"<html><body><b>二、核心竞争力</b><b>三、股权结构</b><b>数据来源与日期</b><b>口径与待核</b><div>{longFooter}</div></body></html>",
            Encoding.UTF8);
        Assert.True(DeliveryAssessment.IsOnePager(new[] { html }));
        var items = new List<CheckItem> { new("pdf.footer.max_chars", "520") };
        var report = Infrastructure.DeliveryChecker.Check(new[] { html }, items);
        Assert.Contains(report.Results, r => r.Key == "pdf.footer.max_chars" && r.Verdict == "fail");
    }

    private static string ResourcesRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !Directory.Exists(Path.Combine(d.FullName, "resources", "agents"))) d = d.Parent;
        return Path.Combine(d!.FullName, "resources");
    }
}
