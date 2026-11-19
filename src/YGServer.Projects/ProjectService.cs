using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using YGServer.Kernel;

namespace YGServer.Projects;

public sealed class ConflictException(string message) : Exception(message);
public sealed class NotFoundException(string message) : Exception(message);
public sealed class StageRejectedException(StageCheck check) : Exception("阶段推进被拒绝：" + string.Join("；", check.Reasons)) { public StageCheck Check { get; } = check; }

/// <summary>
/// 资料抽取：返回状态、平铺全文与**带坐标的片段**。
/// 平铺全文逐字节保持原样（FTS 与既有读取不受影响），片段提供可回跳的定位（PDF 页 / Word 段 / Excel 行 / PPT 页）。
/// </summary>
public interface IMaterialExtractor
{
    Task<MaterialExtraction> ExtractAsync(string path, string fileName, CancellationToken ct);
}

public sealed record ProgressSummary(string Template, string Stage, string StageLabel, int PipelineIndex, int PipelineTotal,
    int TasksDone, int TasksTotal, int TasksOverdue, int MilestonesDone, int MilestonesTotal, int MilestonesOverdue, int OpenBlockingRisks, int MaterialCount);

/// <summary>某个用户的项目领域服务。所有写入（人或 Agent）都经由此处，门槛、审计只实现一次。</summary>
public sealed class ProjectService
{
    public const string CProject = "project", CScreening = "screening", CIc = "ic", CMaterial = "material", CTask = "task",
        CMilestone = "milestone", CWorkLog = "worklog", CRisk = "risk", CReport = "report", CAudit = "audit", CTeam = "team",
        CWebCapture = "webcapture";

    private readonly IDocStore _docs;
    private readonly IFullText _fts;
    private readonly string _materialsRoot;
    private readonly IMaterialExtractor? _extractor;

    public ProjectService(IDocStore docs, IFullText fts, string materialsRoot, IMaterialExtractor? extractor = null)
    { _docs = docs; _fts = fts; _materialsRoot = materialsRoot; _extractor = extractor; Directory.CreateDirectory(materialsRoot); }

    private static string Iso(DateTimeOffset d) => d.UtcDateTime.ToString("yyyyMMddHHmmssfff");

    // ===== 项目 =====
    public IReadOnlyList<Project> ListProjects() => _docs.List<Project>(CProject, limit: 2000, descending: true);
    public Project? Find(string id) => _docs.Get<Project>(CProject, id);
    public Project Require(string id) => Find(id) ?? throw new NotFoundException("项目不存在");

    public Project Create(Project p, string actor)
    {
        if (string.IsNullOrWhiteSpace(p.Name)) throw new ArgumentException("项目名称不能为空");
        p.Id = Guid.NewGuid().ToString(); p.CreatedBy = actor; p.CreatedAt = p.UpdatedAt = DateTimeOffset.UtcNow; p.Version = 1;
        if (p.Template == "general") { if (Array.IndexOf(GeneralWorkflow.Statuses, p.Stage) < 0) p.Stage = "planning"; }
        else { p.Template = "venture-standard"; p.Stage = Stages.Sourcing; }
        Trim(p);
        _docs.Put(CProject, p.Id, p, null, p.Stage, Iso(p.UpdatedAt));
        Audit(p.Id, actor, "project.create", "Project", p.Id, $"创建项目「{p.Name}」");
        return p;
    }

    public Project Update(string id, Action<Project> change, int? expectedVersion, string actor, string? summary = null)
    {
        // 「读版本 → 比较 → 写」整体放进**同一个数据库事务**：文档存储只有 Get/Put 两个原语，
        // 没有「UPDATE ... WHERE version = ?」这种条件更新，事务内的写锁与读-改-写同锁，效果等价于 CAS：
        // 并发请求只可能有一个拿到期望版本并写入，后一个必然读到新版本并被判为冲突（不会丢更新）。
        //
        // 为什么不再叠加一把「项目锁」（0.14.1 之前是 lock (LockOf(id))）：
        // 事务本身已持有该库的写锁，再叠一把项目锁，就会和「事务 → 项目锁」这类路径形成**锁序反转**：
        //   路径 A（要素落地 Apply）：持 user.db 事务锁 → 要项目锁
        //   路径 B（本方法）：        持项目锁 → 要 user.db 锁
        // 两把锁是不同的监视器对象、互不可重入且无超时，并发时直接死锁（两个请求线程永久挂住，
        // 并连带阻塞该用户整库的其它写入）。统一只用事务这一把锁后，逆序在结构上不可能发生，
        // 原子性反而更强：中途异常会整体回滚，不会留下「字段改了、要素卡没改」的中间态。
        return _docs.Tx(() =>
        {
            var p = Require(id);
            if (expectedVersion is int v && v != p.Version) throw new ConflictException($"项目已被修改（当前版本 {p.Version}），请刷新后重试");
            var stage = p.Stage; var template = p.Template;
            change(p);
            p.Stage = stage; p.Template = template;
            Trim(p);
            p.Version++; p.UpdatedAt = DateTimeOffset.UtcNow;
            _docs.Put(CProject, p.Id, p, null, p.Stage, Iso(p.UpdatedAt));
            Audit(id, actor, "project.update", "Project", id, summary ?? "更新项目字段");
            return p;
        });
    }

    /// <summary>
    /// 项目级锁（按项目 id）—— **0.14.1 已移除**。
    ///
    /// 原来在数据库事务之外再叠一把项目锁，会与「事务 → 项目锁」的路径形成锁序反转：
    ///   路径 A（要素落地 Apply）：持 user.db 事务锁 → 要项目锁
    ///   路径 B（Update/Delete/ChangeStage）：持项目锁 → 要 user.db 锁
    /// 两把锁是不同监视器对象、互不可重入且无超时，并发时直接死锁。
    /// 现在项目级互等一律交给数据库事务的写锁，全局只剩一把锁，逆序无从发生。
    /// </summary>
    private static readonly ConcurrentDictionary<string, object> ProjectLocks = new();
    private static object LockOf(string id) => ProjectLocks.GetOrAdd(id, _ => new object());

    private static void Trim(Project p)
    {
        p.SupportPoints = p.SupportPoints.Where(x => !string.IsNullOrWhiteSpace(x)).Take(3).ToList();
        p.OpposePoints = p.OpposePoints.Where(x => !string.IsNullOrWhiteSpace(x)).Take(3).ToList();
        if (Array.IndexOf(Templates.AmountUnits, p.AmountUnit) < 0) p.AmountUnit = "万元";
    }

    public void Delete(string id, string actor)
    {
        // 整个删除放进一个事务：与 Update 同理，不再叠加项目锁（避免锁序反转）。
        // 顺带的好处是中途异常会整体回滚，不会留下「资料删了、项目还在」的中间态。
        _docs.Tx(() =>
        {
            Require(id);
            foreach (var m in _docs.List<Material>(CMaterial, id)) { _fts.Remove("material", m.Id); _docs.Delete("mattext", m.Id); }
            foreach (var w in _docs.List<WorkLog>(CWorkLog, id)) _fts.Remove("worklog", w.Id);
            foreach (var c in new[] { CScreening, CIc, CMaterial, CTask, CMilestone, CWorkLog, CRisk, CReport, CAudit }) _docs.DeleteWhere(c, id);
            _docs.Delete(CProject, id);
            var dir = Path.Combine(_materialsRoot, id); if (Directory.Exists(dir)) Directory.Delete(dir, true);
            Audit(id, actor, "project.delete", "Project", id, "删除项目");
            return 0;
        });
    }

    // ===== 阶段 =====
    public ProjectData Data(string id) => new()
    {
        Risks = _docs.List<RiskFlag>(CRisk, id).ToList(), Screenings = _docs.List<ScreeningNote>(CScreening, id).ToList(),
        IcResolutions = _docs.List<ICResolution>(CIc, id).ToList(), Materials = _docs.List<Material>(CMaterial, id).ToList(),
        Tasks = _docs.List<ProjTask>(CTask, id).ToList(),
    };

    public StageCheck CheckStage(string id, string to, string reason = "") { var p = Require(id); return StageGates.Evaluate(p, to, reason, Data(id)); }

    public Project ChangeStage(string id, string to, string reason, int? expectedVersion, string actor, string? runId = null)
    {
        // 阶段推进同样走事务临界区：否则「读版本 → 校验门槛 → 写」之间会被并发请求插队（丢更新 + 门槛校验形同虚设）
        // 不再叠加项目锁，理由同 Update（避免锁序反转）。
        return _docs.Tx(() =>
        {
            var p = Require(id);
            if (expectedVersion is int v && v != p.Version) throw new ConflictException($"项目已被修改（当前版本 {p.Version}），请刷新后重试");
            var check = StageGates.Evaluate(p, to, reason, Data(id));
            if (!check.Allowed) throw new StageRejectedException(check);
            var from = p.Stage;
            p.Stage = to; if (!string.IsNullOrWhiteSpace(reason)) p.StageNote = reason;
            p.Version++; p.UpdatedAt = DateTimeOffset.UtcNow;
            _docs.Put(CProject, p.Id, p, null, p.Stage, Iso(p.UpdatedAt));
            Audit(id, actor, "project.stage", "Project", id, $"{Stages.Label(from)} → {Stages.Label(to)}" + (string.IsNullOrWhiteSpace(reason) ? "" : $"；原因：{reason}"), runId);
            return p;
        });
    }

    public IEnumerable<string> AvailableTargets(string id)
    {
        var p = Require(id);
        return p.Template == "general" ? GeneralWorkflow.Statuses.Where(s => s != p.Stage) : VentureWorkflow.Targets(p.Stage).Distinct();
    }

    public ProgressSummary Progress(string id)
    {
        var p = Require(id); var d = Data(id);
        var ms = _docs.List<Milestone>(CMilestone, id);
        var idx = Array.IndexOf(Stages.Pipeline, p.Stage);
        return new(p.Template, p.Stage, Stages.Label(p.Stage), idx, Stages.Pipeline.Length,
            d.Tasks.Count(t => t.Status == "完成"), d.Tasks.Count(t => t.Status != "取消"), d.Tasks.Count(t => t.IsOverdue),
            ms.Count(m => m.Status == "已完成"), ms.Count, ms.Count(m => m.IsOverdue), d.Risks.Count(r => r.IsBlockingOpen), d.Materials.Count(m => !m.Deleted));
    }

    // ===== 子实体（通用 CRUD） =====
    public IReadOnlyList<T> List<T>(string coll, string projectId) where T : ChildEntity => _docs.List<T>(coll, projectId, descending: true);

    public T Save<T>(string coll, T e, string actor, string? runId = null, string? summary = null) where T : ChildEntity
    {
        Require(e.ProjectId);
        var existing = _docs.Get<T>(coll, e.Id);
        if (existing == null) { e.CreatedBy = actor; e.CreatedAt = DateTimeOffset.UtcNow; e.Version = 1; }
        else { if (existing.ProjectId != e.ProjectId) throw new NotFoundException("记录不存在"); e.Version = existing.Version + 1; e.CreatedBy = existing.CreatedBy; e.CreatedAt = existing.CreatedAt; }
        e.UpdatedAt = DateTimeOffset.UtcNow;
        _docs.Put(coll, e.Id, e, e.ProjectId, null, Iso(e.CreatedAt));
        if (e is WorkLog w) _fts.Index("worklog", w.Id, w.ProjectId, w.Title, w.Content);
        Audit(e.ProjectId, actor, $"{coll}.{(existing == null ? "create" : "update")}", typeof(T).Name, e.Id, summary ?? typeof(T).Name, runId);
        TouchProject(e.ProjectId);
        return e;
    }

    public T GetChild<T>(string coll, string projectId, string id) where T : ChildEntity
    {
        var e = _docs.Get<T>(coll, id);
        return e != null && e.ProjectId == projectId ? e : throw new NotFoundException("记录不存在");
    }

    public void DeleteChild<T>(string coll, string projectId, string id, string actor) where T : ChildEntity
    {
        GetChild<T>(coll, projectId, id);
        _docs.Delete(coll, id);
        if (coll == CWorkLog) _fts.Remove("worklog", id);
        Audit(projectId, actor, $"{coll}.delete", typeof(T).Name, id, "删除记录");
        TouchProject(projectId);
    }

    private void TouchProject(string id)
    {
        // 在事务内重新读一次再写：否则可能拿旧版本覆盖掉并发更新刚写入的内容。
        // 与 Update 同理，只用事务这一把锁。
        _docs.Tx(() =>
        {
            var p = Find(id); if (p == null) return 0;
            p.UpdatedAt = DateTimeOffset.UtcNow; _docs.Put(CProject, p.Id, p, null, p.Stage, Iso(p.UpdatedAt));
            return 0;
        });
    }

    public void Audit(string projectId, string actor, string action, string entityType, string entityId, string detail, string? runId = null)
    {
        var a = new AuditEvent { ProjectId = projectId, Actor = actor, Action = action, EntityType = entityType, EntityId = entityId, Detail = detail, RunId = runId, CreatedBy = actor };
        _docs.Put(CAudit, a.Id, a, projectId, null, Iso(a.CreatedAt));
    }

    public IReadOnlyList<AuditEvent> Activity(string projectId, int limit = 100) => _docs.List<AuditEvent>(CAudit, projectId, limit: limit, descending: true);

    public IReadOnlyList<ProjTask> GenerateDiligenceTasks(string projectId, string actor, IEnumerable<string>? areas = null)
    {
        var existing = _docs.List<ProjTask>(CTask, projectId).Select(t => t.Title).ToHashSet();
        var created = new List<ProjTask>();
        foreach (var (area, items) in Templates.DiligenceTemplate.Where(kv => areas == null || areas.Contains(kv.Key)))
            foreach (var title in items.Where(i => !existing.Contains(i)))
                created.Add(Save(CTask, new ProjTask { ProjectId = projectId, Area = area, Title = title }, actor));
        return created;
    }

    // ===== 资料库 =====
    public async Task<(Material material, bool duplicate)> AddMaterialAsync(string projectId, string fileName, Stream content, string category, string actor,
        string? newVersionOfGroup = null, bool allowDuplicate = false, CancellationToken ct = default)
    {
        Require(projectId);
        fileName = Path.GetFileName(fileName);
        if (string.IsNullOrWhiteSpace(fileName)) throw new ArgumentException("文件名无效");
        var dir = Path.Combine(_materialsRoot, projectId); Directory.CreateDirectory(dir);
        var staging = Path.Combine(dir, ".staging-" + Guid.NewGuid().ToString("N"));
        string sha; long size;
        await using (var fs = File.Create(staging))
        {
            using var h = SHA256.Create();
            await using var cs = new CryptoStream(fs, h, CryptoStreamMode.Write);
            await content.CopyToAsync(cs, ct); await cs.FlushFinalBlockAsync(ct);
            sha = Convert.ToHexString(h.Hash!).ToLowerInvariant(); size = fs.Length;
        }
        var dup = _docs.List<Material>(CMaterial, projectId).FirstOrDefault(m => !m.Deleted && m.Sha256 == sha);
        if (dup != null && !allowDuplicate) { File.Delete(staging); return (dup, true); }
        var rel = Path.Combine(projectId, sha);
        var final = Path.Combine(_materialsRoot, rel);
        if (File.Exists(final)) File.Delete(staging); else File.Move(staging, final);

        var all = _docs.List<Material>(CMaterial, projectId);
        var group = newVersionOfGroup ?? all.FirstOrDefault(m => !m.Deleted && string.Equals(m.FileName, fileName, StringComparison.OrdinalIgnoreCase))?.GroupId ?? Guid.NewGuid().ToString();
        var ver = all.Where(m => m.GroupId == group).Select(m => m.DocVersion).DefaultIfEmpty(0).Max() + 1;
        if (Array.IndexOf(Templates.MaterialCategories, category) < 0) category = "其他";
        var mat = new Material { ProjectId = projectId, Title = Path.GetFileNameWithoutExtension(fileName), FileName = fileName, Category = category, GroupId = group, DocVersion = ver, Sha256 = sha, Size = size, RelPath = rel, Mime = MimeOf(fileName) };
        Save(CMaterial, mat, actor, null, $"上传资料「{fileName}」v{ver}");
        return (mat, false);
    }

    /// <summary>后台抽取文本并建索引；更新抽取状态。</summary>
    public async Task ExtractAsync(string projectId, string materialId, CancellationToken ct = default)
    {
        var m = _docs.Get<Material>(CMaterial, materialId); if (m == null || m.ProjectId != projectId) return;
        var status = "failed"; var text = ""; var fragments = (IReadOnlyList<MaterialFragment>)Array.Empty<MaterialFragment>(); var locatorKind = "";
        try
        {
            if (_extractor == null) status = "ocr_unavailable";
            else
            {
                var ex = await _extractor.ExtractAsync(Path.Combine(_materialsRoot, m.RelPath), m.FileName, ct);
                status = ex.Status; text = ex.Text; fragments = ex.Fragments; locatorKind = ex.LocatorKind;
            }
        }
        catch { status = "failed"; }
        m.ExtractStatus = status; m.ExtractedChars = text.Length; m.LocatorKind = locatorKind;
        _docs.Put(CMaterial, m.Id, m, m.ProjectId, null, Iso(m.CreatedAt));
        // 平铺全文逐字节保持原样（FTS 与既有读取不受影响），片段是增量字段
        if (text.Length > 0) { _docs.Put("mattext", m.Id, new MaterialText { Text = text, Fragments = fragments.ToList() }, m.ProjectId, null, Iso(m.CreatedAt)); _fts.Index("material", m.Id, m.ProjectId, m.Title + " " + m.FileName, text); }
    }

    public string? MaterialText(string materialId) => _docs.Get<MaterialText>("mattext", materialId)?.Text;

    /// <summary>资料的结构化片段（可回跳坐标）。旧资料没有片段时返回空列表——调用方须据此显式说明「无定位」，不得静默假装有坐标。</summary>
    public IReadOnlyList<MaterialFragment> MaterialFragments(string materialId)
        => _docs.Get<MaterialText>("mattext", materialId)?.Fragments ?? (IReadOnlyList<MaterialFragment>)Array.Empty<MaterialFragment>();

    /// <summary>写入一条网页采集快照（URL + 标题 + 抓取时间 + 状态 + 正文快照）。</summary>
    public WebCapture AddWebCapture(string projectId, WebCapture capture)
    {
        if (string.IsNullOrEmpty(capture.Id)) capture.Id = Guid.NewGuid().ToString("N");
        if (string.IsNullOrEmpty(capture.FetchedAt)) capture.FetchedAt = DateTimeOffset.UtcNow.ToString("O");
        _docs.Put(CWebCapture, capture.Id, capture, string.IsNullOrEmpty(projectId) ? null : projectId, null, Iso(DateTimeOffset.UtcNow));
        return capture;
    }

    /// <summary>列出项目的网页采集快照（按抓取时间倒序）。</summary>
    public IReadOnlyList<WebCapture> WebCaptures(string projectId, int limit = 200)
        => _docs.List<WebCapture>(CWebCapture, projectId, limit: limit, descending: true);

    /// <summary>按 id 取网页采集快照。</summary>
    public WebCapture? FindWebCapture(string id) => _docs.Get<WebCapture>(CWebCapture, id);

    /// <summary>按 id 找资料（不校验项目归属，调用方自行校验）。检索命中回填文件名/版本时用。</summary>
    public Material? FindMaterial(string materialId) => _docs.Get<Material>(CMaterial, materialId);

    public Stream OpenMaterial(string projectId, string materialId)
    {
        var m = GetChild<Material>(CMaterial, projectId, materialId);
        return File.OpenRead(Path.Combine(_materialsRoot, m.RelPath));
    }

    public void SoftDeleteMaterial(string projectId, string id, string actor)
    {
        var m = GetChild<Material>(CMaterial, projectId, id);
        m.Deleted = true; Save(CMaterial, m, actor, null, $"删除资料「{m.FileName}」");
        _fts.Remove("material", id);
    }

    public IReadOnlyList<(string category, int count)> MissingCategoryCheck(string projectId)
    {
        var have = _docs.List<Material>(CMaterial, projectId).Where(m => !m.Deleted).GroupBy(m => m.Category).ToDictionary(g => g.Key, g => g.Count());
        return Templates.MaterialCategories.Where(c => c != "其他" && c != "交易文件").Select(c => (c, have.GetValueOrDefault(c))).ToList();
    }

    public IReadOnlyList<TextHit> Search(string q, string? projectId = null, int limit = 20) => _fts.Query(q, projectId, null, limit);

    private static string MimeOf(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".pdf" => "application/pdf", ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        ".txt" or ".md" => "text/plain", ".csv" => "text/csv", ".html" => "text/html", ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", _ => "application/octet-stream",
    };

    // ===== 快照 / 报告 =====
    public const int SnapshotBudget = 30000, DocTotalBudget = 24000, DocPerDocBudget = 3000;

    /// <summary>项目现场快照（源自 AgentOpsService.dealSnapshot）。资料按有文本的顺序编号 [s1] [s2]…</summary>
    public string Snapshot(string id, string focusQuery = "")
    {
        var p = Require(id); var d = Data(id); var prog = Progress(id);
        var sb = new StringBuilder();
        sb.AppendLine($"项目：{p.Name}（模板 {p.Template}；阶段 {Stages.Label(p.Stage)}；优先级 {p.Priority}）");
        sb.AppendLine($"公司：{p.CompanyName}｜赛道：{p.Sector}｜轮次：{p.Round}｜融资额 {p.RaiseAmount}{p.AmountUnit}｜估值 {p.Valuation}{p.AmountUnit}｜负责人：{p.OwnerName}｜团队：{p.Team}");
        sb.AppendLine($"一句话观点：{p.OneLinerOpinion}");
        sb.AppendLine("支持论据：" + string.Join("；", p.SupportPoints)); sb.AppendLine("反对理由：" + string.Join("；", p.OpposePoints));
        sb.AppendLine($"下一步：{p.NextStep}" + (p.NextStepDue is { } nd ? $"（{nd:yyyy-MM-dd}）" : "")); sb.AppendLine($"阶段备注：{p.StageNote}");
        sb.AppendLine($"进度：任务 {prog.TasksDone}/{prog.TasksTotal}（逾期 {prog.TasksOverdue}）；里程碑 {prog.MilestonesDone}/{prog.MilestonesTotal}；未处理阻断红旗 {prog.OpenBlockingRisks}；资料 {prog.MaterialCount} 份");
        var next = AvailableTargets(id).ToList();
        if (next.Count > 0)
        {
            sb.AppendLine("可推进的下一阶段与门槛：");
            foreach (var t in next.Take(4)) { var c = StageGates.Evaluate(p, t, "x", d); sb.AppendLine($"- {Stages.Label(t)}：{(c.Allowed ? "门槛已满足" : string.Join("；", c.Reasons))}"); }
        }
        foreach (var r in d.Risks.Where(r => r.Status == "未处理")) sb.AppendLine($"[红旗/{r.Severity}/{r.Category}] {r.Description}");
        foreach (var t in d.Tasks.Where(t => t.Status is not ("完成" or "取消")).Take(15)) sb.AppendLine($"[任务/{t.Priority}/{t.Status}] {t.Title}" + (t.DueDate is { } dd ? $"（{dd:yyyy-MM-dd}）" : ""));
        foreach (var s in d.Screenings.Take(3)) sb.AppendLine($"[初筛] {s.Outcome}：{s.Reason}");
        foreach (var r in d.IcResolutions.Take(3)) sb.AppendLine($"[投委会] {r.Outcome} {r.Date:yyyy-MM-dd} {r.Conditions}");
        sb.AppendLine("资料清单：");
        var n = 0; var docBudget = DocTotalBudget; var excerpts = new StringBuilder();
        foreach (var m in d.Materials.Where(m => !m.Deleted).OrderBy(m => m.CreatedAt))
        {
            var text = MaterialText(m.Id);
            if (string.IsNullOrEmpty(text)) { sb.AppendLine($"- {m.FileName}（{m.Category}，v{m.DocVersion}，抽取状态 {m.ExtractStatus}）"); continue; }
            n++; sb.AppendLine($"- [s{n}] {m.FileName}（{m.Category}，v{m.DocVersion}）");
            if (docBudget <= 0) continue;
            var ex = RelevantExcerpt(text, focusQuery, Math.Min(DocPerDocBudget, docBudget)); docBudget -= ex.Length;
            excerpts.AppendLine($"\n[s{n}] {m.FileName} 摘录：\n{ex}");
        }
        sb.Append(excerpts);
        var s0 = sb.ToString();
        return s0.Length > SnapshotBudget ? s0[..SnapshotBudget] + "\n…（快照已截断）" : s0;
    }

    public static string RelevantExcerpt(string text, string query, int max)
    {
        if (text.Length <= max) return text.Trim();
        var toks = YGServer.Kernel.SearchTrafficGuard.Tokens(query).Where(t => t.Length > 0).ToList();
        if (toks.Count == 0) return text[..max].Trim();
        var best = 0; var bestScore = -1; var step = Math.Max(200, max / 3);
        for (var i = 0; i < text.Length; i += step)
        {
            var seg = text.Substring(i, Math.Min(max, text.Length - i));
            var score = toks.Count(t => seg.Contains(t, StringComparison.OrdinalIgnoreCase));
            if (score > bestScore) { bestScore = score; best = i; }
        }
        return text.Substring(best, Math.Min(max, text.Length - best)).Trim();
    }

    public Report GenerateReport(string id, string actor, string? runId = null)
    {
        var p = Require(id); var d = Data(id); var prog = Progress(id);
        var ms = _docs.List<Milestone>(CMilestone, id); var logs = _docs.List<WorkLog>(CWorkLog, id, limit: 10, descending: true);
        var risks = new List<string>(); var recs = new List<string>();
        foreach (var r in d.Risks.Where(r => r.IsBlockingOpen)) { risks.Add($"阻断类红旗未处理（{r.Category}）：{r.Description}"); recs.Add($"优先处理红旗「{r.Category}」后再推进阶段"); }
        foreach (var t in d.Tasks.Where(t => t.IsOverdue)) { risks.Add($"任务逾期：{t.Title}"); }
        if (prog.TasksOverdue > 0) recs.Add($"清理 {prog.TasksOverdue} 项逾期任务，或调整截止日期");
        foreach (var m in ms.Where(m => m.IsOverdue)) risks.Add($"里程碑逾期：{m.Title}");
        if (p.Template != "general") foreach (var t in AvailableTargets(id).Take(1)) { var c = StageGates.Evaluate(p, t, "x", d); if (!c.Allowed) recs.AddRange(c.Reasons.Select(x => $"推进至「{Stages.Label(t)}」尚缺：{x}")); }
        var sb = new StringBuilder();
        sb.AppendLine($"# {p.Name} 项目进展报告").AppendLine($"生成时间：{DateTimeOffset.Now:yyyy-MM-dd HH:mm}　阶段：{Stages.Label(p.Stage)}　负责人：{p.OwnerName}\n");
        sb.AppendLine("## 概览").AppendLine($"- 公司：{p.CompanyName}；赛道：{p.Sector}；轮次：{p.Round}").AppendLine($"- 一句话观点：{p.OneLinerOpinion}").AppendLine($"- 下一步：{p.NextStep}");
        sb.AppendLine("\n## 进度").AppendLine($"- 任务：{prog.TasksDone}/{prog.TasksTotal} 完成，逾期 {prog.TasksOverdue}").AppendLine($"- 里程碑：{prog.MilestonesDone}/{prog.MilestonesTotal} 完成，逾期 {prog.MilestonesOverdue}").AppendLine($"- 资料：{prog.MaterialCount} 份");
        sb.AppendLine("\n## 风险");  if (risks.Count == 0) sb.AppendLine("- 暂无"); foreach (var r in risks) sb.AppendLine("- " + r);
        sb.AppendLine("\n## 建议"); if (recs.Count == 0) sb.AppendLine("- 暂无"); foreach (var r in recs) sb.AppendLine("- " + r);
        sb.AppendLine("\n## 最近工作日志"); if (logs.Count == 0) sb.AppendLine("- 暂无"); foreach (var l in logs) sb.AppendLine($"- {l.CreatedAt:MM-dd} {l.Title}（{(l.Source == "agent" ? "Agent" : "人工")}）");
        var rep = new Report
        {
            ProjectId = id, Title = $"{p.Name} 进展报告 {DateTime.Now:yyyy-MM-dd}", Content = sb.ToString(), GeneratedBy = actor,
            Summary = $"阶段 {Stages.Label(p.Stage)}；任务 {prog.TasksDone}/{prog.TasksTotal}；风险 {risks.Count} 项",
            ProgressSnapshot = $"{prog.TasksDone}/{prog.TasksTotal}", Risks = risks, Recommendations = recs,
        };
        return Save(CReport, rep, actor, runId, "生成项目报告");
    }
}

