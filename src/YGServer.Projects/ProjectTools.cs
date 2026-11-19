using System.Text;
using System.Text.Json.Nodes;
using YGServer.Kernel;

namespace YGServer.Projects;

/// <summary>
/// Agent 项目工具。与 Web API 共用 ProjectService，阶段门槛与审计只实现一次。
/// 每个写工具返回人话摘要，并发出 receipt 事件（前端渲染回执卡片）。
/// </summary>
public static class ProjectTools
{
    public static IEnumerable<ITool> Create(IProjectScope scope) => new ITool[]
    {
        new ListProjects(scope), new GetProject(scope), new UpdateProject(scope), new RequestStageChange(scope),
        new AddTask(scope), new UpdateTask(scope), new AddMilestone(scope), new AddWorkLog(scope),
        new AddRisk(scope), new ResolveRisk(scope), new SearchResourcesTool(scope), new ReadResourceTool(scope), new ConclusionReviewTool(scope), new SearchMaterials(scope), new ReadMaterial(scope),
        new GenerateReportTool(scope), new SubmitScreeningAssessmentTool(scope), new GetDiligenceMatrixTool(scope), new GenerateDiligenceTasksTool(scope),
        new CaptureWorkItemTool(scope), new ListWorkItemsTool(scope), new UpdateWorkItemTool(scope),
        // 研究域（命题 / 证据 / 提案）：写入实现在宿主层，工具通过 ToolContext.Services 取（取不到就如实提示不可用）
        new ProposeThesis(scope), new ProposeEvidence(scope), new SubmitProposalTool(scope),
        // 会后跟进（决定 / 承诺 / 问题）：候选先落草稿，人确认后才写入正式记录；写入实现在宿主层，同研究域做法
        new SubmitFollowUpTool(scope), new ListFollowUpsTool(scope),
        // 投委会 Memo：Agent 只写草稿分段（标 fromAgent），人编辑后才算数；写入实现在宿主层，同研究域做法
        new DraftICMemoTool(scope),
        // 项目要素嗅探：Agent 把产出里的项目要素交上来（待人确认），写入实现在宿主层，同研究域做法
        new SubmitProjectFactsTool(scope),
    };

    internal static string Actor(ToolContext c) => "run:" + c.RunId;

    internal static string? PidOf(JsonObject a, ToolContext c) => ToolArgs.Str(a, "project_id") is { Length: > 0 } s ? s : c.ProjectId;

    internal static void Receipt(ToolContext c, string kind, string projectId, string summary) =>
        c.Emit(new("receipt", new { kind, projectId, summary }));

    internal static (ProjectService? svc, string pid, ToolResult? error) Resolve(IProjectScope scope, JsonObject a, ToolContext c)
    {
        var pid = PidOf(a, c);
        if (string.IsNullOrEmpty(pid)) return (null, "", ToolResult.Fail("需要 project_id（当前对话没有关联项目）", "invalid_arguments"));
        // 由宿主层统一判定可见性：共享项目看成员资格，个人项目看归属本人。
        // 不可见一律 not_found —— 不透露「有这个项目但你没权限」。
        var svc = scope.Resolve(c.UserId, pid);
        return svc == null ? (null, pid, ToolResult.Fail("项目不存在或无权访问", "not_found")) : (svc, pid, null);
    }

    internal static JsonObject WithPid(JsonObject schema)
    {
        ((JsonObject)schema["properties"]!)["project_id"] = new JsonObject { ["type"] = "string", ["description"] = "项目 ID；不填则使用当前对话关联的项目" };
        return schema;
    }

    /// <summary>
    /// 定位能力的中文标签。空串 = 旧资料（抽取于定位能力上线前），必须显示「无（旧资料）」，
    /// 不能让模型以为旧资料也有页码/行号坐标。
    /// </summary>
    internal static string LocatorLabel(string locatorKind, string? extractStatus = null)
    {
        if (locatorKind.Length > 0) return locatorKind switch
        {
            "pdf_page" => "PDF 页码",
            "docx_para" => "Word 段落",
            "xlsx_row" => "Excel 行",
            "pptx_slide" => "PPT 幻灯片",
            "text_line" => "文本行号",
            _ => locatorKind, // 未知的新种类原样透出，避免被误标成旧资料
        };
        // 抽取中 / 需 OCR / 抽取失败 / 旧资料是四种不同状态，不能都写成「旧资料」
        if (extractStatus is "pending") return "抽取中";
        if (extractStatus is "ocr_unavailable") return "需 OCR";
        if (extractStatus is "failed") return "抽取失败";
        return "无（旧资料）";
    }

    /// <summary>
    /// 资料实际的定位种类：优先取资料自身标记，缺失时回退到片段自带的种类
    /// （片段先于资料标记落库时会出现这种情况）。
    /// </summary>
    internal static string LocatorKindOf(Material? m, IReadOnlyList<MaterialFragment> frags)
    {
        var kind = m?.LocatorKind ?? "";
        if (kind.Length == 0 && frags.Count > 0) kind = frags[0].LocatorKind;
        return kind;
    }

    /// <summary>
    /// 取命中在片段内的原文选段（命中前后各留一点）。片段自带正文，
    /// 不用为了给一句引用就把整份文档载入。
    /// </summary>
    internal static string FragmentQuote(MaterialFragment f, int offset, int window = 120)
    {
        var t = f.Text;
        if (string.IsNullOrEmpty(t)) return "";
        var rel = Math.Clamp(offset - f.Start, 0, t.Length - 1);
        var start = Math.Max(0, rel - window);
        var len = Math.Min(t.Length - start, window * 2);
        return len <= 0 ? t : t.Substring(start, len);
    }

    /// <summary>
    /// 命中的结构化定位说明。有片段就给出「PDF 第 12 页（pdf.p12）：原文选段」；
    /// 没有坐标时必须显式说清「无结构化定位」，绝不能静默假装有坐标。
    /// </summary>
    internal static string StructuredLocation(IReadOnlyList<MaterialFragment> frags, TextLocation loc, string kind)
    {
        var frag = FragmentLocator.At(frags, loc.Offset);
        // 纯文本资料会落一个「无定位符」的整段片段，它不是坐标（Locator 为空），不能当成页/段/行
        if (frag != null && frag.Locator.Length > 0)
        {
            var quote = FragmentQuote(frag, loc.Offset);
            return quote.Length == 0
                ? $"{FragmentLocator.Describe(frag)}（{frag.Locator}）"
                : FragmentLocator.DescribeWithQuote(frag, quote);
        }
        if (kind == "text_line") return $"第 {loc.Line} 行（纯文本资料，按行号定位）";
        if (kind.Length > 0) return "未能映射到结构化片段（仅字符偏移与行号）";
        return "本资料抽取于定位能力上线前，无结构化定位（仅字符偏移与行号）";
    }

    /// <summary>
    /// 项目概览附带的资料定位能力说明（只增不改：既有资料清单行保持原样）。
    /// </summary>
    internal static string MaterialLocatorNote(ProjectService svc, string pid)
    {
        var mats = svc.List<Material>(ProjectService.CMaterial, pid).Where(m => !m.Deleted).OrderBy(m => m.CreatedAt).ToList();
        if (mats.Count == 0) return "";
        var parts = mats.Select(m => $"{m.FileName}→{LocatorLabel(m.LocatorKind)}");
        return "\n资料定位能力（引用时可直接给出原文坐标）：" + string.Join("；", parts);
    }
}

sealed class ListProjects(IProjectScope scope) : ITool
{
    public string Name => "list_projects";
    public string Description => "列出当前用户的项目（名称、阶段、负责人、ID）。可按关键词过滤。";
    public JsonObject Schema => ToolArgs.Schema(null, ("keyword", "string", "名称/公司关键词（可选）"));
    public ToolCategory Category => ToolCategory.ReadOnly;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        var kw = ToolArgs.Str(a, "keyword");
        // 个人项目 + 我参与的共享项目一起列（共享项目的可见性由成员资格决定）
        var list = scope.ListVisible(c.UserId)
            .Select(x => x.Project)
            .Where(p => kw.Length == 0 || p.Name.Contains(kw, StringComparison.OrdinalIgnoreCase) || p.CompanyName.Contains(kw, StringComparison.OrdinalIgnoreCase))
            .Take(50).ToList();
        return Task.FromResult(ToolResult.Ok(list.Count == 0 ? "没有匹配的项目" : string.Join("\n", list.Select(p => $"- {p.Name}｜{Stages.Label(p.Stage)}｜负责人 {p.OwnerName}｜id={p.Id}"))));
    }
}

sealed class GetProject(IProjectScope scope) : ITool
{
    public string Name => "get_project";
    public string Description => "读取项目完整快照（字段、阶段门槛、红旗、任务、资料清单与摘录，并附每份资料的定位能力）。focus 为本次关注的问题，用于挑选相关资料摘录。";
    public JsonObject Schema => ProjectTools.WithPid(ToolArgs.Schema(null, ("focus", "string", "关注点/问题（可选）")));
    public ToolCategory Category => ToolCategory.ReadOnly;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        var (svc, pid, err) = ProjectTools.Resolve(scope, a, c); if (err != null) return Task.FromResult(err);
        // 只在既有快照之后追加定位能力说明，不改动快照里的任何既有行
        return Task.FromResult(ToolResult.Ok(svc.Snapshot(pid, ToolArgs.Str(a, "focus")) + ProjectTools.MaterialLocatorNote(svc, pid)));
    }
}

sealed class UpdateProject(IProjectScope scope) : ITool
{
    public string Name => "update_project";
    public string Description => "更新项目字段。fields 为对象，只接受白名单字段：" + string.Join("、", Templates.AgentWritable.OrderBy(x => x)) + "。supportPoints/opposePoints 为字符串数组（最多 3 条）。阶段不能在此修改，请用 request_stage_change。";
    public JsonObject Schema
    {
        get
        {
            var s = ToolArgs.Schema(new[] { "fields" }, ("fields", "object", "要修改的字段"));
            return ProjectTools.WithPid(s);
        }
    }
    public ToolCategory Category => ToolCategory.WorkspaceWrite;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        var (svc, pid, err) = ProjectTools.Resolve(scope, a, c); if (err != null) return Task.FromResult(err);
        var fields = a["fields"] as JsonObject ?? new();
        var touched = new List<string>();
        var rejected = fields.Select(kv => kv.Key).Where(k => !Templates.AgentWritable.Contains(k)).ToList();
        if (rejected.Count > 0) return Task.FromResult(ToolResult.Fail("不允许修改的字段：" + string.Join("、", rejected) + "。可写字段：" + string.Join("、", Templates.AgentWritable.OrderBy(x => x)), "forbidden_field"));
        svc.Update(pid, p =>
        {
            foreach (var (k, v) in fields)
            {
                if (v is null) continue;
                switch (k)
                {
                    case "oneLinerOpinion": p.OneLinerOpinion = v.ToString(); break;
                    case "nextStep": p.NextStep = v.ToString(); break;
                    case "nextStepDue": if (DateTimeOffset.TryParse(v.ToString(), out var d)) p.NextStepDue = d; break;
                    case "sector": p.Sector = v.ToString(); break;
                    case "round": p.Round = v.ToString(); break;
                    case "stageNote": p.StageNote = v.ToString(); break;
                    case "description": p.Description = v.ToString(); break;
                    case "priority": if (Array.IndexOf(Templates.Priorities, v.ToString()) >= 0) p.Priority = v.ToString(); break;
                    case "ownerName": p.OwnerName = v.ToString(); break;
                    case "team": p.Team = v.ToString(); break;
                    case "companyName": p.CompanyName = v.ToString(); break;
                    case "supportPoints": p.SupportPoints = Arr(v); break;
                    case "opposePoints": p.OpposePoints = Arr(v); break;
                    case "tags": p.Tags = Arr(v); break;
                }
                touched.Add(k);
            }
        }, null, ProjectTools.Actor(c), "Agent 更新字段：" + string.Join("、", touched));
        if (touched.Count == 0) return Task.FromResult(ToolResult.Fail("fields 中没有可识别的字段", "invalid_arguments"));
        var summary = "已更新项目字段：" + string.Join("、", touched);
        ProjectTools.Receipt(c, "update_project", pid, summary);
        return Task.FromResult(ToolResult.Ok(summary));
    }
    private static List<string> Arr(JsonNode v) => (v as JsonArray)?.Select(x => x?.ToString() ?? "").ToList() ?? new() { v.ToString() };
}

sealed class RequestStageChange(IProjectScope scope) : ITool
{
    public string Name => "request_stage_change";
    public string Description => "请求推进/变更项目阶段。会先检查门槛，再由用户确认后才执行；门槛不满足会返回原因。目标阶段取值：sourcing/screening/internalPitch/diligence/ic/closing/invested/postInvestment/review/observing/rejected/archived（通用模板为 planning/active/paused/completed/cancelled）。";
    public JsonObject Schema => ProjectTools.WithPid(ToolArgs.Schema(new[] { "to" }, ("to", "string", "目标阶段"), ("reason", "string", "原因（拒绝时必填）")));
    public ToolCategory Category => ToolCategory.StageChange;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        var (svc, pid, err) = ProjectTools.Resolve(scope, a, c); if (err != null) return Task.FromResult(err);
        var to = ToolArgs.Str(a, "to"); var reason = ToolArgs.Str(a, "reason");
        var from = svc.Require(pid).Stage;
        try
        {
            svc.ChangeStage(pid, to, reason, null, ProjectTools.Actor(c), c.RunId.ToString());
            var s = $"阶段已变更：{Stages.Label(from)} → {Stages.Label(to)}";
            ProjectTools.Receipt(c, "stage_change", pid, s);
            return Task.FromResult(ToolResult.Ok(s));
        }
        catch (StageRejectedException e) { return Task.FromResult(ToolResult.Fail(e.Message, "stage_rejected")); }
    }
}

sealed class AddTask(IProjectScope scope) : ITool
{
    public string Name => "add_task";
    public string Description => "新增项目任务。priority：紧急/高/普通/低；area（尽调领域）：团队/市场/产品/技术/客户/财务/法务/股权/合规/估值。due_in_days 为几天后到期。";
    public JsonObject Schema => ProjectTools.WithPid(ToolArgs.Schema(new[] { "title" }, ("title", "string", "任务标题"), ("area", "string", "领域"), ("priority", "string", "优先级"), ("assignee", "string", "负责人"), ("due_in_days", "integer", "几天后到期")));
    public ToolCategory Category => ToolCategory.WorkspaceWrite;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        var (svc, pid, err) = ProjectTools.Resolve(scope, a, c); if (err != null) return Task.FromResult(err);
        var t = new ProjTask { ProjectId = pid, Title = ToolArgs.Str(a, "title"), Area = ToolArgs.Str(a, "area"), AssigneeName = ToolArgs.Str(a, "assignee") };
        var pr = ToolArgs.Str(a, "priority"); if (pr is "紧急" or "高" or "普通" or "低") t.Priority = pr;
        if (a["due_in_days"] != null) t.DueDate = DateTimeOffset.UtcNow.AddDays(ToolArgs.Int(a, "due_in_days", 7));
        svc.Save(ProjectService.CTask, t, ProjectTools.Actor(c), c.RunId.ToString(), $"Agent 创建任务「{t.Title}」");
        var s = $"已创建任务「{t.Title}」（{t.Priority}）";
        ProjectTools.Receipt(c, "add_task", pid, s);
        return Task.FromResult(ToolResult.Ok(s + $"，id={t.Id}"));
    }
}

sealed class UpdateTask(IProjectScope scope) : ITool
{
    public string Name => "update_task";
    public string Description => "更新任务状态/结论。status：待办/进行中/阻塞/完成/取消。task_id 为任务 ID。";
    public JsonObject Schema => ProjectTools.WithPid(ToolArgs.Schema(new[] { "task_id" }, ("task_id", "string", "任务 ID"), ("status", "string", "新状态"), ("conclusion", "string", "结论")));
    public ToolCategory Category => ToolCategory.WorkspaceWrite;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        var (svc, pid, err) = ProjectTools.Resolve(scope, a, c); if (err != null) return Task.FromResult(err);
        ProjTask t;
        try { t = svc.GetChild<ProjTask>(ProjectService.CTask, pid, ToolArgs.Str(a, "task_id")); } catch (NotFoundException) { return Task.FromResult(ToolResult.Fail("任务不存在", "not_found")); }
        var st = ToolArgs.Str(a, "status"); if (st is "待办" or "进行中" or "阻塞" or "完成" or "取消") t.Status = st;
        if (a["conclusion"] != null) t.Conclusion = ToolArgs.Str(a, "conclusion");
        svc.Save(ProjectService.CTask, t, ProjectTools.Actor(c), c.RunId.ToString(), $"Agent 更新任务「{t.Title}」");
        var s = $"任务「{t.Title}」已更新为{t.Status}";
        ProjectTools.Receipt(c, "update_task", pid, s);
        return Task.FromResult(ToolResult.Ok(s));
    }
}

sealed class AddMilestone(IProjectScope scope) : ITool
{
    public string Name => "add_milestone";
    public string Description => "新增里程碑。due_date 为 ISO 日期（如 2026-12-31）。";
    public JsonObject Schema => ProjectTools.WithPid(ToolArgs.Schema(new[] { "title", "due_date" }, ("title", "string", "里程碑名称"), ("due_date", "string", "到期日 ISO")));
    public ToolCategory Category => ToolCategory.WorkspaceWrite;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        var (svc, pid, err) = ProjectTools.Resolve(scope, a, c); if (err != null) return Task.FromResult(err);
        if (!DateTimeOffset.TryParse(ToolArgs.Str(a, "due_date"), out var due)) return Task.FromResult(ToolResult.Fail("due_date 不是合法日期", "invalid_arguments"));
        var m = new Milestone { ProjectId = pid, Title = ToolArgs.Str(a, "title"), DueDate = due };
        svc.Save(ProjectService.CMilestone, m, ProjectTools.Actor(c), c.RunId.ToString(), $"Agent 创建里程碑「{m.Title}」");
        var s = $"已创建里程碑「{m.Title}」（{due:yyyy-MM-dd}）";
        ProjectTools.Receipt(c, "add_milestone", pid, s);
        return Task.FromResult(ToolResult.Ok(s));
    }
}

sealed class AddWorkLog(IProjectScope scope) : ITool
{
    public string Name => "add_worklog";
    public string Description => "为项目记一条工作日志（完成项目相关的长任务后使用）。";
    public JsonObject Schema => ProjectTools.WithPid(ToolArgs.Schema(new[] { "title", "content" }, ("title", "string", "一句话标题"), ("content", "string", "详细内容")));
    public ToolCategory Category => ToolCategory.WorkspaceWrite;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        var (svc, pid, err) = ProjectTools.Resolve(scope, a, c); if (err != null) return Task.FromResult(err);
        var w = new WorkLog { ProjectId = pid, Title = ToolArgs.Str(a, "title"), Content = ToolArgs.Str(a, "content"), Source = "agent", RunId = c.RunId.ToString() };
        svc.Save(ProjectService.CWorkLog, w, ProjectTools.Actor(c), c.RunId.ToString(), $"Agent 记录日志「{w.Title}」");
        var s = $"已记录工作日志「{w.Title}」";
        ProjectTools.Receipt(c, "add_worklog", pid, s);
        return Task.FromResult(ToolResult.Ok(s));
    }
}

sealed class AddRisk(IProjectScope scope) : ITool
{
    public string Name => "add_risk";
    public string Description => "登记红旗。severity：严重/高/中/低；category：严重IP/诚信/股权/客户真实性/监管/资金缺口/技术不可复现/其他（前七类为阻断类，未处理时不能推进阶段）。";
    public JsonObject Schema => ProjectTools.WithPid(ToolArgs.Schema(new[] { "description" }, ("description", "string", "红旗描述"), ("severity", "string", "严重度"), ("category", "string", "类别")));
    public ToolCategory Category => ToolCategory.WorkspaceWrite;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        var (svc, pid, err) = ProjectTools.Resolve(scope, a, c); if (err != null) return Task.FromResult(err);
        var r = new RiskFlag { ProjectId = pid, Description = ToolArgs.Str(a, "description") };
        var sv = ToolArgs.Str(a, "severity"); if (sv is "严重" or "高" or "中" or "低") r.Severity = sv;
        var cat = ToolArgs.Str(a, "category"); if (Array.IndexOf(RiskCategories.All, cat) >= 0) r.Category = cat;
        svc.Save(ProjectService.CRisk, r, ProjectTools.Actor(c), c.RunId.ToString(), $"Agent 登记红旗（{r.Category}）");
        var s = $"已登记红旗（{r.Severity}/{r.Category}）";
        ProjectTools.Receipt(c, "add_risk", pid, s);
        return Task.FromResult(ToolResult.Ok(s + $"，id={r.Id}"));
    }
}

sealed class ResolveRisk(IProjectScope scope) : ITool
{
    public string Name => "resolve_risk";
    public string Description => "处理红旗：status 为 已处理/已知悉接受，note 为处理说明。阻断类红旗（严重IP/诚信/股权/客户真实性/监管/资金缺口/技术不可复现）必须由用户在项目页确认处理，Agent 不能自行放行。";
    public JsonObject Schema => ProjectTools.WithPid(ToolArgs.Schema(new[] { "risk_id", "status" }, ("risk_id", "string", "红旗 ID"), ("status", "string", "已处理/已知悉接受"), ("note", "string", "处理说明")));
    public ToolCategory Category => ToolCategory.WorkspaceWrite;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        var (svc, pid, err) = ProjectTools.Resolve(scope, a, c); if (err != null) return Task.FromResult(err);
        RiskFlag r;
        try { r = svc.GetChild<RiskFlag>(ProjectService.CRisk, pid, ToolArgs.Str(a, "risk_id")); } catch (NotFoundException) { return Task.FromResult(ToolResult.Fail("红旗不存在", "not_found")); }
        var st = ToolArgs.Str(a, "status"); if (st is not ("已处理" or "已知悉接受")) return Task.FromResult(ToolResult.Fail("status 只能是 已处理/已知悉接受", "invalid_arguments"));
        // 阻断类红旗是阶段门槛：Agent 自行标记「已处理」等于自己给自己解禁，必须由用户确认
        if (Array.IndexOf(RiskCategories.Blocking, r.Category) >= 0)
            return Task.FromResult(ToolResult.Fail($"阻断类红旗「{r.Category}」（id={r.Id}）必须由用户在项目页确认处理，Agent 不能自行放行阶段门槛；请让用户在项目风险列表中处理后再推进阶段", "blocking_risk_requires_user"));
        r.Status = st; r.ResolvedNote = ToolArgs.Str(a, "note");
        svc.Save(ProjectService.CRisk, r, ProjectTools.Actor(c), c.RunId.ToString(), $"Agent 处理红旗（{r.Category}）");
        var s = $"红旗（{r.Category}）已标记为{st}";
        ProjectTools.Receipt(c, "resolve_risk", pid, s);
        return Task.FromResult(ToolResult.Ok(s));
    }
}

sealed class SearchMaterials(IProjectScope scope) : ITool
{
    public string Name => "search_materials";
    public string Description => "在项目资料库（及工作日志）中全文检索。返回命中的资料 ID、标题、命中字符偏移与上下文窗口，"
        + "并附带命中的结构化定位（PDF 第几页 / Word 第几段 / Excel 第几行 / PPT 第几张）；"
        + "之后用 read_material(material_id, offset=命中偏移) 或 read_material(material_id, query=检索词) 直读命中处，不要靠换 offset 盲目翻页。";
    public JsonObject Schema => ProjectTools.WithPid(ToolArgs.Schema(new[] { "query" }, ("query", "string", "检索词")));
    public ToolCategory Category => ToolCategory.ReadOnly;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        var q = ToolArgs.Str(a, "query");
        var pid0 = ProjectTools.PidOf(a, c);
        // 有项目上下文时按项目解析（共享项目走共享库并校验成员资格）；没有则搜个人资料
        var svc = string.IsNullOrEmpty(pid0) ? scope.Resolve(c.UserId, "") : scope.Resolve(c.UserId, pid0);
        if (svc == null) return Task.FromResult(ToolResult.Fail("项目不存在或无权访问", "not_found"));
        // 本地资料检索与联网搜索共用同一配额（不可通过换通道绕过）
        if (c.SearchGuard is { } guard)
        {
            var v = guard.NoteLocalRetrieval(c.SearchScope, c.SearchTree);
            if (!v.Allowed) return Task.FromResult(ToolResult.Ok(v.Message!));
        }
        var hits = svc.Search(q, ProjectTools.PidOf(a, c), 10);
        if (hits.Count == 0) return Task.FromResult(ToolResult.Ok("没有命中"));

        var sb = new StringBuilder();
        foreach (var h in hits)
        {
            var text = h.Kind == "material" ? svc.MaterialText(h.Id) : null;
            if (string.IsNullOrEmpty(text))
            {
                sb.AppendLine($"- [{h.Kind}] {h.Title}（id={h.Id}）：{h.Snippet}");
                // 只有检索摘要、没有正文坐标时必须说清来源，正文定位要回到 read_material
                sb.AppendLine("  结构化定位：该命中来自全文检索摘要，正文定位请用 read_material 定位");
                continue;
            }
            var m = svc.FindMaterial(h.Id);
            var frags = svc.MaterialFragments(h.Id);
            var kind = ProjectTools.LocatorKindOf(m, frags);
            var head = m == null ? h.Title : $"《{m.FileName}》v{m.DocVersion}";
            sb.AppendLine($"- [{h.Kind}] {head}（id={h.Id}，全文 {text.Length} 字符，定位：{ProjectTools.LocatorLabel(kind, m?.ExtractStatus)}）");
            var locs = TextLocator.Locate(text, q, 3);
            if (locs.Count == 0)
            {
                sb.AppendLine($"  （未能定位到具体位置；可用 read_material(material_id=\"{h.Id}\", offset=…) 分页读取）");
                sb.AppendLine("  结构化定位：该命中来自全文检索摘要，正文定位请用 read_material 定位");
                continue;
            }
            var n = 0;
            foreach (var loc in locs)
            {
                n++;
                sb.AppendLine($"  命中 {n}：{TextLocator.Format(loc, 240)}");
                // 结构化定位：把字符偏移换算回原文坐标（PDF 第几页 / Excel 第几行），让引用能回到原文
                sb.AppendLine($"  结构化定位：{ProjectTools.StructuredLocation(frags, loc, kind)}");
                sb.AppendLine($"  直读：read_material(material_id=\"{h.Id}\", offset={Math.Max(0, loc.Offset - 200)}, limit=1200)");
            }
        }
        return Task.FromResult(ToolResult.Ok(sb.ToString()));
    }
}

sealed class ReadMaterial(IProjectScope scope) : ITool
{
    public string Name => "read_material";
    public string Description => "读取资料抽取后的文本（分页）。material_id 来自资料清单或检索结果；"
        + "传 query 可由服务端定位到命中处直接返回上下文（推荐），不传则按 offset/limit 分页。"
        + "命中会附带结构化定位（PDF 第几页 / Word 第几段 / Excel 第几行 / PPT 第几张）；旧资料只有字符偏移与行号。";
    public JsonObject Schema => ProjectTools.WithPid(ToolArgs.Schema(new[] { "material_id" },
        ("material_id", "string", "资料 ID"), ("offset", "integer", "起始字符偏移"), ("limit", "integer", "长度，最大 12000"), ("query", "string", "检索词；给出后自动定位命中处返回上下文")));
    public ToolCategory Category => ToolCategory.ReadOnly;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        var (svc, pid, err) = ProjectTools.Resolve(scope, a, c); if (err != null) return Task.FromResult(err);
        // 本地资料读取与联网搜索共用同一配额（不可通过换通道绕过）
        if (c.SearchGuard is { } g)
        {
            var v = g.NoteLocalRetrieval(c.SearchScope, c.SearchTree);
            if (!v.Allowed) return Task.FromResult(ToolResult.Ok(v.Message!));
        }
        Material m;
        try { m = svc.GetChild<Material>(ProjectService.CMaterial, pid, ToolArgs.Str(a, "material_id")); } catch (NotFoundException) { return Task.FromResult(ToolResult.Fail("资料不存在", "not_found")); }
        var text = svc.MaterialText(m.Id);
        if (string.IsNullOrEmpty(text)) return Task.FromResult(ToolResult.Fail($"资料「{m.FileName}」没有可用文本（抽取状态：{m.ExtractStatus}）", "no_text"));

        // 片段坐标：新版资料有页/段/行坐标，旧资料只有字符偏移与行号——头部必须如实说明定位能力
        var frags = svc.MaterialFragments(m.Id);
        var kind = ProjectTools.LocatorKindOf(m, frags);

        var head = $"《{m.FileName}》v{m.DocVersion}（id={m.Id}，总长 {text.Length} 字符，定位：{ProjectTools.LocatorLabel(kind, m?.ExtractStatus)}）";
        var query = ToolArgs.Str(a, "query");
        if (query.Length > 0)
        {
            var locs = TextLocator.Locate(text, query, 3);
            if (locs.Count == 0)
                return Task.FromResult(ToolResult.Ok($"{head}\n未能在资料中找到「{query}」。可改用其它检索词，或用 offset 分页读取。"));
            var sb = new StringBuilder(head);
            // 文档开头（表头/字段顺序参考）：表格类资料里答案常在命中行右侧的其它列，没有列名模型无法对号入座
            var docHead = text.Length > 600 ? text[..600].Replace("\r", "") : text.Replace("\r", "");
            sb.AppendLine($"\n文档开头（列名参考）：\n{docHead}\n（以上为资料前 600 字，用于确认各列含义）");
            var n = 0;
            foreach (var loc in locs)
            {
                n++;
                sb.AppendLine($"\n命中 {n}：{TextLocator.Format(loc, 800)}");
                // 命中整行：表格资料的一行就是一条记录（含全部列），比上下文窗口更能直接回答「属于几级公司」这类问题
                var row = TextLocator.LineAt(text, loc.Offset);
                if (row.Length > 0) sb.AppendLine($"命中行（第 {loc.Line} 行，完整）：{row}");
                // 结构化定位：把字符偏移换算回原文坐标（PDF 第几页 / Excel 第几行），引用才能落回原文
                sb.AppendLine($"结构化定位：{ProjectTools.StructuredLocation(frags, loc, kind)}");
            }
            return Task.FromResult(ToolResult.Ok(sb.ToString()));
        }

        var off = Math.Clamp(ToolArgs.Int(a, "offset", 0), 0, text.Length); var len = Math.Clamp(ToolArgs.Int(a, "limit", 8000), 1, 12000);
        var seg = text.Substring(off, Math.Min(len, text.Length - off));
        var line = TextLocator.LineOf(text, off);
        var more = off + seg.Length < text.Length ? $"\n[下一页 offset={off + seg.Length}（约第 {TextLocator.LineOf(text, off + seg.Length)} 行）]" : "";
        return Task.FromResult(ToolResult.Ok($"{head}（从第 {line} 行开始）\n{seg}{more}"));
    }
}

sealed class ProposeThesis(IProjectScope scope) : ITool
{
    public string Name => "propose_thesis";
    public string Description => "提交命题：团队要验证的判断，例如「头部客户续约率高」。命题有领域、负责人、重要性与待验证问题；"
        + "importance 取 normal / important / critical（默认 normal），important 与 critical 的结论需要团队长签发。";
    public JsonObject Schema => ProjectTools.WithPid(ToolArgs.Schema(new[] { "statement" },
        ("domain", "string", "领域，如 客户/竞争/财务（可选）"),
        ("statement", "string", "命题陈述：团队要验证的判断"),
        ("importance", "string", "重要性：normal / important / critical，默认 normal"),
        ("owner_user_id", "string", "负责人账号 ID（可选）"),
        ("due_at", "string", "复核期限，ISO 时间，如 2026-12-31T18:00:00Z（可选）"),
        ("open_questions", "array", "待验证问题，字符串数组（可选）")));
    public ToolCategory Category => ToolCategory.WorkspaceWrite;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        // 研究档案也是项目数据：写入前同样要走可见性判定（共享项目看成员资格），否则 Agent 能往看不见的项目里塞结论
        var (_, pid, err) = ProjectTools.Resolve(scope, a, c); if (err != null) return Task.FromResult(err);
        // 写入实现在宿主层，Projects 层不能直接引用，只能经 ToolContext.Services 取；取不到就如实说不可用，绝不假装写成功
        var sink = c.Services?.GetService(typeof(IResearchSink)) as IResearchSink;
        if (sink == null) return Task.FromResult(ToolResult.Fail("当前环境未启用研究域写入能力", "unavailable"));

        var statement = ToolArgs.Str(a, "statement").Trim();
        if (statement.Length == 0) return Task.FromResult(ToolResult.Fail("命题陈述不能为空", "invalid_arguments"));
        var importance = ToolArgs.Str(a, "importance");
        if (importance.Length == 0) importance = ThesisImportance.Normal;
        // 重要性决定结论是否需要团队长签发，非法取值必须报错而不是悄悄降级成 normal
        if (Array.IndexOf(ThesisImportance.All, importance) < 0)
            return Task.FromResult(ToolResult.Fail("重要性只能是 normal / important / critical", "invalid_arguments"));
        DateTimeOffset? dueAt = null;
        var dueRaw = ToolArgs.Str(a, "due_at");
        if (dueRaw.Length > 0)
        {
            if (!DateTimeOffset.TryParse(dueRaw, out var due))
                return Task.FromResult(ToolResult.Fail("due_at 不是合法时间（请用 ISO 时间，如 2026-12-31T18:00:00Z）", "invalid_arguments"));
            dueAt = due;
        }
        var questions = (a["open_questions"] as JsonArray)?
            .Select(x => x?.ToString().Trim() ?? "").Where(x => x.Length > 0).ToList() ?? new List<string>();

        Thesis t;
        try
        {
            t = sink.CreateThesis(pid, ToolArgs.Str(a, "domain"), statement, importance,
                ToolArgs.Str(a, "owner_user_id"), dueAt, questions, ProjectTools.Actor(c));
        }
        catch (ArgumentException ex) { return Task.FromResult(ToolResult.Fail("命题未创建：" + ex.Message, "invalid_arguments")); }
        catch (Exception ex) { return Task.FromResult(ToolResult.Fail("命题未创建：" + ex.Message, "write_failed")); }

        // 回执要带 ID 与重要性：模型后续要靠 thesisId 挂证据、提提案，靠重要性判断要不要请团队长签发
        var s = $"已建命题「{t.Statement}」（重要性：{ThesisImportance.Label(t.Importance)}，id={t.Id}）";
        ProjectTools.Receipt(c, "propose_thesis", pid, s);
        return Task.FromResult(ToolResult.Ok(s));
    }
}

sealed class ProposeEvidence(IProjectScope scope) : ITool
{
    public string Name => "propose_evidence";
    public string Description => "提交证据：支持（support）或反驳（refute）某个命题。证据必须指向具体来源 —— 项目资料版本 + 定位符 + 原文选段，"
        + "或网页来源（url）；否则无法回跳核对，证据不算数。locator 形如 pdf.p12 / xlsx.Sheet1!r12 / web.<captureId>。";
    public JsonObject Schema => ProjectTools.WithPid(ToolArgs.Schema(new[] { "quote" },
        ("thesis_id", "string", "关联的命题 ID（可选，留空表示暂未归入命题）"),
        ("direction", "string", "方向：support / refute，默认 support"),
        ("material_id", "string", "来源资料 ID（网页来源可留空）"),
        ("material_version", "integer", "资料版本号，默认 0"),
        ("locator", "string", "可回跳的定位符，如 pdf.p12 / xlsx.Sheet1!r12"),
        ("quote", "string", "引用原文选段"),
        ("data_period", "string", "数据期间，如 2024Q3（可选）"),
        ("url", "string", "外部网页地址（网页来源用，可选）")));
    public ToolCategory Category => ToolCategory.WorkspaceWrite;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        var (_, pid, err) = ProjectTools.Resolve(scope, a, c); if (err != null) return Task.FromResult(err);
        var sink = c.Services?.GetService(typeof(IResearchSink)) as IResearchSink;
        if (sink == null) return Task.FromResult(ToolResult.Fail("当前环境未启用研究域写入能力", "unavailable"));

        var direction = ToolArgs.Str(a, "direction");
        if (direction.Length == 0) direction = "support";
        if (direction is not ("support" or "refute"))
            return Task.FromResult(ToolResult.Fail("证据方向只能是 support / refute", "invalid_arguments"));
        var quote = ToolArgs.Str(a, "quote").Trim();
        if (quote.Length == 0) return Task.FromResult(ToolResult.Fail("证据必须带引用原文", "invalid_arguments"));
        var materialId = ToolArgs.Str(a, "material_id");
        var url = ToolArgs.Str(a, "url");
        // 证据的价值在能回跳到来源：既没有资料也没有网页，等于一条无法核对的说法
        if (materialId.Length == 0 && url.Length == 0)
            return Task.FromResult(ToolResult.Fail("证据必须指向项目资料（material_id）或网页来源（url）", "invalid_arguments"));

        Evidence e;
        try
        {
            e = sink.AddEvidence(pid, ToolArgs.Str(a, "thesis_id"), direction, materialId,
                ToolArgs.Int(a, "material_version", 0), ToolArgs.Str(a, "locator"), quote,
                ToolArgs.Str(a, "data_period"), url, ProjectTools.Actor(c));
        }
        catch (ArgumentException ex) { return Task.FromResult(ToolResult.Fail("证据未登记：" + ex.Message, "invalid_arguments")); }
        catch (Exception ex) { return Task.FromResult(ToolResult.Fail("证据未登记：" + ex.Message, "write_failed")); }

        // 回执带定位符：模型要看到引用能回跳，才知道这条证据可被核对
        var dir = direction == "support" ? "支持" : "反驳";
        var src = e.Locator.Length > 0 ? e.Locator : (e.Url.Length > 0 ? e.Url : "无定位符");
        var s = $"已登记{dir}证据（id={e.Id}，定位：{src}）";
        ProjectTools.Receipt(c, "propose_evidence", pid, s);
        return Task.FromResult(ToolResult.Ok(s));
    }
}

sealed class SubmitProposalTool(IProjectScope scope) : ITool
{
    public string Name => "submit_proposal";
    public string Description => "把结论提交到项目共享待审区，由人确认后才成为正式记录；重要 / 关键命题的结论与正式初筛结论需要团队长签发。"
        + "kind：thesis（payload 至少含 thesisId，可选 currentJudgment / importance）/ evidence（payload 含 direction / materialId / materialVersion / locator / quote）"
        + "/ screening（payload 含 conclusion / recommendation / rationale）。preview 写清「确认时要看到什么」。";
    public JsonObject Schema => ProjectTools.WithPid(ToolArgs.Schema(new[] { "kind", "payload" },
        ("kind", "string", "提案类型：thesis / evidence / screening"),
        ("payload", "object", "提案内容（键随 kind 而定）"),
        ("preview", "string", "人类可读的预览：确认时要看到什么"),
        ("target_version", "integer", "目标对象版本号，默认 0")));
    public ToolCategory Category => ToolCategory.WorkspaceWrite;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        var (_, pid, err) = ProjectTools.Resolve(scope, a, c); if (err != null) return Task.FromResult(err);
        var sink = c.Services?.GetService(typeof(IResearchSink)) as IResearchSink;
        if (sink == null) return Task.FromResult(ToolResult.Fail("当前环境未启用研究域写入能力", "unavailable"));

        var kind = ToolArgs.Str(a, "kind");
        if (kind is not ("thesis" or "evidence" or "screening"))
            return Task.FromResult(ToolResult.Fail("kind 只能是 thesis / evidence / screening", "invalid_arguments"));
        var payload = a["payload"] as JsonObject;
        if (payload == null) return Task.FromResult(ToolResult.Fail("payload 必须是对象（键随 kind 而定）", "invalid_arguments"));
        // 缺关键键在这里就要拦：等到人点「采纳」才发现载荷缺字段，评审时间会被白白浪费
        var missing = MissingKey(kind, payload);
        if (missing.Length > 0)
            return Task.FromResult(ToolResult.Fail($"kind={kind} 的 payload 缺少必填键：{missing}", "invalid_arguments"));
        var preview = ToolArgs.Str(a, "preview").Trim();
        if (preview.Length == 0)
            return Task.FromResult(ToolResult.Fail("preview 不能为空：确认的人要先看到「确认时要看到什么」", "invalid_arguments"));

        Proposal p;
        try
        {
            // 来源运行 ID 记进提案，评审时能回溯到是哪一次 Agent 运行提出的
            p = sink.SubmitProposal(pid, kind, payload.ToJsonString(), preview,
                ToolArgs.Int(a, "target_version", 0), ProjectTools.Actor(c), c.RunId.ToString());
        }
        catch (ArgumentException ex) { return Task.FromResult(ToolResult.Fail("提案未提交：" + ex.Message, "invalid_arguments")); }
        catch (Exception ex) { return Task.FromResult(ToolResult.Fail("提案未提交：" + ex.Message, "write_failed")); }

        var s = $"已提交待审提案（id={p.Id}，类型：{kind}），由团队长 / 有权者确认后才成为正式记录";
        ProjectTools.Receipt(c, "submit_proposal", pid, s);
        return Task.FromResult(ToolResult.Ok(s));
    }

    /// <summary>按提案类型给出载荷必填键（宿主层采纳时会按同一口径校验，这里提前拦一次）。</summary>
    private static string MissingKey(string kind, JsonObject payload)
    {
        switch (kind)
        {
            case "thesis":
                return Str(payload, "thesisId").Length == 0 ? "thesisId" : "";
            case "evidence":
                return Str(payload, "quote").Length == 0 ? "quote" : "";
            case "screening":
                return Str(payload, "conclusion").Length == 0 ? "conclusion" : "";
            default:
                return "";
        }
    }

    private static string Str(JsonObject o, string k) => o[k]?.ToString().Trim() ?? "";
}

sealed class GenerateReportTool(IProjectScope scope) : ITool
{
    public string Name => "generate_project_report";
    public string Description => "根据项目当前数据生成进展报告（概览、进度、风险、建议、最近日志），保存到项目报告列表。";
    public JsonObject Schema => ProjectTools.WithPid(ToolArgs.Schema(null));
    public ToolCategory Category => ToolCategory.WorkspaceWrite;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        var (svc, pid, err) = ProjectTools.Resolve(scope, a, c); if (err != null) return Task.FromResult(err);
        var rep = svc.GenerateReport(pid, ProjectTools.Actor(c), c.RunId.ToString());
        ProjectTools.Receipt(c, "report", pid, $"已生成报告「{rep.Title}」");
        return Task.FromResult(ToolResult.Ok(rep.Content));
    }
}

/// <summary>
/// 会后跟进候选：Agent 从访谈纪要里提取的决定 / 承诺 / 问题。
///
/// 为什么要做成「候选」而不是直接建任务：
/// - **候选是草稿**：Agent 提取的东西必须由人确认后才写入正式记录（承诺 → 任务，决定 → 工作日志，问题 → 待验证问题）；
/// - **无出处不编造**：既没有原文选段也没有定位符时，服务端会如实落成「待澄清」，工具要把这一点回执里说清楚；
/// - **回链原文**：每条候选都带 quote / locator，人才能跳回纪要原话核对。
/// </summary>
sealed class SubmitFollowUpTool(IProjectScope scope) : ITool
{
    public string Name => "submit_followup";
    public string Description => "从访谈纪要里提取出的决定 / 承诺 / 问题，提交成一条会后跟进候选。"
        + "提交后只是**待人确认的草稿**，不会直接变成任务或正式记录——人确认后才落地（承诺 → 任务，决定 → 工作日志，问题 → 待验证问题）。"
        + "type：decision（决定）/ actionItem（承诺，默认）/ question（问题）。"
        + "尽量带出处：quote（逐字摘录的原话）+ locator（可回跳定位符，如 pdf.p12 / xlsx.Sheet1!r12）；"
        + "两者都没有时服务端会如实标成「待澄清」，不会替它编出处。"
        + "owner 不知道就留空（不得编造）；时间用 due_raw 记原话（如「周五前」），只有能给出确切日期时才填 due_date。";
    public JsonObject Schema => ProjectTools.WithPid(ToolArgs.Schema(new[] { "title" },
        ("type", "string", "类型：decision / actionItem / question，默认 actionItem"),
        ("title", "string", "一句话标题"),
        ("detail", "string", "具体内容"),
        ("owner", "string", "责任人；不知道就留空，不要编造"),
        ("due_raw", "string", "原话里的时间表述，如「周五前」（可选）"),
        ("due_date", "string", "确切到期日，ISO 日期如 2026-12-31（可选）"),
        ("quote", "string", "出处原话，逐字摘录"),
        ("locator", "string", "定位符，如 pdf.p12 / xlsx.Sheet1!r12"),
        ("source_material_id", "string", "纪要资料 ID（可选）")));
    public ToolCategory Category => ToolCategory.WorkspaceWrite;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        // 跟进候选属于项目数据：写入前同样要走可见性判定（共享项目看成员资格），否则 Agent 能往看不见的项目里塞候选
        var (_, pid, err) = ProjectTools.Resolve(scope, a, c); if (err != null) return Task.FromResult(err);
        // 写入实现在宿主层（跟进落在共享项目库），Projects 层不能直接引用，只能经 ToolContext.Services 取；取不到就如实说不可用
        var sink = c.Services?.GetService(typeof(IFollowUpSink)) as IFollowUpSink;
        if (sink == null) return Task.FromResult(ToolResult.Fail("当前环境未启用会后跟进能力", "unavailable"));

        var type = ToolArgs.Str(a, "type");
        if (type.Length == 0) type = FollowUpTypes.ActionItem;
        // 类型非法必须报错：悄悄降级成 actionItem 会把「决定」记成「承诺」
        if (Array.IndexOf(FollowUpTypes.All, type) < 0)
            return Task.FromResult(ToolResult.Fail("类型只能是 decision / actionItem / question", "invalid_arguments"));
        var title = ToolArgs.Str(a, "title").Trim();
        if (title.Length == 0) return Task.FromResult(ToolResult.Fail("标题不能为空", "invalid_arguments"));
        DateTimeOffset? dueDate = null;
        var dueText = ToolArgs.Str(a, "due_date").Trim();
        if (dueText.Length > 0)
        {
            if (!DateTimeOffset.TryParse(dueText, out var due))
                return Task.FromResult(ToolResult.Fail("due_date 不是合法日期（请用 ISO 日期，如 2026-12-31）", "invalid_arguments"));
            dueDate = due;
        }

        FollowUp f;
        try
        {
            f = sink.SubmitFollowUp(pid, type, title, ToolArgs.Str(a, "detail"), ToolArgs.Str(a, "owner"),
                ToolArgs.Str(a, "due_raw"), dueDate, ToolArgs.Str(a, "quote"), ToolArgs.Str(a, "locator"),
                ToolArgs.Str(a, "source_material_id"), ProjectTools.Actor(c));
        }
        catch (ArgumentException ex) { return Task.FromResult(ToolResult.Fail("跟进候选未提交：" + ex.Message, "invalid_arguments")); }
        catch (Exception ex) { return Task.FromResult(ToolResult.Fail("跟进候选未提交：" + ex.Message, "write_failed")); }

        // 回执必须说清这条落成了什么状态：草稿 = 待人确认；待澄清 = 服务端因为没有出处而如实标记，不能含糊过去
        var loc = !string.IsNullOrWhiteSpace(f.Locator) ? f.Locator
            : (!string.IsNullOrWhiteSpace(f.Quote) ? "仅原文选段（无定位符）" : "无出处");
        var s = $"已提交会后跟进候选「{f.Title}」（类型：{FollowUpTypes.TypeLabel(f.Type)}，状态：{FollowUpTypes.StatusLabel(f.Status)}，定位：{loc}）";
        if (f.Status == "needsClarify") s += "；缺少出处，已标为待澄清，请补上原文选段或由人手工录入";
        ProjectTools.Receipt(c, "submit_followup", pid, s);
        return Task.FromResult(ToolResult.Ok(s));
    }
}

/// <summary>列出本项目的会后跟进候选。与提交工具一样经宿主层读取：跟进存在共享项目库，项目服务读不到。</summary>
sealed class ListFollowUpsTool(IProjectScope scope) : ITool
{
    /// <summary>状态取值（与 FollowUpTypes.StatusLabel 对应）。</summary>
    private static readonly string[] Statuses = { "draft", "pending", "needsClarify", "confirmed", "rejected" };

    public string Name => "list_followups";
    public string Description => "列出本项目的会后跟进候选（决定 / 承诺 / 问题）。"
        + "status 可选：draft（草稿）/ pending（待确认）/ needsClarify（待澄清）/ confirmed（已确认）/ rejected（已否决）；不填则全部。"
        + "每条带类型、状态、责任人、时间与定位符，便于回到纪要原话核对。";
    public JsonObject Schema => ProjectTools.WithPid(ToolArgs.Schema(null,
        ("status", "string", "状态过滤：draft / pending / needsClarify / confirmed / rejected（可选）")));
    public ToolCategory Category => ToolCategory.WorkspaceWrite;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        var (_, pid, err) = ProjectTools.Resolve(scope, a, c); if (err != null) return Task.FromResult(err);
        var sink = c.Services?.GetService(typeof(IFollowUpSink)) as IFollowUpSink;
        if (sink == null) return Task.FromResult(ToolResult.Fail("当前环境未启用会后跟进能力", "unavailable"));

        var status = ToolArgs.Str(a, "status").Trim();
        if (status.Length > 0 && Array.IndexOf(Statuses, status) < 0)
            return Task.FromResult(ToolResult.Fail("状态只能是 draft / pending / needsClarify / confirmed / rejected", "invalid_arguments"));

        IReadOnlyList<FollowUp> list;
        try { list = sink.ListFollowUps(pid, status.Length == 0 ? null : status); }
        catch (Exception ex) { return Task.FromResult(ToolResult.Fail("跟进候选读取失败：" + ex.Message, "read_failed")); }
        if (list.Count == 0) return Task.FromResult(ToolResult.Ok("没有符合条件的跟进候选"));

        var sb = new StringBuilder();
        foreach (var f in list)
        {
            // 责任人提取不到就写「待确认」，不能显示成空 —— 让人一眼看出这条还没落实人
            var owner = string.IsNullOrWhiteSpace(f.Owner) ? "责任人待确认" : f.Owner;
            var due = !string.IsNullOrWhiteSpace(f.DueRaw) ? f.DueRaw : (f.DueDate is { } d ? d.ToString("yyyy-MM-dd") : "时间未提");
            var loc = !string.IsNullOrWhiteSpace(f.Locator) ? f.Locator : "无定位符";
            sb.AppendLine($"- [{FollowUpTypes.TypeLabel(f.Type)}·{FollowUpTypes.StatusLabel(f.Status)}] {f.Title}（责任人 {owner}｜时间 {due}｜定位 {loc}｜id={f.Id}）");
            if (!string.IsNullOrWhiteSpace(f.Quote)) sb.AppendLine($"  原文：{Short(f.Quote, 120)}");
        }
        return Task.FromResult(ToolResult.Ok(sb.ToString()));
    }

    /// <summary>原文摘录截断：列表要能一眼扫完，长引用丢给详情页看。</summary>
    private static string Short(string s, int n) => s.Length <= n ? s : s[..n] + "…";
}

/// <summary>
/// 投委会 Memo 草稿分段。
///
/// 口径：
/// - **草稿不是结论**：Agent 写进去的每一段都标 <c>fromAgent=true</c>，界面上显示「Agent 草稿·待人编辑」；
///   结论（Outcome）只能由投委会投票与冻结产生，工具碰不到；
/// - **一次一段**：每段一个「标题 + 正文」，要写多段就多次调用（section_id 留空即新增一段）；
/// - **不编造**：标题与正文都必须由模型依据已有材料与结论写出来，工具只做落库，不生成内容。
/// </summary>
sealed class DraftICMemoTool(IProjectScope scope) : ITool
{
    public string Name => "draft_ic_memo";
    public string Description => "根据项目已有材料与结论，生成投委会 Memo 的**分段草稿**（每段一个标题 + 正文），供人编辑后再定稿。"
        + "写入的每一段都标记为「Agent 草稿」，界面上会提示需要人编辑确认 —— **这只是草稿，不是投委会结论**。"
        + "一次调用只写一段；要写多段就多次调用。section_id 留空表示新增一段；填了 section_id 表示改写该段。"
        + "decision_id 为投委会决议 ID；标题与正文必须基于已有材料与结论，不要凭空编造。";
    public JsonObject Schema => ProjectTools.WithPid(ToolArgs.Schema(new[] { "decision_id", "title", "body" },
        ("decision_id", "string", "投委会决议 ID"),
        ("section_id", "string", "要改写的 Memo 分段 ID（可选；留空表示新增一段）"),
        ("title", "string", "分段标题"),
        ("body", "string", "分段正文")));
    public ToolCategory Category => ToolCategory.WorkspaceWrite;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        // Memo 分段属于项目数据：写入前同样要走可见性判定（共享项目看成员资格），否则 Agent 能往看不见的项目里塞草稿
        var (_, pid, err) = ProjectTools.Resolve(scope, a, c); if (err != null) return Task.FromResult(err);
        // 写入实现在宿主层（投委会决议在共享项目库），Projects 层不能直接引用，只能经 ToolContext.Services 取；取不到就如实说不可用
        var sink = c.Services?.GetService(typeof(IICSink)) as IICSink;
        if (sink == null) return Task.FromResult(ToolResult.Fail("当前环境未启用投委会能力", "unavailable"));

        var decisionId = ToolArgs.Str(a, "decision_id").Trim();
        if (decisionId.Length == 0)
            return Task.FromResult(ToolResult.Fail("decision_id 不能为空（需要投委会决议 ID）", "invalid_arguments"));
        var title = ToolArgs.Str(a, "title").Trim();
        if (title.Length == 0)
            return Task.FromResult(ToolResult.Fail("分段标题不能为空", "invalid_arguments"));
        var body = ToolArgs.Str(a, "body").Trim();
        if (body.Length == 0)
            return Task.FromResult(ToolResult.Fail("分段正文不能为空", "invalid_arguments"));
        var sectionId = ToolArgs.Str(a, "section_id").Trim();

        ICDecision d;
        try
        {
            // fromAgent 恒为 true：Agent 写的东西永远是草稿，人编辑后才算数
            d = sink.UpsertMemoSection(pid, decisionId, sectionId.Length > 0 ? sectionId : null, title, body, true, ProjectTools.Actor(c));
        }
        catch (NotFoundException ex) { return Task.FromResult(ToolResult.Fail("Memo 未写入：" + ex.Message, "not_found")); }
        catch (ConflictException ex) { return Task.FromResult(ToolResult.Fail("Memo 未写入：" + ex.Message, "conflict")); }
        catch (ArgumentException ex) { return Task.FromResult(ToolResult.Fail("Memo 未写入：" + ex.Message, "invalid_arguments")); }
        catch (Exception ex) { return Task.FromResult(ToolResult.Fail("Memo 未写入：" + ex.Message, "write_failed")); }

        // 回执要能定位到第几段：人打开 Memo 要能对上是哪一段待编辑
        var idx = -1;
        if (sectionId.Length > 0)
        {
            var hit = d.Sections.FindIndex(x => x.Id == sectionId);
            if (hit >= 0) idx = hit;
        }
        // 找不到既有分段（留空新增，或宿主按新增处理）时，落在最后一段
        if (idx < 0) idx = d.Sections.Count - 1;
        var s = $"已写入 Memo 草稿第 {Math.Max(1, idx + 1)} 段（待人编辑确认）";
        ProjectTools.Receipt(c, "draft_ic_memo", pid, s);
        return Task.FromResult(ToolResult.Ok(s));
    }
}

/// <summary>
/// 项目要素嗅探（0.9.5）：Agent 把产出里的项目要素交上来，**待人确认**后才落进项目。
///
/// 口径：
/// - **要素不是结论**：交上来的是"这次产出里出现了这些字段"，签发权仍在人手里；
/// - **必须有出处**：source_quote（原文选段）与 source_artifact（产出文件）至少给一个，
///   两者都空 = 说不清从哪儿读来的，不予采信；
/// - **金额只收纯数字**：单位写在 amount_unit（默认万元）。"5亿"这种带单位的写法不算数，
///   与台账导入（0.9.1）的口径一致 —— 猜错单位比不填更糟；
/// - **不强制绑项目**：研究可能没挂在任何项目上，所以 project_id 可省；
///   给了就必须可见，不可见按 not_found 拒掉。
/// </summary>
sealed class SubmitProjectFactsTool(IProjectScope scope) : ITool
{
    public string Name => "submit_project_facts";
    public string Description => "把项目要素（公司名、赛道、轮次、融资金额、投前估值、负责人、一句话观点等）从产出中提取出来提交，"
        + "系统会存成**待确认的要素卡**，人看过、认了，才会补进已有项目或新建项目。"
        + "适合在研究、一页纸、尽调这类产出做完后调用，省得人再手工誊台账。"
        + "必须给出出处：source_quote（原文选段）或 source_artifact（产出文件名）至少一个，否则不予采信。"
        + "金额只填纯数字，单位写在 amount_unit（默认万元）。";
    public JsonObject Schema => ProjectTools.WithPid(ToolArgs.Schema(new[] { "company_name" },
        ("company_name", "string", "公司名称（必填；没有公司名就没法建项目）"),
        ("name", "string", "项目名（可选，缺省用公司名）"),
        ("sector", "string", "赛道（可选）"),
        ("round", "string", "轮次（可选）"),
        ("raise_amount", "number", "融资金额（可选，纯数字，单位见 amount_unit）"),
        ("valuation", "number", "投前估值（可选，纯数字，单位见 amount_unit）"),
        ("amount_unit", "string", "金额单位，默认 万元（可选）"),
        ("owner_name", "string", "负责人（可选）"),
        ("team", "string", "投资归属 / 团队（可选）"),
        ("one_liner_opinion", "string", "一句话观点（可选）"),
        ("description", "string", "项目描述（可选）"),
        ("source_quote", "string", "原文选段：这些要素是从哪句话读出来的（与 source_artifact 至少给一个）"),
        ("source_artifact", "string", "产出文件名，如一页纸的 HTML/PDF（与 source_quote 至少给一个）")));
    public ToolCategory Category => ToolCategory.WorkspaceWrite;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        // project_id 可省：研究可能没挂在任何项目上。给了就必须可见 —— 不许往看不见的项目上挂出处。
        var pid = ProjectTools.PidOf(a, c);
        if (!string.IsNullOrEmpty(pid) && scope.Resolve(c.UserId, pid) == null)
            return Task.FromResult(ToolResult.Fail("项目不存在或无权访问", "not_found"));

        var sink = c.Services?.GetService(typeof(IProjectFactsSink)) as IProjectFactsSink;
        if (sink == null) return Task.FromResult(ToolResult.Fail("当前环境未启用项目要素写入能力", "unavailable"));

        var company = ToolArgs.Str(a, "company_name").Trim();
        if (company.Length == 0)
            return Task.FromResult(ToolResult.Fail("公司名称不能为空（没有公司名就没法建项目）", "invalid_arguments"));

        // 金额只收纯数字：带"亿/万"的口径写法会让单位与数值对不上，宁可报错也不要猜
        if (!TryAmount(a, "raise_amount", out var raise))
            return Task.FromResult(ToolResult.Fail("融资金额必须是纯数字（单位写在 amount_unit，如 amount_unit=\"万元\"）", "invalid_arguments"));
        if (!TryAmount(a, "valuation", out var valuation))
            return Task.FromResult(ToolResult.Fail("投前估值必须是纯数字（单位写在 amount_unit，如 amount_unit=\"万元\"）", "invalid_arguments"));

        var quote = ToolArgs.Str(a, "source_quote").Trim();
        var artifact = ToolArgs.Str(a, "source_artifact").Trim();
        if (quote.Length == 0 && artifact.Length == 0)
            return Task.FromResult(ToolResult.Fail("要素必须有出处：给出原文选段（source_quote）或产出文件名（source_artifact），否则不予采信", "invalid_arguments"));

        var facts = new ProjectFacts
        {
            SourceRunId = c.RunId.ToString(),
            SourceConversationId = c.ConversationId?.ToString() ?? "",
            SourceAgentId = c.Agent?.Id.ToString() ?? "",
            SourceQuote = quote,
            SourceArtifact = artifact,
            CompanyName = company,
            Name = ToolArgs.Str(a, "name").Trim(),
            Sector = ToolArgs.Str(a, "sector").Trim(),
            Round = ToolArgs.Str(a, "round").Trim(),
            RaiseAmount = raise,
            Valuation = valuation,
            AmountUnit = ToolArgs.Str(a, "amount_unit").Trim(),
            OwnerName = ToolArgs.Str(a, "owner_name").Trim(),
            Team = ToolArgs.Str(a, "team").Trim(),
            OneLinerOpinion = ToolArgs.Str(a, "one_liner_opinion").Trim(),
            Description = ToolArgs.Str(a, "description").Trim(),
        };
        if (facts.AmountUnit.Length == 0) facts.AmountUnit = "万元";

        ProjectFacts card;
        try
        {
            card = sink.Submit(c.UserId, string.IsNullOrEmpty(pid) ? null : pid, facts, ProjectTools.Actor(c));
        }
        catch (ArgumentException ex) { return Task.FromResult(ToolResult.Fail("要素未提交：" + ex.Message, "invalid_arguments")); }
        catch (Exception ex) { return Task.FromResult(ToolResult.Fail("要素未提交：" + ex.Message, "write_failed")); }

        // 回执要说清"交了哪些字段"：模型后面要靠它确认自己交全了没
        var picked = new List<string>();
        void Pick(string label, string v) { if (!string.IsNullOrWhiteSpace(v)) picked.Add($"{label}={v}"); }
        Pick("公司", facts.CompanyName); Pick("项目名", facts.Name); Pick("赛道", facts.Sector); Pick("轮次", facts.Round);
        if (facts.RaiseAmount > 0) Pick("融资金额", facts.RaiseAmount.ToString("0.##") + facts.AmountUnit);
        if (facts.Valuation > 0) Pick("投前估值", facts.Valuation.ToString("0.##") + facts.AmountUnit);
        Pick("负责人", facts.OwnerName); Pick("投资归属", facts.Team); Pick("一句话观点", facts.OneLinerOpinion);
        var s = $"已提交项目要素「{card.CompanyName}」（待人确认后才落进项目）"
            + (picked.Count > 0 ? $"｜{string.Join("、", picked)}" : "")
            + (string.IsNullOrEmpty(pid) ? "" : $"｜来源项目：{pid}");
        ProjectTools.Receipt(c, "submit_project_facts", pid ?? "", s);
        return Task.FromResult(ToolResult.Ok(s));
    }

    /// <summary>取纯数字金额；非数字（或带单位）一律判失败 —— 由调用方转成明确的报错。</summary>
    static bool TryAmount(JsonObject a, string key, out double value)
    {
        value = 0;
        var node = a[key];
        if (node == null) return true;
        if (node is JsonValue jv)
        {
            if (jv.TryGetValue<double>(out var d)) { value = d; return true; }
            // 字符串形态的数字也收，但带单位的写法不收
            if (jv.TryGetValue<string>(out var s))
            {
                s = s.Trim();
                if (s.Length == 0) return true;
                if (double.TryParse(s, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var p))
                { value = p; return true; }
                return false;
            }
            // 整数/长整/小数形态（进程内构造的 JsonValue）：取它的 JSON 字面量再解析。
            // 只认 double 会在进程内构造时把合法金额误判成"非数字"。
            var raw = jv.ToJsonString();
            if (double.TryParse(raw, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var q))
            { value = q; return true; }
            return false;
        }
        return false;
    }
}
