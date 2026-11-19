using System.Text.RegularExpressions;

namespace YGServer.Infrastructure;

/// <summary>
/// 模板样式注入（对齐 YaoGuang 的 <c>TemplateStyleInliner</c>）。
///
/// 模板 HTML 里只保留一行**空**标记：
/// <code>&lt;style data-yg-template="单页投资摘要固定格式"&gt;&lt;/style&gt;</code>
/// 落盘 / 导出时把 <c>assets/templates/&lt;名称&gt;/&lt;名称&gt;.css</c> 注入进去，注入后标记变为
/// <code>&lt;style data-yg-template="…" data-yg-injected="1"&gt;…CSS…&lt;/style&gt;</code>。
///
/// 规则：
/// · 只匹配**空**标记 → 已注入过的不会被重复注入（天然幂等）；
/// · 无标记的 HTML 原样返回（兼容用户工作区里带内嵌样式的旧模板）；
/// · 名称不含路径分隔符与 <c>..</c> → 防止越界读取；
/// · CSS 查找顺序：工作区优先（用户改过的样式优先），其次随包资源。
/// </summary>
public static class TemplateStyleInliner
{
    public sealed record Outcome(string Html, IReadOnlyList<string> Injected, IReadOnlyList<string> Missing)
    {
        public bool IsEmpty => Injected.Count == 0 && Missing.Count == 0;
    }

    private static readonly Regex Pattern = new(
        "<style\\s+data-yg-template=\"([^\"]+)\"\\s*>\\s*</style>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>注入模板样式；无标记时原样返回。</summary>
    public static Outcome Inline(string html, string workspaceRoot, string? bundledTemplatesRoot = null)
    {
        if (string.IsNullOrEmpty(html)) return new(html, Array.Empty<string>(), Array.Empty<string>());
        var matches = Pattern.Matches(html);
        if (matches.Count == 0) return new(html, Array.Empty<string>(), Array.Empty<string>());

        var injected = new List<string>();
        var missing = new List<string>();
        var result = html;
        // 从后往前替换：前面的替换会改变后面的字符下标
        for (var i = matches.Count - 1; i >= 0; i--)
        {
            var m = matches[i];
            if (m.Index < 0 || m.Length <= 0) continue;
            var name = m.Groups[1].Value.Trim();
            if (!IsSafeName(name)) { if (!missing.Contains(name)) missing.Add(name); continue; }
            var css = ReadCss(workspaceRoot, name, bundledTemplatesRoot);
            if (css == null) { if (!missing.Contains(name)) missing.Add(name); continue; }
            var replacement = "<style data-yg-template=\"" + name + "\" data-yg-injected=\"1\">\n" + css + "\n</style>";
            result = result.Remove(m.Index, m.Length).Insert(m.Index, replacement);
            if (!injected.Contains(name)) injected.Add(name);
        }
        return new(result, injected, missing);
    }

    /// <summary>模板名必须是单一目录名，禁止路径分隔符与 ..。</summary>
    public static bool IsSafeName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        return !name.Contains('/') && !name.Contains('\\') && !name.Contains("..");
    }

    /// <summary>按 名称/名称.css 取 CSS：工作区优先，其次随包资源。越界或不存在返回 null。</summary>
    public static string? ReadCss(string workspaceRoot, string name, string? bundledTemplatesRoot = null)
    {
        if (!IsSafeName(name)) return null;
        var text = ReadCssFrom(Path.Combine(workspaceRoot, "assets", "templates"), name);
        if (text != null) return text;
        if (!string.IsNullOrEmpty(bundledTemplatesRoot))
        {
            text = ReadCssFrom(bundledTemplatesRoot, name);
            if (text != null) return text;
        }
        return null;
    }

    private static string? ReadCssFrom(string templatesRoot, string name)
    {
        try
        {
            var root = Path.GetFullPath(templatesRoot);
            var dir = Path.GetFullPath(Path.Combine(root, name));
            if (!dir.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;
            var file = Path.Combine(dir, name + ".css");
            if (!File.Exists(file)) return null;
            var text = File.ReadAllText(file);
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (ArgumentException) { return null; }
    }

    /// <summary>注入结果的回执文案（与 YaoGuang 同口径）。</summary>
    public static string Note(Outcome o)
    {
        var note = "";
        if (o.Injected.Count > 0) note += "；已注入模板样式：" + string.Join("、", o.Injected);
        if (o.Missing.Count > 0) note += "；未找到模板样式：" + string.Join("、", o.Missing) + "（产物将无样式）";
        return note;
    }
}
