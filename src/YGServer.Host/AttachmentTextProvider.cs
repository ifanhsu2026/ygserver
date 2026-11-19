using YGServer.Infrastructure;
using YGServer.Kernel;
using YGServer.Projects;

namespace YGServer.Host;

/// <summary>
/// 让工作区里的附件能被 <c>read_file</c> 读到**正文**而不是字节流。
///
/// 背景：对话附件在上传时就会走一次 <see cref="IMaterialExtractor"/>（扫描件走 OCR），
/// 抽取结果存在附件文档与全文索引里；但 Agent 的工作区工具里
/// <c>read_file</c> 只做 <c>File.ReadAllText</c>，读 PDF 得到的是二进制乱码，
/// <c>search_attachments</c> / <c>read_attachment</c> 又常常不在 Agent 的可用工具里。
/// 于是「正文其实早就抽好了」这件事对模型完全不可见 —— 模型只能反复空转。
///
/// 本实现让 <c>read_file</c> 命中附件时直接返回抽取正文：
/// ① 已有正文 → 直接返回；
/// ② 没有正文（历史上抽取失败、或换机后没重抽）→ **当场重新抽取**（含 OCR）并写回附件文档与全文索引。
/// </summary>
public sealed class AttachmentTextProvider : IExtractedTextProvider
{
    private readonly IUserStores _users;
    private readonly IMaterialExtractor _extractor;

    public AttachmentTextProvider(IUserStores users, IMaterialExtractor extractor)
    {
        _users = users;
        _extractor = extractor;
    }

    /// <summary>需要正文兜底抽取的扩展名。</summary>
    private static readonly HashSet<string> BinaryExts = new(StringComparer.OrdinalIgnoreCase)
    { ".pdf", ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff", ".gif", ".webp", ".docx", ".xlsx", ".pptx" };

    public async Task<ExtractedText?> TryExtractAsync(string userId, string workspaceRoot, string relativePath, CancellationToken ct)
    {
        var ext = Path.GetExtension(relativePath);
        if (!BinaryExts.Contains(ext)) return null;

        var docs = _users.Docs(userId);
        var att = FindAttachment(docs, relativePath);
        if (att == null)
            return new ExtractedText("", $"这是二进制文件（{ext}），没有可读文本层；它不是本对话的附件，无法抽取正文。请改用文本格式的文件。");

        if (!string.IsNullOrWhiteSpace(att.Text))
            return new ExtractedText(att.Text, $"附件《{att.FileName}》已抽取正文");

        // 没有正文 → 当场重抽（扫描件会走 OCR）
        var full = Path.Combine(workspaceRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(full))
            return new ExtractedText("", $"附件《{att.FileName}》的正文暂时取不到：附件文件已不存在。");

        MaterialExtraction res;
        try { res = await _extractor.ExtractAsync(full, att.FileName, ct); }
        catch (Exception e) { return new ExtractedText("", $"附件《{att.FileName}》抽取失败：{e.Message}"); }

        att.ExtractStatus = res.Status;
        att.Text = res.Text;
        docs.Put("att", att.Id, att, att.ConversationId);
        if (!string.IsNullOrEmpty(res.Text))
        {
            AttachmentTextStore.Put(userId, att.Id, res.Text);
            _users.Text(userId).Index("attachment", att.Id, att.ConversationId, att.FileName, res.Text);
            return new ExtractedText(res.Text, $"附件《{att.FileName}》抽取正文（{res.Status}，{res.Text.Length} 字符）");
        }
        return new ExtractedText("", $"附件《{att.FileName}》抽取失败（{res.Status}）：没有可用正文。请改用文本格式的文件，或提供可读文本的资料。");
    }

    /// <summary>
    /// 定位工作区文件对应的附件：
    /// ① 精确匹配 <c>attachments/&lt;convId&gt;/&lt;attId&gt;.pdf</c>；
    /// ② 兜底按文件名匹配（模型常把附件复制或改名到 build/ 再读）——唯一命中才认。
    /// </summary>
    private static AttachmentDoc? FindAttachment(IDocStore docs, string relativePath)
    {
        var segs = relativePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segs.Length >= 3 && segs[0].Equals("attachments", StringComparison.OrdinalIgnoreCase))
        {
            var id = Path.GetFileNameWithoutExtension(segs[^1]);
            var direct = docs.Get<AttachmentDoc>("att", id);
            if (direct != null) return direct;
        }
        var name = Path.GetFileName(relativePath);
        if (string.IsNullOrWhiteSpace(name)) return null;
        var cands = docs.List<AttachmentDoc>("att")
            .Where(a => string.Equals(a.FileName, name, StringComparison.OrdinalIgnoreCase)).ToList();
        return cands.Count == 1 ? cands[0] : null;
    }
}
