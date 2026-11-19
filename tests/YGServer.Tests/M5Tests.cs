using System.Text.Json.Nodes;
using YGServer.Infrastructure;
using YGServer.Kernel;

namespace YGServer.Tests;

public class M5MemoryPolicyTests
{
    [Fact] // 事件型内容写不进核心记忆
    public void CoreMemoryPolicy_RejectsEventData()
    {
        var money = CoreMemoryPolicy.AbstractReason("2026-11-09 完成 A 轮融资 3 亿元");
        Assert.Contains("日期", money);
        var amount = CoreMemoryPolicy.AbstractReason("单笔金额 500 万元");
        Assert.Contains("金额", amount);
        var pct = CoreMemoryPolicy.AbstractReason("毛利率提升 30%");
        Assert.Contains("百分比", pct);
        var url = CoreMemoryPolicy.AbstractReason("结论见 https://example.com/a");
        Assert.Contains("链接", url);
        var path = CoreMemoryPolicy.AbstractReason("文件在 D:\\docs\\report.pdf");
        Assert.Contains("路径", path);
        var uuid = CoreMemoryPolicy.AbstractReason("编号 3f2504e0-4f89-11d3-9a0c-0305e82c3301");
        Assert.Contains("UUID", uuid);
        var verb = CoreMemoryPolicy.AbstractReason("本季度已完成交付");
        Assert.Contains("事件动词", verb);
        Assert.True(CoreMemoryPolicy.IsAbstract("先核验再下结论"));
        Assert.True(CoreMemoryPolicy.IsAbstract("结论必须标注来源"));
    }

    [Fact] // 容量约束：条数 / 单条字数 / 总字数，超限要可诊断
    public void CoreMemoryPolicy_EnforcesCapacity()
    {
        var ok = new List<string> { "先核验再下结论", "结论必须标注来源" };
        Assert.Null(CoreMemoryPolicy.ValidateSet(ok));

        var tooMany = Enumerable.Range(0, 13).Select(i => "准则" + i).ToList();
        var r1 = CoreMemoryPolicy.ValidateSet(tooMany);
        Assert.NotNull(r1); Assert.Contains("12", r1);

        var tooLong = new List<string> { new string('长', 29) };
        var r2 = CoreMemoryPolicy.ValidateSet(tooLong);
        Assert.NotNull(r2); Assert.Contains("28", r2);

        var tooTotal = Enumerable.Range(0, 12).Select(i => new string('准', 100)).ToList();
        var r3 = CoreMemoryPolicy.ValidateSet(tooTotal);
        Assert.NotNull(r3); Assert.Contains("800", r3);
    }

    [Fact]
    public void MemoryDoc_ParsesAndRenders()
    {
        var md = MemoryDoc.RenderItems(new[] { "先核验再下结论", "结论必须标注来源" });
        var items = MemoryDoc.ParseItems(md);
        Assert.Equal(2, items.Count);
        Assert.Contains("先核验再下结论", items[0]);

        var profile = MemoryDoc.RenderProfile(new Dictionary<string, string> { ["身份"] = "投资经理", ["沟通偏好"] = "先结论" });
        var map = MemoryDoc.ParseProfile(profile);
        Assert.Equal("投资经理", map["身份"]);
        Assert.Equal("先结论", map["沟通偏好"]);
        Assert.Equal(5, MemoryDoc.ProfileSections.Length);
    }

    [Fact] // 提示词片段：核心记忆 + 画像
    public void MemoryDoc_BuildsPrompt()
    {
        var core = MemoryDoc.RenderItems(new[] { "先核验再下结论" });
        var profile = MemoryDoc.RenderProfile(new Dictionary<string, string> { ["身份"] = "投资经理" });
        var text = MemoryDoc.BuildPrompt(core, profile);
        Assert.Contains("核心记忆", text);
        Assert.Contains("先核验再下结论", text);
        Assert.Contains("用户画像", text);
        Assert.Contains("投资经理", text);
    }
}

public class M5MemoryStoreTests
{
    [Fact]
    public async Task MemoryUsage_StableVersionRejectsCoreWrites()
    {
        using var t = new TempDir(); using var db = new SqliteDb(Path.Combine(t.Path, "u.db"));
        var store = new MemoryStore(_ => t.Path, _ => db);
        store.WriteCore("u1", new[] { "先核验再下结论" });
        var before = File.ReadAllText(store.CorePath("u1"));
        var tool = MemoryTools.Create(_ => t.Path, _ => db).First(x => x.Name == "memory_usage");
        var ctx = new ToolContext { UserId = "u1", WorkspaceRoot = t.Path, RunDir = t.Path };

        var write = await tool.ExecuteAsync(new JsonObject { ["action"] = "write_core", ["items"] = new JsonArray("结论必须标注来源") }, ctx, default);
        Assert.False(write.IsSuccess);
        Assert.Contains("稳定版本", write.Output);
        Assert.Equal(before, File.ReadAllText(store.CorePath("u1")));

        var read = await tool.ExecuteAsync(new JsonObject { ["action"] = "read" }, ctx, default);
        Assert.True(read.IsSuccess);
        Assert.Contains("先核验再下结论", read.Output);
        Assert.Equal(ToolCategory.ReadOnly, tool.Category);
    }

    [Fact]
    public async Task MemoryUsage_StableVersionRejectsProfileAndDailyWrites()
    {
        using var t = new TempDir(); using var db = new SqliteDb(Path.Combine(t.Path, "u.db"));
        var store = new MemoryStore(_ => t.Path, _ => db);
        store.WriteProfileSection("u1", "沟通偏好", "先结论后论据");
        store.AppendDaily("u1", "既定日志");
        var profileBefore = File.ReadAllText(store.ProfilePath("u1"));
        var dailyPath = store.DailyPath("u1", DateTimeOffset.Now);
        var dailyBefore = File.ReadAllText(dailyPath);
        var tool = MemoryTools.Create(_ => t.Path, _ => db).First(x => x.Name == "memory_usage");
        var ctx = new ToolContext { UserId = "u1", WorkspaceRoot = t.Path, RunDir = t.Path };

        var profile = await tool.ExecuteAsync(new JsonObject { ["action"] = "write_profile", ["section"] = "沟通偏好", ["text"] = "改为先给细节" }, ctx, default);
        Assert.False(profile.IsSuccess);
        Assert.Contains("稳定版本", profile.Output);
        var daily = await tool.ExecuteAsync(new JsonObject { ["action"] = "daily", ["text"] = "任务后追加进化记录" }, ctx, default);
        Assert.False(daily.IsSuccess);
        Assert.Contains("稳定版本", daily.Output);
        Assert.Equal(profileBefore, File.ReadAllText(store.ProfilePath("u1")));
        Assert.Equal(dailyBefore, File.ReadAllText(dailyPath));
    }

    [Fact] // 跨会话检索
    public async Task MemorySearch_FindsIndexedMemory()
    {
        using var t = new TempDir(); using var db = new SqliteDb(Path.Combine(t.Path, "u.db"));
        db.Index("memory", "core", "", "核心记忆", "先核验再下结论，结论必须标注来源");
        var tool = MemoryTools.Create(_ => t.Path, _ => db).First(x => x.Name == "memory_search");
        var ctx = new ToolContext { UserId = "u1", WorkspaceRoot = t.Path, RunDir = t.Path };
        var r = await tool.ExecuteAsync(new JsonObject { ["query"] = "核验" }, ctx, default);
        Assert.True(r.IsSuccess);
        Assert.Contains("核心记忆", r.Output);
    }
}

public class M5DeliveryRepairTests
{
    /// <summary>假写入工具：把产物登记进 ctx.Artifacts，模拟真实 write_file 的可交付行为。</summary>
    public sealed class FakeWriter : ITool
    {
        public int Written;
        public string Name => "write_file";
        public string Description => "写入工作区文件";
        public JsonObject Schema => ToolArgs.Schema(new[] { "path" }, ("path", "string", "相对路径"));
        public ToolCategory Category => ToolCategory.WorkspaceWrite;
        public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
        {
            Written++;
            var rel = ToolArgs.Str(a, "path");
            var abs = Path.IsPathRooted(rel) ? rel : Path.Combine(c.WorkspaceRoot, rel);
            c.Artifacts.Add(abs);
            return Task.FromResult(ToolResult.Ok($"已写入 {rel}"));
        }
    }

    /// <summary>假读取工具：收尾阶段允许调用，但不算交付物。</summary>
    public sealed class FakeReader : ITool
    {
        public string Name => "read_file";
        public string Description => "读取工作区文件";
        public JsonObject Schema => ToolArgs.Schema(new[] { "path" }, ("path", "string", "相对路径"));
        public ToolCategory Category => ToolCategory.ReadOnly;
        public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
            => Task.FromResult(ToolResult.Ok("内容"));
    }

    /// <summary>假检索工具：统计调用次数。</summary>
    public sealed class FakeSearch : ITool
    {
        public int Called;
        public string Name => "web_search";
        public string Description => "联网搜索网页";
        public JsonObject Schema => ToolArgs.Schema(new[] { "query" }, ("query", "string", "检索词"));
        public ToolCategory Category => ToolCategory.ReadOnly;
        public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
        { Called++; return Task.FromResult(ToolResult.Ok("搜索结果")); }
    }

    [Fact] // 回归（生产事故）：5 次不同角度的正常检索不得触发强制收尾
    public async Task 多次不同检索_不被强制收尾()
    {
        using var f = new KernelFixture();
        var search = new FakeSearch();
        f.Tools.Add(search);
        f.Instruction = "研究晶圆代工行业";
        string[] qs =
        {
            "global wafer foundry market share revenue Q3 2026 TrendForce TSMC Samsung",
            "2nm GAA node mass production 2026 TSMC N2 Samsung SF2 Intel 18A yield capacity",
            "mature node foundry pricing 2026 28nm 40nm 55nm overcapacity China SMIC utilization",
            "memory price surge squeeze mature node foundry capacity 2026 eDRAM IoT chips cost",
            "2026 foundry capacity utilization eight-inch wafer price increase TSMC 5nm 4nm 90%",
        };
        var i = 0;
        f.Gw.Script = (r, n) => i < qs.Length
            ? FakeGateway.Call("web_search", "{\"query\":\"" + qs[i++] + "\"}", "s" + i)
            : FakeGateway.Text("研究完成，结论如下…");

        var o = await f.Run();
        Assert.Equal(5, search.Called);
        Assert.DoesNotContain(o.Produced, m => m.Content.Contains("反复试探"));
        Assert.DoesNotContain(o.Produced, m => m.Content.Contains("不要再调用取数工具"));
        Assert.Equal(RunStatus.Succeeded, o.Status);
    }

    [Fact] // 交付提示要能照着做：说清缺什么格式、用什么工具补
    public void 交付提示_包含可执行补救()
    {
        using var t = new TempDir();
        var issues = DeliveryAssessment.Issues("研究晶圆代工行业，输出pdf", t.Path, new[] { "research/x.html" });
        Assert.NotEmpty(issues);
        Assert.Contains("PDF", issues[0]);
        Assert.Contains("generate_document", issues[0]);
        Assert.Contains("x.html", issues[0]);   // 告诉模型现在有什么
    }

    [Fact] // 提示词要明确：要求 PDF 就得用 generate_document 生成
    public void 提示词_要求格式时点明生成工具()
    {
        var tools = new ToolSet(new ITool[] { new NamedTool("generate_document", "生成文档") });
        var agent = new AgentDefinition { Name = "a", IsMain = true };
        var p = PromptAssembler.Build(agent, tools, new StubResources(), new PromptInputs { UserText = "输出pdf" });
        Assert.Contains("generate_document", p.System);
        Assert.Contains("不算交付", p.System);
    }

    [Fact] // 收尾阶段也查交付：缺 PDF 时必须把修复指令喂回模型，而不是直接判失败
    public async Task 交付缺PDF_触发一次修复指令并补出产物()
    {
        using var f = new KernelFixture();
        var writer = new FakeWriter();
        f.Tools.Add(writer);
        f.Instruction = "研究晶圆代工行业，输出pdf";
        f.Gw.Script = (r, n) =>
        {
            if (r.Messages.Any(m => m.Role == Role.Tool && m.ToolName == "write_file")) return FakeGateway.Text("已交付 out.pdf");
            if (r.Messages.Any(m => m.Role == Role.User && m.Content.Contains("交付尚未完成")))
                return FakeGateway.Call("write_file", "{\"path\":\"out.pdf\"}");
            return FakeGateway.Text("结论如下…");
        };

        var o = await f.Run();
        Assert.Contains(o.Produced, m => m.Role == Role.User && m.Content.Contains("交付尚未完成"));
        Assert.Contains(o.Produced, m => m.Role == Role.User && m.Content.Contains("generate_document"));
        Assert.Equal(1, writer.Written);
        Assert.Equal(RunStatus.Succeeded, o.Status);
    }

    [Fact] // 收尾阶段不能无限转：只读不写时也要按硬上限收口
    public async Task 收尾阶段只读不写_按硬轮次上限收口()
    {
        using var f = new KernelFixture();
        f.Tools.Add(new FakeReader());
        f.Instruction = "随便看看";
        var n = 0;
        f.Gw.Script = (r, i) => FakeGateway.Call("read_file", $"{{\"path\":\"f{n++}.txt\"}}", "c" + i);

        var task = f.Run();
        var done = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(60)));
        Assert.Same(task, done);           // 不能卡死
        var o = await task;
        Assert.NotEqual(RunStatus.Succeeded, o.Status);
        Assert.True(o.Metrics.ContainsKey("requests"));
        Assert.True((int)o.Metrics["requests"] < 40, $"请求数过多：{o.Metrics["requests"]}");
    }
}

public class M5AcceptanceTests
{
    [Fact] // 空产物 → 验收失败（不是通过）
    public void Acceptance_EmptyArtifact_Fails()
    {
        using var t = new TempDir();
        var empty = Path.Combine(t.Path, "a.pdf");
        File.WriteAllBytes(empty, Array.Empty<byte>());
        var rec = AcceptanceAssessment.Build(new List<string>(), new[] { empty }, "已完成", true);
        Assert.Equal("failed", rec.Status);
        Assert.Contains(rec.Checks, c => !c.Passed && c.Detail.Contains("空文件"));
        Assert.Equal("partial", AcceptanceNames.Of(AcceptanceAssessment.Level(RunStatus.Succeeded, AcceptanceStatus.Failed)));
    }

    [Fact] // 交付检查不过 → 验收失败
    public void Acceptance_Issues_Fail()
    {
        var rec = AcceptanceAssessment.Build(new List<string> { "要求的文件 报告.pdf 未生成" }, Array.Empty<string>(), "做完了", true);
        Assert.Equal("failed", rec.Status);
    }

    [Fact] // 没有要求交付 → not_requested（不等于通过）
    public void Acceptance_NotRequested()
    {
        var rec = AcceptanceAssessment.Build(Array.Empty<string>(), Array.Empty<string>(), "聊了几句", false);
        Assert.Equal("not_requested", rec.Status);
        Assert.Equal("complete", AcceptanceNames.Of(AcceptanceAssessment.Level(RunStatus.Succeeded, AcceptanceStatus.NotRequested)));
        Assert.Equal("undetermined", AcceptanceNames.Of(AcceptanceAssessment.Level(RunStatus.Failed, AcceptanceStatus.NotRequested)));
    }

    [Fact] // 产物哈希变化 → 旧记录失效
    public void Acceptance_HashChange_InvalidatesOldRecord()
    {
        using var t = new TempDir();
        var f = Path.Combine(t.Path, "r.md");
        File.WriteAllText(f, "内容一");
        var rec = AcceptanceAssessment.Build(Array.Empty<string>(), new[] { f }, "已交付", true);
        Assert.Equal("passed", rec.Status);
        Assert.False(AcceptanceAssessment.IsStale(rec, new[] { f }));

        File.WriteAllText(f, "内容二（已改）");
        Assert.True(AcceptanceAssessment.IsStale(rec, new[] { f }));
    }

    [Fact] // 证据强度：有引用=supported；只有摘要=search_excerpt；无引用=unverified
    public void EvidenceAssessment_Classifies()
    {
        var supported = AcceptanceAssessment.EvidenceAssess("结论见 [1] 与 https://example.com/a", Array.Empty<string>());
        Assert.Equal(VerificationStatus.Supported, supported.Status);
        var excerpt = AcceptanceAssessment.EvidenceAssess("根据摘要 [1] 可知增长", Array.Empty<string>());
        Assert.Equal(VerificationStatus.SearchExcerpt, excerpt.Status);
        var none = AcceptanceAssessment.EvidenceAssess("大概是这个意思", Array.Empty<string>());
        Assert.Equal(VerificationStatus.Unverified, none.Status);
        var infer = AcceptanceAssessment.EvidenceAssess("基于 [1] 推断明年翻倍", Array.Empty<string>());
        Assert.Equal(VerificationStatus.Inference, infer.Status);
    }

    [Fact] // 完成门：容忍 ```json 包裹
    public void CompletionGate_ExtractsJson()
    {
        var node = CompletionGate.ExtractJson("```json\n{\"criteria\":[{\"criterion\":\"x\",\"verdict\":\"pass\",\"note\":\"n\"}],\"summary\":\"ok\"}\n```");
        Assert.NotNull(node);
        Assert.Equal("ok", node!["summary"]!.GetValue<string>());
        Assert.Null(CompletionGate.ExtractJson("完全不是 JSON"));
    }
}

public class M5BudgetTests
{
    [Fact] // 预留 / 结算 / 未知消耗
    public void Budget_ReserveSettle_AndUnknown()
    {
        using var t = new TempDir();
        var b = new TaskTreeBudget(t.Path);
        b.SetCap("s1", 1000);
        var (ok, id, snap, _) = b.Reserve("s1", 400);
        Assert.True(ok);
        Assert.Equal(400, snap.Reserved);
        Assert.Equal(600, snap.Available);

        b.Settle("s1", id, 400, 350);
        var s2 = b.Snapshot("s1");
        Assert.Equal(350, s2.Settled);
        Assert.Equal(0, s2.Reserved);

        // usage 缺失 → 记为未知消耗，不能当零
        var (ok2, id2, _, _) = b.Reserve("s1", 200);
        Assert.True(ok2);
        b.Settle("s1", id2, 200, null);
        var s3 = b.Snapshot("s1");
        Assert.Equal(200, s3.Unknown);
        // 未知消耗与已结算二选一记账：同一笔不能再重复计入 Settled（否则 Committed 翻倍、提前 fail-closed）
        Assert.Equal(350, s3.Settled);
        // 但总额不变：已结算 350 + 未知 200 = 550
        Assert.Equal(550, s3.Committed);
    }

    [Fact] // 预算不足 → 拒绝发出（fail-closed）
    public void Budget_Exhausted_RefusesReservation()
    {
        using var t = new TempDir();
        var b = new TaskTreeBudget(t.Path);
        b.SetCap("s2", 1000);
        var (ok, _, _, reason) = b.Reserve("s2", 2000);
        Assert.False(ok);
        Assert.Contains("预算不足", reason);
    }

    [Fact] // 崩溃恢复：在途预留转待核对，不直接释放
    public void Budget_Recover_KeepsPending()
    {
        using var t = new TempDir();
        var b = new TaskTreeBudget(t.Path);
        b.SetCap("s3", 1000);
        b.Reserve("s3", 300);
        Assert.Equal(300, b.Snapshot("s3").Reserved);

        b.Recover("s3");
        var snap = b.Snapshot("s3");
        Assert.Equal(0, snap.Reserved);
        Assert.Equal(300, snap.Unknown);          // 仍然占着额度，没有被释放

        var ledger = b.Load("s3");
        Assert.Single(ledger.Pending);
        Assert.Equal(300, ledger.Pending[0].Estimate);
    }

    [Fact] // 80% 提醒一次 / 90% 停新增子任务
    public void Budget_Thresholds()
    {
        using var t = new TempDir();
        var b = new TaskTreeBudget(t.Path);
        b.SetCap("s4", 1000);
        var (ok, id, snap, _) = b.Reserve("s4", 950);
        Assert.True(ok);
        Assert.True(snap.ShouldRemind);
        Assert.True(snap.BlockSubtasks);
        b.MarkReminded("s4");
        Assert.False(b.Snapshot("s4").ShouldRemind);   // 只提醒一次
        b.Settle("s4", id, 950, 950);
        Assert.Equal(950, b.Snapshot("s4").Settled);
        Assert.True(b.Snapshot("s4").BlockSubtasks);    // 已用掉 95%，仍然禁止新增子任务
    }

    [Fact] // 收尾保留额：默认 10%
    public void Budget_WrapReserve_IsTenPercent()
    {
        using var t = new TempDir();
        var b = new TaskTreeBudget(t.Path);
        b.SetCap("s5", 1000);
        Assert.Equal(100, b.Snapshot("s5").WrapReserve);
    }
}
