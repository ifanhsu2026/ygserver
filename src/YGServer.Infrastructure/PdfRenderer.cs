using System.Diagnostics;
using System.Text;

namespace YGServer.Infrastructure;

/// <summary>页面规格（毫米）。对齐 YaoGuang HTMLToPDFConverter 的页面枚举。</summary>
public sealed record PageSpec(string Name, double WidthMm, double HeightMm, double MarginMm)
{
    public double WidthPx => Math.Round(WidthMm / 25.4 * 96);
    public double HeightPx => Math.Round(HeightMm / 25.4 * 96);
    public string CssSize => $"{WidthMm:0.##}mm {HeightMm:0.##}mm";
}

public static class PageFormats
{
    public static readonly PageSpec A4Portrait = new("a4_portrait", 210, 297, 18);
    public static readonly PageSpec A4Landscape = new("a4_landscape", 297, 210, 15);
    public static readonly PageSpec Slide16x9 = new("slide16x9", 338.67, 190.5, 0);
    public static readonly PageSpec Slide9x16 = new("slide9x16", 190.5, 338.67, 0);

    /// <summary>别名归一：a4竖 / portrait / 幻灯片 / 16:9 等。</summary>
    public static PageSpec Parse(string? raw)
    {
        var s = (raw ?? "").Trim().ToLowerInvariant().Replace("_", "").Replace("-", "").Replace(" ", "");
        return s switch
        {
            "" or "a4" or "a4p" or "a4portrait" or "portrait" or "a4竖" or "竖排" or "纵向" => A4Portrait,
            "a4l" or "a4landscape" or "landscape" or "a4横" or "横排" or "横向" => A4Landscape,
            "16x9" or "16:9" or "slide16x9" or "slide" or "幻灯片" or "投影" or "ppt" => Slide16x9,
            "9x16" or "9:16" or "slide9x16" or "竖屏" => Slide9x16,
            _ => A4Portrait,
        };
    }

    public static readonly string[] Names = { "a4_portrait", "a4_landscape", "slide16x9", "slide9x16" };
}

/// <summary>
/// HTML → PDF 渲染器。
/// 采用随包分发的 chrome-headless-shell（Chrome for Testing），不依赖系统预装浏览器。
/// 与 YaoGuang 的差异：YaoGuang 用进程内 WKWebView（macOS 内置），Windows 上的等价物是随包 Chromium。
/// </summary>
public static class PdfRenderer
{
    public const string AddonName = "renderer-chromium";
    public const int DefaultTimeoutSec = 60;

    /// <summary>页脚起点标记（「数据来源与日期」）；页脚长度一律从这里起算。</summary>
    public const string FooterMarker = "数据来源与日期";

    /// <summary>页脚字数上限（与 N-12 的 pdf.footer.max_chars 一致；导出回执用它提前提醒）。</summary>
    public const int FooterMaxChars = 520;

    /// <summary>整页可见文字上限（与 N-12 的 html.text.max_chars 一致）。</summary>
    public const int BodyMaxChars = 4000;

    /// <summary>
    /// 单页摘要的正文容量区间（字符，与 N-12/F-06 的 min_chars=2800 同口径）。
    ///
    /// 2026-11-19 实测（Windows + 固定版式模板）：3497 字符 → 1 页；3999 字符 → 2 页。
    /// 模型超写到 4000 附近时，导出回执与打回指令都要报出这个区间，
    /// 否则它只会「再写一份更长的」而不是压缩（线上就是这么变成 2 页的）。
    /// </summary>
    public const int OnePagerMinChars = 2800;

    /// <summary>单页摘要正文容量上限（字符）。</summary>
    public const int OnePagerMaxChars = 3300;

    /// <summary>
    /// 在 addons 目录里找渲染器可执行文件；找不到时回退到系统已安装的 Chromium 内核浏览器（Edge / Chrome）。
    /// 优先级：随包分发的 chrome-headless-shell &gt; 系统 Edge &gt; 系统 Chrome。
    /// </summary>
    public static string? FindExecutable(string addonsDir, bool allowSystem = true)
    {
        var dir = Path.Combine(addonsDir, AddonName);
        if (Directory.Exists(dir))
            foreach (var n in new[] { "chrome-headless-shell.exe", "chrome.exe", "chrome-headless-shell", "chrome" })
                foreach (var f in Directory.EnumerateFiles(dir, n, SearchOption.AllDirectories))
                    return f;
        return allowSystem ? FindSystemBrowser() : null;
    }

    /// <summary>系统已安装的 Chromium 内核浏览器（Edge 优先，其次 Chrome）。Windows 11 自带 Edge，通常无需另行下载。</summary>
    public static string? FindSystemBrowser()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var candidates = new[]
        {
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
        };
        foreach (var c in candidates) if (File.Exists(c)) return c;
        return null;
    }

    /// <summary>渲染器来源说明（用于诊断与提示）。</summary>
    public static string DescribeSource(string addonsDir)
    {
        var dir = Path.Combine(addonsDir, AddonName);
        if (Directory.Exists(dir))
            foreach (var n in new[] { "chrome-headless-shell.exe", "chrome.exe" })
                foreach (var f in Directory.EnumerateFiles(dir, n, SearchOption.AllDirectories))
                    return "随包渲染器（" + Path.GetFileName(f) + "）";
        var sys = FindSystemBrowser();
        return sys == null ? "未安装" : "系统浏览器（" + Path.GetFileName(sys) + "）";
    }

    public static bool Available(string addonsDir) => FindExecutable(addonsDir) != null;

    /// <summary>
    /// 把 @page 规则注入 HTML；未显式指定版式时保留模板自身的页面规则。
    ///
    /// **边距语义（重要）**：已有 @page 时只覆盖 size，**保留原 margin**。
    /// 一页纸这类「固定格式」模板的版面由 @page{margin:0} + .page 自身的 padding 控制；
    /// 若这里再叠一层 margin（原先固定注入 18mm），打印时会与 .page 的 padding 叠加，
    /// 导致整页内容右移约 16mm、超出可打印宽度而横向溢出、列表左侧被挤空、页数溢出到 2 页。
    /// 只有 HTML 完全没有 @page 规则时，才注入带 margin 的完整规则（普通文档需要留白）。
    /// </summary>
    public static string InjectPageCss(string html, PageSpec spec, bool preserveExisting = false)
    {
        var at = html.IndexOf("@page", StringComparison.OrdinalIgnoreCase);
        if (at >= 0)
        {
            if (preserveExisting) return html;
            var open = html.IndexOf('{', at);
            var close = open >= 0 ? html.IndexOf('}', open) : -1;
            if (open >= 0 && close > open)
            {
                var block = html[(open + 1)..close];
                var size = $"size: {spec.CssSize}";
                var marginDecl = System.Text.RegularExpressions.Regex.Match(block, @"margin\s*:[^;}]+").Value;
                var marginVal = marginDecl.Length > 0
                    ? marginDecl[(marginDecl.IndexOf(':') + 1)..].Trim()
                    : $"{spec.MarginMm:0.##}mm";
                var sb2 = new StringBuilder(html);
                sb2.Remove(open + 1, close - open - 1);
                sb2.Insert(open + 1, $" {size}; margin: {marginVal}; ");
                return sb2.ToString();
            }
        }
        var css = $"@page {{ size: {spec.CssSize}; margin: {spec.MarginMm:0.##}mm; }}";
        var sb = new StringBuilder(html);
        var style = $"<style>{css}</style>";
        var head = sb.ToString();
        var idx = head.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        if (idx >= 0) return head[..idx] + style + head[idx..];
        idx = head.IndexOf("<body", StringComparison.OrdinalIgnoreCase);
        if (idx >= 0) return head[..idx] + style + head[idx..];
        return style + head;
    }

    /// <summary>渲染 HTML 文件为 PDF。返回 (是否成功, 错误信息)。</summary>
    public static async Task<(bool ok, string error)> RenderAsync(string exe, string htmlPath, string pdfPath, PageSpec spec, CancellationToken ct, bool preserveExistingPage = false)
    {
        var tmpHtml = Path.ChangeExtension(pdfPath, ".render.html");
        try
        {
            var html = await File.ReadAllTextAsync(htmlPath, ct);
            await File.WriteAllTextAsync(tmpHtml, InjectPageCss(html, spec, preserveExistingPage), ct);
        }
        catch (Exception e) { return (false, "读取 HTML 失败：" + e.Message); }

        var profile = Path.Combine(Path.GetTempPath(), "ygserver-chrome-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(profile);
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        // 渲染参数的安全取舍：
        // 被渲染的 HTML 来自模型生成内容或工作区里的 source_html（用户/网页可影响），因此必须
        // ① 去掉 --allow-file-access-from-files：它允许 file:// 页面里的 JS 读取服务器上任意本地文件；
        // ② 去掉 --no-sandbox：它关掉了 Chromium 自身的进程隔离；
        // ③ 加 --host-resolver-rules=MAP * ~NOTFOUND：PDF 渲染不需要联网，直接掐断 DNS，
        //    避免 HTML 里的 <img src="http://169.254.169.254/..."> 打到内网/云元数据（Chromium 不受 SsrfGuard 约束）。
        //    本地资源走 file://，不受该规则影响；--disable-remote-fonts 阻止字体回退时联网。
        var args = new List<string>
        {
            "--headless=new", "--disable-gpu", "--disable-dev-shm-usage",
            "--no-pdf-header-footer",
            "--host-resolver-rules=MAP * ~NOTFOUND",
            "--disable-remote-fonts",
            "--run-all-compositor-stages-before-draw", "--virtual-time-budget=15000",
            "--user-data-dir=" + profile,
            "--print-to-pdf=" + pdfPath,
        };
        // 容器内 Chromium 常常必须 --no-sandbox 才能跑（没有 user namespace）。但它是降级安全性的开关，
        // 因此默认不开，只有显式设置环境变量 YGS_PDF_NO_SANDBOX=1 才启用。
        if (Environment.GetEnvironmentVariable("YGS_PDF_NO_SANDBOX") == "1") args.Add("--no-sandbox");
        args.Add(new Uri(tmpHtml).AbsoluteUri);
        foreach (var a in args) psi.ArgumentList.Add(a);

        try
        {
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("无法启动渲染器");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(DefaultTimeoutSec));
            // 必须「先并发排空两个流，再等进程退出」：Windows 匿名管道缓冲只有约 64KB，
            // Chromium 累计写出超过该量就会阻塞在写管道上、永不退出 → 必然走到 60 秒超时，
            // 而且事后才读 stderr 永远读不到内容。
            var stdoutTask = p.StandardOutput.ReadToEndAsync();
            var stderrTask = p.StandardError.ReadToEndAsync();
            try { await p.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException)
            {
                try { p.Kill(true); } catch { }
                try { await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
                return (false, $"渲染超时（{DefaultTimeoutSec}s）");
            }
            var err = "";
            try { err = (await stderrTask).Trim(); } catch { }
            try { await stdoutTask; } catch { }   // 避免未观察的任务异常
            if (!File.Exists(pdfPath)) return (false, "渲染器未产出 PDF" + (err.Length > 0 ? "：" + err[..Math.Min(300, err.Length)] : ""));
            if (new FileInfo(pdfPath).Length == 0) return (false, "渲染器产出的 PDF 为空");
            return (true, "");
        }
        catch (Exception e) { return (false, "渲染失败：" + e.Message); }
        finally
        {
            try { if (File.Exists(tmpHtml)) File.Delete(tmpHtml); } catch { }
            try { if (Directory.Exists(profile)) Directory.Delete(profile, true); } catch { }
        }
    }
}
