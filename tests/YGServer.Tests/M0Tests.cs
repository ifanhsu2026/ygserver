using System.Text.Json.Nodes;
using YGServer.Infrastructure;
using YGServer.Kernel;

namespace YGServer.Tests;

/// <summary>M0 批次回归测试：三个失败点的止血修复。</summary>
public sealed class M0Tests
{
    // ===== M0-1 检索命中定位 =====

    [Fact]
    public void TextLocator_定位长中文问句_靠二元组命中()
    {
        var text = string.Join("\n", Enumerable.Range(0, 200).Select(i => $"第{i}行：无关内容占位"))
            + "\n蜀道基金管理有限公司成立于2014年，注册资本10亿元。\n"
            + string.Join("\n", Enumerable.Range(0, 200).Select(i => $"第{i}行：填充内容"));
        var locs = TextLocator.Locate(text, "蜀道基金公司属于几级公司", 3);
        Assert.NotEmpty(locs);
        var hit = locs[0];
        Assert.True(hit.Offset > 0);
        Assert.Contains("蜀道基金管理有限公司", hit.Context);
        Assert.Contains("蜀道", hit.Term);
    }

    [Fact]
    public void TextLocator_行号与偏移一致()
    {
        var text = "a\nb\nc\nd\ne";
        Assert.Equal(1, TextLocator.LineOf(text, 0));
        Assert.Equal(3, TextLocator.LineOf(text, text.IndexOf('c')));
        Assert.Equal(5, TextLocator.LineOf(text, text.IndexOf('e')));
    }

    [Fact]
    public void TextLocator_无命中时返回空()
    {
        Assert.Empty(TextLocator.Locate("完全无关的内容", "ZZZZ不存在的词条QQQ"));
    }

    [Fact]
    public void TextLocator_整句精确匹配优先于噪声分段()
    {
        // 「第150行」会被切成 第/150/行；只靠分段时 "15" "50" 这类噪声词会挤掉精确命中
        var text = string.Join("\n", Enumerable.Range(1, 200).Select(i => $"第{i}行：内容{i}"));
        var locs = TextLocator.Locate(text, "第150行", 3);
        Assert.NotEmpty(locs);
        Assert.Equal(text.IndexOf("第150行"), locs[0].Offset);
        Assert.Contains("第150行", locs[0].Context);
    }

    [Fact]
    public void TextLocator_整句无命中时仍走二元组兜底()
    {
        var text = "蜀道基金管理有限公司成立于2014年，注册资本10亿元。";
        var locs = TextLocator.Locate(text, "蜀道基金公司属于几级公司", 3);
        Assert.NotEmpty(locs);
        Assert.Contains("蜀道", locs[0].Term);
        Assert.Contains("基金", locs[0].Term);
    }

    // ===== M0-2 语义级死循环检测 =====

    [Fact]
    public void SemanticLoop_同一资料换offset盲翻页_第6次触发()
    {
        // 分页桶与单次读取上限对齐（16000），阈值 6：
        // 正常读一个长文档（4~5 段）不应被判成空转，只有明显翻页刷屏才触发。
        var d = new SemanticLoopDetector();
        Assert.Null(d.Record("read_material", """{"material_id":"m1","offset":0}"""));
        Assert.Null(d.Record("read_material", """{"material_id":"m1","offset":16000}"""));
        Assert.Null(d.Record("read_material", """{"material_id":"m1","offset":32000}"""));
        Assert.Null(d.Record("read_material", """{"material_id":"m1","offset":48000}"""));
        Assert.Null(d.Record("read_material", """{"material_id":"m1","offset":64000}"""));
        var v = d.Record("read_material", """{"material_id":"m1","offset":80000}""");
        Assert.NotNull(v);
        Assert.Equal("blind_paging", v!.Reason);
        Assert.Contains("停止", v.Instruction);
    }

    [Fact]
    public void SemanticLoop_正常长文分页_不误杀()
    {
        // 回归：此前分页桶是 12000 而单次读取上限是 16000，读 60KB 长文档会自然分到 4 个桶，
        // 恰好命中旧阈值 4 → 被误判为盲翻页 → 强制收尾 → 丢掉文档后半段。
        var d = new SemanticLoopDetector();
        Assert.Null(d.Record("read_material", """{"material_id":"m1","offset":0}"""));
        Assert.Null(d.Record("read_material", """{"material_id":"m1","offset":16000}"""));
        Assert.Null(d.Record("read_material", """{"material_id":"m1","offset":32000}"""));
        Assert.Null(d.Record("read_material", """{"material_id":"m1","offset":48000}"""));
    }

    [Fact]
    public void SemanticLoop_不同文件各读一次_不误杀()
    {
        var d = new SemanticLoopDetector();
        for (var i = 0; i < 6; i++) Assert.Null(d.Record("read_file", $$"""{"path":"a{{i}}.txt","offset":0}"""));
    }

    [Fact]
    public void SemanticLoop_同一文件同参数重复_由精确匹配器负责()
    {
        // 语义检测器不重复报同一资源的同参数调用（那是精确匹配器的职责）
        var d = new SemanticLoopDetector();
        Assert.Null(d.Record("read_material", """{"material_id":"m1","offset":0}"""));
        Assert.Null(d.Record("read_material", """{"material_id":"m1","offset":0}"""));
    }

    [Fact]
    public void SemanticLoop_换词重搜_累计三次近重复触发()
    {
        var d = new SemanticLoopDetector();
        Assert.Null(d.Record("search_materials", """{"query":"股权投资基金"}"""));
        // 第 2 次与第 1 次近重复：只记一次近重复关系，还不到阈值
        Assert.Null(d.Record("search_materials", """{"query":"蜀道（四川）股权投资基金"}"""));
        // 第 3 次与历史近重复 → 累计 2 次 → 还没到阈值（3 次）
        Assert.Null(d.Record("search_materials", """{"query":"蜀道四川股权投资基金"}"""));
        // 第 4 次再与历史近重复 → 累计 3 次 → 触发
        var v = d.Record("search_materials", """{"query":"蜀道四川股权投资基金"}""");
        Assert.NotNull(v);
        Assert.Equal("near_duplicate_query", v!.Reason);
    }

    [Fact]
    public void SemanticLoop_换词刷屏_需足够多词且调用足够多()
    {
        var d = new SemanticLoopDetector();
        string[] qs = { "基金", "股权投资基金", "蜀道（四川）股权投资基金", "农银前海", "投资基金管理有限公司" };
        LoopVerdict? last = null;
        foreach (var q in qs) last = d.Record("search_materials", $$"""{"query":"{{q}}"}""");
        // 5 个不同检索词属于正常研究节奏，不能判成空转（原来 5 个词就收尾，把行业研究提前掐断）
        Assert.Null(last);

        // 继续换词并伴随足够多的工具调用，才判定为刷屏（用互不重叠的检索词，避免先触发近重复规则）
        string[] more = { "石油", "天然气", "航运", "港口", "机场", "铁路", "电网", "橡胶", "稀土", "硅料", "面板", "光伏", "煤炭", "钢铁", "水泥", "玻璃", "造纸", "化肥", "农药", "种子" };
        foreach (var q in more) last = d.Record("search_materials", $$"""{"query":"{{q}}"}""");
        Assert.NotNull(last);
        Assert.Equal("query_spam", last!.Reason);
    }

    [Fact] // 回归：正常研究任务的检索节奏不得触发强制收尾
    public void SemanticLoop_正常研究的多轮检索_不触发收尾()
    {
        var d = new SemanticLoopDetector();
        string[] qs =
        {
            "2026 晶圆代工 市场规模", "台积电 三星 市占率 2026", "先进制程 2nm 良率 产能",
            "成熟制程 28nm 涨价", "8英寸 产能利用率", "HBM 挤占 代工产能", "设备支出 资本开支",
            "单片晶圆 报价 2026", "晶圆代工 价格战", "foundry revenue 2Q26",
        };
        foreach (var q in qs) Assert.Null(d.Record("web_search", $$"""{"query":"{{q}}"}"""));
    }

    [Fact]
    public void SemanticLoop_无资源标识的调用_不参与判定()
    {
        var d = new SemanticLoopDetector();
        for (var i = 0; i < 10; i++) Assert.Null(d.Record("list_files", """{"path":"."}"""));
    }

    // ===== M0-3 检索流量闸共用配额 =====

    [Fact]
    public void SearchTrafficGuard_本地检索与联网搜索共用配额()
    {
        var g = new SearchTrafficGuard(researchBudget: 3);
        for (var i = 0; i < 3; i++) Assert.True(g.NoteLocalRetrieval("run", "tree").Allowed);
        var blocked = g.NoteLocalRetrieval("run", "tree");
        Assert.False(blocked.Allowed);
        Assert.Equal(GateKind.ActionBudget, blocked.Kind);
        Assert.Contains("检索预算已用完", blocked.Message);
    }

    [Fact]
    public void SearchTrafficGuard_任务树总量上限()
    {
        var g = new SearchTrafficGuard(researchBudget: 1000);
        // 96 次本地检索后任务树达到上限，第 97 次被拦
        for (var i = 0; i < 96; i++) Assert.True(g.NoteLocalRetrieval("r" + i, "tree").Allowed);
        var v = g.NoteLocalRetrieval("rX", "tree");
        Assert.False(v.Allowed);
        Assert.Equal(GateKind.TreeCap, v.Kind);
    }

    // ===== M0-4 子 Agent 空输出判定 =====

    [Fact]
    public void PlaceholderDetector_识别占位输出()
    {
        Assert.True(PlaceholderDetector.LooksLikeFailure("（子 Agent 无输出）"));
        Assert.True(PlaceholderDetector.LooksLikeFailure(""));
        Assert.True(PlaceholderDetector.LooksLikeFailure("   "));
        Assert.True(PlaceholderDetector.LooksLikeFailure("error: boom"));
        Assert.True(PlaceholderDetector.LooksLikeFailure("错误：模型无响应"));
        Assert.True(PlaceholderDetector.LooksLikeFailure("（已达最大工具调用次数）"));
        Assert.False(PlaceholderDetector.LooksLikeFailure("蜀道基金属于三级子公司。"));
        Assert.False(PlaceholderDetector.LooksLikeFailure("结论：已完成分析。"));
    }

    // ===== M0-5 / M0-6 文档生成 =====

    [Fact]
    public void GenerateDocument_空内容_明确失败且不产出文件()
    {
        using var t = new TempDir();
        var tool = new GenerateDocument(t.Path);
        var ctx = new ToolContext { UserId = "u", WorkspaceRoot = t.Path, RunDir = t.Path, RootRunId = Guid.NewGuid() };
        var res = tool.ExecuteAsync(ToolArgs.Schema(new[] { "filename", "format" },
            ("filename", "string", "f"), ("format", "string", "f"), ("content", "string", "c")), ctx, CancellationToken.None).GetAwaiter().GetResult();
        Assert.True(!res.IsSuccess);
        Assert.Equal("invalid_arguments", res.ErrorCode);
        Assert.Empty(Directory.EnumerateFiles(t.Path));
    }

    [Fact]
    public void GenerateDocument_sourceHtml_多候选路径可解析()
    {
        using var t = new TempDir();
        Directory.CreateDirectory(Path.Combine(t.Path, "outputs"));
        File.WriteAllText(Path.Combine(t.Path, "outputs", "r.html"), "<html><body>你好</body></html>");
        var ctx = new ToolContext { UserId = "u", WorkspaceRoot = t.Path, RunDir = t.Path, RootRunId = Guid.NewGuid() };
        Assert.NotNull(DocTools.ResolveHtmlSource(ctx, "outputs/r.html"));
        Assert.NotNull(DocTools.ResolveHtmlSource(ctx, "results/outputs/r.html"));
        Assert.Null(DocTools.ResolveHtmlSource(ctx, "outputs/missing.html"));
        // 内联 HTML 直接返回
        Assert.Equal("<p>x</p>", DocTools.ResolveHtmlSource(ctx, "<p>x</p>"));
    }

    [Fact]
    public void GenerateDocument_格式别名归一()
    {
        Assert.Equal("docx", DocTools.NormalizeFormat("Word"));
        Assert.Equal("xlsx", DocTools.NormalizeFormat(".xlsx"));
        Assert.Equal("pptx", DocTools.NormalizeFormat("powerpoint"));
        Assert.Equal("md", DocTools.NormalizeFormat("markdown"));
        Assert.Equal("html", DocTools.NormalizeFormat("htm"));
        Assert.Null(DocTools.NormalizeFormat("exe"));
    }

    [Fact]
    public void PdfRenderer_页面规格与别名()
    {
        Assert.Equal("a4_portrait", PageFormats.Parse("").Name);
        Assert.Equal("a4_portrait", PageFormats.Parse("a4竖").Name);
        Assert.Equal("a4_landscape", PageFormats.Parse("landscape").Name);
        Assert.Equal("slide16x9", PageFormats.Parse("16:9").Name);
        Assert.Equal("slide9x16", PageFormats.Parse("竖屏").Name);
        Assert.Equal(210, PageFormats.A4Portrait.WidthMm);
        Assert.Equal(297, PageFormats.A4Portrait.HeightMm);
    }

    [Fact]
    public void PdfRenderer_注入page规则并替换旧的()
    {
        var html = "<html><head><style>@page{size:1px 1px;margin:0}</style></head><body>x</body></html>";
        var out2 = PdfRenderer.InjectPageCss(html, PageFormats.A4Portrait);
        Assert.Contains("size: 210mm 297mm", out2);
        // 已有 @page 时保留原 margin：固定格式模板靠 margin:0 + .page padding 定版，
        // 叠加默认边距会把版面整体右移并溢出到第二页。
        Assert.Contains("margin: 0", out2);
        Assert.DoesNotContain("margin: 18mm", out2);
        Assert.DoesNotContain("size:1px 1px", out2);
        Assert.Contains("</head>", out2);
    }

    [Fact]
    public void PptxWriter_按二级标题切页()
    {
        var slides = PptxWriter.Split("# 封面标题\n\n## 第一章\n- 要点一\n- 要点二\n\n## 第二章\n正文说明", "fallback");
        Assert.Equal(3, slides.Count);
        Assert.Equal("封面标题", slides[0].Title);
        Assert.Equal("第一章", slides[1].Title);
        Assert.Equal(2, slides[1].Bullets.Count);
        Assert.Equal("第二章", slides[2].Title);
    }

    [Fact]
    public void PptxWriter_产出可解析的包()
    {
        using var t = new TempDir();
        var p = Path.Combine(t.Path, "a.pptx");
        PptxWriter.Write(p, "# 标题\n\n## 页一\n- 内容", "标题");
        using var zip = System.IO.Compression.ZipFile.OpenRead(p);
        var names = zip.Entries.Select(e => e.FullName).ToList();
        Assert.Contains("[Content_Types].xml", names);
        Assert.Contains("ppt/presentation.xml", names);
        Assert.Contains("ppt/slides/slide1.xml", names);
        Assert.Contains("ppt/slides/slide2.xml", names);
        Assert.Contains("ppt/theme/theme1.xml", names);
    }

    // ===== M0-7 附件 =====

    [Fact]
    public void Attachment_携带附件ID_供前端下载()
    {
        var a = new Attachment("f.xlsx", "/p/f.xlsx", "file", "application/vnd.ms-excel", "正文", "att-1");
        Assert.Equal("att-1", a.Id);
        Assert.Equal("f.xlsx", a.FileName);
    }
}
