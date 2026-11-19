using System.Text.Json.Nodes;
using YGServer.Kernel;

namespace YGServer.Infrastructure;

/// <summary>
/// 附件与研究库检索工具。
/// 附件正文在上传时已被抽取并建立全文索引，Agent 可以按内容定位，而不是靠文件名猜。
/// </summary>
public static class AttachmentTools
{
    public static IEnumerable<ITool> Create(Func<string, IFullText> ftsFor) => new ITool[] { new SearchAttachments(ftsFor), new ReadAttachment(), new SearchResearch(ftsFor) };
}

sealed class SearchAttachments(Func<string, IFullText> fts) : ITool
{
    public string Name => "search_attachments";
    public string Description => "按内容检索本对话上传的附件（文档正文已抽取并建立全文索引）。"
        + "返回命中的附件 ID、文件名与片段；命中后用 read_attachment(attachment_id, offset) 读取上下文。";
    public JsonObject Schema => ToolArgs.Schema(new[] { "query" }, ("query", "string", "检索词"));
    public ToolCategory Category => ToolCategory.ReadOnly;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        var q = ToolArgs.Str(a, "query");
        if (q.Length == 0) return Task.FromResult(ToolResult.Fail("缺少 query", "invalid_arguments"));
        var hits = fts(c.UserId).Query(q, c.ConversationId?.ToString(), "attachment", 10);
        if (hits.Count == 0) return Task.FromResult(ToolResult.Ok("本对话的附件里没有命中该检索词"));
        var sb = new System.Text.StringBuilder();
        var n = 0;
        foreach (var h in hits)
        {
            n++;
            sb.AppendLine($"[{n}] {h.Title}（attachment_id={h.Id}）");
            sb.AppendLine("  " + h.Snippet.Replace("[", "").Replace("]", "").Replace("…", "…"));
            sb.AppendLine($"  直读：read_attachment(attachment_id=\"{h.Id}\", offset=0, limit=2000)");
        }
        return Task.FromResult(ToolResult.Ok(sb.ToString()));
    }
}

sealed class ReadAttachment : ITool
{
    public string Name => "read_attachment";
    public string Description => "读取附件抽取出来的正文（分页）。attachment_id 来自 search_attachments 的结果；query 可让服务端直接定位到命中处。";
    public JsonObject Schema => ToolArgs.Schema(new[] { "attachment_id" },
        ("attachment_id", "string", "附件 ID"), ("offset", "integer", "起始字符偏移"), ("limit", "integer", "长度，最大 12000"), ("query", "string", "检索词；给出后自动定位命中处"));
    public ToolCategory Category => ToolCategory.ReadOnly;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        var id = ToolArgs.Str(a, "attachment_id");
        if (id.Length == 0) return Task.FromResult(ToolResult.Fail("缺少 attachment_id", "invalid_arguments"));
        var text = AttachmentTextStore.Get(c, id);
        if (string.IsNullOrEmpty(text)) return Task.FromResult(ToolResult.Fail("找不到附件或附件没有可读文本", "not_found"));
        var query = ToolArgs.Str(a, "query");
        if (query.Length > 0)
        {
            var locs = TextLocator.Locate(text, query, 3);
            if (locs.Count == 0) return Task.FromResult(ToolResult.Ok($"附件 {id} 中未找到「{query}」"));
            var sb = new System.Text.StringBuilder($"附件 {id}（全文 {text.Length} 字符）");
            var n = 0;
            foreach (var loc in locs) sb.AppendLine($"\n命中 {++n}：{TextLocator.Format(loc, 800)}");
            return Task.FromResult(ToolResult.Ok(sb.ToString()));
        }
        var off = Math.Clamp(ToolArgs.Int(a, "offset", 0), 0, text.Length);
        var len = Math.Clamp(ToolArgs.Int(a, "limit", 8000), 1, 12000);
        var seg = text.Substring(off, Math.Min(len, text.Length - off));
        var more = off + seg.Length < text.Length ? $"\n[还有内容：offset={off + seg.Length}]" : "";
        return Task.FromResult(ToolResult.Ok($"附件 {id}（第 {TextLocator.LineOf(text, off)} 行起）\n{seg}{more}"));
    }
}

sealed class SearchResearch(Func<string, IFullText> fts) : ITool
{
    public string Name => "search_research";
    public string Description => "检索跨会话的研究知识库（历次联网检索沉淀下来的标题、链接与摘要）。用于回溯此前查过的资料。";
    public JsonObject Schema => ToolArgs.Schema(new[] { "query" }, ("query", "string", "检索词"));
    public ToolCategory Category => ToolCategory.ReadOnly;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        var q = ToolArgs.Str(a, "query");
        if (q.Length == 0) return Task.FromResult(ToolResult.Fail("缺少 query", "invalid_arguments"));
        var hits = fts(c.UserId).Query(q, null, "research", 10);
        if (hits.Count == 0) return Task.FromResult(ToolResult.Ok("研究知识库里没有命中该检索词"));
        var sb = new System.Text.StringBuilder();
        var n = 0;
        foreach (var h in hits) sb.AppendLine($"[{++n}] {h.Title}\n  {h.Snippet.Replace("[", "").Replace("]", "")}");
        return Task.FromResult(ToolResult.Ok(sb.ToString()));
    }
}

/// <summary>
/// 附件正文的进程内缓存（由上传端点写入）。
/// 必须有上限：单条正文上限 20 万字符，只 Put 不 Remove 会让内存单调增长、最终 OOM。
/// </summary>
public static class AttachmentTextStore
{
    /// <summary>缓存条数上限；超出时淘汰最早写入的条目。</summary>
    public const int MaxEntries = 512;

    private sealed record Entry(string Text, long Seq);

    private static readonly object Gate = new();
    private static readonly Dictionary<string, Entry> Cache = new(StringComparer.Ordinal);
    // 写入顺序队列（key + 序号）。序号用来区分「同一个 key 被重新写入」：
    // 队列里可能存在同一 key 的旧记录，只有序号与当前一致的那条才算数，
    // 否则会把刚写入的新值误删。
    private static readonly Queue<(string Key, long Seq)> Order = new();
    private static long _seq;

    public static void Put(string userId, string attachmentId, string text)
    {
        var key = userId + ":" + attachmentId;
        lock (Gate)
        {
            var seq = ++_seq;
            Cache[key] = new Entry(text, seq);
            Order.Enqueue((key, seq));
            while (Cache.Count > MaxEntries && Order.Count > 0)
            {
                var (k, s) = Order.Dequeue();
                if (Cache.TryGetValue(k, out var e) && e.Seq == s) Cache.Remove(k);   // 真正淘汰最老的一条
            }
        }
    }

    public static string? Get(ToolContext c, string attachmentId) => Get(c.UserId, attachmentId);

    public static string? Get(string userId, string attachmentId)
    {
        lock (Gate) { return Cache.TryGetValue(userId + ":" + attachmentId, out var e) ? e.Text : null; }
    }

    /// <summary>删除附件时清掉它的正文缓存（由 Host 层在删除附件后调用）。</summary>
    public static void Remove(string userId, string attachmentId)
    {
        lock (Gate) { Cache.Remove(userId + ":" + attachmentId); }
    }

    /// <summary>当前缓存条数（诊断与测试用）。</summary>
    public static int Count { get { lock (Gate) return Cache.Count; } }
}
