using System.Text;

namespace YGServer.Kernel;

/// <summary>
/// 文本命中定位：把检索词在原文中的位置算出来，附带上下文窗口与行号。
/// 目的是让检索结果「带坐标」，模型可以直接跳到命中处读取，而不是盲目翻页。
/// </summary>
public sealed record TextLocation(int Offset, int Line, string Term, string Context, int ContextStart, int ContextEnd);

/// <summary>
/// 命中定位算法：
/// 1) 短语优先 —— 连续 CJK 段与拉丁词按长度降序逐个精确匹配；
/// 2) 二元组补充 —— CJK 段拆成 2 字滑窗（「蜀道基金公司」→「蜀道/道基/基金/金公/公司…」），
///    让「蜀道基金公司属于几级公司」这类长问句也能命中「蜀道」「基金」「公司」；
/// 3) 单字兜底 —— 仍无命中时用单字聚簇投票，要求同窗口内出现 ≥2 个不同单字才算有效位置。
/// </summary>
public static class TextLocator
{
    public const int DefaultContext = 400;
    private const int MaxCandidates = 48;

    /// <summary>候选词：连续 CJK 段（≥2 字）、拉丁/数字词（≥2 字）、CJK 段的 2 字滑窗。</summary>
    public static IReadOnlyList<string> Candidates(string query)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string s) { if (s.Length >= 2 && seen.Add(s)) result.Add(s); }

        foreach (var seg in Segments(query))
        {
            Add(seg);
            if (seg.Length > 2)
                for (var i = 0; i + 2 <= seg.Length; i++) Add(seg.Substring(i, 2));
        }
        // 长词优先
        result.Sort((a, b) => b.Length.CompareTo(a.Length));
        return result.Count > MaxCandidates ? result.Take(MaxCandidates).ToList() : result;
    }

    /// <summary>把查询拆成「连续同族段」：CJK 段与拉丁/数字词。</summary>
    private static List<string> Segments(string query)
    {
        var result = new List<string>();
        var cjk = new StringBuilder();
        var word = new StringBuilder();
        void FlushCjk() { if (cjk.Length > 0) { result.Add(cjk.ToString()); cjk.Clear(); } }
        void FlushWord() { if (word.Length > 0) { result.Add(word.ToString()); word.Clear(); } }

        foreach (var ch in query)
        {
            if (ch >= 0x2E80) { FlushWord(); cjk.Append(ch); }
            else if (char.IsLetterOrDigit(ch)) { FlushCjk(); word.Append(ch); }
            else { FlushCjk(); FlushWord(); }
        }
        FlushCjk(); FlushWord();
        return result;
    }

    /// <summary>
    /// 在原文中定位命中位置，最多返回 max 个互不重叠的区域。
    /// 优先级：① 整句精确匹配 → ② 候选短语/二元组 → ③ 单字聚簇兜底。
    /// </summary>
    public static IReadOnlyList<TextLocation> Locate(string text, string query, int max = 3, int context = DefaultContext)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrWhiteSpace(query) || max <= 0) return Array.Empty<TextLocation>();
        context = Math.Clamp(context, 80, 4000);

        // ① 整句精确匹配：优先级最高。
        //    查询里的 CJK 会被数字/拉丁切开（「第150行」→ 第 / 150 / 行），
        //    只靠分段匹配时「15」「50」这类噪声词会先占满名额，把精确命中挤掉。
        var strong = new List<(int Off, string Term)>();
        var whole = query.Trim();
        if (whole.Length >= 2)
        {
            var wIdx = 0;
            while (strong.Count < max * 3)
            {
                var i = text.IndexOf(whole, wIdx, StringComparison.OrdinalIgnoreCase);
                if (i < 0) break;
                strong.Add((i, whole));
                wIdx = i + whole.Length;
            }
        }

        // ② 候选短语 / 二元组：按长度降序逐个扫描（仅在整句没命中时启用）
        var weak = new List<(int Off, string Term)>();
        if (strong.Count == 0)
        {
            foreach (var cand in Candidates(query))
            {
                if (weak.Count >= max * 3) break;
                var idx = 0;
                var per = 0;
                while (per < max && weak.Count < max * 3)
                {
                    var i = text.IndexOf(cand, idx, StringComparison.OrdinalIgnoreCase);
                    if (i < 0) break;
                    weak.Add((i, cand));
                    per++;
                    idx = i + cand.Length;
                }
            }
        }

        // ③ 单字兜底：无命中时用单字聚簇投票
        if (strong.Count == 0 && weak.Count == 0)
        {
            var singles = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var seg in Segments(query))
                foreach (var ch in seg)
                    if (ch >= 0x2E80 && seen.Add(ch.ToString())) singles.Add(ch.ToString());
            var positions = new List<(int Off, string Term)>();
            foreach (var s in singles)
            {
                var i = text.IndexOf(s, StringComparison.OrdinalIgnoreCase);
                if (i >= 0) positions.Add((i, s));
            }
            positions.Sort((a, b) => a.Off.CompareTo(b.Off));
            for (var i = 0; i < positions.Count && weak.Count < max; i++)
            {
                var cluster = new List<string>();
                for (var j = i; j < positions.Count && positions[j].Off - positions[i].Off <= context; j++)
                    if (!cluster.Contains(positions[j].Term)) cluster.Add(positions[j].Term);
                if (cluster.Count >= 2)
                {
                    weak.Add((positions[i].Off, string.Join("", cluster)));
                    i += cluster.Count - 1;
                }
            }
        }

        // ④ 选位：整句命中优先；弱命中只在不与整句命中重叠时补位（弱命中之间的邻近交给 ⑤ 合并）
        var picked = new List<(int Off, string Term)>();
        foreach (var h in strong) { if (picked.Count >= max) break; picked.Add(h); }
        var zones = picked.ToList();
        foreach (var h in weak.OrderBy(h => h.Off))
        {
            if (picked.Count >= max * 3) break;
            if (zones.Any(p => Math.Abs(p.Off - h.Off) <= context / 2)) continue;
            picked.Add(h);
        }

        // ⑤ 合并邻近位置：同一区域只保留一条，命中词合并
        var merged = new List<(int Off, string Term)>();
        foreach (var h in picked)
        {
            var near = merged.FindIndex(m => Math.Abs(h.Off - m.Off) <= context / 2);
            if (near >= 0)
            {
                var last = merged[near];
                if (!last.Term.Contains(h.Term, StringComparison.Ordinal)) merged[near] = (last.Off, last.Term + "、" + h.Term);
                continue;
            }
            if (merged.Count >= max) break;
            merged.Add(h);
        }

        return merged.Select(m =>
        {
            var start = Math.Max(0, m.Off - context);
            var end = Math.Min(text.Length, m.Off + context);
            return new TextLocation(m.Off, LineOf(text, m.Off), m.Term, text[start..end], start, end);
        }).ToList();
    }

    /// <summary>字符偏移对应的行号（1 起）。</summary>
    public static int LineOf(string text, int offset)
    {
        if (offset <= 0) return 1;
        var lim = Math.Min(offset, text.Length);
        var line = 1;
        for (var i = 0; i < lim; i++) if (text[i] == '\n') line++;
        return line;
    }

    /// <summary>
    /// 把命中窗口格式化成带坐标标注的片段。
    /// 窗口以命中词为中心（前后都可见），并把命中词标出来——
    /// 旧实现取 Context 的开头 headChars 个字符，命中位置往往落在窗口之外，
    /// 结果「命中片段」里根本没有命中词，模型无法判断相关性，只能盲目翻页。
    /// </summary>
    public static string Format(TextLocation loc, int headChars = 200)
    {
        headChars = Math.Clamp(headChars, 40, 8000);
        var ctx = loc.Context ?? "";
        // 命中词在窗口内的下标
        var termIdx = Math.Clamp(loc.Offset - loc.ContextStart, 0, ctx.Length);
        // 以命中为中心：前 2/5、后 3/5（表格类资料里答案常在命中词右侧）
        var before = headChars * 2 / 5;
        var start = Math.Max(0, termIdx - before);
        var end = Math.Min(ctx.Length, start + headChars);
        if (end - start < headChars) start = Math.Max(0, end - headChars);
        var seg = ctx[start..end];
        var marked = MarkTerm(seg, loc.Term);
        var prefix = start > 0 ? "…" : "";
        var suffix = end < ctx.Length ? "…" : "";
        return $"命中 offset={loc.Offset}（第 {loc.Line} 行）关键词「{loc.Term}」\n{prefix}{marked}{suffix}";
    }

    /// <summary>把命中词在片段中标出来（Term 可能是合并词「A、B」，逐个尝试）。</summary>
    private static string MarkTerm(string seg, string term)
    {
        if (string.IsNullOrEmpty(term)) return seg;
        foreach (var part in term.Split('、', StringSplitOptions.RemoveEmptyEntries))
        {
            var i = seg.IndexOf(part, StringComparison.OrdinalIgnoreCase);
            if (i >= 0) return seg[..i] + "【" + part + "】" + seg[(i + part.Length)..];
        }
        return seg;
    }

    /// <summary>取命中所在整行（表格资料里整行=一条记录，含全部列），超长截断。</summary>
    public static string LineAt(string text, int offset, int maxChars = 4000)
    {
        if (string.IsNullOrEmpty(text)) return "";
        offset = Math.Clamp(offset, 0, text.Length - 1);
        var s = text.LastIndexOf('\n', Math.Max(0, offset - 1));
        var start = s < 0 ? 0 : s + 1;
        var e = text.IndexOf('\n', offset);
        if (e < 0) e = text.Length;
        var line = text[start..e].TrimEnd('\r');
        if (line.Length > maxChars) line = line[..maxChars] + $"…（本行共 {e - start} 字符，已截断）";
        return line;
    }
}
