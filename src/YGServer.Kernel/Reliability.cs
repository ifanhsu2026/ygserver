using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace YGServer.Kernel;

/// <summary>工具调用死循环检测（源自 SubAgentGuards.ToolCallLoopDetector）：连续重复 或 窗口内往返重复。</summary>
public sealed class ToolCallLoopDetector
{
    public int Threshold { get; }
    private string? _lastKey;
    private readonly List<string> _recent = new();
    public int RepeatCount { get; private set; }
    public ToolCallLoopDetector(int threshold) => Threshold = threshold;
    public bool IsActive => Threshold > 0;
    public int WindowSize => Math.Max(0, Threshold * 3);
    public static string Key(string name, string args) => name + "\u001F" + args;

    public void Record(string name, string args)
    {
        var key = Key(name, args);
        RepeatCount = key == _lastKey ? RepeatCount + 1 : 1;
        _lastKey = key;
        _recent.Add(key);
        while (_recent.Count > WindowSize) _recent.RemoveAt(0);
    }

    public int WindowCount => _lastKey is null ? 0 : _recent.Count(k => k == _lastKey);
    public bool ShouldBreak => IsActive && (RepeatCount >= Threshold || WindowCount > Threshold);
    public int ReportedCount => Math.Max(RepeatCount, WindowCount);
}

/// <summary>语义级死循环判定结果。软中断：注入收尾指令，不直接判失败。</summary>
public sealed record LoopVerdict(string Reason, string Instruction);

/// <summary>
/// 语义级工具调用死循环检测（补 ToolCallLoopDetector「精确参数匹配」的盲区）。
/// 精确匹配器把「同工具不同参数」视为全新调用，于是「同一份资料换 offset 盲翻页」完全漏检。
/// 本检测器按「资源」维度聚合调用，识别四类语义死循环：
///   A 盲翻页   —— 同一资源换 ≥4 组不同分页参数
///   B 重复证据 —— 同一资源重复读 ≥6 次，且重复量 ≥ 新鲜资源数
///   C 换词重搜 —— 检索词与历史查询 Jaccard ≥ 0.6 累计 ≥2 次
///   D 换词刷屏 —— 同一范围内不同检索词 ≥20 个且总调用 ≥24 次仍未定位
/// </summary>
public sealed class SemanticLoopDetector
{
    /// <summary>
    /// 分页盲翻页的判定阈值（不同分页桶数）。
    /// 从 4 提到 6：单次读取上限是 16000 字符，读一个 60KB 的长文档天然要分 4 页，
    /// 桶数刚好撞上旧阈值 4 → 正常的分页读取被当成空转，文档后半段直接被丢掉。
    /// </summary>
    public const int DistinctParamThreshold = 6;
    /// <summary>
    /// 分页桶大小：必须与单次读取上限（16000 字符）对齐，
    /// 否则「一次读满一桶」会被拆成多个桶，把正常分页误判成盲翻页。
    /// </summary>
    public const int PageBucketChars = 16_000;
    public const int RepeatReadThreshold = 6;
    public const int RepeatReadMinTotal = 12;
    public const double NearDuplicateThreshold = 0.6;
    /// <summary>近重复检索累计次数阈值：3 次（2 次太松——同一主题换两种问法是正常研究）。</summary>
    public const int NearDuplicateTimes = 3;
    /// <summary>
    /// 换词刷屏判定：同一范围内不同检索词 ≥20 个，且总工具调用 ≥24 次才算空转。
    /// </summary>
    /// <remarks>
    /// 阈值从 5 提到 10 之后，实测仍会误伤：一次正经的行业专题研究（按 N-03 的分析框架铺开）
    /// 天然要做 10~12 个不同角度的检索，正好撞上 10 的门槛，模型在资料没查完时就被强制收尾。
    /// 真正该抓的是「同一个意思换十种说法」——那是近重复规则（C）的活；
    /// 这里的换词刷屏只作为极端兜底：20 个不同检索词 + 24 次总调用，且检索流量闸门（单任务 32 次上限）本身也会兜底。
    /// </remarks>
    public const int DistinctQueryThreshold = 20;
    public const int DistinctQueryMinCalls = 24;

    private sealed class Entry
    {
        public string Resource = "";
        public readonly HashSet<string> Params = new(StringComparer.Ordinal);
        public int Calls;
        public int Fresh;                       // 首次访问该资源时置 1
        public int NearDupCount;                // 与历史查询近重复的累计次数
        public readonly List<string> QueryTexts = new();
        public readonly List<HashSet<string>> QueryTokens = new();
        public readonly HashSet<string> DistinctQueries = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>已读过的区间：用于判断「这一页有没有新内容」。</summary>
        public readonly List<(int Off, int Len)> Ranges = new();
        /// <summary>确实带来新内容的页桶（读同一页不再计数）。</summary>
        public readonly HashSet<int> FreshPages = new();
    }

    private readonly Dictionary<string, Entry> _byResource = new(StringComparer.Ordinal);
    private int _totalCalls;

    public int TotalCalls => _totalCalls;

    private static bool IsPagedReader(string tool) => tool is "read_material" or "read_file" or "read_tool_output";
    private static bool IsSearcher(string tool) => tool is "search_materials" or "web_search";

    private static string? Str(JsonObject a, string k) => a[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>资源键：同一目标视为同一资源。返回空表示该调用不参与语义判定。</summary>
    public static string ResourceOf(string tool, JsonObject? args)
    {
        if (args == null) return "";
        var id = tool switch
        {
            "read_material" => Str(args, "material_id"),
            "read_file" => Str(args, "path"),
            "read_tool_output" => Str(args, "ref"),
            "read_standard" => Str(args, "standard_id"),
            "read_skill" => Str(args, "name"),
            _ => null,
        };
        if (string.IsNullOrEmpty(id) && IsSearcher(tool)) id = Str(args, "project_id") ?? "task";
        return string.IsNullOrEmpty(id) ? "" : tool + "|" + id;
    }

    /// <summary>参数归一：分页类只保留分页桶位，检索类统一为 query，其余按键排序全量归一。</summary>
    private static string ParamsOf(string tool, JsonObject args)
    {
        if (IsPagedReader(tool))
        {
            var off = args["offset"] is JsonValue ov && ov.TryGetValue<int>(out var o) ? o : 0;
            var lim = args["limit"] is JsonValue lv && lv.TryGetValue<int>(out var l) ? l : 0;
            var hasQuery = args.ContainsKey("query") && !string.IsNullOrEmpty(Str(args, "query"));
            // 桶大小与单次读取上限对齐（16000）：桶比读取上限小会把一次读满拆成多桶 → 误判盲翻页
            return $"page:{Math.Max(0, off) / PageBucketChars}:{LimBucket(lim)}:{(hasQuery ? 1 : 0)}";
        }
        if (IsSearcher(tool)) return "query";
        var parts = args.Select(kv => kv.Key + "=" + (kv.Value?.ToJsonString() ?? "")).OrderBy(x => x, StringComparer.Ordinal);
        return string.Join("&", parts);
    }

    /// <summary>读取长度归一成分档（不同长度不视为同一页，但也不会把分档数放大成噪声）。</summary>
    private static int LimBucket(int lim) => lim <= 0 ? 0 : Math.Min(4, lim / 4000);

    /// <summary>这次读取的区间是否已经被读过（读过就没有新内容，不该算作「翻到了新地方」）。</summary>
    private static bool AlreadyRead(List<(int Off, int Len)> ranges, int off, int len)
    {
        if (len <= 0) len = PageBucketChars;
        var end = off + len;
        foreach (var (o, l) in ranges) if (o <= off && o + Math.Max(l, 1) >= end) return true;
        return false;
    }

    /// <summary>记录一次工具调用；命中语义死循环时返回收尾指令，否则返回 null。</summary>
    public LoopVerdict? Record(string toolName, string argsJson)
    {
        JsonObject? args = null;
        try { args = string.IsNullOrWhiteSpace(argsJson) ? new JsonObject() : JsonNode.Parse(argsJson) as JsonObject; } catch (System.Text.Json.JsonException) { }
        var resource = ResourceOf(toolName, args);
        if (resource.Length == 0) return null;

        _totalCalls++;
        if (!_byResource.TryGetValue(resource, out var e))
        {
            e = new Entry { Resource = resource, Fresh = 1 };
            _byResource[resource] = e;
        }
        e.Calls++;
        e.Params.Add(ParamsOf(toolName, args!));

        // A 盲翻页：同一资源换 ≥N 组分页参数，**且这些页确实带来了新内容**
        // （重读同一页不算空转；否则正常读一份长文档会被误杀，丢掉后半段）
        if (IsPagedReader(toolName))
        {
            var off = args!["offset"] is JsonValue ov && ov.TryGetValue<int>(out var o0) ? o0 : 0;
            var lim = args["limit"] is JsonValue lv && lv.TryGetValue<int>(out var l0) ? l0 : 0;
            if (!AlreadyRead(e.Ranges, off, lim))
            {
                e.Ranges.Add((off, lim > 0 ? lim : PageBucketChars));
                e.FreshPages.Add(Math.Max(0, off) / PageBucketChars);
            }
            if (e.FreshPages.Count >= DistinctParamThreshold)
                return new("blind_paging",
                    "你已在同一个目标上更换位置反复翻找，没有新信息了。停止继续翻页：改用带 query 的读取方式直接定位命中处，或基于已读内容写出结论并列出未覆盖的问题。");
        }

        // B 重复证据读：重复量 ≥ 新鲜资源数，且总量达到门槛
        // 注意：**检索类不参与本规则**——同一任务里的多次检索共用一个资源键（"工具|任务"），
        // 行业研究这类任务本来就要多轮检索，按「同一资源重复读」判会把正常检索当成空转。
        // 检索的空转由 C（近重复）与 D（换词刷屏）负责。
        if (!IsSearcher(toolName) && e.Calls >= RepeatReadThreshold && e.Calls >= e.Fresh && e.Calls + e.Fresh >= RepeatReadMinTotal)
            return new("repeated_evidence",
                "你在同一目标上重复读取的次数明显多于新目标，没有新信息了。停止重复读取，基于已获得的内容直接给出结论。");

        if (IsSearcher(toolName))
        {
            var q = Str(args!, "query") ?? "";
            if (q.Length > 0)
            {
                e.DistinctQueries.Add(q);
                e.QueryTexts.Add(q);
                var toks = SearchTrafficGuard.Tokens(q);
                e.QueryTokens.Add(toks);

                // C 换词重搜：与任意历史查询近重复，累计达阈值即判定为空转
                var near = 0;
                for (var i = 0; i < e.QueryTokens.Count - 1; i++)
                    if (SearchTrafficGuard.Jaccard(toks, e.QueryTokens[i]) >= NearDuplicateThreshold) near++;
                if (near > 0) e.NearDupCount++;
                if (e.NearDupCount >= NearDuplicateTimes)
                    return new("near_duplicate_query",
                        "你的检索词与此前高度重复，结果不会有新信息。停止换词重搜：换一个完全不同的检索角度，或直接基于已有材料作答。");

                // D 换词刷屏：必须是「查得很多且转了非常多词」才算空转
                if (e.DistinctQueries.Count >= DistinctQueryThreshold && _totalCalls >= DistinctQueryMinCalls)
                    return new("query_spam",
                        "你在同一范围内已连续换了很多检索词仍未定位到目标。停止检索：说明已确认的内容与未能核实的部分，并给出结论。");
            }
        }

        return null;
    }
}

public enum BreakerStep { None, DisableThinking, Fallback, GiveUp }
/// <summary>确定性断流熔断（源自 TransportCircuitBreaker，v2.4.18）。</summary>
public sealed class TransportCircuitBreaker
{
    public const int Threshold = 2;
    public const int MinimumElapsedMs = 5_000;
    public const double ElapsedTolerance = 0.3;

    private (string digest, string code, int elapsedMs)? _last;
    private int _repeats;
    public bool ThinkingDisabled { get; private set; }
    public bool FallbackUsed { get; private set; }

    public static string Digest(string body)
    {
        if (string.IsNullOrEmpty(body)) return "";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body))).Substring(0, 16).ToLowerInvariant();
    }

    /// <summary>只为「HTTP 已成功、流中途断开、耗时≥5秒」的失败计数；返回 true 表示判定为确定性断流。</summary>
    public bool RecordFailure(ModelException ex)
    {
        if (ex.Class != ErrorClass.Disconnect || !ex.StreamStarted || string.IsNullOrEmpty(ex.BodyDigest)
            || ex.Elapsed.TotalMilliseconds < MinimumElapsedMs)
        { _last = null; _repeats = 0; return false; }
        var sig = (ex.BodyDigest, ex.Class.ToString(), (int)ex.Elapsed.TotalMilliseconds);
        if (_last is { } l && l.digest == sig.BodyDigest && l.code == sig.Item2 &&
            Math.Abs(l.elapsedMs - sig.Item3) <= Math.Max(l.elapsedMs, sig.Item3) * ElapsedTolerance) _repeats++;
        else _repeats = 1;
        _last = sig;
        return _repeats >= Threshold;
    }

    public void RecordSuccess() { _last = null; _repeats = 0; }

    public BreakerStep NextStep(bool thinkingAlreadyOff, bool hasFallback)
    {
        _last = null; _repeats = 0;
        if (!ThinkingDisabled && !thinkingAlreadyOff) { ThinkingDisabled = true; return BreakerStep.DisableThinking; }
        if (!FallbackUsed && hasFallback) { FallbackUsed = true; return BreakerStep.Fallback; }
        return BreakerStep.GiveUp;
    }
}

public static class TokenEstimator
{
    /// <summary>粗估：CJK 字符按 1 token，其余按 4 字符 1 token。仅用于预算。</summary>
    public static int Estimate(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        int cjk = 0, other = 0;
        foreach (var ch in text) { if (ch >= 0x2E80) cjk++; else other++; }
        return cjk + (other + 3) / 4;
    }

    public static int Estimate(ChatMessage m)
    {
        var n = 4 + Estimate(m.Content);
        if (m.ToolCalls != null) foreach (var c in m.ToolCalls) n += Estimate(c.Name) + Estimate(c.Arguments) + 4;
        if (m.Attachments != null) foreach (var a in m.Attachments) n += Estimate(a.ExtractedText);
        return n;
    }

    public static int Estimate(IEnumerable<ChatMessage> ms) => ms.Sum(Estimate);
}

public enum GateKind { Allow, NearDuplicate, Converged, Cap, TreeCap, ActionBudget }

public sealed record GateVerdict(GateKind Kind, string? Message = null)
{
    public bool Allowed => Kind == GateKind.Allow;
    public bool Hard => Kind is GateKind.Converged or GateKind.Cap or GateKind.TreeCap or GateKind.ActionBudget;
}

/// <summary>
/// 检索流量闸门（源自 SearchTrafficGuard v2.4.15/2.4.17/2.6.6）：近重复、证据收敛、单任务/任务树上限、
/// 里程碑提示、强制收尾、网页复用。作用域 = 任务 key；任务树另计总量。
/// </summary>
public sealed class SearchTrafficGuard
{
    public const double NearDuplicateThreshold = 0.6;
    public const int ConvergenceWindow = 5;
    public const double ConvergenceRatio = 0.55;
    public const int PerRunSearchCap = 32;
    public const int PerTreeSearchCap = 96;
    public const int ConcludeAfterHardBlocks = 2;
    public static readonly int[] Milestones = { 12, 24 };

    private sealed class State
    {
        public List<HashSet<string>> Queries = new();
        public List<string> QueryTexts = new();
        public HashSet<string> SeenUrls = new();
        public List<double> RecentRatios = new();
        public int HardBlocks, Actions, Searches, Fetches, LocalReads;
        public HashSet<int> Fired = new();
        public Dictionary<string, string> Pages = new();
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, State> _runs = new();
    private readonly Dictionary<string, int> _tree = new();
    private readonly int _researchBudget;
    public bool Enforced { get; }

    public SearchTrafficGuard(int researchBudget = 32, bool enforced = true) { _researchBudget = researchBudget; Enforced = enforced; }

    private State Get(string scope) { if (!_runs.TryGetValue(scope, out var s)) _runs[scope] = s = new State(); return s; }

    public GateVerdict Gate(string query, string scope, string tree)
    {
        lock (_gate)
        {
            var s = Get(scope);
            GateVerdict Hard(GateKind k, string m) { s.HardBlocks++; return new(k, m); }
            if (_researchBudget > 0 && s.Actions >= _researchBudget)
                return Hard(GateKind.ActionBudget, $"【检索预算已用完】本任务已执行 {s.Actions} 次检索动作（预算 {_researchBudget}）。停止检索，基于已有材料写出结论，并列出未能核实的事项。");
            if (s.Searches >= PerRunSearchCap)
                return Hard(GateKind.Cap, $"【检索次数上限】本任务已搜索 {s.Searches} 次，达到上限。请基于已有材料写结论，并列出未核实项。");
            if (_tree.GetValueOrDefault(tree) >= PerTreeSearchCap)
                return Hard(GateKind.TreeCap, $"【任务树检索上限】整个任务树已检索 {PerTreeSearchCap} 次，请停止检索并收敛结论。");
            if (s.RecentRatios.Count >= ConvergenceWindow &&
                s.RecentRatios.TakeLast(ConvergenceWindow).Average() >= ConvergenceRatio)
                return Hard(GateKind.Converged, "【检索已收敛】最近多次搜索返回的链接大多已见过，检索面已覆盖。不要再换措辞重搜，直接基于已有材料写出结论。");
            var tokens = Tokens(query);
            var idx = MostSimilar(tokens, s.Queries);
            if (idx is int i)
            {
                var j = Jaccard(tokens, s.Queries[i]);
                return new(GateKind.NearDuplicate, $"【近重复检索】与此前查询「{s.QueryTexts[i]}」相似度 {j:F2}，结果大概率重复。请改变检索角度，或基于已有结果作答。");
            }
            s.Queries.Add(tokens); s.QueryTexts.Add(query);
            return new(GateKind.Allow);
        }
    }

    /// <summary>登记一次成功搜索的结果文本；计入配额。</summary>
    public void RecordSearch(string resultText, string scope, string tree)
    {
        lock (_gate)
        {
            var s = Get(scope);
            s.Searches++; s.Actions++;
            _tree[tree] = _tree.GetValueOrDefault(tree) + 1;
            var urls = ExtractUrls(resultText);
            if (urls.Count > 0)
            {
                var seen = urls.Count(u => s.SeenUrls.Contains(u));
                s.RecentRatios.Add((double)seen / urls.Count);
                foreach (var u in urls) s.SeenUrls.Add(u);
            }
        }
    }

    /// <summary>网页抓取计一次动作；命中里程碑返回提示文字。</summary>
    public string? NoteFetch(string scope, int units = 1)
    {
        lock (_gate)
        {
            var s = Get(scope);
            s.Actions += units; s.Fetches += units;
            return Milestone(s);
        }
    }

    /// <summary>
    /// 本地资料检索（search_materials / read_material）计入同一配额。
    /// 搜索与读取共用唯一消费入口，禁止「搜索被拦就改用读取」这类绕配额行为（源自 YaoGuang H1 修复）。
    /// 检查与扣减在同一把锁内原子完成。
    /// </summary>
    public GateVerdict NoteLocalRetrieval(string scope, string tree)
    {
        lock (_gate)
        {
            var s = Get(scope);
            if (_researchBudget > 0 && s.Actions >= _researchBudget)
            {
                s.HardBlocks++;
                return new(GateKind.ActionBudget,
                    $"【检索预算已用完】本任务已执行 {s.Actions} 次检索动作（预算 {_researchBudget}，其中本地资料读取 {s.LocalReads} 次）。停止检索，基于已有材料写出结论，并列出未能核实的事项。");
            }
            if (_tree.GetValueOrDefault(tree) >= PerTreeSearchCap)
            {
                s.HardBlocks++;
                return new(GateKind.TreeCap, $"【任务树检索上限】整个任务树已检索 {PerTreeSearchCap} 次，请停止检索并收敛结论。");
            }
            s.Actions++; s.LocalReads++;
            _tree[tree] = _tree.GetValueOrDefault(tree) + 1;
            return new(GateKind.Allow);
        }
    }

    public string? MilestoneAfterSearch(string scope) { lock (_gate) return Milestone(Get(scope)); }

    private string? Milestone(State s)
    {
        foreach (var m in Milestones)
            if (s.Actions >= m && s.Fired.Add(m))
                return $"\n\n【检索里程碑 · 已 {s.Actions} 次】先列出「已确认」与「待核实（≤5 项）」，每个待核实项至多再查 1 次，然后进入写作。";
        return null;
    }

    public string? CachedPage(string url, string scope) { lock (_gate) return Get(scope).Pages.GetValueOrDefault(url); }
    public void RememberPage(string url, string text, string scope) { lock (_gate) { var p = Get(scope).Pages; if (p.Count < 48) p[url] = text; } }

    public bool ShouldConclude(string scope)
    {
        if (!Enforced) return false;
        lock (_gate) return Get(scope).HardBlocks >= ConcludeAfterHardBlocks;
    }

    public static HashSet<string> Tokens(string q)
    {
        var set = new HashSet<string>();
        var sb = new StringBuilder();
        void Flush() { if (sb.Length > 0) { set.Add(sb.ToString().ToLowerInvariant()); sb.Clear(); } }
        foreach (var ch in q)
        {
            // 全角标点（（）、，。等）在 Unicode 上也 >= 0x2E80，必须排除，否则会被当成内容词
            if (ch >= 0x2E80)
            {
                Flush();
                if (!char.IsPunctuation(ch) && !char.IsSymbol(ch) && !char.IsWhiteSpace(ch)) set.Add(ch.ToString());
            }
            else if (char.IsLetterOrDigit(ch)) sb.Append(ch);
            else Flush();
        }
        Flush();
        return set;
    }

    public static double Jaccard(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 || b.Count == 0) return 0;
        var inter = a.Count(b.Contains);
        return (double)inter / (a.Count + b.Count - inter);
    }

    private static int? MostSimilar(HashSet<string> t, List<HashSet<string>> priors)
    {
        int? best = null; double bj = 0;
        for (var i = 0; i < priors.Count; i++)
        {
            var j = Jaccard(t, priors[i]);
            if (j >= NearDuplicateThreshold && j > bj) { best = i; bj = j; }
        }
        return best;
    }

    public static List<string> ExtractUrls(string text)
    {
        var list = new List<string>();
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text, @"https?://[^\s)\]>""']+"))
            list.Add(NormalizeUrl(m.Value));
        return list.Distinct().ToList();
    }

    public static string NormalizeUrl(string raw)
    {
        var s = raw.TrimEnd('.', ',', ';', '/');
        var h = s.IndexOf('#'); if (h >= 0) s = s[..h];
        return s.ToLowerInvariant();
    }
}
