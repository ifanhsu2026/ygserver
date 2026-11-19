using System.Text;
using Xunit;
using YGServer.Infrastructure;
using YGServer.Kernel;
using YGServer.Projects;

namespace YGServer.Tests;

public sealed class OcrTests
{
    sealed class FakeRunner(bool available, params OcrFragment[] fragments) : IOcrRunner
    {
        public List<int> Pages { get; } = new();
        public bool Available => available;
        public Task<OcrResponse> RecognizeAsync(string path, string kind, IReadOnlyList<int>? pages, CancellationToken ct)
        {
            if (pages != null) Pages.AddRange(pages);
            return Task.FromResult(new OcrResponse(true, "", fragments));
        }
    }

    /// <summary>模拟「解释器找不到」的运行器：返回 Unavailable 标记。</summary>
    sealed class UnavailableRunner : IOcrRunner
    {
        public bool Available => false;
        public Task<OcrResponse> RecognizeAsync(string path, string kind, IReadOnlyList<int>? pages, CancellationToken ct)
            => Task.FromResult(new OcrResponse(false, "未找到可用的 Python 解释器", Array.Empty<OcrFragment>(), Unavailable: true));
    }

    [Fact]
    public async Task 图片经OCR抽取正文与定位()
    {
        using var t = new TempDir();
        var path = Path.Combine(t.Path, "scan.png");
        File.WriteAllBytes(path, new byte[] { 1 });
        var ex = new MaterialExtractor(new FakeRunner(true, new OcrFragment("image.ocr1", "image_ocr", "1", "营收 7.92 亿元")));
        var result = await ex.ExtractAsync(path, "scan.png", default);

        Assert.Equal("done", result.Status);
        Assert.Equal("营收 7.92 亿元", result.Text);
        var fragment = Assert.Single(result.Fragments);
        Assert.Equal("image.ocr1", fragment.Locator);
    }

    [Fact]
    public async Task 无OCR包时图片保持明确不可用状态()
    {
        using var t = new TempDir();
        var path = Path.Combine(t.Path, "scan.png"); File.WriteAllBytes(path, new byte[] { 1 });
        var ex = new MaterialExtractor(new FakeRunner(false));
        var result = await ex.ExtractAsync(path, "scan.png", default);
        Assert.Equal("ocr_unavailable", result.Status);
    }

    [Fact]
    public async Task PDF只把缺文本层页面交给OCR()
    {
        using var t = new TempDir();
        var path = Path.Combine(t.Path, "mixed.pdf"); File.WriteAllBytes(path, MakePdf("HELLO WORLD THIS IS A LONG TEXT PAGE", ""));
        var runner = new FakeRunner(true, new OcrFragment("pdf.p2", "pdf_page", "2", "第二页 OCR 内容"));
        var ex = new MaterialExtractor(runner);
        var result = await ex.ExtractAsync(path, "mixed.pdf", default);

        Assert.Equal("done", result.Status);
        Assert.Equal(new[] { 2 }, runner.Pages);
        Assert.Contains("HELLO WORLD THIS IS A LONG TEXT PAGE", result.Text);
        Assert.Contains("第二页 OCR 内容", result.Text);
        Assert.Equal(2, result.Fragments.Count);
    }

    [Fact]
    public async Task OCR子进程协议返回结构化结果()
    {
        using var t = new TempDir();
        Directory.CreateDirectory(Path.Combine(t.Path, "python"));
        var worker = Path.Combine(t.Path, "rapidocr_worker.py");
        File.WriteAllText(worker, "import json,sys\nrequest=json.load(sys.stdin)\nprint(json.dumps({'ok':True,'engine':'fake','fragments':[{'locator':'pdf.p2','kind':'pdf_page','meta':'2','text':'结构化 OCR 文本'}]},ensure_ascii=False))");
        var runner = new RapidOcrRunner(t.Path, OperatingSystem.IsWindows() ? "python" : "python3");
        var result = await runner.RecognizeAsync(Path.Combine(t.Path, "sample.pdf"), "pdf", new[] { 2 }, default);

        Assert.True(result.Ok, result.Error);
        var fragment = Assert.Single(result.Fragments);
        Assert.Equal("结构化 OCR 文本", fragment.Text);
        Assert.Equal("pdf.p2", fragment.Locator);
    }

    // ---- OCR 解释器解析（服务账户 PATH 里没有 python 的根因修复）----

    [Fact]
    public void 配置的解释器优先于其它候选()
    {
        using var t = new TempDir();
        var py = Path.Combine(t.Path, "python.exe");
        File.WriteAllText(py, "# fake");
        var resolved = OcrPythonResolver.Resolve(t.Path, py);
        Assert.NotNull(resolved);
        Assert.Equal(Path.GetFullPath(py), resolved);
    }

    [Fact]
    public void 配置的解释器不存在时不会当成可用()
    {
        using var t = new TempDir();
        var resolved = OcrPythonResolver.Resolve(t.Path, Path.Combine(t.Path, "missing-python.exe"));
        // 允许回退到机器上真实存在的解释器，但绝不能把「不存在的配置路径」当成结果
        if (resolved != null) Assert.NotEqual(Path.Combine(t.Path, "missing-python.exe"), resolved);
    }

    [Fact]
    public void 裸命令名按PATH解析成绝对路径()
    {
        var resolved = OcrPythonResolver.ResolveFromPath(OperatingSystem.IsWindows() ? "python" : "python3");
        if (resolved == null) return; // 机器上没装 python 时跳过
        Assert.True(Path.IsPathRooted(resolved), resolved);
        Assert.True(File.Exists(resolved), resolved);
    }

    [Fact]
    public void 扩展包缺失时OCR明确不可用()
    {
        using var t = new TempDir();
        var runner = new RapidOcrRunner(t.Path);
        Assert.False(runner.PackageInstalled);
        Assert.False(runner.Available);
        Assert.Contains("扩展包缺失", runner.UnavailableReason ?? "");
    }

    [Fact]
    public async Task 解释器不可用时返回Unavailable而非识别失败()
    {
        using var t = new TempDir();
        var path = Path.Combine(t.Path, "scan.png"); File.WriteAllBytes(path, new byte[] { 1 });
        var ex = new MaterialExtractor(new UnavailableRunner());
        var result = await ex.ExtractAsync(path, "scan.png", default);
        Assert.Equal("ocr_unavailable", result.Status);
    }

    [Fact]
    public void 整页大图加少量杂字文本层_该页仍需OCR()
    {
        // PPT/AI 生成稿导出的扫描件：每页都有页眉、页码、水印字（20~200 字符），
        // 正文全在图里。旧判据只看「文本 < 20 字符」→ 这些页会被误判成有文本层，正文整页丢失。
        Assert.True(MaterialExtractor.NeedsOcrByShape(24, hasBigImage: true));
        Assert.True(MaterialExtractor.NeedsOcrByShape(197, hasBigImage: true));
        // 纯文字页（无图）不走 OCR
        Assert.False(MaterialExtractor.NeedsOcrByShape(197, hasBigImage: false));
        Assert.False(MaterialExtractor.NeedsOcrByShape(604, hasBigImage: false));
        // 文本层足够长，即使有大图也先信文本层
        Assert.False(MaterialExtractor.NeedsOcrByShape(800, hasBigImage: true));
        // 几乎没有文本层 → 一定走 OCR
        Assert.True(MaterialExtractor.NeedsOcrByShape(0, hasBigImage: false));
    }

    static byte[] MakePdf(params string[] pageTexts)    {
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
        var sb = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var i = 0; i < objs.Count; i++) { offsets.Add(sb.Length); sb.Append($"{i + 1} 0 obj\n{objs[i]}\nendobj\n"); }
        var xref = sb.Length;
        sb.Append($"xref\n0 {objs.Count + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets) sb.Append($"{o:D10} 00000 n \n");
        sb.Append($"trailer\n<< /Size {objs.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }
}
