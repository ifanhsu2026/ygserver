using System.Text.Json;
using System.Text.Json.Nodes;
using DocumentFormat.OpenXml.Packaging;
using YGServer.Infrastructure;
using YGServer.Projects;

namespace YGServer.Host;

/// <summary>
/// Excel 台账批量导入的接口层（只落在**共享项目**里）。
///
/// 口径与 <c>ApiResearch.cs</c> / <c>ApiFollowUp.cs</c> 一致，不另起一套：
/// - **功能开关 → 403 feature_disabled**：共享项目没开就没有导入入口（RequireSharedProjects）；
/// - **项目不可见 → 404 not_found**：不区分「不存在」与「无权访问」，避免泄露项目是否存在；
/// - **参数不合法 → 400 bad_request**：接口层自己判；
///   服务层抛的 ArgumentException / ConflictException / NotFoundException 由 Program.cs 的全局异常处理
///   统一映射（400 / 409 / 404），本文件不重复包 try/catch。
///
/// 流程是**先预览、再落库**：
/// - <c>/import/preview</c>：上传 xlsx → 列映射建议 + 逐行的错误 / 重复标记，**不落库**；
/// - <c>/import/apply</c>：只导入人工勾选的行，**逐行成败互不影响**，失败行带原因，可单独重跑。
///
/// 一条纪律：**客户端传来的「无错误」「不重复」一律不信**。
/// 预览到落库之间库里可能已经多了一个同名项目，所以 apply 必须用**当前库里的项目名**重算重复与校验，
/// 否则改一下请求体就能凭空造出一堆重复项目。
/// </summary>
public static partial class Api
{
    /// <summary>导入文件大小上限 20MB（台账是几百行的小表，超了基本是传错了文件）。</summary>
    const long MaxImportBytes = 20L * 1024 * 1024;

    /// <summary>请求体上限：比文件上限宽 1MB，给 multipart 的边界与字段名留余量。</summary>
    const long MaxRequestBytes = MaxImportBytes + 1024 * 1024;

    /// <summary>单次落库的行数上限：逐行写库，再多就该分批导了。</summary>
    const int MaxApplyRows = 5000;

    /// <summary>
    /// 解析当前用户可见的**共享项目**。
    /// 导入只落在共享项目里（个人项目没有成员关系，也没有共享库），
    /// 个人项目一律按「不可见」处理 → 404，不给「项目存在但用不了」这种半截信息。
    /// 返回规范化后的项目 ID；不可见返回 null → 调用方回 404。
    /// </summary>
    static string? ResolveBulkImportProject(HttpContext c, string id)
    {
        var access = c.Svc<ProjectAccess>();
        var res = access.Resolve(c, id);
        if (res == null || !res.Shared) return null;
        var meta = res.Meta;
        if (meta == null) return null;
        return meta.ProjectId;
    }

    static void MapBulkImport(RouteGroupBuilder g)
    {
        // ==================== Excel 台账批量导入：预览 / 落库 / 模板 ====================

        // ---------- 预览：上传 xlsx → 列映射建议 + 逐行预览（不落库）----------

        g.MapPost("/shared-projects/{id}/import/preview", async (HttpContext c, string id) =>
        {
            if (RequireSharedProjects(c) is { } r0) return r0;
            var projectId = ResolveBulkImportProject(c, id);
            if (projectId == null) return Err(404, "not_found", "项目不存在或无权访问");

            // 请求体大小先判：表单读进来之前就拒掉超大请求，
            // 不然本项目就等于沿用了全局的 2GB 上限（那是给资料上传用的，不是给台账用的）。
            if (c.Request.ContentLength is long len && len > MaxRequestBytes)
                return Err(400, "bad_request", "文件过大（上限 20MB）");
            // **chunked 请求没有 Content-Length**，上面的判断会整段跳过 → 先把本端点的
            // 请求体上限收紧到 21MB，Kestrel 在**读取过程中**就会拦下来，
            // 而不是等 256MB 全部落盘后再判（那样单请求就能占满磁盘/临时目录）。
            var sizeFeature = c.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
            if (sizeFeature is { IsReadOnly: false }) sizeFeature.MaxRequestBodySize = MaxRequestBytes;
            if (!c.Request.HasFormContentType)
                return Err(400, "bad_request", "请以 multipart/form-data 上传 Excel 文件（表单字段名 file）");

            IFormCollection form;
            try { form = await c.Request.ReadFormAsync(c.RequestAborted); }
            catch (InvalidDataException) { return Err(400, "bad_request", "上传内容过大或格式不正确"); }
            catch (IOException) { return Err(400, "bad_request", "上传内容读取失败"); }

            var file = form.Files["file"];
            if (file == null) return Err(400, "bad_request", "缺少上传文件（表单字段名 file）");
            if (file.Length > MaxImportBytes) return Err(400, "bad_request", "文件过大（上限 20MB）");

            // 可选的列映射覆盖：JSON 字符串「字段 → 表头名」。人工指定的列优先于自动建议。
            Dictionary<string, string>? mapping = null;
            var mappingRaw = form["mapping"].ToString();
            if (!string.IsNullOrWhiteSpace(mappingRaw))
            {
                JsonNode? node;
                try { node = JsonNode.Parse(mappingRaw); }
                catch (JsonException) { return Err(400, "bad_request", "mapping 不是合法的 JSON"); }
                if (node is JsonObject mo)
                {
                    mapping = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var kv in mo) mapping[kv.Key] = Str(kv.Value) ?? "";
                }
                else return Err(400, "bad_request", "mapping 必须是 JSON 对象（字段 → 表头名）");
            }

            // 落地成临时文件再解析：OpenXML 读的是文件路径，不能直接喂流。
            var tmp = Path.Combine(Path.GetTempPath(), "ygserver-import-" + Guid.NewGuid().ToString("N") + ".xlsx");
            try
            {
                await using (var fs = File.Create(tmp)) await file.CopyToAsync(fs);
                var (headers, rows) = DocTools.XlsxGrid(tmp, MaxApplyRows);
                if (headers.Count == 0) return Err(400, "bad_request", "Excel 里没有读到表头行");
                if (rows.Count == 0) return Err(400, "bad_request", "Excel 里没有读到数据行");
                // 预览与落库用同一个行数上限（MaxApplyRows）：否则「预览能过、落库超限」，
                // 而且百万行预览会把百万个 RowResult 一次性序列化进响应，内存和响应体一起爆。
                if (rows.Count > MaxApplyRows)
                    return Err(400, "bad_request", $"台账行数超过单次上限 {MaxApplyRows} 行，请拆分后再导入");
                var (map, parsed) = c.Svc<SharedBulkImport>().Preview(projectId, headers, rows, mapping);
                return Results.Ok(new { map, rows = parsed });
            }
            catch (InvalidOperationException e)
            {
                // 解析规模超限（zip bomb / 行数过多）：这是**用户文件太大**的问题，回 400 并说清原因。
                return Err(400, "bad_request", e.Message);
            }
            catch (Exception e) when (e is OpenXmlPackageException or System.IO.FileFormatException
                                         or System.Xml.XmlException
                                         or InvalidDataException or NullReferenceException)
            {
                // 解析失败是**用户文件的问题**（不是 xlsx / 文件已损坏），回 400 而不是 500。
                // NullReferenceException 也在这里兜住：损坏的 xlsx 可能让解析器拿到空的 WorkbookPart。
                return Err(400, "bad_request", "Excel 文件无法解析，请确认是有效的 .xlsx 文件");
            }
            finally
            {
                // 临时文件用完即删：台账里是客户的未公开数据，不能留在临时目录里等人来清。
                try { File.Delete(tmp); } catch { }
            }
        });

        // ---------- 落库：按人工勾选的行写入项目 ----------

        g.MapPost("/shared-projects/{id}/import/apply", (HttpContext c, string id, JsonObject body) =>
        {
            if (RequireSharedProjects(c) is { } r0) return r0;
            var projectId = ResolveBulkImportProject(c, id);
            if (projectId == null) return Err(404, "not_found", "项目不存在或无权访问");

            // 批次号必填：重跑靠它保证「同一批不重复导入」，服务端代生成会让重试变成重复落库。
            var batchId = (Str(body["batchId"]) ?? "").Trim();
            if (batchId.Length == 0) return Err(400, "bad_request", "必须带 batchId（重跑靠它保证不重复导入）");
            var template = (Str(body["template"]) ?? "venture-standard").Trim();
            if (template is not ("venture-standard" or "general"))
                return Err(400, "bad_request", "template 只能是 venture-standard / general");
            var stage = (Str(body["stage"]) ?? Stages.Sourcing).Trim();
            var duplicateMode = (Str(body["duplicateMode"]) ?? "skip").Trim();
            if (duplicateMode is not ("skip" or "import"))
                return Err(400, "bad_request", "duplicateMode 只能是 skip / import");

            if (body["rows"] is not JsonArray rowArr) return Err(400, "bad_request", "rows 必须是数组");
            if (rowArr.Count == 0) return Err(400, "bad_request", "rows 不能为空");
            if (rowArr.Count > MaxApplyRows) return Err(400, "bad_request", $"单次导入不能超过 {MaxApplyRows} 行");

            // 服务端重算校验与重复：客户端传来的 duplicate / error 一律不信。
            if (RebuildRows(c, projectId, rowArr, out var rebuilt) is { } perr) return perr;

            var results = c.Svc<SharedBulkImport>().Apply(projectId, rebuilt, batchId, template, stage, Actor(c), duplicateMode);
            return Results.Ok(new { rows = results });
        });

        // ---------- 模板 CSV ----------

        g.MapGet("/shared-projects/{id}/import/template", (HttpContext c, string id) =>
        {
            if (RequireSharedProjects(c) is { } r0) return r0;
            var projectId = ResolveBulkImportProject(c, id);
            if (projectId == null) return Err(404, "not_found", "项目不存在或无权访问");
            return Results.File(SharedBulkImport.TemplateCsv(), "text/csv; charset=utf-8", "YGServer-台账导入模板.csv");
        });
    }

    /// <summary>
    /// 把客户端传来的行还原成服务层的行结果，**并由服务端重算校验与重复**。
    ///
    /// 为什么不信客户端：
    /// - 客户端可以把 duplicate 改成 false 蒙混过关 → 重复必须用**当前库里**的项目名重算；
    /// - 客户端可以把 error 清空 → 必填与数值校验要重跑一遍。
    ///
    /// 重算复用 <c>SharedBulkImport.Preview</c>（同一套表头映射与校验规则），**不另抄一份规则**：
    /// 接口层再抄一遍，两处迟早漂移。做法是把每一行按「字段顺序」铺成一行单元格，
    /// 表头取默认映射里的表头名，于是每一列都会映射回它自己的字段，等于按字段把行喂回解析器。
    /// </summary>
    static IResult? RebuildRows(HttpContext c, string projectId, JsonArray rowArr, out List<BulkImportService.RowResult> rows)
    {
        rows = new();
        var pairs = BulkImportService.DefaultMapping;
        var headers = pairs.Select(p => p.Header).ToList();
        var fields = pairs.Select(p => p.Field).ToList();

        var grid = new List<List<string>>();
        var meta = new List<(int RowNumber, bool Selected)>();
        var seen = new HashSet<int>();

        foreach (var node in rowArr)
        {
            if (node is not JsonObject o) return Err(400, "bad_request", "rows 里每一项必须是对象");
            var rowNumber = Int(o["rowNumber"]);
            if (rowNumber == null || rowNumber <= 0) return Err(400, "bad_request", "rowNumber 必须是正整数");
            // 行号重复会让批次的幂等记账串行（第二行会被当成第一行「本批已导入」而跳过），直接拒掉。
            if (!seen.Add(rowNumber.Value)) return Err(400, "bad_request", $"rowNumber {rowNumber} 重复（同一批次内行号必须唯一）");

            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            if (o["values"] is JsonObject vo)
                foreach (var kv in vo) values[kv.Key] = Str(kv.Value) ?? "";

            // 顶层 companyName / name 与 values 里的同名字段要一致：以 values 为准，顶层只作补充。
            var company = (Str(o["companyName"]) ?? values.GetValueOrDefault("companyName", "")).Trim();
            var name = (Str(o["name"]) ?? values.GetValueOrDefault("name", "")).Trim();
            values["companyName"] = company;
            values["name"] = name;

            grid.Add(fields.Select(f => values.GetValueOrDefault(f, "")).ToList());
            meta.Add((rowNumber.Value, Bool(o["selected"])));
        }

        // 用服务层的解析重算：表头取默认映射里的表头名，列顺序与默认映射一致，
        // 于是每一列都会映射回它自己的字段，等于按字段把行喂回解析器。
        var (_, parsed) = c.Svc<SharedBulkImport>().Preview(projectId, headers, grid, null);

        // ParseRows 给的行号是「网格第几行 + 2」，据此对回客户端那一行（空行会被静默跳过，对不上就补一条错误）。
        var byIndex = new Dictionary<int, BulkImportService.RowResult>();
        foreach (var p in parsed) byIndex[p.RowNumber - 2] = p;

        var outRows = new List<BulkImportService.RowResult>(meta.Count);
        var inBatch = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < meta.Count; i++)
        {
            var row = byIndex.TryGetValue(i, out var pr)
                ? pr
                : new BulkImportService.RowResult { Error = "缺少公司名称" };
            // 行号换成客户端看到的那一行（批次按行号记账，重跑要能对上）；
            // 勾选与否由人决定，服务端只重算错误与重复，不替人改选择。
            row.RowNumber = meta[i].RowNumber;
            row.Selected = meta[i].Selected;

            // 同一份台账里出现两行完全相同的「公司名 + 项目名」：第二行是数据错误。
            // 库里此刻还没有它，所以「与已有项目重复」查不出来，直接导入就会造出两个一模一样的项目。
            var key = (row.CompanyName + "|" + row.Name).Trim();
            if (row.Error == null && !row.Duplicate && !inBatch.Add(key))
                row.Error = "本次导入里已有相同的公司名与项目名";

            outRows.Add(row);
        }
        rows = outRows;
        return null;
    }

    /// <summary>取布尔字段；字符串 "true" 也认（Agent 侧常把布尔当字符串传）。</summary>
    static bool Bool(JsonNode? n)
    {
        if (n is not JsonValue v) return false;
        var k = v.GetValueKind();
        if (k == JsonValueKind.True) return true;
        if (k == JsonValueKind.False) return false;
        if (k == JsonValueKind.String && bool.TryParse(v.ToString(), out var b)) return b;
        return false;
    }
}
