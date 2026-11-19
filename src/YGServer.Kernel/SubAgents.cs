using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;

namespace YGServer.Kernel;

/// <summary>
/// 占位输出识别（源自 YaoGuang MemoryOutputSanitizer.looksLikeFailurePlaceholder）。
/// 子 Agent 返回「（子 Agent 无输出）」这类占位符时不能算成功，否则父 Agent 拿到的
/// 是一个「成功但内容不可用」的结果，无法判断该重试还是放弃。
/// </summary>
public static class PlaceholderDetector
{
    private static readonly string[] Markers =
    {
        "（子 Agent 无输出）", "（已处理，无返回内容）", "（已达最大工具调用次数）",
        "（无返回内容）", "（工具调用已达上限）", "（未产生输出）",
    };

    public static bool LooksLikeFailure(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        var t = text.Trim();
        foreach (var m in Markers) if (t.Contains(m, StringComparison.Ordinal)) return true;
        if (t.StartsWith("错误:", StringComparison.Ordinal) || t.StartsWith("错误：", StringComparison.Ordinal)) return true;
        var lower = t.ToLowerInvariant();
        foreach (var p in new[] { "error:", "failed:", "exception:", "fatal:" })
            if (lower.StartsWith(p, StringComparison.Ordinal)) return true;
        return false;
    }
}

/// <summary>
/// 预算闸门：任务树预算用满 90% 后不再新增自主子任务（收尾保留额留给收尾轮）。
/// </summary>
public static class BudgetGate
{
    public static bool Blocked(ToolContext ctx, out string reason)
    {
        reason = "";
        var budget = ctx.Budget; var scope = ctx.BudgetScope;
        if (budget == null || string.IsNullOrEmpty(scope)) return false;
        try
        {
            var snap = budget.Snapshot(scope);
            if (!snap.BlockSubtasks) return false;
            reason = $"任务预算已用 {snap.Ratio * 100:0}%（上限 {snap.Cap} token），暂停新增子任务。请用已获得的材料收敛结论并说明未完成的部分。";
            return true;
        }
        catch (BudgetLedgerException) { throw; }   // 账本损坏不能当成「没超预算」放行
        catch { return false; }
    }
}

/// <summary>子 Agent 运行器（源自 SubAgentRunner / Gateway.sessionsSpawnAndRun / TaskTreeBudget）。</summary>
public sealed class SubAgentRunner : ISubAgentRunner
{
    private readonly Func<AgentRunner> _runner;
    private readonly IModelCatalog _models;
    private readonly Func<AgentDefinition, ToolPlan> _toolFactory;
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> Parallel = new();
    /// <summary>每个根运行正在使用并发信号量的次数（引用计数，延迟释放用）。</summary>
    private static readonly ConcurrentDictionary<Guid, int> ParallelRefs = new();

    public SubAgentRunner(Func<AgentRunner> runner, IModelCatalog models, Func<AgentDefinition, ToolPlan> toolFactory)
    { _runner = runner; _models = models; _toolFactory = toolFactory; }

    /// <summary>
    /// 父运行结束：释放并发额度，但**不能直接 Dispose 信号量**——
    /// 此刻可能还有后台子 Agent 正等着它，释放后它们会抛 ObjectDisposedException。
    /// 改为「引用计数归零 + 延迟清理」，并保留任务表里已完成的条目（父运行结束后仍能 collect_task 取回结果）。
    /// </summary>
    public static void ReleaseTree(Guid root)
    {
        ReleaseParallel(root);
        SubAgentTasks.Release(root);
    }

    /// <summary>取（并登记）根运行的并发信号量。</summary>
    private static SemaphoreSlim AcquireParallel(Guid root, int permits)
    {
        ParallelRefs.AddOrUpdate(root, 1, (_, v) => v + 1);
        return Parallel.GetOrAdd(root, _ => new SemaphoreSlim(Math.Max(1, permits)));
    }

    /// <summary>归还并发额度：计数归零后延迟释放信号量，避免踩到仍在等待的子 Agent。</summary>
    private static void ReleaseParallel(Guid root)
    {
        var left = ParallelRefs.AddOrUpdate(root, 0, (_, v) => Math.Max(0, v - 1));
        if (left > 0) return;
        _ = Task.Delay(TimeSpan.FromSeconds(30)).ContinueWith(t =>
        {
            if (ParallelRefs.TryGetValue(root, out var c) && c > 0) return;   // 期间又被用上了
            if (Parallel.TryRemove(root, out var s)) { try { s.Dispose(); } catch { } }
            ParallelRefs.TryRemove(root, out _);
        });
    }

    public async Task<SubAgentResult> RunAsync(AgentDefinition agent, string task, ToolContext parent, CancellationToken ct)
    {
        var opts = parent.Options;
        if (parent.Depth + 1 > opts.MaxDelegationDepth)
            return new(false, $"已达最大委派深度 {opts.MaxDelegationDepth}，不能继续委派。请自行完成或向用户说明。", "depth_exceeded");
        var model = (agent.DefaultModelId is Guid g ? _models.Get(g) : null) ?? (agent.ModelIds.Count > 0 ? _models.Get(agent.ModelIds[0]) : null) ?? _models.Default();
        if (model == null || !model.Enabled) return new(false, "子 Agent 没有可用的模型", "no_model");
        var sem = AcquireParallel(parent.RootRunId, opts.MaxParallelSubTasks);
        var acquired = false;
        var runId = Guid.NewGuid();
        try
        {
            await sem.WaitAsync(ct);
            acquired = true;
            parent.Emit(new("subrun.started", new { runId, agent = agent.Name, task = PromptAssembler.Trim(task, 200) }));
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMinutes(opts.SubAgentTimeoutMinutes));
            var subOpts = new RunOptions
            {
                MaxIterations = agent.MaxToolIterations ?? opts.MaxIterations, ContextInputLimit = opts.ContextInputLimit,
                Interactive = false, TokenBudget = opts.TokenBudget, IdleTimeoutSec = agent.IdleTimeoutSec ?? opts.IdleTimeoutSec,
                LoopThreshold = agent.LoopThreshold ?? opts.LoopThreshold, ConvergenceEnforced = opts.ConvergenceEnforced,
                BreakerEnabled = opts.BreakerEnabled, ResearchBudget = opts.ResearchBudget, MaxDelegationDepth = opts.MaxDelegationDepth,
                MaxParallelSubTasks = opts.MaxParallelSubTasks, SubAgentTimeoutMinutes = opts.SubAgentTimeoutMinutes, FallbackModelId = opts.FallbackModelId,
            };
            var plan = _toolFactory(agent);
            var outcome = await _runner().RunAsync(new RunRequest
            {
                Agent = agent, Model = model, UserMessage = ChatMessage.User(task), UserId = parent.UserId,
                ConversationId = parent.ConversationId, ProjectId = parent.ProjectId, RunId = runId, ParentRunId = parent.RunId, RootRunId = parent.RootRunId,
                Depth = parent.Depth + 1, WorkspaceRoot = parent.WorkspaceRoot, RunDir = Path.Combine(parent.RunDir, "sub-" + runId.ToString("N")[..8]),
                Options = subOpts, IsSubAgent = true, Tools = plan.Tools, Catalog = plan.Catalog, SearchGuard = parent.SearchGuard, SubAgents = this,
                Activity = parent.Activity,
                Budget = parent.Budget, BudgetScopeId = parent.BudgetScope ?? parent.RootRunId.ToString(),
            }, e => { if (e.Type is "tool.started" or "tool.finished") parent.Emit(e with { Data = new { sub = runId, data = e.Data } }); }, cts.Token);
            // 产物登记必须走线程安全的接口：后台子 Agent 与主线程会同时写父运行的产物清单
            foreach (var a in outcome.Artifacts) parent.AddArtifact(a);
            var ok = outcome.Status is RunStatus.Succeeded or RunStatus.Partial;
            var text = outcome.FinalText.Replace("[done]", "").Trim();
            parent.Emit(new("subrun.finished", new { runId, agent = agent.Name, status = outcome.Status.ToString().ToLowerInvariant() }));
            if (!ok)
                return new(false, outcome.ErrorMessage ?? $"子 Agent「{agent.Name}」执行失败（{outcome.Status}）", outcome.ErrorClass);

            // 占位输出不能当成成功内容交回父 Agent（否则父 Agent 无法判断该重试还是放弃）
            if (PlaceholderDetector.LooksLikeFailure(text))
            {
                if (outcome.Artifacts.Count > 0)
                {
                    // 产物已落盘：视为部分成功，让父 Agent 直接读产物，不要重复执行
                    var note = $"【子 Agent「{agent.Name}」未给出总结文字，但已产出 {outcome.Artifacts.Count} 个文件】请直接读取产物完成交付，不要重复派发同一子任务。";
                    parent.Emit(new("message.delta", new { text = note }));
                    return new(true, note + "\n产物：" + string.Join("、", outcome.Artifacts.Take(10)), "delivered_without_summary");
                }
                // 空产出也要把「已经拿到的材料」交回父 Agent：
                // 否则父 Agent 只看到一句「没有产出」，只能从头再来一遍（实测会白白耗掉十几分钟）。
                var evidence = PartialEvidence(outcome);
                return new(false,
                    $"子 Agent「{agent.Name}」没有产出任何内容（状态 {outcome.Status}，错误 {outcome.ErrorClass ?? "无"}）。"
                    + $"（子 Agent 最多可进行 {subOpts.MaxIterations} 轮工具调用，用尽后不会再输出总结）"
                    + evidence
                    + "请基于以上材料自己收敛结论；确实还不够时缩小任务范围、补齐上下文或改派他人，不要重复派发同一子任务。", "empty_output");
            }

            return new(true, text, outcome.ErrorClass);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            parent.Emit(new("subrun.finished", new { runId, agent = agent.Name, status = "timeout" }));
            return new(false, $"子 Agent 超过 {opts.SubAgentTimeoutMinutes} 分钟未完成，已终止", "timeout");
        }
        finally
        {
            if (acquired) sem.Release();
            ReleaseParallel(parent.RootRunId);
        }
    }

    /// <summary>
    /// 子 Agent 没给出总结时，抽取它最后几条工具结果回传给父 Agent——
    /// 这些是「已经拿到的材料」，父 Agent 据此作答即可，不必重跑一遍同样的检索。
    /// </summary>
    private static string PartialEvidence(RunOutcome outcome, int max = 3, int per = 700)
    {
        var tools = outcome.Produced?.Where(m => m.Role == Role.Tool).ToList() ?? new List<ChatMessage>();
        if (tools.Count == 0) return "";
        var picked = tools.Skip(Math.Max(0, tools.Count - max)).ToList();
        var sb = new StringBuilder();
        sb.Append($"【子 Agent 已取到的材料（最后 {picked.Count} 条工具结果，不是最终结论，请自行核验后作答）】");
        foreach (var m in picked)
        {
            var c = (m.Content ?? "").Replace("\r", "").Trim();
            if (c.Length > per) c = c[..per] + "…";
            if (c.Length == 0) continue;
            sb.Append($"\n· {m.ToolName ?? "工具"}：{c}");
        }
        return sb.Length > 0 ? sb.ToString() : "";
    }
}

/// <summary>派发的异步子任务表（按根运行隔离）。</summary>
public static class SubAgentTasks
{
    public sealed class Entry { public string Id = ""; public string AgentName = ""; public Task<SubAgentResult> Task = null!; public bool Collected; }
    private static readonly ConcurrentDictionary<Guid, ConcurrentDictionary<string, Entry>> Tables = new();
    /// <summary>每个根运行的任务号计数器（原子递增）：并发派发不会产生相同 ID。</summary>
    private static readonly ConcurrentDictionary<Guid, int> Counters = new();
    /// <summary>已完成条目保留上限（防止长期运行内存膨胀）。</summary>
    public const int MaxKeptCompleted = 64;

    public static ConcurrentDictionary<string, Entry> For(Guid root) => Tables.GetOrAdd(root, _ => new());

    /// <summary>
    /// 原子生成任务 ID。
    /// 原来用「table.Count + 1」——ID 生成与写入不是原子的，并发派发会拿到相同的 task-N，
    /// 后写覆盖前写，前一个子任务的 Task 引用丢失，结果永远收不回来。
    /// </summary>
    public static string NextId(Guid root) => "task-" + Counters.AddOrUpdate(root, 1, (_, v) => v + 1);

    /// <summary>
    /// 释放根运行的任务表：**保留已完成条目**（父运行结束后仍能 collect_task 取回结果），
    /// 清掉未完成的条目，并限制已完成条目数量。
    /// </summary>
    public static void Release(Guid root)
    {
        if (!Tables.TryGetValue(root, out var table)) return;
        foreach (var kv in table.ToArray())
            if (!kv.Value.Task.IsCompleted) table.TryRemove(kv.Key, out _);
        var done = table.Values.Where(e => e.Task.IsCompleted).ToList();
        if (done.Count > MaxKeptCompleted)
            foreach (var e in done.Skip(MaxKeptCompleted)) table.TryRemove(e.Id, out _);
    }
}

public static class KernelTools
{
    public static IEnumerable<ITool> Create(IPromptResources res, IAgentCatalog agents) => new ITool[]
    {
        new ReadToolOutputTool(), new ReadSkillTool(res), new ReadStandardTool(res),
        new QueryCombinationTool(res), new ReadSubLibraryTool(res),
        new DelegateTool(agents), new CreateSubAgentTool(agents), new DispatchTaskTool(agents), new WaitTasksTool(), new CollectTaskTool(),
    };
}

sealed class ReadToolOutputTool : ITool
{
    public string Name => "read_tool_output";
    public string Description => "分页读取此前被截断的工具结果全文。参数 ref 为结果里给出的引用名（如 tool-0003.txt），offset/limit 为字符偏移与长度（默认 0/8000）。";
    public JsonObject Schema => ToolArgs.Schema(new[] { "ref" }, ("ref", "string", "引用名"), ("offset", "integer", "起始字符偏移"), ("limit", "integer", "读取长度，最大 16000"));
    public ToolCategory Category => ToolCategory.ReadOnly;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext ctx, CancellationToken ct)
    {
        var r = ToolArgs.Str(a, "ref");
        if (r.Contains('/') || r.Contains('\\') || r.Contains("..")) return Task.FromResult(ToolResult.Fail("引用名不合法", "invalid_arguments"));
        var path = Path.Combine(ctx.RunDir, r);
        if (!File.Exists(path)) return Task.FromResult(ToolResult.Fail($"找不到引用 {r}", "not_found"));
        var text = File.ReadAllText(path);
        var off = Math.Clamp(ToolArgs.Int(a, "offset", 0), 0, text.Length);
        var len = Math.Clamp(ToolArgs.Int(a, "limit", 8000), 1, 16000);
        var seg = text.Substring(off, Math.Min(len, text.Length - off));
        var more = off + seg.Length < text.Length ? $"\n[还有内容：下一页 offset={off + seg.Length}，总长 {text.Length}]" : "";
        return Task.FromResult(ToolResult.Ok(seg + more));
    }
}

sealed class ReadSkillTool(IPromptResources res) : ITool
{
    public string Name => "read_skill";
    public string Description => "读取一个元方法（技能）的正文，支持分页。参数 name 为技能编号（如 G-01）或名称；"
        + "offset/limit 为字符偏移与长度（limit 最大 2000，默认 1200）。返回正文片段、原文总长与下一页 offset。";
    public JsonObject Schema => ToolArgs.Schema(new[] { "name" },
        ("name", "string", "技能编号或名称"), ("offset", "integer", "起始字符偏移，默认 0"), ("limit", "integer", "读取长度，最大 2000"));
    public ToolCategory Category => ToolCategory.ReadOnly;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext ctx, CancellationToken ct)
    {
        var body = res.SkillBody(ToolArgs.Str(a, "name"));
        if (body == null) return Task.FromResult(ToolResult.Fail("未找到该技能（可用 read_skill 名称列出候选，或按编号重试）", "not_found"));
        var off = Math.Clamp(ToolArgs.Int(a, "offset", 0), 0, body.Length);
        var len = Math.Clamp(ToolArgs.Int(a, "limit", 1200), 1, 2000);
        var seg = body.Substring(off, Math.Min(len, body.Length - off));
        var more = off + seg.Length < body.Length ? $"\n[还有内容：下一页 offset={off + seg.Length}，总长 {body.Length}]" : $"\n[全文已读完，总长 {body.Length}]";
        return Task.FromResult(ToolResult.Ok(seg + more));
    }
}

sealed class ReadStandardTool(IPromptResources res) : ITool
{
    public string Name => "read_standard";
    public string Description => "检索或读取规范。两种用法：① 传 standard_id（如 N-01，可逗号分隔多个）读取整版条款；"
        + "② 传 standard_query 按名称/摘要/applies 检索规范列表（规范库条目多时不要靠猜编号）。"
        + "两者都不传则列出全部规范摘要。offset/limit 控制返回长度（limit 最大 8000，默认 8000）。";
    public JsonObject Schema => ToolArgs.Schema(null,
        ("standard_id", "string", "规范编号，如 N-01；多个用逗号分隔"), ("standard_query", "string", "检索词：按名称、摘要或适用范围查规范"),
        ("offset", "integer", "起始字符偏移，默认 0"), ("limit", "integer", "读取长度，最大 8000"));
    public ToolCategory Category => ToolCategory.ReadOnly;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext ctx, CancellationToken ct)
    {
        var ids = ToolArgs.Str(a, "standard_id").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var query = ToolArgs.Str(a, "standard_query");
        var off = Math.Clamp(ToolArgs.Int(a, "offset", 0), 0, int.MaxValue);
        var len = Math.Clamp(ToolArgs.Int(a, "limit", 8000), 1, 8000);

        // 检索模式：按查询词找规范
        if (ids.Length == 0 && query.Length > 0)
        {
            var hits = res.SearchStandards(query, 12);
            if (hits.Count == 0) return Task.FromResult(ToolResult.Ok($"没有规范匹配「{query}」。可用 read_sublibrary 看五维分类，或 read_standard 不带参数列出全部规范。"));
            var sb = new System.Text.StringBuilder($"匹配「{query}」的规范（{hits.Count} 条）：\n");
            foreach (var h in hits) sb.AppendLine($"- [{h.Id}] {h.Name}｜{h.Summary}");
            sb.AppendLine("\n用 read_standard(standard_id=…) 读取整版条款。");
            return Task.FromResult(ToolResult.Ok(sb.ToString()));
        }

        // 列出全部
        if (ids.Length == 0 && query.Length == 0)
        {
            var all = res.AllStandards;
            var sb = new System.Text.StringBuilder($"规范库共 {all.Count} 条：\n");
            foreach (var s in all) sb.AppendLine($"- [{s.Id}] {s.Name}｜{s.Summary}");
            sb.AppendLine("\n用 read_standard(standard_id=…) 读取整版条款；用 read_standard(standard_query=…) 按词检索。");
            return Task.FromResult(ToolResult.Ok(sb.ToString()));
        }

        // 整版读取
        var parts = new List<string>();
        foreach (var p in ids)
        {
            var b = res.StandardBody(p);
            if (b == null) { parts.Add($"## {p}\n（未找到该规范编号）"); continue; }
            var head = $"## {p}";
            var tpl = res.StandardTemplates(p);
            if (tpl.Count > 0) head += $"（本规范引用模板：{string.Join("、", tpl)}；模板路径相对工作区根目录）";
            var checks = res.StandardChecks(p);
            if (checks.Count > 0) head += $"（机器校验项 {checks.Count} 条：{string.Join("、", checks.Select(c => c.Key + " = " + c.Value))}）";
            parts.Add(head + "\n" + b);
        }
        var full = string.Join("\n\n", parts);
        if (off >= full.Length) return Task.FromResult(ToolResult.Ok(full));
        var seg = full.Substring(off, Math.Min(len, full.Length - off));
        var more = off + seg.Length < full.Length ? $"\n[还有内容：下一页 offset={off + seg.Length}，总长 {full.Length}]" : "";
        return Task.FromResult(ToolResult.Ok(seg + more));
    }
}

sealed class QueryCombinationTool(IPromptResources res) : ITool
{
    public string Name => "query_combination";
    public string Description => "查询成品类型（组合）：一个成品对应的方法序列 + 规范集合 + 触发词。"
        + "参数 query 为成品类型或触发词（如「一页纸」「投决材料」）；留空列出全部组合。";
    public JsonObject Schema => ToolArgs.Schema(null, ("query", "string", "成品类型或触发词；留空列出全部"));
    public ToolCategory Category => ToolCategory.ReadOnly;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext ctx, CancellationToken ct)
    {
        var q = ToolArgs.Str(a, "query");
        var hits = res.SearchCombinations(q, 10);
        if (hits.Count == 0) return Task.FromResult(ToolResult.Ok("没有匹配的成品类型。"));
        var sb = new System.Text.StringBuilder();
        foreach (var h in hits)
        {
            var body = res.CombinationBody(h.Id);
            sb.AppendLine(body ?? $"## {h.Id} {h.Name}");
            sb.AppendLine();
        }
        return Task.FromResult(ToolResult.Ok(sb.ToString().TrimEnd()));
    }
}

sealed class ReadSubLibraryTool(IPromptResources res) : ITool
{
    public string Name => "read_sublibrary";
    public string Description => "读取规范子库的说明（内容 N / 表达 X / 格式 F / 证据 E / 交付 D 五个维度），"
        + "用于判断「哪一类规范管这件事」。参数 prefix 为子库前缀（N/X/F/E/D）；留空列出全部子库。";
    public JsonObject Schema => ToolArgs.Schema(null, ("prefix", "string", "子库前缀 N/X/F/E/D"));
    public ToolCategory Category => ToolCategory.ReadOnly;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext ctx, CancellationToken ct)
    {
        var p = ToolArgs.Str(a, "prefix");
        if (p.Length == 0)
        {
            var sb = new System.Text.StringBuilder("规范子库：\n");
            foreach (var s in res.SubLibraries) sb.AppendLine($"- [{s.Prefix}] {s.Name}：{s.Query}");
            return Task.FromResult(ToolResult.Ok(sb.ToString()));
        }
        var body = res.SubLibraryBody(p);
        if (body == null) return Task.FromResult(ToolResult.Fail($"未找到子库「{p}」（可用 N/X/F/E/D）", "not_found"));
        return Task.FromResult(ToolResult.Ok(body));
    }
}

sealed class DelegateTool(IAgentCatalog agents) : ITool
{
    public string Name => "delegate_to_sub_agent";
    public string Description => "把一个子任务同步委派给指定名称的子 Agent，等待其完成并返回结果。任务描述必须自包含。";
    public JsonObject Schema => ToolArgs.Schema(new[] { "agent_name", "task" }, ("agent_name", "string", "子 Agent 名称"), ("task", "string", "自包含的任务描述"));
    public ToolCategory Category => ToolCategory.ReadOnly;
    public TimeSpan Timeout => TimeSpan.FromMinutes(30);
    public async Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext ctx, CancellationToken ct)
    {
        if (ctx.SubAgents == null) return ToolResult.Fail("当前环境不支持委派", "unsupported");
        if (BudgetGate.Blocked(ctx, out var why)) return ToolResult.Fail(why, "budget_exhausted");
        var name = ToolArgs.Str(a, "agent_name");
        var agent = agents.FindByName(name);
        if (agent == null || (agent.Status != "published" && !agent.IsTemporary))
        {
            var hint = string.Join("、", agents.Delegatable().Take(10).Select(x => x.Name));
            return ToolResult.Fail($"找不到子 Agent「{name}」。可用：{hint}", "not_found");
        }
        var r = await ctx.SubAgents.RunAsync(agent, ToolArgs.Str(a, "task"), ctx, ct);
        return r.Success ? ToolResult.Ok(r.Text) : ToolResult.Fail(r.Text, r.ErrorClass);
    }
}

sealed class CreateSubAgentTool(IAgentCatalog agents) : ITool
{
    public string Name => "create_sub_agent";
    public string Description => "为当前任务临时组装一个子 Agent（任务结束后归档，不进入用户 Agent 列表）。工具集不得超过你自己的工具集。返回子 Agent 名称，之后用 delegate_to_sub_agent 委派。";
    public JsonObject Schema
    {
        get
        {
            var s = ToolArgs.Schema(new[] { "name", "mission" }, ("name", "string", "子 Agent 名称"), ("mission", "string", "职责与成品要求"));
            ((JsonObject)s["properties"]!)["tools"] = new JsonObject { ["type"] = "array", ["description"] = "工具名列表（可选）", ["items"] = new JsonObject { ["type"] = "string" } };
            return s;
        }
    }
    public ToolCategory Category => ToolCategory.AgentManagement;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext ctx, CancellationToken ct)
    {
        if (ctx.Agent == null || ctx.Tools == null) return Task.FromResult(ToolResult.Fail("上下文缺失", "internal"));
        if (BudgetGate.Blocked(ctx, out var why)) return Task.FromResult(ToolResult.Fail(why, "budget_exhausted"));
        var req = (a["tools"] as JsonArray)?.Select(x => x?.GetValue<string>() ?? "").Where(x => x.Length > 0).ToList() ?? new();
        var own = ctx.Tools.All.Select(t => t.Name).ToHashSet();
        // 按需模式下，被委派的工具可能不在直调集里，但仍在 Agent 的权限目录内
        foreach (var e in ctx.Catalog?.Entries ?? (IReadOnlyList<ToolCatalogEntry>)Array.Empty<ToolCatalogEntry>())
            if (!OnDemandPolicy.IsChannelTool(e.Name)) own.Add(e.Name);
        var allowed = (req.Count == 0 ? new List<string> { "read_file", "list_files", "find_files", "grep_content", "read_skill", "read_standard" } : req)
            .Where(own.Contains).Where(n => n is not ("create_sub_agent" or "dispatch_task" or "delegate_to_sub_agent")).ToList();
        var sub = new AgentDefinition
        {
            Name = ToolArgs.Str(a, "name"), Description = ToolArgs.Str(a, "mission"), Soul = "你是一个临时子 Agent。职责：" + ToolArgs.Str(a, "mission"),
            Status = "published", Visibility = "hidden", IsTemporary = true, CreatedByRunId = ctx.RunId, EnabledToolIds = allowed,
            ModelIds = ctx.Agent.ModelIds.ToList(), DefaultModelId = ctx.Agent.DefaultModelId, Params = ctx.Agent.Params, ProjectAware = ctx.Agent.ProjectAware,
        };
        if (string.IsNullOrWhiteSpace(sub.Name)) return Task.FromResult(ToolResult.Fail("缺少名称", "invalid_arguments"));
        if (agents.FindByName(sub.Name) != null) return Task.FromResult(ToolResult.Fail($"名称「{sub.Name}」已存在，请换一个", "conflict"));
        agents.SaveTemporary(sub);
        var budget = sub.MaxToolIterations ?? ctx.Options.MaxIterations;
        return Task.FromResult(ToolResult.Ok($"已创建临时子 Agent「{sub.Name}」，工具：{string.Join("、", allowed)}。"
            + $"它最多可进行 {budget} 轮工具调用——请把任务描述写成能在该预算内完成的范围"
            + "（例如「用 search_materials 定位 + read_material(query=…) 直读命中行」，而不是「通读全文」），否则它会耗尽预算且不给总结。"
            + "请用 delegate_to_sub_agent 委派任务。"));
    }
}

sealed class DispatchTaskTool(IAgentCatalog agents) : ITool
{
    public string Name => "dispatch_task";
    public string Description => "异步派发子任务给子 Agent，立即返回 task_id；之后用 wait_tasks 等待、collect_task 取结果。";
    public JsonObject Schema => ToolArgs.Schema(new[] { "agent_name", "task" }, ("agent_name", "string", "子 Agent 名称"), ("task", "string", "自包含的任务描述"));
    public ToolCategory Category => ToolCategory.ReadOnly;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext ctx, CancellationToken ct)
    {
        if (ctx.SubAgents == null) return Task.FromResult(ToolResult.Fail("当前环境不支持派发", "unsupported"));
        if (BudgetGate.Blocked(ctx, out var why)) return Task.FromResult(ToolResult.Fail(why, "budget_exhausted"));
        var agent = agents.FindByName(ToolArgs.Str(a, "agent_name"));
        if (agent == null) return Task.FromResult(ToolResult.Fail("找不到该子 Agent", "not_found"));
        var table = SubAgentTasks.For(ctx.RootRunId);
        // 任务 ID 必须原子生成：并发派发会产生相同 task-N，后写覆盖前写 → 前一个结果永远收不回来
        var id = SubAgentTasks.NextId(ctx.RootRunId);
        var runner = ctx.SubAgents; var task = ToolArgs.Str(a, "task");
        // 后台子 Agent 必须继承父运行的取消令牌：父运行取消/结束后它要跟着停，
        // 否则它会继续烧预算（原来传的是 CancellationToken.None）。
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.Cancellation);
        table[id] = new SubAgentTasks.Entry
        {
            Id = id,
            AgentName = agent.Name,
            Task = Task.Run(async () =>
            {
                try { return await runner.RunAsync(agent, task, ctx, cts.Token); }
                finally { cts.Dispose(); }
            })
        };
        return Task.FromResult(ToolResult.Ok($"已派发 {id} 给「{agent.Name}」。"));
    }
}

sealed class WaitTasksTool : ITool
{
    public string Name => "wait_tasks";
    public string Description => "等待已派发的子任务完成（最长 timeout_seconds，默认 300）。返回各任务状态。";
    public JsonObject Schema => ToolArgs.Schema(null, ("timeout_seconds", "integer", "最长等待秒数"));
    public ToolCategory Category => ToolCategory.ReadOnly;
    public TimeSpan Timeout => TimeSpan.FromMinutes(31);
    public async Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext ctx, CancellationToken ct)
    {
        var table = SubAgentTasks.For(ctx.RootRunId);
        var pending = table.Values.Where(e => !e.Task.IsCompleted).Select(e => e.Task).ToArray();
        var wait = TimeSpan.FromSeconds(Math.Clamp(ToolArgs.Int(a, "timeout_seconds", 300), 1, 1800));
        if (pending.Length > 0)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var all = Task.WhenAll(pending);
            while (!all.IsCompleted && wait > TimeSpan.Zero)
            {
                var step = TimeSpan.FromSeconds(Math.Min(5, wait.TotalSeconds));
                await Task.WhenAny(all, Task.Delay(step, ct)); wait -= step; ctx.Activity.Touch("等待子任务");
            }
        }
        return ToolResult.Ok(string.Join("\n", table.Values.Select(e => $"{e.Id}（{e.AgentName}）：{(e.Task.IsCompleted ? "完成" : "进行中")}")));
    }
}

sealed class CollectTaskTool : ITool
{
    public string Name => "collect_task";
    public string Description => "取回已完成子任务的结果。参数 task_id。";
    public JsonObject Schema => ToolArgs.Schema(new[] { "task_id" }, ("task_id", "string", "dispatch_task 返回的 id"));
    public ToolCategory Category => ToolCategory.ReadOnly;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext ctx, CancellationToken ct)
    {
        if (!SubAgentTasks.For(ctx.RootRunId).TryGetValue(ToolArgs.Str(a, "task_id"), out var e)) return Task.FromResult(ToolResult.Fail("找不到该任务", "not_found"));
        if (!e.Task.IsCompleted) return Task.FromResult(ToolResult.Fail("任务尚未完成，请先 wait_tasks", "not_ready"));
        e.Collected = true;
        var r = e.Task.Result;
        return Task.FromResult(r.Success ? ToolResult.Ok(r.Text) : ToolResult.Fail(r.Text, r.ErrorClass));
    }
}
