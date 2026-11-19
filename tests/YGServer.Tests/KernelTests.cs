using System.Text.Json.Nodes;
using YGServer.Infrastructure;
using YGServer.Kernel;

namespace YGServer.Tests;

public sealed class FakeGateway : IModelGateway
{
    public readonly List<ModelRequest> Requests = new();
    public Func<ModelRequest, int, StreamResult> Script { get; set; } = (_, _) => Text("ok");
    public static StreamResult Text(string t, string finish = "stop") => new() { Content = t, FinishReason = finish, Usage = new TokenUsage(100, 10) };
    public static StreamResult Call(string name, string args = "{}", string id = "c1") =>
        new() { ToolCalls = new() { new ToolCall(id, name, args) }, FinishReason = "tool_calls", Usage = new TokenUsage(100, 10) };

    public Task<StreamResult> StreamAsync(ModelRequest r, Action<string> onContent, Action<string> onReasoning, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (Requests) Requests.Add(r);
        var res = Script(r, Requests.Count);
        if (!string.IsNullOrEmpty(res.Content)) onContent(res.Content);
        return Task.FromResult(res);
    }
}

public sealed class StubResources : IPromptResources
{
    public string Foundation => "基础提示";
    public string ProjectOps => "项目规则";
    public IReadOnlyList<ResourceBrief> Skills(IEnumerable<string> ids) => Array.Empty<ResourceBrief>();
    public IReadOnlyList<ResourceBrief> Standards(IEnumerable<string> ids) => Array.Empty<ResourceBrief>();
    public IReadOnlyList<ResourceBrief> SearchSkills(string q, IEnumerable<string> p, int l) => Array.Empty<ResourceBrief>();
    public string? SkillBody(string i) => null;
    public string? StandardBody(string i) => null;
    public IReadOnlyList<SubLibraryDoc> SubLibraries => Array.Empty<SubLibraryDoc>();
    public IReadOnlyList<StandardDoc> AllStandards => Array.Empty<StandardDoc>();
    public IReadOnlyList<SkillDoc> AllSkills => Array.Empty<SkillDoc>();
    public IReadOnlyList<CombinationDoc> Combinations => Array.Empty<CombinationDoc>();
    public IReadOnlyList<SoulDoc> Souls => Array.Empty<SoulDoc>();
    public IReadOnlyList<ResourceBrief> SearchStandards(string q, int l) => Array.Empty<ResourceBrief>();
    public IReadOnlyList<ResourceBrief> SearchCombinations(string q, int l) => Array.Empty<ResourceBrief>();
    public string? SubLibraryBody(string p) => null;
    public string? CombinationBody(string c) => null;
    public IReadOnlyList<CheckItem> StandardChecks(string id) => Array.Empty<CheckItem>();
    public IReadOnlyList<string> StandardTemplates(string id) => Array.Empty<string>();
}

public sealed class StubModels : IModelCatalog
{
    public Dictionary<Guid, ModelConfig> Map { get; } = new();
    public ModelConfig? Get(Guid id) => Map.GetValueOrDefault(id);
    public ModelConfig? Default() => Map.Values.FirstOrDefault();
}

public sealed class StubAgents : IAgentCatalog
{
    public List<AgentDefinition> List { get; } = new();
    public AgentDefinition? Get(Guid id) => List.FirstOrDefault(a => a.Id == id);
    public AgentDefinition? FindByName(string n) => List.FirstOrDefault(a => a.Name == n);
    public IReadOnlyList<AgentDefinition> Delegatable() => List.Where(a => !a.IsMain).ToList();
    public AgentDefinition SaveTemporary(AgentDefinition a) { List.Add(a); return a; }
}

public sealed class EchoTool : ITool
{
    public string Name => "echo";
    public string Description => "回显";
    public JsonObject Schema => ToolArgs.Schema(new[] { "text" }, ("text", "string", "文本"));
    public ToolCategory Category => ToolCategory.ReadOnly;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct) => Task.FromResult(ToolResult.Ok("echo:" + ToolArgs.Str(a, "text")));
}

public sealed class DangerTool : ITool
{
    public int Executed;
    public string Name => "danger";
    public string Description => "破坏性";
    public JsonObject Schema => ToolArgs.Schema(null);
    public ToolCategory Category => ToolCategory.DestructiveFile;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct) { Executed++; return Task.FromResult(ToolResult.Ok("done")); }
}

public sealed class StubBroker(bool approve) : IConfirmationBroker
{
    public Task<bool> RequestAsync(ConfirmRequest r, Action<RunEvent> emit, CancellationToken ct) => Task.FromResult(approve);
}

public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ygs-test-" + Guid.NewGuid().ToString("N")[..10]);
    public TempDir() { Directory.CreateDirectory(Path); }
    public void Dispose() { try { Directory.Delete(Path, true); } catch { } }
    public string Sub(string n) { var p = System.IO.Path.Combine(Path, n); Directory.CreateDirectory(p); return p; }
}

public class KernelFixture : IDisposable
{
    public TempDir Tmp = new();
    public FakeGateway Gw = new();
    public StubModels Models = new();
    public StubAgents Agents = new();
    public ModelConfig Model = new() { Name = "m", BaseUrl = "http://x", Model = "x", ContextWindow = 128000, MaxOutput = 4096 };
    public AgentDefinition Agent = new() { Name = "a", IsMain = true, Status = "published" };
    public List<ITool> Tools = new() { new EchoTool() };
    public List<TimeSpan> Delays = new();
    public IConfirmationBroker? Broker;
    public RunOptions Opts = new() { MaxIterations = 16 };
    public List<RunEvent> Events = new();
    public string Instruction = "你好";
    public List<ChatMessage> History = new();

    public KernelFixture() { Models.Map[Model.Id] = Model; Agents.List.Add(Agent); }

    public AgentRunner Runner() => new(Gw, Models, new StubResources(), Broker, null, (t, c) => { Delays.Add(t); return Task.CompletedTask; });

    public RunRequest Req(Action<RunRequestBuilder>? tweak = null)
    {
        var ws = Tmp.Sub("ws"); var rd = System.IO.Path.Combine(Tmp.Path, "run-" + Guid.NewGuid().ToString("N")[..6]);
        Agent.EnabledToolIds = Tools.Select(t => t.Name).ToList();
        return new RunRequest
        {
            Agent = Agent, Model = Model, UserMessage = ChatMessage.User(Instruction), History = History, UserId = Guid.NewGuid().ToString(), WorkspaceRoot = ws, RunDir = rd,
            Options = Opts, Tools = new ToolSet(Tools), SubAgents = null,
        };
    }

    public Task<RunOutcome> Run(RunRequest? r = null, CancellationToken ct = default) => Runner().RunAsync(r ?? Req(), e => Events.Add(e), ct);
    public void Dispose() => Tmp.Dispose();
}

public sealed class RunRequestBuilder { }

public class AgentRunnerTests
{
    [Fact]
    public async Task ToolRound_ThenFinal_Succeeds()
    {
        using var f = new KernelFixture();
        f.Gw.Script = (r, n) => n == 1 ? FakeGateway.Call("echo", "{\"text\":\"hi\"}") : FakeGateway.Text("完成");
        var o = await f.Run();
        Assert.Equal(RunStatus.Succeeded, o.Status);
        Assert.Equal("完成", o.FinalText);
        Assert.Contains(o.Produced, m => m.Role == Role.Tool && m.Content == "echo:hi");
        Assert.Equal(2, f.Gw.Requests.Count);
        Assert.Contains(f.Events, e => e.Type == "tool.finished");
        Assert.Equal(200, o.Usage!.Input);
    }

    [Fact] // P-04
    public async Task UnknownTool_ReturnsStructuredError_AndDoesNotExecute()
    {
        using var f = new KernelFixture();
        f.Gw.Script = (r, n) => n == 1 ? FakeGateway.Call("nope") : FakeGateway.Text("好");
        var o = await f.Run();
        var tool = o.Produced.First(m => m.Role == Role.Tool);
        Assert.Contains("不可用", tool.Content);
        Assert.Contains("echo", tool.Content);
    }

    [Fact] // P-05
    public async Task SameCallRepeated_IsBrokenAsLoop()
    {
        using var f = new KernelFixture();
        f.Gw.Script = (r, n) => FakeGateway.Call("echo", "{\"text\":\"x\"}", "c" + n);
        var o = await f.Run();
        Assert.Equal(RunStatus.Failed, o.Status);
        Assert.Equal("loop_detected", o.ErrorClass);
    }

    [Fact]
    public void LoopDetector_AlternatingAndMinimumThreshold()
    {
        var d = new ToolCallLoopDetector(3);
        foreach (var k in new[] { "A", "B", "A", "B", "A", "B", "A" }) { d.Record("t", k); }
        Assert.True(d.ShouldBreak);
        var d2 = new ToolCallLoopDetector(2);
        foreach (var k in new[] { "A", "B", "A" }) d2.Record("t", k);
        Assert.False(d2.ShouldBreak);
        var d3 = new ToolCallLoopDetector(3);
        foreach (var k in new[] { "A", "A", "B", "A" }) d3.Record("t", k);
        Assert.False(d3.ShouldBreak);
    }

    [Fact] // P-08
    public async Task DeadResponse_RetriedOnce()
    {
        using var f = new KernelFixture();
        f.Gw.Script = (r, n) => n == 1 ? FakeGateway.Text("") : FakeGateway.Text("恢复了");
        var o = await f.Run();
        Assert.Equal(RunStatus.Succeeded, o.Status);
        Assert.Equal(2, f.Gw.Requests.Count);
    }

    [Fact] // P-08
    public async Task DeadResponse_Twice_FailsWithWarning()
    {
        using var f = new KernelFixture();
        f.Gw.Script = (r, n) => FakeGateway.Text("");
        var o = await f.Run();
        Assert.Equal(RunStatus.Failed, o.Status);
        Assert.Equal("empty", o.ErrorClass);
        Assert.Equal(2, f.Gw.Requests.Count);
    }

    [Fact] // P-09
    public async Task Truncation_ContinuesAtMostTwice()
    {
        using var f = new KernelFixture();
        f.Gw.Script = (r, n) => n < 4 ? FakeGateway.Text("段" + n, "length") : FakeGateway.Text("尾");
        var o = await f.Run();
        Assert.Equal(3, f.Gw.Requests.Count);
        Assert.Equal(RunStatus.Partial, o.Status);
        Assert.Contains(f.Gw.Requests[1].Messages, m => m.Role == Role.User && m.Content.Contains("中断处继续"));
    }

    [Fact] // P-11
    public async Task IterationsExhausted_WrapUp_KeepsSchemaAndRestrictsTools()
    {
        using var f = new KernelFixture();
        f.Opts.MaxIterations = 2;
        f.Gw.Script = (r, n) =>
        {
            var wrapping = r.Messages.Any(m => m.Content.Contains("工具调用额度已用完"));
            if (!wrapping) return FakeGateway.Call("echo", "{\"text\":\"" + n + "\"}", "c" + n);
            return r.Messages.Count(m => m.Role == Role.Tool && m.Content.Contains("收尾阶段")) == 0 ? FakeGateway.Call("echo", "{\"text\":\"w\"}", "w1") : FakeGateway.Text("最终结论");
        };
        var o = await f.Run();
        Assert.Equal(RunStatus.Succeeded, o.Status);
        Assert.Equal("最终结论", o.FinalText);
        Assert.All(f.Gw.Requests, r => Assert.Single(r.Tools));
        Assert.Contains(o.Produced, m => m.Role == Role.Tool && m.Content.Contains("收尾阶段"));
    }

    [Fact] // P-12
    public async Task PdfRequested_ButOnlyHtml_IsPartial()
    {
        using var f = new KernelFixture();
        f.Tools = new() { new EchoTool() }; f.Tools.AddRange(DocTools.Create(f.Tmp.Sub("addons"), allowSystemBrowser: false));
        f.Instruction = "请生成 report.pdf 汇报";
        f.Gw.Script = (r, n) => n == 1 ? FakeGateway.Call("generate_document", "{\"filename\":\"report.pdf\",\"format\":\"pdf\",\"content\":\"# 标题\\n正文\"}") : FakeGateway.Text("已完成");
        var o = await f.Run();
        Assert.Equal(RunStatus.Partial, o.Status);
        Assert.Contains(f.Events, e => e.Type == "message.delta" && e.Data!.ToString()!.Contains("交付尚未完整通过检查"));
        Assert.Contains(o.Artifacts, a => a.EndsWith("report.html"));
    }

    [Fact]
    public async Task RateLimit_Retries_WithRetryAfter()
    {
        using var f = new KernelFixture();
        var calls = 0;
        f.Gw.Script = (r, n) => { if (calls++ == 0) throw new ModelException(ErrorClass.RateLimit, "429", true) { RetryAfter = TimeSpan.FromMilliseconds(5) }; return FakeGateway.Text("好"); };
        var o = await f.Run();
        Assert.Equal(RunStatus.Succeeded, o.Status);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task NonRetryable_AuthError_FailsImmediately()
    {
        using var f = new KernelFixture();
        f.Gw.Script = (r, n) => throw new ModelException(ErrorClass.Auth, "401", false);
        var o = await f.Run();
        Assert.Equal(RunStatus.Failed, o.Status);
        Assert.Equal("Auth", o.ErrorClass);
        Assert.Single(f.Gw.Requests);
    }

    [Fact] // P-06
    public async Task DeterministicDisconnect_Escalates_ThinkingOff_Fallback_GiveUp()
    {
        using var f = new KernelFixture();
        var fb = new ModelConfig { Name = "fb", BaseUrl = "http://y", Model = "y" }; f.Models.Map[fb.Id] = fb; f.Model.FallbackModelId = fb.Id;
        f.Gw.Script = (r, n) => throw new ModelException(ErrorClass.Disconnect, "断流", true) { StreamStarted = true, Elapsed = TimeSpan.FromSeconds(17), BodyDigest = "abc" };
        var o = await f.Run();
        Assert.Equal(RunStatus.Failed, o.Status);
        Assert.Contains(f.Gw.Requests, r => r.DisableThinking);
        Assert.Contains(f.Gw.Requests, r => r.Model.Id == fb.Id);
        Assert.Contains("确定性断流", o.ErrorMessage);
        Assert.True(f.Gw.Requests.Count <= 8);
    }

    [Fact]
    public void CircuitBreaker_OnlyCountsLongStreamDisconnects()
    {
        var b = new TransportCircuitBreaker();
        var shortFail = new ModelException(ErrorClass.Disconnect, "x", true) { StreamStarted = true, Elapsed = TimeSpan.FromSeconds(1), BodyDigest = "d" };
        Assert.False(b.RecordFailure(shortFail)); Assert.False(b.RecordFailure(shortFail));
        var ok = new ModelException(ErrorClass.Disconnect, "x", true) { StreamStarted = true, Elapsed = TimeSpan.FromSeconds(17), BodyDigest = "d" };
        var near = new ModelException(ErrorClass.Disconnect, "x", true) { StreamStarted = true, Elapsed = TimeSpan.FromSeconds(16), BodyDigest = "d" };
        var far = new ModelException(ErrorClass.Disconnect, "x", true) { StreamStarted = true, Elapsed = TimeSpan.FromSeconds(40), BodyDigest = "d" };
        Assert.False(b.RecordFailure(ok)); Assert.True(b.RecordFailure(near));
        Assert.False(new TransportCircuitBreaker().RecordFailure(ok) && new TransportCircuitBreaker().RecordFailure(far));
        Assert.Equal(BreakerStep.DisableThinking, b.NextStep(false, true));
        Assert.Equal(BreakerStep.Fallback, b.NextStep(false, true));
        Assert.Equal(BreakerStep.GiveUp, b.NextStep(false, true));
    }

    [Fact]
    public async Task Cancel_StopsRun_AndKeepsCheckpoint()
    {
        using var f = new KernelFixture();
        using var cts = new CancellationTokenSource();
        f.Gw.Script = (r, n) => { if (n == 2) cts.Cancel(); return n == 1 ? FakeGateway.Call("echo", "{\"text\":\"a\"}") : FakeGateway.Call("echo", "{\"text\":\"b\"}", "c2"); };
        var req = f.Req();
        var o = await f.Run(req, cts.Token);
        Assert.Equal(RunStatus.Cancelled, o.Status);
        Assert.NotNull(o.Checkpoint);
        Assert.True(File.Exists(Path.Combine(req.RunDir, o.Checkpoint!)));
    }

    [Fact]
    public async Task DestructiveTool_RequiresConfirmation()
    {
        using var f = new KernelFixture(); var danger = new DangerTool(); f.Tools.Add(danger);
        f.Broker = new StubBroker(false);
        f.Gw.Script = (r, n) => n == 1 ? FakeGateway.Call("danger") : FakeGateway.Text("好");
        var o = await f.Run();
        Assert.Equal(0, danger.Executed);
        Assert.Contains(o.Produced, m => m.Role == Role.Tool && m.Content.Contains("拒绝"));
        using var f2 = new KernelFixture(); var d2 = new DangerTool(); f2.Tools.Add(d2); f2.Broker = new StubBroker(true);
        f2.Gw.Script = (r, n) => n == 1 ? FakeGateway.Call("danger") : FakeGateway.Text("好");
        await f2.Run(); Assert.Equal(1, d2.Executed);
    }

    [Fact]
    public async Task InvalidArguments_NotExecuted()
    {
        using var f = new KernelFixture();
        f.Gw.Script = (r, n) => n == 1 ? FakeGateway.Call("echo", "{}") : n == 2 ? FakeGateway.Call("echo", "{bad", "c2") : FakeGateway.Text("好");
        var o = await f.Run();
        var results = o.Produced.Where(m => m.Role == Role.Tool).Select(m => m.Content).ToList();
        Assert.Contains("缺少必填参数", results[0]); Assert.Contains("不是合法 JSON", results[1]);
    }

    [Fact]
    public async Task Delegation_RunsSubAgent_AndReturnsResult()
    {
        using var f = new KernelFixture();
        var sub = new AgentDefinition { Name = "研究员", Status = "published", EnabledToolIds = new() { "echo" } }; f.Agents.List.Add(sub);
        f.Tools.AddRange(KernelTools.Create(new StubResources(), f.Agents));
        AgentRunner runner = null!;
        var subRunner = new SubAgentRunner(() => runner, f.Models, a => { var ts = new ToolSet(f.Tools.Where(t => a.EnabledToolIds.Contains(t.Name))); return new ToolPlan(ts, new ToolCatalog(ts.All, ts.All.Select(x => x.Name))); });
        runner = new AgentRunner(f.Gw, f.Models, new StubResources(), null, null, (t, c) => Task.CompletedTask);
        f.Gw.Script = (r, n) =>
        {
            var isSub = r.Messages.Any(m => m.Role == Role.System && m.Content.Contains("完成所有任务后"));
            if (isSub) return FakeGateway.Text("子结果\n[done]");
            return r.Messages.Any(m => m.Role == Role.Tool) ? FakeGateway.Text("汇总：子结果") : FakeGateway.Call("delegate_to_sub_agent", "{\"agent_name\":\"研究员\",\"task\":\"查一下\"}");
        };
        var req = f.Req(); var req2 = new RunRequest { Agent = req.Agent, Model = req.Model, UserMessage = req.UserMessage, UserId = req.UserId, WorkspaceRoot = req.WorkspaceRoot, RunDir = req.RunDir, Options = req.Options, Tools = req.Tools, SubAgents = subRunner };
        var o = await runner.RunAsync(req2, e => f.Events.Add(e), CancellationToken.None);
        Assert.Equal("汇总：子结果", o.FinalText);
        Assert.Contains(f.Events, e => e.Type == "subrun.started");
        Assert.Contains(o.Produced, m => m.Role == Role.Tool && m.Content == "子结果");
    }

    [Fact]
    public async Task Delegation_DepthLimit_IsEnforced()
    {
        using var f = new KernelFixture(); f.Opts.MaxDelegationDepth = 0;
        var sub = new AgentDefinition { Name = "s", Status = "published" }; f.Agents.List.Add(sub);
        f.Tools.AddRange(KernelTools.Create(new StubResources(), f.Agents));
        AgentRunner runner = null!;
        var subRunner = new SubAgentRunner(() => runner, f.Models, a => { var ts = new ToolSet(Array.Empty<ITool>()); return new ToolPlan(ts, new ToolCatalog(ts.All)); });
        runner = new AgentRunner(f.Gw, f.Models, new StubResources());
        f.Gw.Script = (r, n) => n == 1 ? FakeGateway.Call("delegate_to_sub_agent", "{\"agent_name\":\"s\",\"task\":\"x\"}") : FakeGateway.Text("好");
        var req = f.Req();
        var o = await runner.RunAsync(new RunRequest { Agent = req.Agent, Model = req.Model, UserMessage = req.UserMessage, UserId = req.UserId, WorkspaceRoot = req.WorkspaceRoot, RunDir = req.RunDir, Options = req.Options, Tools = req.Tools, SubAgents = subRunner }, _ => { }, CancellationToken.None);
        Assert.Contains(o.Produced, m => m.Role == Role.Tool && m.Content.Contains("最大委派深度"));
    }

    [Fact] // P-01
    public async Task SystemPrompt_IsByteStable_AcrossRuns_VolatileGoesToUserTail()
    {
        using var f = new KernelFixture();
        f.Gw.Script = (r, n) => FakeGateway.Text("a");
        await f.Run(); await f.Run();
        var s1 = f.Gw.Requests[0].Messages[0].Content; var s2 = f.Gw.Requests[1].Messages[0].Content;
        Assert.Equal(s1, s2);
        Assert.DoesNotContain("当前时间", s1);
        Assert.Contains("当前时间", f.Gw.Requests[0].Messages[^1].Content);
    }

    [Fact]
    public async Task Resume_AfterCrash_RepairsOrphanCalls_AndDoesNotReplay()
    {
        using var f = new KernelFixture();
        var transcript = new List<ChatMessage>
        {
            new(Role.Assistant, "") { ToolCalls = new[] { new ToolCall("a", "echo", "{\"text\":\"1\"}"), new ToolCall("b", "echo", "{\"text\":\"2\"}") } },
            new(Role.Tool, "echo:1") { ToolCallId = "a", ToolName = "echo" },
        };
        var req = f.Req(); var req2 = new RunRequest { Agent = req.Agent, Model = req.Model, UserMessage = req.UserMessage, UserId = req.UserId, WorkspaceRoot = req.WorkspaceRoot, RunDir = req.RunDir, Options = req.Options, Tools = req.Tools, Resumed = transcript };
        f.Gw.Script = (r, n) => FakeGateway.Text("继续完成");
        await f.Run(req2);
        var sent = f.Gw.Requests[0].Messages;
        Assert.Contains(sent, m => m.Role == Role.Tool && m.ToolCallId == "b" && m.Content.Contains("中断"));
        Assert.Contains(sent, m => m.Role == Role.System && m.Content.Contains("接续执行"));
    }

    [Fact]
    public void Journal_RebuildsFromLog_ToleratingHalfWrittenLastLine()
    {
        using var t = new TempDir(); var j = new RunJournal(t.Path);
        j.Begin(new[] { ChatMessage.System("s"), ChatMessage.User("u") });
        j.Commit(ChatMessage.Assistant("a1"));
        File.AppendAllText(Path.Combine(t.Path, "journal.jsonl"), "{\"kind\":\"add\",\"message\":{\"role\":\"ass");
        var list = RunJournal.Rebuild(t.Path)!;
        Assert.Equal(3, list.Count); Assert.Equal("a1", list[2].Content);
    }
}

public class ContextTests
{
    [Fact] // P-02
    public void LongHistory_IsSummarized_NewestTurnsKept()
    {
        var hist = new List<ChatMessage>();
        for (var i = 0; i < 60; i++) { hist.Add(ChatMessage.User("问题" + i + new string('字', 400))); hist.Add(ChatMessage.Assistant("回答" + i + new string('答', 400))); }
        var wire = ContextBuilder.Build("sys", hist, ChatMessage.User("现在的问题"), "", "", 6000);
        Assert.True(TokenEstimator.Estimate(wire) <= 6200);
        Assert.Contains(wire, m => m.Content.Contains("早期对话摘要"));
        Assert.Contains(wire, m => m.Content.Contains("问题59"));
        Assert.DoesNotContain(wire.Where(m => !m.Content.Contains("早期对话摘要")), m => m.Content.Contains("问题0字"));
        Assert.Equal("现在的问题", wire[^1].Content);
    }

    [Fact]
    public void RepairOrphans_AddsPlaceholderOnlyForMissing()
    {
        var m = new List<ChatMessage> { new(Role.Assistant, "") { ToolCalls = new[] { new ToolCall("1", "x", "{}"), new ToolCall("2", "y", "{}") } }, new(Role.Tool, "r") { ToolCallId = "1" } };
        var r = ContextBuilder.RepairOrphans(m);
        Assert.Equal(3, r.Count); Assert.Equal("2", r[1].ToolCallId); Assert.Contains("状态未知", r[1].Content);
    }

    [Fact]
    public void ToolOutput_IsTruncatedOnce_WithReference()
    {
        var big = new string('x', 10000);
        var o = ContextBuilder.ToolOutputForRequest(big, "tool-0001.txt", "echo");
        Assert.True(o.Length < 3000); Assert.Contains("tool-0001.txt", o);
        Assert.Equal(o, ContextBuilder.ToolOutputForRequest(big, "tool-0001.txt", "echo"));
    }

    [Fact]
    public void CompactAccumulated_NeverTouchesFrozenPrefix()
    {
        var wire = new List<ChatMessage> { ChatMessage.System("s"), ChatMessage.User("u") };
        for (var i = 0; i < 6; i++) { wire.Add(new ChatMessage(Role.Assistant, "") { ToolCalls = new[] { new ToolCall("c" + i, "t", "{}") } }); wire.Add(new ChatMessage(Role.Tool, new string('z', 20000)) { ToolCallId = "c" + i }); }
        var before = wire.Take(6).Select(m => m.Content).ToList();
        ContextBuilder.CompactAccumulated(wire, 6, 1000);
        Assert.Equal(before, wire.Take(6).Select(m => m.Content).ToList());
        Assert.True(wire.Skip(6).Count(m => m.Role == Role.Tool && m.Content.Length < 400) >= 1);
    }
}

public class GuardTests
{
    [Fact] // P-10
    public void SearchGuard_NearDuplicate_Convergence_AndCaps()
    {
        var g = new SearchTrafficGuard();
        Assert.True(g.Gate("新能源 电池 行业 分析", "r", "t").Allowed);
        var dup = g.Gate("新能源 电池 行业 分析 报告", "r", "t");
        Assert.Equal(GateKind.NearDuplicate, dup.Kind);
        var g2 = new SearchTrafficGuard();
        for (var i = 0; i < 5; i++)
        {
            Assert.True(g2.Gate("topic" + i + "x" + i * 7, "r", "t").Allowed);
            g2.RecordSearch("https://a.com/1 https://a.com/2", "r", "t");
        }
        Assert.Equal(GateKind.Converged, g2.Gate("全新话题 abcdef", "r", "t").Kind);
        var g3 = new SearchTrafficGuard(researchBudget: 0);
        for (var i = 0; i < 32; i++) { Assert.True(g3.Gate("q" + i + "k" + i, "r", "t").Allowed); g3.RecordSearch("https://e.com/" + i, "r", "t"); }
        Assert.Equal(GateKind.Cap, g3.Gate("再来一个 zzz", "r", "t").Kind);
    }

    [Fact]
    public void SearchGuard_ConcludesAfterTwoHardBlocks_AndMilestones()
    {
        var g = new SearchTrafficGuard(researchBudget: 3);
        for (var i = 0; i < 3; i++) { g.Gate("q" + i + "aa" + i, "r", "t"); g.RecordSearch("", "r", "t"); }
        Assert.False(g.ShouldConclude("r"));
        g.Gate("another", "r", "t"); g.Gate("another2", "r", "t");
        Assert.True(g.ShouldConclude("r"));
        var g2 = new SearchTrafficGuard(researchBudget: 0); string? hit = null;
        for (var i = 0; i < 12; i++) { g2.Gate("m" + i + "x" + i, "r", "t"); g2.RecordSearch("", "r", "t"); hit ??= g2.MilestoneAfterSearch("r"); }
        Assert.NotNull(hit);
        Assert.False(new SearchTrafficGuard(enforced: false).ShouldConclude("r"));
    }

    [Fact]
    public void SearchGuard_ReusesFetchedPages()
    {
        var g = new SearchTrafficGuard(); g.RememberPage("https://a.com", "正文", "r");
        Assert.Equal("正文", g.CachedPage("https://a.com", "r")); Assert.Null(g.CachedPage("https://a.com", "other"));
    }

    [Fact] // P-16
    public void RequestBody_IsByteStable_AndKeysSorted()
    {
        var m = new ModelConfig { Model = "x", SupportsTools = true };
        var spec = new ToolSpec { Name = "b", Description = "d", Schema = ToolArgs.Schema(new[] { "z" }, ("z", "string", "z"), ("a", "string", "a")) };
        var spec2 = new ToolSpec { Name = "a", Description = "d", Schema = new JsonObject { ["type"] = "object" } };
        var r = new ModelRequest { Model = m, Messages = new[] { ChatMessage.System("s"), ChatMessage.User("u") }, Tools = new[] { spec, spec2 }, Params = new GenerationParams { Temperature = 0.2 } };
        var b1 = OpenAiGateway.BuildBody(r); var b2 = OpenAiGateway.BuildBody(r);
        Assert.Equal(b1, b2);
        Assert.True(b1.IndexOf("\"a\"", StringComparison.Ordinal) < b1.IndexOf("\"b\"", StringComparison.Ordinal));
        Assert.True(b1.IndexOf("\"max_tokens\"", StringComparison.Ordinal) < 0 || b1.IndexOf("\"messages\"", StringComparison.Ordinal) < b1.IndexOf("\"model\"", StringComparison.Ordinal));
        Assert.Equal(TransportCircuitBreaker.Digest(b1), TransportCircuitBreaker.Digest(b2));
    }

    [Fact]
    public void DeliveryAssessment_DetectsMissingNamedAndFormatFiles()
    {
        using var t = new TempDir();
        Assert.Contains(DeliveryAssessment.Issues("请生成 a.docx 文件", t.Path, Array.Empty<string>()), s => s.Contains("a.docx"));
        File.WriteAllText(Path.Combine(t.Path, "a.docx"), "x");
        Assert.Empty(DeliveryAssessment.Issues("请生成 a.docx 文件", t.Path, Array.Empty<string>()));
        Assert.Contains(DeliveryAssessment.Issues("导出 PDF 报告", t.Path, new[] { "r.html" }), s => s.Contains("PDF"));
        Assert.Empty(DeliveryAssessment.Issues("随便聊聊", t.Path, Array.Empty<string>()));
    }
}

/// <summary>
/// 预算结算的 usage 兜底回归（1.0.4）。
///
/// 中转层改写工具调用结尾时会剥掉 usage 块：修复前 AgentRunner 结算时沿用「输入估算+整个 maxOutput 余量」的
/// 预留值记入未知消耗，丢一次 usage 就虚记十几万 token，预算提前 fail-closed；修复后按本次实际输入+产出紧估算回填。
/// </summary>
public sealed class BudgetUsageFallbackTests
{
    static RunRequest Budgeted(KernelFixture f, TaskTreeBudget budget, string scope)
    {
        var ws = f.Tmp.Sub("ws");
        f.Agent.EnabledToolIds = f.Tools.Select(t => t.Name).ToList();
        return new RunRequest
        {
            Agent = f.Agent, Model = f.Model, UserMessage = ChatMessage.User("你好"), History = new List<ChatMessage>(),
            UserId = Guid.NewGuid().ToString(), WorkspaceRoot = ws,
            RunDir = Path.Combine(f.Tmp.Path, "run-" + Guid.NewGuid().ToString("N")[..6]),
            Options = f.Opts, Tools = new ToolSet(f.Tools), Budget = budget, BudgetScopeId = scope,
        };
    }

    [Fact]
    public async Task 丢usage_按实际产出紧估算回填不虚记MaxOutput()
    {
        using var f = new KernelFixture();
        var budget = new TaskTreeBudget(f.Tmp.Sub("budget"));
        f.Gw.Script = (_, _) => new StreamResult { Content = "好的，完成。", FinishReason = "stop", Usage = null };
        var o = await f.Runner().RunAsync(Budgeted(f, budget, "s1"), _ => { }, default);
        Assert.Equal(RunStatus.Succeeded, o.Status);
        var snap = budget.Snapshot("s1");
        Assert.Equal(0, snap.Settled);
        Assert.True(snap.Unknown > 0, "丢 usage 也不能当零记账");
        Assert.True(snap.Unknown < f.Model.MaxOutput, $"不应把整个 maxOutput 余量记进未知消耗（实际 {snap.Unknown}）");
        Assert.Equal(0, snap.Reserved);
    }

    [Fact]
    public async Task 有usage_按实际记账未知为零()
    {
        using var f = new KernelFixture();
        var budget = new TaskTreeBudget(f.Tmp.Sub("budget"));
        f.Gw.Script = (_, _) => FakeGateway.Text("完成");
        var o = await f.Runner().RunAsync(Budgeted(f, budget, "s2"), _ => { }, default);
        Assert.Equal(RunStatus.Succeeded, o.Status);
        var snap = budget.Snapshot("s2");
        Assert.Equal(110, snap.Settled);
        Assert.Equal(0, snap.Unknown);
        Assert.Equal(0, snap.Reserved);
    }
}
