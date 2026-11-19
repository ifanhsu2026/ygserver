using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using YGServer.Kernel;

namespace YGServer.Infrastructure;

public static class PptxTemplateTools
{
    public static IEnumerable<ITool> Create() => new ITool[] { new InspectPptxTemplate(), new ApplyPptxTemplate() };
}

public sealed class InspectPptxTemplate : ITool
{
    public string Name => "inspect_pptx_template";
    public string Description => "读取可编辑 PPTX 的实际页序、对象 ID、文字、表格与原生图表数据。apply_pptx_template 前必须用它取得真实 shape_id，不要猜 ID。可用 slide 只读一页。";
    public JsonObject Schema => ToolArgs.Schema(new[] { "template_path" },
        ("template_path", "string", "工作区内的 PPTX 模板或待检查文件"),
        ("slide", "integer", "可选：只检查这一页，从 1 开始"));
    public ToolCategory Category => ToolCategory.ReadOnly;

    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        try
        {
            var path = WorkspaceScope.Resolve(c.WorkspaceRoot, ToolArgs.Str(a, "template_path"));
            if (!File.Exists(path)) return Task.FromResult(ToolResult.Fail("PPTX 文件不存在", "not_found"));
            return Task.FromResult(ToolResult.Ok(PptxPackage.Inspect(path, ToolArgs.Int(a, "slide", 0))));
        }
        catch (WorkspaceException e) { return Task.FromResult(ToolResult.Fail(e.Message, "path_denied")); }
        catch (Exception e) { return Task.FromResult(ToolResult.Fail("PPTX 检查失败：" + e.Message, "template_error")); }
    }
}

public sealed class ApplyPptxTemplate : ITool
{
    public string Name => "apply_pptx_template";
    public string Description => "从 PPTX 模板副本填充文字、表格、演讲者备注和原生图表，保留母版、页型及嵌入工作簿。patch 格式为 {slides:[{slide:1,texts:{shape_id:'文字'},tables:{shape_id:[{row:0,column:0,text:'值'}]},charts:{shape_id:{categories:['类别'],series:[{name:'系列',values:[1]}]}},notes:'来源'}]}。先 inspect 获取真实 ID；输出必须是新文件。";
    public JsonObject Schema => ToolArgs.Schema(new[] { "template_path", "filename", "patch" },
        ("template_path", "string", "工作区内的 PPTX 模板"),
        ("filename", "string", "新 PPTX 的相对输出路径，不覆盖已有文件"),
        ("patch", "object", "按实际对象 ID 组织的逐页修改"));
    public ToolCategory Category => ToolCategory.WorkspaceWrite;
    public TimeSpan Timeout => TimeSpan.FromMinutes(2);

    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        try
        {
            var input = WorkspaceScope.Resolve(c.WorkspaceRoot, ToolArgs.Str(a, "template_path"));
            var output = WorkspaceScope.Resolve(c.WorkspaceRoot, ToolArgs.Str(a, "filename"));
            if (!File.Exists(input)) return Task.FromResult(ToolResult.Fail("PPTX 模板不存在", "not_found"));
            if (!output.EndsWith(".pptx", StringComparison.OrdinalIgnoreCase)) return Task.FromResult(ToolResult.Fail("输出文件必须使用 .pptx 扩展名", "invalid_arguments"));
            if (string.Equals(input, output, StringComparison.OrdinalIgnoreCase)) return Task.FromResult(ToolResult.Fail("必须写入新文件，不能覆盖模板", "invalid_arguments"));
            if (File.Exists(output)) return Task.FromResult(ToolResult.Fail("输出文件已存在，请换一个新文件名", "conflict"));
            if (a["patch"] is not JsonObject patch) return Task.FromResult(ToolResult.Fail("patch 必须是对象", "invalid_arguments"));

            var edit = PptxPackage.Apply(input, patch);
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            var tmp = output + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllBytes(tmp, edit.Bytes);
                File.Move(tmp, output);
            }
            finally { if (File.Exists(tmp)) File.Delete(tmp); }
            FileTools.Track(c, output);
            var residue = edit.TemplateResidue > 0 ? $"；仍检测到 {edit.TemplateResidue} 处模板占位或演示标记，需继续清理" : "";
            return Task.FromResult(ToolResult.Ok($"已套用 PPTX 模板：{WorkspaceScope.Relative(c.WorkspaceRoot, output)}（{new FileInfo(output).Length} B；{edit.Slides} 页；保留 {edit.Charts} 个原生图表、{edit.Workbooks} 个嵌入工作簿{residue}）。已完成结构检查，不代表已通过视觉或 PowerPoint 实机验收。"));
        }
        catch (WorkspaceException e) { return Task.FromResult(ToolResult.Fail(e.Message, "path_denied")); }
        catch (Exception e) { return Task.FromResult(ToolResult.Fail("PPTX 模板填充失败：" + e.Message, "template_error")); }
    }
}

internal sealed record PptxEdit(byte[] Bytes, int Slides, int Charts, int Workbooks, int TemplateResidue);

internal static class PptxPackage
{
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace C = "http://schemas.openxmlformats.org/drawingml/2006/chart";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace S = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace PR = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XName XmlSpace = XNamespace.Xml + "space";

    public static string Inspect(string path, int onlySlide = 0)
    {
        var parts = Load(path);
        var slides = SlideParts(parts);
        if (onlySlide < 0 || onlySlide > slides.Count) throw new ArgumentException("slide 超出页数范围");
        var result = new JsonObject();
        var outputSlides = new JsonArray();
        for (var i = 0; i < slides.Count; i++)
        {
            if (onlySlide > 0 && i + 1 != onlySlide) continue;
            var root = Xml(parts[slides[i]]);
            var objects = Objects(root);
            var rels = Rels(parts, slides[i]);
            var list = new JsonArray();
            foreach (var (id, obj) in objects)
            {
                var item = new JsonObject { ["shape_id"] = id, ["text"] = Text(obj) };
                var table = obj.Descendants(A + "tbl").FirstOrDefault();
                if (table != null)
                {
                    var rows = new JsonArray();
                    foreach (var row in table.Elements(A + "tr"))
                        rows.Add(Strings(row.Elements(A + "tc").Select(Text)));
                    item["table"] = rows;
                }
                var chart = obj.Descendants(C + "chart").FirstOrDefault();
                if (chart != null)
                {
                    var rel = chart.Attribute(R + "id")?.Value ?? "";
                    if (!rels.TryGetValue(rel, out var chartPart)) throw new InvalidDataException("图表关系不存在");
                    var chartRoot = Xml(parts[chartPart]);
                    item["chart_part"] = chartPart;
                    var series = new JsonArray();
                    foreach (var se in chartRoot.Descendants(C + "ser"))
                    {
                        series.Add(new JsonObject
                        {
                            ["name"] = CacheValues(se, C + "tx", C + "strRef").FirstOrDefault() ?? "",
                            ["categories"] = Strings(CacheValues(se, C + "cat", C + "strRef")),
                            ["values"] = Strings(CacheValues(se, C + "val", C + "numRef")),
                        });
                    }
                    item["series"] = series;
                }
                if (item["text"]!.GetValue<string>().Length > 0 || table != null || chart != null) list.Add(item);
            }
            outputSlides.Add(new JsonObject { ["slide"] = i + 1, ["objects"] = list });
        }
        result["slides"] = outputSlides;
        return result.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    public static PptxEdit Apply(string input, JsonObject patch)
    {
        var parts = Load(input);
        var slides = SlideParts(parts);
        if (patch["slides"] is not JsonArray edits) throw new ArgumentException("patch.slides 必须是数组");
        var seen = new HashSet<int>();
        foreach (var node in edits)
        {
            if (node is not JsonObject edit) throw new ArgumentException("patch.slides 的每一项都必须是对象");
            var n = edit["slide"]?.GetValue<int>() ?? 0;
            if (n < 1 || n > slides.Count || !seen.Add(n)) throw new ArgumentException("slide 页号无效或重复");
            var part = slides[n - 1];
            var root = Xml(parts[part]);
            var objects = Objects(root);
            var rels = Rels(parts, part);

            if (edit["texts"] is JsonObject texts)
                foreach (var (id, value) in texts)
                {
                    if (!objects.TryGetValue(id, out var obj)) throw new ArgumentException($"第 {n} 页没有对象 {id}");
                    SetText(obj.Element(P + "txBody"), value?.GetValue<string>() ?? "");
                }
            if (edit["tables"] is JsonObject tables)
                foreach (var (id, value) in tables)
                {
                    if (!objects.TryGetValue(id, out var obj)) throw new ArgumentException($"第 {n} 页没有表格对象 {id}");
                    var rows = obj.Descendants(A + "tbl").FirstOrDefault()?.Elements(A + "tr").ToList() ?? throw new InvalidDataException("对象没有表格");
                    if (value is not JsonArray cells) throw new ArgumentException("表格修改必须是数组");
                    foreach (var cellNode in cells)
                    {
                        if (cellNode is not JsonObject cell) throw new ArgumentException("表格单元格必须是对象");
                        var ri = cell["row"]?.GetValue<int>() ?? -1;
                        var ci = cell["column"]?.GetValue<int>() ?? -1;
                        if (ri < 0 || ci < 0 || ri >= rows.Count) throw new ArgumentException("表格行列越界");
                        var columns = rows[ri].Elements(A + "tc").ToList();
                        if (ci >= columns.Count) throw new ArgumentException("表格列越界");
                        SetText(columns[ci].Element(A + "txBody"), cell["text"]?.GetValue<string>() ?? "");
                    }
                }
            if (edit["charts"] is JsonObject charts)
                foreach (var (id, value) in charts)
                {
                    if (!objects.TryGetValue(id, out var obj)) throw new ArgumentException($"第 {n} 页没有图表对象 {id}");
                    if (value is not JsonObject data) throw new ArgumentException("图表修改必须是对象");
                    var chart = obj.Descendants(C + "chart").FirstOrDefault() ?? throw new InvalidDataException("对象没有原生图表");
                    var rel = chart.Attribute(R + "id")?.Value ?? "";
                    if (!rels.TryGetValue(rel, out var chartPart)) throw new InvalidDataException("图表关系不存在");
                    FillChart(parts, chartPart, data);
                }
            if (edit.ContainsKey("notes"))
            {
                var notesPart = rels.Values.FirstOrDefault(x => x.Contains("/notesSlides/", StringComparison.OrdinalIgnoreCase)) ?? throw new InvalidDataException("该页没有演讲者备注");
                var notesRoot = Xml(parts[notesPart]);
                var target = notesRoot.Descendants(P + "sp").FirstOrDefault(x => x.Descendants(P + "ph").Any(ph => ph.Attribute("type")?.Value == "body")) ?? throw new InvalidDataException("备注正文不存在");
                SetText(target.Element(P + "txBody"), edit["notes"]?.GetValue<string>() ?? "");
                parts[notesPart] = Dump(notesRoot);
            }
            parts[part] = Dump(root);
        }

        var allText = string.Join("\n", slides.Select(x => Text(Xml(parts[x]))));
        var residue = Regex.Matches(allText, @"\{\{[^}]+\}\}|演示收入指数|示例构成|\b待填\b").Count;
        return new PptxEdit(Save(parts), slides.Count,
            parts.Keys.Count(x => Regex.IsMatch(x, @"^ppt/charts/chart\d+\.xml$")),
            parts.Keys.Count(x => x.StartsWith("ppt/embeddings/") && x.EndsWith(".xlsx")), residue);
    }

    /// <summary>模板包体积上限：整个 zip 的所有 part 都会被读进内存（内嵌工作簿还会二次 Load），必须有上限。</summary>
    private const long MaxTemplateBytes = 64L * 1024 * 1024;

    /// <summary>模板包条目数上限。</summary>
    private const int MaxTemplateParts = 2000;

    private static Dictionary<string, byte[]> Load(string path)
    {
        var len = new FileInfo(path).Length;
        if (len > MaxTemplateBytes)
            throw new InvalidDataException($"模板文件过大（{len / 1024 / 1024}MB），上限 {MaxTemplateBytes / 1024 / 1024}MB");
        using var stream = File.OpenRead(path);
        return Load(stream);
    }

    private static Dictionary<string, byte[]> Load(Stream stream)
    {
        var parts = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);
        if (zip.Entries.Count > MaxTemplateParts)
            throw new InvalidDataException($"模板包内条目过多（{zip.Entries.Count}），上限 {MaxTemplateParts}");
        long total = 0;
        var buf = new byte[81920];
        foreach (var entry in zip.Entries)
        {
            using var input = entry.Open();
            using var ms = new MemoryStream();
            int n;
            // 边读边计数：不能先全部读进来再判断上限。
            while ((n = input.Read(buf, 0, buf.Length)) > 0)
            {
                total += n;
                if (total > MaxTemplateBytes)
                    throw new InvalidDataException($"模板包解压后总大小超过上限 {MaxTemplateBytes / 1024 / 1024}MB");
                ms.Write(buf, 0, n);
            }
            parts[entry.FullName] = ms.ToArray();
        }
        return parts;
    }

    private static byte[] Save(Dictionary<string, byte[]> parts)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, bytes) in parts)
            {
                var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                using var output = entry.Open();
                output.Write(bytes);
            }
        return ms.ToArray();
    }

    private static XElement Xml(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes, writable: false);
        return XDocument.Load(ms, LoadOptions.PreserveWhitespace).Root ?? throw new InvalidDataException("XML 没有根元素");
    }

    private static byte[] Dump(XElement root)
    {
        using var ms = new MemoryStream();
        var settings = new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = false };
        using (var writer = XmlWriter.Create(ms, settings)) new XDocument(new XDeclaration("1.0", "utf-8", "yes"), root).Save(writer);
        return ms.ToArray();
    }

    private static List<string> SlideParts(Dictionary<string, byte[]> parts)
    {
        var root = Xml(parts["ppt/presentation.xml"]);
        var rels = Rels(parts, "ppt/presentation.xml");
        var list = root.Element(P + "sldIdLst")?.Elements(P + "sldId") ?? Enumerable.Empty<XElement>();
        return list.Select(x =>
        {
            var id = x.Attribute(R + "id")?.Value ?? "";
            return rels.TryGetValue(id, out var part) ? part : throw new InvalidDataException("幻灯片关系不存在");
        }).ToList();
    }

    private static Dictionary<string, string> Rels(Dictionary<string, byte[]> parts, string part)
    {
        var dir = PosixDir(part);
        var relPath = PosixCombine(dir, "_rels", PosixFile(part) + ".rels");
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!parts.TryGetValue(relPath, out var bytes)) return map;
        foreach (var rel in Xml(bytes).Elements())
        {
            if (rel.Attribute("TargetMode")?.Value == "External") continue;
            var id = rel.Attribute("Id")?.Value;
            var target = rel.Attribute("Target")?.Value;
            if (id != null && target != null) map[id] = PosixNormalize(PosixCombine(dir, target));
        }
        return map;
    }

    private static Dictionary<string, XElement> Objects(XElement root)
    {
        var result = new Dictionary<string, XElement>(StringComparer.Ordinal);
        var tree = root.Element(P + "cSld")?.Element(P + "spTree");
        if (tree == null) return result;
        foreach (var obj in tree.Elements())
        {
            var id = obj.Descendants(P + "cNvPr").FirstOrDefault()?.Attribute("id")?.Value;
            if (!string.IsNullOrEmpty(id)) result[id] = obj;
        }
        return result;
    }

    private static string Text(XElement element) => string.Join("\n",
        element.Descendants(A + "p").Select(p => string.Concat(p.Descendants(A + "t").Select(t => t.Value))));

    private static void SetText(XElement? body, string value)
    {
        if (body == null) throw new InvalidDataException("对象没有可编辑文本正文");
        var old = body.Elements(A + "p").FirstOrDefault();
        var pp = old?.Element(A + "pPr");
        var rp = old?.Element(A + "r")?.Element(A + "rPr");
        foreach (var p in body.Elements(A + "p").ToList()) p.Remove();
        foreach (var line in value.Replace("\r\n", "\n").Split('\n'))
        {
            var p = new XElement(A + "p");
            if (pp != null) p.Add(new XElement(pp));
            var run = new XElement(A + "r");
            if (rp != null) run.Add(new XElement(rp));
            run.Add(new XElement(A + "t", new XAttribute(XmlSpace, "preserve"), line));
            p.Add(run);
            body.Add(p);
        }
    }

    private static JsonArray Strings(IEnumerable<string> values) => new(values.Select(x => (JsonNode)JsonValue.Create(x)).ToArray());

    private static IEnumerable<string> CacheValues(XElement series, XName parent, XName reference) =>
        series.Element(parent)?.Element(reference)?.Descendants(C + "pt").OrderBy(x => x.Attribute("idx")?.Value)
            .Select(x => x.Element(C + "v")?.Value ?? "") ?? Enumerable.Empty<string>();

    private static void FillChart(Dictionary<string, byte[]> parts, string chartPart, JsonObject data)
    {
        var root = Xml(parts[chartPart]);
        var series = root.Descendants(C + "ser").ToList();
        var categories = (data["categories"] as JsonArray)?.Select(x => x?.GetValue<string>() ?? "").ToList() ?? throw new ArgumentException("categories 必须是数组");
        var edits = (data["series"] as JsonArray)?.Cast<JsonNode?>().ToList() ?? throw new ArgumentException("series 必须是数组");
        if (categories.Count == 0 || categories.Any(string.IsNullOrEmpty)) throw new ArgumentException("图表类别不能为空");
        if (edits.Count != series.Count) throw new ArgumentException("必须提供与原模板相同数量的系列");

        var parsed = new List<(string Name, List<double> Values)>();
        foreach (var node in edits)
        {
            if (node is not JsonObject se) throw new ArgumentException("图表系列必须是对象");
            var name = se["name"]?.GetValue<string>() ?? throw new ArgumentException("系列名称不能为空");
            var values = (se["values"] as JsonArray)?.Select(x => x?.GetValue<double>() ?? double.NaN).ToList() ?? throw new ArgumentException("系列数值必须是数组");
            if (values.Count != categories.Count || values.Any(x => !double.IsFinite(x))) throw new ArgumentException("系列数值必须与类别等长，且都是有限数值");
            parsed.Add((name, values));
        }

        var external = root.Descendants(C + "externalData").FirstOrDefault() ?? throw new InvalidDataException("图表没有嵌入工作簿");
        var rel = external.Attribute(R + "id")?.Value ?? "";
        var workbookPart = Rels(parts, chartPart).TryGetValue(rel, out var wb) ? wb : throw new InvalidDataException("图表工作簿关系不存在");
        Dictionary<string, byte[]> workbook;
        using (var ms = new MemoryStream(parts[workbookPart], writable: false)) workbook = Load(ms);
        foreach (var (name, bytes) in workbook.Where(x => x.Key.StartsWith("xl/worksheets/") && x.Key.EndsWith(".xml")))
            if (Xml(bytes).Descendants(S + "f").Any()) throw new InvalidDataException("工作簿包含公式，请使用表格编辑器处理，不能静默替换公式模型");
        var sheet = Xml(workbook["xl/worksheets/sheet1.xml"]);
        var dataNode = sheet.Element(S + "sheetData") ?? throw new InvalidDataException("工作簿缺少 sheetData");
        dataNode.RemoveNodes();
        AddWorkbookRow(dataNode, 1, new object[] { "类别" }.Concat(parsed.Select(x => (object)x.Name)).ToArray());
        for (var i = 0; i < categories.Count; i++)
            AddWorkbookRow(dataNode, i + 2, new object[] { categories[i] }.Concat(parsed.Select(x => (object)x.Values[i])).ToArray());
        var dimension = sheet.Element(S + "dimension");
        if (dimension != null) dimension.SetAttributeValue("ref", $"A1:{Column(parsed.Count + 1)}{categories.Count + 1}");
        workbook["xl/worksheets/sheet1.xml"] = Dump(sheet);
        parts[workbookPart] = Save(workbook);

        for (var i = 0; i < series.Count; i++)
        {
            var se = series[i];
            var nameRef = se.Element(C + "tx")?.Element(C + "strRef");
            var categoryRef = se.Element(C + "cat")?.Element(C + "strRef");
            var valueRef = se.Element(C + "val")?.Element(C + "numRef");
            if (nameRef == null || categoryRef == null || valueRef == null) throw new InvalidDataException("暂不支持该图表缓存结构");
            SetReference(nameRef, new[] { parsed[i].Name }, $"Sheet1!${Column(i + 2)}$1", false);
            SetReference(categoryRef, categories, $"Sheet1!$A$2:$A${categories.Count + 1}", false);
            SetReference(valueRef, parsed[i].Values.Select(x => x.ToString("G", CultureInfo.InvariantCulture)), $"Sheet1!${Column(i + 2)}$2:${Column(i + 2)}${categories.Count + 1}", true);
        }
        parts[chartPart] = Dump(root);
    }

    private static void AddWorkbookRow(XElement data, int index, object[] values)
    {
        var row = new XElement(S + "row", new XAttribute("r", index));
        for (var i = 0; i < values.Length; i++)
        {
            var cell = new XElement(S + "c", new XAttribute("r", Column(i + 1) + index));
            if (values[i] is string text)
            {
                cell.SetAttributeValue("t", "inlineStr");
                cell.Add(new XElement(S + "is", new XElement(S + "t", new XAttribute(XmlSpace, "preserve"), text)));
            }
            else cell.Add(new XElement(S + "v", Convert.ToDouble(values[i], CultureInfo.InvariantCulture).ToString("G", CultureInfo.InvariantCulture)));
            row.Add(cell);
        }
        data.Add(row);
    }

    private static void SetReference(XElement reference, IEnumerable<string> values, string formula, bool numeric)
    {
        var list = values.ToList();
        reference.RemoveNodes();
        reference.Add(new XElement(C + "f", formula));
        var cache = new XElement(C + (numeric ? "numCache" : "strCache"));
        if (numeric) cache.Add(new XElement(C + "formatCode", "General"));
        cache.Add(new XElement(C + "ptCount", new XAttribute("val", list.Count)));
        for (var i = 0; i < list.Count; i++)
            cache.Add(new XElement(C + "pt", new XAttribute("idx", i), new XElement(C + "v", list[i])));
        reference.Add(cache);
    }

    private static string Column(int number)
    {
        var s = "";
        while (number > 0) { var r = (number - 1) % 26; s = (char)('A' + r) + s; number = (number - 1) / 26; }
        return s;
    }

    private static string PosixDir(string path) => path.Contains('/') ? path[..path.LastIndexOf('/')] : "";
    private static string PosixFile(string path) => path.Contains('/') ? path[(path.LastIndexOf('/') + 1)..] : path;
    private static string PosixCombine(params string[] parts) => string.Join('/', parts.Where(x => x.Length > 0));
    private static string PosixNormalize(string path)
    {
        var stack = new List<string>();
        foreach (var part in path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..") { if (stack.Count > 0) stack.RemoveAt(stack.Count - 1); continue; }
            stack.Add(part);
        }
        return string.Join('/', stack);
    }
}
