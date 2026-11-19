namespace YGServer.Projects;

/// <summary>
/// 一次抽取的结果。Status 与 Text 与改造前**完全一致**（Text 逐字节不变），
/// Fragments 与 LocatorKind 是新增的定位信息。
/// </summary>
public sealed record MaterialExtraction(string Status, string Text, IReadOnlyList<MaterialFragment> Fragments, string LocatorKind);

/// <summary>
/// 资料正文片段：把「一段拍平的文本」拆成带坐标的片段，
/// 让证据能定位回原文的具体位置（PDF 第几页、Word 第几段、Excel 第几行、文本第几行、PPT 第几张幻灯片）。
///
/// 设计约束：
/// ① <see cref="MaterialText.Text"/>（平铺全文）**逐字节不变** —— FTS 索引与既有读取路径完全不受影响；
/// ② 片段只对**结构化来源**（pdf/docx/xlsx/pptx）落库，纯文本用行号定位即可，不需要额外存储；
/// ③ 片段自带正文，读取「第 12 页」时不必载入整份文档。
/// </summary>
public sealed class MaterialFragment
{
    /// <summary>全局顺序号（1 起）。</summary>
    public int Ordinal { get; set; }

    /// <summary>可回跳的定位符，如 pdf.p12 / docx.para3-5 / xlsx.Sheet1!r12 / pptx.slide4。</summary>
    public string Locator { get; set; } = "";

    /// <summary>定位符种类：pdf_page / docx_para / xlsx_row / pptx_slide。</summary>
    public string LocatorKind { get; set; } = "";

    /// <summary>该片段正文（不含换行拼接）。</summary>
    public string Text { get; set; } = "";

    /// <summary>在 <see cref="MaterialText.Text"/> 中的字符起点。</summary>
    public int Start { get; set; }

    /// <summary>在 <see cref="MaterialText.Text"/> 中的字符长度。</summary>
    public int Length { get; set; }

    /// <summary>补充信息：页码 / 段落序号 / 工作表 / 行号等，随定位符种类而定。</summary>
    public string? Meta { get; set; }
}

/// <summary>资料抽取正文。Text 是平铺全文（兼容既有读取与 FTS），Fragments 提供可回跳的坐标。</summary>
public sealed class MaterialText
{
    public string Text { get; set; } = "";
    public List<MaterialFragment> Fragments { get; set; } = new();
}

/// <summary>
/// 网页采集快照：URL + 标题 + 抓取时间 + 状态 + 正文快照。
/// 方案要求「只能取得搜索摘要时标明『摘要，待核实』」，并保留此前采集的版本与抓取时间。
/// </summary>
public sealed class WebCapture
{
    public string Id { get; set; } = "";
    public string Url { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>ISO-8601 抓取时间。</summary>
    public string FetchedAt { get; set; } = "";
    /// <summary>ok / excerpt_only / failed / link_dead。</summary>
    public string Status { get; set; } = "";
    /// <summary>采集时的正文快照（失败或仅摘要时为空）。</summary>
    public string Body { get; set; } = "";
    /// <summary>只拿到搜索摘要而非正文 → 界面须标「摘要，待核实」。</summary>
    public bool ExcerptOnly { get; set; }
    /// <summary>补充信息（HTTP 状态、摘要来源等）。</summary>
    public string? Meta { get; set; }
}

/// <summary>
/// 网页采集写入通道。工具层（Infrastructure）不直接依赖 Host 的 ProjectServices，
/// 由 Host 注册一个适配器实现本接口，工具通过 <c>ToolContext.Services</c> 取得。
/// </summary>
public interface IWebCaptureSink
{
    /// <summary>
    /// 写入一条采集快照。
    /// userId 决定写入哪个用户的存储；projectId 为空表示「不属于任何项目」，只在该用户自己的库里留一份。
    /// </summary>
    void Capture(string userId, string projectId, WebCapture capture);
}

/// <summary>
/// 平铺文本偏移 ↔ 结构化片段的映射。
/// 定位算法（TextLocator）不改动，仍在平铺全文上工作；命中后用本类把字符偏移换算成可回跳的定位符。
/// </summary>
public static class FragmentLocator
{
    /// <summary>把平铺文本的字符偏移映射到所在片段（按 Start 二分查找）。</summary>
    public static MaterialFragment? At(IReadOnlyList<MaterialFragment> fragments, int offset)
    {
        if (fragments.Count == 0) return null;
        MaterialFragment? best = null;
        foreach (var f in fragments)
        {
            if (offset < f.Start) break;
            if (offset < f.Start + f.Length) best = f;
        }
        return best;
    }

    /// <summary>人类可读的定位描述，用于工具回执与界面展示。</summary>
    public static string Describe(MaterialFragment? f)
    {
        if (f == null) return "";
        return f.LocatorKind switch
        {
            "pdf_page" => $"PDF 第 {f.Meta} 页",
            "docx_para" => $"Word 第 {f.Meta} 段",
            "xlsx_row" => $"Excel 工作表 {f.Meta} 第 {f.Locator.Split('!').Last().TrimStart('r')} 行",
            "pptx_slide" => $"PPT 第 {f.Meta} 张",
            _ => f.Locator,
        };
    }

    /// <summary>把片段拼成「定位符 + 原文选段」的一行摘要。</summary>
    public static string DescribeWithQuote(MaterialFragment? f, string quote, int maxQuote = 300)
    {
        if (f == null) return "";
        var q = quote.Length > maxQuote ? quote[..maxQuote] + "…" : quote;
        return $"{Describe(f)}（{f.Locator}）：{q}";
    }
}
