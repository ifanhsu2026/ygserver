using System.Text.Json;
using System.Text.Json.Nodes;
using YGServer.Infrastructure;
using YGServer.Kernel;
using YGServer.Projects;

namespace YGServer.Host;

public static partial class Api
{
    /// <summary>
    /// 个人项目库（当前用户自己的库）。
    /// 只用于「创建个人项目」和「无项目范围的检索」这两类场景 ——
    /// 凡涉及**具体某个项目**的读写，一律走 <see cref="Scope"/> 按项目解析 + 校验成员资格。
    /// </summary>
    static ProjectService PersonalSvc(HttpContext c) => c.Svc<ProjectServices>().For(U(c).Id);

    /// <summary>
    /// 项目可见性判定的**唯一入口**（宿主层 ProjectAccess）。
    /// - 返回 null = 不可见（调用方回 404，不透露项目是否存在）；
    /// - 返回但角色不足 = 调用方回 403（见 <see cref="Reject"/>）。
    /// 共享总开关关闭时，共享项目一律**不可见**：功能没开 = 这类项目不存在。
    /// </summary>
    static ProjectAccessResult? Scope(HttpContext c, string projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId)) return null;
        var res = c.Svc<ProjectAccess>().Resolve(c, projectId);
        if (res == null) return null;
        // 共享总开关关闭 → 共享项目不可见（回 404，不透露它存在过）
        if (res.Shared && !c.Svc<SystemStore>().Settings().SharedProjectsEnabled) return null;
        return res;
    }

    /// <summary>
    /// 项目访问闸门：按项目解析 + 校验角色。
    /// 返回 null = 放行；非 null = 要回给调用方的错误响应。
    /// - **不可见** → 404 not_found（不区分「不存在」与「无权访问」，避免泄露项目是否存在）；
    /// - **角色不足** → 403 forbidden（团队长专属的操作）。
    /// </summary>
    static IResult? Reject(HttpContext c, string projectId, out ProjectAccessResult acc, bool leadOnly = false, string leadMsg = "只有项目团队长可以执行此操作")
    {
        acc = null!;
        var res = Scope(c, projectId);
        if (res == null) return ProjectNotFound();
        if (leadOnly && !res.IsLead) return Err(403, "forbidden", leadMsg);
        acc = res;
        return null;
    }

    /// <summary>不可见的统一 404：不区分「不存在」与「无权访问」，避免泄露项目是否存在。</summary>
    static IResult ProjectNotFound() => Err(404, "not_found", "项目不存在或无权访问");

    static string Actor(HttpContext c) => "user:" + U(c).Id;

    /// <summary>
    /// 定位种类 → 中文说明。界面据此显示「PDF 页码」之类的人话。
    /// 空串 = 旧资料（抽取于定位能力上线前），没有结构化定位，必须显式说明而不是假装有坐标。
    /// </summary>
    static string LocatorLabel(string? kind, string? extractStatus = null)
    {
        // 抽取还没跑完 / 跑不了 / 跑完了但没有结构化坐标，是三种不同状态，不能都写成「旧资料」
        if (!string.IsNullOrEmpty(kind)) return kind switch
        {
            "pdf_page" => "PDF 页码",
            "docx_para" => "Word 段落",
            "xlsx_row" => "Excel 行",
            "pptx_slide" => "PPT 幻灯片",
            "text_line" => "文本行号",
            _ => kind,
        };
        if (extractStatus is "pending") return "抽取中";
        if (extractStatus is "ocr_unavailable") return "需 OCR";
        if (extractStatus is "failed") return "抽取失败";
        return "无（旧资料）";
    }

    /// <summary>
    /// 资料 DTO：在 Material 原有字段之外**追加**定位字段（不改名、不删既有字段）。
    /// 先把整个实体序列化再补字段，避免手抄字段清单时漏字段或写错名字，
    /// 也保证将来 Material 加字段时这个 DTO 不会悄悄把它丢掉。
    /// </summary>
    static JsonObject MaterialDto(Material m)
    {
        var o = JsonSerializer.SerializeToNode(m, Json.Options)!.AsObject();
        o["locatorKind"] = JsonValue.Create(m.LocatorKind ?? "");
        o["locatorLabel"] = JsonValue.Create(LocatorLabel(m.LocatorKind, m.ExtractStatus));
        o["hasLocator"] = JsonValue.Create(!string.IsNullOrEmpty(m.LocatorKind));
        return o;
    }

    static readonly HashSet<string> ReadOnlyFields = new(StringComparer.OrdinalIgnoreCase) { "id", "projectId", "createdAt", "createdBy", "version", "updatedAt", "stage", "template", "templateVersion" };

    static T Merge<T>(T existing, JsonObject patch, params string[] extraReadonly) where T : class
    {
        var obj = JsonSerializer.SerializeToNode(existing, Json.Options)!.AsObject();
        foreach (var (k, v) in patch) { if (ReadOnlyFields.Contains(k) || extraReadonly.Contains(k, StringComparer.OrdinalIgnoreCase)) continue; obj[k] = v?.DeepClone(); }
        return obj.Deserialize<T>(Json.Options)!;
    }

    static T FromBody<T>(JsonObject body, string projectId) where T : ChildEntity
    {
        var o = (JsonObject)body.DeepClone(); foreach (var k in new[] { "id", "projectId", "createdAt", "createdBy", "version", "updatedAt" }) o.Remove(k);
        var e = o.Deserialize<T>(Json.Options) ?? throw new ArgumentException("请求体无效");
        e.Id = Guid.NewGuid().ToString(); e.ProjectId = projectId; return e;
    }

    static string? Validate(ChildEntity e) => e switch
    {
        ScreeningNote s when s.Outcome is not ("推进" or "观察" or "拒绝") => "初筛结论只能是 推进/观察/拒绝",
        ScreeningNote s when !ValidScreening(s) => "七维评分必须为 0–5，置信度与策略匹配必须为 0–1，且维度名称无效",
        ICResolution r when r.Outcome is not ("通过" or "条件通过" or "否决" or "暂缓") => "决议结果只能是 通过/条件通过/否决/暂缓",
        ProjTask t when string.IsNullOrWhiteSpace(t.Title) => "任务标题不能为空",
        ProjTask t when t.Priority is not ("紧急" or "高" or "普通" or "低") => "优先级只能是 紧急/高/普通/低",
        ProjTask t when t.Status is not ("待办" or "进行中" or "阻塞" or "完成" or "取消") => "任务状态无效",
        Milestone m when string.IsNullOrWhiteSpace(m.Title) => "里程碑名称不能为空",
        Milestone m when m.Status is not ("待开始" or "进行中" or "已完成" or "已逾期") => "里程碑状态无效",
        WorkLog w when string.IsNullOrWhiteSpace(w.Title) => "日志标题不能为空",
        RiskFlag r when string.IsNullOrWhiteSpace(r.Description) => "红旗描述不能为空",
        RiskFlag r when r.Severity is not ("严重" or "高" or "中" or "低") => "严重度无效",
        RiskFlag r when Array.IndexOf(RiskCategories.All, r.Category) < 0 => "红旗类别无效",
        RiskFlag r when r.Status is not ("未处理" or "已处理" or "已知悉接受") => "红旗状态无效",
        _ => null,
    };

    /// <summary>
    /// 子集合通用映射（任务 / 里程碑 / 工作日志 / 红旗 / 初筛 / 投委会决议）。
    /// 可见性一律**按项目解析**（不可见 → 404，不透露项目是否存在）。
    /// leadWrite=true 的集合（正式初筛结论、投委会决议）写入时还要**团队长权限**（403）：
    /// 研究成员只能提交建议，不能直接改写正式结论（产品方案 §2.2）。
    /// </summary>
    static void MapChild<T>(RouteGroupBuilder g, string route, string coll, bool leadWrite = false) where T : ChildEntity
    {
        g.MapGet($"/projects/{{pid}}/{route}", (HttpContext c, string pid) =>
        {
            if (Reject(c, pid, out var acc) is { } err) return err;
            return Results.Ok(acc.Service.List<T>(coll, pid));
        });
        g.MapPost($"/projects/{{pid}}/{route}", (HttpContext c, string pid, JsonObject body) =>
        {
            if (Reject(c, pid, out var acc, leadWrite, "只有项目团队长可以提交正式结论") is { } err) return err;
            var e = FromBody<T>(body, pid); if (Validate(e) is { } ve) return Err(400, "bad_request", ve);
            if (e is Milestone m && m.Status == "已完成") m.CompletedAt = DateTimeOffset.UtcNow;
            if (e is WorkLog w) { w.Source = "user"; w.RunId = null; }
            return Results.Ok(acc.Service.Save(coll, e, Actor(c)));
        });
        g.MapPut($"/projects/{{pid}}/{route}/{{id}}", (HttpContext c, string pid, string id, JsonObject body) =>
        {
            if (Reject(c, pid, out var acc, leadWrite, "只有项目团队长可以修改正式结论") is { } err) return err;
            var ps = acc.Service; var cur = ps.GetChild<T>(coll, pid, id);
            if (body["expectedVersion"] is JsonValue ev && ev.TryGetValue<int>(out var v) && v != cur.Version) throw new ConflictException($"记录已被修改（当前版本 {cur.Version}），请刷新后重试");
            var merged = Merge(cur, body, "expectedVersion"); merged.Id = id; merged.ProjectId = pid;
            if (Validate(merged) is { } ve) return Err(400, "bad_request", ve);
            if (merged is Milestone m) m.CompletedAt = m.Status == "已完成" ? (cur is Milestone om && om.CompletedAt != null ? om.CompletedAt : DateTimeOffset.UtcNow) : null;
            return Results.Ok(ps.Save(coll, merged, Actor(c)));
        });
        g.MapDelete($"/projects/{{pid}}/{route}/{{id}}", (HttpContext c, string pid, string id) =>
        {
            if (Reject(c, pid, out var acc, leadWrite, "只有项目团队长可以删除正式结论") is { } err) return err;
            acc.Service.DeleteChild<T>(coll, pid, id, Actor(c)); return Results.Ok(new { ok = true });
        });
    }

    /// <summary>项目详情 DTO。shared 字段标出这是不是共享项目（个人项目恒为 false）。</summary>
    static object ProjectDto(Project p, ProjectService ps, bool shared = false) => new { project = p, shared, stageLabel = Stages.Label(p.Stage), progress = ps.Progress(p.Id), targets = ps.AvailableTargets(p.Id).Select(t => new { stage = t, label = Stages.Label(t) }), missingCategories = p.Template == "general" ? null : ps.MissingCategoryCheck(p.Id).Where(x => x.count == 0).Select(x => x.category) };

    static void MapProjects(RouteGroupBuilder g, ServerPaths paths)
    {
        g.MapGet("/projects/meta", () => Results.Ok(new { stages = Stages.Pipeline.Select(s => new { stage = s, label = Stages.Label(s) }), branches = new[] { Stages.Observing, Stages.Rejected, Stages.Archived }.Select(s => new { stage = s, label = Stages.Label(s) }),
            generalStatuses = GeneralWorkflow.Statuses.Select(s => new { stage = s, label = Stages.Label(s) }), amountUnits = Templates.AmountUnits, materialCategories = Templates.MaterialCategories, riskCategories = RiskCategories.All, blockingCategories = RiskCategories.Blocking, diligenceAreas = Templates.DiligenceTemplate.Keys, templates = new[] { new { id = "venture-standard", name = "创投项目（标准版）" }, new { id = "general", name = "通用项目" } } }));

        // ---- 项目列表 ----
        // 个人项目 + 我参与的共享项目合并成一份列表（前端不再区分两个入口）。
        // shared 字段标出来源；共享总开关关闭时不返回共享项目（开关关闭 = 这类项目不存在）。
        g.MapGet("/projects", (HttpContext c) =>
        {
            var access = c.Svc<ProjectAccess>();
            var uid = U(c).Id;
            var sharedOn = c.Svc<SystemStore>().Settings().SharedProjectsEnabled;
            var items = new List<object>();
            foreach (var (svc, p) in access.ListVisible(uid))
            {
                var shared = access.IsShared(p.Id);
                if (shared && !sharedOn) continue;   // 总开关关闭：共享项目不出现
                var pr = svc.Progress(p.Id);
                // role：共享项目取项目内成员关系；个人项目本人即负责人（等价团队长）
                var role = shared ? (access.Member(p.Id, uid)?.Role ?? ProjectRoles.Member) : ProjectRoles.Lead;
                items.Add(new
                {
                    p.Id, p.Name, p.Template, p.Stage, stageLabel = Stages.Label(p.Stage), p.Priority, p.CompanyName, p.Sector, p.OwnerName, p.Team, p.Round, p.UpdatedAt, p.DueDate, p.Tags,
                    tasksDone = pr.TasksDone, tasksTotal = pr.TasksTotal, tasksOverdue = pr.TasksOverdue, blockingRisks = pr.OpenBlockingRisks,
                    shared, role,
                });
            }
            return Results.Ok(items);
        });
        // 新建项目：仍是**个人项目**（共享项目由管理端 /shared-projects 创建，那里要选团队与成员）。
        g.MapPost("/projects", (HttpContext c, JsonObject body) =>
        {
            var o = (JsonObject)body.DeepClone(); foreach (var k in new[] { "id", "stage", "createdAt", "createdBy", "version", "updatedAt" }) o.Remove(k);
            var p = o.Deserialize<Project>(Json.Options) ?? throw new ArgumentException("请求体无效");
            var stage = body["stage"]?.ToString(); if (p.Template == "general" && stage != null) p.Stage = stage;
            var svc = PersonalSvc(c);
            return Results.Ok(ProjectDto(svc.Create(p, Actor(c)), svc));
        });
        // ---- 项目详情 / 修改 / 删除 ----
        g.MapGet("/projects/{id}", (HttpContext c, string id) =>
        {
            if (Reject(c, id, out var acc) is { } err) return err;
            var p = acc.Service.Find(id); if (p == null) return ProjectNotFound();
            return Results.Ok(ProjectDto(p, acc.Service, acc.Shared));
        });
        g.MapPatch("/projects/{id}", (HttpContext c, string id, JsonObject body) =>
        {
            if (Reject(c, id, out var acc) is { } err) return err;
            var ps = acc.Service; int? ev = body["expectedVersion"] is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;
            var p = ps.Update(id, cur => { var m = Merge(cur, body, "expectedVersion"); CopyProject(m, cur); }, ev, Actor(c), "更新项目");
            return Results.Ok(ProjectDto(p, ps, acc.Shared));
        });
        g.MapDelete("/projects/{id}", (HttpContext c, string id) =>
        {
            if (Reject(c, id, out var acc) is { } err) return err;
            // 共享项目不走删除：删库会把全团队的数据连根拔起，而产品方案要求的是**归档**（管理端团队长操作，历史仍可回查）。
            if (acc.Shared) return Err(403, "forbidden", "共享项目不支持直接删除，请使用归档功能");
            if (c.Svc<ConversationService>().List(U(c).Id).Any(x => x.ProjectId == id) is var bound && bound) { foreach (var conv in c.Svc<ConversationService>().List(U(c).Id).Where(x => x.ProjectId == id)) { conv.ProjectId = null; c.Svc<ConversationService>().Save(U(c).Id, conv); } }
            acc.Service.Delete(id, Actor(c)); return Results.Ok(new { ok = true });
        });
        // ---- 阶段 ----
        // 阶段推进与阶段校验都是**团队长**专属（产品方案 §2.2：研究成员只能提交建议）。
        // 不可见 → 404；可见但角色不够 → 403。
        g.MapGet("/projects/{id}/stage/check", (HttpContext c, string id, string to, string? reason) =>
        {
            if (Reject(c, id, out var acc, leadOnly: true, "只有项目团队长可以校验阶段推进") is { } err) return err;
            var r = acc.Service.CheckStage(id, to, reason ?? "");
            return Results.Ok(new { allowed = r.Allowed, reasons = r.Reasons });
        });
        g.MapPost("/projects/{id}/stage", (HttpContext c, string id, StageBody b) =>
        {
            if (Reject(c, id, out var acc, leadOnly: true, "只有项目团队长可以推进阶段") is { } err) return err;
            var ps = acc.Service;
            return Results.Ok(ProjectDto(ps.ChangeStage(id, b.To ?? "", b.Reason ?? "", b.ExpectedVersion, Actor(c)), ps, acc.Shared));
        });
        g.MapGet("/projects/{id}/activity", (HttpContext c, string id) =>
        {
            if (Reject(c, id, out var acc) is { } err) return err;
            return Results.Ok(acc.Service.Activity(id));
        });
        g.MapGet("/projects/{id}/snapshot", (HttpContext c, string id, string? focus) =>
        {
            if (Reject(c, id, out var acc) is { } err) return err;
            return Results.Text(acc.Service.Snapshot(id, focus ?? ""));
        });

        MapChild<ProjTask>(g, "tasks", ProjectService.CTask);
        MapChild<Milestone>(g, "milestones", ProjectService.CMilestone);
        MapChild<WorkLog>(g, "worklogs", ProjectService.CWorkLog);
        MapChild<RiskFlag>(g, "risks", ProjectService.CRisk);
        // 初筛结论（正式结论）与投委会决议：产品方案 §2.2 归为**团队长审核项**，研究成员只能提交建议。
        MapChild<ScreeningNote>(g, "screening-notes", ProjectService.CScreening, leadWrite: true);
        MapChild<ICResolution>(g, "ic-resolutions", ProjectService.CIc, leadWrite: true);
        g.MapPost("/projects/{pid}/tasks/generate", (HttpContext c, string pid, JsonObject? body) =>
        {
            if (Reject(c, pid, out var acc) is { } err) return err;
            var areas = (body?["areas"] as JsonArray)?.Select(x => x?.ToString() ?? "").ToList();
            return Results.Ok(acc.Service.GenerateDiligenceTasks(pid, Actor(c), areas));
        });

        // ---- 报告 ----
        g.MapGet("/projects/{pid}/reports", (HttpContext c, string pid) =>
        {
            if (Reject(c, pid, out var acc) is { } err) return err;
            return Results.Ok(acc.Service.List<Report>(ProjectService.CReport, pid));
        });
        // 发布项目报告 = 团队长专属（§2.2）
        g.MapPost("/projects/{pid}/reports", (HttpContext c, string pid) =>
        {
            if (Reject(c, pid, out var acc, leadOnly: true, "只有项目团队长可以发布项目报告") is { } err) return err;
            return Results.Ok(acc.Service.GenerateReport(pid, Actor(c)));
        });
        // 删除已发布报告 = 撤销发布，同属发布动作，团队长专属
        g.MapDelete("/projects/{pid}/reports/{id}", (HttpContext c, string pid, string id) =>
        {
            if (Reject(c, pid, out var acc, leadOnly: true, "只有项目团队长可以删除项目报告") is { } err) return err;
            acc.Service.DeleteChild<Report>(ProjectService.CReport, pid, id, Actor(c)); return Results.Ok(new { ok = true });
        });
        // 导出已发布产物：成员可下载（§2.2「下载已发布产物」两角色都可），但仍要按项目解析
        g.MapGet("/projects/{pid}/reports/{id}/export", async (HttpContext c, string pid, string id, string? format) =>
        {
            if (Reject(c, pid, out var acc) is { } err) return err;
            var r = acc.Service.GetChild<Report>(ProjectService.CReport, pid, id); var fmt = (format ?? "html").ToLowerInvariant();
            var name = Path.GetFileNameWithoutExtension(string.Concat(r.Title.Where(ch => !Path.GetInvalidFileNameChars().Contains(ch))));
            c.Response.Headers["Content-Security-Policy"] = "sandbox; default-src 'none'";
            switch (fmt)
            {
                case "md": return Results.File(System.Text.Encoding.UTF8.GetBytes(r.Content), "text/markdown; charset=utf-8", name + ".md");
                case "docx":
                    var tmp = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".docx");
                    try { DocTools.WriteDocx(tmp, r.Content); var bytes = await File.ReadAllBytesAsync(tmp); return Results.File(bytes, "application/vnd.openxmlformats-officedocument.wordprocessingml.document", name + ".docx"); }
                    finally { try { File.Delete(tmp); } catch { } }
                case "html": return Results.File(System.Text.Encoding.UTF8.GetBytes(DocTools.MarkdownToHtml(r.Content, r.Title)), "text/html; charset=utf-8", name + ".html");
                default: return Err(400, "bad_request", "format 只支持 html/md/docx");
            }
        });

        // ---- 资料库 ----
        g.MapGet("/projects/{pid}/materials", (HttpContext c, string pid) =>
        {
            if (Reject(c, pid, out var acc) is { } err) return err;
            var ps = acc.Service;
            return Results.Ok(new { items = ps.List<Material>(ProjectService.CMaterial, pid).Where(m => !m.Deleted).Select(MaterialDto).ToList(), categories = ps.MissingCategoryCheck(pid).Select(x => new { category = x.category, count = x.count }) });
        });
        g.MapPost("/projects/{pid}/materials", async (HttpContext c, string pid) =>
        {
            if (Reject(c, pid, out var acc) is { } err) return err;
            var ps = acc.Service;
            if (!c.Request.HasFormContentType) return Err(400, "bad_request", "需要 multipart/form-data");
            var form = await c.Request.ReadFormAsync(c.RequestAborted);
            var file = form.Files.FirstOrDefault(); if (file == null) return Err(400, "bad_request", "没有文件");
            if (CheckQuota(c, file.Length) is { } qe) return Err(413, "quota", qe);
            await using var stream = file.OpenReadStream();
            var (m, dup) = await ps.AddMaterialAsync(pid, file.FileName, stream, form["category"].ToString(), Actor(c), string.IsNullOrEmpty(form["newVersionOfGroup"]) ? null : form["newVersionOfGroup"].ToString(), form["allowDuplicate"] == "true", c.RequestAborted);
            // 后台抽取必须在**同一个库**里跑：共享项目的资料与索引都在项目库里，用个人库去抽取会抽不到、也写错地方
            if (!dup)
            {
                var svc = ps;
                var review = acc.Shared ? c.Svc<ConclusionReview>() : null;
                var uid = U(c).Id;
                _ = Task.Run(async () =>
                {
                    await svc.ExtractAsync(pid, m.Id);
                    if (review != null) review.Review(uid, pid);
                });
            }
            return Results.Json(new { material = MaterialDto(m), duplicate = dup }, Json.Options, statusCode: dup ? 200 : 201);
        });
        g.MapPatch("/projects/{pid}/materials/{id}", (HttpContext c, string pid, string id, JsonObject body) =>
        {
            if (Reject(c, pid, out var acc) is { } err) return err;
            var ps = acc.Service; var m = ps.GetChild<Material>(ProjectService.CMaterial, pid, id);
            if (body.ContainsKey("category") && Array.IndexOf(Templates.MaterialCategories, ToolArgs.Str(body, "category")) >= 0) m.Category = ToolArgs.Str(body, "category");
            if (body.ContainsKey("signed")) m.Signed = ToolArgs.Bool(body, "signed", false);
            if (body.ContainsKey("note")) m.Note = ToolArgs.Str(body, "note");
            if (body.ContainsKey("title") && ToolArgs.Str(body, "title").Length > 0) m.Title = ToolArgs.Str(body, "title");
            return Results.Ok(MaterialDto(ps.Save(ProjectService.CMaterial, m, Actor(c), null, $"更新资料「{m.FileName}」")));
        });
        g.MapDelete("/projects/{pid}/materials/{id}", (HttpContext c, string pid, string id) =>
        {
            if (Reject(c, pid, out var acc) is { } err) return err;
            var ps = acc.Service;
            var refs = ps.List<ICResolution>(ProjectService.CIc, pid).Where(r => r.MaterialId == id).Count() + ps.List<ProjTask>(ProjectService.CTask, pid).Count(t => t.MaterialIds.Contains(id));
            ps.SoftDeleteMaterial(pid, id, Actor(c)); return Results.Ok(new { ok = true, references = refs });
        });
        // 下载是文件流：同样要走项目解析，否则就是越权读取（方案 §5.2 第 7 个校验点）
        g.MapGet("/projects/{pid}/materials/{id}/download", (HttpContext c, string pid, string id) =>
        {
            if (Reject(c, pid, out var acc) is { } err) return err;
            var ps = acc.Service; var m = ps.GetChild<Material>(ProjectService.CMaterial, pid, id);
            c.Response.Headers["Content-Security-Policy"] = "sandbox; default-src 'none'";
            // 下载的是二进制文件，没有 JSON 可挂字段，只能用响应头把定位信息带给前端。
            // 头值只能是 ASCII（Kestrel 拒绝非 ASCII 字符），所以这里给种类与布尔标记，
            // 中文说明由前端按同一张表映射。
            c.Response.Headers["X-YG-Material-Locator-Kind"] = m.LocatorKind ?? "";
            c.Response.Headers["X-YG-Material-Has-Locator"] = string.IsNullOrEmpty(m.LocatorKind) ? "false" : "true";
            return Results.File(ps.OpenMaterial(pid, id), m.Mime.Length > 0 ? m.Mime : "application/octet-stream", m.FileName);
        });
        g.MapGet("/projects/{pid}/materials/{id}/text", (HttpContext c, string pid, string id) =>
        {
            if (Reject(c, pid, out var acc) is { } err) return err;
            var ps = acc.Service; var m = ps.GetChild<Material>(ProjectService.CMaterial, pid, id);
            // 只取首个片段当定位示例：一份 PDF 可能拆出上千片段，整表塞进响应会拖垮接口。
            // 前端要精确定位到某一段，由工具层（检索回执）给出具体片段定位符。
            var frags = ps.MaterialFragments(id); var first = frags.FirstOrDefault();
            return Results.Ok(new
            {
                m.ExtractStatus,
                text = ps.MaterialText(id),
                locatorKind = m.LocatorKind ?? "",
                locatorLabel = LocatorLabel(m.LocatorKind),
                hasLocator = !string.IsNullOrEmpty(m.LocatorKind),
                sampleLocator = first?.Locator ?? "",
                sampleLocatorLabel = first == null ? "" : FragmentLocator.Describe(first),
                fragmentCount = frags.Count,
            });
        });

        // ---- 网页采集快照 ----
        g.MapGet("/projects/{pid}/web-captures", (HttpContext c, string pid) =>
        {
            if (Reject(c, pid, out var acc) is { } err) return err;
            var ps = acc.Service;
            // 只回传元信息 + 300 字预览，不给正文全文：采集正文可能很长，全量返回会把响应拖垮
            var items = ps.WebCaptures(pid).Select(w =>
            {
                var body = w.Body ?? ""; var truncated = body.Length > 300;
                return new
                {
                    w.Id, w.Url, w.Title, w.FetchedAt, w.Status,
                    statusLabel = w.Status switch { "ok" => "已采集", "excerpt_only" => "仅摘要", "failed" => "采集失败", "link_dead" => "链接失效", _ => w.Status },
                    excerptOnly = w.ExcerptOnly,
                    // 只拿到搜索摘要时必须显式标「摘要，待核实」——界面直接显示这句，
                    // 免得把摘要当正文引用出去。
                    // ExcerptOnly 标记与 status 两处都判：任一说是摘要就标，不给漏标的余地。
                    verification = (w.ExcerptOnly || w.Status == "excerpt_only") ? "摘要，待核实" : "",
                    preview = truncated ? body[..300] : body,
                    previewTruncated = truncated,
                };
            }).ToList();
            return Results.Ok(new { items });
        });

        // ---- 全文检索 ----
        // 检索范围 = 我可见的全部项目（个人项目 + 我参与的共享项目），逐个项目查再合并。
        // 指定 projectId 时只搜该项目，且该项目必须对我可见（不可见 → 404）。
        // 共享项目各自有独立库与独立 FTS，必须逐库查 —— 顺带保证「撤销成员后搜索片段立即失效」
        //（产品方案 §2.3：项目列表、搜索片段、预览下载逐次校验）。
        g.MapGet("/search", (HttpContext c, string q, string? projectId) =>
        {
            var access = c.Svc<ProjectAccess>();
            var sharedOn = c.Svc<SystemStore>().Settings().SharedProjectsEnabled;
            // (库句柄, 命中) 成对保留：定位信息必须回原库取，不能拿别的库的 service 去查资料
            var found = new List<(ProjectService svc, TextHit hit)>();
            if (!string.IsNullOrWhiteSpace(projectId))
            {
                if (Reject(c, projectId, out var acc) is { } err) return err;
                foreach (var h in acc.Service.Search(q, projectId, 30)) found.Add((acc.Service, h));
            }
            else
            {
                foreach (var (svc, p) in access.ListVisible(U(c).Id))
                {
                    if (access.IsShared(p.Id) && !sharedOn) continue;   // 总开关关闭：共享项目不参与检索
                    foreach (var h in svc.Search(q, p.Id, 30)) found.Add((svc, h));
                }
            }
            // 命中项也补定位信息：资料命中时前端能知道「这条来自哪份 PDF/哪份 Excel」。
            // FTS 只回片段文本、不给字符偏移，所以这里给的是**资料级**定位种类 + 首个片段示例，
            // 精确到第几页/第几行的定位由工具层（检索回执）产出。
            var hits = found.Take(30).Select(x =>
            {
                var (ps, h) = x;
                var kind = ""; var label = ""; var sample = ""; var sampleLabel = "";
                if (h.Kind == "material")
                {
                    kind = ps.FindMaterial(h.Id)?.LocatorKind ?? "";
                    label = LocatorLabel(kind);
                    var f = ps.MaterialFragments(h.Id).FirstOrDefault();
                    if (f != null) { sample = f.Locator; sampleLabel = FragmentLocator.Describe(f); }
                }
                return new { h.Kind, h.Id, h.ProjectId, h.Title, h.Snippet, locatorKind = kind, locatorLabel = label, hasLocator = !string.IsNullOrEmpty(kind), sampleLocator = sample, sampleLocatorLabel = sampleLabel };
            }).ToList();
            return Results.Ok(hits);
        });

        g.MapGet("/team", (HttpContext c) => Results.Ok(c.Svc<UserStores>().Docs(U(c).Id).List<TeamMember>(ProjectService.CTeam)));
        g.MapPost("/team", (HttpContext c, TeamMember m) =>
        {
            if (string.IsNullOrWhiteSpace(m.Name)) return Err(400, "bad_request", "姓名不能为空");
            m.Id = Guid.NewGuid().ToString(); m.CreatedAt = DateTimeOffset.UtcNow; c.Svc<UserStores>().Docs(U(c).Id).Put(ProjectService.CTeam, m.Id, m, null, null, m.Name); return Results.Ok(m);
        });
        g.MapDelete("/team/{id}", (HttpContext c, string id) => { c.Svc<UserStores>().Docs(U(c).Id).Delete(ProjectService.CTeam, id); return Results.Ok(new { ok = true }); });

        // 团队协作（共享项目）：管理端团队名册 + 项目端共享项目。注册点只能落在这里
        //（/api/v1 组由 Api.Map 统一创建，Api.Map 不在本次可改范围）。
        MapTeams(g);
        MapResearch(g);
        MapFollowUp(g);
        MapBulkImport(g);
        MapIC(g);
        MapProjectKpi(g);
        // 项目要素嗅探：Agent 把产出里的要素交上来，人确认后落进个人项目
        MapProjectFacts(g);
    }

    static void CopyProject(Project from, Project to)
    {
        to.Name = from.Name; to.Priority = from.Priority; to.CompanyName = from.CompanyName; to.Sector = from.Sector; to.Round = from.Round; to.RaiseAmount = from.RaiseAmount;
        to.Valuation = from.Valuation; to.AmountUnit = from.AmountUnit; to.OwnerName = from.OwnerName; to.Team = from.Team; to.Description = from.Description;
        to.OneLinerOpinion = from.OneLinerOpinion; to.SupportPoints = from.SupportPoints; to.OpposePoints = from.OpposePoints; to.NextStep = from.NextStep; to.NextStepDue = from.NextStepDue;
        to.StageNote = from.StageNote; to.Tags = from.Tags; to.StartDate = from.StartDate; to.DueDate = from.DueDate;
    }
}

public sealed record StageBody(string? To, string? Reason, int? ExpectedVersion);
