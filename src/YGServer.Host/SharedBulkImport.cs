using YGServer.Infrastructure;
using YGServer.Projects;

namespace YGServer.Host;

/// <summary>
/// 台账批量导入的落库侧（0.9.1）。
///
/// 流程：**预览 → 人工勾选 → 落库**。
/// - 预览只解析不写库：给出列映射建议、逐行的错误与重复标记；
/// - 落库逐行进行，一行失败不影响其它行，失败行带原因；
/// - **重跑不重复导入**：批次里已成功的行再次导入时按「已存在」处理，不产生第二份项目。
/// </summary>
public sealed class SharedBulkImport
{
    /// <summary>项目库里的集合名（导入批次）。</summary>
    public const string CBatch = "importbatch";

    private readonly ProjectAccess _access;
    private readonly SharedStores _shared;

    public SharedBulkImport(ProjectAccess access, SharedStores shared) { _access = access; _shared = shared; }

    private SqliteDb Db(string projectId) => _shared.Project(projectId);
    private static string Pid(string projectId) => SharedStores.SafeProjectId(projectId);

    /// <summary>该库里已有的「公司名|项目名」，用于重复检测。</summary>
    private HashSet<string> ExistingNames(string projectId)
    {
        var svc = _access.SharedService(projectId);
        if (svc == null) return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return svc.ListProjects()
            .Select(p => (p.CompanyName + "|" + p.Name).Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 预览：解析表头与逐行结果，**不落库**。
    /// </summary>
    /// <param name="mappingOverride">用户手动指定的「字段 → 表头名」覆盖（可为空）。</param>
    public (BulkImportService.HeaderMap Map, List<BulkImportService.RowResult> Rows) Preview(
        string projectId, IReadOnlyList<string> headers, IReadOnlyList<List<string>> rows,
        Dictionary<string, string>? mappingOverride = null)
    {
        var map = BulkImportService.MapHeaders(headers);
        if (mappingOverride != null)
            foreach (var kv in mappingOverride)
                if (!string.IsNullOrWhiteSpace(kv.Value)) map.Mapping[kv.Key] = kv.Value;
        var results = BulkImportService.ParseRows(headers, rows, map, ExistingNames(projectId));
        return (map, results);
    }

    /// <summary>
    /// 落库：逐行导入项目。返回每行的结果（已导入 / 已存在 / 失败 / 未勾选）。
    /// </summary>
    /// <param name="batchId">批次 ID：同批重跑时已成功的行不会被重复导入。</param>
    /// <param name="duplicateMode">重复行的处理：skip（跳过，默认）/ import（仍然导入）。</param>
    public List<BulkImportService.RowResult> Apply(string projectId, List<BulkImportService.RowResult> rows,
        string batchId, string template, string stage, string actor, string duplicateMode = "skip")
    {
        var db = Db(projectId);
        var pid = Pid(projectId);
        var svc = _access.SharedService(projectId);
        if (svc == null) throw new NotFoundException("共享项目不存在");

        var batch = db.Get<BulkImportService.ImportBatch>(CBatch, batchId);
        if (batch == null)
        {
            batch = new BulkImportService.ImportBatch { Id = batchId, ProjectId = pid, CreatedBy = actor, CreatedAt = DateTimeOffset.Now };
        }

        var results = new List<BulkImportService.RowResult>();
        foreach (var row in rows)
        {
            // 顺序很重要：**有错的行先报失败**（给出原因），再判未勾选 ——
            // 否则用户看到一堆「未勾选」，不知道到底哪些行是真有毛病。
            if (!string.IsNullOrEmpty(row.Error)) { row.Outcome = "failed"; row.Message = row.Error; results.Add(row); continue; }
            // 未勾选
            if (!row.Selected) { row.Outcome = "skipped"; row.Message = "未勾选"; results.Add(row); continue; }
            // 本批已成功过 → 重跑不重复导入
            if (batch.DoneRows.Contains(row.RowNumber)) { row.Outcome = "exists"; row.Message = "本批已导入（重跑跳过）"; results.Add(row); continue; }
            // 重复处理
            if (row.Duplicate && duplicateMode != "import") { row.Outcome = "exists"; row.Message = "与已有项目重复，已跳过"; results.Add(row); continue; }

            try
            {
                var p = BulkImportService.ToProject(row, actor, template, stage);
                var saved = svc.Create(p, actor);
                row.Outcome = "imported";
                row.ProjectId = saved.Id;
                row.Message = "已导入";
                batch.DoneRows.Add(row.RowNumber);
            }
            catch (Exception e)
            {
                row.Outcome = "failed";
                row.Message = "导入失败：" + e.Message;
            }
            results.Add(row);
        }

        db.Put(CBatch, batch.Id, batch, pid, actor, DateTimeOffset.Now.ToString("yyyyMMddHHmmssfff"));
        return results;
    }

    /// <summary>取导入批次（用于界面显示「已导入 N 行，重跑会跳过」）。</summary>
    public BulkImportService.ImportBatch? Batch(string projectId, string batchId)
        => Db(projectId).Get<BulkImportService.ImportBatch>(CBatch, batchId);

    /// <summary>导入模板（CSV，逗号分隔，带 BOM 便于 Excel 打开）。</summary>
    public static byte[] TemplateCsv()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(string.Join(",", BulkImportService.TemplateHeaders));
        sb.AppendLine("示例公司,示例项目,企业软件,A轮,3000,20000,万元,张三,投研一部,一句话观点示例,项目描述示例");
        return new System.Text.UTF8Encoding(true).GetBytes(sb.ToString());
    }
}
