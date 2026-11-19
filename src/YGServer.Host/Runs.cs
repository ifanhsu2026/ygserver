using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using YGServer.Infrastructure;
using YGServer.Kernel;
using YGServer.Projects;

namespace YGServer.Host;

public sealed class Conversation
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public Guid AgentId { get; set; }
    public int AgentVersion { get; set; }
    public string? ProjectId { get; set; }
    public string Title { get; set; } = "";
    public bool ManualTitle { get; set; }
    public bool Pinned { get; set; }
    public string? CustomPrompt { get; set; }
    public Guid? ModelId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastActiveAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class RunRecord
{
    public string Id { get; set; } = "";
    public string UserId { get; set; } = "";
    public string ConversationId { get; set; } = "";
    public Guid AgentId { get; set; }
    public int AgentVersion { get; set; }
    public Guid? ModelId { get; set; }
    public string Status { get; set; } = "queued";
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? EndedAt { get; set; }
    public int InputTokens { get; set; }
    public int OutputTokens { get; set; }
    public int? CachedTokens { get; set; }
    public string? ErrorClass { get; set; }
    public string? ErrorMessage { get; set; }
    public string? Checkpoint { get; set; }
    public string UserMessageId { get; set; } = "";
    public string? ResumedFrom { get; set; }
    public List<string> Artifacts { get; set; } = new();
    public Dictionary<string, object>? Metrics { get; set; }
    /// <summary>验收状态（与运行状态正交）：not_requested / pending / passed / failed / unknown。</summary>
    public string AcceptanceStatus { get; set; } = "not_requested";
    /// <summary>完成度：complete / partial / undetermined。</summary>
    public string CompletionLevel { get; set; } = "undetermined";
    /// <summary>验收未通过的要点（给界面直接显示「哪里没达标」）。</summary>
    public List<string> AcceptanceIssues { get; set; } = new();
}

public sealed record SeqEvent(long Seq, DateTimeOffset Ts, string Type, JsonElement Data);

public sealed class RunHandle
{
    /// <summary>内存里保留的事件条数上限：长任务/大输出不能把事件缓冲撑到无限大，超出就丢最旧的。</summary>
    public const int MaxBufferedEvents = 2000;
    /// <summary>单个订阅者的缓冲条数上限：客户端太慢（写不进去）就断开它，让它带 Last-Event-ID 重连补齐。</summary>
    public const int SubscriberBuffer = 512;

    public Guid Id { get; init; }
    public string UserId { get; init; } = "";
    public string ConversationId { get; init; } = "";
    public string RunDir { get; init; } = "";
    public CancellationTokenSource Cts { get; } = new();
    public string Status { get; set; } = "queued";
    public bool Completed { get; private set; }
    private readonly object _g = new();
    private readonly List<SeqEvent> _events = new();
    private readonly List<Channel<SeqEvent>> _subs = new();
    private long _seq;

    /// <summary>当前保留的事件条数（诊断与测试用）。</summary>
    public int EventCount { get { lock (_g) return _events.Count; } }
    /// <summary>当前订阅者数量（诊断与测试用）。</summary>
    public int SubscriberCount { get { lock (_g) return _subs.Count; } }

    public SeqEvent Emit(RunEvent e)
    {
        SeqEvent ev;
        lock (_g)
        {
            ev = new SeqEvent(++_seq, DateTimeOffset.UtcNow, e.Type, JsonSerializer.SerializeToElement(e.Data ?? new { }, Json.Options));
            _events.Add(ev);
            // 事件缓冲有界：超出上限就丢最旧的，避免长任务把宿主内存吃光
            if (_events.Count > MaxBufferedEvents) _events.RemoveRange(0, _events.Count - MaxBufferedEvents);
            if (e.Type is not ("message.delta" or "reasoning.delta"))
                try { Directory.CreateDirectory(RunDir); File.AppendAllText(Path.Combine(RunDir, "events.jsonl"), JsonSerializer.Serialize(new { seq = ev.Seq, ts = ev.Ts, type = ev.Type, data = ev.Data }, Json.Options) + "\n"); } catch { }
            // 订阅缓冲有界：写不进去说明这个客户端太慢，直接结束它的订阅（前端重连时用 Last-Event-ID 补齐），不无限堆积
            for (var i = _subs.Count - 1; i >= 0; i--)
            {
                var c = _subs[i];
                if (c.Writer.TryWrite(ev)) continue;
                c.Writer.TryComplete();
                _subs.RemoveAt(i);
            }
        }
        return ev;
    }

    public void Complete() { lock (_g) { Completed = true; foreach (var c in _subs) c.Writer.TryComplete(); _subs.Clear(); } }

    public async IAsyncEnumerable<SeqEvent> Subscribe(long afterSeq, [EnumeratorCancellation] CancellationToken ct)
    {
        Channel<SeqEvent>? ch = null; List<SeqEvent> snapshot;
        lock (_g)
        {
            snapshot = _events.Where(e => e.Seq > afterSeq).ToList();
            // 有界通道：慢客户端不会把事件无限堆在内存里
            if (!Completed)
            {
                ch = Channel.CreateBounded<SeqEvent>(new BoundedChannelOptions(SubscriberBuffer) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true, SingleWriter = false });
                _subs.Add(ch);
            }
        }
        foreach (var e in snapshot) yield return e;
        if (ch == null) yield break;
        try { await foreach (var e in ch.Reader.ReadAllAsync(ct)) yield return e; }
        finally { lock (_g) _subs.Remove(ch); }
    }
}

/// <summary>
/// 幂等键的进程内原子占位。
/// 同一个幂等键的并发请求必须复用同一个运行，否则会创建出两个运行：重复计费、重复副作用。
/// 「查重 → 占位 → 创建」在同一把槽锁里完成，因此不会出现两个请求同时通过查重。
/// </summary>
public sealed class IdempotencyRegistry<T>
{
    private sealed class Slot
    {
        public readonly object Gate = new();
        public bool Created;
        public string? Signature;
        public T? Value;
        public long LastUsedTicks = DateTime.UtcNow.Ticks;
    }

    private readonly ConcurrentDictionary<string, Slot> _slots = new();

    /// <summary>取（或原子地创建）该幂等键对应的结果；同一键但内容不同视为冲突。</summary>
    public T GetOrCreate(string key, string signature, Func<T> factory)
    {
        var slot = _slots.GetOrAdd(key, _ => new Slot());
        lock (slot.Gate)
        {
            slot.LastUsedTicks = DateTime.UtcNow.Ticks;
            if (slot.Created)
            {
                if (!string.Equals(slot.Signature, signature, StringComparison.Ordinal))
                    throw new ConflictException("相同的幂等键对应了不同的请求内容");
                return slot.Value!;
            }
            var v = factory();
            slot.Value = v; slot.Signature = signature; slot.Created = true;
            return v;
        }
    }

    /// <summary>当前占用的槽位数（诊断与测试用）。</summary>
    public int Count => _slots.Count;

    /// <summary>清理长时间未用的槽位（已落盘的幂等记录仍然有效，不影响去重语义）。</summary>
    public int Prune(TimeSpan idle)
    {
        var now = DateTime.UtcNow.Ticks; var n = 0;
        foreach (var kv in _slots)
        {
            var s = kv.Value;
            if (now - s.LastUsedTicks < idle.Ticks) continue;
            // 只删「当前值仍是这个槽位」的，避免把刚被换新的槽位误删
            if (((ICollection<KeyValuePair<string, Slot>>)_slots).Remove(new KeyValuePair<string, Slot>(kv.Key, s))) n++;
        }
        return n;
    }
}

public sealed class ConfirmationBroker : IConfirmationBroker
{
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(30);
    private sealed class Pending { public TaskCompletionSource<bool> Tcs = new(TaskCreationOptions.RunContinuationsAsynchronously); public string UserId = ""; public string Hash = ""; }
    private readonly ConcurrentDictionary<string, Pending> _p = new();
    private readonly TimeSpan _timeout;
    public ConfirmationBroker(TimeSpan? timeout = null) { _timeout = timeout ?? Timeout; }

    public async Task<bool> RequestAsync(ConfirmRequest r, Action<RunEvent> emit, CancellationToken ct)
    {
        var key = r.RunId + ":" + r.CallId;
        var p = new Pending { UserId = r.UserId, Hash = r.ArgsHash }; _p[key] = p;
        emit(new("confirm.required", new { callId = r.CallId, tool = r.ToolName, summary = r.Summary, hash = r.ArgsHash }));
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct); cts.CancelAfter(_timeout);
            using var reg = cts.Token.Register(() => p.Tcs.TrySetResult(false));
            var ok = await p.Tcs.Task;
            ct.ThrowIfCancellationRequested();
            emit(new("confirm.resolved", new { callId = r.CallId, approved = ok }));
            return ok;
        }
        finally { _p.TryRemove(key, out _); }
    }

    public bool Resolve(string runId, string callId, string userId, bool approve, string? hash)
    {
        if (!_p.TryGetValue(runId + ":" + callId, out var p) || p.UserId != userId) return false;
        if (approve && !string.IsNullOrEmpty(hash) && hash != p.Hash) return false;
        p.Tcs.TrySetResult(approve); return true;
    }

    public IReadOnlyList<string> PendingFor(string runId) => _p.Keys.Where(k => k.StartsWith(runId + ":")).Select(k => k[(runId.Length + 1)..]).ToList();
}

/// <summary>按 Agent 白名单装配工具集；非主 Agent 不得委派；非项目感知 Agent 没有项目工具。</summary>
public sealed class ToolFactory
{
    private readonly List<ITool> _all = new();
    public static readonly string[] ProjectToolNames = { "list_projects", "get_project", "update_project", "request_stage_change", "add_task", "update_task", "add_milestone", "add_worklog", "add_risk", "resolve_risk", "search_materials", "read_material", "generate_project_report" };
    public static readonly string[] DelegationToolNames = { "delegate_to_sub_agent", "create_sub_agent", "dispatch_task", "wait_tasks", "collect_task" };
    public static readonly string[] DefaultSubAgentTools = { "read_file", "list_files", "find_files", "grep_content", "read_skill", "read_standard" };

    public ToolFactory(IEnumerable<ITool> all) => _all.AddRange(all);
    public IReadOnlyList<ITool> Catalog => _all;

    /// <summary>
    /// 装配一次运行的工具：直调集 + 能力目录。
    /// 白名单（EnabledToolIds）始终是权限边界；按需模式只改变「直调 / 按需」的分工，不放开权限。
    /// </summary>
    public ToolPlan Plan(AgentDefinition agent)
    {
        var enabled = agent.EnabledToolIds.ToHashSet();
        if (enabled.Count == 0 && (agent.IsTemporary || agent.Visibility == "hidden" || !agent.IsMain)) enabled = DefaultSubAgentTools.ToHashSet();
        var scope = _all.Where(t => enabled.Contains(t.Name)).ToList();
        if (!agent.IsMain) scope.RemoveAll(t => DelegationToolNames.Contains(t.Name));
        if (!agent.ProjectAware) scope.RemoveAll(t => ProjectToolNames.Contains(t.Name));
        if (scope.Count > 0 && scope.All(t => t.Name != "read_tool_output")) { var r = _all.FirstOrDefault(t => t.Name == "read_tool_output"); if (r != null) scope.Add(r); }

        if (!agent.OnDemandTools)
            return new ToolPlan(new ToolSet(scope), new ToolCatalog(scope, scope.Select(t => t.Name)));

        // 按需模式：白名单内的工具分成直调集与按需目录
        var directNames = new HashSet<string>(OnDemandPolicy.CoreTools, StringComparer.Ordinal);
        directNames.UnionWith(OnDemandPolicy.AlwaysDirect);
        directNames.UnionWith(agent.DirectToolIds);
        var direct = scope.Where(t => directNames.Contains(t.Name)).ToList();
        var channel = new List<ITool> { new SearchToolsTool(), new LoadToolsTool(), new InvokeToolTool() };
        return new ToolPlan(new ToolSet(direct.Concat(channel)), new ToolCatalog(scope, direct.Select(t => t.Name)));
    }

    public ToolSet For(AgentDefinition agent) => Plan(agent).Tools;
}

/// <summary>
/// 交付物过滤器（1.0.10）：过程文件不上产物卡。
/// 检索快照（research/ 下的 search-*.md）与提纲/笔记类 md、运行日志等是**中间材料**——
/// 模型读得到（在工作区里），但不该作为「产物」挂到消息卡上让用户误以为是交付件。
/// 真交付件（html/pdf/docx/pptx/xlsx/图片等）不受影响；工作区文件页照常能看到全部文件。
/// </summary>
public static class Deliverables
{
    /// <summary>过程文件扩展名（小写）。</summary>
    public static readonly HashSet<string> ProcessExtensions = new(StringComparer.OrdinalIgnoreCase)
    { ".md", ".json", ".log", ".css", ".tmp", ".bak" };

    public static bool IsProcess(string rel)
    {
        if (string.IsNullOrWhiteSpace(rel)) return true;
        var segs = rel.Split('/', '\\');
        if (segs.Any(s => s.Equals("research", StringComparison.OrdinalIgnoreCase))) return true;   // 检索快照目录
        var ext = Path.GetExtension(rel);
        return ext.Length > 0 && ProcessExtensions.Contains(ext);
    }

    /// <summary>过滤出真交付件（保序去重）。</summary>
    public static List<string> Filter(IEnumerable<string>? artifacts) =>
        (artifacts ?? Array.Empty<string>()).Where(a => !IsProcess(a)).Distinct().ToList();
}

public sealed class ConversationService
{
    private readonly IUserStores _users;
    public ConversationService(IUserStores users) { _users = users; }
    public const string CConv = "conv", CMsg = "msg", CRun = "run";

    public IReadOnlyList<Conversation> List(string uid) => _users.Docs(uid).List<Conversation>(CConv, limit: 2000, descending: true).OrderByDescending(c => c.Pinned).ThenByDescending(c => c.LastActiveAt).ToList();
    public Conversation? Get(string uid, string id) => _users.Docs(uid).Get<Conversation>(CConv, id);
    public void Save(string uid, Conversation c) => _users.Docs(uid).Put(CConv, c.Id, c, c.ProjectId, null, c.LastActiveAt.UtcDateTime.ToString("yyyyMMddHHmmssfff"));
    public void Delete(string uid, string id)
    {
        var d = _users.Docs(uid);
        foreach (var m in d.List<ChatMessage>(CMsg, id)) d.Delete(CMsg, m.Id);
        foreach (var r in d.List<RunRecord>(CRun, id)) { d.Delete(CRun, r.Id); var dir = Path.Combine(_users.UserRoot(uid), "runs", r.Id); if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        // 对话没了，它的附件文件夹也该没（1.0.10）：新路径 files\attachments\<convId> 与旧路径 attachments\<convId> 都清
        foreach (var rel in new[] { Path.Combine("files", "attachments", id), Path.Combine("attachments", id) })
        {
            var dir = Path.Combine(_users.UserRoot(uid), rel);
            if (Directory.Exists(dir)) try { Directory.Delete(dir, true); } catch { /* 删除失败不阻塞对话删除，孤儿扫描会兜底 */ }
        }
        d.Delete(CConv, id);
    }
    public IReadOnlyList<ChatMessage> Messages(string uid, string convId) => _users.Docs(uid).List<ChatMessage>(CMsg, convId, limit: 20000);
    public void AddMessage(string uid, string convId, ChatMessage m) => _users.Docs(uid).Put(CMsg, m.Id, m, convId, null, m.Ts.UtcDateTime.ToString("yyyyMMddHHmmssfff") + m.Id[..6]);
    public RunRecord? Run(string uid, string runId) => _users.Docs(uid).Get<RunRecord>(CRun, runId);
    public void SaveRun(string uid, RunRecord r) => _users.Docs(uid).Put(CRun, r.Id, r, r.ConversationId, r.Status, r.StartedAt.UtcDateTime.ToString("yyyyMMddHHmmssfff"));
    public IReadOnlyList<RunRecord> Runs(string uid, string convId) => _users.Docs(uid).List<RunRecord>(CRun, convId, descending: true, limit: 200);
}

public sealed class StartRunArgs
{
    public required UserAccount User { get; init; }
    public required Conversation Conversation { get; init; }
    public required string Text { get; init; }
    public List<Attachment> Attachments { get; init; } = new();
    public string? IdempotencyKey { get; init; }
    public string? ResumeFromRunId { get; init; }
}

/// <summary>跨用户公平运行闸门：FIFO 排队，支持取消与热更新上限；替换 SemaphoreSlim，避免调整上限时丢失等待者。</summary>
public sealed class RunGate
{
    private sealed class Entry
    {
        public Guid RunId { get; }
        public TaskCompletionSource<object?> Tcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public LinkedListNode<Entry>? Node { get; set; }
        public Entry(Guid runId) => RunId = runId;
    }

    private sealed class Lease(RunGate gate) : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) gate.Release();
        }
    }

    private readonly object _g = new();
    private readonly LinkedList<Entry> _queue = new();
    private int _limit;
    private int _running;

    public RunGate(int limit) => _limit = Math.Max(1, limit);
    public int Limit { get { lock (_g) return _limit; } }
    public int RunningCount { get { lock (_g) return _running; } }
    public int QueuedCount { get { lock (_g) return _queue.Count; } }

    public int? NextPosition()
    {
        lock (_g) return _running < _limit ? null : _queue.Count + 1;
    }

    public int? Position(Guid runId)
    {
        lock (_g)
        {
            var node = _queue.First; var i = 1;
            while (node != null)
            {
                if (node.Value.RunId == runId) return i;
                node = node.Next; i++;
            }
            return null;
        }
    }

    public async Task<IDisposable> WaitAsync(Guid runId, CancellationToken ct)
    {
        Entry entry;
        lock (_g)
        {
            if (_running < _limit)
            {
                _running++;
                return new Lease(this);
            }
            entry = new Entry(runId);
            entry.Node = _queue.AddLast(entry);
        }
        using var reg = ct.Register(() => Cancel(entry, ct));
        await entry.Tcs.Task;
        return new Lease(this);
    }

    public void SetLimit(int limit)
    {
        lock (_g) _limit = Math.Max(1, limit);
        Pump();
    }

    private void Cancel(Entry entry, CancellationToken ct)
    {
        lock (_g)
        {
            if (entry.Node?.List == null) return;
            _queue.Remove(entry.Node);
            entry.Node = null;
            entry.Tcs.TrySetCanceled(ct);
        }
    }

    private void Release()
    {
        lock (_g) _running = Math.Max(0, _running - 1);
        Pump();
    }

    private void Pump()
    {
        var ready = new List<Entry>();
        lock (_g)
        {
            while (_running < _limit && _queue.First != null)
            {
                var node = _queue.First;
                _queue.RemoveFirst();
                node.Value.Node = null;
                _running++;
                ready.Add(node.Value);
            }
        }
        foreach (var entry in ready)
            if (!entry.Tcs.TrySetResult(null))
                lock (_g) _running = Math.Max(0, _running - 1);
    }
}

public sealed class RunManager
{
    private readonly SystemStore _sys; private readonly IUserStores _users; private readonly AgentCatalog _agents; private readonly ModelCatalog _models;
    private readonly IPromptResources _res; private readonly IModelGateway _gw; private readonly ConfirmationBroker _broker; private readonly ToolFactory _tools;
    private readonly ConversationService _convs; private readonly Func<string, ProjectService> _projects; private readonly ILogger<RunManager> _log;
    private readonly IDeliveryChecker? _checker;
    /// <summary>
    /// 宿主容器。**必须透传给 AgentRunner**：Projects 层的项目工具（研究域 / 会后跟进 / 投委会 Memo）
    /// 要经 <c>ToolContext.Services</c> 拿宿主实现（<c>IResearchSink</c> / <c>IFollowUpSink</c> / <c>IICSink</c>），
    /// 这里不透传的话那些工具永远取不到实现，只能如实报「未启用」——功能等于没上线。
    /// </summary>
    private readonly IServiceProvider? _services;
    private readonly TaskTreeBudget _budget;
    private readonly ConcurrentDictionary<Guid, RunHandle> _live = new();
    /// <summary>每用户一个闸门。带空闲清理，避免用户数增长后字典无限膨胀。</summary>
    private readonly ConcurrentDictionary<string, UserGate> _perUser = new();
    /// <summary>幂等键的进程内原子占位（同一键并发只创建一个运行）。</summary>
    private readonly IdempotencyRegistry<RunHandle> _idem = new();
    private readonly RunGate _global;
    private long _lastPruneTicks;
    public bool Draining { get; private set; }

    /// <summary>
    /// 项目授权入口（可见性判定的唯一来源）。宿主在启动时注入；聊天入口也会兜底补齐。
    /// 为空表示本进程还没拿到授权入口，此时只影响共享项目的判定（个人项目不受影响）。
    /// </summary>
    public ProjectAccess? Access
    {
        get => _access;
        set
        {
            _access = value;
            if (value == null || _revokeHooked) return;
            _revokeHooked = true;
            // 撤权联动：成员被撤销 → 取消他在该项目下的在途运行（含排队中的）。
            // 宿主自己注册的回调要一并保留，所以这里做链式调用而不是覆盖。
            var prev = value.OnMemberRevoked;
            value.OnMemberRevoked = (projectId, userId) => { prev?.Invoke(projectId, userId); CancelUserProjectRuns(userId, projectId); };
        }
    }
    private ProjectAccess? _access;
    private volatile bool _revokeHooked;

    /// <summary>用户闸门：闸门实例本身长期保留（避免在途运行被换掉），只清理空闲的槽位。</summary>
    private sealed class UserGate
    {
        public RunGate Gate { get; } = new(1);
        public long LastUsedTicks { get; set; } = DateTime.UtcNow.Ticks;
        /// <summary>正在等待闸门的运行数（含尚未进入等待队列的瞬间，避免这个槽位被当成空闲清掉）。</summary>
        public int Pending;
    }

    public RunManager(SystemStore sys, IUserStores users, AgentCatalog agents, ModelCatalog models, IPromptResources res, IModelGateway gw,
        ConfirmationBroker broker, ToolFactory tools, ConversationService convs, Func<string, ProjectService> projects, ILogger<RunManager> log,
        IDeliveryChecker? checker = null, TaskTreeBudget? budget = null, ProjectAccess? access = null, IServiceProvider? services = null)
    {
        _sys = sys; _users = users; _agents = agents; _models = models; _res = res; _gw = gw; _broker = broker; _tools = tools; _convs = convs; _projects = projects; _log = log;
        _checker = checker;
        _services = services;
        _budget = budget ?? new TaskTreeBudget(Path.Combine(Path.GetTempPath(), "yg-budget"));
        _global = new RunGate(sys.Settings().GlobalRuns);
        // 项目授权入口 + 撤权回调在这里接上：RunManager 是宿主启动后第一个被用到的单例，
        // 由它注册回调，宿主就不必再在别处重复装配（装配点唯一，少一处漏接）。
        Access = access;
    }

    /// <summary>
    /// 透传给 AgentRunner 的宿主容器（工具经 <c>ToolContext.Services</c> 取宿主实现）。
    /// 暴露出来是为了让回归测试能直接断言「容器确实接上了」——这是 0.8.0~0.9.2 期间长期缺失的一环。
    /// </summary>
    public IServiceProvider? ToolServices => _services;

    public RunHandle? Live(Guid id) => _live.GetValueOrDefault(id);
    public IReadOnlyCollection<RunHandle> LiveRuns => _live.Values.ToList();
    public int RunningCount => _live.Values.Count(h => h.Status == "running");
    public int QueuedCount => _global.QueuedCount;
    public int GlobalRunLimit => _global.Limit;
    public int? QueuePosition(Guid id) => _global.Position(id);
    public object QueueSnapshot() => new
    {
        runningRuns = RunningCount,
        queuedRuns = QueuedCount,
        globalLimit = GlobalRunLimit,
        perUserLimit = Math.Max(1, _sys.Settings().PerUserRuns),
        draining = Draining,
    };

    /// <summary>记忆引擎：核心记忆 + 用户画像（只注入已审核的新格式；读不到就不注入）。</summary>
    private string? BuildMemory(string uid)
    {
        try
        {
            var store = new MemoryStore(u => Path.Combine(_users.UserRoot(u), "memory"), u => _users.Text(u));
            var text = store.BuildPrompt(uid);
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch { return null; }
    }

    /// <summary>服务重启后：把遗留的 queued/running 运行标记为 interrupted（不自动重跑）。</summary>
    public int MarkInterrupted()
    {
        var n = 0;
        foreach (var r in _sys.Docs.List<RunRecord>(SystemStore.CRun, limit: 100000).Where(r => r.Status is "queued" or "running" or "waiting_confirm"))
        {
            r.Status = "interrupted"; r.EndedAt = DateTimeOffset.UtcNow; PutIndex(r);
            try { var ur = _convs.Run(r.UserId, r.Id); if (ur != null) { ur.Status = "interrupted"; ur.EndedAt = r.EndedAt; _convs.SaveRun(r.UserId, ur); } } catch { }
            n++;
        }
        return n;
    }

    private void PutIndex(RunRecord r) => _sys.Docs.Put(SystemStore.CRun, r.Id, r, r.UserId, r.Status, r.StartedAt.UtcDateTime.ToString("yyyyMMddHHmmssfff"));

    public RunHandle Start(StartRunArgs a)
    {
        if (Draining) throw new InvalidOperationException("服务正在升级维护，暂不受理新任务");
        // 入队前先判定项目访问权：共享项目成员被撤销后不能再起新运行。
        // 不在这里拦，就会白跑一次模型（消耗额度），还可能把结果写进他已经无权访问的项目。
        if (!CanUseProject(a.User.Id, a.Conversation.ProjectId))
            throw new NotFoundException("项目不存在或无权访问");
        var uid = a.User.Id;
        var idemKey = string.IsNullOrEmpty(a.IdempotencyKey) ? null : uid + "|" + a.IdempotencyKey;
        if (idemKey == null) return CreateRun(a, null);

        // 落盘的幂等记录：服务重启后同一个键仍然命中同一次运行
        var prev = _sys.Docs.Get<IdemRecord>(SystemStore.CIdem, idemKey);
        if (prev != null)
        {
            if (prev.Text != a.Text || prev.ConversationId != a.Conversation.Id) throw new ConflictException("相同的幂等键对应了不同的请求内容");
            if (Guid.TryParse(prev.RunId, out var g) && _live.TryGetValue(g, out var h)) return h;
            return new RunHandle { Id = Guid.Parse(prev.RunId), UserId = uid, ConversationId = prev.ConversationId, RunDir = Path.Combine(_users.UserRoot(uid), "runs", prev.RunId), Status = "existing" };
        }
        // 进程内原子占位：同一幂等键的并发请求只会创建一次运行（避免重复计费与重复副作用）
        return _idem.GetOrCreate(idemKey, Signature(a.Conversation.Id, a.Text), () => CreateRun(a, idemKey));
    }

    /// <summary>
    /// 发起人对该项目的访问权是否仍然有效。
    /// 个人项目的访问权不会失效（项目就在本人库里、只有本人可见），所以维持原行为；
    /// 共享项目要看成员资格：被撤销后立即不可见，不能再起新运行。
    /// </summary>
    private bool CanUseProject(string userId, string? projectId)
    {
        if (string.IsNullOrEmpty(projectId)) return true;
        var access = Access;
        if (access == null)
        {
            // 授权入口还没装配上（宿主未注入）：只记日志，不在这里改动个人项目的老行为
            _log.LogWarning("项目授权入口未装配，跳过项目访问权校验（项目 {Project}）", projectId);
            return true;
        }
        if (!access.IsShared(projectId)) return true;
        return access.Resolve(userId, projectId) != null;
    }

    /// <summary>
    /// 取该用户当前可见的项目服务句柄：共享项目 → 共享库，个人项目 → 本人库（老行为不变）。
    /// </summary>
    private ProjectService? ProjectServiceFor(string userId, string projectId)
    {
        var access = Access;
        if (access == null) return _projects(userId);
        return access.Resolve(userId, projectId);
    }

    /// <summary>真正创建一个运行（幂等占位已在外层完成）。</summary>
    private RunHandle CreateRun(StartRunArgs a, string? idemKey)
    {
        var uid = a.User.Id;
        var agent = _agents.Get(a.Conversation.AgentId) ?? throw new NotFoundException("Agent 不存在");
        var runId = Guid.NewGuid();
        var handle = new RunHandle { Id = runId, UserId = uid, ConversationId = a.Conversation.Id, RunDir = Path.Combine(_users.UserRoot(uid), "runs", runId.ToString()) };
        _live[runId] = handle;
        var userMsg = new ChatMessage(Role.User, a.Text) { Attachments = a.Attachments.Count > 0 ? a.Attachments : null };
        var rec = new RunRecord { Id = runId.ToString(), UserId = uid, ConversationId = a.Conversation.Id, AgentId = agent.Id, AgentVersion = agent.Version, UserMessageId = userMsg.Id, ResumedFrom = a.ResumeFromRunId };
        _convs.SaveRun(uid, rec); PutIndex(rec);
        if (idemKey != null)
            _sys.Docs.Put(SystemStore.CIdem, idemKey, new IdemRecord { RunId = runId.ToString(), Text = a.Text, ConversationId = a.Conversation.Id }, null, null, DateTimeOffset.UtcNow.ToString("O"));
        handle.Emit(new("run.accepted", new { runId, agentId = agent.Id, agentVersion = agent.Version, conversationId = a.Conversation.Id }));
        _ = Task.Run(() => ExecuteAsync(handle, a, agent, userMsg, rec));
        return handle;
    }

    private async Task ExecuteAsync(RunHandle h, StartRunArgs a, AgentDefinition agent, ChatMessage userMsg, RunRecord rec)
    {
        var uid = a.User.Id; var ct = h.Cts.Token; var settings = _sys.Settings();
        IDisposable? userLease = null; IDisposable? globalLease = null;
        try
        {
            var globalLimit = Math.Max(1, settings.GlobalRuns);
            var perUserLimit = Math.Max(1, settings.PerUserRuns);
            // 全局闸门只改上限、不换实例：换实例会让已经排队等待的运行永远等不到释放（finally 释放的是新实例）
            _global.SetLimit(globalLimit);
            var slot = _perUser.GetOrAdd(uid, _ => new UserGate());
            slot.Gate.SetLimit(perUserLimit);
            slot.LastUsedTicks = DateTime.UtcNow.Ticks;
            var userGate = slot.Gate;
            PruneIdle();
            var queuePosition = _global.NextPosition();
            h.Emit(new("run.state", new { state = "queued", queuePosition, runningRuns = _global.RunningCount, queuedRuns = queuePosition != null ? _global.QueuedCount + 1 : _global.QueuedCount, globalLimit, perUserLimit }));
            // 等待期间也算占用：否则这个槽位可能在「已取到闸门、还没进等待队列」的瞬间被当成空闲清掉
            Interlocked.Increment(ref slot.Pending);
            try { userLease = await userGate.WaitAsync(h.Id, ct); }
            finally { Interlocked.Decrement(ref slot.Pending); }
            globalLease = await _global.WaitAsync(h.Id, ct);
            h.Status = rec.Status = "running"; PutIndex(rec); h.Emit(new("run.state", new { state = "running" }));

            var model = ResolveModel(agent, a.Conversation);
            if (model == null) { Finish(h, rec, a, userMsg, new RunOutcome { Status = RunStatus.Failed, ErrorClass = "no_model", ErrorMessage = "该 Agent 没有可用的模型，请联系管理员" }, agent); return; }
            rec.ModelId = model.Id;

            var ws = Path.Combine(_users.UserRoot(uid), "files"); Directory.CreateDirectory(ws);
            // 任务树共享预算：本根运行的额度上限（子 Agent 共用），收尾保留 10%
            // 上限设不上就必须中止：设不上时后续预留按「不限流」处理，整个任务树的预算形同虚设
            try { await SetBudgetCapAsync(h.Id.ToString(), settings.BackgroundTokenBudget); }
            catch (Exception ex)
            {
                _log.LogError(ex, "设置预算上限失败，运行 {Run} 已中止", h.Id);
                Finish(h, rec, a, userMsg, new RunOutcome { Status = RunStatus.Failed, ErrorClass = "budget_cap_failed", ErrorMessage = "预算上限设置失败，已中止本次运行（未设置上限会导致任务树预算失控）" }, agent);
                return;
            }
            var history = _convs.Messages(uid, a.Conversation.Id).ToList();
            List<ChatMessage> resumed = new();
            if (a.ResumeFromRunId != null) resumed = LoadResume(uid, a.ResumeFromRunId, history);
            var opts = new RunOptions
            {
                MaxIterations = settings.MaxIterations, ContextInputLimit = settings.ContextInputLimit, Interactive = true, IdleTimeoutSec = settings.IdleTimeoutSec,
                LoopThreshold = settings.LoopThreshold, ConvergenceEnforced = settings.ConvergenceEnforced, BreakerEnabled = settings.BreakerEnabled, ResearchBudget = settings.ResearchBudget,
                MaxDelegationDepth = settings.MaxDelegationDepth, MaxParallelSubTasks = settings.MaxParallelSubTasks, SubAgentTimeoutMinutes = settings.SubAgentTimeoutMinutes,
                FallbackModelId = settings.FallbackModelId, TokenBudget = settings.BackgroundTokenBudget,
            };
            AgentRunner runner = null!;
            var subRunner = new SubAgentRunner(() => runner, _models, sa => _tools.Plan(sa));
            runner = new AgentRunner(_gw, _models, _res, _broker, services: _services, deliveryChecker: _checker);
            string? snapshot = null;
            if (agent.ProjectAware && !string.IsNullOrEmpty(a.Conversation.ProjectId))
            {
                // 快照要取「用户当前可见的那份项目」：共享项目在共享库里，个人项目在本人库里（老行为不变）
                var ps = ProjectServiceFor(uid, a.Conversation.ProjectId!);
                if (ps != null)
                {
                    try { snapshot = ps.Snapshot(a.Conversation.ProjectId!, a.Text); }
                    catch (NotFoundException) { }
                }
            }
            var relevant = agent.IsMain ? _agents.Delegatable().Take(8).ToList() : new List<AgentDefinition>();
            var plan = _tools.Plan(agent);
            var outcome = await runner.RunAsync(new RunRequest
            {
                Agent = agent, Model = model, History = history.Where(m => m.Id != userMsg.Id).ToList(), UserMessage = userMsg, Resumed = resumed,
                CustomPrompt = a.Conversation.CustomPrompt, ProjectSnapshot = snapshot, ProjectId = a.Conversation.ProjectId, UserAbout = a.User.About,
                UserId = uid, ConversationId = Guid.TryParse(a.Conversation.Id, out var cg) ? cg : null, RunId = h.Id, WorkspaceRoot = ws, RunDir = h.RunDir,
                Options = opts, Tools = plan.Tools, Catalog = plan.Catalog, RelevantSubAgents = relevant, SubAgents = subRunner,
                Memory = BuildMemory(uid),
                Budget = _budget, BudgetScopeId = h.Id.ToString(),
            }, e => { if (e.Type == "reasoning.delta" && !settings.ShowReasoning) return; h.Emit(e); }, ct);
            Finish(h, rec, a, userMsg, outcome, agent);
        }
        catch (OperationCanceledException) { Finish(h, rec, a, userMsg, new RunOutcome { Status = RunStatus.Cancelled }, agent); }
        catch (Exception ex)
        {
            _log.LogError(ex, "run {Run} failed", h.Id);
            Finish(h, rec, a, userMsg, new RunOutcome { Status = RunStatus.Failed, ErrorClass = "internal", ErrorMessage = ex.Message }, agent);
        }
        finally { globalLease?.Dispose(); userLease?.Dispose(); }
    }

    /// <summary>设置任务树预算上限。账本被占用（fail-closed 的瞬时锁等待）时重试一次；仍失败就抛出去中止运行。</summary>
    private async Task SetBudgetCapAsync(string scopeId, long cap)
    {
        try { _budget.SetCap(scopeId, cap); }
        catch (InvalidOperationException)
        {
            await Task.Delay(200);
            _budget.SetCap(scopeId, cap);
        }
    }

    /// <summary>幂等请求签名：会话 ID 与正文拼在一起（用长度前缀避免拼接歧义）。</summary>
    private static string Signature(string conversationId, string text) => conversationId.Length + ":" + conversationId + ":" + text;

    private ModelConfig? ResolveModel(AgentDefinition agent, Conversation conv)
    {
        Guid? pick = null;
        if (agent.BindingMode == ModelBindingMode.UserSelectable && conv.ModelId is Guid c && agent.ModelIds.Contains(c)) pick = c;
        pick ??= agent.DefaultModelId ?? agent.ModelIds.FirstOrDefault();
        var m = pick is Guid g && g != Guid.Empty ? _models.Get(g) : _models.Default();
        return m is { Enabled: true } ? m : null;
    }

    private List<ChatMessage> LoadResume(string uid, string prevRunId, List<ChatMessage> history)
    {
        var prev = _convs.Run(uid, prevRunId); if (prev == null) return new();
        var dir = Path.Combine(_users.UserRoot(uid), "runs", prevRunId);
        var msgs = RunJournal.Rebuild(dir);
        if (msgs == null) { var cp = RunJournal.LatestCheckpoint(dir); if (cp != null) msgs = RunJournal.LoadCheckpoint(dir, cp); }
        if (msgs == null) return new();
        var idx = msgs.FindLastIndex(m => m.Id == prev.UserMessageId);
        return idx < 0 ? new() : msgs.Skip(idx + 1).ToList();
    }

    private void Finish(RunHandle h, RunRecord rec, StartRunArgs a, ChatMessage userMsg, RunOutcome o, AgentDefinition agent)
    {
        var uid = a.User.Id;
        try
        {
            if (_convs.Messages(uid, a.Conversation.Id).All(m => m.Id != userMsg.Id)) _convs.AddMessage(uid, a.Conversation.Id, userMsg);
            foreach (var m in o.Produced)
            {
                var stored = m.Role == Role.Tool && m.Content.Length > 2000 ? m with { Content = m.Content[..2000] + "\n…（已截断，全文见运行目录）" } : m;
                _convs.AddMessage(uid, a.Conversation.Id, stored);
            }
            var conv = _convs.Get(uid, a.Conversation.Id) ?? a.Conversation;
            conv.LastActiveAt = DateTimeOffset.UtcNow; conv.AgentVersion = agent.Version;
            if (!conv.ManualTitle && string.IsNullOrEmpty(conv.Title)) conv.Title = PromptAssembler.Trim(userMsg.Content.Replace('\n', ' ').Trim(), 30);
            _convs.Save(uid, conv);
        }
        catch (Exception ex) { _log.LogError(ex, "persist run {Run} failed", h.Id); }
        rec.Status = o.Status switch { RunStatus.Succeeded => "succeeded", RunStatus.Partial => "partial", RunStatus.Cancelled => "cancelled", RunStatus.Interrupted => "interrupted", _ => "failed" };
        rec.EndedAt = DateTimeOffset.UtcNow; rec.ErrorClass = o.ErrorClass; rec.ErrorMessage = o.ErrorMessage; rec.Checkpoint = o.Checkpoint; rec.Artifacts = Deliverables.Filter(o.Artifacts);
        rec.InputTokens = o.Usage?.Input ?? 0; rec.OutputTokens = o.Usage?.Output ?? 0; rec.CachedTokens = o.Usage?.Cached; rec.Metrics = o.Metrics;
        // 验收状态透出到界面：跑完了 ≠ 交付被验收通过，用户要能一眼看到差在哪
        rec.AcceptanceStatus = string.IsNullOrEmpty(o.AcceptanceStatus) ? "not_requested" : o.AcceptanceStatus;
        rec.CompletionLevel = string.IsNullOrEmpty(o.CompletionLevel) ? "undetermined" : o.CompletionLevel;
        rec.AcceptanceIssues = (o.Acceptance?.Checks ?? new List<AcceptanceCheck>())
            .Where(c => !c.Passed).Select(c => c.Detail.Length > 0 ? c.Detail : c.Name).Take(5).ToList();
        _convs.SaveRun(uid, rec); PutIndex(rec);
        RecordUsage(uid, agent, rec);
        AutoCompanyCards(h, a, o);
        h.Status = rec.Status;
        h.Emit(new("run.finished", new { status = rec.Status, errorClass = o.ErrorClass, error = o.ErrorMessage, checkpoint = o.Checkpoint, artifacts = Deliverables.Filter(o.Artifacts), input = rec.InputTokens, output = rec.OutputTokens, acceptanceStatus = rec.AcceptanceStatus, completionLevel = rec.CompletionLevel, acceptanceIssues = rec.AcceptanceIssues }));
        h.Complete();
        SubAgentRunner.ReleaseTree(h.Id);
        _live.TryRemove(h.Id, out _);
    }

    /// <summary>
    /// 收尾兜底：Agent 搜了公司却**忘了**交要素卡时，系统自动给它开一张待确认卡（0.15.0）。
    ///
    /// 为什么要兜底：预置 Agent 的 soul 里已经写了「产出里若含项目要素就调 submit_project_facts」，
    /// 但那是**模型的自觉**——模型漏调时，产出里的公司信息就白白躺在文本里，还要人手工誊进台账。
    /// 这里从本轮的 web_search 检索词里嗅出公司（口径见 ProjectFactsService.SniffCompanyCandidates），
    /// 建一张**待确认**卡：要素不是结论，签发权仍在人手里。
    ///
    /// 失败不阻断运行：自动建卡是附加价值，不该因为它把一次成功的运行搞成失败。
    /// </summary>
    private void AutoCompanyCards(RunHandle h, StartRunArgs a, RunOutcome o)
    {
        if (o.Status != RunStatus.Succeeded) return;
        try
        {
            var facts = _services?.GetService(typeof(ProjectFactsService)) as ProjectFactsService;
            if (facts == null) return;

            var calls = o.Produced.Where(m => m.ToolCalls != null).SelectMany(m => m.ToolCalls!).ToList();
            if (calls.Count == 0) return;
            // 模型本轮已经自己交过要素卡 → 不再自动建（不制造重复卡）
            var already = calls.Any(t => t.Name == "submit_project_facts" || (t.Name == "invoke_tool" && t.Arguments.Contains("submit_project_facts", StringComparison.Ordinal)));
            if (already) return;

            var queries = calls.Where(t => t.Name == "web_search")
                .Select(t => ToolQuery(t.Arguments))
                .Where(q => !string.IsNullOrWhiteSpace(q))
                .Distinct(StringComparer.OrdinalIgnoreCase);
            if (!queries.Any()) return;

            var artifact = o.Artifacts.FirstOrDefault() ?? "";
            foreach (var (company, quote) in facts.SniffCompanyCandidates(o.FinalText, queries, already))
            {
                var r = facts.AutoCard(a.User.Id, company, artifact, quote, "auto:" + a.User.Login,
                    ProjectFacts.SourceAuto, h.Id.ToString(), a.Conversation.Id.ToString());
                if (r.Card != null)
                    h.Emit(new("company.card.created", new { company = company, cardId = r.Card.Id, source = ProjectFacts.SourceAuto }));
            }
        }
        catch (Exception ex) { _log.LogWarning(ex, "auto company card failed for run {Run}", h.Id); }
    }

    /// <summary>从工具调用参数里取 query（web_search 用）。</summary>
    private static string ToolQuery(string arguments)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(arguments)) return "";
            if (System.Text.Json.Nodes.JsonNode.Parse(arguments) is not System.Text.Json.Nodes.JsonObject o) return "";
            return ToolArgs.Str(o, "query") ?? "";
        }
        catch { return ""; }
    }

    private void RecordUsage(string uid, AgentDefinition agent, RunRecord r)
    {
        if (r.InputTokens + r.OutputTokens == 0) return;
        var id = $"{DateTime.UtcNow:yyyyMMdd}|{uid}|{agent.Id}|{r.ModelId}";
        var u = _sys.Docs.Get<UsageRecord>(SystemStore.CUsage, id) ?? new UsageRecord { Date = DateTime.UtcNow.ToString("yyyy-MM-dd"), UserId = uid, AgentId = agent.Id, ModelId = r.ModelId };
        u.Input += r.InputTokens; u.Output += r.OutputTokens; u.Cached += r.CachedTokens ?? 0; u.Runs++;
        _sys.Docs.Put(SystemStore.CUsage, id, u, uid, u.Date, u.Date);
    }

    public bool Cancel(string uid, Guid runId, bool admin = false)
    {
        if (!_live.TryGetValue(runId, out var h) || (!admin && h.UserId != uid)) return false;
        h.Cts.Cancel(); return true;
    }

    public int CancelUser(string uid) { var n = 0; foreach (var h in _live.Values.Where(h => h.UserId == uid)) { h.Cts.Cancel(); n++; } return n; }

    /// <summary>
    /// 成员被撤销 → 取消该成员在该项目下的在途运行（**排队中的也要一起停**）。
    /// 排队中的任务一旦拿到闸门就会开跑并往项目里写东西，所以撤权必须连排队位一起清掉；
    /// 取消走既有的 Cancel 实现，终态与用户主动停止一致（cancelled）。
    /// </summary>
    private void CancelUserProjectRuns(string userId, string projectId)
    {
        var n = 0;
        foreach (var h in _live.Values.Where(h => h.UserId == userId))
        {
            // 运行记录按发起人存，项目要回会话上查：会话才是「这次运行属于哪个项目」的出处
            var conv = _convs.Get(userId, h.ConversationId);
            if (conv?.ProjectId != projectId) continue;
            if (Cancel(userId, h.Id, admin: true)) n++;
        }
        if (n > 0) _log.LogWarning("项目 {Project} 撤销了成员 {User} 的访问权，已取消 {Count} 个在途运行", projectId, userId, n);
    }

    /// <summary>排空：停止受理新运行，等待在途运行结束，超时则取消并以检查点保留进度。</summary>
    public async Task<int> DrainAsync(TimeSpan wait)
    {
        Draining = true;
        var until = DateTime.UtcNow + wait;
        while (_live.Count > 0 && DateTime.UtcNow < until) await Task.Delay(500);
        var left = _live.Count;
        foreach (var h in _live.Values) h.Cts.Cancel();
        var grace = DateTime.UtcNow.AddSeconds(10);
        while (_live.Count > 0 && DateTime.UtcNow < grace) await Task.Delay(200);
        return left;
    }

    public void ResumeAccepting() => Draining = false;

    /// <summary>
    /// 定期清理：长时间空闲的用户闸门槽位与幂等占位。
    /// 闸门实例本身保留（换实例会丢在途运行），只移除「没有在途运行、也没排队、且很久没用」的槽位，
    /// 否则用户数增长后字典会无限膨胀。
    /// </summary>
    private void PruneIdle()
    {
        var now = DateTime.UtcNow.Ticks;
        if (now - Interlocked.Read(ref _lastPruneTicks) < TimeSpan.FromMinutes(5).Ticks) return;
        Interlocked.Exchange(ref _lastPruneTicks, now);
        foreach (var kv in _perUser)
        {
            var s = kv.Value;
            if (s.Pending > 0 || s.Gate.RunningCount > 0 || s.Gate.QueuedCount > 0) continue; // 还有在途/排队的运行，不能删
            if (now - s.LastUsedTicks < TimeSpan.FromMinutes(30).Ticks) continue;
            // 只删「当前值仍是这个槽位」的，避免把刚被换新的槽位误删
            ((ICollection<KeyValuePair<string, UserGate>>)_perUser).Remove(new KeyValuePair<string, UserGate>(kv.Key, s));
        }
        _idem.Prune(TimeSpan.FromHours(2));
    }
}

public sealed class IdemRecord { public string RunId { get; set; } = ""; public string Text { get; set; } = ""; public string ConversationId { get; set; } = ""; }
public sealed class UsageRecord { public string Date { get; set; } = ""; public string UserId { get; set; } = ""; public Guid AgentId { get; set; } public Guid? ModelId { get; set; } public long Input { get; set; } public long Output { get; set; } public long Cached { get; set; } public int Runs { get; set; } }
