using System.Text.Json;
using YGServer.Projects;

namespace YGServer.Host;

/// <summary>
/// Excel 台账批量导入（0.9.1）。
///
/// 口径抄自瑶光的「批量导入项目」：
/// ① **表头映射与列顺序无关** —— 按表头名找列，兼容「投前估值（万元）」这类带尾注的表头；
/// ② **先预览、再落库** —— 解析只产出「每行结果」，人工勾选/消歧后才写；
/// ③ **逐行成败互不影响** —— 一行失败不阻断其它行，失败行带原因，可单独重跑；
/// ④ **重跑不重复导入** —— 批次内已成功的行再次导入时按「已存在」处理，不产生第二份。
/// </summary>
public sealed class BulkImportService
{
    /// <summary>模板列（顺序即建议顺序，但实际解析按表头名匹配）。</summary>
    public static readonly string[] TemplateHeaders =
    {
        "公司名称*", "项目名", "赛道", "轮次", "融资金额", "投前估值", "金额单位",
        "负责人", "投资归属", "一句话观点", "描述",
    };

    /// <summary>表头名 → Project 字段的默认映射。</summary>
    public static readonly (string Header, string Field)[] DefaultMapping =
    {
        ("公司名称*", "companyName"),
        ("项目名", "name"),
        ("赛道", "sector"),
        ("轮次", "round"),
        ("融资金额", "raiseAmount"),
        ("投前估值", "valuation"),
        ("金额单位", "amountUnit"),
        ("负责人", "ownerName"),
        ("投资归属", "team"),
        ("一句话观点", "oneLinerOpinion"),
        ("描述", "description"),
    };

    /// <summary>一行解析结果（预览与落库共用）。</summary>
    public sealed class RowResult
    {
        public int RowNumber { get; set; }          // 1-based，含表头行（数据从 2 起）
        public string CompanyName { get; set; } = "";
        public string Name { get; set; } = "";
        public Dictionary<string, string> Values { get; set; } = new();
        /// <summary>解析/校验错误（空 = 可导入）。</summary>
        public string? Error { get; set; }
        /// <summary>与已有项目重复（公司名 + 项目名 相同）。</summary>
        public bool Duplicate { get; set; }
        public string? DuplicateOf { get; set; }
        /// <summary>默认是否勾选（有错或重复的默认不勾）。</summary>
        public bool Selected { get; set; }
        /// <summary>落库结果：已导入 / 已存在 / 失败 / 未勾选。</summary>
        public string? Outcome { get; set; }
        public string? ProjectId { get; set; }
        public string? Message { get; set; }
    }

    /// <summary>表头 → 列下标的映射结果。</summary>
    public sealed class HeaderMap
    {
        /// <summary>识别到的表头（按文件顺序）。</summary>
        public List<string> Headers { get; set; } = new();
        /// <summary>建议映射：字段 → 表头名。</summary>
        public Dictionary<string, string> Mapping { get; set; } = new();
        /// <summary>没认出来的表头（用户可手动指定）。</summary>
        public List<string> Unknown { get; set; } = new();
        /// <summary>缺少必需列（公司名称）。</summary>
        public bool MissingRequired { get; set; }
    }

    /// <summary>
    /// 解析表头 → 列映射。表头名去空白精确匹配；带尾注的（"投前估值（万元）"）取前缀段再匹配。
    /// </summary>
    public static HeaderMap MapHeaders(IReadOnlyList<string> headers)
    {
        var map = new HeaderMap();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < headers.Count; i++)
        {
            var raw = (headers[i] ?? "").Trim();
            if (raw.Length == 0) continue;
            map.Headers.Add(raw);
            if (!index.ContainsKey(raw)) index[raw] = i;
        }

        foreach (var (header, field) in DefaultMapping)
        {
            if (TryResolve(index, header, out var found)) { map.Mapping[field] = found; continue; }
            map.Unknown.Add(header);
        }
        map.MissingRequired = !map.Mapping.ContainsKey("companyName");
        return map;
    }

    /// <summary>
    /// 找列：先精确匹配，再按**规范化名**匹配。
    /// 规范化会去掉必填星号与尾注，所以「公司名称」能匹配模板列「公司名称*」，
    /// 「投前估值（万元）」能匹配「投前估值」，「负责人 (必填)」能匹配「负责人」。
    /// </summary>
    private static bool TryResolve(Dictionary<string, int> index, string templateHeader, out string found)
    {
        if (index.ContainsKey(templateHeader)) { found = templateHeader; return true; }
        var target = Norm(templateHeader);
        foreach (var kv in index)
            if (Norm(kv.Key) == target) { found = kv.Key; return true; }
        found = ""; return false;
    }

    /// <summary>表头名规范化：去首尾空白、去必填星号、去括号尾注与空格尾注。</summary>
    private static string Norm(string? s)
    {
        s = (s ?? "").Trim().TrimEnd('*', '＊').Trim();
        foreach (var p in new[] { "（", "(" })
        {
            var i = s.IndexOf(p, StringComparison.Ordinal);
            if (i > 0) s = s[..i].Trim();
        }
        var sp = s.IndexOf(' ');
        if (sp > 0) s = s[..sp].Trim();
        return s;
    }

    /// <summary>
    /// 逐行解析（不落库）。existingNames 是该库里已有的「公司名|项目名」集合，用来标重复。
    /// </summary>
    public static List<RowResult> ParseRows(IReadOnlyList<string> headers, IReadOnlyList<List<string>> rows,
        HeaderMap map, IReadOnlySet<string> existingNames)
    {
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < headers.Count; i++) index[(headers[i] ?? "").Trim()] = i;

        var results = new List<RowResult>();
        for (var idx = 0; idx < rows.Count; idx++)
        {
            var row = rows[idx];
            var rowNumber = idx + 2;      // 1-based 且含表头行
            string Cell(string field)
            {
                if (!map.Mapping.TryGetValue(field, out var h)) return "";
                if (!index.TryGetValue(h, out var ci) || ci >= row.Count) return "";
                return (row[ci] ?? "").Trim();
            }

            var company = Cell("companyName");
            var name = Cell("name");
            if (name.Length == 0) name = company;

            var r = new RowResult { RowNumber = rowNumber, CompanyName = company, Name = name };
            r.Values["companyName"] = company;
            r.Values["name"] = name;
            // 注意 DefaultMapping 的元素是 (表头名, 字段名) —— 解构顺序别搞反
            foreach (var (_, field) in DefaultMapping) if (field != "companyName" && field != "name") r.Values[field] = Cell(field);

            // 全空行静默跳过（不报错）
            if (row.All(c => string.IsNullOrWhiteSpace(c))) continue;

            if (company.Length == 0) { r.Error = "缺少公司名称"; r.Selected = false; results.Add(r); continue; }
            if (name.Length == 0) { r.Error = "缺少项目名"; r.Selected = false; results.Add(r); continue; }

            // 金额类字段校验
            foreach (var numField in new[] { "raiseAmount", "valuation" })
            {
                var v = r.Values.GetValueOrDefault(numField, "");
                if (v.Length > 0 && !double.TryParse(v, out _)) { r.Error = $"{FieldLabel(numField)}「{v}」不是数字"; r.Selected = false; break; }
            }

            // 重复检测：公司名 + 项目名
            var key = company + "|" + name;
            if (existingNames.Contains(key)) { r.Duplicate = true; r.DuplicateOf = key; r.Selected = false; }

            r.Selected = r.Error == null && !r.Duplicate;
            results.Add(r);
        }
        return results;
    }

    public static string FieldLabel(string field) => field switch
    {
        "companyName" => "公司名称",
        "name" => "项目名",
        "sector" => "赛道",
        "round" => "轮次",
        "raiseAmount" => "融资金额",
        "valuation" => "投前估值",
        "amountUnit" => "金额单位",
        "ownerName" => "负责人",
        "team" => "投资归属",
        "oneLinerOpinion" => "一句话观点",
        "description" => "描述",
        _ => field,
    };

    /// <summary>把一行解析结果变成项目字段值。</summary>
    public static Project ToProject(RowResult row, string actor, string template, string stage)
    {
        double Num(string f) => double.TryParse(row.Values.GetValueOrDefault(f, ""), out var v) ? v : 0;
        var p = new Project
        {
            Name = row.Name,
            CompanyName = row.CompanyName,
            Sector = row.Values.GetValueOrDefault("sector", ""),
            Round = row.Values.GetValueOrDefault("round", ""),
            RaiseAmount = Num("raiseAmount"),
            Valuation = Num("valuation"),
            AmountUnit = string.IsNullOrWhiteSpace(row.Values.GetValueOrDefault("amountUnit", "")) ? "万元" : row.Values.GetValueOrDefault("amountUnit", ""),
            OwnerName = row.Values.GetValueOrDefault("ownerName", ""),
            Team = row.Values.GetValueOrDefault("team", ""),
            OneLinerOpinion = row.Values.GetValueOrDefault("oneLinerOpinion", ""),
            Description = row.Values.GetValueOrDefault("description", ""),
            Template = template,
            Stage = stage,
            CreatedBy = actor,
            CreatedAt = DateTimeOffset.Now,
            UpdatedAt = DateTimeOffset.Now,
            Version = 1,
        };
        if (p.Name.Length == 0) p.Name = p.CompanyName;
        return p;
    }

    /// <summary>导入批次（用于「重跑不重复导入」与结果追溯）。</summary>
    public sealed class ImportBatch
    {
        public string Id { get; set; } = "";
        public string ProjectId { get; set; } = "";
        public string CreatedBy { get; set; } = "";
        public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
        /// <summary>已成功导入的行号（重跑时跳过）。</summary>
        public List<int> DoneRows { get; set; } = new();
    }
}
