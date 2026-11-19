using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace YGServer.Kernel;

/// <summary>
/// 按需工具（on-demand tools）策略。
///
/// 解决的问题：Agent 的工具面一大，工具契约（schema）就会吃掉大量上下文与缓存前缀，
/// 而绝大多数工具在一次任务里根本用不上。做法是**直调集 + 按需目录**两段：
/// 直调集永远随请求发出；按需目录里的工具模型先 search_tools 找到、再 load_tools 读契约、
/// 最后 invoke_tool 调用——契约与结果都是**运行期局部实例**，不写回 Agent 配置。
///
/// 两条硬约束：
/// ① 权限边界不放松——按需目录 = 该 Agent 的 EnabledToolIds 白名单（再按项目/委派作用域过滤），
///    只是把「直调」换成「按需」，不会让模型拿到白名单之外的工具。
/// ② 交付类工具永远直调——收尾阶段必须能写文件，不能要求模型先加载契约。
/// </summary>
public static class OnDemandPolicy
{
    /// <summary>核心 10 工具（文件读写 + 资源读取）：始终直调。</summary>
    public static readonly string[] CoreTools =
    {
        "read_file", "write_file", "append_file", "list_files", "find_files",
        "grep_content", "read_skill", "read_standard", "query_combination", "read_sublibrary",
    };

    /// <summary>交付与兜底工具：收尾阶段必须可用，不进按需加载。</summary>
    public static readonly string[] AlwaysDirect = { "generate_document", "attach_file", "read_tool_output" };

    /// <summary>按需通道工具名（自身永远直调）。</summary>
    public static readonly string[] ChannelTools = { "search_tools", "load_tools", "invoke_tool" };

    public static bool IsAlwaysDirect(string name)
        => CoreTools.Contains(name, StringComparer.Ordinal) || AlwaysDirect.Contains(name, StringComparer.Ordinal);

    public static bool IsChannelTool(string name) => ChannelTools.Contains(name, StringComparer.Ordinal);
}

/// <summary>工具类别的中文标签（目录与提示词共用）。</summary>
public static class ToolCategoryLabel
{
    public static string Of(ToolCategory c) => c switch
    {
        ToolCategory.ReadOnly => "只读",
        ToolCategory.WorkspaceWrite => "写工作区",
        ToolCategory.DestructiveFile => "破坏性文件操作",
        ToolCategory.StageChange => "项目阶段变更",
        ToolCategory.AgentManagement => "Agent 管理",
        ToolCategory.ExternalCommunication => "对外通信",
        ToolCategory.SystemControl => "系统控制",
        ToolCategory.OnDemandDispatch => "按需调度",
        _ => "未分类",
    };
}

/// <summary>工具能力目录条目。</summary>
public sealed record ToolCatalogEntry(
    string Name,
    string Description,
    ToolCategory Category,
    bool Direct,
    JsonObject Schema,
    int Estimate)
{
    /// <summary>契约文本（load_tools 返回给模型的内容）。</summary>
    public string Contract()
    {
        var sb = new StringBuilder();
        sb.Append("【").Append(Name).Append("】").Append(Description).Append('\n');
        sb.Append("类别：").Append(ToolCategoryLabel.Of(Category)).Append("（").Append(Category).Append("）\n");
        sb.Append("参数契约：").Append(Schema.ToJsonString());
        return sb.ToString();
    }

    /// <summary>一行摘要（清单用）。</summary>
    public string Line() => $"- {Name}｜{ToolCategoryLabel.Of(Category)}｜{(Direct ? "直调" : "按需")}｜{Description}";
}

/// <summary>一次运行的工具装配结果：直调集 + 能力目录。</summary>
public sealed record ToolPlan(ToolSet Tools, ToolCatalog Catalog);

/// <summary>
/// 工具能力目录：一次运行内可见的全部工具（含直调与按需），带契约估算。
/// 目录由服务端装配，模型只能看到自己 Agent 白名单内的工具。
/// </summary>
public sealed class ToolCatalog
{
    private readonly Dictionary<string, ITool> _tools = new(StringComparer.Ordinal);
    public IReadOnlyList<ToolCatalogEntry> Entries { get; }

    public ToolCatalog(IEnumerable<ITool> tools, IEnumerable<string>? directNames = null)
    {
        var direct = new HashSet<string>(directNames ?? Array.Empty<string>(), StringComparer.Ordinal);
        var list = new List<ToolCatalogEntry>();
        foreach (var t in tools)
        {
            _tools[t.Name] = t;
            var schema = t.Schema;
            var est = TokenEstimator.Estimate(t.Name + t.Description + schema.ToJsonString());
            list.Add(new ToolCatalogEntry(t.Name, t.Description, t.Category, direct.Contains(t.Name), schema, est));
        }
        Entries = list.OrderBy(e => e.Direct ? 0 : 1).ThenBy(e => e.Name, StringComparer.Ordinal).ToList();
    }

    public ITool? Find(string name) => _tools.GetValueOrDefault(name);
    public ToolCatalogEntry? Entry(string name) => Entries.FirstOrDefault(e => e.Name.Equals(name, StringComparison.Ordinal));

    /// <summary>按需目录里（不可直调）的工具。</summary>
    public IEnumerable<ToolCatalogEntry> OnDemandEntries => Entries.Where(e => !e.Direct && !OnDemandPolicy.IsChannelTool(e.Name));

    /// <summary>本次运行允许按需加载的工具总数。</summary>
    public int OnDemandCount => OnDemandEntries.Count();
}

/// <summary>
/// 按需加载会话（每次运行一个）。
/// 记录当前持有的契约、累计估算与加载轮次——用于「同批次加载的工具不能在同一轮立即调用」。
/// </summary>
public sealed class OnDemandSession
{
    /// <summary>单批契约估算上限（token）。</summary>
    public const int MaxContractEstimate = 4000;
    /// <summary>整次运行的契约累计估算上限（token）。</summary>
    public const int MaxBatchEstimate = 8000;
    /// <summary>同时持有的契约数量上限。</summary>
    public const int MaxBatchRefs = 3;

    /// <summary>当前轮次（由运行器在每轮工具执行前更新）。</summary>
    public int Round { get; set; }

    /// <summary>当前持有的工具契约名。</summary>
    public List<string> Held { get; } = new();
    /// <summary>工具 → 加载所在轮次。</summary>
    public Dictionary<string, int> LoadedRound { get; } = new(StringComparer.Ordinal);
    /// <summary>累计契约估算（已加载过的都算，释放不退款——防止反复加载绕过上限）。</summary>
    public int CumulativeEstimate { get; private set; }
    public int SearchCount { get; set; }
    public int LoadCount { get; set; }
    public int InvokeCount { get; set; }

    public bool IsHeld(string name) => Held.Contains(name, StringComparer.Ordinal);

    /// <summary>是否「本轮刚加载」——本轮刚加载的契约不允许本轮立即调用。</summary>
    public bool LoadedThisRound(string name) => LoadedRound.TryGetValue(name, out var r) && r >= Round;

    public void AddEstimate(int est) => CumulativeEstimate += est;

    /// <summary>释放契约（replace=true 时调用）。</summary>
    public void ReleaseAll()
    {
        Held.Clear();
        LoadedRound.Clear();
    }

    public string BudgetReport() =>
        $"已持有 {Held.Count}/{MaxBatchRefs} 个契约；本次运行契约预算 {CumulativeEstimate}/{MaxBatchEstimate} token";
}

/// <summary>工具可自定义确认框摘要（按需通道用：给用户看的是「要调用的真实工具」）。</summary>
public interface IConfirmSummaryProvider
{
    string Describe(JsonObject args);
}

/// <summary>search_tools：在能力清单里检索可用工具。</summary>
public sealed class SearchToolsTool : ITool
{
    public string Name => "search_tools";
    public string Description => "在完整能力清单里检索可用工具（关键词）。返回匹配项 + 全量清单（标注直调/按需）。"
        + "需要某个能力但清单里没有时，先查清单再决定，不要臆造工具名。";
    public JsonObject Schema => ToolArgs.Schema(new[] { "query" },
        ("query", "string", "关键词，如「搜索」「pdf」「子 agent」「项目任务」"),
        ("limit", "integer", "返回的匹配项数量，默认 8，最大 20"));
    public ToolCategory Category => ToolCategory.ReadOnly;
    public TimeSpan Timeout => TimeSpan.FromSeconds(20);

    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext ctx, CancellationToken ct)
    {
        var catalog = ctx.Catalog;
        if (catalog == null || catalog.Entries.Count == 0)
            return Task.FromResult(ToolResult.Fail("当前运行没有工具目录。", "no_catalog"));
        if (ctx.OnDemand != null) ctx.OnDemand.SearchCount++;
        var query = ToolArgs.Str(a, "query").Trim();
        var limit = Math.Clamp(ToolArgs.Int(a, "limit", 8), 1, 20);

        var scored = catalog.Entries
            .Where(e => !OnDemandPolicy.IsChannelTool(e.Name))
            .Select(e => (entry: e, score: Score(e, query)))
            .Where(x => query.Length == 0 || x.score > 0)
            .OrderByDescending(x => x.score).ThenBy(x => x.entry.Name, StringComparer.Ordinal)
            .ToList();

        var sb = new StringBuilder();
        if (query.Length == 0)
        {
            sb.AppendLine($"共 {catalog.Entries.Count} 项能力（按需目录 {catalog.OnDemandCount} 项）。");
        }
        else
        {
            sb.AppendLine($"匹配「{query}」的能力（{scored.Count} 项命中，取前 {Math.Min(limit, scored.Count)} 项）：");
            foreach (var x in scored.Take(limit))
                sb.AppendLine($"- {x.entry.Name}｜{ToolCategoryLabel.Of(x.entry.Category)}｜{(x.entry.Direct ? "直调" : "需先 load_tools")}｜{x.entry.Description}");
            if (scored.Count == 0) sb.AppendLine("（没有匹配项；可换关键词，或看下面的全量清单）");
        }

        sb.AppendLine();
        sb.AppendLine($"全量能力清单（共 {catalog.Entries.Count - OnDemandPolicy.ChannelTools.Length} 项）：");
        foreach (var e in catalog.Entries.Where(e => !OnDemandPolicy.IsChannelTool(e.Name)))
            sb.AppendLine(e.Line());
        sb.AppendLine();
        sb.AppendLine(catalog.OnDemandCount > 0
            ? $"标注「按需」的工具需要先用 load_tools([\"工具名\"]) 读契约，再用 invoke_tool 调用；标注「直调」的工具直接调用即可。"
            : "当前没有需要按需加载的工具，直接调用即可。");
        return Task.FromResult(ToolResult.Ok(sb.ToString()));
    }

    /// <summary>中文优先：整串子串命中权重最高，其次按空白切词命中名称/描述。</summary>
    internal static int Score(ToolCatalogEntry e, string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return 1;
        var q = query.Trim().ToLowerInvariant();
        var name = e.Name.ToLowerInvariant();
        var desc = e.Description.ToLowerInvariant();
        var score = 0;
        if (name == q) score += 20;
        else if (name.Contains(q, StringComparison.Ordinal)) score += 10;
        if (desc.Contains(q, StringComparison.Ordinal)) score += 6;
        if (ToolCategoryLabel.Of(e.Category).Contains(q, StringComparison.Ordinal)) score += 2;
        foreach (var term in q.Split(new[] { ' ', '\t', ',', '，', '、' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (term.Length == 0) continue;
            if (name.Contains(term, StringComparison.Ordinal)) score += 3;
            else if (desc.Contains(term, StringComparison.Ordinal)) score += 2;
        }
        return score;
    }
}

/// <summary>load_tools：按需加载工具契约（受三重预算约束）。</summary>
public sealed class LoadToolsTool : ITool
{
    public string Name => "load_tools";
    public string Description => "按需加载工具契约。参数 tool_names 是工具名数组（一次最多 3 个，单批契约估算不超过 4000 token，"
        + "整次运行累计不超过 8000 token）。加载后下一轮才能用 invoke_tool 调用它。";
    public JsonObject Schema => ToolArgs.Schema(new[] { "tool_names" },
        ("tool_names", "array", "要加载的工具名数组（如 [\"web_search\",\"add_task\"]）"),
        ("replace", "boolean", "是否先释放已持有的契约，默认 false"));
    public ToolCategory Category => ToolCategory.ReadOnly;
    public TimeSpan Timeout => TimeSpan.FromSeconds(20);

    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext ctx, CancellationToken ct)
    {
        var catalog = ctx.Catalog;
        var session = ctx.OnDemand;
        if (catalog == null || session == null)
            return Task.FromResult(ToolResult.Fail("当前运行未启用按需工具通道。", "no_session"));

        var names = new List<string>();
        if (a["tool_names"] is JsonArray arr)
            foreach (var x in arr) { var s = x?.GetValue<string>(); if (!string.IsNullOrWhiteSpace(s)) names.Add(s.Trim()); }
        if (names.Count == 0)
            return Task.FromResult(ToolResult.Fail("未指定工具名。参数 tool_names 是数组，例如 [\"web_search\"]。", "invalid_arguments"));
        if (names.Count > OnDemandSession.MaxBatchRefs)
            return Task.FromResult(ToolResult.Fail($"一次最多加载 {OnDemandSession.MaxBatchRefs} 个工具契约，本次给了 {names.Count} 个。", "batch_too_large"));

        var replace = ToolArgs.Bool(a, "replace", false);
        if (replace) session.ReleaseAll();

        var picked = new List<ToolCatalogEntry>();
        var problems = new List<string>();
        foreach (var n in names.Distinct(StringComparer.Ordinal))
        {
            var e = catalog.Entry(n);
            if (e == null) { problems.Add($"{n}（不在本 Agent 的权限范围内）"); continue; }
            if (OnDemandPolicy.IsChannelTool(n)) { problems.Add($"{n}（按需通道工具本身不可加载）"); continue; }
            if (e.Direct) { problems.Add($"{n}（可直调，无需加载契约）"); continue; }
            if (session.IsHeld(n)) { picked.Add(e); continue; }
            picked.Add(e);
        }
        if (problems.Count > 0)
            return Task.FromResult(ToolResult.Fail("以下工具无法加载：" + string.Join("；", problems) + "。用 search_tools 看可加载清单。", "not_loadable"));

        var estimate = picked.Sum(e => e.Estimate);
        // 先看持有数量，再看预算：持有数超了最好改（replace / 分批），预算超了就得改计划
        var held = new HashSet<string>(session.Held, StringComparer.Ordinal);
        foreach (var e in picked) held.Add(e.Name);
        if (held.Count > OnDemandSession.MaxBatchRefs)
            return Task.FromResult(ToolResult.Fail($"同时最多持有 {OnDemandSession.MaxBatchRefs} 个契约，本次将达到 {held.Count} 个。请用 replace=true 重新加载或分批处理。", "too_many_refs"));
        if (estimate > OnDemandSession.MaxContractEstimate)
            return Task.FromResult(ToolResult.Fail($"本批契约估算 {estimate} token，超过单批上限 {OnDemandSession.MaxContractEstimate}。请分批加载。", "contract_budget_exceeded"));
        if (session.CumulativeEstimate + estimate > OnDemandSession.MaxBatchEstimate)
            return Task.FromResult(ToolResult.Fail($"本次运行的契约预算已用尽（{session.CumulativeEstimate}/{OnDemandSession.MaxBatchEstimate} token）。改用直调工具或缩短任务。", "batch_budget_exceeded"));

        session.LoadCount++;
        session.AddEstimate(estimate);
        var sb = new StringBuilder();
        foreach (var e in picked)
        {
            session.Held.Add(e.Name);
            session.LoadedRound[e.Name] = session.Round;
            sb.AppendLine(e.Contract());
            sb.AppendLine();
        }
        sb.AppendLine($"已加载 {picked.Count} 个契约（本批估算 {estimate} token）。{session.BudgetReport()}。");
        sb.AppendLine("下一轮用 invoke_tool(tool_name=…, arguments=…) 调用；本轮刚加载的契约不能立即调用。");
        return Task.FromResult(ToolResult.Ok(sb.ToString()));
    }
}

/// <summary>invoke_tool：调用已加载契约的工具（按需通道；本身属系统控制类，需用户确认）。</summary>
public sealed class InvokeToolTool : ITool
{
    public string Name => "invoke_tool";
    public string Description => "调用已加载契约的工具。参数 tool_name 是工具名，arguments 是该工具契约里的参数对象。"
        + "只能用 load_tools 加载过的工具；直调工具请直接调用，不要走这里。";
    public JsonObject Schema => ToolArgs.Schema(new[] { "tool_name" },
        ("tool_name", "string", "已加载契约的工具名"),
        ("arguments", "object", "该工具契约里的参数对象"));
    public ToolCategory Category => ToolCategory.OnDemandDispatch;
    public TimeSpan Timeout => TimeSpan.FromSeconds(120);

    /// <summary>确认框展示：给用户看真实工具名与脱敏后的参数。</summary>
    public string Describe(JsonObject args)
    {
        var name = ToolArgs.Str(args, "tool_name");
        var inner = InnerArgs(args);
        var text = inner.ToJsonString();
        return $"按需调用：{name}\n{ConfirmSanitizer.Sanitize(text)}";
    }

    /// <summary>解析内层参数：支持对象，也支持 JSON 字符串。</summary>
    internal static JsonObject InnerArgs(JsonObject args)
    {
        if (args["arguments"] is JsonObject o) return o;
        var s = ToolArgs.Str(args, "arguments");
        if (string.IsNullOrWhiteSpace(s)) return new JsonObject();
        try { return JsonNode.Parse(s) as JsonObject ?? new JsonObject(); }
        catch (JsonException) { return new JsonObject { ["_raw"] = s }; }
    }

    public async Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext ctx, CancellationToken ct)
    {
        var catalog = ctx.Catalog;
        var session = ctx.OnDemand;
        if (catalog == null || session == null)
            return ToolResult.Fail("当前运行未启用按需工具通道。", "no_session");

        var name = ToolArgs.Str(a, "tool_name").Trim();
        if (name.Length == 0) return ToolResult.Fail("缺少参数 tool_name。", "invalid_arguments");
        if (OnDemandPolicy.IsChannelTool(name))
            return ToolResult.Fail($"按需通道工具 {name} 不能通过 invoke_tool 调用。", "invalid_target");
        if (!session.IsHeld(name))
            return ToolResult.Fail($"工具 {name} 还没有加载契约，请先 load_tools([\"{name}\"])。", "contract_not_loaded");
        if (session.LoadedThisRound(name))
            return ToolResult.Fail($"工具 {name} 是本轮刚加载的，不能在同一轮立即调用。请先阅读上面的契约，下一轮再调用。", "loaded_this_round");

        var tool = catalog.Find(name);
        if (tool == null) return ToolResult.Fail($"工具 {name} 不存在。", "tool_not_found");

        // 内层工具自身的授权：按**被调工具的类别**判定（与直调同一套三档）。
        // 通道本身只是转发，不额外加码；未分类工具默认需确认（ToolAuthorization 的安全默认）。
        var perm = ToolAuthorization.Resolve(name, tool.Category);
        if (perm == ToolPermission.Deny)
            return ToolResult.Fail($"工具 {name} 已被策略禁止执行。", "tool_denied");

        var args = InnerArgs(a);
        var bad = ToolArgs.Validate(tool.Schema, args);
        if (bad != null) return ToolResult.Fail($"{name} 参数不合法：{bad}", "invalid_arguments");

        if (perm == ToolPermission.Confirm)
        {
            var broker = ctx.Broker;
            if (broker == null)
                return ToolResult.Fail($"工具 {name} 需要用户确认，当前环境不支持确认，已拒绝。", "confirm_unavailable");
            var shown = ConfirmSanitizer.Sanitize(args.ToJsonString());
            var hash = ConfirmSanitizer.Sha12(name + args.ToJsonString());
            ctx.Emit(new("run.state", new { state = "waiting_confirm" }));
            var ok = await broker.RequestAsync(
                new ConfirmRequest(ctx.RunId.ToString(), "od-" + Guid.NewGuid().ToString("N")[..8], name, $"按需调用：{name}\n{shown}", hash, ctx.UserId),
                ctx.Emit, ct);
            if (!ok)
                return ToolResult.Fail($"用户拒绝了 {name} 的执行（或确认超时）。不要重试同一操作，改为向用户说明并询问下一步。", "user_denied");
        }

        session.InvokeCount++;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(tool.Timeout);
        try
        {
            var res = await tool.ExecuteAsync(args, ctx, cts.Token);
            return res.IsSuccess
                ? ToolResult.Ok($"[{name}] {res.Output}")
                : ToolResult.Fail($"[{name}] {res.Output}", res.ErrorCode);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ToolResult.Fail($"工具 {name} 执行超时（{tool.Timeout.TotalSeconds:0}s）。", "tool_timeout");
        }
        catch (Exception e)
        {
            return ToolResult.Fail($"工具 {name} 执行失败：{e.Message}", "tool_error");
        }
    }
}
