using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using YGServer.Kernel;
using YGServer.Projects;

namespace YGServer.Infrastructure;

/// <summary>出站安全：拒绝私网、环回、链路本地、云元数据；DNS 解析后校验，重定向逐跳校验。</summary>
public static class SsrfGuard
{
    public static bool IsBlocked(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal || ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.IPv6None);
        var b = ip.GetAddressBytes();
        return b[0] == 10 || b[0] == 0 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) ||
               (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] >= 64 && b[1] <= 127) || b[0] >= 224;
    }

    public static async Task<string?> CheckAsync(Uri uri, CancellationToken ct)
    {
        if (uri.Scheme is not ("http" or "https")) return "只允许 http/https";
        if (!string.IsNullOrEmpty(uri.UserInfo)) return "URL 不允许携带账号信息";
        IPAddress[] ips;
        if (IPAddress.TryParse(uri.Host, out var lit)) ips = new[] { lit };
        else { try { ips = await Dns.GetHostAddressesAsync(uri.Host, ct); } catch (SocketException) { return "域名无法解析"; } }
        if (ips.Length == 0) return "域名无法解析";
        return ips.Any(IsBlocked) ? "目标地址属于内网/环回/元数据地址，已拒绝" : null;
    }
}

public static class WebTools
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All, ConnectTimeout = TimeSpan.FromSeconds(10) })
    { Timeout = TimeSpan.FromSeconds(30) };

    /// <summary>单条快照正文的最大长度：超出即截断，避免一条长网页把快照存储撑爆。</summary>
    private const int MaxCaptureBody = 20000;

    public static IEnumerable<ITool> Create(Func<SearchSettings> settings, Func<string, IFullText> ftsFor) => new ITool[] { new WebSearch(settings, ftsFor), new FetchPage(), new BatchFetch() };

    internal static string Scope(ToolContext c) => c.RunId.ToString();
    internal static string Tree(ToolContext c) => c.RootRunId.ToString();

    /// <summary>抓取网页正文。保留旧契约（只返回正文与错误），多处调用方依赖此签名。</summary>
    public static async Task<(string? text, string? error)> FetchAsync(string url, int maxChars, CancellationToken ct)
    {
        var (text, _title, err) = await FetchWithMetaAsync(url, maxChars, ct);
        return (text, err);
    }

    /// <summary>
    /// 抓取网页并同时取出页面标题，返回 (正文, 标题, 错误)。
    /// 之所以另开方法而不是改 <see cref="FetchAsync"/> 的签名：既有调用方依赖旧的两元组契约，
    /// 只能加不能改；标题是「来源快照」的新需求，旧契约里没有位置放它。
    /// </summary>
    public static async Task<(string? text, string title, string? error)> FetchWithMetaAsync(string url, int maxChars, CancellationToken ct)
    {
        var uri = Uri.TryCreate(url, UriKind.Absolute, out var u) ? u : null;
        if (uri == null) return (null, "", "URL 无效");
        for (var hop = 0; hop < 5; hop++)
        {
            var bad = await SsrfGuard.CheckAsync(uri, ct);
            if (bad != null) return (null, "", bad);
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, uri);
                // 伪装浏览器 UA：诚实 UA 会被大量站点直接拒绝
                req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36");
                req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
                using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                if ((int)resp.StatusCode is >= 300 and < 400 && resp.Headers.Location != null) { uri = new Uri(uri, resp.Headers.Location); continue; }
                if (!resp.IsSuccessStatusCode) return (null, "", $"HTTP {(int)resp.StatusCode}（{resp.ReasonPhrase}）");
                var mt = resp.Content.Headers.ContentType?.MediaType ?? "";
                if (!(mt.StartsWith("text/") || mt.Contains("json") || mt.Contains("xml") || mt == "")) return (null, "", $"不支持的内容类型：{mt}");
                await using var s = await resp.Content.ReadAsStreamAsync(ct);
                var buf = new byte[Math.Min(2_000_000, maxChars * 8)];
                var n = 0; int r;
                while (n < buf.Length && (r = await s.ReadAsync(buf.AsMemory(n), ct)) > 0) n += r;
                // 编码嗅探：中文站点大量用 GB2312/GBK/Big5，只按 UTF-8 解会乱码
                var body = TextDecoder.Decode(buf.AsSpan(0, n).ToArray(), resp.Content.Headers.ContentType?.ToString());
                var isHtml = mt.Contains("html") || body.TrimStart().StartsWith("<");
                var text = isHtml ? HtmlToText(body) : body;
                var clipped = text.Length > maxChars ? text[..maxChars] : text;
                // 标题必须从原始 HTML 里取：HtmlToText 之后 title 已被拍平成正文里的一行，认不出来。
                var title = isHtml ? ExtractTitle(body) : "";
                if (title.Length == 0) title = FirstLine(clipped);
                return (clipped, title, null);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return (null, "", "请求超时（30 秒内未响应）"); }
            catch (HttpRequestException hre) { return (null, "", SearchEngine.Describe(hre)); }
        }
        return (null, "", "重定向次数过多");
    }

    /// <summary>从 HTML 原始文本里取 &lt;title&gt;：去标签、解码实体、压空白。取不到返回空串。</summary>
    internal static string ExtractTitle(string html)
    {
        var m = Regex.Match(html, @"<title[^>]*>([\s\S]*?)</title>", RegexOptions.IgnoreCase);
        if (!m.Success) return "";
        var t = Regex.Replace(m.Groups[1].Value, "<[^>]+>", " ");
        t = WebUtility.HtmlDecode(t);
        return Regex.Replace(t, @"\s+", " ").Trim();
    }

    /// <summary>页面没有 title 标签时的兜底：取正文第一行，最多 120 字符。</summary>
    private static string FirstLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var line = text.TrimStart();
        var idx = line.IndexOf('\n');
        if (idx >= 0) line = line[..idx];
        line = line.Trim();
        return line.Length > 120 ? line[..120] : line;
    }

    /// <summary>快照正文截断到 20000 字符，超出加省略标记。</summary>
    internal static string ClipBody(string body)
    {
        if (body.Length <= MaxCaptureBody) return body;
        return body[..MaxCaptureBody] + "…（正文已截断）";
    }

    /// <summary>
    /// 写一条网页采集快照。拿不到 sink（诊断模式未注册 Host 实现）就跳过，绝不报错；
    /// 写入异常一律吞掉 —— 快照是附加产物，不能反过来把抓取/搜索主流程带崩。
    /// </summary>
    internal static void Capture(ToolContext c, WebCapture capture)
    {
        try
        {
            // Infrastructure 不引用 DI 扩展包，这里用 IServiceProvider 自带的非泛型 GetService 取实现。
            var sink = c.Services?.GetService(typeof(IWebCaptureSink)) as IWebCaptureSink;
            if (sink == null) return;
            if (string.IsNullOrEmpty(capture.Id))
                capture.Id = "w" + DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff") + Guid.NewGuid().ToString("N")[..8];
            // ProjectId 为空表示「不属于任何项目」，只在该用户自己的库里留一份。
            sink.Capture(c.UserId, c.ProjectId ?? "", capture);
        }
        catch (Exception e)
        {
            Trace.TraceError($"[WebTools] 采集快照写入失败：{e}");
        }
    }

    public static string HtmlToText(string html)
    {
        html = Regex.Replace(html, @"<(script|style|noscript)[\s\S]*?</\1>", " ", RegexOptions.IgnoreCase);
        html = Regex.Replace(html, @"<(br|/p|/div|/li|/h\d|/tr)[^>]*>", "\n", RegexOptions.IgnoreCase);
        html = Regex.Replace(html, "<[^>]+>", " ");
        html = WebUtility.HtmlDecode(html);
        html = Regex.Replace(html, @"[ \t\u00a0]+", " ");
        return Regex.Replace(html, @"\n\s*\n+", "\n").Trim();
    }
}

sealed class WebSearch(Func<SearchSettings> settings, Func<string, IFullText> ftsFor) : ITool
{
    public string Name => "web_search";
    public string Description => "联网搜索，返回编号、标题、来源域名、完整链接与摘要（可用 [N] 引用）。同一任务内会限制近重复、过度检索；已有足够信息时直接作答。";
    public JsonObject Schema => ToolArgs.Schema(new[] { "query" }, ("query", "string", "搜索词"));
    public ToolCategory Category => ToolCategory.ReadOnly;
    public async Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        var q = ToolArgs.Str(a, "query"); var s = settings();
        var guard = c.SearchGuard;
        if (guard != null)
        {
            var v = guard.Gate(q, WebTools.Scope(c), WebTools.Tree(c));
            if (!v.Allowed) return ToolResult.Ok(v.Message!);
        }
        IReadOnlyList<SearchHit> hits; string? answer; string provider;
        try
        {
            (hits, answer, provider) = await SearchEngine.SearchAsync(s, q, ct);
        }
        catch (SearchProviderException e)
        {
            // 供应商错误不计检索预算（只有正常返回（含空结果）才计）
            return ToolResult.Fail("搜索失败：" + e.Message, "search_failed");
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            return ToolResult.Fail("搜索失败：" + SearchEngine.Describe(e), "search_failed");
        }
        var text = SearchEngine.Format(hits, answer);
        // 搜索只拿到摘要、没有正文：逐条留 excerpt_only 快照，并在结果里标「摘要，待核实」，
        // 否则报告里的外部来源会被当成已核实的事实。
        SaveExcerptCaptures(c, hits);
        var marked = MarkExcerptResults(text, hits);
        // 结果沉淀：写入工作区 research/ 目录，便于后续引用与复核
        var (saved, failedSave) = SaveResearch(c, q, provider, hits);
        // 跨会话研究库：沉淀进用户全文索引，Agent 可用 search_research 回溯
        var failedIndex = s.ResearchLibrary && hits.Count > 0 ? IndexResearch(c, q, hits) : 0;
        guard?.RecordSearch(marked, WebTools.Scope(c), WebTools.Tree(c));
        var ms = guard?.MilestoneAfterSearch(WebTools.Scope(c));
        // 沉淀失败必须如实说，不能让模型以为「结果已保存」。
        var notes = new List<string>();
        if (saved.Length > 0) notes.Add($"结果已保存到 {saved}");
        var failed = failedSave + failedIndex;
        if (failed > 0) notes.Add($"{failed} 条结果未能沉淀");
        var tail = notes.Count > 0 ? "\n\n（" + string.Join("；", notes) + "）" : "";
        return ToolResult.Ok(marked + tail + (ms ?? ""));
    }

    /// <summary>
    /// 把只有摘要、没有正文的搜索结果逐条写成 excerpt_only 快照。
    /// 写入失败不影响检索结果（WebTools.Capture 内部已吞异常）。
    /// </summary>
    private static void SaveExcerptCaptures(ToolContext c, IReadOnlyList<SearchHit> hits)
    {
        foreach (var h in hits)
        {
            if (string.IsNullOrWhiteSpace(h.Url)) continue;
            WebTools.Capture(c, new WebCapture
            {
                // 归一化 URL：与 fetch_page 的快照同一套写法，界面才能把摘要与正文认成同一个来源。
                Url = SearchTrafficGuard.NormalizeUrl(h.Url),
                Title = h.Title ?? "",
                FetchedAt = DateTimeOffset.UtcNow.ToString("O"),
                Status = "excerpt_only",
                Body = h.Snippet ?? "",
                ExcerptOnly = true,
                Meta = "搜索结果摘要，未取得正文"
            });
        }
    }

    /// <summary>
    /// 给搜索结果里每条带 URL 的条目追加「（摘要，待核实）」标记。
    /// 只追加不改写：模型看到的原始结果文本保持不变。
    /// </summary>
    private static string MarkExcerptResults(string text, IReadOnlyList<SearchHit> hits)
    {
        if (string.IsNullOrEmpty(text) || hits.Count == 0) return text;
        var urls = new HashSet<string>(hits.Where(h => !string.IsNullOrWhiteSpace(h.Url)).Select(h => h.Url!), StringComparer.Ordinal);
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var cr = line.EndsWith('\r');
            var core = cr ? line[..^1] : line;
            const string tag = "URL: ";
            var idx = core.IndexOf(tag, StringComparison.Ordinal);
            if (idx < 0) continue;
            var url = core[(idx + tag.Length)..].Trim();
            if (url.Length == 0 || !urls.Contains(url)) continue;
            core += " （摘要，待核实）";
            lines[i] = cr ? core + "\r" : core;
        }
        return string.Join('\n', lines);
    }

    /// <summary>把搜索结果沉淀到工作区 research/ 目录，返回 (相对路径, 未能沉淀的条数)。</summary>
    private static (string Path, int Failed) SaveResearch(ToolContext c, string query, string provider, IReadOnlyList<SearchHit> hits)
    {
        if (hits.Count == 0) return ("", 0);
        try
        {
            var dir = Path.Combine(c.WorkspaceRoot, "research");
            Directory.CreateDirectory(dir);
            // 文件名用 Guid：GetHashCode 取模会碰撞，碰撞会静默覆盖上一份检索留档。
            var name = $"search-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..8]}.md";
            var path = Path.Combine(dir, name);
            var sb = new StringBuilder();
            sb.AppendLine($"# 搜索结果：{query}");
            sb.AppendLine();
            sb.AppendLine($"- 时间：{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
            sb.AppendLine($"- 通道：{provider}");
            sb.AppendLine();
            var n = 0;
            foreach (var h in hits)
            {
                n++;
                sb.AppendLine($"## [{n}] {h.Title}");
                sb.AppendLine();
                sb.AppendLine($"- 来源：{SearchEngine.DomainOf(h.Url)}");
                sb.AppendLine($"- 链接：{h.Url}");
                if (h.Snippet.Length > 0) { sb.AppendLine(); sb.AppendLine(h.Snippet); }
                sb.AppendLine();
            }
            File.WriteAllText(path, sb.ToString());
            // 检索快照是过程材料（1.0.10）：留在工作区供模型回读，但**不登记产物**——不上交付物清单/产物卡
            return (WorkspaceScope.Relative(c.WorkspaceRoot, path), 0);
        }
        catch (Exception e)
        {
            Trace.TraceError($"[WebTools] 检索结果落盘失败：{e}");
            return ("", hits.Count);   // 一条都没存上：如实计数
        }
    }

    /// <summary>
    /// 跨会话研究库：把本次搜索的标题、链接与摘要沉淀进用户全文索引（kind="research"，projectId 为空表示跨会话）。
    /// 之后任何会话都可以用 search_research 回溯。写入失败不影响本次检索结果，但会返回未能沉淀的条数。
    /// </summary>
    private int IndexResearch(ToolContext c, string query, IReadOnlyList<SearchHit> hits)
    {
        try
        {
            var sb = new StringBuilder();
            foreach (var h in hits)
            {
                sb.Append(h.Title).Append('\n');
                sb.Append(h.Url).Append('\n');
                if (h.Snippet.Length > 0) sb.Append(h.Snippet).Append('\n');
                sb.Append('\n');
            }
            // 每次检索一条独立记录（标题=检索词，便于按词回溯）；用 Guid 避免同一毫秒内的 id 碰撞。
            var id = "r" + DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff") + Guid.NewGuid().ToString("N")[..8];
            ftsFor(c.UserId).Index("research", id, "", query, sb.ToString());
            return 0;
        }
        catch (Exception e)
        {
            Trace.TraceError($"[WebTools] 研究库写入失败：{e}");
            return hits.Count;
        }
    }
}

sealed class FetchPage : ITool
{
    public string Name => "fetch_page";
    public string Description => "抓取网页正文文本（拒绝内网地址）。同任务重复抓取同一 URL 会复用结果。";
    public JsonObject Schema => ToolArgs.Schema(new[] { "url" }, ("url", "string", "http/https 地址"), ("max_chars", "integer", "最大字符数，默认 8000"));
    public ToolCategory Category => ToolCategory.ReadOnly;
    public async Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        var url = ToolArgs.Str(a, "url"); var max = Math.Clamp(ToolArgs.Int(a, "max_chars", 8000), 500, 30000);
        var guard = c.SearchGuard; var key = SearchTrafficGuard.NormalizeUrl(url);
        // 命中复用说明该页此前在本任务里抓过、快照那时已写，这里不重复写。
        if (guard?.CachedPage(key, WebTools.Scope(c)) is { } cached) return ToolResult.Ok("【已抓取页面复用】本任务此前已抓取过该页面，以下沿用此前结果；不要重复抓取同一页面。\n" + cached);
        if (guard != null && guard.Gate("fetch " + url, WebTools.Scope(c), WebTools.Tree(c)) is { Kind: GateKind.ActionBudget } v) return ToolResult.Ok(v.Message!);
        try
        {
            var (text, title, err) = await WebTools.FetchWithMetaAsync(url, max, ct);
            if (err != null)
            {
                // 失败也要留痕：界面据此显示「该来源抓取失败」，同时保留此前采集的版本与时间。
                SaveFailedCapture(c, key, url, err);
                return ToolResult.Fail("抓取失败：" + err, "fetch_failed");
            }
            guard?.RememberPage(key, text!, WebTools.Scope(c));
            // 抓取成功留快照：URL + 标题 + 抓取时间 + 正文，报告里的外部来源才可核实。
            WebTools.Capture(c, new WebCapture
            {
                Url = key,
                Title = title,
                FetchedAt = DateTimeOffset.UtcNow.ToString("O"),
                Status = "ok",
                Body = WebTools.ClipBody(text!),
                ExcerptOnly = false,
                Meta = $"max_chars={max}"
            });
            return ToolResult.Ok(text + guard?.NoteFetch(WebTools.Scope(c)));
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested) { return ToolResult.Fail("抓取失败：" + e.Message, "fetch_failed"); }
    }

    /// <summary>
    /// 抓取失败时补一条 failed 快照。URL 本身不可用（不是 http/https 绝对地址）时跳过，
    /// 记一条没有地址的失败对界面没有意义。
    /// </summary>
    private static void SaveFailedCapture(ToolContext c, string key, string url, string err)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme is not ("http" or "https"))) return;
        var reason = err.Length > 200 ? err[..200] + "…" : err;
        WebTools.Capture(c, new WebCapture
        {
            Url = key,
            Title = "",
            FetchedAt = DateTimeOffset.UtcNow.ToString("O"),
            Status = "failed",
            Body = "",
            ExcerptOnly = false,
            Meta = reason
        });
    }
}

sealed class BatchFetch : ITool
{
    public string Name => "batch_fetch";
    public string Description => "并发抓取多个网页（最多 5 个），每个返回头部文本。";
    public JsonObject Schema
    {
        get { var s = ToolArgs.Schema(new[] { "max_chars" }, ("max_chars", "integer", "每页最大字符数，默认 3000")); ((JsonObject)s["properties"]!)["urls"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "地址列表" }; return s; }
    }
    public ToolCategory Category => ToolCategory.ReadOnly;
    public async Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        var urls = (a["urls"] as JsonArray)?.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).Take(5).ToList() ?? new();
        if (urls.Count == 0) return ToolResult.Fail("urls 为空", "invalid_arguments");
        var max = Math.Clamp(ToolArgs.Int(a, "max_chars", 3000), 500, 10000);
        var tasks = urls.Select(async u =>
        {
            try
            {
                var (t, title, e) = await WebTools.FetchWithMetaAsync(u, max, ct);
                c.SearchGuard?.NoteFetch(WebTools.Scope(c));
                // 批量抓取同样要留来源快照：否则报告里的引用无法回溯到采集时点
                WebTools.Capture(c, new WebCapture
                {
                    Url = SearchTrafficGuard.NormalizeUrl(u),
                    Title = title,
                    FetchedAt = DateTimeOffset.UtcNow.ToString("O"),
                    Status = e != null ? "failed" : "ok",
                    Body = e != null ? "" : WebTools.ClipBody(t!),
                    ExcerptOnly = false,
                    Meta = e != null ? e : $"max_chars={max}"
                });
                return $"## {u}\n{(e != null ? "抓取失败：" + e : t)}";
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                WebTools.Capture(c, new WebCapture
                {
                    Url = SearchTrafficGuard.NormalizeUrl(u),
                    FetchedAt = DateTimeOffset.UtcNow.ToString("O"),
                    Status = "failed",
                    Body = "",
                    ExcerptOnly = false,
                    Meta = ex.Message
                });
                return $"## {u}\n抓取失败：{ex.Message}";
            }
        });
        return ToolResult.Ok(string.Join("\n\n", await Task.WhenAll(tasks)));
    }
}
