using System.Diagnostics;
using System.Text;
using System.Text.Json;
using YGServer.Kernel;

namespace YGServer.Infrastructure;

public sealed record OcrFragment(string Locator, string Kind, string Meta, string Text);

/// <summary>OCR 子进程结果。<see cref="Unavailable"/> 为真表示「不是识别失败，而是压根没装/跑不起来」。</summary>
public sealed record OcrResponse(bool Ok, string Error, IReadOnlyList<OcrFragment> Fragments, bool Unavailable = false);

public interface IOcrRunner
{
    bool Available { get; }
    Task<OcrResponse> RecognizeAsync(string path, string kind, IReadOnlyList<int>? pages, CancellationToken ct);
}

public sealed class RapidOcrRunner : IOcrRunner
{
    private readonly string _addonRoot;
    private readonly string _worker;
    private readonly string _packages;
    private readonly string? _configuredPython;
    private bool _resolved;
    private string? _python;

    public RapidOcrRunner(string addonRoot, string? pythonExecutable = null)
    {
        _addonRoot = addonRoot;
        _worker = Path.Combine(addonRoot, "rapidocr_worker.py");
        _packages = Path.Combine(addonRoot, "python");
        _configuredPython = string.IsNullOrWhiteSpace(pythonExecutable) ? null : pythonExecutable.Trim();
    }

    /// <summary>扩展包文件是否齐全（只判文件，不看解释器）。</summary>
    public bool PackageInstalled => File.Exists(_worker) && Directory.Exists(_packages);

    /// <summary>解析到的解释器绝对路径；解析不到为 null。</summary>
    public string? PythonExecutable => ResolvePython();

    /// <summary>不可用原因（供启动日志与自检展示）。</summary>
    public string? UnavailableReason { get; private set; }

    /// <summary>
    /// OCR 是否真的可用：扩展包齐全 **且** 解释器能定位到。
    ///
    /// 之前只看扩展包目录是否存在 —— 服务账户 PATH 里没有 python 时照样返回 true，
    /// 于是所有扫描件静默抽取失败，而自检报「已安装」绿灯。
    /// </summary>
    public bool Available
    {
        get
        {
            // 走 ResolvePython（内部会先判扩展包是否齐全），
            // 否则短路求值会让 UnavailableReason 一直是 null。
            return ResolvePython() != null;
        }
    }

    private string? ResolvePython()
    {
        if (_resolved) return _python;
        _resolved = true;
        if (!PackageInstalled)
        {
            UnavailableReason = "OCR 扩展包缺失（需要 rapidocr_worker.py 与 python 依赖目录）";
            return null;
        }
        var resolved = OcrPythonResolver.Resolve(_addonRoot, _configuredPython);
        if (resolved == null)
        {
            UnavailableReason = "未找到可用的 Python 解释器：服务账户 PATH 中没有 python，且未配置 ocrPython；扫描版 PDF 与图片将无法抽取文字";
            return null;
        }
        _python = resolved;
        return _python;
    }

    public async Task<OcrResponse> RecognizeAsync(string path, string kind, IReadOnlyList<int>? pages, CancellationToken ct)
    {
        var python = ResolvePython();
        if (python == null)
            return new OcrResponse(false, UnavailableReason ?? "OCR 不可用", Array.Empty<OcrFragment>(), Unavailable: true);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        var psi = new ProcessStartInfo
        {
            FileName = python,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add(_worker);
        psi.Environment["PYTHONPATH"] = _packages;
        psi.Environment["PYTHONUTF8"] = "1";
        try
        {
            using var process = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 OCR 子进程");
            var payload = JsonSerializer.Serialize(new { path = Path.GetFullPath(path), kind, pages, maxPages = 100, dpi = 170 });
            await process.StandardInput.WriteAsync(payload);
            process.StandardInput.Close();
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(true); } catch { }
                // 请求本身被取消 → 继续向上抛；只是内部 10 分钟超时 → 当作失败返回，不炸掉上传接口
                if (ct.IsCancellationRequested) throw;
                return new OcrResponse(false, $"OCR 子进程超时（超过 10 分钟）：{Path.GetFileName(path)}", Array.Empty<OcrFragment>());
            }
            var output = await stdout;
            var error = await stderr;
            if (process.ExitCode != 0)
                return new OcrResponse(false, string.IsNullOrWhiteSpace(output) ? "OCR 子进程失败：" + error.Trim() : output.Trim(), Array.Empty<OcrFragment>());
            using var doc = JsonDocument.Parse(output);
            if (!doc.RootElement.GetProperty("ok").GetBoolean())
                return new OcrResponse(false, doc.RootElement.GetProperty("error").GetString() ?? "OCR 识别失败", Array.Empty<OcrFragment>());
            var fragments = doc.RootElement.GetProperty("fragments").EnumerateArray().Select(x => new OcrFragment(
                x.GetProperty("locator").GetString() ?? "",
                x.GetProperty("kind").GetString() ?? "",
                x.GetProperty("meta").GetString() ?? "",
                x.GetProperty("text").GetString() ?? "")).Where(x => x.Text.Length > 0).ToList();
            return new OcrResponse(true, "", fragments);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) when (e is not JsonException)
        {
            return new OcrResponse(false, "OCR 子进程不可用：" + e.Message, Array.Empty<OcrFragment>());
        }
        catch (JsonException e)
        {
            return new OcrResponse(false, "OCR 返回格式无效：" + e.Message, Array.Empty<OcrFragment>());
        }
    }
}
