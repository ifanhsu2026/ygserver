using System.Text.Json.Nodes;
using YGServer.Host;
using YGServer.Infrastructure;
using YGServer.Kernel;
using YGServer.Projects;

namespace YGServer.Tests;

/// <summary>
/// 运行时并发、项目状态机相关缺陷的回归测试：
/// D1 并发闸门热更新 / D3 事件缓冲有界 / D4 幂等键原子占位 / D6 项目版本 CAS / D7 阻断类红旗不许 Agent 放行。
/// </summary>
public class HostRuntimeFixTests : IDisposable
{
    readonly TempDir _t = new();
    readonly SqliteDb _db;
    readonly ProjectService _svc;

    public HostRuntimeFixTests()
    {
        _db = new SqliteDb(Path.Combine(_t.Path, "u.db"));
        _svc = new ProjectService(_db, _db, Path.Combine(_t.Path, "mat"), new MaterialExtractor());
    }

    public void Dispose() { _db.Dispose(); _t.Dispose(); }

    // ---------- D1：热改并发上限时，等待者不能被永久挂起 ----------

    [Fact]
    public async Task 调整并发上限时排队中的运行不会被挂起()
    {
        var gate = new RunGate(1);
        var first = await gate.WaitAsync(Guid.NewGuid(), default);
        var waiter = gate.WaitAsync(Guid.NewGuid(), CancellationToken.None);
        await Task.Delay(50);
        Assert.Equal(1, gate.QueuedCount);

        // 热更新上限：闸门实例不变，等待者应被唤醒（而不是永远等在旧实例上）
        gate.SetLimit(2);
        var second = await waiter.WaitAsync(TimeSpan.FromSeconds(5));

        first.Dispose();
        second.Dispose();
        Assert.Equal(0, gate.RunningCount);
    }

    [Fact]
    public async Task 上限调小后新运行要排队而不是超发()
    {
        var gate = new RunGate(2);
        var a = await gate.WaitAsync(Guid.NewGuid(), default);
        var b = await gate.WaitAsync(Guid.NewGuid(), default);
        Assert.Equal(2, gate.RunningCount);
        gate.SetLimit(1);
        var c = gate.WaitAsync(Guid.NewGuid(), CancellationToken.None);
        await Task.Delay(50);
        Assert.Equal(1, gate.QueuedCount);

        a.Dispose();
        b.Dispose(); // 上限已经调到 1，必须两个都释放才有空位给排队者
        var got = await c.WaitAsync(TimeSpan.FromSeconds(5));
        got.Dispose();
        Assert.Equal(0, gate.RunningCount);
    }

    // ---------- D3：事件缓冲有界 ----------

    [Fact]
    public void 运行事件缓冲有界_超出上限丢弃最旧事件()
    {
        var h = new RunHandle { Id = Guid.NewGuid(), UserId = "u", ConversationId = "c", RunDir = _t.Sub("run") };
        for (var i = 0; i < RunHandle.MaxBufferedEvents + 500; i++) h.Emit(new RunEvent("message.delta", new { i }));
        Assert.Equal(RunHandle.MaxBufferedEvents, h.EventCount);
    }

    [Fact]
    public void 事件缓冲保留的是最近的事件()
    {
        var h = new RunHandle { Id = Guid.NewGuid(), UserId = "u", ConversationId = "c", RunDir = _t.Sub("run") };
        for (var i = 0; i < 10; i++) h.Emit(new RunEvent("message.delta", new { i }));
        Assert.Equal(10, h.EventCount);
        var last = h.Emit(new RunEvent("message.delta", new { i = 999 }));
        Assert.Equal(11, h.EventCount);
        Assert.Equal(11, last.Seq);
    }

    // ---------- D4：幂等键原子占位 ----------

    [Fact]
    public async Task 同一幂等键并发提交只创建一次运行()
    {
        var reg = new IdempotencyRegistry<string>();
        var created = 0;
        var tasks = Enumerable.Range(0, 32).Select(_ => Task.Run(() => reg.GetOrCreate("u|idem-1", "conv|你好", () =>
        {
            Interlocked.Increment(ref created);
            Thread.Sleep(20); // 放大竞态窗口
            return "run-1";
        }))).ToArray();
        var results = await Task.WhenAll(tasks);

        Assert.Equal(1, created);
        Assert.All(results, r => Assert.Equal("run-1", r));
        Assert.Equal(1, reg.Count);
    }

    [Fact]
    public void 同一幂等键但内容不同视为冲突()
    {
        var reg = new IdempotencyRegistry<string>();
        reg.GetOrCreate("u|idem-2", "conv|你好", () => "run-1");
        var ex = Assert.Throws<ConflictException>(() => { reg.GetOrCreate("u|idem-2", "conv|别的内容", () => "run-2"); });
        Assert.Contains("幂等键", ex.Message);
    }

    // ---------- D6：项目更新的版本 CAS ----------

    [Fact]
    public void 项目并发更新只有一个成功_其余报冲突()
    {
        var p = _svc.Create(new Project { Name = "并发项目" }, "u");
        var v = p.Version;
        var ok = 0; var conflict = 0;
        var tasks = Enumerable.Range(0, 8).Select(i => Task.Run(() =>
        {
            try { _svc.Update(p.Id, x => x.NextStep = "步骤" + i, v, "u"); Interlocked.Increment(ref ok); }
            catch (ConflictException) { Interlocked.Increment(ref conflict); }
        })).ToArray();
        Task.WaitAll(tasks);

        Assert.Equal(1, ok);
        Assert.Equal(7, conflict);
        Assert.Equal(v + 1, _svc.Require(p.Id).Version);
    }

    [Fact]
    public void 项目并发阶段推进只有一个成功()
    {
        var p = _svc.Create(new Project { Name = "阶段项目" }, "u");
        var v = p.Version;
        var ok = 0; var conflict = 0;
        var tasks = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            try { _svc.ChangeStage(p.Id, Stages.Screening, "", v, "u"); Interlocked.Increment(ref ok); }
            catch (ConflictException) { Interlocked.Increment(ref conflict); }
        })).ToArray();
        Task.WaitAll(tasks);

        Assert.Equal(1, ok);
        Assert.Equal(3, conflict);
        Assert.Equal(Stages.Screening, _svc.Require(p.Id).Stage);
    }

    // ---------- D7：阻断类红旗不能被 Agent 自行放行 ----------

    ToolContext Ctx(string pid) => new()
    {
        UserId = "u", ProjectId = pid, RunId = Guid.NewGuid(), RootRunId = Guid.NewGuid(),
        WorkspaceRoot = _t.Sub("ws"), RunDir = _t.Sub("rd")
    };

    [Fact]
    public async Task 阻断类红旗不能被Agent自行放行()
    {
        var p = _svc.Create(new Project { Name = "红旗项目" }, "u");
        var risk = _svc.Save(ProjectService.CRisk, new RiskFlag { ProjectId = p.Id, Category = "诚信", Description = "创始人履历存疑" }, "u");
        var tool = ProjectTools.Create(new UserScope(_ => _svc)).First(x => x.Name == "resolve_risk");

        var res = await tool.ExecuteAsync(new JsonObject { ["risk_id"] = risk.Id, ["status"] = "已处理" }, Ctx(p.Id), default);

        Assert.False(res.IsSuccess);
        Assert.Contains("阻断类红旗", res.Output);
        Assert.Contains(risk.Id, res.Output);   // 文案里带上红旗 ID，方便用户定位
        var after = _svc.GetChild<RiskFlag>(ProjectService.CRisk, p.Id, risk.Id);
        Assert.Equal("未处理", after.Status);     // 状态不能被 Agent 改动
        Assert.True(after.IsBlockingOpen);        // 阶段门槛仍然拦着
    }

    [Fact]
    public async Task 非阻断类红旗仍可由Agent处理()
    {
        var p = _svc.Create(new Project { Name = "普通红旗项目" }, "u");
        var risk = _svc.Save(ProjectService.CRisk, new RiskFlag { ProjectId = p.Id, Category = "其他", Description = "一些提示" }, "u");
        var tool = ProjectTools.Create(new UserScope(_ => _svc)).First(x => x.Name == "resolve_risk");

        var res = await tool.ExecuteAsync(new JsonObject { ["risk_id"] = risk.Id, ["status"] = "已处理" }, Ctx(p.Id), default);

        Assert.True(res.IsSuccess);
        Assert.Equal("已处理", _svc.GetChild<RiskFlag>(ProjectService.CRisk, p.Id, risk.Id).Status);
    }
}
