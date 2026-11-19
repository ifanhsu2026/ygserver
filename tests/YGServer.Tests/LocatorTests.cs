using System.Text;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using DocumentFormat.OpenXml.Wordprocessing;
using Xunit;
using YGServer.Infrastructure;
using YGServer.Projects;

namespace YGServer.Tests;

/// <summary>
/// 证据定位能力（0.6.0）的验收测试。
///
/// 核心保障：**平铺全文逐字节不变**。抽取层改造后 FTS 索引与既有读取路径完全不受影响，
/// 因此这里用「旧算法内联重算」的方式逐字节比对，任何一个换行的差异都会红。
/// </summary>
public sealed class LocatorTests
{
    // ===== 旧算法（改造前的实现，复制到这里作为对照基线） =====

    static string OldDocx(string path)
    {
        using var d = WordprocessingDocument.Open(path, false);
        var sb = new StringBuilder();
        foreach (var p in d.MainDocumentPart?.Document.Body?.Descendants<Paragraph>() ?? Enumerable.Empty<Paragraph>()) sb.AppendLine(p.InnerText);
        return sb.ToString().Replace("\r\n", "\n").Trim();
    }

    static string OldXlsx(string path)
    {
        using var d = SpreadsheetDocument.Open(path, false);
        var wb = d.WorkbookPart!;
        var sst = wb.SharedStringTablePart?.SharedStringTable.Elements<SharedStringItem>().Select(x => x.InnerText).ToList() ?? new();
        var sb = new StringBuilder();
        foreach (var ws in wb.WorksheetParts)
        {
            sb.AppendLine("## 工作表");
            foreach (var row in ws.Worksheet.Descendants<Row>())
            {
                var cells = row.Elements<Cell>().Select(c => c.DataType?.Value == CellValues.SharedString && int.TryParse(c.CellValue?.Text, out var i) && i < sst.Count ? sst[i] : c.CellValue?.Text ?? c.InnerText);
                sb.AppendLine(string.Join("\t", cells));
            }
        }
        return sb.ToString().Replace("\r\n", "\n").Trim();
    }

    static string OldTxt(string path) => File.ReadAllText(path).Replace("\r\n", "\n").Trim();

    // ===== 平铺全文逐字节不变 =====

    [Fact]
    public async Task 抽取_平铺全文与旧算法逐字节一致()
    {
        using var t = new TempDir(); var ex = new MaterialExtractor();

        // Word：含空段落与多行，验证空段落不被吞
        var docx = Path.Combine(t.Path, "a.docx");
        DocTools.WriteDocx(docx, "# 标题\n正文第一段\n\n- 要点一\n最后一段");
        var r1 = await ex.ExtractAsync(docx, "a.docx", default);
        Assert.Equal("done", r1.Status);
        Assert.Equal(OldDocx(docx), r1.Text);   // ← 逐字节比对

        // Excel：验证「## 工作表」表头行与行数据都不变
        var xlsx = Path.Combine(t.Path, "a.xlsx");
        DocTools.WriteXlsx(xlsx, "项目\t金额\n甲\t100\n乙\t200");
        var r2 = await ex.ExtractAsync(xlsx, "a.xlsx", default);
        Assert.Equal("done", r2.Status);
        Assert.Equal(OldXlsx(xlsx), r2.Text);   // ← 逐字节比对

        // 纯文本：含首尾空白，验证 Trim 后的偏移仍然正确
        var txt = Path.Combine(t.Path, "a.txt");
        File.WriteAllText(txt, "\n  纯文本第一行\n纯文本第二行  \n\n");
        var r3 = await ex.ExtractAsync(txt, "a.txt", default);
        Assert.Equal("done", r3.Status);
        Assert.Equal(OldTxt(txt), r3.Text);
    }

    [Fact]
    public async Task 抽取_纯文本按行定位不产生片段()
    {
        using var t = new TempDir(); var ex = new MaterialExtractor();
        var txt = Path.Combine(t.Path, "a.txt"); File.WriteAllText(txt, "第一行\n第二行");
        var r = await ex.ExtractAsync(txt, "a.txt", default);
        Assert.Equal("text_line", r.LocatorKind);
        Assert.Empty(r.Fragments);   // 纯文本靠行号定位，不额外存片段
    }

    // ===== Word：段落级定位 =====

    [Fact]
    public async Task Word_片段按段落定位()
    {
        using var t = new TempDir(); var ex = new MaterialExtractor();
        var docx = Path.Combine(t.Path, "a.docx");
        DocTools.WriteDocx(docx, "第一段\n第二段\n第三段");
        var r = await ex.ExtractAsync(docx, "a.docx", default);

        Assert.Equal("docx_para", r.LocatorKind);
        Assert.Equal(3, r.Fragments.Count);
        Assert.Equal("docx.para1", r.Fragments[0].Locator);
        Assert.Equal("docx.para3", r.Fragments[2].Locator);
        Assert.Contains("第一段", r.Fragments[0].Text);
        Assert.Contains("第三段", r.Fragments[2].Text);

        // 片段偏移必须能直接切出对应正文（这是定位可信的前提）
        foreach (var f in r.Fragments)
        {
            Assert.Equal(f.Text, r.Text.Substring(f.Start, f.Length));
        }
    }

    // ===== Excel：行级定位 =====

    [Fact]
    public async Task Excel_片段按行定位()
    {
        using var t = new TempDir(); var ex = new MaterialExtractor();
        var xlsx = Path.Combine(t.Path, "a.xlsx");
        DocTools.WriteXlsx(xlsx, "项目\t金额\n甲\t100\n乙\t200");
        var r = await ex.ExtractAsync(xlsx, "a.xlsx", default);

        Assert.Equal("xlsx_row", r.LocatorKind);
        Assert.Equal(3, r.Fragments.Count);            // 表头 + 2 行
        Assert.Equal("xlsx.Sheet1!r1", r.Fragments[0].Locator);
        Assert.Equal("xlsx.Sheet1!r3", r.Fragments[2].Locator);
        Assert.Contains("乙", r.Fragments[2].Text);
        Assert.Contains("200", r.Fragments[2].Text);
        foreach (var f in r.Fragments)
            Assert.Equal(f.Text, r.Text.Substring(f.Start, f.Length));
    }

    // ===== PDF：页级定位 =====

    [Fact]
    public async Task Pdf_片段按页定位()
    {
        using var t = new TempDir(); var ex = new MaterialExtractor();
        var pdf = Path.Combine(t.Path, "a.pdf");
        File.WriteAllBytes(pdf, MakePdf("AlphaPageOneWithLongText", "BetaPageTwoWithLongText"));
        var r = await ex.ExtractAsync(pdf, "a.pdf", default);

        Assert.Equal("done", r.Status);
        Assert.Equal("pdf_page", r.LocatorKind);
        Assert.Equal(2, r.Fragments.Count);
        Assert.Equal("pdf.p1", r.Fragments[0].Locator);
        Assert.Equal("pdf.p2", r.Fragments[1].Locator);
        Assert.Equal("1", r.Fragments[0].Meta);
        Assert.Contains("AlphaPageOneWithLongText", r.Fragments[0].Text);
        Assert.Contains("BetaPageTwoWithLongText", r.Fragments[1].Text);
        foreach (var f in r.Fragments)
            Assert.Equal(f.Text, r.Text.Substring(f.Start, f.Length));
    }

    // ===== 偏移 → 片段映射 =====

    [Fact]
    public async Task 偏移能映射回片段_并给出可读定位描述()
    {
        using var t = new TempDir(); var ex = new MaterialExtractor();
        var xlsx = Path.Combine(t.Path, "a.xlsx");
        DocTools.WriteXlsx(xlsx, "项目\t金额\n甲\t100\n乙\t200");
        var r = await ex.ExtractAsync(xlsx, "a.xlsx", default);

        // 第二行的某个字符偏移 → 应落在第二行片段
        var off = r.Text.IndexOf("乙", StringComparison.Ordinal);
        Assert.True(off > 0);
        var f = FragmentLocator.At(r.Fragments, off);
        Assert.NotNull(f);
        Assert.Equal("xlsx.Sheet1!r3", f!.Locator);
        Assert.Contains("Excel", FragmentLocator.Describe(f));

        // 落在片段之外（例如表头「## 工作表」）→ 不返回片段，不许假装有坐标
        var headerOff = r.Text.IndexOf("##", StringComparison.Ordinal);
        Assert.True(headerOff >= 0);
        Assert.Null(FragmentLocator.At(r.Fragments, headerOff));
    }

    [Fact]
    public void 空片段时定位描述为空()
    {
        Assert.Null(FragmentLocator.At(Array.Empty<MaterialFragment>(), 10));
        Assert.Equal("", FragmentLocator.Describe(null));
    }

    // ===== 最小 PDF 生成器（无外部依赖） =====

    /// <summary>生成一个最小可解析的多页 PDF（每页一段文字）。</summary>
    static byte[] MakePdf(params string[] pageTexts)
    {
        var objs = new List<string>();
        var kids = new List<string>();
        for (var i = 0; i < pageTexts.Length; i++) kids.Add($"{4 + 2 * i} 0 R");
        objs.Add("<< /Type /Catalog /Pages 2 0 R >>");
        objs.Add($"<< /Type /Pages /Kids [{string.Join(" ", kids)}] /Count {pageTexts.Length} >>");
        objs.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
        for (var i = 0; i < pageTexts.Length; i++)
        {
            objs.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 3 0 R >> >> /Contents {5 + 2 * i} 0 R >>");
            var stream = $"BT /F1 18 Tf 72 700 Td ({pageTexts[i]}) Tj ET";
            objs.Add($"<< /Length {Encoding.ASCII.GetByteCount(stream)} >>\nstream\n{stream}\nendstream");
        }
        var sb = new StringBuilder();
        sb.Append("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var i = 0; i < objs.Count; i++)
        {
            offsets.Add(sb.Length);
            sb.Append($"{i + 1} 0 obj\n{objs[i]}\nendobj\n");
        }
        var xref = sb.Length;
        sb.Append($"xref\n0 {objs.Count + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets) sb.Append($"{o:D10} 00000 n \n");
        sb.Append($"trailer\n<< /Size {objs.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }
}
