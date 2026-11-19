using System.Text.Json;
using System.Text.Json.Nodes;

namespace YGServer.Kernel;

/// <summary>预算账本（每个作用域一份，持久化）。</summary>
public sealed class BudgetLedger
{
    /// <summary>作用域 ID（任务树根运行；不用会话 ID 当通用预算身份）。</summary>
    public string ScopeId { get; set; } = "";
    /// <summary>用户上限（token）。</summary>
    public long Cap { get; set; }
    /// <summary>收尾保留额（默认上限的 10%）：留给收尾轮，不许被自主子任务花掉。</summary>
    public long WrapReserve { get; set; }
    /// <summary>已结算消耗。</summary>
    public long Settled { get; set; }
    /// <summary>在途预留（已发出请求、还没回 usage）。</summary>
    public long Reserved { get; set; }
    /// <summary>未知消耗（请求发出但没拿到 usage，按估算记账，不能当零）。</summary>
    public long Unknown { get; set; }
    /// <summary>事件序号（单调递增，用于对账）。</summary>
    public long Sequence { get; set; }
    /// <summary>已提醒过 80% 阈值。</summary>
    public bool Reminded { get; set; }
    /// <summary>
    /// 在途预留明细：预留 ID → 当时计入 Reserved 的金额。
    /// 结算时必须能核对上自己的预留 ID，否则就会扣掉同一 scope **另一笔**预留的额度。
    /// </summary>
    public Dictionary<string, long> Reservations { get; set; } = new();
    /// <summary>崩溃后遗留的在途预留（待核对，不直接释放）。</summary>
    public List<StaleReservation> Pending { get; set; } = new();
}

/// <summary>
/// 预算账本损坏（fail-closed）。
/// 账本解析失败必须让调用方中止运行——回落成「空账本」等于把预算上限静默取消。
/// </summary>
public sealed class BudgetLedgerException : Exception
{
    /// <summary>出问题的账本路径。</summary>
    public string LedgerPath { get; }
    public BudgetLedgerException(string message, string ledgerPath, Exception? inner = null) : base(message, inner)
    { LedgerPath = ledgerPath; }
}

public sealed class StaleReservation
{
    public string Id { get; set; } = "";
    public long Estimate { get; set; }
    public long At { get; set; }
    public string Note { get; set; } = "";
}

/// <summary>预算快照（对外只读视图）。</summary>
public sealed record BudgetSnapshot(
    string ScopeId, long Cap, long WrapReserve, long Settled, long Reserved, long Unknown, long Sequence,
    long Committed, double Ratio, bool ShouldRemind, bool BlockSubtasks)
{
    /// <summary>主运行可用额度（上限 - 已占用）。收尾轮可以用满整个上限。</summary>
    public long Available => Math.Max(0, Cap - Committed);
    /// <summary>子任务可用额度：收尾保留额不给子任务花。</summary>
    public long AvailableForSubtask => Math.Max(0, Cap - Committed - WrapReserve);
}

/// <summary>
/// 任务树共享预算（源自 TaskTreeBudget）。
///
/// 三条纪律：
/// ① **原子预留**：请求发出前先按「估算输入 + 最大输出」预留，占不到就不发（fail-closed）。
/// ② **未知不是零**：usage 缺失时按估算记账并标 unknown——否则一次断线就能把预算花穿。
/// ③ **崩溃不释放**：进程挂掉后遗留的在途预留转成「待核对」，由下次启动人工/自动对账，不直接还回。
/// </summary>
public sealed class TaskTreeBudget
{
    private readonly string _root;
    private readonly object _gate = new();
    private static readonly JsonSerializerOptions Opts = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// 预算告警钩子（可选，默认 no-op）。
    /// 内核层不依赖日志框架：这里只暴露一个出口，由宿主注入 ILogger 适配。
    /// </summary>
    public static Action<string>? Log { get; set; }

    private static void Warn(string message) => Log?.Invoke(message);

    public TaskTreeBudget(string rootDir)
    {
        _root = rootDir;
        Directory.CreateDirectory(_root);
    }

    private string DirFor(string scopeId) => Path.Combine(_root, Safe(scopeId));
    private string LedgerPath(string scopeId) => Path.Combine(DirFor(scopeId), "ledger.json");
    private string LockPath(string scopeId) => Path.Combine(DirFor(scopeId), "ledger.lock");

    private static string Safe(string scope)
    {
        var s = string.IsNullOrWhiteSpace(scope) ? "default" : scope;
        foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        return s.Length > 80 ? s[..80] : s;
    }

    /// <summary>
    /// 读账本（不存在则新建）。
    ///
    /// 账本存在但解析失败 → 抛 <see cref="BudgetLedgerException"/>（**fail-closed**）：
    /// 原来这里 catch 掉所有异常并回落成 Cap=0 的空账本，而 Cap=0 的分支是「不限流」——
    /// 预算上限就这样**静默消失**了。现在必须由调用方中止运行并给出可读错误。
    /// </summary>
    public BudgetLedger Load(string scopeId)
    {
        var p = LedgerPath(scopeId);
        if (!File.Exists(p)) return new BudgetLedger { ScopeId = scopeId };
        try
        {
            var node = JsonNode.Parse(File.ReadAllText(p)) as JsonObject;
            if (node == null) throw new BudgetLedgerException($"预算账本解析失败（不是合法 JSON 对象）：{p}", p);
            return FromJson(node, scopeId);
        }
        catch (BudgetLedgerException) { throw; }
        catch (Exception e)
        {
            throw new BudgetLedgerException($"预算账本读取失败（fail-closed，预算上限不得静默消失）：{p}", p, e);
        }
    }

    private static BudgetLedger FromJson(JsonObject o, string scopeId) => new()
    {
        ScopeId = o["scopeId"]?.GetValue<string>() ?? scopeId,
        Cap = o["cap"]?.GetValue<long>() ?? 0,
        WrapReserve = o["wrapReserve"]?.GetValue<long>() ?? 0,
        Settled = o["settled"]?.GetValue<long>() ?? 0,
        Reserved = o["reserved"]?.GetValue<long>() ?? 0,
        Unknown = o["unknown"]?.GetValue<long>() ?? 0,
        Sequence = o["sequence"]?.GetValue<long>() ?? 0,
        Reminded = o["reminded"]?.GetValue<bool>() ?? false,
        Reservations = (o["reservations"] as JsonObject)?.ToDictionary(
            kv => kv.Key, kv => kv.Value is JsonValue v && v.TryGetValue<long>(out var n) ? n : 0L) ?? new(),
        Pending = (o["pending"] as JsonArray)?.Select(x =>
        {
            var j = x as JsonObject; if (j == null) return null;
            return new StaleReservation
            {
                Id = j["id"]?.GetValue<string>() ?? "",
                Estimate = j["estimate"]?.GetValue<long>() ?? 0,
                At = j["at"]?.GetValue<long>() ?? 0,
                Note = j["note"]?.GetValue<string>() ?? "",
            };
        }).Where(x => x != null).Select(x => x!).ToList() ?? new(),
    };

    private static JsonObject ToJson(BudgetLedger l) => new()
    {
        ["scopeId"] = l.ScopeId,
        ["cap"] = l.Cap,
        ["wrapReserve"] = l.WrapReserve,
        ["settled"] = l.Settled,
        ["reserved"] = l.Reserved,
        ["unknown"] = l.Unknown,
        ["sequence"] = l.Sequence,
        ["reminded"] = l.Reminded,
        ["reservations"] = new JsonObject(l.Reservations.Select(kv => new KeyValuePair<string, JsonNode?>(kv.Key, kv.Value))),
        ["pending"] = new JsonArray(l.Pending.Select(p => (JsonNode)new JsonObject
        {
            ["id"] = p.Id, ["estimate"] = p.Estimate, ["at"] = p.At, ["note"] = p.Note,
        }).ToArray()),
    };

    /// <summary>落盘（原子写：先写 tmp 再替换）。</summary>
    private void Save(string scopeId, BudgetLedger l)
    {
        var dir = DirFor(scopeId);
        Directory.CreateDirectory(dir);
        var p = LedgerPath(scopeId);
        var tmp = p + ".tmp";
        File.WriteAllText(tmp, ToJson(l).ToJsonString(Opts), new System.Text.UTF8Encoding(false));
        File.Move(tmp, p, true);
    }

    /// <summary>加文件锁（独占）。取不到锁就返回 null —— 调用方按 fail-closed 处理。</summary>
    private FileStream? TryLock(string scopeId, TimeSpan timeout)
    {
        Directory.CreateDirectory(DirFor(scopeId));
        var lp = LockPath(scopeId);
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            try
            {
                return new FileStream(lp, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                if (DateTime.UtcNow > deadline) return null;
                Thread.Sleep(25);
            }
        }
    }

    /// <summary>设置/调整上限（同时算收尾保留额）。</summary>
    public BudgetSnapshot SetCap(string scopeId, long cap)
    {
        lock (_gate)
        {
            using var lk = TryLock(scopeId, TimeSpan.FromSeconds(5));
            if (lk == null) throw new InvalidOperationException("预算账本被占用（fail-closed）");
            var l = Load(scopeId);
            l.Cap = cap;
            l.WrapReserve = (long)Math.Floor(cap * 0.10);
            l.ScopeId = scopeId;
            Save(scopeId, l);
            return SnapshotOf(l);
        }
    }

    /// <summary>
    /// 原子预留：占不到额度就拒绝（fail-closed）。
    /// </summary>
    /// <param name="subtask">子任务预留不能动收尾保留额。</param>
    public (bool Ok, string ReservationId, BudgetSnapshot Snapshot, string Reason) Reserve(string scopeId, long estimate, bool subtask = false)
    {
        lock (_gate)
        {
            using var lk = TryLock(scopeId, TimeSpan.FromSeconds(5));
            if (lk == null) return (false, "", Snapshot(scopeId), "预算账本被其他运行占用，本次不发起请求（fail-closed）");
            var l = Load(scopeId);
            if (l.Cap <= 0)
            {
                // 未设上限 = 不限流，但**照样要留预留记录**：
                // 原来这里直接返回空预留 ID，调用方却把 estimate 当作已预留去结算，
                // 结果扣掉的是同一 scope **另一笔**预留的额度。
                l.Cap = 0;
                var free = "r" + (++l.Sequence).ToString();
                l.Reservations[free] = estimate;
                l.Reserved += estimate;
                Save(scopeId, l);
                return (true, free, SnapshotOf(l), "未设上限，不限流");
            }
            var snap = SnapshotOf(l);
            var usable = subtask ? snap.AvailableForSubtask : snap.Available;
            if (usable < estimate)
                return (false, "", snap, subtask
                    ? $"子任务预算不足：可用 {usable} token（上限 {snap.Cap}，收尾保留 {snap.WrapReserve}），本次需要 {estimate} token"
                    : $"预算不足：可用 {usable} token，本次需要 {estimate} token");
            var id = "r" + (++l.Sequence).ToString();
            l.Reservations[id] = estimate;
            l.Reserved += estimate;
            Save(scopeId, l);
            return (true, id, SnapshotOf(l), "");
        }
    }

    /// <summary>
    /// 结算：拿到 usage 就按实际记账；没有 usage 就按估算记入「未知消耗」（不能当零）。
    ///
    /// 记账**二选一**：usage 已知 → Settled += actual；未知 → Unknown += estimate。
    /// 原来两笔都记，而 Committed = Settled + Reserved + Unknown —— 同一笔消耗被算成 2 倍，
    /// 预算提前 fail-closed。
    ///
    /// Reserved 只在**能核对上自己的预留 ID** 时才扣；核对不上就不动 Reserved
    /// （否则扣掉的是同一 scope 另一笔预留的额度），只记告警并按未知消耗记账。
    /// </summary>
    public BudgetSnapshot Settle(string scopeId, string reservationId, long estimate, long? actual)
    {
        lock (_gate)
        {
            using var lk = TryLock(scopeId, TimeSpan.FromSeconds(5));
            if (lk == null) return Snapshot(scopeId);
            var l = Load(scopeId);
            if (!string.IsNullOrEmpty(reservationId) && l.Reservations.TryGetValue(reservationId, out var held))
            {
                l.Reservations.Remove(reservationId);
                l.Reserved = Math.Max(0, l.Reserved - Math.Min(held, l.Reserved));
            }
            else
            {
                Warn($"预算结算核对不上预留 ID（作用域 {scopeId}，ID「{(string.IsNullOrEmpty(reservationId) ? "(空)" : reservationId)}」）：未释放任何预留，已按未知消耗记账");
            }
            if (actual.HasValue) l.Settled += actual.Value;
            else l.Unknown += estimate;
            Save(scopeId, l);
            return SnapshotOf(l);
        }
    }

    /// <summary>
    /// 崩溃恢复：把遗留的在途预留转成「待核对」，不直接释放。
    /// </summary>
    public BudgetSnapshot Recover(string scopeId)
    {
        lock (_gate)
        {
            using var lk = TryLock(scopeId, TimeSpan.FromSeconds(5));
            if (lk == null) return Snapshot(scopeId);
            var l = Load(scopeId);
            if (l.Pending.Count == 0 && l.Reserved == 0) return SnapshotOf(l);
            var pending = l.Reserved;
            l.Reserved = 0;
            l.Reservations.Clear();   // 在途预留已转「待核对」，不再有可结算的预留 ID
            // 未知消耗：请求可能已经花钱了，按估算记着，等人工/自动对账
            l.Unknown += pending;
            l.Pending.Add(new StaleReservation { Id = "crash-" + (++l.Sequence).ToString(), Estimate = pending, At = DateTimeOffset.Now.ToUnixTimeSeconds(), Note = "进程退出时未结算，需人工核对" });
            Save(scopeId, l);
            return SnapshotOf(l);
        }
    }

    /// <summary>人工对账：确认一笔待核对预留的真实消耗。</summary>
    public BudgetSnapshot Reconcile(string scopeId, string pendingId, long actual)
    {
        lock (_gate)
        {
            using var lk = TryLock(scopeId, TimeSpan.FromSeconds(5));
            if (lk == null) return Snapshot(scopeId);
            var l = Load(scopeId);
            var p = l.Pending.FirstOrDefault(x => x.Id == pendingId);
            if (p != null)
            {
                l.Pending.Remove(p);
                l.Unknown = Math.Max(0, l.Unknown - p.Estimate);
                l.Settled += actual;
            }
            Save(scopeId, l);
            return SnapshotOf(l);
        }
    }

    /// <summary>启动恢复：把所有作用域里遗留的在途预留转成「待核对」（不直接释放）。</summary>
    public int RecoverAll()
    {
        var n = 0;
        string[] dirs;
        try { dirs = Directory.GetDirectories(_root); }
        catch (Exception e) { Warn("读取任务预算目录失败：" + e.Message); return 0; }
        foreach (var dir in dirs)
        {
            var scope = Path.GetFileName(dir);
            try
            {
                var before = Load(scope);
                if (before.Reserved <= 0) continue;
                Recover(scope);
                n++;
            }
            catch (BudgetLedgerException ex)
            {
                // 账本损坏不阻断服务启动，但必须留下告警：该作用域的运行会因 fail-closed 而中止
                Warn($"任务预算账本损坏，已跳过启动恢复：{ex.Message}");
            }
        }
        return n;
    }

    /// <summary>读快照。</summary>
    public BudgetSnapshot Snapshot(string scopeId)    {
        lock (_gate)
        {
            using var lk = TryLock(scopeId, TimeSpan.FromSeconds(2));
            if (lk == null) return new BudgetSnapshot(scopeId, 0, 0, 0, 0, 0, 0, 0, 0, false, false);
            return SnapshotOf(Load(scopeId));
        }
    }

    /// <summary>标记 80% 提醒已发（只提醒一次）。</summary>
    public void MarkReminded(string scopeId)
    {
        lock (_gate)
        {
            using var lk = TryLock(scopeId, TimeSpan.FromSeconds(5));
            if (lk == null) return;
            var l = Load(scopeId);
            if (!l.Reminded) { l.Reminded = true; Save(scopeId, l); }
        }
    }

    private static BudgetSnapshot SnapshotOf(BudgetLedger l)
    {
        var committed = l.Settled + l.Reserved + l.Unknown;
        var ratio = l.Cap > 0 ? (double)committed / l.Cap : 0;
        return new BudgetSnapshot(l.ScopeId, l.Cap, l.WrapReserve, l.Settled, l.Reserved, l.Unknown, l.Sequence,
            committed, ratio, ratio >= 0.8 && !l.Reminded, ratio >= 0.9);
    }
}
