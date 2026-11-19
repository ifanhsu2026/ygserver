using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace YGServer.Infrastructure;

/// <summary>搜索服务配置。</summary>
public sealed class SearchSettings
{
    /// <summary>none / free / tavily / serpapi / searxng；可用逗号分隔表示降级链（如 "tavily,free"）。</summary>
    public string Provider { get; set; } = "none";
    public List<string> ApiKeys { get; set; } = new();
    public string BaseUrl { get; set; } = "";
    /// <summary>Tavily 检索深度：basic / advanced。</summary>
    public string SearchDepth { get; set; } = "basic";
    /// <summary>Tavily AI 摘要。默认关闭——它会改写数字与实体名（48亿→$48B、中核→Zhonghe）。</summary>
    public bool IncludeAnswer { get; set; }
    /// <summary>Tavily 原文返回（进临时索引，不进上下文）。</summary>
    public bool IncludeRawContent { get; set; }
    public int MaxResults { get; set; } = 10;
    /// <summary>单把 Key 的循环使用上限，达到后轮换到下一把。</summary>
    public int KeyCycleLimit { get; set; } = 100;
    /// <summary>开启后搜索结果沉淀进跨会话研究库。</summary>
    public bool ResearchLibrary { get; set; }

    public IReadOnlyList<string> Providers => (Provider ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(p => p.ToLowerInvariant()).Distinct().ToList();
}

/// <summary>供应商错误。Retryable 表示换一把 Key 可能解决（401/403/429）。</summary>
public sealed class SearchProviderException(string message, bool retryable = false, int status = 0) : Exception(message)
{
    public bool Retryable { get; } = retryable;
    public int Status { get; } = status;
}

/// <summary>统一搜索结果。</summary>
public sealed record SearchHit(string Title, string Url, string Snippet, string? RawContent = null);

/// <summary>
/// 文本编码嗅探：中文站点大量使用 GB2312/GBK/Big5，只按 UTF-8 解会大面积乱码。
/// 判定顺序：Content-Type charset → &lt;meta charset&gt; → UTF-8 严格解码 → GB18030 → Big5 → Latin1。
/// </summary>
public static class TextDecoder
{
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    private static readonly Regex MetaCharset = new("""<meta[^>]+charset\s*=\s*["']?\s*([\w\-]+)""", RegexOptions.IgnoreCase);

    static TextDecoder()
    {
        try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); } catch { }
    }

    public static string Decode(byte[] bytes, string? contentType)
    {
        if (bytes.Length == 0) return "";
        var head = Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 2048));

        var fromHeader = CharsetOf(contentType);
        if (fromHeader != null) return TryDecode(bytes, fromHeader) ?? DecodeStrict(bytes);

        var m = MetaCharset.Match(head);
        if (m.Success)
        {
            var cs = m.Groups[1].Value.Trim();
            var dec = TryDecode(bytes, cs);
            if (dec != null) return dec;
        }
        return DecodeStrict(bytes);
    }

    private static string? CharsetOf(string? contentType)
    {
        if (string.IsNullOrEmpty(contentType)) return null;
        var i = contentType.IndexOf("charset=", StringComparison.OrdinalIgnoreCase);
        if (i < 0) return null;
        var v = contentType[(i + 8)..].Trim().Trim('"', '\'', ' ');
        var semi = v.IndexOf(';'); if (semi >= 0) v = v[..semi];
        return v.Trim();
    }

    private static string DecodeStrict(byte[] bytes)
    {
        try { return StrictUtf8.GetString(bytes); } catch (DecoderFallbackException) { }
        return TryDecode(bytes, "gb18030") ?? TryDecode(bytes, "big5") ?? Encoding.Latin1.GetString(bytes);
    }

    private static string? TryDecode(byte[] bytes, string charset)
    {
        try
        {
            var enc = Encoding.GetEncoding(charset.Trim().ToLowerInvariant(), EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            return enc.GetString(bytes);
        }
        catch (Exception) { return null; }
    }
}

/// <summary>
/// 搜索引擎适配层：多 provider + 降级链 + 多 Key 故障转移 + 统一结果格式。
/// </summary>
public static class SearchEngine
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
        ConnectTimeout = TimeSpan.FromSeconds(10),
    })
    { Timeout = TimeSpan.FromSeconds(30) };

    private const string BrowserUa = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36";

    // ===== Key 轮换 =====
    private static readonly Dictionary<string, int> KeyUsage = new(StringComparer.Ordinal);
    private static readonly object KeyLock = new();

    private static string KeyId(string key) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16];

    private static List<string> KeysInOrder(SearchSettings s)
    {
        var keys = s.ApiKeys.Where(k => !string.IsNullOrWhiteSpace(k)).ToList();
        if (keys.Count == 0) return keys;
        lock (KeyLock)
        {
            var limit = Math.Max(1, s.KeyCycleLimit);
            // 找一把未超限的；都超了就从使用最少的开始
            var ordered = keys.OrderBy(k => KeyUsage.GetValueOrDefault(KeyId(k))).ToList();
            return ordered;
        }
    }

    private static void RecordKeyUse(SearchSettings s, string key)
    {
        lock (KeyLock) { var id = KeyId(key); KeyUsage[id] = KeyUsage.GetValueOrDefault(id) + 1; }
    }

    // ===== 对外入口 =====

    /// <summary>执行一次搜索：按降级链逐个 provider 尝试；provider 内多 Key 故障转移。</summary>
    public static async Task<(IReadOnlyList<SearchHit> hits, string? answer, string provider)> SearchAsync(SearchSettings s, string query, CancellationToken ct)
    {
        var providers = s.Providers;
        if (providers.Count == 0 || (providers.Count == 1 && providers[0] == "none"))
            throw new SearchProviderException("尚未配置搜索服务。请在管理端「系统 → 搜索服务」配置 Tavily / SerpAPI / SearXNG；未配置时也可使用内置的免费检索通道（provider=free）。");

        var errors = new List<string>();
        foreach (var p in providers)
        {
            if (p == "none") continue;
            try
            {
                var (hits, answer) = await RunProviderAsync(s, p, query, ct);
                return (hits, answer, p);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 用户主动取消：不能当成「这个 provider 失败」继续跑完整条降级链，
                // 否则最后会谎报「所有搜索通道都失败」。
                throw new OperationCanceledException("搜索已被用户取消", ct);
            }
            catch (SearchProviderException e)
            {
                errors.Add($"{p}：{e.Message}");
            }
            catch (Exception e)
            {
                errors.Add($"{p}：{Describe(e)}");
            }
        }
        throw new SearchProviderException("所有搜索通道都失败了 —— " + string.Join("；", errors));
    }

    private static async Task<(IReadOnlyList<SearchHit> hits, string? answer)> RunProviderAsync(SearchSettings s, string provider, string query, CancellationToken ct) => provider switch
    {
        "free" => await RunFreeAsync(query, s, ct),
        "tavily" => await RunTavilyAsync(s, query, ct),
        "serpapi" => await RunSerpApiAsync(s, query, ct),
        "searxng" => await RunSearxngAsync(s, query, ct),
        _ => throw new SearchProviderException("未知搜索服务：" + provider),
    };

    // ===== Tavily =====

    private static async Task<(IReadOnlyList<SearchHit>, string?)> RunTavilyAsync(SearchSettings s, string query, CancellationToken ct)
    {
        var keys = KeysInOrder(s);
        if (keys.Count == 0) throw new SearchProviderException("未配置 Tavily API Key");
        var baseUrl = BaseUrlOf(s, "https://api.tavily.com");
        var errors = new List<string>();
        foreach (var key in keys)
        {
            try
            {
                var body = new JsonObject
                {
                    ["query"] = query,
                    ["search_depth"] = s.SearchDepth is "advanced" ? "advanced" : "basic",
                    ["max_results"] = Math.Clamp(s.MaxResults, 1, 20),
                    ["include_answer"] = s.IncludeAnswer,
                    ["include_raw_content"] = s.IncludeRawContent,
                };
                using var req = new HttpRequestMessage(HttpMethod.Post, baseUrl.TrimEnd('/') + "/search")
                {
                    Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
                };
                req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key);
                using var resp = await Http.SendAsync(req, ct);
                var raw = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                {
                    var msg = StatusMessage(resp.StatusCode, raw);
                    var retryable = (int)resp.StatusCode is 401 or 403 or 429;
                    throw new SearchProviderException(msg, retryable, (int)resp.StatusCode);
                }
                RecordKeyUse(s, key);
                var j = JsonNode.Parse(raw);
                var hits = new List<SearchHit>();
                foreach (var x in (j?["results"] as JsonArray) ?? new())
                    hits.Add(new SearchHit(
                        x?["title"]?.ToString() ?? "",
                        x?["url"]?.ToString() ?? "",
                        x?["content"]?.ToString() ?? "",
                        x?["raw_content"]?.ToString()));
                var answer = j?["answer"]?.ToString();
                return (hits, s.IncludeAnswer && !string.IsNullOrWhiteSpace(answer) ? answer : null);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 用户取消不是供应商失败：直接向上抛，别把降级链跑完。
                throw new OperationCanceledException("搜索已被用户取消", ct);
            }
            catch (SearchProviderException e) when (e.Retryable)
            {
                errors.Add($"Key {Mask(key)}：{e.Message}");
            }
            catch (SearchProviderException) { throw; }
            catch (Exception e) { throw new SearchProviderException(Redact(Describe(e), key), false); }
        }
        throw new SearchProviderException("Tavily 全部密钥失败 —— " + string.Join("；", errors));
    }

    // ===== SerpAPI =====

    private static async Task<(IReadOnlyList<SearchHit>, string?)> RunSerpApiAsync(SearchSettings s, string query, CancellationToken ct)
    {
        var keys = KeysInOrder(s);
        if (keys.Count == 0) throw new SearchProviderException("未配置 SerpAPI 密钥");
        var errors = new List<string>();
        foreach (var key in keys)
        {
            try
            {
                var raw = await SerpApiSearchAsync(s, query, key, ct);
                RecordKeyUse(s, key);
                var j = JsonNode.Parse(raw);
                var hits = new List<SearchHit>();
                foreach (var x in (j?["organic_results"] as JsonArray) ?? new())
                    hits.Add(new SearchHit(x?["title"]?.ToString() ?? "", x?["link"]?.ToString() ?? "", x?["snippet"]?.ToString() ?? ""));
                return (hits, null);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException("搜索已被用户取消", ct);
            }
            catch (SearchProviderException e) when (e.Retryable) { errors.Add($"Key {Mask(key)}：{e.Message}"); }
            catch (SearchProviderException) { throw; }
            catch (Exception e) { throw new SearchProviderException(Redact(Describe(e), key), false); }
        }
        throw new SearchProviderException("SerpAPI 全部密钥失败 —— " + string.Join("；", errors));
    }

    /// <summary>
    /// 调 SerpAPI。密钥优先放在请求头（X-API-Key）：带 key 的 URL 会出现在代理/CDN/WAF/访问日志里，
    /// 等于把密钥写进了日志。若服务端不认这个头（返回 401/403），再退回 query 参数以保证功能可用；
    /// 无论走哪条路径，返回的文案里都不允许出现带 key 的完整 URL。
    /// </summary>
    private static async Task<string> SerpApiSearchAsync(SearchSettings s, string query, string key, CancellationToken ct)
    {
        var basePath = "https://serpapi.com/search.json?engine=google&num=" + Math.Clamp(s.MaxResults, 1, 20)
            + "&q=" + Uri.EscapeDataString(query);
        using (var req = new HttpRequestMessage(HttpMethod.Get, basePath))
        {
            req.Headers.TryAddWithoutValidation("X-API-Key", key);
            using var resp = await Http.SendAsync(req, ct);
            var raw = await resp.Content.ReadAsStringAsync(ct);
            if (resp.IsSuccessStatusCode) return raw;
            if ((int)resp.StatusCode is 401 or 403)
            {
                // 回退：部分部署只认 api_key query 参数。
                using var req2 = new HttpRequestMessage(HttpMethod.Get, basePath + "&api_key=" + Uri.EscapeDataString(key));
                using var resp2 = await Http.SendAsync(req2, ct);
                var raw2 = await resp2.Content.ReadAsStringAsync(ct);
                if (resp2.IsSuccessStatusCode) return raw2;
                throw new SearchProviderException(StatusMessage(resp2.StatusCode, raw2), (int)resp2.StatusCode is 401 or 403 or 429, (int)resp2.StatusCode);
            }
            throw new SearchProviderException(StatusMessage(resp.StatusCode, raw), (int)resp.StatusCode is 401 or 403 or 429, (int)resp.StatusCode);
        }
    }

    // ===== SearXNG =====

    private static async Task<(IReadOnlyList<SearchHit>, string?)> RunSearxngAsync(SearchSettings s, string query, CancellationToken ct)
    {
        var baseUrl = BaseUrlOf(s, "");
        if (baseUrl.Length == 0) throw new SearchProviderException("SearXNG 需要配置 baseUrl");
        var keys = KeysInOrder(s);
        var url = baseUrl.TrimEnd('/') + "/search?format=json&q=" + Uri.EscapeDataString(query);
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Accept", "application/json");
        if (keys.Count > 0) req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + keys[0]);
        using var resp = await Http.SendAsync(req, ct);
        var raw = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw new SearchProviderException(StatusMessage(resp.StatusCode, raw), (int)resp.StatusCode is 401 or 403 or 429, (int)resp.StatusCode);
        var j = JsonNode.Parse(raw);
        var hits = new List<SearchHit>();
        foreach (var x in (j?["results"] as JsonArray) ?? new())
            hits.Add(new SearchHit(x?["title"]?.ToString() ?? "", x?["url"]?.ToString() ?? "", x?["content"]?.ToString() ?? ""));
        return (hits.Take(Math.Clamp(s.MaxResults, 1, 20)).ToList(), null);
    }

    // ===== 免费通道（Bing 网页抓取）=====

    private static readonly Regex BingItem = new("""<li class="b_algo"[\s\S]*?</li>""", RegexOptions.IgnoreCase);
    private static readonly Regex BingLink = new("""<h2>\s*<a[^>]*href="([^"]+)"[^>]*>([\s\S]*?)</a>""", RegexOptions.IgnoreCase);
    private static readonly Regex BingSnippet = new("""<p[^>]*>([\s\S]*?)</p>""", RegexOptions.IgnoreCase);
    private static readonly Regex TagStrip = new("<[^>]+>", RegexOptions.Compiled);

    /// <summary>跟随重定向的 GET（逐跳过 SSRF 校验）。搜索引擎常会 302 到地区站点。</summary>
    private static async Task<(byte[] body, string? contentType)> GetBytesAsync(Uri uri, CancellationToken ct, int maxHops = 5)
    {
        for (var hop = 0; hop < maxHops; hop++)
        {
            var bad = await SsrfGuard.CheckAsync(uri, ct);
            if (bad != null) throw new SearchProviderException(bad);
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.TryAddWithoutValidation("User-Agent", BrowserUa);
            req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)resp.StatusCode is >= 300 and < 400 && resp.Headers.Location != null) { uri = new Uri(uri, resp.Headers.Location); continue; }
            if (!resp.IsSuccessStatusCode) throw new SearchProviderException(StatusMessage(resp.StatusCode, ""), (int)resp.StatusCode is 429, (int)resp.StatusCode);
            return (await resp.Content.ReadAsByteArrayAsync(ct), resp.Content.Headers.ContentType?.ToString());
        }
        throw new SearchProviderException("重定向次数过多");
    }

    private static async Task<(IReadOnlyList<SearchHit>, string?)> RunFreeAsync(string query, SearchSettings s, CancellationToken ct)
    {
        var url = "https://www.bing.com/search?q=" + Uri.EscapeDataString(query) + "&setlang=zh-CN&count=" + Math.Clamp(s.MaxResults, 1, 20);
        var (bytes, contentType) = await GetBytesAsync(new Uri(url), ct);
        var html = TextDecoder.Decode(bytes, contentType);
        var hits = ParseBing(html, Math.Clamp(s.MaxResults, 1, 20));
        return (hits, null);
    }

    /// <summary>解析 Bing 结果页：优先按 b_algo 分块，退化到全页 h2&gt;a 配对。</summary>
    public static List<SearchHit> ParseBing(string html, int max)
    {
        var hits = new List<SearchHit>();
        void Add(string url, string title, string snippet)
        {
            if (hits.Count >= max) return;
            if (string.IsNullOrWhiteSpace(url) || !url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return;
            title = Clean(title); snippet = Clean(snippet);
            if (title.Length == 0) title = url;
            if (hits.Any(h => string.Equals(h.Url, url, StringComparison.OrdinalIgnoreCase))) return;
            hits.Add(new SearchHit(title, url, snippet));
        }

        foreach (Match block in BingItem.Matches(html))
        {
            var m = BingLink.Match(block.Value);
            if (!m.Success) continue;
            var sn = BingSnippet.Match(block.Value);
            Add(m.Groups[1].Value, m.Groups[2].Value, sn.Success ? sn.Groups[1].Value : "");
        }
        if (hits.Count == 0)
        {
            foreach (Match m in BingLink.Matches(html))
            {
                var tail = html.Length > m.Index + m.Length ? html.Substring(m.Index + m.Length, Math.Min(600, html.Length - m.Index - m.Length)) : "";
                var sn = BingSnippet.Match(tail);
                Add(m.Groups[1].Value, m.Groups[2].Value, sn.Success ? sn.Groups[1].Value : "");
            }
        }
        return hits;
    }

    private static string Clean(string s)
    {
        s = TagStrip.Replace(s, " ");
        s = WebUtility.HtmlDecode(s);
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s;
    }

    // ===== 结果格式 =====

    /// <summary>统一格式：编号 + 标题 + 域名 + 完整 URL + 摘要（≤180 字符），支撑 [N] 式引用。</summary>
    public static string Format(IReadOnlyList<SearchHit> hits, string? answer)
    {
        var sb = new StringBuilder();
        var n = 0;
        foreach (var h in hits)
        {
            n++;
            var domain = DomainOf(h.Url);
            sb.AppendLine($"{n}. **{h.Title}** · `{domain}`");
            sb.AppendLine($"   URL: {h.Url}");
            var sn = h.Snippet.Length > 180 ? h.Snippet[..177] + "…" : h.Snippet;
            if (sn.Length > 0) sb.AppendLine($"   {sn}");
        }
        if (n == 0) sb.AppendLine("（没有搜索结果）");
        if (!string.IsNullOrWhiteSpace(answer))
            sb.Append($"\n【AI 摘要（仅供参考，勿直接引用）】{answer}");
        return sb.ToString();
    }

    public static string DomainOf(string url)
    {
        try { var h = new Uri(url).Host; return h.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? h[4..] : h; }
        catch { return url; }
    }

    // ===== 辅助 =====

    /// <summary>自定义 baseUrl 必须是 https 或本机 loopback，否则拒绝明文外发密钥。</summary>
    public static string? ValidateBaseUrl(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var u)) return "搜索服务地址无效";
        if (u.Scheme == "https") return null;
        if (u.Scheme == "http" && (u.IsLoopback || u.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))) return null;
        return "搜索服务地址必须是 https（或本机 loopback），已拒绝明文 http 外发密钥。";
    }

    private static string BaseUrlOf(SearchSettings s, string fallback)
    {
        var raw = (s.BaseUrl ?? "").Trim();
        if (raw.Length == 0) return fallback;
        var bad = ValidateBaseUrl(raw);
        if (bad != null) throw new SearchProviderException(bad);
        return raw;
    }

    /// <summary>
    /// 会话/错误文案里的密钥掩码：只给「****」加一个不可逆指纹，绝不出现任何真实字符。
    /// 指纹用于区分「是哪一把 key 出的问题」，但不能被还原成密钥。
    /// 注意：管理端展示用的掩码是 SecretProtector.Mask（另一处调用），保持原样未改动。
    /// </summary>
    private static string Mask(string key)
    {
        if (string.IsNullOrEmpty(key)) return "****";
        var fp = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..6].ToLowerInvariant();
        return "****(" + fp + ")";
    }

    /// <summary>把消息里出现的密钥（明文或 URL 编码形式）替换掉：异常消息可能带上完整 URL。</summary>
    private static string Redact(string msg, string key)
    {
        if (string.IsNullOrEmpty(msg) || string.IsNullOrEmpty(key)) return msg;
        var s = msg.Replace(key, "****");
        var enc = Uri.EscapeDataString(key);
        if (enc != key) s = s.Replace(enc, "****");
        return s;
    }

    /// <summary>
    /// 供应商错误分类文案。注意：响应正文（body）一律不回传——它会进入对话记录与前端，
    /// 可能包含账号信息、内部提示甚至密钥；这里只给「HTTP {状态码}」这类分类结论。
    /// </summary>
    public static string StatusMessage(System.Net.HttpStatusCode code, string body)
    {
        var status = (int)code;
        return code switch
        {
            System.Net.HttpStatusCode.Unauthorized => "API Key 无效或已过期（401）",
            System.Net.HttpStatusCode.Forbidden => "访问被拒绝（403）",
            System.Net.HttpStatusCode.TooManyRequests => "触发限流（429），请稍后重试或换一把 Key",
            _ => $"HTTP {status}",
        };
    }

    /// <summary>
    /// 把底层异常翻译成有诊断价值的文案（不要再输出「The operation was canceled.」）。
    /// </summary>
    /// <param name="e">原始异常。</param>
    /// <param name="userCanceled">true 表示是调用方（用户点「停止」）主动取消，而不是客户端 30 秒超时。</param>
    public static string Describe(Exception e, bool userCanceled = false)
    {
        // 用户取消与「客户端超时」是完全不同的语义，必须区分开，不能谎报原因。
        if (userCanceled) return "已取消（用户中止）";
        switch (e)
        {
            case TaskCanceledException:
                return "请求超时（30 秒内未响应）";
            case OperationCanceledException:
                return "已取消";
            case HttpRequestException hre when hre.InnerException is SocketException se:
                return se.SocketErrorCode switch
                {
                    SocketError.HostNotFound or SocketError.NoData => "域名无法解析（DNS 失败）",
                    SocketError.TimedOut => "连接超时",
                    SocketError.ConnectionRefused => "连接被拒绝",
                    SocketError.TryAgain => "域名暂时不可解析（DNS 失败）",
                    _ => "网络错误：" + se.SocketErrorCode,
                };
            case HttpRequestException hre2:
                return "网络请求失败：" + hre2.Message;
            case System.Text.Json.JsonException:
                return "服务返回的内容不是合法 JSON";
            default:
                return e.Message;
        }
    }
}
