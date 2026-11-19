namespace YGServer.Kernel;

/// <summary>
/// 交付物分组：同名（同名不同扩展名）视为**同一份交付物的不同格式**，合成一组。
///
/// 2026-11-19 线上实锤：一次运行交出多套产物时（如「清单.html+清单.pdf」与「固定格式.html+固定格式.pdf」），
/// 旧实现把整个产物集合当成一件东西判，且取的是集合里**第一个 PDF** 及其同名 HTML ——
/// 于是第二套产物从头到尾没被检查过，所有文本类判定都打在第一套上。
/// 现在按组逐份判定，结论才是「哪一份产物不合格」。
/// </summary>
public static class ArtifactGroups
{
    public sealed class Group
    {
        public string Label { get; init; } = "";
        public List<string> Files { get; } = new();
        public bool HasPdf => Files.Any(f => f.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase));
        public bool HasHtml => Files.Any(f => f.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".htm", StringComparison.OrdinalIgnoreCase));
        public bool HasPptx => Files.Any(f => f.EndsWith(".pptx", StringComparison.OrdinalIgnoreCase));
        public bool HasDoc => Files.Any(f =>
        {
            var e = Path.GetExtension(f).ToLowerInvariant();
            return e is ".md" or ".txt" or ".html" or ".htm" or ".docx";
        });
        public string? PrimaryHtml => Files.FirstOrDefault(f => f.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".htm", StringComparison.OrdinalIgnoreCase));
        public string? PrimaryPdf => Files.FirstOrDefault(f => f.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>按「所在目录 + 主文件名」分组；同名不同扩展名归为一组。</summary>
    public static List<Group> ByStem(IEnumerable<string>? files)
    {
        var groups = new List<Group>();
        var map = new Dictionary<string, Group>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in files ?? Enumerable.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(f)) continue;
            var key = Path.Combine(Path.GetDirectoryName(f) ?? "", Path.GetFileNameWithoutExtension(f));
            if (!map.TryGetValue(key, out var g))
            {
                g = new Group { Label = Path.GetFileNameWithoutExtension(f) };
                map[key] = g;
                groups.Add(g);
            }
            g.Files.Add(f);
        }
        return groups;
    }
}
