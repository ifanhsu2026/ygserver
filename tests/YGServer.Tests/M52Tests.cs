using System.Text;
using System.Text.Json.Nodes;
using YGServer.Infrastructure;
using YGServer.Kernel;
using YGServer.Projects;

namespace YGServer.Tests;

/// <summary>
/// M5.2 批次回归测试（0.5.2）。
///
/// 背景：真实模型端到端复验（0.5.1 线上事故复跑）暴露了三个问题——
/// ① 产物明明在磁盘上，验收记录却判「产物不存在」（相对路径按进程 CWD 解析）；
/// ② 检索命中片段里根本没有命中词（只截了命中之前的文本），模型无法判断相关性；
/// ③ 子 Agent 预算耗尽时不产出总结，父 Agent 只拿到一句「没有产出」，只能从头再来。
/// </summary>
public class M52Tests
{
    // ===== ① 验收产物路径解析 =====

    [Fact] // 产物清单存的是相对工作区根的路径，必须按工作区根解析
    public void 验收_相对产物路径按工作区根解析_存在性通过()
    {
        using var t = new TempDir();
        var ws = t.Sub("ws");
        File.WriteAllText(Path.Combine(ws, "报告.pdf"), "%PDF-1.4 fake");
        Directory.CreateDirectory(Path.Combine(ws, "research"));
        File.WriteAllText(Path.Combine(ws, "research", "检索.md"), "# 检索");

        var rec = AcceptanceAssessment.Build(
            new List<string>(),
            new[] { "报告.pdf", "research/检索.md" },
            "已交付 报告.pdf 与 research/检索.md",
            requested: true,
            workspaceRoot: ws);

        Assert.Equal("passed", rec.Status);
        Assert.All(rec.Checks, c => Assert.True(c.Passed, $"{c.Name}: {c.Detail}"));
        Assert.True(rec.ArtifactHashes.ContainsKey("报告.pdf"));
        Assert.True(rec.ArtifactHashes.ContainsKey("research/检索.md"));
    }

    [Fact] // 不给工作区根时退回原行为（路径存在性失败要说清解析到哪）
    public void 验收_缺工作区根时如实报不存在()
    {
        var rec = AcceptanceAssessment.Build(new List<string>(), new[] { "报告.pdf" }, "x", requested: true);
        Assert.Equal("failed", rec.Status);
        Assert.Contains("产物不存在", rec.Checks[0].Detail);
    }

    [Fact] // 产物被覆盖后，旧的那次「通过」必须失效
    public void 验收_产物被改动后旧记录失效()
    {
        using var t = new TempDir();
        var ws = t.Sub("ws");
        var f = Path.Combine(ws, "r.pdf");
        File.WriteAllText(f, "a");
        var rec = AcceptanceAssessment.Build(new List<string>(), new[] { "r.pdf" }, "x", true, ws);
        Assert.False(AcceptanceAssessment.IsStale(rec, new[] { "r.pdf" }, ws));
        File.WriteAllText(f, "bb");
        Assert.True(AcceptanceAssessment.IsStale(rec, new[] { "r.pdf" }, ws));
    }

    // ===== ② 命中片段以命中词为中心 =====

    private static string BuildTableText()
    {
        var sb = new StringBuilder();
        for (int i = 0; i < 200; i++) sb.AppendLine($"填充行{i}：无关内容占位");
        sb.AppendLine("企业名单\t登记名单\t类别\t级次\t隶属集体");
        sb.AppendLine("蜀道四川股权投资基金管理有限公司\t蜀道四川股权投资基金管理有限公司\t控股\t三级\t蜀道资本集团");
        sb.AppendLine("成都铁农股权投资基金管理有限公司\t成都铁农股权投资基金管理有限公司\t全资\t四级\t铁投集团");
        return sb.ToString();
    }

    [Fact] // 命中片段必须包含命中词本身，以及命中之后的列（级次就在右边）
    public void 命中片段_包含命中词与其右侧文本()
    {
        var text = BuildTableText();
        var locs = TextLocator.Locate(text, "蜀道四川股权投资基金管理有限公司", 3);
        Assert.NotEmpty(locs);
        var s = TextLocator.Format(locs[0], 240);
        Assert.Contains("蜀道四川股权投资基金管理有限公司", s);   // 命中词必须可见
        Assert.Contains("三级", s);                                // 命中右侧的列必须可见
    }

    [Fact] // 片段里要把命中词标出来，模型才能一眼定位
    public void 命中片段_标出命中词()
    {
        var text = BuildTableText();
        var loc = TextLocator.Locate(text, "蜀道四川股权投资基金管理有限公司", 1)[0];
        var s = TextLocator.Format(loc, 240);
        Assert.Contains("【蜀道四川股权投资基金管理有限公司】", s);
    }

    [Fact] // 整行 = 一条记录：表格类资料靠它回答「属于几级公司」
    public void 命中整行_返回命中所在整行()
    {
        var text = BuildTableText();
        var off = text.IndexOf("蜀道四川股权投资基金管理有限公司");
        var line = TextLocator.LineAt(text, off);
        Assert.Contains("蜀道四川股权投资基金管理有限公司", line);
        Assert.Contains("三级", line);
        Assert.Contains("蜀道资本集团", line);
    }

    [Fact] // read_material(query=…) 要给整行 + 表头参考，否则模型不知道第几列是什么
    public async Task 读资料_按检索词直读时返回命中整行与表头参考()
    {
        using var t = new TempDir();
        using var db = new SqliteDb(Path.Combine(t.Path, "u.db"));
        var svc = new ProjectService(db, db, Path.Combine(t.Path, "mat"), new MaterialExtractor());
        var p = svc.Create(new Project { Name = "汉骅半导体" }, "user:1");
        var m = new Material { ProjectId = p.Id, Title = "产权结构汇总表", FileName = "产权结构汇总表.xlsx", RelPath = "x.xlsx" };
        svc.Save(ProjectService.CMaterial, m, "user:1");
        db.Put("mattext", m.Id, new MaterialText { Text = BuildTableText() }, p.Id, null, null);

        var tool = ProjectTools.Create(new UserScope(_ => svc)).First(x => x.Name == "read_material");
        var ctx = new ToolContext { UserId = "user:1", ProjectId = p.Id, WorkspaceRoot = t.Path, RunDir = t.Path };
        var res = await tool.ExecuteAsync(
            new JsonObject { ["material_id"] = m.Id, ["query"] = "蜀道四川股权投资基金管理有限公司" },
            ctx, default);

        Assert.True(res.IsSuccess, res.Output);
        Assert.Contains("命中行", res.Output);
        Assert.Contains("三级", res.Output);       // 整行里的级次
        Assert.Contains("列名参考", res.Output);   // 表头参考
        Assert.Contains("级次", res.Output);        // 表头里的列名
    }

    // ===== ③ 子 Agent 预算与部分证据 =====

    [Fact] // 建子 Agent 的回执要告诉父 Agent 预算，否则父 Agent 会派一个做不完的任务
    public async Task 建子Agent_回执里带迭代预算与范围提醒()
    {
        var agents = new StubAgents();
        var main = new AgentDefinition { Name = "总管", IsMain = true, Status = "published", EnabledToolIds = new List<string> { "read_file" } };
        var ctx = new ToolContext
        {
            UserId = "u", WorkspaceRoot = Path.GetTempPath(), RunDir = Path.GetTempPath(),
            Agent = main, Tools = new ToolSet(new ITool[] { new EchoTool() }),
            Options = new RunOptions { MaxIterations = 16 },
        };
        var tool = KernelTools.Create(new StubResources(), agents).First(x => x.Name == "create_sub_agent");
        var res = await tool.ExecuteAsync(new JsonObject { ["name"] = "产权级次检索员", ["mission"] = "找级次" }, ctx, default);

        Assert.True(res.IsSuccess, res.Output);
        Assert.Contains("16 轮工具调用", res.Output);
        Assert.Contains("read_material", res.Output);   // 教它用对的取数方式
    }

    [Fact] // 占位输出识别：子 Agent 的空产出不能被当成成功
    public void 占位输出_子Agent空产出算失败()
    {
        Assert.True(PlaceholderDetector.LooksLikeFailure("（子 Agent 无输出）"));
        Assert.True(PlaceholderDetector.LooksLikeFailure(""));
        Assert.False(PlaceholderDetector.LooksLikeFailure("已找到三级蜀道四川股权投资基金管理有限公司"));
    }

    // ===== ④ 换词刷屏阈值：正常的多角度研究不能被当成空转 =====

    [Fact] // 一次正经的行业研究要铺 10~12 个检索角度——不能在这个量级上强制收尾
    public void 换词刷屏_十二个不同检索词不被判空转()
    {
        string[] qs =
        {
            "晶圆代工 市场份额 2026", "台积电 三星 产能 布局", "先进制程 2nm 良率 爬坡", "成熟制程 涨价 2026",
            "八英寸 产能 利用率", "存储 涨价 挤压 代工", "光刻机 出口管制 影响", "碳化硅 第三代 半导体",
            "功率半导体 车规 需求", "封测 产能 集中度", "EDA 国产 替代 进展", "设备 材料 国产化 份额",
        };
        var d = new SemanticLoopDetector();
        foreach (var q in qs) Assert.Null(d.Record("web_search", $"{{\"query\":\"{q}\"}}"));
    }

    [Fact] // 但极端刷屏（20 个不同检索词 + 24 次以上调用）仍要拦住
    public void 换词刷屏_二十四次调用二十个不同检索词判空转()
    {
        string[] qs =
        {
            "石油", "天然气", "航运", "港口", "机场", "铁路", "电网", "橡胶", "稀土", "硅料", "面板", "光伏",
            "煤炭", "钢铁", "水泥", "玻璃", "造纸", "化肥", "农药", "种子", "养殖", "水产", "食品", "饮料",
        };
        var d = new SemanticLoopDetector();
        LoopVerdict? hit = null;
        foreach (var q in qs) { hit = d.Record("web_search", $"{{\"query\":\"{q}\"}}"); if (hit != null) break; }
        Assert.NotNull(hit);
        Assert.Equal("query_spam", hit!.Reason);
    }

    [Fact] // 交付了文件却一句话没有 → 必须给用户一个收尾说明，不能留空白
    public async Task 交付了文件但没有结论文本_补一句交付说明()
    {
        using var f = new KernelFixture();
        // 写文件后模型只输出思考、没有正文（收尾预算用尽的典型形态）
        var w = new WriterTool();
        f.Tools.Add(w);
        f.Instruction = "输出一份说明";
        f.Gw.Script = (r, n) => n == 1
            ? FakeGateway.Call("write_file", "{\"path\":\"说明.md\",\"content\":\"内容\"}", "c1")
            : FakeGateway.Text("", "stop");

        var o = await f.Run();
        Assert.Contains("说明.md", o.FinalText);
        Assert.Contains("已交付", o.FinalText);
        Assert.Contains(o.Produced, m => m.Role == Role.Assistant && m.Content.Contains("已交付"));
    }

    /// <summary>假写入工具：登记产物，模拟真实 write_file。</summary>
    public sealed class WriterTool : ITool
    {
        public string Name => "write_file";
        public string Description => "写文件";
        public JsonObject Schema => ToolArgs.Schema(new[] { "path" }, ("path", "string", "路径"));
        public ToolCategory Category => ToolCategory.WorkspaceWrite;
        public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
        {
            var rel = ToolArgs.Str(a, "path");
            var full = Path.Combine(c.WorkspaceRoot, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, "内容");
            if (!c.Artifacts.Contains(rel)) c.Artifacts.Add(rel);
            return Task.FromResult(ToolResult.Ok("已写入"));
        }
    }

    // ===== ⑤ 模型端点不可用时用已获取材料自动收尾 =====

    [Fact] // 模型服务彻底失败：不能只留一句报错，前面查到的资料要交回
    public async Task 模型端点失败_用已获取材料收尾()
    {
        using var f = new KernelFixture();
        f.Tools.Add(new WriterTool());
        f.Instruction = "输出一份说明";
        var calls = 0;
        f.Gw.Script = (r, n) =>
        {
            calls++;
            if (calls == 1) return FakeGateway.Call("write_file", "{\"path\":\"说明.md\",\"content\":\"内容\"}", "c1");
            throw new ModelException(ErrorClass.Network, "连接被重置", retryable: true);
        };

        var o = await f.Run();
        Assert.NotEqual(RunStatus.Succeeded, o.Status);
        Assert.Equal("Network", o.ErrorClass);
        Assert.Contains("说明.md", o.FinalText);          // 已落盘的产物
        Assert.Contains("已执行 1 次工具调用", o.FinalText); // 工具调用概览
        Assert.Contains(o.Produced, m => m.Role == Role.Assistant && m.Content.Contains("已经获取到"));  // 用户看得见
        Assert.Contains(f.Events, e => e.Type == "message.delta" && e.Data?.ToString()?.Contains("已经获取到") == true);
    }

    [Fact] // 一点材料都没拿到时不要硬凑总结，保持原有失败语义
    public void 材料收尾_没有材料时返回空()
    {
        Assert.Equal("", PartialSummary.Build(Array.Empty<ChatMessage>(), Array.Empty<string>(), "Network：断了"));
    }

    [Fact] // 材料收尾要说清「已拿到什么」和「没核实什么」
    public void 材料收尾_列出工具概览与产物()
    {
        var msgs = new List<ChatMessage>
        {
            new(Role.Assistant, "我先查一下") { ToolCalls = new List<ToolCall> { new("c1", "web_search", "{}") } },
            new(Role.Tool, "命中 1：晶圆代工 2026 营收 966 亿美元") { ToolName = "web_search" },
        };
        var s = PartialSummary.Build(msgs, new[] { "报告.pdf" }, "Timeout：超时");
        Assert.Contains("web_search×1", s);
        Assert.Contains("966 亿美元", s);
        Assert.Contains("报告.pdf", s);
        Assert.Contains("未核实", s);
    }
}
