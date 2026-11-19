using Xunit;
using YGServer.Infrastructure;
using YGServer.Kernel;

namespace YGServer.Tests;

/// <summary>
/// 一页纸质量闸门（0.15.0）的验收测试。
///
/// 背景：YGServer 产出的一页纸「结构对、内容薄」——可见正文只有 2375 字符，
/// 核心竞争力六条每条只有一句概括（最短 14 字）；而瑶光的样例是 4247 字符、
/// 六条每条最短 41 字。根因有三：
/// ① 规范库里同时存在两份同名同 scope 的一页纸内容规范（内置旧版 N-01 带「全页 ≤950 字、
///    每条 ≤18 字」的字数预算，模型检索命中它就按旧尺度写）；
/// ② 提示装配不列 Agent 绑定的规范清单，模型不知道该读哪几篇；
/// ③ 验收闸门形同虚设 —— `pdf.text.min_chars` 在交付物没有 PDF 时直接返回 unknown，
///    等于「只交 HTML 就能绕过字数下限」。
///
/// 本测试钉住：
/// ① 字数闸门对 HTML 同样生效（不再 unknown）；
/// ② 「每条必须有论据」的新闸门：稀薄产出被拦、充实产出不误伤；
/// ③ 提示装配里出现绑定规范清单（含编号、名称、摘要）。
/// </summary>
public sealed class OnepagerQualityGateTests
{
    const string RichOnepager = """
    <!DOCTYPE html><html><head><style>.x{font-size:8px}</style></head><body>
    <div class="sec"><div class="st"><b>二、核心竞争力</b></div>
      <ol>
        <li>技术体系源自中科院上海微系统所，1978 年做出国内第一块双极型集成电路</li>
        <li>研发—孵化—资本—产业四板块自循环，孵化出沪硅产业、芯原股份等上市公司</li>
        <li>控股 12 吋功率＋封测一体化基地，补齐从 8 吋到 12 吋的代差</li>
        <li>沪（化合物代工、先进封装）＋渝（12 吋硅基功率）双基地构成超越摩尔矩阵</li>
        <li>股东含 AIC、国家级基金与地方国资，兼具债转股背景与产业协同</li>
        <li>设计成果可在自有产线落地，缩短客户导入与量产周期</li>
      </ol>
    </div></body></html>
    """;

    const string ThinOnepager = """
    <!DOCTYPE html><html><head><style>.x{font-size:8px}</style></head><body>
    <div class="sec"><div class="st"><b>二、核心竞争力</b></div>
      <ol>
        <li>星地全链路总体设计与在轨运控能力</li>
        <li>31 专利/28 软著，依托空天院转化</li>
        <li>持有 10 项许可（卫星通信、遥感服务）</li>
        <li>星座自主运营＋数据服务全链条</li>
        <li>济南＋合肥双基地、海南应用节点</li>
        <li>客户与场景绑定，保险授信增信</li>
      </ol>
    </div></body></html>
    """;

    /// <summary>跨平台定位仓库里的 resources 目录（从测试程序集目录向上找）。</summary>
    static string ResourcesRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !Directory.Exists(Path.Combine(d.FullName, "resources", "agents"))) d = d.Parent;
        return Path.Combine(d!.FullName, "resources");
    }

    static string StdPath(string id) => Path.Combine(ResourcesRoot(), "standards", "N", id + ".md");

    static IReadOnlyList<CheckItem> Checks()
        => CheckSpec.Parse(File.ReadAllText(StdPath("N-12")));

    static DeliveryCheckResult? Find(IReadOnlyList<DeliveryCheckResult> results, string key)
        => results.FirstOrDefault(r => r.Key == key);

    /// <summary>只有 HTML、没有 PDF 时，字数闸门必须**判**（不是 unknown 放行）。</summary>
    [Fact]
    public void 字数闸门_只有HTML也必须判_不能unknown放行()
    {
        var items = Checks();
        var minChars = items.First(i => i.Key == "html.text.min_chars");
        var rich = Path.Combine(Path.GetTempPath(), "rich-" + Guid.NewGuid().ToString("N") + ".html");
        var thin = Path.Combine(Path.GetTempPath(), "thin-" + Guid.NewGuid().ToString("N") + ".html");
        File.WriteAllText(rich, RichOnepager);
        File.WriteAllText(thin, ThinOnepager);
        try
        {
            var rep = DeliveryChecker.Check(new[] { rich }, new[] { minChars });
            var r = Find(rep.Results, "html.text.min_chars");
            Assert.NotNull(r);
            Assert.NotEqual("unknown", r!.Verdict);       // 关键：不再是 unknown

            var rep2 = DeliveryChecker.Check(new[] { thin }, new[] { minChars });
            var r2 = Find(rep2.Results, "html.text.min_chars");
            Assert.NotNull(r2);
            Assert.NotEqual("unknown", r2!.Verdict);
        }
        finally { File.Delete(rich); File.Delete(thin); }
    }

    /// <summary>上限闸门：超量产出（对照瑶光判例 4796 字符溢出一页）必须被拦并给压缩指引；合规区间放行。</summary>
    [Fact]
    public void 字数上限闸门_超量拦截_合规放行_且N12已声明()
    {
        var items = Checks();
        // N-12 机器校验项必须声明上限（规范即验收：改规范即改闸门）
        var maxItem = items.FirstOrDefault(i => i.Key == "html.text.max_chars");
        Assert.NotNull(maxItem);
        // 上限值校准（1.0.12 收紧 4300 → 4000）：
        // 原先按**瑶光 macOS + 苹方**实测的 3982–4020 标定，但字体度量随平台不同 ——
        // Windows 雅黑字面宽约 35%。本机（Windows + 雅黑）实测：4212 字符（含 875 字页脚）**排成 2 页**，
        // 3840 字符（含 500 字页脚）**排进 1 页** → 上限定 4000 才能拦住「字数达标但仍溢出」。
        Assert.Equal("4000", maxItem!.Value);

        var overflow = Path.Combine(Path.GetTempPath(), "overflow-" + Guid.NewGuid().ToString("N") + ".html");
        var fit = Path.Combine(Path.GetTempPath(), "fit-" + Guid.NewGuid().ToString("N") + ".html");
        // 超量：4600 个非空白可见字符（对照 YGServer 超量样本 5542 的拦截线）
        File.WriteAllText(overflow, "<html><body>" + new string('研', 4600) + "</body></html>");
        // 合规：3000 个字符
        File.WriteAllText(fit, "<html><body>" + new string('研', 3000) + "</body></html>");
        try
        {
            var rep = DeliveryChecker.Check(new[] { overflow }, new[] { maxItem });
            var r = Find(rep.Results, "html.text.max_chars");
            Assert.NotNull(r);
            Assert.Equal("fail", r!.Verdict);
            Assert.Contains("压缩", r.Detail);

            var rep2 = DeliveryChecker.Check(new[] { fit }, new[] { maxItem });
            var r2 = Find(rep2.Results, "html.text.max_chars");
            Assert.NotNull(r2);
            Assert.Equal("pass", r2!.Verdict);
        }
        finally { File.Delete(overflow); File.Delete(fit); }
    }

    /// <summary>「每条必须有论据」：稀薄产出被拦，充实产出放行。</summary>
    [Fact]
    public void 核心竞争力每条下限_稀薄产出被拦_充实产出放行()
    {
        var items = Checks();
        var item = items.FirstOrDefault(i => i.Key == "html.text.section_item_min_chars");
        Assert.NotNull(item);                              // N-12 必须声明这条校验
        Assert.Contains("二、核心竞争力", item!.Value);

        var rich = Path.Combine(Path.GetTempPath(), "rich-" + Guid.NewGuid().ToString("N") + ".html");
        var thin = Path.Combine(Path.GetTempPath(), "thin-" + Guid.NewGuid().ToString("N") + ".html");
        File.WriteAllText(rich, RichOnepager);
        File.WriteAllText(thin, ThinOnepager);
        try
        {
            var okResult = Find(DeliveryChecker.Check(new[] { rich }, new[] { item }).Results, item.Key);
            Assert.Equal("pass", okResult!.Verdict);

            var badResult = Find(DeliveryChecker.Check(new[] { thin }, new[] { item }).Results, item.Key);
            Assert.Equal("fail", badResult!.Verdict);
        }
        finally { File.Delete(rich); File.Delete(thin); }
    }

    /// <summary>找不到小节时如实报 unknown，不误判为失败。</summary>
    [Fact]
    public void 找不到小节_如实报unknown_不误判()
    {
        var items = Checks();
        var item = items.First(i => i.Key == "html.text.section_item_min_chars");
        var p = Path.Combine(Path.GetTempPath(), "none-" + Guid.NewGuid().ToString("N") + ".html");
        File.WriteAllText(p, "<html><body><p>没有这一节</p></body></html>");
        try
        {
            var r = Find(DeliveryChecker.Check(new[] { p }, new[] { item }).Results, item.Key);
            Assert.Equal("unknown", r!.Verdict);
        }
        finally { File.Delete(p); }
    }

    /// <summary>N-01 不得再带「全页 ≤950 字」这类字数预算 —— 那正是模型写稀薄的根因。</summary>
    [Fact]
    public void N01_不再带旧字数预算_N12_不再与之同名()
    {
        var n01 = File.ReadAllText(StdPath("N-01"));
        var n12 = File.ReadAllText(StdPath("N-12"));
        Assert.DoesNotContain("950", n01);
        Assert.DoesNotContain("≤18 字", n01);
        Assert.DoesNotContain("≤20 字", n01);
        // 两份规范不得同名 —— 同名 + 同 scope 会让检索命中旧的那份
        var name01 = n01.Split('\n').First(l => l.StartsWith("name:"))["name:".Length..].Trim();
        var name12 = n12.Split('\n').First(l => l.StartsWith("name:"))["name:".Length..].Trim();
        Assert.NotEqual(name01, name12);
    }

    // ---------- 提示装配：必须列出绑定规范清单（与瑶光同构） ----------

    sealed class FakeStdTool : ITool
    {
        public string Name => "read_standard";
        public string Description => "读规范正文";
        public System.Text.Json.Nodes.JsonObject Schema => new();
        public ToolCategory Category => ToolCategory.ReadOnly;
        public Task<ToolResult> ExecuteAsync(System.Text.Json.Nodes.JsonObject args, ToolContext ctx, CancellationToken ct)
            => Task.FromResult(ToolResult.Ok(""));
    }

    /// <summary>
    /// 提示里必须出现【绑定规范（仅摘要）】并列出编号 + 名称 + 摘要 ——
    /// 模型不知道绑定里有哪几篇规范，就只会去「检索」，于是命中同名的旧版规范。
    /// </summary>
    [Fact]
    public void 提示装配_列出绑定规范清单()
    {
        var resources = new FileResources(ResourcesRoot());
        var agent = new AgentDefinition
        {
            Name = "单页摘要师",
            StandardIds = new List<string> { "N-12", "F-06" },
        };
        var tools = new ToolSet(new ITool[] { new FakeStdTool() });
        var prompt = PromptAssembler.Build(agent, tools, resources, new PromptInputs { UserText = "给中科卫星出一页纸" });

        Assert.Contains("绑定规范", prompt.System);
        Assert.Contains("N-12", prompt.System);
        Assert.Contains("F-06", prompt.System);
        // 必须要求读整版条款（摘要不等于正文）
        Assert.Contains("整版条款", prompt.System);
    }

    // ---------- 溢页：系统必须在当场就告诉模型 ----------

    /// <summary>PDF 页数不合规时，失败信息要带**可执行的压缩指引**（不只是"2 页 vs 1 页"）。</summary>
    [Fact]
    public void 溢页失败信息_必须带压缩指引()
    {
        var items = Checks();
        var item = items.FirstOrDefault(i => i.Key == "pdf.pages");
        Assert.NotNull(item);
        Assert.Equal("1", item!.Value);

        // 造一个两页的假 PDF（/Count 2），看校验器怎么报
        var p = Path.Combine(Path.GetTempPath(), "two-" + Guid.NewGuid().ToString("N") + ".pdf");
        File.WriteAllText(p, "%PDF-1.4\n1 0 obj<</Type /Pages /Count 2 /Kids[]>>endobj\n%%EOF");
        try
        {
            var r = Find(DeliveryChecker.Check(new[] { p }, new[] { item }).Results, "pdf.pages");
            Assert.Equal("fail", r!.Verdict);
            Assert.Contains("压缩", r.Detail);      // 给出压缩动作
            Assert.Contains("保留", r.Detail);      // 给出不能删的部分
        }
        finally { File.Delete(p); }
    }

    /// <summary>修复轮上限提到 2：压缩 → 重排 → 重新导出需要不止一次机会。</summary>
    [Fact]
    public void 交付修复轮_至少两次()
    {
        Assert.True(YGServer.Kernel.AgentRunner.MaxDeliveryRepairs >= 2);
    }

    /// <summary>规范必须写明「单页优先于字数」并给出压缩顺序。</summary>
    [Fact]
    public void 规范_写明单页优先于字数与压缩顺序()
    {
        var n12 = File.ReadAllText(StdPath("N-12"));
        Assert.Contains("单页是硬约束", n12);
        Assert.Contains("压缩顺序", n12);
        var f06 = File.ReadAllText(Path.Combine(ResourcesRoot(), "standards", "F", "F-06.md"));
        Assert.Contains("实际页数为准", f06);
    }
}
