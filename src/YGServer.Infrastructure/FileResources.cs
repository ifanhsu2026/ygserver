using System.Text.Json;
using System.Text.RegularExpressions;
using YGServer.Kernel;

namespace YGServer.Infrastructure;

/// <summary>frontmatter 解析结果：标量 / 数组 / 一层嵌套对象。</summary>
public sealed class FrontmatterDoc
{
    public Dictionary<string, string> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, List<string>> Lists { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, Dictionary<string, string>> Objects { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string Body { get; set; } = "";

    public string? Get(string key) => Values.TryGetValue(key, out var v) ? v : null;
    public string GetOr(string key, string fallback) => Get(key) ?? fallback;
    public List<string> List(string key) => Lists.TryGetValue(key, out var v) ? v : new List<string>();
}

/// <summary>
/// 从 resources/ 目录加载预置资源（提示词、技能、规范、子库、组合、Soul）。
/// 文件即真源：替换文件后下次读取即生效（带修改时间缓存）。
///
/// 目录结构（YaoGuang 四库体系）：
///   skills/&lt;前缀&gt;/&lt;id&gt;.md      元方法（G/R/A/W/Q/B/Z 前缀子库）
///   skills/&lt;任意名&gt;/SKILL.md       用户自定义技能（兼容旧格式）
///   standards/&lt;前缀&gt;/&lt;id&gt;.md    规范（N/X/F/E/D 五维子库）
///   standards/&lt;id&gt;.md              扁平规范（兼容旧格式）
///   sublibraries/&lt;前缀&gt;.md         子库提问文案
///   combinations/*.json               成品类型 = 方法序列 + 规范集合
///   souls/souls.json                  Soul 种子（内置 + 可选包）
/// </summary>
public sealed class FileResources : IPromptResources
{
    private readonly string _root;
    private readonly object _g = new();
    private Dictionary<string, SkillDoc> _skills = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, StandardDoc> _standards = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, SubLibraryDoc> _sublibs = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, CombinationDoc> _combos = new(StringComparer.OrdinalIgnoreCase);
    private List<SoulDoc> _souls = new();
    private DateTime _stamp = DateTime.MinValue;
    private DateTime _stampCheckedAt = DateTime.MinValue;

    public FileResources(string resourcesRoot) => _root = resourcesRoot;
    public string Root => _root;

    public string Foundation => Read("prompts/foundation.md", DefaultFoundation);
    public string ProjectOps => Read("prompts/project-ops.md", DefaultProjectOps);

    public const string DefaultFoundation = "你是 YGServer 中的 AI 助手。如实、可核验地完成用户任务：不确定就说明；工具失败不要包装成完成；先规划再执行，信息足够后尽快收敛并交付。所有文件操作只限于你的工作区。";
    public const string DefaultProjectOps = "【项目数据操作】你可以用项目工具读写当前关联项目。规则：只输出有把握的操作；支持论据/反对理由最多各 3 条；用户未要求修改时不要写库；阶段变更只能用 request_stage_change（需用户确认，门槛对你同样生效）；引用资料时标注 [sN] 编号。";

    private string Read(string rel, string fallback)
    {
        try { var p = Path.Combine(_root, rel); return File.Exists(p) ? File.ReadAllText(p) : fallback; } catch { return fallback; }
    }

    // ===== 缓存 =====

    private void Refresh()
    {
        lock (_g)
        {
            // stamp 是全量递归 stat，代价高：至少间隔 1 秒再采一次，避免高频调用反复全量扫描。
            var now = DateTime.UtcNow;
            if (_stamp != DateTime.MinValue && now - _stampCheckedAt < StampInterval) return;
            _stampCheckedAt = now;
            var stamp = Stamp();
            if (stamp == _stamp) return;
            _skills = LoadSkills();
            _standards = LoadStandards();
            _sublibs = LoadSubLibraries();
            _combos = LoadCombinations();
            _souls = LoadSouls();
            _stamp = stamp;
        }
    }

    /// <summary>stamp 采样间隔（至少 1 秒）。</summary>
    private static readonly TimeSpan StampInterval = TimeSpan.FromSeconds(1);

    /// <summary>递归枚举选项：跳过 reparse point（junction/symlink），避免绕出资源目录。</summary>
    private static EnumerationOptions RecurseOptions => new() { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };

    private DateTime Stamp()
    {
        var m = DateTime.MinValue;
        foreach (var d in new[] { "skills", "standards", "sublibraries", "combinations", "souls" })
        {
            var p = Path.Combine(_root, d); if (!Directory.Exists(p)) continue;
            foreach (var f in Directory.EnumerateFiles(p, "*", RecurseOptions)) { var t = File.GetLastWriteTimeUtc(f); if (t > m) m = t; }
        }
        foreach (var f in new[] { "prompts/foundation.md", "prompts/project-ops.md" })
        {
            var p = Path.Combine(_root, f); if (File.Exists(p)) { var t = File.GetLastWriteTimeUtc(p); if (t > m) m = t; }
        }
        return m;
    }

    // ===== 加载 =====

    private Dictionary<string, SkillDoc> LoadSkills()
    {
        var map = new Dictionary<string, SkillDoc>(StringComparer.OrdinalIgnoreCase);
        var dir = Path.Combine(_root, "skills");
        if (!Directory.Exists(dir)) return map;
        // 元方法库：skills/<前缀>/<id>.md
        foreach (var sub in Directory.EnumerateDirectories(dir))
        {
            foreach (var f in Directory.EnumerateFiles(sub, "*.md"))
            {
                var doc = ParseSkill(f, Path.GetFileNameWithoutExtension(f));
                if (doc != null) map[doc.Id] = doc;
            }
        }
        // 用户自定义技能：skills/<任意名>/SKILL.md（兼容旧格式）
        foreach (var sub in Directory.EnumerateDirectories(dir))
        {
            var f = Path.Combine(sub, "SKILL.md");
            if (!File.Exists(f)) continue;
            var doc = ParseSkill(f, new DirectoryInfo(sub).Name);
            if (doc != null && !map.ContainsKey(doc.Id)) map[doc.Id] = doc;
        }
        return map;
    }

    private static SkillDoc? ParseSkill(string file, string fallbackId)
    {
        try
        {
            var fm = FrontmatterDocParser.Parse(File.ReadAllText(file));
            var id = fm.Get("id") ?? fallbackId;
            if (string.IsNullOrWhiteSpace(id)) return null;
            var name = fm.Get("name") ?? fm.Get("title") ?? id;
            var summary = fm.Get("summary") ?? fm.Get("description") ?? FirstSentence(fm.Body);
            var cat = fm.Get("category") ?? fm.Get("cat") ?? "";
            var io = fm.Get("io") ?? "";
            return new SkillDoc(id, name, cat, summary, io, fm.Body);
        }
        catch (IOException) { return null; }
    }

    private Dictionary<string, StandardDoc> LoadStandards()
    {
        var map = new Dictionary<string, StandardDoc>(StringComparer.OrdinalIgnoreCase);
        var dir = Path.Combine(_root, "standards");
        if (!Directory.Exists(dir)) return map;
        foreach (var f in Directory.EnumerateFiles(dir, "*.md", RecurseOptions))
        {
            try
            {
                var fm = FrontmatterDocParser.Parse(File.ReadAllText(f));
                var id = fm.Get("id") ?? Path.GetFileNameWithoutExtension(f);
                if (string.IsNullOrWhiteSpace(id)) continue;
                var name = fm.Get("name") ?? fm.Get("title") ?? id;
                var summary = fm.Get("summary") ?? fm.Get("description") ?? FirstSentence(fm.Body);
                var applies = fm.Get("applies") ?? "";
                var prefix = id.Length > 1 && id[1] == '-' ? id[..1] : (fm.Get("prefix") ?? "");
                map[id] = new StandardDoc(id, prefix, name, applies, summary, fm.Body)
                {
                    Checks = CheckSpec.Parse(fm.Body),
                    Templates = CheckSpec.Templates(fm.Body),
                };
            }
            catch (IOException) { }
        }
        return map;
    }

    private Dictionary<string, SubLibraryDoc> LoadSubLibraries()
    {
        var map = new Dictionary<string, SubLibraryDoc>(StringComparer.OrdinalIgnoreCase);
        var dir = Path.Combine(_root, "sublibraries");
        if (!Directory.Exists(dir)) return map;
        foreach (var f in Directory.EnumerateFiles(dir, "*.md"))
        {
            try
            {
                var fm = FrontmatterDocParser.Parse(File.ReadAllText(f));
                var prefix = fm.Get("prefix") ?? Path.GetFileNameWithoutExtension(f);
                map[prefix] = new SubLibraryDoc(prefix, fm.Get("name") ?? prefix, fm.Get("query") ?? "", fm.Body);
            }
            catch (IOException) { }
        }
        return map;
    }

    private Dictionary<string, CombinationDoc> LoadCombinations()
    {
        var map = new Dictionary<string, CombinationDoc>(StringComparer.OrdinalIgnoreCase);
        var dir = Path.Combine(_root, "combinations");
        if (!Directory.Exists(dir)) return map;
        foreach (var f in Directory.EnumerateFiles(dir, "*.json"))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(f));
                var r = doc.RootElement;
                var code = Str(r, "code") ?? Path.GetFileNameWithoutExtension(f);
                map[code] = new CombinationDoc(
                    code,
                    Str(r, "name") ?? code,
                    Str(r, "scene") ?? "",
                    Arr(r, "triggers"),
                    Arr(r, "methods"),
                    Arr(r, "standards"));
            }
            catch (Exception e) when (e is IOException or JsonException) { }
        }
        return map;
    }

    private List<SoulDoc> LoadSouls()
    {
        var list = new List<SoulDoc>();
        var f = Path.Combine(_root, "souls", "souls.json");
        if (!File.Exists(f)) return list;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(f));
            if (!doc.RootElement.TryGetProperty("souls", out var arr) || arr.ValueKind != JsonValueKind.Array) return list;
            foreach (var it in arr.EnumerateArray())
            {
                var id = Str(it, "id") ?? "";
                if (id.Length == 0) continue;
                var axis = Str(it, "axis") ?? SoulAxis.Drive;
                if (!SoulAxis.IsValid(axis)) axis = SoulAxis.Free;
                list.Add(new SoulDoc(id, Str(it, "name") ?? id, axis, Str(it, "summary") ?? "", Str(it, "content") ?? "", Str(it, "source") ?? "builtin", Bool(it, "enabled")));
            }
        }
        catch (Exception e) when (e is IOException or JsonException) { }
        return list;
    }

    private static string? Str(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static bool Bool(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.True;
    private static List<string> Arr(JsonElement e, string k)
    {
        var list = new List<string>();
        if (e.TryGetProperty(k, out var v))
        {
            if (v.ValueKind == JsonValueKind.Array) foreach (var x in v.EnumerateArray()) if (x.ValueKind == JsonValueKind.String) { var s = x.GetString(); if (!string.IsNullOrWhiteSpace(s)) list.Add(s!.Trim()); }
            else if (v.ValueKind == JsonValueKind.String) foreach (var s in v.GetString()!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) list.Add(s);
        }
        return list;
    }

    private static string FirstSentence(string body)
    {
        foreach (var line in body.Split('\n'))
        {
            var t = line.Trim().TrimStart('#', ' ').Trim();
            if (t.Length > 0) return t;
        }
        return "";
    }

    // ===== IPromptResources =====

    public IReadOnlyList<ResourceBrief> Skills(IEnumerable<string> ids)
    {
        Refresh();
        return ids.Where(_skills.ContainsKey).Select(i => new ResourceBrief(i, _skills[i].Name, _skills[i].Summary)).ToList();
    }

    public IReadOnlyList<ResourceBrief> Standards(IEnumerable<string> ids)
    {
        Refresh();
        return ids.Where(_standards.ContainsKey).Select(i => new ResourceBrief(i, _standards[i].Name, _standards[i].Summary, _standards[i].Prefix)).ToList();
    }

    public IReadOnlyList<ResourceBrief> SearchSkills(string query, IEnumerable<string> poolIds, int limit)
    {
        Refresh();
        var q = SearchTrafficGuard.Tokens(query);
        return poolIds.Where(_skills.ContainsKey)
            .Select(i => (i, score: SearchTrafficGuard.Jaccard(q, SearchTrafficGuard.Tokens(_skills[i].Name + " " + _skills[i].Summary + " " + _skills[i].Category))))
            .Where(x => x.score > 0.05).OrderByDescending(x => x.score).Take(limit)
            .Select(x => new ResourceBrief(x.i, _skills[x.i].Name, _skills[x.i].Summary)).ToList();
    }

    public string? SkillBody(string idOrName)
    {
        Refresh();
        if (_skills.TryGetValue(idOrName, out var s)) return s.Body;
        return _skills.Values.FirstOrDefault(v => v.Name.Equals(idOrName, StringComparison.OrdinalIgnoreCase))?.Body;
    }

    public string? StandardBody(string id)
    {
        Refresh();
        return _standards.TryGetValue(id, out var s) ? s.Body : null;
    }

    public IReadOnlyList<SubLibraryDoc> SubLibraries { get { Refresh(); return _sublibs.Values.OrderBy(s => s.Prefix).ToList(); } }
    public IReadOnlyList<StandardDoc> AllStandards { get { Refresh(); return _standards.Values.OrderBy(s => s.Id).ToList(); } }
    public IReadOnlyList<SkillDoc> AllSkills { get { Refresh(); return _skills.Values.OrderBy(s => s.Id).ToList(); } }
    public IReadOnlyList<CombinationDoc> Combinations { get { Refresh(); return _combos.Values.OrderBy(c => c.Code).ToList(); } }
    public IReadOnlyList<SoulDoc> Souls { get { Refresh(); return _souls.ToList(); } }

    /// <summary>规范检索：按编号 / 名称 / 摘要 / applies 做相似度排序，编号前缀精确命中优先。</summary>
    public IReadOnlyList<ResourceBrief> SearchStandards(string query, int limit)
    {
        Refresh();
        var q = (query ?? "").Trim();
        if (q.Length == 0) return AllStandards.Take(limit).Select(s => new ResourceBrief(s.Id, s.Name, s.Summary)).ToList();
        // 编号精确/前缀命中优先
        var exact = _standards.Values.Where(s => s.Id.Equals(q, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count > 0) return exact.Select(s => new ResourceBrief(s.Id, s.Name, s.Summary)).ToList();
        var byPrefix = _standards.Values.Where(s => q.Length >= 1 && s.Id.StartsWith(q, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byPrefix.Count > 0) return byPrefix.Take(limit).Select(s => new ResourceBrief(s.Id, s.Name, s.Summary)).ToList();

        var toks = SearchTrafficGuard.Tokens(q);
        return _standards.Values
            .Select(s => (s, score: Math.Max(
                ResourceSearch.Score(q, s.Name, s.Summary),
                ResourceSearch.Score(q, s.Name, s.Applies) * 0.9)))
            .Where(x => x.score > 0.05)
            .OrderByDescending(x => x.score).ThenBy(x => x.s.Id)
            .Take(limit)
            .Select(x => new ResourceBrief(x.s.Id, x.s.Name, x.s.Summary, x.s.Prefix)).ToList();
    }

    /// <summary>组合检索：触发词最长匹配优先，其次名称/场景相似度。</summary>
    public IReadOnlyList<ResourceBrief> SearchCombinations(string query, int limit)
    {
        Refresh();
        var q = (query ?? "").Trim();
        if (q.Length == 0) return Combinations.Take(limit).Select(c => new ResourceBrief(c.Code, c.Name, c.Scene)).ToList();
        var scored = new List<(CombinationDoc c, int score, int hitLen)>();
        foreach (var c in _combos.Values)
        {
            var hitLen = 0;
            foreach (var t in c.Triggers) if (q.Contains(t, StringComparison.OrdinalIgnoreCase)) hitLen = Math.Max(hitLen, t.Length);
            var score = hitLen > 0 ? 1000 + hitLen
                : SearchTrafficGuard.Jaccard(SearchTrafficGuard.Tokens(q), SearchTrafficGuard.Tokens(c.Name + " " + c.Scene + " " + string.Join(" ", c.Triggers)));
            if (score > 0.05) scored.Add((c, (int)(score * 1000), hitLen));
        }
        return scored.OrderByDescending(x => x.score).ThenBy(x => x.c.Code).Take(limit)
            .Select(x => new ResourceBrief(x.c.Code, x.c.Name, x.c.Scene)).ToList();
    }

    public string? SubLibraryBody(string prefix)
    {
        Refresh();
        return _sublibs.TryGetValue(prefix, out var s) ? s.Body : null;
    }

    public string? CombinationBody(string code)
    {
        Refresh();
        return _combos.TryGetValue(code, out var c) ? FormatCombination(c) : null;
    }

    /// <summary>组合的可读正文（方法序列 + 规范集合 + 触发词）。</summary>
    public string FormatCombination(CombinationDoc c)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"组合 {c.Code}｜{c.Name}");
        if (c.Scene.Length > 0) sb.AppendLine($"适用场景：{c.Scene}");
        if (c.Triggers.Count > 0) sb.AppendLine($"触发词：{string.Join("、", c.Triggers)}");
        sb.AppendLine();
        sb.AppendLine("方法序列（按顺序执行）：");
        foreach (var m in c.Methods)
        {
            var sk = _skills.TryGetValue(m, out var s) ? s : null;
            sb.AppendLine($"- {m} {sk?.Name ?? ""}{(sk == null ? "（未找到）" : "：" + sk.Summary)}");
        }
        sb.AppendLine();
        sb.AppendLine("适用规范：");
        foreach (var id in c.Standards)
        {
            var st = _standards.TryGetValue(id, out var s) ? s : null;
            sb.AppendLine($"- [{st?.Prefix ?? id[..Math.Min(1, id.Length)]}] {id} {st?.Name ?? "（未找到）"}");
        }
        return sb.ToString();
    }

    public IReadOnlyList<CheckItem> StandardChecks(string id)
    {
        Refresh();
        return _standards.TryGetValue(id, out var s) ? s.Checks : Array.Empty<CheckItem>();
    }

    public IReadOnlyList<string> StandardTemplates(string id)
    {
        Refresh();
        return _standards.TryGetValue(id, out var s) ? s.Templates : Array.Empty<string>();
    }

    public IReadOnlyList<(string id, string name, string summary)> SkillBriefs()
    {
        Refresh();
        return _skills.Values.Select(s => (s.Id, s.Name, s.Summary)).ToList();
    }

    public IReadOnlyList<(string id, string name, string summary)> StandardBriefs()
    {
        Refresh();
        return _standards.Values.Select(s => (s.Id, s.Name, s.Summary)).ToList();
    }

    /// <summary>旧版扁平 frontmatter 解析（保留兼容）。</summary>
    public static (Dictionary<string, string> meta, string body) Frontmatter(string text)
    {
        var doc = FrontmatterDocParser.Parse(text);
        return (doc.Values.ToDictionary(k => k.Key, v => v.Value, StringComparer.OrdinalIgnoreCase), doc.Body);
    }
}

/// <summary>
/// frontmatter 解析器：支持标量、行内数组、块数组、一层嵌套对象。
///
/// 关键原则（YaoGuang v2.5.11 踩过的坑）：**先判定再剥离**。
/// 只有文件开头确实是 `---` 起始且存在闭合 `---` 时才剥离；否则整份当正文。
/// 解析、注入、检索、导出四个入口必须共用本解析器的输出，避免「注入摘要变成 name: xxx description: …」。
/// </summary>
public static class FrontmatterDocParser
{
    private static readonly Regex Block = new(@"\A---[ \t]*\r?\n(?<meta>.*?)\r?\n---[ \t]*(?:\r?\n|\z)", RegexOptions.Singleline);

    public static FrontmatterDoc Parse(string text)
    {
        var doc = new FrontmatterDoc();
        if (string.IsNullOrEmpty(text)) { doc.Body = text ?? ""; return doc; }
        var m = Block.Match(text);
        if (!m.Success) { doc.Body = text; return doc; }
        doc.Body = text[m.Length..];

        var lines = m.Groups["meta"].Value.Replace("\r\n", "\n").Split('\n');
        // 第一遍：定位每个顶层键，并判断它是标量 / 行内数组 / 块数组 / 嵌套对象
        var entries = new List<(string Key, int Start, int End)>();
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Trim().Length == 0) continue;
            if (line.StartsWith(" ", StringComparison.Ordinal) || line.StartsWith("\t", StringComparison.Ordinal)) continue; // 子项
            var ci = line.IndexOf(':');
            if (ci <= 0) continue;
            var key = line[..ci].Trim();
            var val = line[(ci + 1)..].Trim();
            if (val.Length > 0 && val.StartsWith('[') && val.EndsWith(']'))
            {
                doc.Lists[key] = val[1..^1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(Unquote).Where(x => x.Length > 0).ToList();
                continue;
            }
            if (val.Length == 0)
            {
                // 块数组或嵌套对象：向下收集子项
                var items = new List<string>();
                var obj = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var j = i + 1;
                for (; j < lines.Length; j++)
                {
                    var sub = lines[j];
                    if (sub.Trim().Length == 0) continue;
                    var s = sub.TrimStart();
                    if (s.StartsWith("- ", StringComparison.Ordinal) || s == "-")
                    {
                        items.Add(Unquote(s.Length > 1 ? s[2..].Trim() : ""));
                        continue;
                    }
                    if (sub.StartsWith(" ", StringComparison.Ordinal) || sub.StartsWith("\t", StringComparison.Ordinal))
                    {
                        var si = sub.IndexOf(':');
                        if (si > 0) { obj[sub[..si].Trim()] = Unquote(sub[(si + 1)..].Trim()); continue; }
                    }
                    break;
                }
                if (items.Count > 0) doc.Lists[key] = items;
                else if (obj.Count > 0) doc.Objects[key] = obj;
                i = j - 1;
                continue;
            }
            doc.Values[key] = Unquote(val);
            // 逗号分隔的多值标量（tags: a, b）同时登记为列表
            if (val.Contains(','))
            {
                var multi = val.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(Unquote).Where(x => x.Length > 0).ToList();
                if (multi.Count > 1) doc.Lists[key] = multi;
            }
        }
        return doc;
    }

    private static string Unquote(string s)
    {
        s = s.Trim();
        if (s.Length >= 2 && ((s[0] == '"' && s[^1] == '"') || (s[0] == '\'' && s[^1] == '\''))) return s[1..^1];
        return s;
    }
}
