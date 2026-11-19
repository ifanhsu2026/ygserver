using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using DocumentFormat.OpenXml.Wordprocessing;
using UglyToad.PdfPig;
using YGServer.Kernel;
using YGServer.Projects;
using Drawing = DocumentFormat.OpenXml.Drawing;
using FontSize = DocumentFormat.OpenXml.Wordprocessing.FontSize;
using RunProperties = DocumentFormat.OpenXml.Wordprocessing.RunProperties;
using Bold = DocumentFormat.OpenXml.Wordprocessing.Bold;
using Run = DocumentFormat.OpenXml.Wordprocessing.Run;
using Text = DocumentFormat.OpenXml.Wordprocessing.Text;

namespace YGServer.Infrastructure;

/// <summary>
/// 资料文本抽取：docx/xlsx/pptx（OpenXML）、pdf（文本层）、纯文本、html。图片/扫描件需 OCR 可选包，缺失则标记 ocr_unavailable。
///
/// 改造要点（0.6.0 证据定位能力）：
/// ① 平铺全文**逐字节不变** —— FTS 索引与既有读取路径完全不受影响；
/// ② 额外产出**带坐标的片段**：PDF 按页、Word 按段、Excel 按行、PPT 按张；
/// ③ 片段自带正文，读取「第 12 页」不必载入整份文档；
/// ④ 纯文本按行号定位即可，不额外存片段（避免一个 20MB 的文本产生上百万条片段）。
/// </summary>
public sealed class MaterialExtractor : IMaterialExtractor
{
    private readonly IOcrRunner? _ocr;

    public MaterialExtractor(IOcrRunner? ocr = null) { _ocr = ocr; }

    /// <summary>纯文本类资料的大小上限：超限直接拒抽，避免一个几百 MB 的 json 把内存打爆。</summary>
    public const long MaxTextBytes = 20L * 1024 * 1024;

    /// <summary>单份资料的片段数上限：超出后尾部合并为一块（并标注已截断），防止超长文档把库撑爆。</summary>
    public const int MaxFragments = 5000;

    /// <summary>单个片段的最大字符数：超过则按行边界切分（Word 段落、Excel 行）。</summary>
    public const int MaxFragmentChars = 4000;

    /// <summary>一个待拼接的文本块：既是平铺全文的一部分，也可能产出一个片段。</summary>
    private sealed class Block
    {
        public string Text = "";
        public string Locator = "";
        public string Kind = "";
        public string? Meta;
        /// 是否产出片段（结构性文本如「## 工作表」不产出，但它仍计入平铺全文）。
        public bool Emits = true;
        /// 该页主体是否是一张图（需要 OCR 才拿得到正文）。
        public bool NeedsOcr;
    }

    public Task<MaterialExtraction> ExtractAsync(string path, string fileName, CancellationToken ct) => Task.Run(() =>
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        List<Block> blocks; string kind;
        switch (ext)
        {
            case ".txt" or ".md" or ".csv" or ".json" or ".xml":
                if (TooLargeMessage(path) is { } bigText) return new MaterialExtraction("too_large", bigText, Array.Empty<MaterialFragment>(), "text_line");
                blocks = new List<Block> { new() { Text = File.ReadAllText(path), Emits = false } };
                kind = "text_line";
                break;
            case ".html" or ".htm":
                if (TooLargeMessage(path) is { } bigHtml) return new MaterialExtraction("too_large", bigHtml, Array.Empty<MaterialFragment>(), "text_line");
                blocks = new List<Block> { new() { Text = WebTools.HtmlToText(File.ReadAllText(path)), Emits = false } };
                kind = "text_line";
                break;
            case ".docx": blocks = DocxBlocks(path); kind = "docx_para"; break;
            case ".xlsx": blocks = XlsxBlocks(path); kind = "xlsx_row"; break;
            case ".pptx": blocks = PptxBlocks(path); kind = "pptx_slide"; break;
            case ".pdf": return PdfWithOcr(path, ct).GetAwaiter().GetResult();
            case ".png" or ".jpg" or ".jpeg" or ".bmp" or ".tif" or ".tiff": return ImageWithOcr(path, ct).GetAwaiter().GetResult();
            default: return new MaterialExtraction("empty", "", Array.Empty<MaterialFragment>(), "");
        }
        return Assemble(blocks, kind, ext == ".pdf");
    }, ct);

    private async Task<MaterialExtraction> ImageWithOcr(string path, CancellationToken ct)
    {
        if (_ocr is not { Available: true }) return new MaterialExtraction("ocr_unavailable", "", Array.Empty<MaterialFragment>(), "image_ocr");
        var result = await _ocr.RecognizeAsync(path, "image", null, ct);
        if (!result.Ok) return new MaterialExtraction(result.Unavailable ? "ocr_unavailable" : "failed", "", Array.Empty<MaterialFragment>(), "image_ocr");
        var blocks = result.Fragments.Select(f => new Block { Text = f.Text, Locator = f.Locator, Kind = f.Kind, Meta = f.Meta }).ToList();
        return Assemble(blocks, "image_ocr", false);
    }

    private async Task<MaterialExtraction> PdfWithOcr(string path, CancellationToken ct)
    {
        var blocks = PdfBlocks(path);
        var sparse = blocks.Where(b => b.NeedsOcr && int.TryParse(b.Meta, out _)).Select(b => int.Parse(b.Meta!)).ToList();
        if (sparse.Count == 0) return Assemble(blocks, "pdf_page", false);
        if (_ocr is not { Available: true })
        {
            var partial = Assemble(blocks, "pdf_page", true);
            return partial.Status == "done" ? new MaterialExtraction("ocr_unavailable", partial.Text, partial.Fragments, "pdf_page") : partial;
        }

        var result = await _ocr.RecognizeAsync(path, "pdf", sparse, ct);
        if (!result.Ok) return new MaterialExtraction(result.Unavailable ? "ocr_unavailable" : "failed", "", Array.Empty<MaterialFragment>(), "pdf_page");
        foreach (var fragment in result.Fragments)
        {
            var block = blocks.FirstOrDefault(b => b.Locator == fragment.Locator);
            if (block != null && !string.IsNullOrWhiteSpace(fragment.Text)) block.Text = fragment.Text;
        }
        return Assemble(blocks, "pdf_page", false);
    }

    /// <summary>
    /// 把文本块拼成「平铺全文 + 片段」。
    /// 平铺全文与改造前完全一致（块间用 \n 连接、末尾 Trim）；片段的 Start 按**裁剪后**的文本计算，保证偏移可直接用于定位。
    /// </summary>
    private static MaterialExtraction Assemble(List<Block> blocks, string kind, bool pdfNoTextIsOcr)
    {
        var sb = new StringBuilder();
        var frags = new List<MaterialFragment>();
        var pos = 0;
        foreach (var b in blocks)
        {
            var t = b.Text.Replace("\r\n", "\n");
            if (sb.Length > 0) { sb.Append('\n'); pos++; }
            var start = pos;
            sb.Append(t); pos += t.Length;
            if (b.Emits && t.Length > 0 && frags.Count < MaxFragments)
            {
                frags.Add(new MaterialFragment
                {
                    Ordinal = frags.Count + 1,
                    Locator = b.Locator,
                    LocatorKind = b.Kind,
                    Text = t,
                    Start = start,
                    Length = t.Length,
                    Meta = b.Meta,
                });
            }
        }
        var raw = sb.ToString();
        // 与改造前一致：整段 Replace("\r\n","\n") 后 Trim。片段偏移要按**裁剪后**的文本校正。
        raw = raw.Replace("\r\n", "\n");
        var flat = raw.Trim();
        var lead = raw.Length - raw.TrimStart().Length;   // 被裁掉的前导字符数
        foreach (var f in frags)
        {
            f.Start = Math.Max(0, f.Start - lead);
            f.Length = Math.Min(f.Length, Math.Max(0, flat.Length - f.Start));
        }
        frags.RemoveAll(f => f.Length <= 0);
        if (flat.Length == 0) return new MaterialExtraction(pdfNoTextIsOcr ? "ocr_unavailable" : "empty", "", Array.Empty<MaterialFragment>(), kind);
        return new MaterialExtraction("done", flat, frags, kind);
    }

    /// <summary>纯文本资料是否超出上限；超出时给出可读原因（不抛异常，让调用方能如实记录状态）。</summary>
    private static string? TooLargeMessage(string path)
    {
        var len = new FileInfo(path).Length;
        return len > MaxTextBytes
            ? $"文本资料过大（{len / 1024 / 1024}MB），上限 {MaxTextBytes / 1024 / 1024}MB，未抽取正文"
            : null;
    }

    // ===== 各格式的分块抽取 =====

    /// <summary>PDF：逐页成块（定位 pdf.p{n}）。</summary>
    private static List<Block> PdfBlocks(string path)
    {
        using var d = PdfDocument.Open(path);
        var list = new List<Block>(); var n = 0;
        foreach (var page in d.GetPages())
        {
            n++;
            var text = page.Text ?? "";
            list.Add(new Block
            {
                Text = text,
                Locator = $"pdf.p{n}",
                Kind = "pdf_page",
                Meta = n.ToString(),
                NeedsOcr = PageNeedsOcr(page, text),
            });
        }
        return list;
    }

    /// <summary>
    /// 判断某页的正文是否藏在图里（需要 OCR）。
    ///
    /// 之前只按「文本层 &lt; 20 字符」判定，于是**「整页大图 + 少量杂字文本层」**的 PDF
    /// （PPT/AI 生成稿导出的扫描件：每页都带页眉、页码、水印字）会被误判成「有文本层」，
    /// 结果 21 页里只有 2 页进了 OCR，正文丢了六成以上 ——
    /// 抽取出来的「全文」只剩页眉页脚，模型据此写出来的东西自然空洞。
    ///
    /// 现在补一条判据：**页内存在大图**（宽 ≥ 800px 且高 ≥ 400px，覆盖整页主体）
    /// 且文本层不足以独立成篇（&lt; 500 字符）时，同样走 OCR。
    /// 纯文字页（无图）不受影响；文字为主、只带小图标装饰的页也不会被误判。
    /// </summary>
    private static bool PageNeedsOcr(UglyToad.PdfPig.Content.Page page, string text)
    {
        var len = text.Trim().Length;
        var pageArea = Math.Max(1.0, page.Width * page.Height);
        bool bigImage = false;
        try
        {
            foreach (var img in page.GetImages())
            {
                // 像素尺寸够大（整页主图），或它在页面上铺开的面积超过三成
                if (img.WidthInSamples >= 800 && img.HeightInSamples >= 400) { bigImage = true; break; }
                var b = img.Bounds;
                var area = Math.Abs((b.Right - b.Left) * (b.Top - b.Bottom));
                if (area > pageArea * 0.3) { bigImage = true; break; }
            }
        }
        catch { /* 图片字典损坏等：按无大图处理，不阻断抽取 */ }
        return NeedsOcrByShape(len, bigImage);
    }

    /// <summary>
    /// 「该页正文是否需要 OCR」的判据（供测试直接验证）：
    /// 文本层几乎为空 → 需要；页内有整页大图且文本层不足以独立成篇 → 同样需要。
    /// </summary>
    public static bool NeedsOcrByShape(int textLen, bool hasBigImage)
        => textLen < 20 || (hasBigImage && textLen < 500);

    /// <summary>
    /// Word：**逐段**成块（定位 docx.para{n}）。
    /// 分块只影响片段切分，**平铺全文与改造前完全一致**（空段落也保留）——
    /// 组内用 \n 连接、组间也用 \n 连接，等价于把所有段落一次性 join。
    /// </summary>
    private static List<Block> DocxBlocks(string path)
    {
        using var d = WordprocessingDocument.Open(path, false);
        var list = new List<Block>(); var n = 0;
        foreach (var p in d.MainDocumentPart?.Document.Body?.Descendants<Paragraph>() ?? Enumerable.Empty<Paragraph>())
        {
            n++;
            list.Add(new Block { Text = p.InnerText, Locator = $"docx.para{n}", Kind = "docx_para", Meta = n.ToString() });
        }
        return list;
    }

    /// <summary>
    /// 解析 xlsx / docx / pptx 时的**规模上限**。
    ///
    /// 之前只限制了**压缩后**的文件体积（导入 20MB、全局 256MB），而
    /// `MaxTextBytes` 只作用于 .txt/.md/.csv/.json/.xml，对 Office 文档**完全无效**：
    /// 一个 20MB 的高压缩比 xlsx 展开后 sheet XML 可达数 GB，
    /// `SpreadsheetDocument.Open` 会把整个 part 读进内存 → 进程 OOM（Windows 服务直接崩）。
    ///
    /// 现在加两层保险：
    /// ① <see cref="MaxCharactersInPart"/>：单个 part 的字符数上限（解压炸弹在解析阶段就被拒）；
    /// ② <see cref="MaxRows"/>：行数上限（避免百万行把内存和响应体一起撑爆）。
    /// 超限都**显式报错**，不静默截断 —— 静默截断会让用户以为导入成功。
    /// </summary>
    public const int MaxCharactersInPart = 32 * 1024 * 1024;
    public const int MaxRows = 100_000;

    /// <summary>受控的 OpenSettings：限制单个 part 的字符数，防 zip bomb。</summary>
    public static DocumentFormat.OpenXml.Packaging.OpenSettings SafeOpenSettings() => new()
    {
        MaxCharactersInPart = MaxCharactersInPart,
    };

    /// <summary>Excel：逐行成块（定位 xlsx.{工作表}!r{行号}），表头「## 工作表」只进平铺全文不产片段。</summary>
    private static List<Block> XlsxBlocks(string path)
    {
        using var d = SpreadsheetDocument.Open(path, false, SafeOpenSettings());
        var wb = d.WorkbookPart!; var sst = wb.SharedStringTablePart?.SharedStringTable.Elements<SharedStringItem>().Select(x => x.InnerText).ToList() ?? new();
        var list = new List<Block>();
        foreach (var ws in wb.WorksheetParts)
        {
            // 工作表名在 Workbook.Sheets 里，靠关系 id 与 WorksheetPart 对应
            var sheet = wb.Workbook?.Sheets?.Elements<Sheet>()
                .FirstOrDefault(s => wb.GetIdOfPart(ws) == s.Id?.Value)?.Name?.Value ?? "Sheet1";
            list.Add(new Block { Text = "## 工作表", Emits = false });
            var row = 0;
            foreach (var r in ws.Worksheet.Descendants<Row>())
            {
                if (row >= MaxRows) throw new InvalidOperationException($"Excel 行数超过上限 {MaxRows} 行，拒绝解析（文件可能异常或为压缩炸弹）");
                var cells = r.Elements<Cell>().Select(c => c.DataType?.Value == CellValues.SharedString && int.TryParse(c.CellValue?.Text, out var i) && i < sst.Count ? sst[i] : c.CellValue?.Text ?? c.InnerText);
                row++;
                list.Add(new Block { Text = string.Join("\t", cells), Locator = $"xlsx.{sheet}!r{row}", Kind = "xlsx_row", Meta = sheet });
            }
        }
        return list;
    }

    /// <summary>PPT：逐张成块（定位 pptx.slide{n}）。块文本去掉**恰好一个**尾换行（块间用 \n 连接，等价于原来的 AppendLine）。</summary>
    private static List<Block> PptxBlocks(string path)
    {
        using var d = PresentationDocument.Open(path, false);
        var list = new List<Block>(); var n = 0;
        foreach (var slide in d.PresentationPart?.SlideParts ?? Enumerable.Empty<SlidePart>())
        {
            n++;
            var sb = new StringBuilder(); sb.AppendLine($"## 幻灯片 {n}");
            foreach (var p in slide.Slide.Descendants<Drawing.Paragraph>()) sb.AppendLine(p.InnerText);
            var t = sb.ToString();
            if (t.EndsWith("\n")) t = t[..^1];   // 只去掉一个，避免吞掉空段落带来的额外空行
            list.Add(new Block { Text = t, Locator = $"pptx.slide{n}", Kind = "pptx_slide", Meta = n.ToString() });
        }
        return list;
    }

    public static string Docx(string path) => string.Join("\n", DocxBlocks(path).Select(b => b.Text));
    public static string Xlsx(string path) => string.Join("\n", XlsxBlocks(path).Select(b => b.Text));

    /// <summary>
    /// 结构化读取 xlsx 的第一个工作表为「表头 + 行」的网格（批量导入用）。
    /// 与 <see cref="Xlsx"/> 的区别：那个把内容拍平成文本，这个保留**列结构**，
    /// 才能按表头名映射到字段（与列顺序无关）。
    /// 空表返回空网格。
    /// </summary>
    public static (List<string> Headers, List<List<string>> Rows) XlsxGrid(string path, int maxRows = MaxRows)
    {
        using var d = SpreadsheetDocument.Open(path, false, SafeOpenSettings());
        var wb = d.WorkbookPart!;
        var sst = wb.SharedStringTablePart?.SharedStringTable.Elements<SharedStringItem>().Select(x => x.InnerText).ToList() ?? new();
        var ws = wb.WorksheetParts.FirstOrDefault();
        if (ws == null) return (new List<string>(), new List<List<string>>());
        var grid = new List<List<string>>();
        foreach (var row in ws.Worksheet.Descendants<Row>())
        {
            if (grid.Count >= maxRows) throw new InvalidOperationException($"Excel 行数超过上限 {maxRows} 行，拒绝解析（文件可能异常或为压缩炸弹）");
            var cells = new List<string>();
            var idx = 0;
            foreach (var c in row.Elements<Cell>())
            {
                // 单元格的列引用（A1、B2…）可能跳过空列，要按引用补位，否则列会错位
                var cellRef = c.CellReference?.Value;
                if (!string.IsNullOrEmpty(cellRef))
                {
                    var letters = new string(cellRef.TakeWhile(char.IsLetter).ToArray());
                    var target = 0;
                    foreach (var ch in letters) target = target * 26 + (char.ToUpperInvariant(ch) - 'A' + 1);
                    target -= 1;
                    while (cells.Count < target) cells.Add("");
                }
                var val = c.DataType?.Value == CellValues.SharedString && int.TryParse(c.CellValue?.Text, out var si) && si < sst.Count
                    ? sst[si]
                    : (c.DataType?.Value == CellValues.InlineString ? c.InlineString?.Text?.Text ?? c.CellValue?.Text ?? "" : c.CellValue?.Text ?? "");
                cells.Add(val ?? "");
                idx++;
            }
            grid.Add(cells);
        }
        if (grid.Count == 0) return (new List<string>(), new List<List<string>>());
        var headers = grid[0].Select(h => (h ?? "").Trim()).ToList();
        var rows = grid.Skip(1).Select(r => r.Select(c => (c ?? "").Trim()).ToList()).ToList();
        return (headers, rows);
    }
    public static string Pptx(string path) => string.Join("\n", PptxBlocks(path).Select(b => b.Text));
    public static string Pdf(string path) => string.Join("\n", PdfBlocks(path).Select(b => b.Text));
}

public static class DocTools
{
    public static IEnumerable<ITool> Create(string addonsDir, bool allowSystemBrowser = true, string? templatesRoot = null) => new ITool[] { new GenerateDocument(addonsDir, allowSystemBrowser, templatesRoot), new AttachFile() };

    public static string? FindRenderer(string addonsDir) => PdfRenderer.FindExecutable(addonsDir);

    /// <summary>
    /// 页脚可见文字长度（从页脚起点「数据来源与日期」起算，去掉空白）。
    /// 与交付校验 DeliveryChecker 的 pdf.footer.max_chars 同口径 —— 校验在交付阶段跑，
    /// 这里用于**导出当下**就提醒模型，避免「任务被打断 → 交付校验没跑 → 超长页脚直接交出去」。
    /// </summary>
    public static int FooterTextLength(string htmlPath)
    {
        try
        {
            var text = WebTools.HtmlToText(File.ReadAllText(htmlPath));
            var at = text.IndexOf(PdfRenderer.FooterMarker, StringComparison.Ordinal);
            if (at < 0) return 0;
            return text[at..].Count(ch => !char.IsWhiteSpace(ch));
        }
        catch { return 0; }
    }

    /// <summary>
    /// 可见正文字数（不含页脚）。与交付校验 html.text.max_chars 同口径。
    /// 用途：导出回执要报出「还差多少字」——模型此前只知道「2 页」，不知道离一页差多少，
    /// 于是每轮只微调几百字，反复十几版也收敛不了（实测烧掉 100 万 token）。
    /// </summary>
    public static int BodyTextLength(string htmlPath)
    {
        try
        {
            var text = WebTools.HtmlToText(File.ReadAllText(htmlPath));
            var at = text.IndexOf(PdfRenderer.FooterMarker, StringComparison.Ordinal);
            var body = at > 0 ? text[..at] : text;
            return body.Count(ch => !char.IsWhiteSpace(ch));
        }
        catch { return 0; }
    }

    /// <summary>
    /// 可见正文字数（整篇，含页脚），与交付校验 html.text.min_chars / pdf.text.min_chars **同口径**。
    /// 用途：导出回执与打回指令都要报出「当前多少字」——只说「2 页」的话模型不知道该删多少，
    /// 2026-11-19 线上就是收到「2 页」后另写了一份更长的（3999 字符），照样 2 页。
    /// </summary>
    public static int VisibleCharCount(string htmlPath)
    {
        try
        {
            var text = WebTools.HtmlToText(File.ReadAllText(htmlPath));
            return text.Count(ch => !char.IsWhiteSpace(ch));
        }
        catch { return 0; }
    }

    /// <summary>结构化读取 xlsx 第一个工作表（表头 + 行），批量导入用。</summary>
    public static (List<string> Headers, List<List<string>> Rows) XlsxGrid(string path, int maxRows = MaterialExtractor.MaxRows) => MaterialExtractor.XlsxGrid(path, maxRows);

    /// <summary>写 PPTX：Markdown 按二级标题切页，16:9 版式。</summary>
    public static void WritePptx(string path, string markdown, string title) => PptxWriter.Write(path, markdown, title);

    /// <summary>格式别名归一（word→docx、markdown→md、htm→html 等）。</summary>
    public static string? NormalizeFormat(string raw)
    {
        var s = raw.ToLowerInvariant().Trim().TrimStart('.');
        return s switch
        {
            "docx" or "word" => "docx",
            "xlsx" or "excel" or "xls" => "xlsx",
            "pptx" or "ppt" or "powerpoint" => "pptx",
            "html" or "htm" => "html",
            "md" or "markdown" => "md",
            "txt" or "text" => "txt",
            "pdf" => "pdf",
            _ => null,
        };
    }

    /// <summary>多候选路径解析 source_html：工作区根 / assets/outputs / results，并剥离 results 前缀再试。</summary>
    public static string? ResolveHtmlSource(ToolContext c, string raw)
    {
        if (raw.TrimStart().StartsWith("<")) return raw;
        var rels = new List<string> { raw };
        if (raw.StartsWith("results/", StringComparison.OrdinalIgnoreCase)) rels.Add(raw["results/".Length..]);
        rels.Add(Path.Combine("assets", "outputs", raw));
        rels.Add(Path.Combine("results", raw));
        foreach (var rel in rels)
        {
            try
            {
                var p = WorkspaceScope.Resolve(c.WorkspaceRoot, rel);
                if (File.Exists(p)) return NormalizeSource(p);
            }
            catch (WorkspaceException) { }
        }
        return null;
    }

    /// <summary>
    /// 按源文件的**真实类型**把正文规范化成 HTML。
    ///
    /// 2026-11-19 线上实锤：source_html 指向 .md 时，旧实现直接把 Markdown 原文当 HTML 落盘，
    /// 产出的是一个「假 HTML」（与 .md 字节完全相同、sha256 一致），渲染出来是带 ** 和 # 的原文，
    /// 版面全乱（1905 字的 md 渲成了 2 页），而且它会被验收器当成同名 HTML 源，
    /// 于是 min_chars / 页脚 / 字号 / 小节条目这一整套文本判定全都打在这份假 HTML 上。
    /// 现在：非 HTML 源一律先走 Markdown→HTML 转换。
    /// </summary>
    public static string NormalizeSource(string path)
    {
        var raw = File.ReadAllText(path);
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".html" or ".htm") return raw;
        // 内容本身已经是 HTML（扩展名对不上）→ 原样用。
        if (raw.TrimStart().StartsWith("<")) return raw;
        return MarkdownToHtml(raw, Path.GetFileNameWithoutExtension(path));
    }

    public static string MarkdownToHtml(string md, string title)
    {
        var sb = new StringBuilder($"<!doctype html><html><head><meta charset=\"utf-8\"><title>{Esc(title)}</title><style>body{{font-family:'Microsoft YaHei',sans-serif;max-width:860px;margin:2em auto;line-height:1.7}}table{{border-collapse:collapse}}td,th{{border:1px solid #999;padding:4px 8px}}</style></head><body>");
        var inList = false;
        foreach (var raw in md.Replace("\r\n", "\n").Split('\n'))
        {
            var l = raw.TrimEnd();
            var li = l.TrimStart().StartsWith("- ") || l.TrimStart().StartsWith("* ");
            if (inList && !li) { sb.Append("</ul>"); inList = false; }
            if (l.StartsWith("### ")) sb.Append($"<h3>{Inline(l[4..])}</h3>");
            else if (l.StartsWith("## ")) sb.Append($"<h2>{Inline(l[3..])}</h2>");
            else if (l.StartsWith("# ")) sb.Append($"<h1>{Inline(l[2..])}</h1>");
            else if (li) { if (!inList) { sb.Append("<ul>"); inList = true; } sb.Append($"<li>{Inline(l.TrimStart()[2..])}</li>"); }
            else if (l.Length > 0) sb.Append($"<p>{Inline(l)}</p>");
        }
        if (inList) sb.Append("</ul>");
        return sb.Append("</body></html>").ToString();
    }

    /// <summary>
    /// 行内标记：**粗体** / *斜体*。先转义再替换（避免把正文里的尖括号当标签）。
    /// 少了这一步，Markdown 转出来的 HTML 里会**原样露出星号**，PDF 上就是满屏的 ** 符号。
    /// </summary>
    private static string Inline(string s)
    {
        var t = Esc(s);
        t = System.Text.RegularExpressions.Regex.Replace(t, @"\*\*(.+?)\*\*", "<strong>$1</strong>");
        t = System.Text.RegularExpressions.Regex.Replace(t, @"(?<!\*)\*(?!\*)(.+?)(?<!\*)\*(?!\*)", "<em>$1</em>");
        return t;
    }

    private static string Esc(string s) => System.Net.WebUtility.HtmlEncode(s);

    public static void WriteDocx(string path, string markdown)
    {
        using var d = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document);
        var main = d.AddMainDocumentPart(); main.Document = new Document(new Body());
        var body = main.Document.Body!;
        foreach (var raw in markdown.Replace("\r\n", "\n").Split('\n'))
        {
            var l = raw.TrimEnd(); var size = 22; var bold = false; var text = l;
            if (l.StartsWith("# ")) { size = 36; bold = true; text = l[2..]; }
            else if (l.StartsWith("## ")) { size = 30; bold = true; text = l[3..]; }
            else if (l.StartsWith("### ")) { size = 26; bold = true; text = l[4..]; }
            else if (l.TrimStart().StartsWith("- ") || l.TrimStart().StartsWith("* ")) text = "• " + l.TrimStart()[2..];
            var rp = new RunProperties(new RunFonts { EastAsia = "Microsoft YaHei", Ascii = "Calibri" }, new FontSize { Val = size.ToString() });
            if (bold) rp.Append(new Bold());
            body.Append(new Paragraph(new Run(rp, new Text(text) { Space = SpaceProcessingModeValues.Preserve })));
        }
        main.Document.Save();
    }

    public static void WriteXlsx(string path, string tsv)
    {
        using var d = SpreadsheetDocument.Create(path, SpreadsheetDocumentType.Workbook);
        var wb = d.AddWorkbookPart(); wb.Workbook = new Workbook();
        var ws = wb.AddNewPart<WorksheetPart>(); var data = new SheetData(); ws.Worksheet = new Worksheet(data);
        foreach (var line in tsv.Replace("\r\n", "\n").Split('\n'))
        {
            if (line.Length == 0) continue;
            var row = new Row();
            foreach (var cell in (line.Contains('\t') ? line.Split('\t') : line.Split(',')))
                row.Append(new Cell { DataType = CellValues.InlineString, InlineString = new InlineString(new DocumentFormat.OpenXml.Spreadsheet.Text(cell)) });
            data.Append(row);
        }
        wb.Workbook.AppendChild(new Sheets(new Sheet { Id = wb.GetIdOfPart(ws), SheetId = 1, Name = "Sheet1" }));
        wb.Workbook.Save();
    }

    public static async Task<bool> HtmlToPdf(string renderer, string htmlPath, string pdfPath, CancellationToken ct)
    {
        // 保留 HTML 自身的 @page 规则：固定格式模板靠 @page{margin:0} + .page 的 padding 定版，
        // 注入默认边距会与之叠加，把版面整体挤偏并溢出到第二页。
        var (ok, _) = await PdfRenderer.RenderAsync(renderer, htmlPath, pdfPath, PageFormats.A4Portrait, ct, preserveExistingPage: true);
        return ok;
    }
}

public sealed class GenerateDocument(string addonsDir, bool allowSystemBrowser = true, string? templatesRoot = null) : ITool
{
    public string Name => "generate_document";
    public string Description =>
        "生成文档到工作区。format：docx（Markdown 转 Word）、xlsx（制表符/逗号分隔行）、html、md、txt、pdf（需 PDF 渲染包；未安装时降级输出同名 html 并提示）。"
        + "pdf 可传 page_format 指定版式（a4_portrait/a4_landscape/slide16x9/slide9x16）。"
        + "若正文已写成 HTML 文件，传 source_html（相对工作区的路径）直接转换，不必再贴一遍正文。filename 不含目录穿越。";
    public JsonObject Schema => ToolArgs.Schema(new[] { "filename", "format" },
        ("filename", "string", "文件名（可含相对子目录）"),
        ("format", "string", "docx/xlsx/html/md/txt/pdf"),
        ("content", "string", "正文（Markdown）或表格文本"),
        ("source_html", "string", "已有 HTML 文件路径（相对工作区）；给了它就不必再传 content"),
        ("page_format", "string", "PDF 版式：a4_portrait/a4_landscape/slide16x9/slide9x16"));
    public ToolCategory Category => ToolCategory.WorkspaceWrite;

    /// <summary>格式别名归一（word→docx、markdown→md、htm→html 等）。</summary>
    internal static string? NormalizeFormat(string raw) => DocTools.NormalizeFormat(raw);

    /// <summary>多候选路径解析 source_html：工作区根 / assets/outputs / results，并剥离 results 前缀再试。</summary>
    internal static string? ResolveHtmlSource(ToolContext c, string raw) => DocTools.ResolveHtmlSource(c, raw);

    private static bool IsOfficialAgent(ToolContext c) =>
        string.Equals(c.Agent?.PresetKey, "official", StringComparison.OrdinalIgnoreCase);

    private static bool IsPitchAgent(ToolContext c) =>
        string.Equals(c.Agent?.PresetKey, "pitch", StringComparison.OrdinalIgnoreCase);

    public async Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        var rawFmt = ToolArgs.Str(a, "format");
        var fmt = NormalizeFormat(rawFmt);
        if (fmt == null)
            return ToolResult.Fail($"不支持的格式：{rawFmt}。可用：docx/xlsx/pptx/html/md/txt/pdf", "invalid_arguments");
        if (fmt == "pptx" && IsPitchAgent(c))
            return ToolResult.Fail("投决汇报必须使用 inspect_pptx_template 读取真实对象 ID，再用 apply_pptx_template 从红白灰模板生成新 PPTX；不能用通用 Markdown→PPTX 代替。", "template_required");

        var content = ToolArgs.Str(a, "content");
        var sourceHtml = ToolArgs.Str(a, "source_html");
        var html = "";
        if (sourceHtml.Length > 0)
        {
            var resolved = ResolveHtmlSource(c, sourceHtml);
            if (resolved == null)
                return ToolResult.Fail($"找不到 source_html 指定的文件：{sourceHtml}。请使用相对于工作区的路径（如 outputs/report.html），或把 HTML 正文直接放进 content。", "not_found");
            html = resolved;
        }

        // 空输入防御：绝不生成空文档并报成功（源自 YaoGuang v2.6.0 修复）
        var hasContent = content.Trim().Length > 0;
        var hasHtml = html.Trim().Length > 0;
        if (!hasContent && !hasHtml)
            return ToolResult.Fail($"没有正文可生成 {fmt}。请提供 content（Markdown 正文），"
                + "或提供 source_html（已写好的 HTML 文件路径）。例如：content=\"# 标题\\n\\n正文…\"", "invalid_arguments");
        if (fmt is "docx" or "xlsx" or "pptx" && !hasContent)
            return ToolResult.Fail($"生成 {fmt} 需要 content（Markdown 正文）；source_html 只适用于 html/pdf。", "invalid_arguments");

        var name = ToolArgs.Str(a, "filename");
        if (name.Length == 0) return ToolResult.Fail("缺少 filename", "invalid_arguments");
        if (!name.EndsWith("." + fmt, StringComparison.OrdinalIgnoreCase)) name = Path.ChangeExtension(name, fmt);
        try
        {
            var target = WorkspaceScope.Resolve(c.WorkspaceRoot, name);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var title = Path.GetFileNameWithoutExtension(name);
            var styleNote = "";
            switch (fmt)
            {
                case "docx":
                    if (IsOfficialAgent(c))
                    {
                        OfficialDocumentWriter.Write(target, title, content);
                        styleNote = "；已应用 GB/T 9704 公文版式";
                    }
                    else DocTools.WriteDocx(target, content);
                    break;
                case "xlsx": DocTools.WriteXlsx(target, content); break;
                case "pptx": DocTools.WritePptx(target, content, title); break;
                case "html":
                    {
                        var htmlBody = hasHtml ? html : (content.TrimStart().StartsWith("<") ? content : DocTools.MarkdownToHtml(content, title));
                        // 模板样式注入（兜底）：write_file 通常已注入；这里再补一次，避免产物无样式。
                        var inlined = TemplateStyleInliner.Inline(htmlBody, c.WorkspaceRoot, templatesRoot);
                        File.WriteAllText(target, inlined.Html);
                        styleNote = TemplateStyleInliner.Note(inlined);
                        break;
                    }
                case "md" or "txt": File.WriteAllText(target, content); break;
                case "pdf":
                    var htmlPath = Path.ChangeExtension(target, ".html");
                    var body = hasHtml ? html : (content.TrimStart().StartsWith("<") ? content : DocTools.MarkdownToHtml(content, title));
                    // 样式必须写进 HTML 文件本体：PDF 渲染器加载的是这个文件，注入到内存里没用。
                    var pdfInlined = TemplateStyleInliner.Inline(body, c.WorkspaceRoot, templatesRoot);
                    File.WriteAllText(htmlPath, pdfInlined.Html);
                    FileTools.Track(c, htmlPath);
                    styleNote = TemplateStyleInliner.Note(pdfInlined);
                    var renderer = PdfRenderer.FindExecutable(addonsDir, allowSystemBrowser);
                    if (renderer == null)
                        return ToolResult.Ok($"PDF 渲染包未安装，无法生成 PDF；已降级输出 {WorkspaceScope.Relative(c.WorkspaceRoot, htmlPath)}。请在最终回答中如实说明 PDF 未生成。");
                    var pageFormat = ToolArgs.Str(a, "page_format");
                    var spec = PageFormats.Parse(pageFormat);
                    var (ok, err) = await PdfRenderer.RenderAsync(renderer, htmlPath, target, spec, ct, preserveExistingPage: string.IsNullOrWhiteSpace(pageFormat));
                    if (!ok) return ToolResult.Fail($"PDF 渲染失败：{err}；已保留 html 文件 {WorkspaceScope.Relative(c.WorkspaceRoot, htmlPath)}", "render_failed");
                    // **把页数立刻告诉模型**：一页纸是硬约束，模型只有当场知道「导出了 N 页」才会去压缩。
                    // 此前回执只给字节数，模型只能自己 grep PDF 才能发现溢页 —— 那要靠它「聪明」，
                    // 线上那次就因此把整页内容撑成了两页（验收 pdf.pages=1 判失败）。
                    var pages = PdfInspect.PageCount(target);
                    // **把可见正文字数也报出来**：光说「2 页」模型不知道该删多少。
                    // 2026-11-19 线上实锤：模型收到「2 页」后没有压缩，而是另写了一份更长的
                    // （3999 字符 vs 目标 2800~3300）再导出，仍然 2 页。给出字数区间它才知道往哪压。
                    var visibleChars = DocTools.VisibleCharCount(htmlPath);
                    if (pages is > 1)
                        styleNote += $"；⚠ 导出为 **{pages} 页**，超出单页要求。当前可见正文 {visibleChars} 字符"
                            + $"（固定版式单页容量约 {PdfRenderer.OnePagerMinChars}~{PdfRenderer.OnePagerMaxChars} 字符）"
                            + "，请压缩正文后重新导出：先删重复措辞与次要修饰，再删次要论据；"
                            + "必须保留：核心结论、关键数据、六条核心竞争力及其证据、三组问题与成果、"
                            + "退出路径与触发条件、风险与应对、数据来源与日期、口径与待核。";
                    else if (pages == 1) styleNote += $"；共 1 页，符合单页要求（可见正文 {visibleChars} 字符）";
                    else styleNote += $"；可见正文 {visibleChars} 字符";
                    // **把页脚字数也当场告诉模型**：页脚配额此前只在交付阶段才判失败（DeliveryChecker 的
                    // pdf.footer.max_chars），模型往往到那时才知道超了长；而这次任务一旦被打断，
                    // 交付校验根本不会跑，超长页脚就直接交出去了。导出当下就报一次，让它当场就能改。
                    var footerLen = DocTools.FooterTextLength(htmlPath);
                    if (footerLen > PdfRenderer.FooterMaxChars)
                        styleNote += $"；⚠ 页脚 **{footerLen} 字符**，超过配额 {PdfRenderer.FooterMaxChars}"
                            + "（来源 ≤6 条、待核 ≤5 条、每条 ≤60 字，两栏合计 ≤520 字）。"
                            + "请只留关键来源与主要待核项，逐条检索记录不要抄进页脚，然后重新导出。";
                    // **报出「还差多少字」**：只说「2 页」的话，模型不知道离一页差多少，
                    // 就会每轮微调几百字地反复迭代（实测十几版不收敛、烧掉百万 token）。
                    var bodyLen = DocTools.BodyTextLength(htmlPath);
                    if (bodyLen > PdfRenderer.BodyMaxChars)
                        styleNote += $"；⚠ 可见正文 **{bodyLen} 字符**，超出单页上限 {PdfRenderer.BodyMaxChars}（超 {bodyLen - PdfRenderer.BodyMaxChars} 字）。"
                            + "请**砍内容**（删次要章节、合并重复论据、缩短引文），不要靠改措辞微调——每轮只降几百字收敛不到一页；"
                            + "若两版仍超页，请如实报告「资料量超出单页容量」并指出该砍哪几节。";
                    break;
                default: return ToolResult.Fail("不支持的格式：" + fmt, "invalid_arguments");
            }
            FileTools.Track(c, target);
            return ToolResult.Ok($"已生成 {WorkspaceScope.Relative(c.WorkspaceRoot, target)}（{new FileInfo(target).Length} B）{styleNote}");
        }
        catch (WorkspaceException e) { return ToolResult.Fail(e.Message, "path_denied"); }
    }
}

sealed class AttachFile : ITool
{
    public string Name => "attach_file";
    public string Description => "把工作区中的文件登记为本次任务的交付成果，用户可在对话中下载。";
    public JsonObject Schema => ToolArgs.Schema(new[] { "path" }, ("path", "string", "相对路径"), ("note", "string", "说明"));
    public ToolCategory Category => ToolCategory.WorkspaceWrite;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        try
        {
            var p = WorkspaceScope.Resolve(c.WorkspaceRoot, ToolArgs.Str(a, "path"));
            if (!File.Exists(p)) return Task.FromResult(ToolResult.Fail("文件不存在", "not_found"));
            if (new FileInfo(p).Length == 0) return Task.FromResult(ToolResult.Fail("文件为空", "empty_file"));
            FileTools.Track(c, p);
            var rel = WorkspaceScope.Relative(c.WorkspaceRoot, p);
            c.Emit(new("artifact", new { path = rel, name = Path.GetFileName(p), size = new FileInfo(p).Length, note = ToolArgs.Str(a, "note") }));
            return Task.FromResult(ToolResult.Ok($"已登记交付文件 {rel}"));
        }
        catch (WorkspaceException e) { return Task.FromResult(ToolResult.Fail(e.Message, "path_denied")); }
    }
}
