using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using YGServer.Infrastructure;
using YGServer.Kernel;

namespace YGServer.Tests;

/// <summary>M3 批次回归测试：规范 / 技能 / Soul / 组合 四库体系 + 机器校验项 + 提示词装配。</summary>
public sealed class M3Tests
{
    /// <summary>定位仓库里的 resources 目录。</summary>
    static string ResourcesRoot()
    {
        var dir = AppContext.BaseDirectory;
        for (int i = 0; i < 10 && dir != null; i++)
        {
            var p = Path.Combine(dir, "resources");
            if (Directory.Exists(Path.Combine(p, "standards")) && Directory.Exists(Path.Combine(p, "skills"))) return p;
            dir = Path.GetDirectoryName(dir);
        }
        throw new InvalidOperationException("找不到 resources 目录");
    }

    static FileResources Res() => new(ResourcesRoot());

    // ===== 机器校验项解析 =====

    [Fact]
    public void CheckSpec_解析机器校验项段()
    {
        var body = "# 规范\n\n正文内容。\n\n## 六、机器校验项\n验收只检查本节列出的项，改这里即改验收标准。\npdf.pages = 1\npdf.size = A4\npdf.required = 七、风险与应对\n";
        var items = CheckSpec.Parse(body);
        Assert.Equal(3, items.Count);
        Assert.Equal(new CheckItem("pdf.pages", "1"), items[0]);
        Assert.Equal(new CheckItem("pdf.size", "A4"), items[1]);
        Assert.Equal(new CheckItem("pdf.required", "七、风险与应对"), items[2]);
    }

    [Fact]
    public void CheckSpec_下一个标题即结束不吞后文()
    {
        var body = "## 机器校验项\npdf.pages = 1\n\n## 七、其它\npdf.size = A4\n";
        var items = CheckSpec.Parse(body);
        Assert.Single(items);
        Assert.Equal("pdf.pages", items[0].Key);
    }

    [Fact]
    public void CheckSpec_白名单外的键忽略且说明文字不算校验项()
    {
        var body = "## 机器校验项\n验收只检查本节列出的项，改这里即改验收标准。\npdf.hacked = 1\ndoc.contains = 风险\n";
        var items = CheckSpec.Parse(body);
        Assert.Single(items);
        Assert.Equal("doc.contains", items[0].Key);
    }

    [Fact]
    public void CheckSpec_无该段时返回空()
    {
        Assert.Empty(CheckSpec.Parse("普通正文，没有校验项段。"));
        Assert.Empty(CheckSpec.Parse(""));
    }

    // ===== frontmatter =====

    [Fact]
    public void Frontmatter_剥离且支持数组与嵌套对象()
    {
        var text = "---\nid: G-01\nname: 问题界定\ntags: a, b\nsources:\n  - G-02\n  - G-03\nmeta:\n  kind: method\n  level: 1\n---\n正文第一行\n正文第二行";
        var fm = FrontmatterDocParser.Parse(text);
        Assert.Equal("G-01", fm.Get("id"));
        Assert.Equal("问题界定", fm.Get("name"));
        Assert.Equal(new[] { "a", "b" }, fm.Lists["tags"].ToArray());
        Assert.Equal(new[] { "G-02", "G-03" }, fm.Lists["sources"].ToArray());
        Assert.Equal("method", fm.Objects["meta"]["kind"]);
        Assert.Equal("1", fm.Objects["meta"]["level"]);
        Assert.StartsWith("正文第一行", fm.Body.Trim());
        Assert.DoesNotContain("id: G-01", fm.Body);
    }

    [Fact]
    public void Frontmatter_未闭合时不剥离整份当正文()
    {
        var text = "---\nid: X\n没有闭合分隔线\n正文";
        var fm = FrontmatterDocParser.Parse(text);
        Assert.Equal(text, fm.Body);
        Assert.Empty(fm.Values);
    }

    [Fact]
    public void Frontmatter_正文里的分隔线不误剥离()
    {
        var text = "第一段\n\n---\n\n第二段";
        var fm = FrontmatterDocParser.Parse(text);
        Assert.Equal(text, fm.Body);
    }

    // ===== 资源库加载 =====

    [Fact]
    public void 资源库_四库齐全()
    {
        var res = Res();
        Assert.Equal(26, res.AllStandards.Count);
        // 42 条元方法（编号形如 G-01）+ 用户自定义技能目录里的额外条目
        var meta = res.AllSkills.Count(s => System.Text.RegularExpressions.Regex.IsMatch(s.Id, @"^[A-Z]-\d+$"));
        Assert.Equal(42, meta);
        Assert.True(res.AllSkills.Count >= meta);
        Assert.Equal(9, res.Combinations.Count);
        Assert.Equal(5, res.SubLibraries.Count);
        Assert.Equal(20, res.Souls.Count);
    }

    [Fact]
    public void 资源库_子库提问文案齐全()
    {
        var res = Res();
        foreach (var s in res.SubLibraries)
        {
            Assert.False(string.IsNullOrWhiteSpace(s.Name));
            Assert.False(string.IsNullOrWhiteSpace(s.Query));
            Assert.False(string.IsNullOrWhiteSpace(res.SubLibraryBody(s.Prefix)));
        }
        Assert.Contains("改了它，说的东西会变吗？", res.SubLibraries.First(s => s.Prefix == "N").Query);
    }

    [Fact]
    public void 资源库_组合引用的方法与规范都存在()
    {
        var res = Res();
        var skills = res.AllSkills.Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var stds = res.AllStandards.Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var c in res.Combinations)
        {
            foreach (var m in c.Methods) Assert.True(skills.Contains(m), $"组合 {c.Code} 引用了不存在的技能 {m}");
            foreach (var s in c.Standards) Assert.True(stds.Contains(s), $"组合 {c.Code} 引用了不存在的规范 {s}");
        }
    }

    [Fact]
    public void 资源库_正文不含frontmatter污染()
    {
        var res = Res();
        foreach (var s in res.AllSkills) Assert.False(s.Body.StartsWith("---"), $"技能 {s.Id} 正文仍带 frontmatter");
        foreach (var s in res.AllStandards) Assert.False(s.Body.StartsWith("---"), $"规范 {s.Id} 正文仍带 frontmatter");
        Assert.DoesNotContain("name: ", res.AllSkills[0].Body);
    }

    [Fact]
    public void 资源库_规范机器校验项可解析且绑定规范有校验项()
    {
        var res = Res();
        var withChecks = res.AllStandards.Where(s => s.Checks.Count > 0).Select(s => s.Id).ToHashSet();
        Assert.Contains("F-06", withChecks);   // 原版三行
        Assert.Contains("F-01", withChecks);
        var f06 = res.AllStandards.First(s => s.Id == "F-06");
        Assert.Contains(f06.Checks, c => c.Key == "pdf.pages" && c.Value == "1");
        Assert.Contains(f06.Checks, c => c.Key == "pdf.size" && c.Value == "A4");
    }

    [Fact]
    public void 资源库_技能关联方法只引用存在的编号()
    {
        var res = Res();
        var ids = res.AllSkills.Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var s in res.AllSkills)
        {
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(s.Body, @"(?m)^> 关联方法：(.+)$"))
                foreach (var x in m.Groups[1].Value.Split('、'))
                {
                    var t = x.Trim();
                    if (t.Length == 0) continue;
                    Assert.True(ids.Contains(t), $"技能 {s.Id} 关联了不存在的 {t}");
                }
        }
    }

    // ===== 检索 =====

    [Fact]
    public void 规范检索_编号前缀与关键词都能命中()
    {
        var res = Res();
        Assert.Equal("N-01", res.SearchStandards("N-01", 5)[0].Id);
        Assert.NotEmpty(res.SearchStandards("公文", 5));
        var stds = res.SearchStandards("证据", 5);
        Assert.Contains(stds, s => s.Id.StartsWith("E"));
    }

    [Fact]
    public void 组合检索_触发词最长匹配优先()
    {
        var res = Res();
        var hits = res.SearchCombinations("单页摘要", 5);
        Assert.NotEmpty(hits);
        Assert.Equal("C-001", hits[0].Id);
    }

    [Fact]
    public void 组合检索_留空列出全部()
    {
        var res = Res();
        Assert.Equal(9, res.SearchCombinations("", 20).Count);
    }

    // ===== 工具契约 =====

    static ITool Tool(string name) => KernelTools.Create(Res(), new StubAgents()).First(t => t.Name == name);

    static ToolContext Ctx(TempDir t) => new()
    {
        UserId = "11111111-1111-1111-1111-111111111111",
        ConversationId = Guid.NewGuid(),
        WorkspaceRoot = t.Path, RunDir = t.Path,
        RunId = Guid.NewGuid(), RootRunId = Guid.NewGuid(),
    };

    static JsonObject Args(params (string, JsonNode?)[] kv)
    {
        var o = new JsonObject();
        foreach (var (k, v) in kv) o[k] = v;
        return o;
    }

    [Fact]
    public async Task read_standard_不带参数时列出全部规范()
    {
        using var t = new TempDir();
        var r = await Tool("read_standard").ExecuteAsync(Args(), Ctx(t), default);
        Assert.True(r.IsSuccess);
        Assert.Contains("规范库共 26 条", r.Output);
        Assert.Contains("N-01", r.Output);
    }

    [Fact]
    public async Task read_standard_检索模式返回摘要而不是正文()
    {
        using var t = new TempDir();
        var r = await Tool("read_standard").ExecuteAsync(Args(("standard_query", "公文")), Ctx(t), default);
        Assert.True(r.IsSuccess);
        Assert.Contains("N-06", r.Output);
        Assert.DoesNotContain("机器校验项", r.Output);   // 摘要模式不塞正文
    }

    [Fact]
    public async Task read_standard_整版读取附校验项与模板提示()
    {
        using var t = new TempDir();
        var r = await Tool("read_standard").ExecuteAsync(Args(("standard_id", "F-06")), Ctx(t), default);
        Assert.True(r.IsSuccess);
        Assert.Contains("机器校验项", r.Output);
        Assert.Contains("pdf.pages = 1", r.Output);
    }

    [Fact]
    public async Task read_standard_超长正文分页()
    {
        using var t = new TempDir();
        var tool = Tool("read_standard");
        var page1 = await tool.ExecuteAsync(Args(("standard_id", "F-01"), ("limit", 500)), Ctx(t), default);
        Assert.True(page1.IsSuccess);
        Assert.Contains("下一页 offset=500", page1.Output);
        var page2 = await tool.ExecuteAsync(Args(("standard_id", "F-01"), ("offset", 500), ("limit", 500)), Ctx(t), default);
        Assert.DoesNotContain("第 1 行", page2.Output);
    }

    [Fact]
    public async Task read_skill_分页且标注总长()
    {
        using var t = new TempDir();
        var r = await Tool("read_skill").ExecuteAsync(Args(("name", "G-01"), ("limit", 50)), Ctx(t), default);
        Assert.True(r.IsSuccess);
        Assert.Contains("总长", r.Output);
    }

    [Fact]
    public async Task read_skill_找不到时报错并提示()
    {
        using var t = new TempDir();
        var r = await Tool("read_skill").ExecuteAsync(Args(("name", "ZZ-99")), Ctx(t), default);
        Assert.False(r.IsSuccess);
    }

    [Fact]
    public async Task query_combination_返回方法序列与规范集合()
    {
        using var t = new TempDir();
        var r = await Tool("query_combination").ExecuteAsync(Args(("query", "一页纸")), Ctx(t), default);
        Assert.True(r.IsSuccess);
        Assert.Contains("C-001", r.Output);
        Assert.Contains("方法序列", r.Output);
        Assert.Contains("适用规范", r.Output);
    }

    [Fact]
    public async Task read_sublibrary_返回提问文案()
    {
        using var t = new TempDir();
        var r = await Tool("read_sublibrary").ExecuteAsync(Args(("prefix", "E")), Ctx(t), default);
        Assert.True(r.IsSuccess);
        Assert.Contains("可信度", r.Output);
    }

    // ===== Soul 互斥 =====

    [Fact]
    public void SoulGuard_同轴多条被识别为冲突()
    {
        var souls = new[]
        {
            new SoulDoc("a", "行动·主动推进", SoulAxis.Drive, "", "x"),
            new SoulDoc("b", "表达·简洁直接", SoulAxis.Style, "", "x"),
            new SoulDoc("c", "沟通·亲和体察", SoulAxis.Drive, "", "x"),
        };
        var conflicts = SoulGuard.Conflicts(souls);
        Assert.Single(conflicts);
        Assert.Contains("驱动", conflicts[0]);
    }

    [Fact]
    public void SoulGuard_每轴只保留一条()
    {
        var souls = new[]
        {
            new SoulDoc("a", "行动·主动推进", SoulAxis.Drive, "", "x"),
            new SoulDoc("c", "沟通·亲和体察", SoulAxis.Drive, "", "x"),
            new SoulDoc("b", "表达·简洁直接", SoulAxis.Style, "", "x"),
        };
        var resolved = SoulGuard.Resolve(souls);
        Assert.Equal(2, resolved.Count);
        Assert.Equal("a", resolved[0].Id);
        Assert.Equal("b", resolved[1].Id);
    }

    [Fact]
    public void 灵魂库_轴合法且内置九条()
    {
        var res = Res();
        var builtin = res.Souls.Where(s => s.Source == "builtin").ToList();
        Assert.Equal(9, builtin.Count);
        Assert.All(builtin, s => Assert.True(SoulAxis.IsValid(s.Axis), $"{s.Name} 轴非法：{s.Axis}"));
        Assert.Equal(4, builtin.Select(s => s.Axis).Distinct().Count());
    }

    // ===== 资源覆盖合并 =====

    sealed class FakeStore : IResourceStore
    {
        public Dictionary<string, SkillDoc> Skills { get; } = new();
        public Dictionary<string, StandardDoc> Standards { get; } = new();
        public Dictionary<string, CombinationDoc> Combos { get; } = new();
        public Dictionary<string, SoulDoc> Souls { get; } = new();
        public IReadOnlyDictionary<string, SkillDoc> SkillOverrides() => Skills;
        public IReadOnlyDictionary<string, StandardDoc> StandardOverrides() => Standards;
        public IReadOnlyDictionary<string, CombinationDoc> CombinationOverrides() => Combos;
        public IReadOnlyDictionary<string, SoulDoc> SoulOverrides() => Souls;
    }

    [Fact]
    public void 合并视图_编辑版覆盖随包文件版()
    {
        var res = Res();
        var store = new FakeStore();
        store.Standards["N-01"] = new StandardDoc("N-01", "N", "改过的名字", "范围", "改过的摘要", "改过的正文");
        var merged = new MergedResources(res, store);
        var n01 = merged.AllStandards.First(s => s.Id == "N-01");
        Assert.Equal("改过的名字", n01.Name);
        Assert.Equal("改过的正文", merged.StandardBody("N-01"));
        // 未被覆盖的条目仍来自文件
        Assert.Equal("行业研究速报内容", merged.AllStandards.First(s => s.Id == "N-04").Name);
    }

    [Fact]
    public void 合并视图_停用的Soul不进入可用列表()
    {
        var res = Res();
        var store = new FakeStore();
        var s0 = res.Souls[0];
        store.Souls[s0.Id] = s0 with { Enabled = false };
        var merged = new MergedResources(res, store);
        Assert.DoesNotContain(merged.Souls, x => x.Id == s0.Id);
    }

    // ===== 交付物校验 =====

    /// <summary>造一个 1 页 A4 的最小 PDF。</summary>
    static string MakePdf(string path, int pages = 1, double w = 595.276, double h = 841.89)
    {
        var sb = new StringBuilder();
        sb.Append("%PDF-1.4\n");
        sb.Append("1 0 obj << /Type /Catalog /Pages 2 0 R >> endobj\n");
        sb.Append($"2 0 obj << /Type /Pages /Kids [3 0 R] /Count {pages} >> endobj\n");
        sb.Append($"3 0 obj << /Type /Page /Parent 2 0 R /MediaBox [0 0 {w} {h}] >> endobj\n");
        sb.Append("trailer << /Root 1 0 R >>\n%%EOF");
        File.WriteAllText(path, sb.ToString());
        return path;
    }

    [Fact]
    public void 交付校验_文件数与文档内容()
    {
        using var t = new TempDir();
        var md = Path.Combine(t.Path, "a.md");
        File.WriteAllText(md, "# 标题\n风险与应对：本轮需要人工复核。");
        var items = new[] { new CheckItem("files.count", "1"), new CheckItem("doc.contains", "风险与应对") };
        var report = DeliveryChecker.Check(new[] { md }, items);
        Assert.True(report.Passed);
        Assert.Equal(2, report.Results.Count);
    }

    [Fact]
    public void 交付校验_缺内容判失败()
    {
        using var t = new TempDir();
        var md = Path.Combine(t.Path, "a.md");
        File.WriteAllText(md, "没有相关内容");
        var report = DeliveryChecker.Check(new[] { md }, new[] { new CheckItem("doc.contains", "风险与应对") });
        Assert.False(report.Passed);
        Assert.Equal(1, report.FailCount);
    }

    [Fact]
    public void 交付校验_PDF页数与尺寸()
    {
        using var t = new TempDir();
        var pdf = MakePdf(Path.Combine(t.Path, "x.pdf"));
        var report = DeliveryChecker.Check(new[] { pdf }, new[] { new CheckItem("pdf.pages", "1"), new CheckItem("pdf.size", "A4") });
        Assert.True(report.Passed, report.Summary);
        Assert.Equal(2, report.Results.Count);
    }

    [Fact]
    public void 交付校验_PDF页数不符判失败()
    {
        using var t = new TempDir();
        var pdf = MakePdf(Path.Combine(t.Path, "x.pdf"), pages: 3);
        var report = DeliveryChecker.Check(new[] { pdf }, new[] { new CheckItem("pdf.pages", "1") });
        Assert.False(report.Passed);
    }

    [Fact]
    public void 交付校验_缺文件时如实报无法判定而不是假装通过()
    {
        using var t = new TempDir();
        var report = DeliveryChecker.Check(new[] { Path.Combine(t.Path, "none.pdf") }, new[] { new CheckItem("pdf.pages", "1") });
        Assert.False(report.Passed);        // 没有 fail，但也不能算通过
        Assert.True(report.HasUnknown);
    }

    [Fact]
    public void 交付校验_PPTX页数与宽高比()
    {
        using var t = new TempDir();
        var pptx = Path.Combine(t.Path, "d.pptx");
        using (var zip = ZipFile.Open(pptx, ZipArchiveMode.Create))
        {
            var e = zip.CreateEntry("ppt/presentation.xml");
            using var w = new StreamWriter(e.Open());
            w.Write("<?xml version=\"1.0\"?><p:presentation><p:sldIdLst><p:sldId id=\"256\"/><p:sldId id=\"257\"/></p:sldIdLst><p:sldSz cx=\"12192000\" cy=\"6858000\"/></p:presentation>");
        }
        var report = DeliveryChecker.Check(new[] { pptx }, new[] { new CheckItem("pptx.slides", "2"), new CheckItem("pptx.aspect", "16:9") });
        Assert.True(report.Passed, report.Summary);
    }

    [Fact]
    public void 交付校验_宽高比不符判失败()
    {
        using var t = new TempDir();
        var pptx = Path.Combine(t.Path, "d.pptx");
        using (var zip = ZipFile.Open(pptx, ZipArchiveMode.Create))
        {
            var e = zip.CreateEntry("ppt/presentation.xml");
            using var w = new StreamWriter(e.Open());
            w.Write("<?xml version=\"1.0\"?><p:presentation><p:sldIdLst><p:sldId id=\"256\"/></p:sldIdLst><p:sldSz cx=\"9144000\" cy=\"6858000\"/></p:presentation>");
        }
        var report = DeliveryChecker.Check(new[] { pptx }, new[] { new CheckItem("pptx.aspect", "16:9") });
        Assert.False(report.Passed);
    }

    [Fact]
    public void 交付校验_没有校验项时不算问题()
    {
        using var t = new TempDir();
        var report = DeliveryChecker.Check(new[] { "x.pdf" }, Array.Empty<CheckItem>());
        Assert.True(report.NoFail);
        Assert.Equal("无机器校验项", report.Summary);
    }

    // ===== 提示词装配 =====

    sealed class StubSoulResources : IPromptResources
    {
        public string Foundation => "基础";
        public string ProjectOps => "";
        public IReadOnlyList<ResourceBrief> Skills(IEnumerable<string> ids) => Array.Empty<ResourceBrief>();
        public IReadOnlyList<ResourceBrief> Standards(IEnumerable<string> ids) => Array.Empty<ResourceBrief>();
        public IReadOnlyList<ResourceBrief> SearchSkills(string q, IEnumerable<string> p, int l) => Array.Empty<ResourceBrief>();
        public string? SkillBody(string i) => null;
        public string? StandardBody(string i) => null;
        public IReadOnlyList<SubLibraryDoc> SubLibraries => Array.Empty<SubLibraryDoc>();
        public IReadOnlyList<StandardDoc> AllStandards => Array.Empty<StandardDoc>();
        public IReadOnlyList<SkillDoc> AllSkills => Array.Empty<SkillDoc>();
        public IReadOnlyList<CombinationDoc> Combinations => Array.Empty<CombinationDoc>();
        public IReadOnlyList<SoulDoc> Souls { get; } = new[]
        {
            new SoulDoc("S1", "行动·主动推进", SoulAxis.Drive, "", "主动推进"),
            new SoulDoc("S2", "沟通·亲和体察", SoulAxis.Drive, "", "亲和体察"),
            new SoulDoc("S3", "表达·简洁直接", SoulAxis.Style, "", "简洁直接"),
        };
        public IReadOnlyList<ResourceBrief> SearchStandards(string q, int l) => Array.Empty<ResourceBrief>();
        public IReadOnlyList<ResourceBrief> SearchCombinations(string q, int l) => Array.Empty<ResourceBrief>();
        public string? SubLibraryBody(string p) => null;
        public string? CombinationBody(string c) => null;
        public IReadOnlyList<CheckItem> StandardChecks(string id) => Array.Empty<CheckItem>();
        public IReadOnlyList<string> StandardTemplates(string id) => Array.Empty<string>();
    }

    [Fact]
    public void 提示词_Soul按轴分组且同轴只取一条()
    {
        var agent = new AgentDefinition { Name = "a", IsMain = true, SoulIds = new List<string> { "S1", "S2", "S3" } };
        var tools = new ToolSet(new List<ITool> { new EchoTool() });
        var p = PromptAssembler.Build(agent, tools, new StubSoulResources(), new PromptInputs());
        Assert.Contains("【性格·驱动】", p.System);
        Assert.Contains("【性格·风格】", p.System);
        Assert.Contains("行动·主动推进", p.System);
        Assert.Contains("简洁直接", p.System);
        Assert.DoesNotContain("亲和体察", p.System);          // 同轴第二条被裁决掉
        Assert.Contains("同轴互斥", p.System);
    }

    [Fact]
    public void 提示词_工作区AGENTS与本地研究进入易变段()
    {
        var agent = new AgentDefinition { Name = "a", IsMain = true };
        var tools = new ToolSet(new List<ITool> { new EchoTool() });
        var p = PromptAssembler.Build(agent, tools, new StubSoulResources(), new PromptInputs
        {
            AgentsDoc = "一律用中文回答。",
            LocalResearch = new[] { "- search-1.md：某公司的最新融资信息" },
        });
        Assert.Contains("一律用中文回答。", p.System);
        Assert.Contains("本地研究资料", p.Volatile);
        Assert.Contains("某公司的最新融资信息", p.Volatile);
    }

    [Fact]
    public void 提示词_能力路由提示不可用能力()
    {
        var agent = new AgentDefinition { Name = "a", IsMain = true };
        var tools = new ToolSet(new List<ITool> { new EchoTool() });   // 只有 echo，没有 read_skill 等
        var p = PromptAssembler.Build(agent, tools, new StubSoulResources(), new PromptInputs());
        Assert.Contains("【能力路由】", p.Volatile);
        Assert.Contains("读规范条款", p.Volatile);
    }
}
