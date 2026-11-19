using System.Collections;
using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace YGServer.Kernel;

public interface IModelGateway
{
    Task<StreamResult> StreamAsync(ModelRequest request, Action<string> onContent, Action<string> onReasoning, CancellationToken ct);
}

public interface IAgentCatalog
{
    AgentDefinition? Get(Guid id);
    AgentDefinition? FindByName(string name);
    IReadOnlyList<AgentDefinition> Delegatable();
    AgentDefinition SaveTemporary(AgentDefinition agent);
}

public interface IModelCatalog
{
    ModelConfig? Get(Guid id);
    ModelConfig? Default();
}

public sealed record ConfirmRequest(string RunId, string CallId, string ToolName, string Summary, string ArgsHash, string UserId);

public interface IConfirmationBroker
{
    /// <summary>挂起直到用户决定；超时视为拒绝。</summary>
    Task<bool> RequestAsync(ConfirmRequest request, Action<RunEvent> emit, CancellationToken ct);
}

/// <summary>
/// 工具类别。授权三档由 <see cref="ToolAuthorization"/> 判定：
/// 未分类（枚举里没有的值）默认需确认——安全默认。
/// </summary>
public enum ToolCategory
{
    /// <summary>只读：读文件、检索、读规范等。</summary>
    ReadOnly,
    /// <summary>写工作区：新建/修改工作区内文件。</summary>
    WorkspaceWrite,
    /// <summary>破坏性文件操作：删除、覆盖既有文件。</summary>
    DestructiveFile,
    /// <summary>项目阶段变更。</summary>
    StageChange,
    /// <summary>Agent 管理：创建、委派、销毁子 Agent。</summary>
    AgentManagement,
    /// <summary>对外通信：发消息、发邮件、调用外部写接口。</summary>
    ExternalCommunication,
    /// <summary>系统控制：改系统设置、服务启停、权限变更等。</summary>
    SystemControl,
    /// <summary>
    /// 按需调度：按需工具通道本身（search_tools / load_tools / invoke_tool）。
    /// 通道自身不直接碰数据——真实权限由**被调工具的类别**判定（见 InvokeToolTool）。
    /// </summary>
    OnDemandDispatch,
}

public interface ITool
{
    string Name { get; }
    string Description { get; }
    JsonObject Schema { get; }
    ToolCategory Category { get; }
    TimeSpan Timeout => TimeSpan.FromSeconds(120);
    Task<ToolResult> ExecuteAsync(JsonObject args, ToolContext ctx, CancellationToken ct);
}

/// <summary>
/// 产物清单（线程安全 + 快照枚举）。
///
/// 为什么不是裸 List&lt;string&gt;：后台子 Agent 会往父运行的清单里 Add，
/// 主线程同时在枚举它——List&lt;T&gt; 在枚举期间被 Add 会抛 InvalidOperationException，整轮运行崩成 internal 失败。
///
/// 写入走并发字典；**枚举与索引一律取快照**，所以枚举期间被并发写入也不会打断。
/// 保留 Add / Contains / Remove 是为了兼容既有调用方（工具实现里登记产物），
/// 但新代码请用 <see cref="ToolContext.AddArtifact"/> / <see cref="ToolContext.RemoveArtifact"/>。
/// </summary>
public sealed class ArtifactRegistry : IReadOnlyList<string>
{
    private readonly ConcurrentDictionary<string, byte> _items = new(StringComparer.Ordinal);

    public int Count => _items.Count;
    public string this[int index] => Snapshot()[index];

    /// <summary>登记一个产物（幂等：同一条不会重复登记）。</summary>
    public void Add(string rel) { if (!string.IsNullOrWhiteSpace(rel)) _items.TryAdd(rel, 0); }
    /// <summary>是否已登记。</summary>
    public bool Contains(string rel) => !string.IsNullOrWhiteSpace(rel) && _items.ContainsKey(rel);
    /// <summary>移除一个产物（文件被删除时）。</summary>
    public bool Remove(string rel) => !string.IsNullOrWhiteSpace(rel) && _items.TryRemove(rel, out _);
    /// <summary>快照（顺序稳定：按路径字典序），消费方统一先取快照再遍历。</summary>
    public string[] Snapshot() => _items.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();

    public IEnumerator<string> GetEnumerator() => ((IEnumerable<string>)Snapshot()).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>由服务端生成，模型不可覆盖。</summary>
public sealed class ToolContext
{
    public required string UserId { get; init; }
    public Guid? ConversationId { get; init; }
    public string? ProjectId { get; init; }
    public Guid RunId { get; init; }
    public Guid? ParentRunId { get; init; }
    public Guid RootRunId { get; init; }
    public int Depth { get; init; }
    public bool Interactive { get; init; } = true;
    public required string WorkspaceRoot { get; init; }
    public required string RunDir { get; init; }
    public Action<RunEvent> Emit { get; init; } = _ => { };
    /// <summary>确认代理（按需通道在工具内部申请确认时用）。</summary>
    public IConfirmationBroker? Broker { get; init; }
    public ActivityClock Activity { get; init; } = new();
    public IServiceProvider? Services { get; init; }
    public SearchTrafficGuard? SearchGuard { get; init; }
    public ISubAgentRunner? SubAgents { get; init; }
    public AgentDefinition? Agent { get; init; }
    public ToolSet? Tools { get; init; }
    /// <summary>本次运行可见的工具能力目录（直调 + 按需）。</summary>
    public ToolCatalog? Catalog { get; init; }
    /// <summary>按需加载会话（每次运行一个；未启用按需模式时为 null）。</summary>
    public OnDemandSession? OnDemand { get; init; }
    /// <summary>任务树共享预算（子任务调度前要看额度）。</summary>
    public TaskTreeBudget? Budget { get; init; }
    /// <summary>预算作用域 ID（任务树根运行）。</summary>
    public string? BudgetScope { get; init; }
    /// <summary>本次运行的取消令牌：后台子 Agent 必须继承它，父运行取消后它们要跟着停（否则继续烧预算）。</summary>
    public CancellationToken Cancellation { get; init; } = CancellationToken.None;
    /// <summary>
    /// 产物清单（相对工作区根）：线程安全容器，枚举取快照。
    /// 之所以不是裸 List&lt;string&gt;：后台子 Agent 会往父运行的清单里 Add，
    /// 主线程同时在枚举它——List&lt;T&gt; 在枚举期间被 Add 会抛 InvalidOperationException，整轮运行崩成 internal 失败。
    /// </summary>
    public ArtifactRegistry Artifacts { get; } = new();
    /// <summary>登记一个产物（幂等）。新代码统一走这个方法。</summary>
    public void AddArtifact(string rel) => Artifacts.Add(rel);
    /// <summary>移除一个产物（文件被删除时）。</summary>
    public bool RemoveArtifact(string rel) => Artifacts.Remove(rel);
    public RunOptions Options { get; init; } = new();

    /// <summary>检索闸门的作用域：本运行（子 Agent 各自独立）。</summary>
    public string SearchScope => RunId.ToString();

    /// <summary>检索闸门的任务树：根运行（父子共享总量）。</summary>
    public string SearchTree => RootRunId.ToString();
}

public sealed class ActivityClock
{
    private long _ticks = DateTime.UtcNow.Ticks;
    public string Step { get; private set; } = "";
    public void Touch(string? step = null) { Interlocked.Exchange(ref _ticks, DateTime.UtcNow.Ticks); if (step != null) Step = step; }
    public TimeSpan Idle => TimeSpan.FromTicks(DateTime.UtcNow.Ticks - Interlocked.Read(ref _ticks));
}

public sealed class RunOptions
{
    public int MaxIterations { get; set; } = 16;
    public int ContextInputLimit { get; set; } = 100_000;
    public bool Interactive { get; set; } = true;
    public long TokenBudget { get; set; }
    public int IdleTimeoutSec { get; set; } = 180;
    public int LoopThreshold { get; set; } = 3;
    public bool ConvergenceEnforced { get; set; } = true;
    public bool BreakerEnabled { get; set; } = true;
    public int ResearchBudget { get; set; } = 32;
    public int MaxDelegationDepth { get; set; } = 2;
    public int MaxParallelSubTasks { get; set; } = 3;
    public int SubAgentTimeoutMinutes { get; set; } = 10;
    public int ConfirmTimeoutMinutes { get; set; } = 30;
    public Guid? FallbackModelId { get; set; }
}

public interface ISubAgentRunner
{
    Task<SubAgentResult> RunAsync(AgentDefinition agent, string task, ToolContext parent, CancellationToken ct);
}

public sealed record SubAgentResult(bool Success, string Text, string? ErrorClass = null);

public sealed class ToolSet
{
    private readonly Dictionary<string, ITool> _tools = new(StringComparer.Ordinal);
    public ToolSet(IEnumerable<ITool> tools) { foreach (var t in tools) _tools[t.Name] = t; }
    public IReadOnlyCollection<ITool> All => _tools.Values;
    public ITool? Find(string name) => _tools.GetValueOrDefault(name);
    public bool Has(string name) => _tools.ContainsKey(name);
    public ToolSet Filter(Func<ITool, bool> keep) => new(_tools.Values.Where(keep));
}
