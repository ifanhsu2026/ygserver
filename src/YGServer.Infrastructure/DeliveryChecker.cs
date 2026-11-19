using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using YGServer.Kernel;

namespace YGServer.Infrastructure;

/// <summary>一条校验项的执行结果。</summary>
/// <param name="Verdict">pass / fail / unknown（无法自动判定，如实报告而不是猜）。</param>
public sealed record DeliveryCheckResult(string Key, string Value, string Verdict, string Detail);

public sealed record DeliveryCheckReport(IReadOnlyList<DeliveryCheckResult> Results)
{
    /// <summary>全部通过：既没有失败项，也没有无法判定的项（无法判定不等于通过）。</summary>
    public bool Passed => Results.Count > 0 && Results.All(r => r.Verdict == "pass");
    /// <summary>没有失败项（可能仍有无法判定的项）。</summary>
    public bool NoFail => Results.All(r => r.Verdict != "fail");
    public bool HasUnknown => Results.Any(r => r.Verdict == "unknown");
    public int FailCount => Results.Count(r => r.Verdict == "fail");
    public string Summary => Results.Count == 0
        ? "无机器校验项"
        : $"通过 {Results.Count(r => r.Verdict == "pass")} 项，失败 {FailCount} 项，无法判定 {Results.Count(r => r.Verdict == "unknown")} 项";
}

/// <summary>交付物校验器：把规范正文里的「机器校验项」变成可执行判定。
/// 原则：/// ① 改规范即改验收标准——判定项来自规范正文，不写死在代码里；
/// ② 无法自动判定时如实报 unknown，绝不用「大概通过」糊弄；
/// ③ 文本类判定优先用可读的源文件（如 PDF 的同名 HTML 源），避免对嵌入子集字体的 PDF 硬抽文本。
/// </summary>
public static class DeliveryChecker
{
    /// <summary>
    /// 交付物分组：同名（同名不同扩展名）视为同一份交付物的不同格式，合成一组。
    ///
    /// 2026-11-19 线上实锤：一次运行交出多套产物时（如「清单.html+清单.pdf」与「固定格式.html+固定格式.pdf」），
    /// 旧实现对**整个集合**只判一次，且取的是集合里**第一个 PDF** 及其同名 HTML ——
    /// 于是第二套产物从头到尾没被检查过，所有文本类判定都打在了第一套上。
    /// 现在按组逐份判定，结论才是「哪一份产物不合格」。
    /// </summary>
    private static List<ArtifactGroups.Group> Groups(IReadOnlyList<string> files) => ArtifactGroups.ByStem(files);

    /// <summary>集合级校验项：对整份交付物判一次（不按组拆）。</summary>
    private static bool IsSetLevel(string key) => key is "files.count" or "files.count.max";

    /// <summary>某个校验项是否适用于这一组产物（不适用就跳过，别制造噪音）。</summary>
    private static bool Applies(ArtifactGroups.Group g, string key) => key switch
    {
        "pdf.pages" or "pdf.pages.max" or "pdf.size" => g.HasPdf,
        // 这几项没有 PDF 时会退回同名 HTML 源求值（同口径），所以有 HTML 也要算适用。
        "pdf.text.min_chars" or "pdf.text.max_chars" or "pdf.required" or "pdf.forbidden" or "pdf.footer.max_chars"
            => g.HasPdf || g.HasHtml,
        "html.font.min_px" or "html.text.min_chars" or "html.text.max_chars" or "html.text.section_item_min_chars"
            => g.HasHtml,
        "pptx.slides" or "pptx.slides.max" or "pptx.aspect" or "pptx.charts.min" or "pptx.workbooks.min" or "pptx.required"
            => g.HasPptx,
        "doc.contains" or "doc.forbidden" or "doc.min_chars" => g.HasDoc,
        _ => false,
    };

    /// <summary>校验上下文：把同一批校验项里的字数区间提出来，报错时给出可执行的目标。</summary>
    private sealed record CheckContext(int? MinChars, int? MaxChars)
    {
        public static CheckContext From(IReadOnlyList<CheckItem> items)
        {
            int? min = null, max = null;
            foreach (var it in items)
            {
                if ((it.Key == "html.text.min_chars" || it.Key == "pdf.text.min_chars")
                    && int.TryParse(it.Value.Trim(), out var m)) min = min is null ? m : Math.Min(min.Value, m);
                if ((it.Key == "html.text.max_chars" || it.Key == "pdf.text.max_chars")
                    && int.TryParse(it.Value.Trim(), out var x)) max = max is null ? x : Math.Max(max.Value, x);
            }
            return new CheckContext(min, max);
        }

        /// <summary>人话版的目标区间：告诉模型「压到多少字」。</summary>
        public string Target => (MinChars, MaxChars) switch
        {
            (null, null) => "按规范正文容量",
            (null, var mx) => $"≤{mx}",
            (var mn, null) => $"≥{mn}",
            _ => $"{MinChars}~{MaxChars}",
        };
    }

    public static DeliveryCheckReport Check(IReadOnlyList<string> files, IReadOnlyList<CheckItem> items)
    {
        var list = (files ?? Array.Empty<string>()).Where(f => !string.IsNullOrWhiteSpace(f)).ToList();
        var results = new List<DeliveryCheckResult>();
        var groups = Groups(list);
        var ctx = CheckContext.From(items ?? Array.Empty<CheckItem>());
        foreach (var it in items ?? Array.Empty<CheckItem>())
        {
            try
            {
                if (IsSetLevel(it.Key.ToLowerInvariant())) { results.Add(Apply(list, it, ctx, null, groups.Count)); continue; }
                var applied = 0;
                foreach (var g in groups)
                {
                    if (!Applies(g, it.Key.ToLowerInvariant())) continue;
                    applied++;
                    results.Add(Apply(g.Files, it, ctx, g.Label, groups.Count));
                }
                // 一份都不适用 → 退回整集合求值：如实报 unknown，而不是静默跳过
                // （否则「只交 .md 就绕过字数下限」的老洞会重新出现）。
                if (applied == 0) results.Add(Apply(list, it, ctx, null, groups.Count));
            }
            catch (Exception e) { results.Add(new DeliveryCheckResult(it.Key, it.Value, "unknown", "校验执行出错：" + e.Message)); }
        }
        return new DeliveryCheckReport(results);
    }

    private static DeliveryCheckResult Apply(IReadOnlyList<string> files, CheckItem it, CheckContext ctx, string? label, int groupCount)
    {
        var r = ApplyCore(files, it, ctx);
        // 多组交付物时给结论挂上「是哪一份」——否则用户只看到一堆红项，不知道该改哪个文件。
        return groupCount > 1 && label != null ? r with { Detail = $"【{label}】{r.Detail}" } : r;
    }

    private static DeliveryCheckResult ApplyCore(IReadOnlyList<string> files, CheckItem it, CheckContext ctx)
    {
        var key = it.Key.ToLowerInvariant();
        var val = it.Value.Trim();
        switch (key)
        {
            case "files.count":
                {
                    if (!int.TryParse(val, out var n)) return new(it.Key, val, "unknown", "无法解析为整数");
                    return files.Count >= n
                        ? new(it.Key, val, "pass", $"交付文件 {files.Count} 个（要求 ≥{n}）")
                        : new(it.Key, val, "fail", $"交付文件 {files.Count} 个，少于要求的 {n} 个");
                }
            case "files.count.max":
                {
                    if (!int.TryParse(val, out var n)) return new(it.Key, val, "unknown", "无法解析为整数");
                    return files.Count <= n
                        ? new(it.Key, val, "pass", $"交付文件 {files.Count} 个（要求 ≤{n}）")
                        : new(it.Key, val, "fail", $"交付文件 {files.Count} 个，超过上限 {n} 个");
                }
            case "pdf.pages":
            case "pdf.pages.max":
                {
                    var pdf = files.FirstOrDefault(f => f.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase));
                    if (pdf == null) return new(it.Key, val, "unknown", "交付物里没有 PDF 文件");
                    var pages = PdfInspect.PageCount(pdf);
                    if (pages == null) return new(it.Key, val, "unknown", "无法从 PDF 解析页数");
                    if (key == "pdf.pages")
                    {
                        if (!int.TryParse(val, out var n)) return new(it.Key, val, "unknown", "无法解析为整数");
                        if (pages == n) return new(it.Key, val, "pass", $"PDF 共 {pages} 页");
                        // **必须报出「当前多少字」**：只说「2 页」的话模型不知道该删多少，
                        // 2026-11-19 线上收到「2 页」后另写了一份更长的（3999 字符），照样 2 页。
                        var chars = VisibleCharCount(files);
                        return new(it.Key, val, "fail", $"PDF 共 {pages} 页，要求恰好 {n} 页：内容超出单页容量"
                            + $"（当前可见正文 {chars} 字符，单页目标 {ctx.Target} 字符），请压缩正文后重新导出"
                            + "（先删重复措辞与次要修饰，再删次要论据；保留：核心结论、关键数据、六条核心竞争力及其证据、"
                            + "三组问题与成果、退出路径与触发条件、风险与应对、数据来源与日期、口径与待核）");
                    }
                    if (!int.TryParse(val, out var mx)) return new(it.Key, val, "unknown", "无法解析为整数");
                    return pages <= mx ? new(it.Key, val, "pass", $"PDF 共 {pages} 页（上限 {mx}）") : new(it.Key, val, "fail", $"PDF 共 {pages} 页，超过上限 {mx} 页");
                }
            case "pdf.size":
                {
                    var pdf = files.FirstOrDefault(f => f.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase));
                    if (pdf == null) return new(it.Key, val, "unknown", "交付物里没有 PDF 文件");
                    var box = PdfInspect.MediaBox(pdf);
                    if (box == null) return new(it.Key, val, "unknown", "无法从 PDF 解析页面尺寸");
                    var (w, h) = box.Value;
                    var a4 = Math.Abs(w - 595.28) <= 4 && Math.Abs(h - 841.89) <= 4;
                    var a4l = Math.Abs(w - 841.89) <= 4 && Math.Abs(h - 595.28) <= 4;
                    var want = val.ToUpperInvariant();
                    bool ok = want switch
                    {
                        "A4" => a4 || a4l,
                        "A4-PORTRAIT" => a4,
                        "A4-LANDSCAPE" => a4l,
                        _ => false,
                    };
                    var detail = $"页面 {w:0.##}×{h:0.##} pt（要求 {val}）";
                    if (!ok && want != "A4" && want != "A4-PORTRAIT" && want != "A4-LANDSCAPE") return new(it.Key, val, "unknown", detail + "（未识别的尺寸要求）");
                    return ok ? new(it.Key, val, "pass", detail) : new(it.Key, val, "fail", detail);
                }
            case "pdf.text.min_chars":
                {
                    var pdf = files.FirstOrDefault(f => f.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase));
                    if (pdf == null)
                    {
                        // **没有 PDF 也要能判** —— 此前直接 unknown，等于「只交 HTML 就能绕过字数下限」。
                        // 现在退回用 HTML 源求值（同一口径：可见文本、非空白字符数）。
                        var htmlOnly = HtmlSource(files);
                        if (htmlOnly == null) return new(it.Key, val, "unknown", "交付物里没有 PDF，也没有可检查的 HTML 源");
                        if (!int.TryParse(val, out var minHtml)) return new(it.Key, val, "unknown", "无法解析为整数");
                        var visibleHtml = WebTools.HtmlToText(File.ReadAllText(htmlOnly));
                        var countHtml = visibleHtml.Count(ch => !char.IsWhiteSpace(ch));
                        return countHtml >= minHtml
                            ? new(it.Key, val, "pass", $"可见正文 {countHtml} 字符（来源：HTML 源，下限 {minHtml}）")
                            : new(it.Key, val, "fail", $"可见正文 {countHtml} 字符，少于下限 {minHtml}（来源：HTML 源）");
                    }
                    if (!int.TryParse(val, out var min)) return new(it.Key, val, "unknown", "无法解析为整数");
                    var src = TextOf(pdf);
                    if (src.Text == null || !src.Reliable) return new(it.Key, val, "unknown", $"文本提取不可靠（来源：{src.Source}）");
                    var visible = src.Source == "同名 HTML 源" ? WebTools.HtmlToText(src.Text) : src.Text;
                    var count = visible.Count(ch => !char.IsWhiteSpace(ch));
                    return count >= min
                        ? new(it.Key, val, "pass", $"可见正文 {count} 字符（来源：{src.Source}，下限 {min}）")
                        : new(it.Key, val, "fail", $"可见正文 {count} 字符，少于下限 {min}（来源：{src.Source}）");
                }
            case "html.text.min_chars":
                {
                    var html = HtmlSource(files);
                    if (html == null) return new(it.Key, val, "unknown", "交付物里没有可检查的 HTML 源文件");
                    if (!int.TryParse(val, out var min)) return new(it.Key, val, "unknown", "无法解析为整数");
                    var visible = WebTools.HtmlToText(File.ReadAllText(html));
                    var count = visible.Count(ch => !char.IsWhiteSpace(ch));
                    return count >= min
                        ? new(it.Key, val, "pass", $"可见正文 {count} 字符（HTML 源，下限 {min}）")
                        : new(it.Key, val, "fail", $"可见正文 {count} 字符，少于下限 {min}（HTML 源）");
                }
            case "html.text.max_chars":
            case "pdf.text.max_chars":
                {
                    // 上限闸门：超量的一页纸必然溢出单页版面（瑶光对照判例——4796 字符把第七节和页脚挤出页面）。
                    // pdf 变体在交付物没有 PDF 时同样退回 HTML 源求值，与 min_chars 同口径，不让「只交 HTML」绕过。
                    var html = HtmlSource(files);
                    if (html == null) return new(it.Key, val, "unknown", "交付物里没有可检查的 HTML 源文件");
                    if (!int.TryParse(val, out var max)) return new(it.Key, val, "unknown", "无法解析为整数");
                    var visible = WebTools.HtmlToText(File.ReadAllText(html));
                    var count = visible.Count(ch => !char.IsWhiteSpace(ch));
                    return count <= max
                        ? new(it.Key, val, "pass", $"可见正文 {count} 字符（HTML 源，上限 {max}）")
                        : new(it.Key, val, "fail", $"可见正文 {count} 字符，超过上限 {max}——一页装不下，正文必然溢出。请压缩后重写同一文件"
                            + "（先删重复措辞与同义改写，再删次要修饰与次要论据；必须保留：核心结论、关键数据、六条核心竞争力及其证据、"
                            + "三组问题与成果、退出路径与触发条件、风险与应对、数据来源与日期、口径与待核）");
                }
            case "html.text.section_item_min_chars":
                {
                    // 写法：html.text.section_item_min_chars = 二、核心竞争力|18
                    // 含义：指定小节里的**每一条**都必须至少这么长（可读字符数）。
                    // 用来卡「每条只写一句短语」——那正是「有结构、没内容」的典型形态。
                    var html = HtmlSource(files);
                    if (html == null) return new(it.Key, val, "unknown", "交付物里没有可检查的 HTML 源文件");
                    var parts = val.Split('|', 2);
                    if (parts.Length != 2) return new(it.Key, val, "unknown", "写法应为「小节标题|最小字数」");
                    var title = parts[0].Trim();
                    if (!int.TryParse(parts[1].Trim(), out var minItem)) return new(it.Key, val, "unknown", "最小字数无法解析为整数");
                    var source = File.ReadAllText(html);
                    var idx = source.IndexOf(title, StringComparison.Ordinal);
                    if (idx < 0) return new(it.Key, val, "unknown", $"HTML 里没有找到小节「{title}」");
                    var rest = source[idx..];
                    var next = NextSection.Match(rest);
                    var section = next.Success ? rest[..next.Index] : rest;
                    var items = SectionItems.Matches(section).Select(m => StripTags(m.Groups[1].Value)).Where(s => s.Length > 0).ToList();
                    if (items.Count == 0) return new(it.Key, val, "unknown", $"小节「{title}」里没有可解析的条目");
                    var shortest = items.OrderBy(s => s.Count(ch => !char.IsWhiteSpace(ch))).First();
                    var len = shortest.Count(ch => !char.IsWhiteSpace(ch));
                    return len >= minItem
                        ? new(it.Key, val, "pass", $"「{title}」共 {items.Count} 条，最短 {len} 字符（下限 {minItem}）")
                        : new(it.Key, val, "fail", $"「{title}」共 {items.Count} 条，最短的一条仅 {len} 字符，低于下限 {minItem}：{Trim20(shortest)}");
                }
            case "pdf.footer.no_zero_hits":
                {
                    // 页脚的「数据来源与日期」段里**不得出现零结果的检索记录**。
                    //
                    // 2026-11-19 线上实锤：模型把四条「0 命中」的检索过程逐条抄进了来源栏
                    // （跨会话研究库 0 命中 / 项目库无匹配 / 附件目录为空 / 工作区全文检索 0 命中）——
                    // 形式上没超 520 字配额，但**全是零结果**，对读者零信息量，页面看着像堆了一堵检索日志。
                    // 规则：来源栏只写**实际取到**的资料（标题 + 定位 + 日期）；查不到的事实
                    // 用「口径与待核」一句话说明即可，不要在来源栏留下检索痕迹。
                    var src = VisibleText(files);
                    if (src == null) return new(it.Key, val, "unknown", "拿不到可见正文（缺 PDF 也没有同名 HTML 源）");
                    var at = src.IndexOf(FooterMarker, StringComparison.Ordinal);
                    if (at < 0) return new(it.Key, val, "unknown", $"正文里没有找到页脚起点「{FooterMarker}」");
                    var footer = src[at..];
                    // **扫整个页脚，不按「口径与待核」标签切段**：固定版式是两栏布局，
                    // 两个栏标题可能都排在内容之前 → 按标签切会切出空段，校验形同虚设。
                    // 措辞取「零结果计数」类说法，不取「未检索到」这类**合法的待核表述**。
                    var hits = ZeroHitPhrases.Where(p => footer.Contains(p, StringComparison.Ordinal)).ToList();
                    if (hits.Count == 0) return new(it.Key, val, "pass", $"页脚没有零结果检索记录（{footer.Count(ch => !char.IsWhiteSpace(ch))} 字符）");
                    return new(it.Key, val, "fail", $"页脚有 {hits.Count} 条零结果检索记录（{string.Join("、", hits)}）——"
                        + "来源栏只写**实际取到**的资料（标题 + 定位 + 日期）；查不到的事实用「口径与待核」一句话说明即可，"
                        + "不要把检索痕迹留在页脚里（那看着像堆了一堵检索日志）");
                }
            case "pdf.footer.max_chars":
                {
                    var src = VisibleText(files);
                    if (src == null) return new(it.Key, val, "unknown", "拿不到可见正文（缺 PDF 也没有同名 HTML 源）");
                    if (!int.TryParse(val, out var max)) return new(it.Key, val, "unknown", "无法解析为整数");
                    var at = src.IndexOf(FooterMarker, StringComparison.Ordinal);
                    if (at < 0) return new(it.Key, val, "unknown", $"正文里没有找到页脚起点「{FooterMarker}」");
                    var footer = src[at..];
                    var count = footer.Count(ch => !char.IsWhiteSpace(ch));
                    return count <= max
                        ? new(it.Key, val, "pass", $"页脚 {count} 字符（上限 {max}）")
                        : new(it.Key, val, "fail", $"页脚 {count} 字符，超过上限 {max}：页脚只需列关键来源（≤6 条）与主要待核项（≤5 条，每条 ≤60 字），"
                            + "不要把逐条检索记录抄进来");
                }
            case "html.font.min_px":
                {
                    var html = HtmlSource(files);
                    if (html == null) return new(it.Key, val, "unknown", "交付物里没有可检查的 HTML 源文件");
                    if (!double.TryParse(val, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var min))
                        return new(it.Key, val, "unknown", "无法解析为像素数");
                    var sizes = FontSizeRe.Matches(File.ReadAllText(html)).Select(m => double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)).ToList();
                    if (sizes.Count == 0) return new(it.Key, val, "unknown", "HTML 中未找到可解析的 px 字号");
                    var actual = sizes.Min();
                    return actual >= min
                        ? new(it.Key, val, "pass", $"最小声明字号 {actual:0.##}px（下限 {min:0.##}px）")
                        : new(it.Key, val, "fail", $"最小声明字号 {actual:0.##}px，低于下限 {min:0.##}px");
                }
            case "pdf.required":
            case "pdf.forbidden":
                {
                    var pdf = files.FirstOrDefault(f => f.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase));
                    if (pdf == null) return new(it.Key, val, "unknown", "交付物里没有 PDF 文件");
                    var src = TextOf(pdf);
                    if (src.Text == null) return new(it.Key, val, "unknown", "无法提取 PDF 文本（已尝试同名 HTML 源与 PDF 文本层）");
                    // 「无法判定」与「判定为不通过」必须分开：文本不可靠或为空时只能报 unknown，不能报 fail。
                    if (!src.Reliable) return new(it.Key, val, "unknown", $"文本提取不可靠（来源：{src.Source}），未能自动判定「{val}」");
                    if (src.Text.Length == 0) return new(it.Key, val, "unknown", $"提取到的文本为空（来源：{src.Source}），无法自动判定「{val}」");
                    var hit = src.Text.Contains(val, StringComparison.Ordinal);
                    if (key == "pdf.required")
                        return hit ? new(it.Key, val, "pass", $"PDF 含指定内容（来源：{src.Source}）") : new(it.Key, val, "fail", $"PDF 未找到指定内容（来源：{src.Source}）");
                    return hit ? new(it.Key, val, "fail", $"PDF 出现了不应出现的内容（来源：{src.Source}）") : new(it.Key, val, "pass", $"PDF 未出现禁止内容（来源：{src.Source}）");
                }
            case "pptx.slides":
            case "pptx.slides.max":
                {
                    var ppt = files.FirstOrDefault(f => f.EndsWith(".pptx", StringComparison.OrdinalIgnoreCase));
                    if (ppt == null) return new(it.Key, val, "unknown", "交付物里没有 PPTX 文件");
                    var n = PptxInspect.SlideCount(ppt);
                    if (n == null) return new(it.Key, val, "unknown", "无法从 PPTX 解析幻灯片数");
                    if (key == "pptx.slides")
                    {
                        if (!int.TryParse(val, out var eq)) return new(it.Key, val, "unknown", "无法解析为整数");
                        return n == eq ? new(it.Key, val, "pass", $"PPTX 共 {n} 页") : new(it.Key, val, "fail", $"PPTX 共 {n} 页，要求恰好 {eq} 页");
                    }
                    if (!int.TryParse(val, out var mx)) return new(it.Key, val, "unknown", "无法解析为整数");
                    return n <= mx ? new(it.Key, val, "pass", $"PPTX 共 {n} 页（上限 {mx}）") : new(it.Key, val, "fail", $"PPTX 共 {n} 页，超过上限 {mx} 页");
                }
            case "pptx.charts.min":
            case "pptx.workbooks.min":
                {
                    var ppt = files.FirstOrDefault(f => f.EndsWith(".pptx", StringComparison.OrdinalIgnoreCase));
                    if (ppt == null) return new(it.Key, val, "unknown", "交付物里没有 PPTX 文件");
                    if (!int.TryParse(val, out var min)) return new(it.Key, val, "unknown", "无法解析为整数");
                    int actual;
                    try
                    {
                        using var zip = ZipFile.OpenRead(ppt);
                        actual = key.StartsWith("pptx.charts", StringComparison.Ordinal)
                            ? zip.Entries.Count(e => Regex.IsMatch(e.FullName, @"^ppt/charts/chart\d+\.xml$"))
                            : zip.Entries.Count(e => e.FullName.StartsWith("ppt/embeddings/", StringComparison.Ordinal) && e.FullName.EndsWith(".xlsx", StringComparison.Ordinal));
                    }
                    catch (Exception)
                    {
                        return new(it.Key, val, "unknown", "无法读取 PPTX 包结构");
                    }
                    return actual >= min
                        ? new(it.Key, val, "pass", $"PPTX 含 {actual} 个（要求 ≥{min}）")
                        : new(it.Key, val, "fail", $"PPTX 含 {actual} 个，少于要求的 {min} 个");
                }
            case "pptx.aspect":
                {
                    var ppt = files.FirstOrDefault(f => f.EndsWith(".pptx", StringComparison.OrdinalIgnoreCase));
                    if (ppt == null) return new(it.Key, val, "unknown", "交付物里没有 PPTX 文件");
                    var ratio = PptxInspect.AspectRatio(ppt);
                    if (ratio == null) return new(it.Key, val, "unknown", "无法从 PPTX 解析页面尺寸");
                    var want = val.Trim();
                    var actual = ratio.Value;
                    bool ok = want switch
                    {
                        "16:9" => Math.Abs(actual - 16.0 / 9.0) < 0.02,
                        "4:3" => Math.Abs(actual - 4.0 / 3.0) < 0.02,
                        _ => false,
                    };
                    if (want != "16:9" && want != "4:3") return new(it.Key, val, "unknown", $"未识别的宽高比要求 {want}");
                    return ok ? new(it.Key, val, "pass", $"页面比例 {actual:0.###}（要求 {want}）") : new(it.Key, val, "fail", $"页面比例 {actual:0.###}，要求 {want}");
                }
            case "pptx.required":
                {
                    var ppt = files.FirstOrDefault(f => f.EndsWith(".pptx", StringComparison.OrdinalIgnoreCase));
                    if (ppt == null) return new(it.Key, val, "unknown", "交付物里没有 PPTX 文件");
                    var txt = PptxInspect.ExtractText(ppt);
                    if (txt == null) return new(it.Key, val, "unknown", "无法提取 PPTX 文本");
                    return txt.Contains(val, StringComparison.Ordinal)
                        ? new(it.Key, val, "pass", "PPTX 含指定内容")
                        : new(it.Key, val, "fail", "PPTX 未找到指定内容");
                }
            case "doc.contains":
            case "doc.forbidden":
            case "doc.min_chars":
                {
                    var txt = DocumentText(files);
                    if (txt == null) return new(it.Key, val, "unknown", "交付物里没有可读文本的文档");
                    if (key == "doc.min_chars")
                    {
                        if (!int.TryParse(val, out var min)) return new(it.Key, val, "unknown", "无法解析为整数");
                        return txt.Length >= min ? new(it.Key, val, "pass", $"正文字符 {txt.Length}（下限 {min}）") : new(it.Key, val, "fail", $"正文字符 {txt.Length}，少于下限 {min}");
                    }
                    var hit = txt.Contains(val, StringComparison.Ordinal);
                    if (key == "doc.contains")
                        return hit ? new(it.Key, val, "pass", "文档含指定内容") : new(it.Key, val, "fail", "文档未找到指定内容");
                    return hit ? new(it.Key, val, "fail", "文档出现了不应出现的内容") : new(it.Key, val, "pass", "文档未出现禁止内容");
                }
            default:
                return new(it.Key, val, "unknown", "未实现的校验项");
        }
    }

    private static readonly Regex FontSizeRe = new(@"(?:font-size|--(?:body|table|minor)-size)\s*:\s*(?:calc\s*\(\s*)?(\d+(?:\.\d+)?)px", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static string? HtmlSource(IReadOnlyList<string> files)
    {
        var pdf = files.FirstOrDefault(f => f.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase));
        if (pdf != null)
        {
            var same = Path.ChangeExtension(pdf, ".html");
            if (File.Exists(same)) return same;
        }
        return files.FirstOrDefault(f => f.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".htm", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 「零结果检索记录」的说法：这些出现在页脚里对读者零信息量，只暴露检索过程。
    /// 只取**零结果计数**类措辞 —— 不取「未检索到」「未披露」这类合法的待核/口径表述。
    /// </summary>
    private static readonly string[] ZeroHitPhrases =
    {
        // **带空格与不带空格两种写法都要** —— 真实正文写的是「跨会话研究库检索0命中（2026-11-19…）」，
        // 中间没有空格，只写「0 命中」会漏判。
        "0命中", "0 命中", "命中0条", "命中 0 条", "检索0条", "检索 0 条",
        "没有命中", "无命中", "未命中", "无匹配", "检索结果为空", "结果为空", "全部为空",
    };

    /// <summary>页脚起点标记（「数据来源与日期」）；页脚上限校验从这里起算。</summary>
    private const string FooterMarker = PdfRenderer.FooterMarker;

    /// <summary>
    /// 可见正文文本（取 PDF 的同名 HTML 源优先，其次 PDF 文本层）；拿不到返回 null。
    /// </summary>
    private static string? VisibleText(IReadOnlyList<string> files)
    {
        var html = HtmlSource(files);
        if (html != null)
        {
            try { return WebTools.HtmlToText(File.ReadAllText(html)); } catch (IOException) { }
        }
        var pdf = files.FirstOrDefault(f => f.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase));
        if (pdf == null) return null;
        var src = TextOf(pdf);
        if (src.Text == null || !src.Reliable) return null;
        return src.Source == "同名 HTML 源" ? WebTools.HtmlToText(src.Text) : src.Text;
    }

    /// <summary>
    /// 可见正文字数（与 html.text.min_chars / pdf.text.min_chars 同口径：整篇可见文本、去空白）。
    /// 用于报错时告诉模型「当前多少字、目标多少字」。
    /// </summary>
    private static int VisibleCharCount(IReadOnlyList<string> files)
    {
        var text = VisibleText(files);
        return text == null ? 0 : text.Count(ch => !char.IsWhiteSpace(ch));
    }

    /// <summary>文本来源：正文 + 是否可靠 + 来源说明（要如实写进结论里）。</summary>
    private sealed record TextSource(string? Text, bool Reliable, string Source);

    /// <summary>小节内条目的常见写法：列表项、卡片段落（class="tx"）、以及独立段落。</summary>
    private static readonly Regex SectionItems = new(@"<li[^>]*>(.*?)</li>|<div[^>]*class=""[^""]*\btx\b[^""]*""[^>]*>(.*?)</div>|<p[^>]*>(.*?)</p>", RegexOptions.Singleline | RegexOptions.IgnoreCase);

    /// <summary>下一个编号小节标题（一、二、三…）。用于截断当前小节的内容范围。</summary>
    private static readonly Regex NextSection = new(@"<(?:b|strong|h[1-6])[^>]*>\s*[一二三四五六七八九十]+、", RegexOptions.Compiled);

    /// <summary>取条目的第一组非空捕获（li / tx / p 三种写法）。</summary>
    private static string StripTags(string fragment)
    {
        var m = SectionItems.Match(fragment);
        var body = m.Success
            ? (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value)
            : fragment;
        body = System.Net.WebUtility.HtmlDecode(Regex.Replace(body, "<[^>]+>", " "));
        return Regex.Replace(body, @"\s+", " ").Trim();
    }

    /// <summary>截断成 20 字以内（给结论用，别把整条都贴出来）。</summary>
    private static string Trim20(string s) => s.Length <= 20 ? s : s[..20] + "…";

    /// <summary>
    /// 取文本：优先可读源文件。
    /// 同名 HTML 只在「最后写入时间不晚于 PDF」时才允许兜底——生成 PDF 时会同时产出同名 HTML，
    /// 若 HTML 反而更新，说明两者已分叉，拿它判定就与 PDF 无关了（那会得出与交付物不符的结论）。
    /// </summary>
    private static TextSource TextOf(string pdf)
    {
        var html = Path.ChangeExtension(pdf, ".html");
        if (File.Exists(html))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(html) <= File.GetLastWriteTimeUtc(pdf))
                    return new TextSource(File.ReadAllText(html), true, "同名 HTML 源");
            }
            catch { /* 读不了就退回 PDF 文本层 */ }
        }
        var txt = PdfInspect.ExtractText(pdf);
        if (txt == null) return new TextSource(null, false, "PDF 文本层");
        return new TextSource(txt, PdfInspect.TextReliable(pdf), "PDF 文本层");
    }

    /// <summary>交付物里的文本类文件正文（Markdown / 文本 / HTML / DOCX）。</summary>
    private static string? DocumentText(IReadOnlyList<string> files)
    {
        foreach (var f in files)
        {
            var ext = Path.GetExtension(f).ToLowerInvariant();
            try
            {
                if (ext is ".md" or ".txt" or ".html" or ".htm") return File.ReadAllText(f);
                if (ext == ".docx") { var t = DocxInspect.ExtractText(f); if (!string.IsNullOrEmpty(t)) return t; }
            }
            catch { }
        }
        return null;
    }
}

/// <summary>PDF 轻量检查：页数、页面尺寸、文本（尽力而为）。</summary>
public static class PdfInspect
{
    private static readonly Regex CountRe = new(@"/Type\s*/Pages[^>]*?/Count\s+(\d+)", RegexOptions.Singleline);
    private static readonly Regex CountRe2 = new(@"/Count\s+(\d+)[^>]*?/Type\s*/Pages", RegexOptions.Singleline);
    private static readonly Regex PageRe = new(@"/Type\s*/Page(?![s])", RegexOptions.Compiled);
    private static readonly Regex MediaRe = new(@"/MediaBox\s*\[\s*([-\d.]+)\s+([-\d.]+)\s+([-\d.]+)\s+([-\d.]+)", RegexOptions.Compiled);

    public static int? PageCount(string path)
    {
        try
        {
            var raw = File.ReadAllText(path, Encoding.Latin1);
            var max = 0;
            foreach (Match m in CountRe.Matches(raw)) if (int.TryParse(m.Groups[1].Value, out var c) && c > max) max = c;
            foreach (Match m in CountRe2.Matches(raw)) if (int.TryParse(m.Groups[1].Value, out var c) && c > max) max = c;
            if (max > 0) return max;
            var n = PageRe.Matches(raw).Count;
            return n > 0 ? n : null;
        }
        catch { return null; }
    }

    /// <summary>页面尺寸（pt）。</summary>
    public static (double W, double H)? MediaBox(string path)
    {
        try
        {
            var raw = File.ReadAllText(path, Encoding.Latin1);
            var m = MediaRe.Match(raw);
            if (!m.Success) return null;
            var x0 = double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            var y0 = double.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
            var x1 = double.Parse(m.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture);
            var y1 = double.Parse(m.Groups[4].Value, System.Globalization.CultureInfo.InvariantCulture);
            return (Math.Abs(x1 - x0), Math.Abs(y1 - y0));
        }
        catch { return null; }
    }

    /// <summary>提取 PDF 文本（仅 ASCII 字面串；中文子集字体会抽不到）。</summary>
    public static string? ExtractText(string path)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            var latin = Encoding.Latin1.GetString(bytes);
            var sb = new StringBuilder();
            foreach (Match m in System.Text.RegularExpressions.Regex.Matches(latin, @"\((?:\\.|[^\\()])*\)"))
                sb.Append(m.Value[1..^1]);
            // 解压 FlateDecode 内容流后再抽一遍
            foreach (var chunk in Streams(latin, bytes))
            {
                foreach (Match m in System.Text.RegularExpressions.Regex.Matches(chunk, @"\((?:\\.|[^\\()])*\)"))
                    sb.Append(m.Value[1..^1]);
                sb.Append(' ');
            }
            var t = sb.ToString().Trim();
            return t.Length == 0 ? null : t;
        }
        catch { return null; }
    }

    /// <summary>文本提取是否可靠（PDF 里出现 CID/嵌入子集字体时不可靠）。</summary>
    public static bool TextReliable(string path)
    {
        try
        {
            var raw = File.ReadAllText(path, Encoding.Latin1);
            // 有 ToUnicode 且内容流出现 2 字节 CID 十六进制串 → 中文走的是子集字体映射
            var hasToUnicode = raw.Contains("/ToUnicode");
            var hasCid = System.Text.RegularExpressions.Regex.IsMatch(raw, @"<[0-9A-Fa-f]{4,}>\s*Tj");
            if (hasToUnicode && hasCid) return false;
            return true;
        }
        catch { return false; }
    }

    private static IEnumerable<string> Streams(string latin, byte[] bytes)
    {
        var idx = 0;
        while (true)
        {
            var s = latin.IndexOf("stream", idx, StringComparison.Ordinal);
            if (s < 0) yield break;
            var dataStart = s + 6;
            if (dataStart < latin.Length && latin[dataStart] == '\r') dataStart++;
            if (dataStart < latin.Length && latin[dataStart] == '\n') dataStart++;
            var e = latin.IndexOf("endstream", dataStart, StringComparison.Ordinal);
            if (e < 0) yield break;
            var len = e - dataStart;
            if (len > 0 && len < bytes.Length)
            {
                var text = Inflate(bytes, dataStart, len);
                if (text != null) yield return text;
            }
            idx = e + 9;
        }
    }

    /// <summary>解压上限：超过就立刻中止（解压炸弹防护）。</summary>
    private const int MaxInflateBytes = 20_000_000;

    /// <summary>尝试把 FlateDecode 流解压成文本（失败返回 null）。</summary>
    private static string? Inflate(byte[] bytes, int offset, int length)
    {
        try
        {
            using var ms = new MemoryStream(bytes, offset + 2, length - 2);   // 跳过 2 字节 zlib 头
            using var ds = new System.IO.Compression.DeflateStream(ms, System.IO.Compression.CompressionMode.Decompress);
            using var outMs = new MemoryStream();
            // 边解压边计数：先解完再判断上限的话，高压缩比数据会在判断之前吃满内存。
            var buf = new byte[64 * 1024];
            long total = 0;
            int n;
            while ((n = ds.Read(buf, 0, buf.Length)) > 0)
            {
                total += n;
                if (total > MaxInflateBytes) return null;
                outMs.Write(buf, 0, n);
            }
            if (outMs.Length == 0) return null;
            return Encoding.Latin1.GetString(outMs.ToArray());
        }
        catch { return null; }
    }
}

/// <summary>PPTX 轻量检查：幻灯片数、宽高比、文本。</summary>
public static class PptxInspect
{
    public static int? SlideCount(string path)
    {
        try
        {
            using var zip = ZipFile.OpenRead(path);
            var entry = zip.GetEntry("ppt/presentation.xml");
            if (entry == null) return null;
            using var sr = new StreamReader(entry.Open());
            var xml = sr.ReadToEnd();
            var m = System.Text.RegularExpressions.Regex.Match(xml, @"<p:sldIdLst>(.*?)</p:sldIdLst>", System.Text.RegularExpressions.RegexOptions.Singleline);
            if (m.Success) return System.Text.RegularExpressions.Regex.Matches(m.Groups[1].Value, "<p:sldId[ >]").Count;
            var cnt = System.Text.RegularExpressions.Regex.Matches(xml, "<p:sldId[ >]").Count;
            return cnt > 0 ? cnt : null;
        }
        catch { return null; }
    }

    public static double? AspectRatio(string path)
    {
        try
        {
            using var zip = ZipFile.OpenRead(path);
            var entry = zip.GetEntry("ppt/presentation.xml");
            if (entry == null) return null;
            using var sr = new StreamReader(entry.Open());
            var xml = sr.ReadToEnd();
            var m = System.Text.RegularExpressions.Regex.Match(xml, @"<p:sldSz[^>]*cx=""(\d+)""[^>]*cy=""(\d+)""");
            if (!m.Success) return null;
            var cx = double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            var cy = double.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
            if (cy <= 0) return null;
            return cx / cy;
        }
        catch { return null; }
    }

    public static string? ExtractText(string path)
    {
        try
        {
            using var zip = ZipFile.OpenRead(path);
            var sb = new StringBuilder();
            foreach (var entry in zip.Entries.Where(e => e.FullName.StartsWith("ppt/slides/slide", StringComparison.OrdinalIgnoreCase) && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)).OrderBy(e => e.FullName, StringComparer.Ordinal))
            {
                using var sr = new StreamReader(entry.Open());
                var xml = sr.ReadToEnd();
                foreach (Match m in System.Text.RegularExpressions.Regex.Matches(xml, @"<a:t>(.*?)</a:t>", System.Text.RegularExpressions.RegexOptions.Singleline))
                    sb.Append(System.Net.WebUtility.HtmlDecode(m.Groups[1].Value)).Append('\n');
            }
            return sb.Length == 0 ? null : sb.ToString();
        }
        catch { return null; }
    }
}

/// <summary>DOCX 文本提取。</summary>
public static class DocxInspect
{
    public static string? ExtractText(string path)
    {
        try
        {
            using var zip = ZipFile.OpenRead(path);
            var entry = zip.GetEntry("word/document.xml");
            if (entry == null) return null;
            using var sr = new StreamReader(entry.Open());
            var xml = sr.ReadToEnd();
            var sb = new StringBuilder();
            foreach (Match m in System.Text.RegularExpressions.Regex.Matches(xml, @"<w:t[^>]*>(.*?)</w:t>", System.Text.RegularExpressions.RegexOptions.Singleline))
                sb.Append(System.Net.WebUtility.HtmlDecode(m.Groups[1].Value));
            return sb.Length == 0 ? null : sb.ToString();
        }
        catch { return null; }
    }
}

/// <summary>内核用的交付校验执行器（把静态校验器包成依赖注入接口）。</summary>
public sealed class FileDeliveryChecker : IDeliveryChecker
{
    public IReadOnlyList<string> Issues(IReadOnlyList<string> files, IReadOnlyList<CheckItem> items)
    {
        if (items == null || items.Count == 0) return Array.Empty<string>();
        var report = DeliveryChecker.Check(files, items);
        var list = new List<string>();
        foreach (var r in report.Results)
        {
            if (r.Verdict == "fail") list.Add($"校验未通过：{r.Key} = {r.Value}（{r.Detail}）");
            else if (r.Verdict == "unknown") list.Add($"校验无法自动判定：{r.Key} = {r.Value}（{r.Detail}），请人工确认");
        }
        return list;
    }
}