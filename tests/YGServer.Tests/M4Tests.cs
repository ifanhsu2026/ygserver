using System.Text.Json.Nodes;
using YGServer.Host;
using YGServer.Kernel;

namespace YGServer.Tests;

/// <summary>可命名、可控大小的假工具。</summary>
public sealed class NamedTool(string name, string desc, ToolCategory cat = ToolCategory.ReadOnly, int descLen = 0) : ITool
{
    public string Name => name;
    public string Description => descLen > 0 ? desc + new string('规', descLen) : desc;
    public JsonObject Schema => ToolArgs.Schema(new[] { "text" }, ("text", "string", "文本"));
    public ToolCategory Category => cat;
    public int Executed;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    { Executed++; return Task.FromResult(ToolResult.Ok(name + ":" + ToolArgs.Str(a, "text"))); }
}

public class M4ContextTests
{
    [Fact] // 保险丝两段式：冻结前缀逐字不动 + 一定有进展
    public void CompactAccumulated_TwoStage_KeepsFrozenPrefix_AndShedsTokens()
    {
        var wire = new List<ChatMessage> { ChatMessage.System("s"), ChatMessage.User("u") };
        for (var i = 0; i < 6; i++)
        {
            wire.Add(new ChatMessage(Role.Assistant, "") { ToolCalls = new[] { new ToolCall("c" + i, "t", "{}") } });
            wire.Add(new ChatMessage(Role.Tool, new string('z', 20000)) { ToolCallId = "c" + i });
        }
        var before = wire.Take(6).Select(m => m.Content).ToList();
        var totalBefore = TokenEstimator.Estimate(wire);
        var changed = ContextBuilder.CompactAccumulated(wire, 6, 1000);
        Assert.True(changed);
        Assert.Equal(before, wire.Take(6).Select(m => m.Content).ToList());
        Assert.True(wire.Skip(6).Count(m => m.Role == Role.Tool && m.Content.Length < 400) >= 1);
        Assert.True(TokenEstimator.Estimate(wire) < totalBefore);
    }

    [Fact] // 可行性判定：压到底也超预算就不压（把活交给上下文重建，别白丢信息）
    public void CompactAccumulated_SkipsSecondStage_WhenFloorCannotFit()
    {
        var wire = new List<ChatMessage> { ChatMessage.System(new string('x', 40000)), ChatMessage.User("u") };
        wire.Add(new ChatMessage(Role.Assistant, "") { ToolCalls = new[] { new ToolCall("c0", "t", "{}") } });
        wire.Add(new ChatMessage(Role.Tool, new string('z', 20000)) { ToolCallId = "c0" });
        wire.Add(new ChatMessage(Role.Assistant, "") { ToolCalls = new[] { new ToolCall("c1", "t", "{}") } });
        wire.Add(new ChatMessage(Role.Tool, new string('z', 20000)) { ToolCallId = "c1" });
        ContextBuilder.CompactAccumulated(wire, 2, 1000);
        // 最近两条保持原样（压到底也超预算，第二段不启动）
        Assert.All(wire.Where(m => m.Role == Role.Tool), m => Assert.Equal(20000, m.Content.Length));
    }

    [Fact] // 不在预算内就不动
    public void CompactAccumulated_Noop_WhenUnderThreshold()
    {
        var wire = new List<ChatMessage> { ChatMessage.System("s"), new ChatMessage(Role.Tool, new string('z', 5000)) { ToolCallId = "c" } };
        Assert.False(ContextBuilder.CompactAccumulated(wire, 0, 40_000));
        Assert.Equal(5000, wire[1].Content.Length);
    }

    [Fact] // 收尾阶段的间接放行：只认被调用的真实工具
    public void WrapIndirectAllowed_OnlyForDeliveryTools()
    {
        Assert.True(AgentRunner.WrapIndirectAllowed("invoke_tool", "{\"tool_name\":\"write_file\"}"));
        Assert.True(AgentRunner.WrapIndirectAllowed("invoke_tool", "{\"tool_name\":\"generate_document\"}"));
        Assert.False(AgentRunner.WrapIndirectAllowed("invoke_tool", "{\"tool_name\":\"delete_file\"}"));
        Assert.False(AgentRunner.WrapIndirectAllowed("load_tools", "{\"tool_name\":\"write_file\"}"));
        Assert.False(AgentRunner.WrapIndirectAllowed("invoke_tool", "not json"));
    }
}

public class M4ToolAuthTests
{
    [Fact] // 安全默认：未分类工具一律需确认
    public void UnclassifiedTool_DefaultsToConfirm()
    {
        Assert.Equal(ToolPermission.Confirm, ToolAuthorization.Resolve("新工具", (ToolCategory)999));
        Assert.Equal(ToolPermission.Confirm, ToolAuthorization.Resolve("", ToolCategory.ReadOnly));
    }

    [Fact]
    public void CategoryMapping_ThreeTiers()
    {
        Assert.Equal(ToolPermission.Allow, ToolAuthorization.Resolve("r", ToolCategory.ReadOnly));
        Assert.Equal(ToolPermission.Allow, ToolAuthorization.Resolve("w", ToolCategory.WorkspaceWrite));
        Assert.Equal(ToolPermission.Allow, ToolAuthorization.Resolve("od", ToolCategory.OnDemandDispatch));
        Assert.Equal(ToolPermission.Confirm, ToolAuthorization.Resolve("d", ToolCategory.DestructiveFile));
        Assert.Equal(ToolPermission.Confirm, ToolAuthorization.Resolve("s", ToolCategory.StageChange));
        Assert.Equal(ToolPermission.Confirm, ToolAuthorization.Resolve("a", ToolCategory.AgentManagement));
        Assert.Equal(ToolPermission.Confirm, ToolAuthorization.Resolve("x", ToolCategory.ExternalCommunication));
        Assert.Equal(ToolPermission.Confirm, ToolAuthorization.Resolve("sys", ToolCategory.SystemControl));
    }

    [Fact] // 显式覆盖优先于分类表
    public void Overrides_Win()
    {
        ToolAuthorization.Overrides["danger_tool"] = ToolPermission.Deny;
        try
        {
            Assert.Equal(ToolPermission.Deny, ToolAuthorization.Resolve("danger_tool", ToolCategory.ReadOnly));
        }
        finally { ToolAuthorization.Overrides.TryRemove("danger_tool", out _); }
    }

    [Fact] // 确认框脱敏：敏感键隐藏 + 按键排序
    public void Sanitizer_RedactsSensitiveKeys_AndSorts()
    {
        var outp = ConfirmSanitizer.Sanitize("{\"b\":\"2\",\"api_key\":\"sk-123\",\"a\":\"1\",\"password\":\"p@ss\"}");
        Assert.Contains("<已隐藏>", outp);
        Assert.DoesNotContain("sk-123", outp);
        Assert.DoesNotContain("p@ss", outp);
        Assert.True(outp.IndexOf("\"a\"", StringComparison.Ordinal) < outp.IndexOf("\"b\"", StringComparison.Ordinal));
    }

    [Fact] // 超长参数必须显式说明省略了多少字符
    public void Sanitizer_ReportsOmission_WithHash()
    {
        var big = "{\"text\":\"" + new string('x', 5000) + "\"}";
        var outp = ConfirmSanitizer.Sanitize(big);
        Assert.Contains("已省略", outp);
        Assert.Contains("SHA256", outp);
        Assert.True(outp.Length < big.Length);
    }

    [Fact] // 非 JSON 参数走正则兜底遮蔽
    public void Sanitizer_NonJson_FallsBackToRegexMask()
    {
        var outp = ConfirmSanitizer.Sanitize("token=abcdef123456");
        Assert.DoesNotContain("abcdef123456", outp);
        Assert.Contains("<已隐藏>", outp);
    }
}

public class M4OnDemandTests
{
    private static ToolContext Ctx(ToolCatalog cat, OnDemandSession s, IConfirmationBroker? broker = null) => new()
    {
        UserId = "u1", WorkspaceRoot = Path.GetTempPath(), RunDir = Path.GetTempPath(),
        Catalog = cat, OnDemand = s, Broker = broker,
    };

    [Fact] // 检索：命中项 + 全量清单
    public async Task SearchTools_ReturnsMatchesAndFullInventory()
    {
        var cat = new ToolCatalog(new ITool[] { new NamedTool("read_file", "读取工作区文件"), new NamedTool("add_task", "新增项目任务"), new NamedTool("web_search", "联网搜索网页") }, new[] { "read_file" });
        var res = await new SearchToolsTool().ExecuteAsync(new JsonObject { ["query"] = "搜索" }, Ctx(cat, new OnDemandSession()), default);
        Assert.True(res.IsSuccess);
        Assert.Contains("web_search", res.Output);
        Assert.Contains("全量能力清单", res.Output);
        Assert.Contains("add_task", res.Output);
    }

    [Fact] // 加载：预算三重约束
    public async Task LoadTools_EnforcesBatchCumulativeAndRefCount()
    {
        var s = new OnDemandSession();
        var cat = new ToolCatalog(new ITool[]
        {
            new NamedTool("read_file", "读", ToolCategory.ReadOnly),
            new NamedTool("t1", "工具一", ToolCategory.ReadOnly, 2500),
            new NamedTool("t2", "工具二", ToolCategory.ReadOnly, 2500),
            new NamedTool("t3", "工具三", ToolCategory.ReadOnly, 2500),
            new NamedTool("t4", "工具四", ToolCategory.ReadOnly, 2500),
        }, new[] { "read_file" });
        var ctx = Ctx(cat, s);
        var load = new LoadToolsTool();

        // 单批上限 4000：一次拿两个 2500 的工具就超了
        var tooBig = await load.ExecuteAsync(new JsonObject { ["tool_names"] = new JsonArray("t1", "t2") }, ctx, default);
        Assert.False(tooBig.IsSuccess);
        Assert.Contains("单批上限", tooBig.Output);

        // 单个 2500 可行
        var one = await load.ExecuteAsync(new JsonObject { ["tool_names"] = new JsonArray("t1") }, ctx, default);
        Assert.True(one.IsSuccess);
        Assert.Contains("t1", one.Output);

        // 累计上限 8000：replace 释放持有但不计退款
        Assert.True((await load.ExecuteAsync(new JsonObject { ["tool_names"] = new JsonArray("t2"), ["replace"] = true }, ctx, default)).IsSuccess);
        Assert.True((await load.ExecuteAsync(new JsonObject { ["tool_names"] = new JsonArray("t3"), ["replace"] = true }, ctx, default)).IsSuccess);
        var over = await load.ExecuteAsync(new JsonObject { ["tool_names"] = new JsonArray("t4"), ["replace"] = true }, ctx, default);
        Assert.False(over.IsSuccess);
        Assert.Contains("预算", over.Output);
    }

    [Fact] // 同时最多持有 3 个契约
    public async Task LoadTools_LimitsHeldReferences()
    {
        var cat = new ToolCatalog(new ITool[]
        {
            new NamedTool("read_file", "读"),
            new NamedTool("t1", "工具一"), new NamedTool("t2", "工具二"),
            new NamedTool("t3", "工具三"), new NamedTool("t4", "工具四"),
        }, new[] { "read_file" });
        var ctx = Ctx(cat, new OnDemandSession());
        var load = new LoadToolsTool();
        foreach (var n in new[] { "t1", "t2", "t3" })
            Assert.True((await load.ExecuteAsync(new JsonObject { ["tool_names"] = new JsonArray(n) }, ctx, default)).IsSuccess);
        var fourth = await load.ExecuteAsync(new JsonObject { ["tool_names"] = new JsonArray("t4") }, ctx, default);
        Assert.False(fourth.IsSuccess);
        Assert.Contains("最多持有", fourth.Output);
        // replace=true 释放持有后可以再装
        var replaced = await load.ExecuteAsync(new JsonObject { ["tool_names"] = new JsonArray("t4"), ["replace"] = true }, ctx, default);
        Assert.True(replaced.IsSuccess);
    }

    [Fact] // 白名单之外的工具加载不了（权限边界不放松）
    public async Task LoadTools_RejectsToolsOutsideWhitelist()
    {
        var cat = new ToolCatalog(new ITool[] { new NamedTool("read_file", "读") }, new[] { "read_file" });
        var res = await new LoadToolsTool().ExecuteAsync(new JsonObject { ["tool_names"] = new JsonArray("delete_file") }, Ctx(cat, new OnDemandSession()), default);
        Assert.False(res.IsSuccess);
        Assert.Contains("权限范围", res.Output);
    }

    [Fact] // 直调工具不必加载
    public async Task LoadTools_SkipsDirectTools()
    {
        var cat = new ToolCatalog(new ITool[] { new NamedTool("read_file", "读") }, new[] { "read_file" });
        var res = await new LoadToolsTool().ExecuteAsync(new JsonObject { ["tool_names"] = new JsonArray("read_file") }, Ctx(cat, new OnDemandSession()), default);
        Assert.False(res.IsSuccess);
        Assert.Contains("可直调", res.Output);
    }

    [Fact] // 未加载契约不能调用；同一轮刚加载的不能立即调用；下一轮可以
    public async Task InvokeTool_RequiresContract_AndRejectsSameRoundInvoke()
    {
        var target = new NamedTool("add_task", "新增任务");
        var cat = new ToolCatalog(new ITool[] { target, new NamedTool("read_file", "读") }, new[] { "read_file" });
        var s = new OnDemandSession();
        var ctx = Ctx(cat, s);
        var invoke = new InvokeToolTool();

        var noContract = await invoke.ExecuteAsync(new JsonObject { ["tool_name"] = "add_task", ["arguments"] = new JsonObject { ["text"] = "x" } }, ctx, default);
        Assert.False(noContract.IsSuccess);
        Assert.Contains("先 load_tools", noContract.Output);
        Assert.Equal(0, target.Executed);

        Assert.True((await new LoadToolsTool().ExecuteAsync(new JsonObject { ["tool_names"] = new JsonArray("add_task") }, ctx, default)).IsSuccess);

        var sameRound = await invoke.ExecuteAsync(new JsonObject { ["tool_name"] = "add_task", ["arguments"] = new JsonObject { ["text"] = "x" } }, ctx, default);
        Assert.False(sameRound.IsSuccess);
        Assert.Contains("下一轮", sameRound.Output);
        Assert.Equal(0, target.Executed);

        s.Round = 1;
        var ok = await invoke.ExecuteAsync(new JsonObject { ["tool_name"] = "add_task", ["arguments"] = new JsonObject { ["text"] = "x" } }, ctx, default);
        Assert.True(ok.IsSuccess);
        Assert.Equal(1, target.Executed);
        Assert.Contains("add_task:x", ok.Output);
    }

    [Fact] // 破坏性工具走确认：未确认不执行
    public async Task InvokeTool_RespectsInnerToolPermission()
    {
        var danger = new NamedTool("danger", "破坏性", ToolCategory.DestructiveFile);
        var cat = new ToolCatalog(new ITool[] { danger, new NamedTool("read_file", "读") }, new[] { "read_file" });
        var s = new OnDemandSession();
        var ctx = Ctx(cat, s, new StubBroker(false));
        Assert.True((await new LoadToolsTool().ExecuteAsync(new JsonObject { ["tool_names"] = new JsonArray("danger") }, ctx, default)).IsSuccess);
        s.Round = 1;
        var denied = await new InvokeToolTool().ExecuteAsync(new JsonObject { ["tool_name"] = "danger", ["arguments"] = new JsonObject { ["text"] = "x" } }, ctx, default);
        Assert.False(denied.IsSuccess);
        Assert.Contains("拒绝", denied.Output);
        Assert.Equal(0, danger.Executed);
    }

    [Fact] // 没有确认代理时按需破坏性调用必须失败（fail-closed）
    public async Task InvokeTool_FailsClosed_WithoutBroker()
    {
        var danger = new NamedTool("danger", "破坏性", ToolCategory.DestructiveFile);
        var cat = new ToolCatalog(new ITool[] { danger, new NamedTool("read_file", "读") }, new[] { "read_file" });
        var s = new OnDemandSession();
        var ctx = Ctx(cat, s);
        Assert.True((await new LoadToolsTool().ExecuteAsync(new JsonObject { ["tool_names"] = new JsonArray("danger") }, ctx, default)).IsSuccess);
        s.Round = 1;
        var res = await new InvokeToolTool().ExecuteAsync(new JsonObject { ["tool_name"] = "danger", ["arguments"] = new JsonObject { ["text"] = "x" } }, ctx, default);
        Assert.False(res.IsSuccess);
        Assert.Contains("不支持确认", res.Output);
        Assert.Equal(0, danger.Executed);
    }
}

public class M4ToolPlanTests
{
    private static ToolFactory Factory() => new(new ITool[]
    {
        new NamedTool("read_file", "读文件"), new NamedTool("write_file", "写文件"), new NamedTool("add_task", "新增任务"),
        new NamedTool("web_search", "联网搜索"), new NamedTool("delete_file", "删除文件", ToolCategory.DestructiveFile),
        new SearchToolsTool(), new LoadToolsTool(), new InvokeToolTool(),
    });

    [Fact] // 按需模式：白名单内的工具分两段，白名单之外的仍然拿不到
    public void Plan_OnDemand_SplitsDirectAndCatalog()
    {
        var agent = new AgentDefinition
        {
            Name = "a", IsMain = true, ProjectAware = true,
            EnabledToolIds = new() { "read_file", "write_file", "add_task", "web_search" },
            OnDemandTools = true,
            DirectToolIds = new() { "web_search" },
        };
        var plan = Factory().Plan(agent);
        Assert.True(plan.Tools.Has("read_file"));            // 核心直调
        Assert.True(plan.Tools.Has("web_search"));           // 显式直调
        Assert.False(plan.Tools.Has("add_task"));            // 进按需目录
        Assert.True(plan.Tools.Has("search_tools") && plan.Tools.Has("load_tools") && plan.Tools.Has("invoke_tool"));
        Assert.NotNull(plan.Catalog.Entry("add_task"));
        Assert.Null(plan.Catalog.Entry("delete_file"));      // 权限边界不放松
        Assert.Equal(1, plan.Catalog.OnDemandCount);
    }

    [Fact] // 非按需模式：白名单内的工具全部直调
    public void Plan_Default_AllDirect()
    {
        var agent = new AgentDefinition { Name = "a", IsMain = true, ProjectAware = true, EnabledToolIds = new() { "read_file", "add_task" } };
        var plan = Factory().Plan(agent);
        Assert.True(plan.Tools.Has("add_task"));
        Assert.False(plan.Tools.Has("search_tools"));
        Assert.Equal(0, plan.Catalog.OnDemandCount);
    }

    [Fact] // 提示词：按需模式有专门的用法段
    public void Prompt_HasOnDemandSection()
    {
        var tools = new ToolSet(new ITool[] { new NamedTool("read_file", "读"), new SearchToolsTool(), new LoadToolsTool(), new InvokeToolTool() });
        var agent = new AgentDefinition { Name = "a", IsMain = true };
        var p = PromptAssembler.Build(agent, tools, new StubResources(), new PromptInputs { UserText = "做点事" });
        Assert.Contains("【按需工具】", p.System);
        Assert.Contains("search_tools", p.System);
    }

    [Fact] // 提示词：非按需模式不出现按需段
    public void Prompt_NoOnDemandSection_WhenChannelAbsent()
    {
        var tools = new ToolSet(new ITool[] { new NamedTool("read_file", "读") });
        var agent = new AgentDefinition { Name = "a", IsMain = true };
        var p = PromptAssembler.Build(agent, tools, new StubResources(), new PromptInputs { UserText = "做点事" });
        Assert.DoesNotContain("【按需工具】", p.System);
    }
}
