using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace YGServer.Kernel;

public sealed class RunRequest
{
    public required AgentDefinition Agent { get; init; }
    public required ModelConfig Model { get; init; }
    public List<ChatMessage> History { get; init; } = new();
    public required ChatMessage UserMessage { get; init; }
    public List<ChatMessage> Resumed { get; init; } = new();
    public string? CustomPrompt { get; init; }
    public string? ProjectSnapshot { get; init; }
    public string? ProjectId { get; init; }
    public string? UserAbout { get; init; }
    /// <summary>长期记忆片段（核心记忆 + 用户画像），由记忆引擎生成。</summary>
    public string? Memory { get; init; }
    /// <summary>任务树共享预算（为空则不做预算管控）。</summary>
    public TaskTreeBudget? Budget { get; init; }
    /// <summary>预算作用域 ID（默认用根运行 ID）。</summary>
    public string? BudgetScopeId { get; init; }
    /// <summary>验收标准（给完成门用；非空时走影子模式核对）。</summary>
    public IReadOnlyList<string> AcceptanceCriteria { get; init; } = Array.Empty<string>();
    public required string UserId { get; init; }
    public Guid? ConversationId { get; init; }
    public Guid RunId { get; init; } = Guid.NewGuid();
    public Guid? ParentRunId { get; init; }
    public Guid? RootRunId { get; init; }
    public int Depth { get; init; }
    public required string WorkspaceRoot { get; init; }
    public required string RunDir { get; init; }
    public RunOptions Options { get; init; } = new();
    public bool IsSubAgent { get; init; }
    public bool ContextFree { get; init; }
    public required ToolSet Tools { get; init; }
    /// <summary>本次运行可见的工具能力目录（按需工具通道用；为空则不启用按需模式）。</summary>
    public ToolCatalog? Catalog { get; init; }
    public IReadOnlyList<AgentDefinition> RelevantSubAgents { get; init; } = Array.Empty<AgentDefinition>();
    public SearchTrafficGuard? SearchGuard { get; init; }
    public ISubAgentRunner? SubAgents { get; init; }
    public ActivityClock? Activity { get; init; }
    public int InitialSeq { get; init; }
}

public sealed class RunOutcome
{
    public RunStatus Status { get; set; }
    public string FinalText { get; set; } = "";
    public List<ChatMessage> Produced { get; set; } = new();
    public TokenUsage? Usage { get; set; }
    public string? ErrorClass { get; set; }
    public string? ErrorMessage { get; set; }
    public string? Checkpoint { get; set; }
    public List<string> Artifacts { get; set; } = new();
    public Dictionary<string, object> Metrics { get; set; } = new();
    public string? ConcludeReason { get; set; }
    /// <summary>验收状态（与运行状态正交）。</summary>
    public string AcceptanceStatus { get; set; } = "not_requested";
    /// <summary>完成度（运行状态 + 验收状态的合成）。</summary>
    public string CompletionLevel { get; set; } = "undetermined";
    /// <summary>验收记录（含逐条检查、产物哈希、证据强度）。</summary>
    public AcceptanceRecord? Acceptance { get; set; }
}

/// <summary>
/// 工具循环（源自 LLMClient.runLoop）：流式请求 → 工具调用 → 结果定长入上下文 → 收敛/收尾/交付检查 → 检查点。
/// 与 UI/Web 解耦，仅依赖抽象接口。
/// </summary>
public sealed class AgentRunner
{
    public static readonly HashSet<string> WrapUpTools = new() { "write_file", "append_file", "generate_document", "attach_file", "read_file" };
    public static readonly HashSet<string> DeliveringTools = new() { "write_file", "append_file", "generate_document", "attach_file" };
    public const int MaxTruncationContinuations = 2;
    public const int DeadResponseRetryLimit = 1;
    public const int MaxContextRecoveries = 8;
    /// <summary>交付自检触发的修复轮次上限（修复循环最多 2 次）。</summary>
    /// <remarks>
    /// 从 1 提到 2：一页纸这类产物要「压缩正文 → 重排版面 → 重新导出 PDF」，
    /// 一次修复机会经常只够改一半（线上那次就是：一轮修完仍是 2 页，直接收尾判失败）。
    /// 仍然设上限：反复自检不会变好，只是烧轮次。
    /// </remarks>
    public const int MaxDeliveryRepairs = 2;
    /// <summary>收尾阶段的硬轮次上限（防止只读不写时无限转）。</summary>
    public const int MaxWrapRounds = 8;
    public const string TruncateContinue = "你的上一段输出被长度限制截断。请从中断处继续，不要重复已经输出的内容，直接接着写。";

    /// <summary>工作区 AGENTS.md：每用户一份的行为规则，优先级高于通用约定。</summary>
    internal static string? ReadAgentsDoc(string workspaceRoot)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(workspaceRoot)) return null;
            var p = Path.Combine(workspaceRoot, "AGENTS.md");
            if (!File.Exists(p)) return null;
            var text = File.ReadAllText(p).Trim();
            return text.Length > 4000 ? text[..4000] : text;   // 行为规则不该吞掉整个上下文
        }
        catch { return null; }
    }

    /// <summary>工作区本地研究资料：最近若干条摘要，优先于联网检索结果注入。</summary>
    internal static IReadOnlyList<string> ReadLocalResearch(string workspaceRoot)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(workspaceRoot)) return Array.Empty<string>();
            var dir = Path.Combine(workspaceRoot, "research");
            if (!Directory.Exists(dir)) return Array.Empty<string>();
            var list = new List<string>();
            foreach (var f in Directory.EnumerateFiles(dir, "*.md").OrderByDescending(x => File.GetLastWriteTimeUtc(x)).Take(6))
            {
                var text = File.ReadAllText(f).Replace("\r", "").Replace("\n", " ").Trim();
                if (text.Length == 0) continue;
                list.Add($"- {Path.GetFileName(f)}：{(text.Length > 400 ? text[..400] : text)}");
            }
            return list;
        }
        catch { return Array.Empty<string>(); }
    }

    private readonly IModelGateway _gateway;
    private readonly IModelCatalog _models;
    private readonly IPromptResources _resources;
    private readonly IConfirmationBroker? _broker;
    private readonly IServiceProvider? _services;
    private readonly IDeliveryChecker? _deliveryChecker;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public AgentRunner(IModelGateway gateway, IModelCatalog models, IPromptResources resources,
        IConfirmationBroker? broker = null, IServiceProvider? services = null, Func<TimeSpan, CancellationToken, Task>? delay = null,
        IDeliveryChecker? deliveryChecker = null)
    {
        _gateway = gateway; _models = models; _resources = resources; _broker = broker; _services = services;
        _delay = delay ?? ((t, c) => Task.Delay(t, c));
        _deliveryChecker = deliveryChecker;
    }

    /// <summary>
    /// 交付检查：① 用户要求的文件是否真的产出；② 绑定规范里的「机器校验项」是否通过。
    /// 校验项来自规范正文——改规范即改验收标准，这里不做任何硬编码。
    /// </summary>
    private List<string> CollectIssues(RunRequest req, IReadOnlyCollection<string> artifacts)
    {
        var issues = DeliveryAssessment.Issues(req.UserMessage.Content, req.WorkspaceRoot, artifacts);
        var all = artifacts.Select(a => Path.IsPathRooted(a) ? a : Path.Combine(req.WorkspaceRoot, a)).Where(File.Exists).ToList();
        // **只拿最终交付物去判闸门**：过程稿（缺料清单等）不该拉一页纸的内容闸门，
        // 也不该出现在验收记录与交付物列表里（线上实锤：用户看到 4 个「交付文件」，其中两个是缺口清单）。
        var files = DeliveryAssessment.FinalArtifacts(all);
        // 交付物**一致性**：与绑定了哪些规范无关，始终检查。
        // 线上真实踩过的坑：模型把一页纸压缩了（HTML 改了）却没重新导出 PDF，
        // 磁盘上只剩旧的两页稿 —— 而旧 PDF 本身页数合规与否都查不出来。
        issues.AddRange(DeliveryAssessment.StaleArtifacts(files));
        if (_deliveryChecker == null) return issues;
        try
        {
            // **同一 (key, value) 只保留一条**：Agent 同时绑了 F-06 与 N-12 时，
            // 两边都声明「pdf.pages = 1」「pdf.text.min_chars = 2800」等 7 条完全相同的项，
            // 旧实现直接 SelectMany 拼起来 → 同一条问题在验收记录里被报两遍（线上实测）。
            var items = CheckSpec.Merge(
                req.Agent.StandardIds?.SelectMany(id => _resources.StandardChecks(id)).ToList() ?? new List<CheckItem>(),
                Array.Empty<CheckItem>());
            // **按交付物形态补闸门**：只要交付的是一页纸，就必须过一页纸那套机器校验项，
            // 不能因为这次用的是「主agent」（只绑 E-01/D-01，没绑 N-12）就完全没有闸门。
            // 线上真实踩过：主agent 跑的一页纸，2 页稿和 1009 字页脚都判了 passed。
            if (DeliveryAssessment.IsOnePager(files))
                items = CheckSpec.Merge(items, _resources.StandardChecks("N-12"));
            if (items.Count == 0) return issues;
            if (files.Count == 0) return issues;
            // **缺料出口**：全部产物都是「资料缺口稿」时，内容闸门（页数/字数/必备小节/页脚）
            // 必然全红，而且**没有任何办法能靠写稿通过** —— 缺事实就是缺事实。
            // 这时不再拿内容闸门去衡量，如实报「资料不足」，把补料的事交回给人。
            var deficit = DeliveryAssessment.MaterialDeficit(all);
            if (deficit != null)
            {
                issues.Add("资料不足：" + deficit
                    + "。一页纸的内容闸门（页数/字数/必备小节/页脚/字号）对缺料稿不适用——缺料时它们必然全红，且写稿无法改变这一点。"
                    + "请补齐资料后重跑；补料之前模型拒绝编造事实是正确行为，不应按「交付不合格」处理。");
                return issues;
            }
            issues.AddRange(_deliveryChecker.Issues(files, items));
        }
        catch { /* 校验器自身出错不得导致主任务失败 */ }
        return issues;
    }

    /// <summary>
    /// 本次交付是否因「资料不足」而交不出来（全部产物都是资料缺口稿）。
    /// 缺料不是交付不合格：模型拒绝编造事实是正确行为，应当如实标成「资料不足」并把补料的事交回给人。
    /// </summary>
    private bool IsMaterialDeficit(RunRequest req, IReadOnlyCollection<string> artifacts)
    {
        var files = artifacts.Select(a => Path.IsPathRooted(a) ? a : Path.Combine(req.WorkspaceRoot, a)).Where(File.Exists).ToList();
        return DeliveryAssessment.MaterialDeficit(files) != null;
    }

    /// <summary>
    /// 读上一轮的验收记录（acceptance.json）。
    ///
    /// 优先读本次运行目录里的；运行目录是「每次运行一个新目录」，上一轮的记录在**同级的其它运行目录**里，
    /// 所以这里再取同级最近的一份。没有上一轮记录时返回 null（不算失效）。
    /// </summary>
    private static AcceptanceRecord? ReadAcceptanceRecord(string runDir)
    {
        try
        {
            var own = Path.Combine(runDir, "acceptance.json");
            if (File.Exists(own)) return Json.Deserialize<AcceptanceRecord>(File.ReadAllText(own));
            var parent = Path.GetDirectoryName(Path.GetFullPath(runDir));
            if (parent == null || !Directory.Exists(parent)) return null;
            // 同级的其它运行目录 = 上一轮/前几轮的运行；取最近写的那份验收记录
            var newest = Directory.EnumerateDirectories(parent)
                .Select(d => Path.Combine(d, "acceptance.json"))
                .Where(File.Exists)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            if (newest == null) return null;
            return Json.Deserialize<AcceptanceRecord>(File.ReadAllText(newest));
        }
        catch { return null; }
    }

    public static string StripThink(string s)
    {
        if (string.IsNullOrEmpty(s) || !s.Contains("<think>")) return s ?? "";
        var r = Regex.Replace(s, "<think>.*?</think>", "", RegexOptions.Singleline);
        var open = r.IndexOf("<think>", StringComparison.Ordinal);
        if (open >= 0) r = r[..open];
        return r;
    }

    private static string ToolBudgetNote(int total) =>
        $"（本任务最多可进行 {total} 轮工具调用；请规划好步骤，信息足够后尽快收敛并交付。）";

    public async Task<RunOutcome> RunAsync(RunRequest req, Action<RunEvent> emit, CancellationToken ct)
    {
        var opts = req.Options;
        var agent = req.Agent;
        var rootRun = req.RootRunId ?? req.RunId;
        var outcome = new RunOutcome();
        // 交互式运行同样需要落盘：前端支持对 interrupted/failed/cancelled 的运行做断点接续，
        // 接续上下文正是从 journal.jsonl 与 checkpoint 重建的。
        var journal = new RunJournal(req.RunDir, persist: true);
        var activity = req.Activity ?? new ActivityClock();
        var guard = req.SearchGuard ?? new SearchTrafficGuard(opts.ResearchBudget, opts.ConvergenceEnforced);
        var maxIter = Math.Max(1, agent.MaxToolIterations ?? opts.MaxIterations);
        var sentTools = req.Tools.All.OrderBy(t => t.Name, StringComparer.Ordinal).ToList();
        var specs = sentTools.Select(t => new ToolSpec { Name = t.Name, Description = t.Description, Schema = t.Schema }).ToList();
        var sentNames = sentTools.Select(t => t.Name).ToHashSet();
        var schemaCost = specs.Sum(s => TokenEstimator.Estimate(s.Name + s.Description + s.Schema.ToJsonString()));

        var cachedTokens = 0; var cacheHitRounds = 0; var requestRounds = 0;
        var prompt = PromptAssembler.Build(agent, req.Tools, _resources, new PromptInputs
        {
            CustomPrompt = req.CustomPrompt, ProjectSnapshot = req.ProjectSnapshot, UserAbout = req.UserAbout,
            UserText = req.UserMessage.Content, IsSubAgent = req.IsSubAgent, RelevantSubAgents = req.RelevantSubAgents,
            AgentsDoc = ReadAgentsDoc(req.WorkspaceRoot), LocalResearch = ReadLocalResearch(req.WorkspaceRoot),
            Memory = req.Memory,
        });
        var resumed = ContextBuilder.RepairOrphans(req.Resumed.Where(m => m.Role != Role.System));
        var systemText = resumed.Count > 0 ? prompt.System + "\n\n" + ContextBuilder.ResumeNotice : prompt.System;
        // 缓存前缀观测：system 前缀与工具表必须逐字节稳定，否则 provider 侧缓存永远不命中
        var extraMetrics = new Dictionary<string, string>();
        extraMetrics["systemPrefixHash"] = ConfirmSanitizer.Sha12(systemText);
        extraMetrics["toolSchemaHash"] = ConfirmSanitizer.Sha12(string.Join("\n", specs.Select(s => s.Name + ":" + s.Schema.ToJsonString())));

        var limit = Math.Clamp(Math.Min(opts.ContextInputLimit, Math.Max(ContextBuilder.MinInputTokens, req.Model.ContextWindow - req.Model.MaxOutput)),
            ContextBuilder.MinInputTokens, ContextBuilder.MaxInputTokens);
        // 上下文预算器：安全余量 + 工作保留额度，历史再长也不能吃掉留给后续生成的空间
        var safetyMargin = ContextBuilder.SafetyMargin(limit);
        var workingReserve = Math.Min(ContextBuilder.WorkingReserve, Math.Max(2000, limit / 8));
        var historyLimit = Math.Max(1000, limit - schemaCost - workingReserve - safetyMargin);
        var sections = prompt.SystemSections.Count > 0
            ? prompt.SystemSections.ToList()
            : new List<PromptSection> { new(systemText, 0) };
        if (resumed.Count > 0) sections.Add(new(ContextBuilder.ResumeNotice, 2));
        var wire = ContextBuilder.Build(sections, req.History, req.UserMessage, prompt.Volatile, historyLimit, !req.ContextFree);
        if (resumed.Count > 0) wire.InsertRange(wire.Count - 1, resumed);
        var last = wire[^1];
        wire[^1] = last with { Content = last.Content + "\n\n" + ToolBudgetNote(maxIter) };
        var current = new List<ChatMessage>(wire);
        var inputCount = current.Count;
        journal.Begin(current);

        var ctx = new ToolContext
        {
            UserId = req.UserId, ConversationId = req.ConversationId, ProjectId = req.ProjectId, RunId = req.RunId,
            ParentRunId = req.ParentRunId, RootRunId = rootRun, Depth = req.Depth, Interactive = opts.Interactive,
            WorkspaceRoot = req.WorkspaceRoot, RunDir = req.RunDir, Emit = emit, Activity = activity, Services = _services,
            SearchGuard = guard, SubAgents = req.SubAgents, Agent = agent, Tools = req.Tools, Options = opts,
            Catalog = req.Catalog, OnDemand = req.Catalog == null ? null : new OnDemandSession(), Broker = _broker,
            Budget = req.Budget, BudgetScope = req.BudgetScopeId ?? rootRun.ToString(),
            Cancellation = ct,
        };
        var scope = rootRun == req.RunId ? req.RunId.ToString() : req.RunId.ToString();
        var tree = rootRun.ToString();

        var metrics = new Dictionary<string, int> { ["requests"] = 0, ["retries"] = 0, ["toolCalls"] = 0, ["contextRecoveries"] = 0, ["contextGrowth"] = 0 };
        var loopDetector = new ToolCallLoopDetector(agent.LoopThreshold ?? opts.LoopThreshold);
        var semantic = new SemanticLoopDetector();
        var breaker = new TransportCircuitBreaker();
        var activeModel = req.Model;
        var disableThinking = false;
        TokenUsage? usage = null;
        var frozen = 0;
        var deadRetries = 0; var truncations = 0; var transportRetries = 0;
        var delivered = false; var finished = false;
        var iter = 0; var wrap = false; var wrapLeft = 0; string? wrapReason = null;
        // 收尾轮次记账：只计**真正写出交付物**的轮（自检读、闸门拒、重复拦都不消耗交付预算）
        var deliveryThisRound = false; var deliveryFailures = 0; var deliveryRepairs = 0; var wrapRounds = 0;
        var concludeSearch = false; var budgetExhausted = false;
        string? checkpointName = null; var checkpointCount = -1;
        var recoveries = 0; var inputLimit = limit;
        var emittedChars = 0;

        void Commit(params ChatMessage[] ms) { current.AddRange(ms); journal.Commit(ms); }

        void Fail(ErrorClass cls, string msg)
        {
            outcome.Status = RunStatus.Failed; outcome.ErrorClass = cls.ToString(); outcome.ErrorMessage = msg; finished = true;
            emit(new("message.delta", new { text = $"\n错误：{msg}" }));
            if (!string.IsNullOrEmpty(checkpointName)) emit(new("run.notice", new { text = $"完整进度已保存：{checkpointName}，可在对话中点“接续”。" }));
        }

        /// <summary>
        /// 模型端点不可用时的收尾：把已经拿到的材料如实交回（不编造结论），
        /// 别让前面十几分钟的检索白跑；一点材料都没有时才按原样判失败。
        /// </summary>
        void FailWithPartial(ModelException ex)
        {
            var summary = PartialSummary.Build(current, ctx.Artifacts.Snapshot(), $"{ex.Class}：{ex.Message}");
            if (summary.Length == 0) { Fail(ex.Class, ex.Message); return; }
            // 已经落盘了交付物 → 部分完成；只有检索结果 → 失败（材料照样交回，可点「接续」）
            outcome.Status = ctx.Artifacts.Count > 0 ? RunStatus.Partial : RunStatus.Failed;
            outcome.ErrorClass = ex.Class.ToString();
            outcome.ErrorMessage = ctx.Artifacts.Count > 0
                ? $"模型服务中断（{ex.Class}），已落盘的 {ctx.Artifacts.Count} 个文件保留，并附上本轮已获取的材料，可点「接续」继续"
                : $"模型服务中断（{ex.Class}），已附上本轮已获取的材料，可点「接续」继续";
            outcome.FinalText = summary;
            Commit(ChatMessage.Assistant(summary));
            emit(new("message.delta", new { text = summary }));
            finished = true;
        }

        try
        {
            while (!finished)
            {
                ct.ThrowIfCancellationRequested();
                if (!wrap && wrapReason == null)
                {
                    if (budgetExhausted) wrapReason = "token";
                    else if (concludeSearch || guard.ShouldConclude(scope)) { wrapReason = "search"; outcome.ConcludeReason = "search_converged"; }
                    else if (iter >= maxIter) wrapReason = "iterations";
                }
                if (wrapReason != null && !wrap)
                {
                    wrap = true; wrapLeft = 4;
                    var (notice, instr) = WrapText(wrapReason, maxIter, opts.TokenBudget, req.UserMessage.Content);
                    emit(new("message.delta", new { text = notice }));
                    var m = ChatMessage.User(instr);
                    wire.Add(m); Commit(m);
                    outcome.ConcludeReason ??= wrapReason;
                }
                // 收尾预算：只有真正写出交付物的那一轮才扣一次；只读自检不消耗交付预算
                if (wrap)
                {
                    wrapRounds++;
                    if (deliveryThisRound) { wrapLeft--; deliveryThisRound = false; }
                    // 硬上限：收尾轮不能无限转（模型可能只读不写，交付预算永远扣不掉）
                    if (wrapLeft <= 0 || wrapRounds >= MaxWrapRounds)
                    {
                        outcome.Status = delivered ? RunStatus.Partial : RunStatus.Failed;
                        if (!delivered)
                        {
                            if (wrapReason == "loop") { outcome.ErrorClass = "loop_detected"; outcome.ErrorMessage = "工具调用在语义上重复，收尾轮仍未产出结论"; }
                            else { outcome.ErrorClass = "wrapup_exhausted"; outcome.ErrorMessage = "收尾轮用尽仍未产出最终回答"; }
                        }
                        finished = true; break;
                    }
                }

                // —— 上下文预算 ——
                if (TokenEstimator.Estimate(wire) + schemaCost > inputLimit)
                {
                    var ceiling = Math.Max(4000, activeModel.ContextWindow - activeModel.MaxOutput);
                    if (inputLimit < ceiling)
                    {
                        inputLimit = ceiling; metrics["contextGrowth"]++;
                    }
                    // 保险丝目标 = 真实预算（不是固定 1000），否则会把最近的工具结果压成碎片而省不下多少 token
                    if (TokenEstimator.Estimate(wire) + schemaCost > inputLimit && ContextBuilder.CompactAccumulated(wire, frozen, Math.Max(4000, inputLimit - schemaCost))) { }
                    if (TokenEstimator.Estimate(wire) + schemaCost > inputLimit)
                    {
                        checkpointName = journal.Checkpoint(current); checkpointCount = current.Count;
                        var view = recoveries < MaxContextRecoveries ? ContextBuilder.RecoveryView(wire, current, inputLimit - schemaCost) : null;
                        if (view == null) { Fail(ErrorClass.ContextExceeded, "上下文超出预算，已保存检查点"); break; }
                        wire = view; recoveries++; metrics["contextRecoveries"]++; frozen = 0;
                        emit(new("run.notice", new { text = "（已保存进度并整理上下文，继续执行…）" }));
                    }
                }

                StreamResult r;
                emittedChars = 0;
                try
                {
                    r = await RequestAsync();
                }
                catch (ModelException ex)
                {
                    FailWithPartial(ex); break;
                }
                frozen = wire.Count;
                requestRounds++;
                if (r.Usage != null)
                {
                    usage = usage + r.Usage;
                    if (r.Usage.Cached > 0) { cachedTokens += r.Usage.Cached ?? 0; cacheHitRounds++; }
                    emit(new("usage", new { input = r.Usage.Input, output = r.Usage.Output, cached = r.Usage.Cached }));
                    if (!budgetExhausted && opts.Interactive == false && opts.TokenBudget > 0 && usage != null && usage.Input + usage.Output >= opts.TokenBudget)
                        budgetExhausted = true;
                }

                if (r.ToolCalls.Count > 0)
                {
                    var assistant = new ChatMessage(Role.Assistant, r.Content) { ToolCalls = r.ToolCalls, InputTokens = r.Usage?.Input, OutputTokens = r.Usage?.Output };
                    Commit(assistant); wire.Add(assistant);
                    if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                    foreach (var call in r.ToolCalls)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (loopDetector.IsActive)
                        {
                            loopDetector.Record(call.Name, call.Arguments);
                            if (loopDetector.ShouldBreak)
                            {
                                emit(new("message.delta", new { text = $"（检测到工具调用死循环：{call.Name} 重复 {loopDetector.ReportedCount} 次，已主动中断。）" }));
                                outcome.Status = RunStatus.Failed; outcome.ErrorClass = "loop_detected"; outcome.ErrorMessage = $"工具 {call.Name} 重复调用 {loopDetector.ReportedCount} 次"; finished = true;
                                break;
                            }
                        }
                        // 语义级死循环：同工具换参数盲翻页 / 换词重搜。软中断——注入收尾指令，不直接判失败。
                        var semanticVerdict = semantic.Record(call.Name, call.Arguments);
                        if (semanticVerdict != null && wrapReason == null)
                        {
                            emit(new("run.notice", new { text = $"（检测到语义重复的取数行为：{semanticVerdict.Reason}）" }));
                            wrapReason = "loop";
                            outcome.ConcludeReason ??= "loop";
                        }
                        // 工具参数不得明文外泄：事件会进前端、也会明文写进 events.jsonl，
                        // 密钥/口令必须先用脱敏器处理（原来只有确认框用了脱敏器）。
                        emit(new("tool.started", new { callId = call.Id, name = call.Name, args = ConfirmSanitizer.Sanitize(call.Arguments, 300) }));
                        var sw = Stopwatch.StartNew();
                        ctx.OnDemand?.Round = iter;
                        var res = await ExecuteToolAsync(call);
                        metrics["toolCalls"]++;
                        if (res.IsSuccess && DeliveringTools.Contains(call.Name)) { delivered = true; deliveryThisRound = true; }
                        else if (!res.IsSuccess && DeliveringTools.Contains(call.Name)) deliveryFailures++;
                        var reference = journal.SaveText(res.Output);
                        var stored = res with { CallId = call.Id, OutputRef = reference, ToolName = call.Name };
                        emit(new("tool.finished", new { callId = call.Id, name = call.Name, status = stored.Status.ToString().ToLowerInvariant(), ms = sw.ElapsedMilliseconds, summary = PromptAssembler.Trim(res.Output, 400), errorCode = res.ErrorCode }));
                        var full = new ChatMessage(Role.Tool, res.Output) { ToolCallId = call.Id, ToolName = call.Name, OutputRef = reference };
                        Commit(full);
                        wire.Add(full with { Content = ContextBuilder.ToolOutputForRequest(res.Output, reference, call.Name) });
                        ContextBuilder.CompactAccumulated(wire, frozen);
                    }
                    if (finished) break;
                    deadRetries = 0; iter++;
                    if (!concludeSearch && guard.ShouldConclude(scope)) { concludeSearch = true; }
                    continue;
                }

                // —— 无工具调用：本轮终答 ——
                var visible = StripThink(r.Content).Trim();
                if (r.FinishReason == "length" && visible.Length > 0 && req.Tools.All.Count > 0 && truncations < MaxTruncationContinuations)
                {
                    truncations++;
                    var partial = new ChatMessage(Role.Assistant, r.Content);
                    var instr = ChatMessage.User(TruncateContinue);
                    Commit(partial, instr); wire.Add(partial with { Content = StripThink(r.Content) }); wire.Add(instr);
                    continue;
                }
                // 交付检查：**收尾阶段也要查**——否则模型写了 HTML 就收尾，永远收不到「还差 PDF」的反馈
                var issues = CollectIssues(req, ctx.Artifacts.Snapshot());
                // **缺料不做打回**：缺资料时再让模型「重写一遍」也补不出事实，
                // 只会让它把「未披露/待填」写成更长的一份（2026-11-19 线上实锤：收到「2 页」后
                // 另写了一份 3999 字符的占位稿，照样 2 页，还白烧一轮预算）。
                var deficit = IsMaterialDeficit(req, ctx.Artifacts.Snapshot());
                var canRepair = issues.Count > 0 && !deficit && sentNames.Overlaps(WrapUpTools) && deliveryRepairs < MaxDeliveryRepairs;

                // 空回复但有交付缺口：先给补齐指令（比直接判失败有用）
                if (visible.Length == 0 && canRepair)
                {
                    deliveryRepairs++; metrics["deliveryRepairs"] = deliveryRepairs;
                    var fix = ChatMessage.User(DeliveryRepairText(issues));
                    Commit(fix); wire.Add(fix);
                    wrap = true; wrapLeft = Math.Max(wrapLeft, 3); wrapReason ??= "delivery";
                    deadRetries = 0;
                    continue;
                }
                if (visible.Length == 0 && r.FinishReason != "length" && deadRetries < DeadResponseRetryLimit)
                {
                    deadRetries++; metrics["retries"]++; continue;
                }
                // 修复循环最多 1 次：反复自检不会变好，只是烧轮次
                if (canRepair)
                {
                    deliveryRepairs++; metrics["deliveryRepairs"] = deliveryRepairs;
                    var reply = new ChatMessage(Role.Assistant, r.Content);
                    Commit(reply); wire.Add(reply);
                    var fix = ChatMessage.User(DeliveryRepairText(issues));
                    Commit(fix); wire.Add(fix);
                    wrap = true; wrapLeft = Math.Max(wrapLeft, 3); wrapReason ??= "delivery";
                    continue;
                }
                var finalContent = r.Content;
                if (visible.Length == 0) finalContent += "\n\n⚠️ 模型输出中断——本轮只有思考、没有产出正文，已自动重试仍未恢复。请重发或换个问法。";
                var final = new ChatMessage(Role.Assistant, finalContent) { InputTokens = r.Usage?.Input, OutputTokens = r.Usage?.Output };
                Commit(final);
                outcome.Status = visible.Length == 0 ? (delivered ? RunStatus.Partial : RunStatus.Failed)
                    : r.FinishReason == "length" ? RunStatus.Partial : RunStatus.Succeeded;
                if (visible.Length == 0 && !delivered) { outcome.ErrorClass = "empty"; outcome.ErrorMessage = "模型只有思考，没有产出正文。"; }
                var remaining = CollectIssues(req, ctx.Artifacts.Snapshot());
                // 「中断本身不定罪」的反面：写交付物失败过就不能报「已通过最终检查」
                if (deliveryFailures > 0) remaining.Add($"交付工具执行失败 {deliveryFailures} 次，产物可能不完整");
                if (remaining.Count > 0)
                {
                    outcome.Status = delivered ? RunStatus.Partial : RunStatus.Failed;
                    var note = DeliveryAssessment.Note(remaining);
                    emit(new("message.delta", new { text = note }));
                    Commit(ChatMessage.Assistant(note));
                }
                outcome.FinalText = visible;
                finished = true;
            }
        }
        catch (OperationCanceledException)
        {
            outcome.Status = RunStatus.Cancelled;
        }
        catch (ModelException ex)
        {
            // 模型端点不可用：把已经拿到的材料如实交回，别让前面的检索白跑
            FailWithPartial(ex);
        }
        catch (BudgetLedgerException ex)
        {
            // 预算账本损坏 → 中止本次运行并给出可读错误（继续跑等于预算上限被静默取消）
            outcome.Status = RunStatus.Failed;
            outcome.ErrorClass = "budget_ledger_corrupted";
            outcome.ErrorMessage = "预算账本损坏，本次运行已中止（fail-closed）：" + ex.Message;
            emit(new("message.delta", new { text = $"\n错误：{outcome.ErrorMessage}" }));
        }
        catch (Exception ex)
        {
            outcome.Status = RunStatus.Failed; outcome.ErrorClass = "internal"; outcome.ErrorMessage = ex.Message;
            emit(new("message.delta", new { text = $"\n错误：{ex.Message}" }));
        }

        try
        {
            if (checkpointCount != current.Count) checkpointName = journal.Checkpoint(current);
            journal.Finish(true);
        }
        catch { checkpointName = null; }
        outcome.Checkpoint = checkpointName;
        outcome.Usage = usage;
        // **交付物列表只留最终产物**：过程稿（缺料清单、核查记录）不进交付物，也不进验收记录。
        outcome.Artifacts = DeliveryAssessment.FinalArtifacts(ctx.Artifacts.Snapshot()).ToList();

        // 交付了文件却一句话没有：如实列出交付物，别让用户对着空白的对话框
        // （典型场景：收尾预算用尽时模型还在调工具，正文没来得及落笔）
        if (string.IsNullOrEmpty(outcome.FinalText) && outcome.Artifacts.Count > 0)
        {
            var names = outcome.Artifacts.Select(Path.GetFileName).Where(n => !string.IsNullOrEmpty(n)).Distinct().Take(8).ToList();
            // **把验收红项一起说清楚**：只列文件名的话，用户看到「已交付 5 个文件」却不知道为什么红。
            var pending = CollectIssues(req, outcome.Artifacts);
            var reason = pending.Count > 0 ? " 验收未通过：" + string.Join("；", pending.Take(2)) + "。" : "";
            var note = names.Count > 0
                ? $"已交付 {outcome.Artifacts.Count} 个文件：{string.Join("、", names)}。本轮模型未输出结论文本，结论与证据请查看文件正文。{reason}"
                : $"已交付 {outcome.Artifacts.Count} 个文件。本轮模型未输出结论文本，结论与证据请查看文件正文。{reason}";
            outcome.FinalText = note;
            Commit(ChatMessage.Assistant(note));
            emit(new("message.delta", new { text = note }));
        }

        outcome.Produced = current.Skip(inputCount).ToList();
        if (string.IsNullOrEmpty(outcome.FinalText))
            outcome.FinalText = StripThink(outcome.Produced.LastOrDefault(m => m.Role == Role.Assistant && m.ToolCalls == null)?.Content ?? "").Trim();

        // ===== 验收状态与运行状态分离 =====
        try
        {
            var artifacts = DeliveryAssessment.FinalArtifacts(ctx.Artifacts.Snapshot());
            // 验收记录必须反映**最终**交付状态：不能因为收尾轮用过修复指令就把交付问题清空
            // （否则「要 PDF 却只交付 HTML」这种运行，验收会显示 passed，而实际不合格）
            var finalIssues = CollectIssues(req, artifacts);
            // 「写交付物失败过」与「运行本身没成功结束」必须一起进入验收：
            // 否则运行是 failed/cancelled，验收却可能显示 passed——跑完了 ≠ 交付被验收通过。
            if (deliveryFailures > 0) finalIssues.Add($"交付工具执行失败 {deliveryFailures} 次，产物可能不完整");
            if (outcome.Status is RunStatus.Failed or RunStatus.Cancelled or RunStatus.Interrupted)
                finalIssues.Add($"运行未成功结束（状态：{outcome.Status}），不能判定为通过");
            var requested = artifacts.Count > 0 || req.Agent.AcceptanceCriteria.Count > 0 || AcceptanceAssessment.DeliveryRequested(req.UserMessage.Content);
            // **缺料单独一档**：不是「交付不合格」，而是「材料不够」——补齐资料再来即可。
            var materialDeficit = IsMaterialDeficit(req, artifacts);
            var rec = AcceptanceAssessment.Build(finalIssues, artifacts, outcome.FinalText, requested, req.WorkspaceRoot, materialDeficit);
            // 「产物一改，旧的『通过』自动作废」：与上一轮的验收记录比对，结果写进 Stale
            rec.Stale = AcceptanceAssessment.IsStale(ReadAcceptanceRecord(req.RunDir), artifacts, req.WorkspaceRoot);
            // 状态对外是小写（API 契约），Enum.TryParse 默认重载大小写敏感，必须显式 ignoreCase
            var acc = Enum.TryParse<AcceptanceStatus>(rec.Status, ignoreCase: true, out var parsed) ? parsed : AcceptanceStatus.Unknown;
            rec.Level = AcceptanceNames.Of(AcceptanceAssessment.Level(outcome.Status, acc));
            outcome.AcceptanceStatus = rec.Status;
            outcome.CompletionLevel = rec.Level;
            outcome.Acceptance = rec;

            // 影子模式完成门：逐条核对验收标准，只记录、不驳回、不改状态
            var criteria = req.AcceptanceCriteria.Count > 0 ? req.AcceptanceCriteria : req.Agent.AcceptanceCriteria;
            if (criteria.Count > 0)
            {
                var gate = new CompletionGate(_gateway);
                var report = await gate.EvaluateAsync(criteria, outcome.FinalText, artifacts, activeModel, ct);
                try
                {
                    var gp = Path.Combine(req.RunDir, "completion-gate.json");
                    File.WriteAllText(gp, Json.Serialize(report), new UTF8Encoding(false));
                    rec.GateReportFile = gp;
                }
                catch { }
                var failed = report.Criteria.Count(c => c.Verdict == "fail");
                emit(new("run.notice", new { text = $"（完成门影子模式：{criteria.Count} 条验收标准已核对，其中 {failed} 条判为未满足——仅记录，不影响本次结果）" }));
            }

            try { File.WriteAllText(Path.Combine(req.RunDir, "acceptance.json"), Json.Serialize(rec), new UTF8Encoding(false)); } catch { }
        }
        catch { /* 验收记录失败不得影响主结果 */ }
        foreach (var kv in metrics) outcome.Metrics[kv.Key] = kv.Value;
        foreach (var kv in extraMetrics) outcome.Metrics[kv.Key] = kv.Value;
        outcome.Metrics["cachedTokens"] = cachedTokens;
        outcome.Metrics["cacheHitRounds"] = cacheHitRounds;
        outcome.Metrics["requestRounds"] = requestRounds;
        outcome.Metrics["cacheHitRate"] = requestRounds > 0 ? (int)Math.Round(cacheHitRounds * 100.0 / requestRounds) : 0;
        return outcome;

        // ===== 局部函数 =====
        async Task<StreamResult> RequestAsync()
        {
            var requestRetries = 0;
            long fallbackEstimate = 0;
            var perRequest = opts.Interactive ? 3 : 8;
            var perRun = opts.Interactive ? 5 : 16;
            // 任务树共享预算：请求发出前原子预留（占不到就不发——fail-closed）
            var budget = req.Budget;
            var budgetScope = req.BudgetScopeId ?? rootRun.ToString();
            long reserved = 0; string reservationId = "";
            long? settledActual = null;
            if (budget != null)
            {
                var estimate = TokenEstimator.Estimate(wire) + schemaCost + (activeModel.MaxOutput);
                // 账本损坏 → 抛 BudgetLedgerException（fail-closed）：预算上限不得静默消失，本次运行必须中止
                var (ok, rid, snap, reason) = budget.Reserve(budgetScope, estimate, req.IsSubAgent);
                if (!ok) throw new ModelException(ErrorClass.Quota, reason, false);
                reserved = estimate; reservationId = rid;
                if (snap.ShouldRemind)
                {
                    emit(new("run.notice", new { text = $"（任务预算已用 {snap.Ratio * 100:0}%，剩余 {snap.Available} token；收尾保留 {snap.WrapReserve} token 不参与分配）" }));
                    budget.MarkReminded(budgetScope);
                }
            }
            try
            {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var genParams = new GenerationParams
                {
                    Temperature = agent.Params.Temperature, TopP = agent.Params.TopP,
                    MaxTokens = agent.Params.MaxTokens ?? activeModel.MaxOutput, ReasoningEffort = agent.Params.ReasoningEffort,
                };
                var mreq = new ModelRequest
                {
                    Model = activeModel, Messages = wire, Tools = specs, Params = genParams,
                    SessionId = req.ConversationId?.ToString() ?? req.RunId.ToString(),
                    DisableThinking = disableThinking, IdleTimeoutSec = agent.IdleTimeoutSec ?? opts.IdleTimeoutSec,
                };
                metrics["requests"]++;
                emittedChars = 0;
                try
                {
                    activity.Touch("请求模型");
                    var result = await _gateway.StreamAsync(mreq,
                        t => { emittedChars += t.Length; activity.Touch(); emit(new("message.delta", new { text = t })); },
                        t => { activity.Touch(); emit(new("reasoning.delta", new { text = t })); }, ct);
                    breaker.RecordSuccess(); transportRetries = 0;
                    settledActual = result.Usage != null ? (long?)((long)result.Usage.Input + result.Usage.Output) : null;
                    // usage 丢失（中转层改写工具调用结尾时会剥掉 usage 块）：按本次实际输入+产出紧估算回填。
                    // 不能沿用预留值（含整个 maxOutput 余量），否则丢一次 usage 就虚记十几万 token，预算提前 fail-closed。
                    fallbackEstimate = result.Usage != null ? 0
                        : TokenEstimator.Estimate(wire) + 8
                          + TokenEstimator.Estimate(result.Content) + TokenEstimator.Estimate(result.Reasoning)
                          + result.ToolCalls.Sum(c => TokenEstimator.Estimate(c.Name) + TokenEstimator.Estimate(c.Arguments));
                    return result;
                }
                catch (ModelException ex) when (!ct.IsCancellationRequested)
                {
                    if (emittedChars > 0) emit(new("message.rewind", new { chars = emittedChars }));
                    if (!ex.Retryable) throw;
                    if (opts.BreakerEnabled && breaker.RecordFailure(ex))
                    {
                        var fb = activeModel.FallbackModelId is Guid g ? _models.Get(g) : (opts.FallbackModelId is Guid g2 ? _models.Get(g2) : null);
                        var step = breaker.NextStep(disableThinking || agent.Params.ReasoningEffort == "none", fb != null && fb.Id != activeModel.Id);
                        switch (step)
                        {
                            case BreakerStep.DisableThinking: disableThinking = true; emit(new("run.notice", new { text = "检测到确定性断流，已关闭思考后重发" })); break;
                            case BreakerStep.Fallback: activeModel = fb!; emit(new("run.notice", new { text = $"检测到确定性断流，已切换备用模型 {fb!.Name}" })); break;
                            default: throw new ModelException(ErrorClass.Disconnect, "确定性断流：同一请求反复在相近时刻断开，已停止重发（检查点已保存）", false, ex);
                        }
                        requestRetries = 0; metrics["retries"]++;
                        continue;
                    }
                    requestRetries++; transportRetries++; metrics["retries"]++;
                    if (requestRetries > perRequest || transportRetries > perRun) throw;
                    var wait = ex.RetryAfter ?? TimeSpan.FromSeconds(Math.Min(opts.Interactive ? 8 : 30, Math.Pow(2, requestRetries - 1) * (opts.Interactive ? 1 : 2)));
                    emit(new("run.notice", new { text = $"网络重试中（第 {requestRetries} 次，{ex.Class}）" }));
                    var until = DateTime.UtcNow + wait;
                    while (DateTime.UtcNow < until) { activity.Touch("网络重试中"); await _delay(TimeSpan.FromMilliseconds(Math.Min(1000, Math.Max(1, (until - DateTime.UtcNow).TotalMilliseconds))), ct); }
                }
            }
            }
            finally
            {
                // 结算：拿到 usage 按实际记账；没有 usage 记为「未知消耗」（按本次产出的紧估算，不能当零）
                if (budget != null && reserved > 0)
                {
                    try { budget.Settle(budgetScope, reservationId, fallbackEstimate > 0 ? fallbackEstimate : reserved, settledActual); }
                    catch (BudgetLedgerException ex) { TaskTreeBudget.Log?.Invoke("预算结算失败（账本损坏）：" + ex.Message); }
                }
            }
        }

        async Task<ToolResult> ExecuteToolAsync(ToolCall call)
        {
            var tool = req.Tools.Find(call.Name);
            // 工具幻觉防护：分级——「不存在」(tool_not_found) 与「存在但本轮未启用」(tool_not_enabled) 错误码不同，
            // 但给模型看的文案一致：说清不可用 + 给出可用清单，让它能自纠。
            var available = string.Join("、", sentNames.OrderBy(n => n, StringComparer.Ordinal).Take(24));
            var unusable = $"工具 {call.Name} 不存在或不可用。可用工具：{available}";
            if (tool == null) return ToolResult.Fail(unusable, "tool_not_found");
            if (!sentNames.Contains(call.Name)) return ToolResult.Fail(unusable, "tool_not_enabled");
            if (wrap && !WrapUpTools.Contains(call.Name) && !WrapIndirectAllowed(call.Name, call.Arguments))
                return ToolResult.Fail($"当前处于收尾阶段，只允许调用：{string.Join("、", WrapUpTools.Where(sentNames.Contains))}。请直接给出最终回答。", "wrap_up_tool_not_allowed");
            JsonObject args;
            try { args = string.IsNullOrWhiteSpace(call.Arguments) ? new JsonObject() : (JsonNode.Parse(call.Arguments) as JsonObject ?? throw new JsonException("参数必须是 JSON 对象")); }
            catch (JsonException e) { return ToolResult.Fail($"工具参数不是合法 JSON：{e.Message}", "invalid_arguments"); }
            var bad = ToolArgs.Validate(tool.Schema, args);
            if (bad != null) return ToolResult.Fail(bad, "invalid_arguments");

            // 三档授权：未分类的新工具默认需确认（安全默认）
            var perm = ToolAuthorization.Resolve(call.Name, tool.Category);
            if (perm == ToolPermission.Deny)
                return ToolResult.Fail($"工具 {call.Name} 已被策略禁止执行，请改用其他方式完成。", "tool_denied");
            if (perm == ToolPermission.Confirm)
            {
                if (_broker == null) return ToolResult.Fail($"工具 {call.Name} 需要用户确认，当前环境不支持确认，已拒绝。", "confirm_unavailable");
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(call.Name + call.Arguments)))[..16].ToLowerInvariant();
                emit(new("run.state", new { state = "waiting_confirm" }));
                // 确认框展示的参数必须脱敏：密钥/口令不能明文出现在用户界面
                var shown = tool is IConfirmSummaryProvider p ? p.Describe(args) : ConfirmSanitizer.Sanitize(call.Arguments);
                var ok = await _broker.RequestAsync(new ConfirmRequest(req.RunId.ToString(), call.Id, call.Name, shown, hash, req.UserId), emit, ct);
                if (!ok) return ToolResult.Fail("用户拒绝了该操作（或确认超时）。请不要重试同一操作，改为向用户说明并询问下一步。", "user_denied");
            }
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(tool.Timeout);
            try { activity.Touch("执行工具 " + call.Name); return await tool.ExecuteAsync(args, ctx, cts.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return ToolResult.Fail($"工具 {call.Name} 执行超时（{tool.Timeout.TotalSeconds:0}s）", "tool_timeout"); }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { return ToolResult.Fail($"工具 {call.Name} 执行失败：{e.Message}", "tool_error"); }
        }
    }

    /// <summary>
    /// 收尾阶段的间接放行：按需通道 invoke_tool 调用的是交付类工具时允许（否则交付工具一进按需目录就写不出文件）。
    /// 只认「被调用的真实工具」在收尾白名单里——按需通道本身不放行。
    /// </summary>
    public static bool WrapIndirectAllowed(string toolName, string argumentsJson)
    {
        if (toolName != "invoke_tool") return false;
        try
        {
            var o = JsonNode.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson) as JsonObject;
            var inner = o?["tool_name"]?.GetValue<string>() ?? "";
            return WrapUpTools.Contains(inner);
        }
        catch (JsonException) { return false; }
    }

    /// <summary>
    /// 交付补齐指令：说清缺什么、怎么补、别重复已写内容。
    /// 交付缺口最常见的形态是「正文写成了 .html/.md，但用户要的是 PDF」——所以要给到具体工具与参数。
    /// </summary>
    private static string DeliveryRepairText(IReadOnlyList<string> issues)
        => "【交付尚未完成】" + string.Join("；", issues) + "。\n"
         + "现在就补齐，不要再取数、不要重复已写好的正文：缺哪种格式就用 generate_document(filename=\"….pdf\", format=\"pdf\", source_html=\"正文.html\", page_format=\"a4_portrait\") 生成该格式文件（正文已是 HTML 时用 source_html 直接转换），"
         // 线上真实踩过的坑：模型压缩完正文就以为「PDF 已存在、不用管了」，
         // 结果交出去的是改动前的旧 PDF。必须把「改了就重导」说成硬要求。
         + "**若你改过正文（压缩、重排、替换内容），必须重新导出 PDF**——HTML 变了而 PDF 没重导，交出去的还是旧稿；"
         + "每次改完正文都用 generate_document 重新导出 PDF，确保 PDF 与最终 HTML 同版。\n"
         // 2026-11-19 线上实锤：只说「压缩正文」模型不知道往哪压 —— 它另写了一份更长的（3999 字符），
         // 照样 2 页。所以必须把「当前字数 → 目标区间」直接说出来。
         + "**若失败项里有页数（pdf.pages）或字数**：上面已给出当前可见字数与目标字符区间，"
         + "请把正文压到目标区间后重新导出——要**成段删掉**次要内容（重复措辞、次要修饰、次要论据），"
         + "不要每轮只微调几百字，那样永远收敛不到一页。\n"
         + "然后用一句话说明已交付哪些文件。补不齐就如实说明缺什么、为什么补不齐。";

    private static (string notice, string instruction) WrapText(string reason, int maxIter, long tokenBudget, string userText) => reason switch
    {
        "delivery" => ("（交付检查发现目标文件未完成，正在补齐产物…）",
            "请检查本次要求的目标文件，完成缺失的转换和交付后再总结。缺 PDF/Word 等格式时用 generate_document(format=\"pdf\", source_html=\"正文.html\") 生成，不要只写 .html/.md 就收尾。"),
        "search" => ("（检索已收敛，停止继续搜索，正在基于已有材料生成结论…）", "检索已达到收敛。不要再搜索。请先列出已确认的事实并附来源，再列出未能核实的事项，然后给出结论；若任务要求交付文件，请写出文件——要 PDF/Word 等格式时用 generate_document(format=\"pdf\", source_html=\"正文.html\") 生成该格式文件。"),
        "token" => ($"（已达本任务 token 预算上限 {tokenBudget}，正在基于已收集材料生成最终结论…）", "token 预算已用尽。请基于已收集的材料直接给出最终结论，并列出尚未完成的部分；若任务要求交付文件，请用 generate_document 生成所要求的格式。"),
        "loop" => ("（检测到取数行为在语义上重复，正在强制收敛到结论…）",
            "你已经在同一个目标上反复试探，没有新信息了。不要再调用取数工具。请基于已获得的内容直接给出结论：先列出已确认的事实与依据，再列出未能核实的事项；若任务要求交付文件，现在就写出文件——要 PDF/Word 等格式时用 generate_document(format=\"pdf\", source_html=\"正文.html\") 生成该格式文件，不能只写 .html/.md。"),
        _ => ($"（已用满 {maxIter} 次工具调用额度，正在基于已收集材料生成最终结论…）", "工具调用额度已用完。请基于已收集的材料直接给出最终结论，并列出尚未完成的部分；若任务要求交付文件，请用 generate_document 生成所要求的格式。"),
    };
}

public static class ToolArgs
{
    /// <summary>最小 schema 校验：必填字段存在、基础类型匹配。</summary>
    public static string? Validate(JsonObject schema, JsonObject args)
    {
        if (schema["required"] is JsonArray req)
            foreach (var n in req.Select(x => x?.GetValue<string>()).Where(x => x != null))
                if (!args.ContainsKey(n!) || args[n!] is null) return $"缺少必填参数：{n}";
        if (schema["properties"] is JsonObject props)
            foreach (var (k, v) in args)
            {
                if (v is null || props[k] is not JsonObject p || p["type"] is not JsonNode t) continue;
                var ty = t.GetValue<string>();
                var ok = ty switch
                {
                    "string" => v is JsonValue jv && jv.TryGetValue<string>(out _),
                    "integer" => v is JsonValue jv2 && (jv2.TryGetValue<long>(out _) || (jv2.TryGetValue<double>(out var d) && d == Math.Floor(d))),
                    "number" => v is JsonValue jv3 && (jv3.TryGetValue<double>(out _) || jv3.TryGetValue<long>(out _)),
                    "boolean" => v is JsonValue jv4 && jv4.TryGetValue<bool>(out _),
                    "array" => v is JsonArray,
                    "object" => v is JsonObject,
                    _ => true,
                };
                if (!ok) return $"参数 {k} 类型应为 {ty}";
            }
        return null;
    }

    public static string Str(JsonObject a, string k, string def = "") => a[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : def;
    public static int Int(JsonObject a, string k, int def) => a[k] is JsonValue v && v.TryGetValue<int>(out var i) ? i : def;
    public static bool Bool(JsonObject a, string k, bool def) => a[k] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : def;

    public static JsonObject Schema(string[]? required, params (string name, string type, string desc)[] props)
    {
        var p = new JsonObject();
        foreach (var (n, t, d) in props) p[n] = new JsonObject { ["type"] = t, ["description"] = d };
        var o = new JsonObject { ["type"] = "object", ["properties"] = p };
        if (required is { Length: > 0 }) o["required"] = new JsonArray(required.Select(r => (JsonNode)r).ToArray());
        return o;
    }
}
