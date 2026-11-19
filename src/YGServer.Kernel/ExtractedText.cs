namespace YGServer.Kernel;

/// <summary>
/// 二进制文件（PDF / 图片 / Office 文档）的正文兜底抽取。
///
/// 为什么需要它：<c>read_file</c> 原本只做 <c>File.ReadAllText</c>，读到 PDF / 图片时
/// 返回的是**原始字节流**（模型看到的是 `%PDF-1.7 …` 这样的乱码），
/// 于是「附件正文已经被服务端抽好了」这件事在对话里完全不可见 ——
/// 哪怕扫描件走 OCR 成功抽出了正文，模型也读不到，只能反复空转。
///
/// 约定：
///   返回 null   → 不归我管（普通文本文件，按原逻辑读）；
///   Text 为空   → 是这类文件但抽不出正文（把原因写进 Source）；
///   Text 非空   → 正文（Source 说明来源）。
/// </summary>
public interface IExtractedTextProvider
{
    Task<ExtractedText?> TryExtractAsync(string userId, string workspaceRoot, string relativePath, CancellationToken ct);
}

/// <summary>抽取结果。<see cref="Text"/> 为空表示抽不出正文，原因见 <see cref="Source"/>。</summary>
public sealed record ExtractedText(string Text, string Source);
