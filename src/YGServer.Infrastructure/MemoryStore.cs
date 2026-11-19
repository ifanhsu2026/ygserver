using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using YGServer.Kernel;

namespace YGServer.Infrastructure;

/// <summary>
/// 记忆存储：Markdown 是唯一真相源，FTS 索引只是可重建的加速层。
///
/// 三层：
/// - MEMORY.md          核心记忆（准则，≤12 条）
/// - USER.md            用户画像（五段）
/// - daily/YYYY-MM-DD.md 每日日志
///
/// 目录在用户根下（每用户一份，物理隔离）；索引进用户 FTS（kind="memory"，跨会话）。
/// </summary>
public sealed class MemoryStore
{
    private readonly Func<string, string> _dirFor;
    private readonly Func<string, IFullText> _ftsFor;

    public MemoryStore(Func<string, string> dirFor, Func<string, IFullText> ftsFor)
    { _dirFor = dirFor; _ftsFor = ftsFor; }

    public string Dir(string uid) => _dirFor(uid);
    public string CorePath(string uid) => Path.Combine(Dir(uid), MemoryDoc.CoreFile);
    public string ProfilePath(string uid) => Path.Combine(Dir(uid), MemoryDoc.ProfileFile);
    public string DailyDir(string uid) => Path.Combine(Dir(uid), MemoryDoc.DailyDir);
    public string DailyPath(string uid, DateTimeOffset day) => Path.Combine(DailyDir(uid), day.ToString("yyyy-MM-dd") + ".md");

    /// <summary>读记忆文件。文件不存在是正常情况（返回空）；读取失败必须抛出去，
    /// 绝不能静默变成「用户没有记忆」——Agent 会据此重写覆盖已有记忆。</summary>
    private static string ReadText(string path)
    {
        if (Directory.Exists(path))
            throw new IOException("记忆路径是一个目录，无法作为记忆文件读取：" + path);
        if (!File.Exists(path)) return "";
        try { return File.ReadAllText(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Trace.TraceError($"[MemoryStore] 读取记忆文件失败：{path}：{e}");
            throw new IOException("读取记忆文件失败：" + path, e);
        }
    }

    /// <summary>按路径加锁：同一用户并发写同一份记忆时串行化，避免写一半/追加交错。</summary>
    private static readonly ConcurrentDictionary<string, object> PathLocks = new();
    private static object LockFor(string path) => PathLocks.GetOrAdd(path, _ => new object());

    private static void WriteText(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // 临时名带 Guid：固定的 <path>.tmp 会让同一用户的并发写撞名抛 IOException。
        var tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        lock (LockFor(path))
        {
            try
            {
                File.WriteAllText(tmp, text, new UTF8Encoding(false));
                File.Move(tmp, path, true);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
    }

    // ===== 核心记忆 =====
    public List<string> ReadCore(string uid) => MemoryDoc.ParseItems(ReadText(CorePath(uid)));

    /// <summary>写核心记忆：先过准入策略（容量 + 抽象性），不通过就返回可诊断的原因。</summary>
    public (bool Ok, string Reason) WriteCore(string uid, IReadOnlyList<string> items)
    {
        var clean = items.Select(i => (i ?? "").Trim()).Where(i => i.Length > 0).ToList();
        var bad = CoreMemoryPolicy.ValidateSet(clean);
        if (bad != null) return (false, bad);
        WriteText(CorePath(uid), MemoryDoc.RenderItems(clean));
        Index(uid, "core", "core", "核心记忆", string.Join("\n", clean));
        return (true, $"已写入 {clean.Count} 条核心记忆（上限 {CoreMemoryPolicy.MaxItems} 条 / {CoreMemoryPolicy.MaxTotalChars} 字）");
    }

    // ===== 用户画像 =====
    public Dictionary<string, string> ReadProfile(string uid) => MemoryDoc.ParseProfile(ReadText(ProfilePath(uid)));

    /// <summary>写画像的某一段（只允许五个固定段）。</summary>
    public (bool Ok, string Reason) WriteProfileSection(string uid, string section, string text)
    {
        if (!MemoryDoc.IsProfileSection(section))
            return (false, $"画像段只能是：{string.Join(" / ", MemoryDoc.ProfileSections)}");
        var map = ReadProfile(uid);
        map[section] = (text ?? "").Trim();
        WriteText(ProfilePath(uid), MemoryDoc.RenderProfile(map));
        Index(uid, "profile", section, "画像·" + section, map[section]);
        return (true, $"已更新画像「{section}」");
    }

    // ===== 每日日志 =====
    public string ReadDaily(string uid, DateTimeOffset day) => ReadText(DailyPath(uid, day));

    public (bool Ok, string Reason) AppendDaily(string uid, string text)
    {
        var t = (text ?? "").Trim();
        if (t.Length == 0) return (false, "内容为空");
        var now = DateTimeOffset.Now;
        var path = DailyPath(uid, now);
        Directory.CreateDirectory(DailyDir(uid));
        var header = File.Exists(path) ? "" : $"# {now:yyyy-MM-dd}\n\n";
        lock (LockFor(path))   // 追加也要串行，否则并发写会交错成乱码
            File.AppendAllText(path, header + "- " + t.Replace("\n", "\n  ") + "\n", new UTF8Encoding(false));
        Index(uid, "daily", now.ToString("yyyy-MM-dd"), "每日日志 " + now.ToString("yyyy-MM-dd"), t);
        return (true, $"已写入每日日志 {now:yyyy-MM-dd}.md");
    }

    // ===== 索引 =====
    public void Index(string uid, string kind, string id, string title, string body)
    {
        // 索引失败不影响记忆本身（Markdown 才是真相源），但必须留下痕迹，不能静默。
        try { _ftsFor(uid).Index(kind, id, "", title, body); }
        catch (Exception e) { Trace.TraceError($"[MemoryStore] 记忆索引写入失败（kind={kind} id={id}）：{e}"); }
    }

    /// <summary>跨会话检索记忆。</summary>
    public IReadOnlyList<TextHit> Search(string uid, string query, int limit = 10)
    {
        try { return _ftsFor(uid).Query(query, null, "memory", limit); }
        catch (Exception e)
        {
            // 检索失败绝不能伪装成「从没记过」——那会让跨会话记忆静默失效。
            Trace.TraceError($"[MemoryStore] 记忆检索失败：{e}");
            throw;
        }
    }

    /// <summary>把三层内容拼成提示词片段（只注入「已审核的新格式」）。</summary>
    public string BuildPrompt(string uid)
        => MemoryDoc.BuildPrompt(ReadText(CorePath(uid)), ReadText(ProfilePath(uid)));
}

/// <summary>记忆工具：memory_usage（只读）与 memory_search（检索）。</summary>
public static class MemoryTools
{
    public static IEnumerable<ITool> Create(Func<string, string> memoryDirFor, Func<string, IFullText> ftsFor)
        => new ITool[] { new MemoryUsage(memoryDirFor, ftsFor), new MemorySearch(ftsFor) };
}

sealed class MemoryUsage(Func<string, string> dirFor, Func<string, IFullText> ftsFor) : ITool
{
    public string Name => "memory_usage";
    public string Description => "读取已固定的核心记忆、用户画像和今日日志。稳定版本的记忆只读，任务不能修改记忆。";
    public JsonObject Schema => ToolArgs.Schema(new[] { "action" },
        ("action", "string", "read"));
    public ToolCategory Category => ToolCategory.ReadOnly;
    public TimeSpan Timeout => TimeSpan.FromSeconds(20);

    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        var action = ToolArgs.Str(a, "action").Trim().ToLowerInvariant();
        var store = new MemoryStore(dirFor, ftsFor);
        switch (action)
        {
            case "":
            case "read":
                {
                    var sb = new StringBuilder();
                    var core = store.ReadCore(c.UserId);
                    sb.AppendLine("【核心记忆】" + (core.Count == 0 ? "（空）" : ""));
                    foreach (var i in core) sb.AppendLine("- " + i);
                    sb.AppendLine();
                    sb.AppendLine("【用户画像】");
                    var profile = store.ReadProfile(c.UserId);
                    foreach (var s in MemoryDoc.ProfileSections)
                        sb.AppendLine($"{s}：{(profile.TryGetValue(s, out var v) && v.Length > 0 ? v : "（空）")}");
                    sb.AppendLine();
                    sb.AppendLine("【今日日志】");
                    var daily = store.ReadDaily(c.UserId, DateTimeOffset.Now);
                    sb.AppendLine(string.IsNullOrWhiteSpace(daily) ? "（空）" : daily.Trim());
                    return Task.FromResult(ToolResult.Ok(sb.ToString()));
                }
            case "write_core":
            case "write_profile":
            case "daily":
                return Task.FromResult(ToolResult.Fail("稳定版本的记忆为只读，任务不能修改核心记忆、用户画像或日志。", "memory_read_only"));
            default:
                return Task.FromResult(ToolResult.Fail($"未知 action：{action}（可用：read）", "invalid_arguments"));
        }
    }
}

sealed class MemorySearch(Func<string, IFullText> fts) : ITool
{
    public string Name => "memory_search";
    public string Description => "跨会话检索记忆（核心记忆 / 用户画像 / 每日日志）。返回命中的类型、标题与片段。";
    public JsonObject Schema => ToolArgs.Schema(new[] { "query" },
        ("query", "string", "检索词"), ("limit", "integer", "返回条数，默认 10，最大 30"));
    public ToolCategory Category => ToolCategory.ReadOnly;
    public TimeSpan Timeout => TimeSpan.FromSeconds(20);

    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        var q = ToolArgs.Str(a, "query").Trim();
        if (q.Length == 0) return Task.FromResult(ToolResult.Fail("缺少 query", "invalid_arguments"));
        var limit = Math.Clamp(ToolArgs.Int(a, "limit", 10), 1, 30);
        var hits = fts(c.UserId).Query(q, null, "memory", limit);
        if (hits.Count == 0) return Task.FromResult(ToolResult.Ok("记忆库里没有命中该检索词"));
        var sb = new StringBuilder();
        var n = 0;
        foreach (var h in hits)
        {
            n++;
            sb.AppendLine($"[{n}] {h.Title}");
            sb.AppendLine("  " + h.Snippet.Replace("[", "").Replace("]", ""));
        }
        return Task.FromResult(ToolResult.Ok(sb.ToString()));
    }
}
