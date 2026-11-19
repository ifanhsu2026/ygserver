using Xunit;
using YGServer.Infrastructure;
using YGServer.Kernel;

namespace YGServer.Tests;

/// <summary>
/// 交付物一致性：**HTML 改了但 PDF 没重新导出**（1.0.11）。
///
/// 线上真实发生：v3.html 导出成 2 页 → 模型把正文压缩到 v8（够一页了）→ 却没重新导出 PDF
/// → 用户拿到的仍是那两页旧稿（第二页 3/4 空白、页脚被压到不可读）。
/// 而旧 PDF 自己看着"合规"，页数/字数校验都抓不到 —— 只有比对 HTML 与 PDF 的新旧才能发现。
/// </summary>
public sealed class StaleArtifactTests
{
    [Fact]
    public void HTML比PDF新_判为旧稿并要求重新导出()
    {
        using var tmp = new TempDir();
        var html = Path.Combine(tmp.Path, "报告.html");
        var pdf = Path.Combine(tmp.Path, "报告.pdf");
        File.WriteAllText(html, "<html><body>新版正文</body></html>");
        File.WriteAllText(pdf, "%PDF-1.4\n%%EOF\n");

        // 先让 PDF 比 HTML 新（正常交付顺序）→ 不该报
        File.SetLastWriteTimeUtc(pdf, DateTime.UtcNow.AddMinutes(1));
        var issues = DeliveryAssessment.StaleArtifacts(new[] { pdf });
        Assert.Empty(issues);

        // 再把 HTML 改成更新的（改完正文没重导）→ 必须报
        File.SetLastWriteTimeUtc(html, DateTime.UtcNow.AddMinutes(2));
        var bad = DeliveryAssessment.StaleArtifacts(new[] { pdf });
        Assert.Single(bad);
        Assert.Contains("重新导出", bad[0]);
    }

    [Fact]
    public void 没有同名HTML_不报()
    {
        using var tmp = new TempDir();
        var pdf = Path.Combine(tmp.Path, "只有.pdf");
        File.WriteAllText(pdf, "%PDF-1.4\n%%EOF\n");
        Assert.Empty(DeliveryAssessment.StaleArtifacts(new[] { pdf }));
    }
}
