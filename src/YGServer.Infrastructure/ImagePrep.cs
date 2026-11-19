using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Text;

namespace YGServer.Infrastructure;

/// <summary>
/// 图片归一化：把可解码的位图统一转 PNG 并降采样到最长边 1568。
/// 两条硬规则（源自 YaoGuang AttachmentIngest）：
/// ① 扩展名必须与字节一致——声明 image/png 却塞 TIFF 字节会让视觉模型收到坏图；
/// ② 降采样控制 data URI 体积与 provider 限制。
/// </summary>
public static class ImagePrep
{
    public const int MaxEdge = 1568;

    private static readonly HashSet<string> Decodable = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff" };
    private static readonly HashSet<string> Known = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff", ".webp", ".heic", ".heif" };

    public static bool IsImage(string fileName) => Known.Contains(Path.GetExtension(fileName));
    public static bool IsDecodable(string fileName) => Decodable.Contains(Path.GetExtension(fileName));

    /// <summary>归一化结果。</summary>
    public sealed record Result(string? Path, string? Mime, string Note, int Width, int Height);

    /// <summary>
    /// 归一化图片：可解码 → 转 PNG + 降采样，写到 outDir/{baseName}.png；不可解码 → 返回原路径与说明。
    /// </summary>
    public static Result Normalize(string srcPath, string fileName, string outDir, string baseName)
    {
        if (!IsImage(fileName)) return new(null, null, "", 0, 0);
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        if (!IsDecodable(fileName))
            return new(null, null, $"图片格式 {ext} 无法在本机解码，未做归一化", 0, 0);

        try
        {
            using var img = Image.FromFile(srcPath);
            var w = img.Width; var h = img.Height;
            var scale = Math.Min(1.0, (double)MaxEdge / Math.Max(w, h));
            var nw = Math.Max(1, (int)Math.Round(w * scale));
            var nh = Math.Max(1, (int)Math.Round(h * scale));
            using var bmp = new Bitmap(nw, nh);
            using (var g = Graphics.FromImage(bmp))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.DrawImage(img, new Rectangle(0, 0, nw, nh));
            }
            Directory.CreateDirectory(outDir);
            var outPath = Path.Combine(outDir, baseName + ".png");
            bmp.Save(outPath, ImageFormat.Png);
            var note = scale < 1.0 ? $"{w}×{h} → {nw}×{nh}（已降采样）" : $"{w}×{h}";
            return new(outPath, "image/png", note, nw, nh);
        }
        catch (Exception e)
        {
            // GDI+ 的异常消息里常带完整路径；这类说明会随附件进入模型上下文，不能外泄。
            Trace.TraceError($"[ImagePrep] 图片解析失败：{srcPath}：{e}");
            return new(null, null, "图片解析失败（格式不受支持或文件损坏）", 0, 0);
        }
    }

    /// <summary>读成 data URI（供 image_url 使用）。失败返回 null。</summary>
    public static string? DataUri(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length == 0 || bytes.Length > 8 * 1024 * 1024) return null;
            var mime = MimeOf(path);
            return "data:" + mime + ";base64," + Convert.ToBase64String(bytes);
        }
        catch { return null; }
    }

    public static string MimeOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".bmp" => "image/bmp",
        ".webp" => "image/webp",
        ".tif" or ".tiff" => "image/tiff",
        _ => "image/png",
    };

    /// <summary>给非视觉模型看的图片说明：让它知道「有这张图」而不是「我看过这张图」。</summary>
    public static string DescribeForTextOnly(string fileName, int width, int height, long bytes, string note)
    {
        var sb = new StringBuilder();
        sb.Append($"（图片附件：{fileName}");
        if (width > 0) sb.Append($"，{width}×{height}");
        if (bytes > 0) sb.Append($"，{bytes / 1024} KB");
        sb.Append('）');
        if (note.Length > 0) sb.Append(note);
        sb.Append("。当前模型未开启视觉解析，你看不到图像内容——不要臆测图中信息；如需分析，请提示用户以文字描述要点，或提供可抽取文本的文档。");
        return sb.ToString();
    }
}
