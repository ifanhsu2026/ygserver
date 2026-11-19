using System.Text.RegularExpressions;

namespace YGServer.Kernel;

/// <summary>子库（规范维度）：一组面向用户提问的规范分类。</summary>
public sealed record SubLibraryDoc(string Prefix, string Name, string Query, string Body);

/// <summary>机器校验项：规范正文里可解析执行的一条判定（改这里即改验收标准）。</summary>
public sealed record CheckItem(string Key, string Value);

/// <summary>规范：结果要求的一个维度（N 内容 / X 表达 / F 格式 / E 证据 / D 交付）。</summary>
public sealed record StandardDoc(string Id, string Prefix, string Name, string Applies, string Summary, string Body)
{
    /// <summary>从正文「机器校验项」段解析出的判定。</summary>
    public IReadOnlyList<CheckItem> Checks { get; init; } = Array.Empty<CheckItem>();
    /// <summary>正文里提到的模板文件（相对路径）。</summary>
    public IReadOnlyList<string> Templates { get; init; } = Array.Empty<string>();
}

/// <summary>元方法（技能）：做法。编号首字母即子库（G 获取 / R 阅读 / A 分析 / W 生成 / Q 检查）。</summary>
public sealed record SkillDoc(string Id, string Name, string Category, string Summary, string Io, string Body);

/// <summary>组合：成品类型 = 方法序列 + 规范集合 + 触发词。</summary>
public sealed record CombinationDoc(string Code, string Name, string Scene, IReadOnlyList<string> Triggers, IReadOnlyList<string> Methods, IReadOnlyList<string> Standards);

/// <summary>Soul：每轮都生效、无法靠检索触发的稳定行为倾向。</summary>
public sealed record SoulDoc(string Id, string Name, string Axis, string Summary, string Content, string Source = "builtin", bool Enabled = false);

/// <summary>Soul 正交轴。同轴互斥：一个 Agent 同一轴最多一条。</summary>
public static class SoulAxis
{
    public const string Drive = "drive";
    public const string Style = "style";
    public const string Risk = "risk";
    public const string Free = "free";
    public static readonly string[] All = { Drive, Style, Risk, Free };

    public static bool IsValid(string? axis) => axis != null && All.Contains(axis, StringComparer.OrdinalIgnoreCase);

    public static string Label(string? axis) => axis switch
    {
        Drive => "驱动", Style => "风格", Risk => "风险", Free => "自由",
        _ => axis ?? "",
    };

    /// <summary>注入分组的固定顺序。</summary>
    public static readonly string[] Order = { Drive, Style, Risk, Free };
}

/// <summary>
/// 机器校验项解析器。
///
/// 规范正文里的「机器校验项」段是数据而不是散文：
/// <code>
/// ## 机器校验项
/// 验收只检查本节列出的项，改这里即改验收标准。
/// pdf.pages = 1
/// pdf.size = A4
/// </code>
/// 解析必须「先判定再剥离」：只有标题行之后、下一个标题行之前的 `key = value` 才是校验项，
/// 否则说明性文字会被误当成判定。
/// </summary>
public static class CheckSpec
{
    /// <summary>允许的校验项键。白名单外的键一律忽略（宁可漏检，不可误判）。</summary>
    public static readonly HashSet<string> Keys = new(StringComparer.OrdinalIgnoreCase)
    {
        "pdf.pages", "pdf.pages.max", "pdf.size", "pdf.required", "pdf.forbidden", "pdf.text.min_chars", "pdf.text.max_chars", "pdf.footer.max_chars", "pdf.footer.no_zero_hits", "html.font.min_px",
        "html.text.min_chars", "html.text.max_chars", "html.text.section_item_min_chars",
        "pptx.slides", "pptx.slides.max", "pptx.aspect", "pptx.required",
        "pptx.charts.min", "pptx.workbooks.min",
        "doc.contains", "doc.forbidden", "doc.min_chars",
        "files.count", "files.count.max",
    };

    private static readonly Regex Heading = new(@"^\s{0,3}#{1,6}\s*.*机器校验项.*$", RegexOptions.Compiled);
    private static readonly Regex Item = new(@"^\s*([A-Za-z][A-Za-z0-9_]*(?:\.[A-Za-z0-9_]+)+)\s*=\s*(.+?)\s*$", RegexOptions.Compiled);
    private static readonly Regex TemplateRef = new(@"[\w\-一-鿿]+/[\w\-一-鿿/]+\.(?:html|css|pptx|docx|md|py)", RegexOptions.Compiled);

    /// <summary>
    /// 合并两组校验项：已有的保留不动（不覆盖），缺失的补上。
    /// 判重按 (key, value) —— 同一个 key 可以有多个不同取值的项（如多条 pdf.required），不能只按 key 去重。
    ///
    /// **种子集自身也要去重**：Agent 同时绑定 F-06 与 N-12 时，两边声明了 7 条完全相同的项
    /// （pdf.pages=1 / pdf.text.min_chars=2800 / html.text.min_chars=2800 / pdf.footer.max_chars=520 /
    /// html.text.section_item_min_chars=二、核心竞争力|18 / pdf.required=数据来源与日期 / pdf.required=口径与待核），
    /// 直接 SelectMany 拼起来会让**同一条问题在验收记录里被报两遍**（2026-11-19 线上实锤）。
    /// </summary>
    public static List<CheckItem> Merge(IReadOnlyList<CheckItem>? items, IReadOnlyList<CheckItem>? extra)
    {
        var list = new List<CheckItem>();
        foreach (var it in items ?? Array.Empty<CheckItem>())
            if (!list.Any(x => string.Equals(x.Key, it.Key, StringComparison.OrdinalIgnoreCase) && x.Value == it.Value))
                list.Add(it);
        foreach (var it in extra ?? Array.Empty<CheckItem>())
            if (!list.Any(x => string.Equals(x.Key, it.Key, StringComparison.OrdinalIgnoreCase) && x.Value == it.Value))
                list.Add(it);
        return list;
    }

    /// <summary>从规范正文解析机器校验项。</summary>
    public static IReadOnlyList<CheckItem> Parse(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return Array.Empty<CheckItem>();
        var lines = body.Replace("\r\n", "\n").Split('\n');
        var items = new List<CheckItem>();
        var inSection = false;
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            if (Heading.IsMatch(line)) { inSection = true; continue; }
            if (!inSection) continue;
            // 下一个标题行结束本节
            if (Regex.IsMatch(line, @"^\s{0,3}#{1,6}\s")) { inSection = false; continue; }
            var m = Item.Match(line);
            if (!m.Success) continue;                       // 说明文字不是校验项
            var key = m.Groups[1].Value;
            if (!Keys.Contains(key)) continue;              // 白名单外的键忽略
            var val = m.Groups[2].Value.Trim().Trim('"').Trim('\'');
            if (val.Length == 0) continue;
            items.Add(new CheckItem(key.ToLowerInvariant(), val));
        }
        return items;
    }

    /// <summary>从规范正文里找出引用的模板文件（相对工作区路径）。</summary>
    public static IReadOnlyList<string> Templates(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return Array.Empty<string>();
        return TemplateRef.Matches(body).Select(m => m.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }
}

/// <summary>
/// 交付物机器校验执行器：把规范正文里的「机器校验项」变成可执行判定。
/// 实现放在基础设施层（要读 PDF / PPTX），内核只依赖这个接口。
/// </summary>
public interface IDeliveryChecker
{
    /// <summary>返回未通过的问题列表（空集合 = 全部通过；无法判定的项应如实报告而不是静默放过）。</summary>
    IReadOnlyList<string> Issues(IReadOnlyList<string> files, IReadOnlyList<CheckItem> items);
}

/// <summary>
/// 资源检索打分。
/// 中文逐字切分后，长摘要的 Jaccard 会被稀释（「证据」在「证据、口径与引用 + 长摘要」里占比极低）。
/// 因此先看**子串命中**（查询词直接出现在名称/摘要/适用范围里），再退回 Jaccard 相似度。
/// </summary>
public static class ResourceSearch
{
    public static double Score(string query, string name, string summary, string? extra = null)
    {
        var q = (query ?? "").Trim();
        if (q.Length == 0) return 0;
        var j = SearchTrafficGuard.Jaccard(SearchTrafficGuard.Tokens(q), SearchTrafficGuard.Tokens((name ?? "") + " " + (summary ?? "")));
        if (q.Length < 2) return j;
        var hit = (name ?? "").Contains(q, StringComparison.OrdinalIgnoreCase)
               || (summary ?? "").Contains(q, StringComparison.OrdinalIgnoreCase)
               || (extra ?? "").Contains(q, StringComparison.OrdinalIgnoreCase);
        return hit ? 1.0 + j : j;
    }
}

/// <summary>
/// 资源覆盖存储：管理端对规范 / 技能 / 组合 / Soul 的编辑版本。
/// 随包文件是真源，但管理员的编辑必须能覆盖它（且不被升级覆盖掉）。
/// </summary>
public interface IResourceStore
{
    IReadOnlyDictionary<string, SkillDoc> SkillOverrides();
    IReadOnlyDictionary<string, StandardDoc> StandardOverrides();
    IReadOnlyDictionary<string, CombinationDoc> CombinationOverrides();
    IReadOnlyDictionary<string, SoulDoc> SoulOverrides();
}

/// <summary>
/// 把「随包文件版」与「管理端编辑版」合并成一份运行时视图。
/// 规则：编辑版优先；Soul 的 Enabled=false 表示停用（不注入）。
/// </summary>
public sealed class MergedResources : IPromptResources
{
    private readonly IPromptResources _file;
    private readonly IResourceStore _store;

    public MergedResources(IPromptResources file, IResourceStore store) { _file = file; _store = store; }

    public string Foundation => _file.Foundation;
    public string ProjectOps => _file.ProjectOps;

    private IReadOnlyList<SkillDoc> AllSkillDocs()
    {
        var map = _file.AllSkills.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in _store.SkillOverrides()) map[kv.Key] = kv.Value;
        return map.Values.OrderBy(s => s.Id, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private IReadOnlyList<StandardDoc> AllStandardDocs()
    {
        var map = _file.AllStandards.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in _store.StandardOverrides()) map[kv.Key] = kv.Value;
        return map.Values.OrderBy(s => s.Id, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private IReadOnlyList<CombinationDoc> AllCombinationDocs()
    {
        var map = _file.Combinations.ToDictionary(c => c.Code, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in _store.CombinationOverrides()) map[kv.Key] = kv.Value;
        return map.Values.OrderBy(c => c.Code, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private IReadOnlyList<SoulDoc> AllSoulDocs()
    {
        var map = _file.Souls.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in _store.SoulOverrides()) map[kv.Key] = kv.Value;
        return map.Values.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public IReadOnlyList<SubLibraryDoc> SubLibraries => _file.SubLibraries;
    public IReadOnlyList<StandardDoc> AllStandards => AllStandardDocs();
    public IReadOnlyList<SkillDoc> AllSkills => AllSkillDocs();
    public IReadOnlyList<CombinationDoc> Combinations => AllCombinationDocs();
    public IReadOnlyList<SoulDoc> Souls => AllSoulDocs().Where(s => s.Enabled).ToList();

    public IReadOnlyList<ResourceBrief> Skills(IEnumerable<string> ids)
    {
        var map = AllSkillDocs().ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        return ids.Where(map.ContainsKey).Select(i => new ResourceBrief(i, map[i].Name, map[i].Summary)).ToList();
    }

    public IReadOnlyList<ResourceBrief> Standards(IEnumerable<string> ids)
    {
        var map = AllStandardDocs().ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        return ids.Where(map.ContainsKey).Select(i => new ResourceBrief(i, map[i].Name, map[i].Summary, map[i].Prefix)).ToList();
    }

    public IReadOnlyList<ResourceBrief> SearchSkills(string query, IEnumerable<string> poolIds, int limit)
    {
        var map = AllSkillDocs().ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        var q = SearchTrafficGuard.Tokens(query);
        return poolIds.Where(map.ContainsKey)
            .Select(i => (i, score: SearchTrafficGuard.Jaccard(q, SearchTrafficGuard.Tokens(map[i].Name + " " + map[i].Summary + " " + map[i].Category))))
            .Where(x => x.score > 0.05).OrderByDescending(x => x.score).Take(limit)
            .Select(x => new ResourceBrief(x.i, map[x.i].Name, map[x.i].Summary)).ToList();
    }

    public string? SkillBody(string idOrName)
    {
        var map = AllSkillDocs().ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        if (map.TryGetValue(idOrName, out var s)) return s.Body;
        return map.Values.FirstOrDefault(v => v.Name.Equals(idOrName, StringComparison.OrdinalIgnoreCase))?.Body;
    }

    public string? StandardBody(string id)
    {
        var map = AllStandardDocs().ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        return map.TryGetValue(id, out var s) ? s.Body : null;
    }

    public IReadOnlyList<ResourceBrief> SearchStandards(string query, int limit)
    {
        var all = AllStandardDocs();
        var q = (query ?? "").Trim();
        if (q.Length == 0) return all.Take(limit).Select(s => new ResourceBrief(s.Id, s.Name, s.Summary, s.Prefix)).ToList();
        var exact = all.Where(s => s.Id.Equals(q, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count > 0) return exact.Select(s => new ResourceBrief(s.Id, s.Name, s.Summary, s.Prefix)).ToList();
        var byPrefix = all.Where(s => s.Id.StartsWith(q, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byPrefix.Count > 0) return byPrefix.Take(limit).Select(s => new ResourceBrief(s.Id, s.Name, s.Summary, s.Prefix)).ToList();
        var toks = SearchTrafficGuard.Tokens(q);
        return all.Select(s => (s, score: Math.Max(
                ResourceSearch.Score(q, s.Name, s.Summary),
                ResourceSearch.Score(q, s.Name, s.Applies) * 0.9)))
            .Where(x => x.score > 0.05).OrderByDescending(x => x.score).ThenBy(x => x.s.Id).Take(limit)
            .Select(x => new ResourceBrief(x.s.Id, x.s.Name, x.s.Summary, x.s.Prefix)).ToList();
    }

    public IReadOnlyList<ResourceBrief> SearchCombinations(string query, int limit)
    {
        var all = AllCombinationDocs();
        var q = (query ?? "").Trim();
        if (q.Length == 0) return all.Take(limit).Select(c => new ResourceBrief(c.Code, c.Name, c.Scene)).ToList();
        var scored = new List<(CombinationDoc c, int score)>();
        foreach (var c in all)
        {
            var hitLen = 0;
            foreach (var t in c.Triggers) if (q.Contains(t, StringComparison.OrdinalIgnoreCase)) hitLen = Math.Max(hitLen, t.Length);
            var score = hitLen > 0 ? 1000 + hitLen
                : SearchTrafficGuard.Jaccard(SearchTrafficGuard.Tokens(q), SearchTrafficGuard.Tokens(c.Name + " " + c.Scene + " " + string.Join(" ", c.Triggers)));
            if (score > 0.05) scored.Add((c, (int)(score * 1000)));
        }
        return scored.OrderByDescending(x => x.score).ThenBy(x => x.c.Code).Take(limit)
            .Select(x => new ResourceBrief(x.c.Code, x.c.Name, x.c.Scene)).ToList();
    }

    public string? SubLibraryBody(string prefix) => _file.SubLibraryBody(prefix);

    public string? CombinationBody(string code)
    {
        var map = AllCombinationDocs().ToDictionary(c => c.Code, StringComparer.OrdinalIgnoreCase);
        if (!map.TryGetValue(code, out var c)) return null;
        var skills = AllSkillDocs().ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        var stds = AllStandardDocs().ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"组合 {c.Code}｜{c.Name}");
        if (c.Scene.Length > 0) sb.AppendLine($"适用场景：{c.Scene}");
        if (c.Triggers.Count > 0) sb.AppendLine($"触发词：{string.Join("、", c.Triggers)}");
        sb.AppendLine();
        sb.AppendLine("方法序列（按顺序执行）：");
        foreach (var m in c.Methods)
        {
            var sk = skills.TryGetValue(m, out var s) ? s : null;
            sb.AppendLine($"- {m} {sk?.Name ?? ""}{(sk == null ? "（未找到）" : "：" + sk.Summary)}");
        }
        sb.AppendLine();
        sb.AppendLine("适用规范：");
        foreach (var id in c.Standards)
        {
            var st = stds.TryGetValue(id, out var s) ? s : null;
            sb.AppendLine($"- [{st?.Prefix ?? id[..Math.Min(1, id.Length)]}] {id} {st?.Name ?? "（未找到）"}");
        }
        return sb.ToString();
    }

    public IReadOnlyList<CheckItem> StandardChecks(string id)
    {
        var map = AllStandardDocs().ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        return map.TryGetValue(id, out var s) ? s.Checks : Array.Empty<CheckItem>();
    }

    public IReadOnlyList<string> StandardTemplates(string id)
    {
        var map = AllStandardDocs().ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        return map.TryGetValue(id, out var s) ? s.Templates : Array.Empty<string>();
    }
}

/// <summary>Soul 互斥校验：同一轴最多一条。</summary>
public static class SoulGuard
{
    /// <summary>返回冲突项（同轴多条）。空集合表示可保存。</summary>
    public static IReadOnlyList<string> Conflicts(IEnumerable<SoulDoc> souls)
    {
        var list = souls.ToList();
        var conflicts = new List<string>();
        foreach (var g in list.GroupBy(s => s.Axis, StringComparer.OrdinalIgnoreCase))
            if (g.Count() > 1) conflicts.Add($"{SoulAxis.Label(g.Key)}轴有 {g.Count()} 条：{string.Join("、", g.Select(x => x.Name))}");
        return conflicts;
    }

    /// <summary>按轴裁决：每轴取第一条（先绑定者优先）。</summary>
    public static IReadOnlyList<SoulDoc> Resolve(IEnumerable<SoulDoc> souls)
    {
        var picked = new List<SoulDoc>();
        foreach (var axis in SoulAxis.Order)
            foreach (var s in souls.Where(x => x.Axis.Equals(axis, StringComparison.OrdinalIgnoreCase)))
            { picked.Add(s); break; }
        return picked;
    }
}
