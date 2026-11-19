using System.Text.Json;
using System.Text.Json.Serialization;

namespace YGServer.Kernel;

public static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        WriteIndented = false,
    };
    public static string Serialize<T>(T v) => JsonSerializer.Serialize(v, Options);
    public static T? Deserialize<T>(string s) => JsonSerializer.Deserialize<T>(s, Options);
}

/// <summary>
/// 运行增量日志与检查点（源自 RunJournal / TaskResultStore，v2.5.0）。
/// 工具调用意图先于执行写入，每个结果完成即追加；结束检查点覆盖全部消息后才删除日志。
/// </summary>
public sealed class RunJournal
{
    private readonly string _dir;
    private readonly string _journalPath;
    private readonly object _gate = new();
    private int _toolSeq;
    public bool Persist { get; }

    public RunJournal(string runDir, bool persist = true) { _dir = runDir; _journalPath = Path.Combine(runDir, "journal.jsonl"); Persist = persist; }
    public string Dir => _dir;

    public void Begin(IEnumerable<ChatMessage> baseMessages)
    {
        if (!Persist) return;
        Directory.CreateDirectory(_dir);
        lock (_gate) File.WriteAllLines(_journalPath, baseMessages.Select(m => Json.Serialize(new JournalLine("base", m))));
    }

    public void Commit(params ChatMessage[] added)
    {
        if (!Persist || added.Length == 0) return;
        lock (_gate)
        {
            using var fs = new FileStream(_journalPath, FileMode.Append, FileAccess.Write, FileShare.Read);
            using var w = new StreamWriter(fs);
            foreach (var m in added) w.WriteLine(Json.Serialize(new JournalLine("add", m)));
            w.Flush(); fs.Flush(true);
        }
    }

    /// <summary>落盘工具结果全文，返回引用名。</summary>
    public string SaveText(string text)
    {
        Directory.CreateDirectory(_dir);
        var name = $"tool-{Interlocked.Increment(ref _toolSeq):0000}.txt";
        File.WriteAllText(Path.Combine(_dir, name), text);
        return name;
    }

    public string Checkpoint(IEnumerable<ChatMessage> messages)
    {
        Directory.CreateDirectory(_dir);
        // 文件名带 Guid 后缀：同毫秒内的两次写入（毫秒精度时间戳）会互相覆盖，
        // 把上一份检查点直接顶掉。Guid 后缀保证唯一；时间戳前缀保持不变，
        // LatestCheckpoint 仍按文件名字典序取最后一个 = 最新一个。
        var name = $"checkpoint-{DateTime.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}.json";
        var tmp = Path.Combine(_dir, name + ".tmp");
        File.WriteAllText(tmp, Json.Serialize(messages.ToList()));
        File.Move(tmp, Path.Combine(_dir, name), true);
        return name;
    }

    public static List<ChatMessage> LoadCheckpoint(string runDir, string name) =>
        Json.Deserialize<List<ChatMessage>>(File.ReadAllText(Path.Combine(runDir, name))) ?? new();

    public void Finish(bool discardFile)
    {
        if (discardFile && File.Exists(_journalPath)) try { File.Delete(_journalPath); } catch { }
    }

    /// <summary>运行日志的状态（区分「没有日志」与「日志坏了」）。</summary>
    public enum JournalState { Missing, Ok, Torn, Empty, Corrupted }

    /// <summary>日志损坏（不可用）：调用方应回退到检查点，而不是拿着半截上下文继续。</summary>
    public sealed class JournalCorruptedException : Exception
    {
        public string JournalPath { get; }
        public JournalCorruptedException(string message, string journalPath, Exception? inner = null) : base(message, inner)
        { JournalPath = journalPath; }
    }

    /// <summary>
    /// 崩溃后从日志重建。
    ///
    /// 区分三种情况：
    /// · **没有日志** → 返回 null（上层按「无历史」处理）；
    /// · **末行写到一半**（崩溃时的典型形态）→ 容忍，返回已解析出的消息；
    /// · **中间行损坏 / 全损 / 空文件** → 返回 null（上层据此回退到检查点），
    ///   状态可用 <see cref="Inspect"/> 区分，绝不再「静默截断」当成正常日志。
    /// </summary>
    public static List<ChatMessage>? Rebuild(string runDir)
    {
        var path = Path.Combine(runDir, "journal.jsonl");
        if (!File.Exists(path)) return null;
        var lines = File.ReadAllLines(path);
        var list = new List<ChatMessage>();
        var corrupted = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line)) continue;
            ChatMessage? m = null;
            try { var l = Json.Deserialize<JournalLine>(line); m = l?.Message; }
            catch (JsonException) { m = null; }
            if (m != null) { list.Add(m); continue; }
            // 末行损坏：崩溃时写到一半，容忍；中间行损坏：尾部不可信，整份日志作废
            if (i < lines.Length - 1) corrupted = true;
        }
        if (corrupted) return null;      // 上层回退到检查点
        if (list.Count == 0) return null; // 空/全损：与「没有日志」区分开，但同样不能当正常日志用
        return list;
    }

    /// <summary>日志状态（供上层区分「没有日志」与「日志坏了」）。</summary>
    public static JournalState Inspect(string runDir)
    {
        var path = Path.Combine(runDir, "journal.jsonl");
        if (!File.Exists(path)) return JournalState.Missing;
        var lines = File.ReadAllLines(path);
        var count = 0; var nonBlank = 0; var corrupted = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line)) continue;
            nonBlank++;
            try { var l = Json.Deserialize<JournalLine>(line); if (l?.Message != null) { count++; continue; } }
            catch (JsonException) { }
            if (i < lines.Length - 1) corrupted = true;
        }
        if (corrupted) return JournalState.Corrupted;
        if (count == 0) return JournalState.Empty;
        return nonBlank > count ? JournalState.Torn : JournalState.Ok;
    }

    /// <summary>严格重建：日志损坏时抛 <see cref="JournalCorruptedException"/>（供需要显式区分的调用方使用）。</summary>
    public static List<ChatMessage>? RebuildStrict(string runDir)
    {
        var state = Inspect(runDir);
        if (state == JournalState.Corrupted || state == JournalState.Empty)
            throw new JournalCorruptedException($"运行日志已损坏（{state}），应回退到检查点：{Path.Combine(runDir, "journal.jsonl")}", Path.Combine(runDir, "journal.jsonl"));
        return Rebuild(runDir);
    }

    public static string? LatestCheckpoint(string runDir) =>
        Directory.Exists(runDir) ? Directory.GetFiles(runDir, "checkpoint-*.json").OrderBy(f => f, StringComparer.Ordinal).Select(Path.GetFileName).LastOrDefault() : null;

    private sealed record JournalLine(string Kind, ChatMessage Message);
}

/// <summary>交付检查（源自 WrapUpDeliveryAssessment / ArtifactAcceptance）：用户要求的交付文件是否真实存在。</summary>
public static class DeliveryAssessment
{
    private static readonly string[] Formats = { "pdf", "docx", "xlsx", "pptx", "html", "md", "csv", "txt" };
    private static readonly System.Text.RegularExpressions.Regex FileName =
        new(@"[\w\-\u4e00-\u9fa5\.]+\.(pdf|docx|xlsx|pptx|html|md|csv|txt)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    private static readonly string[] Verbs = { "生成", "导出", "输出", "产出", "写成", "写入", "保存", "制作", "交付", "附件" };

    public static List<string> Issues(string instruction, string workspaceRoot, IReadOnlyCollection<string> artifacts)
    {
        var issues = new List<string>();
        if (string.IsNullOrWhiteSpace(instruction) || !Verbs.Any(instruction.Contains)) return issues;
        var named = FileName.Matches(instruction).Select(m => m.Value).Distinct().ToList();
        foreach (var f in named)
        {
            var hit = FindFile(workspaceRoot, f);
            if (hit == null) issues.Add($"要求的文件 {f} 未生成" + GenerateHint());
            else if (new FileInfo(hit).Length == 0) issues.Add($"文件 {f} 为空（0 字节）" + GenerateHint());
        }
        if (named.Count == 0)
            foreach (var fmt in Formats.Where(f => instruction.Contains(f, StringComparison.OrdinalIgnoreCase) && f is "pdf" or "docx" or "xlsx" or "pptx"))
                if (!artifacts.Any(a => a.EndsWith("." + fmt, StringComparison.OrdinalIgnoreCase)))
                    issues.Add($"要求交付 {fmt.ToUpperInvariant()} 但未产出该格式文件（当前产出：{Describe(artifacts)}）" + GenerateHint(fmt));
        return issues;
    }

    /// <summary>
    /// 最终交付物：把**过程稿**剔掉，只留用户真正要拿走的东西。
    ///
    /// 2026-11-19 线上实锤：用户看到「已交付 4 个文件」——其中「星火时空_单页投资摘要_待补资料与核验清单.html/.pdf」
    /// 是**缺料清单**（过程稿：说明缺什么），真正的交付物只有「星火时空_单页投资摘要固定格式.html/.pdf」。
    /// 规则：
    /// ① **资料缺口稿组 = 过程稿** → 剔除；但**若全部产物都是缺口稿**（没有真正的最终稿），
    ///    则取「最成型」的一组当交付物（优先一页纸形态，其次最后写的），其余视为草稿；
    ///    只有一组缺口稿时原样保留（否则用户什么都拿不到）。
    /// ② **同 stem 内内容完全相同的文件只留一个**（.md 与 .html 字节相同 → 只留 .html），
    ///    否则用户会看到同一份东西的两张卡。
    /// </summary>
    public static List<string> FinalArtifacts(IReadOnlyList<string> files)
    {
        var all = (files ?? Array.Empty<string>()).Where(f => !string.IsNullOrWhiteSpace(f)).ToList();
        if (all.Count == 0) return all;
        var groups = ArtifactGroups.ByStem(all);
        var deficit = groups.Where(g => IsDeficitDraft(g.Files)).ToList();
        List<ArtifactGroups.Group> keep;
        if (deficit.Count > 0 && deficit.Count == groups.Count)
        {
            // **全是缺口稿** → 取「最成型」的一组当交付物，其余视为过程稿（缺料清单、核查记录）。
            // 判据：优先**一页纸形态**（按模板出的那份才是用户要的东西），其次最后写的那份。
            // 线上那轮正是如此：「待补资料与核验清单.md/html/pdf」是草稿，
            // 「单页投资摘要固定格式.html/pdf」才是按模板出的最终稿 —— 两者都是缺料稿（内容全是「未披露/待填」），
            // 只按「是不是缺料稿」分不出主次。
            keep = new List<ArtifactGroups.Group>
            {
                groups.OrderByDescending(g => IsOnePager(g.Files))
                      .ThenByDescending(g => LastWrite(g.Files))
                      .First()
            };
        }
        else if (deficit.Count > 0)
        {
            // 有正常的交付物 → 缺口稿组是过程稿，剔掉。
            keep = groups.Where(g => !deficit.Contains(g)).ToList();
        }
        else keep = groups;
        var result = new List<string>();
        foreach (var g in keep)
        {
            // 组内按内容去重：同一份内容的多个文件只保留格式优先级最高的一个
            var byContent = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var f in g.Files)
            {
                var key = ContentKey(f);
                if (!byContent.TryGetValue(key, out var list)) { list = new List<string>(); byContent[key] = list; }
                list.Add(f);
            }
            foreach (var kv in byContent) result.Add(PickPrimary(kv.Value));
        }
        return result;
    }

    /// <summary>一组产物里最新那个文件的写入时间。</summary>
    private static DateTime LastWrite(IReadOnlyList<string> files)
    {
        var t = DateTime.MinValue;
        foreach (var f in files)
        {
            try { var w = File.GetLastWriteTimeUtc(f); if (w > t) t = w; } catch { }
        }
        return t;
    }

    /// <summary>文件内容指纹（读不出来就退化成路径本身，不影响主流程）。</summary>
    private static string ContentKey(string path)
    {
        try { return AcceptanceAssessment.Sha256(path); }
        catch { return path; }
    }

    /// <summary>同一份内容多格式时的代表文件：HTML 优先（校验与渲染都以它为准），其次 PDF，再次可编辑源。</summary>
    private static string PickPrimary(List<string> files)
    {
        string Best(string ext) => files.FirstOrDefault(f => Path.GetExtension(f).Equals(ext, StringComparison.OrdinalIgnoreCase)) ?? "";
        var html = Best(".html");
        if (html.Length > 0) return html;
        var pdf = Best(".pdf");
        if (pdf.Length > 0) return pdf;
        return files.OrderBy(f => FormatRank(Path.GetExtension(f))).First();
    }

    private static int FormatRank(string ext) => ext.ToLowerInvariant() switch
    {
        ".html" or ".htm" => 0,
        ".pdf" => 1,
        ".docx" => 2,
        ".pptx" => 3,
        ".xlsx" => 4,
        ".md" => 5,
        ".txt" => 6,
        _ => 7,
    };

    /// <summary>
    /// 交付物是不是「一页纸固定格式」产物。
    /// 判据取自模板的固定小节标题（核心竞争力 / 数据来源与日期 / 口径与待核）——
    /// 只有这几个标题同时出现，才认定这是一页纸，而不管这次是哪个 Agent 干的。
    /// **看全部 HTML**：一次运行可能交出多套产物，只看第一个会把后面那几套漏掉。
    /// </summary>
    public static bool IsOnePager(IReadOnlyList<string> files)
    {
        foreach (var html in (files ?? Array.Empty<string>())
            .Where(f => f.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".htm", StringComparison.OrdinalIgnoreCase)))
        {
            if (!File.Exists(html)) continue;
            try
            {
                var text = File.ReadAllText(html);
                if (text.Contains("二、核心竞争力") && text.Contains("数据来源与日期") && text.Contains("口径与待核")) return true;
            }
            catch { }
        }
        return false;
    }

    /// <summary>
    /// 「资料缺口稿」的强声明特征：模型自己声明「没有可引用的公司事实」。
    ///
    /// **为什么不用占位词密度**：实测 15 份真实产物，瑶光优秀样本的「未披露/待填」占位多达 52 处，
    /// 大公博创 71 处，都比缺料稿（25 处）还高 —— 密度法会把好稿误判成缺料稿。
    /// 所以只看**强声明措辞**：这些句子只出现在「交不出来」的稿子里，正常稿不会这么写。
    ///
    /// 2026-11-19 线上实锤：缺料时模型交的是「待补资料与核验清单」/「未披露/待填」占位稿，
    /// 而一页纸闸门要求「恰好 1 页 + 正文 ≥2800 字符 + 必备页脚」——**缺料时必然全红且永远不可能通过**。
    /// 模型拒绝编造是正确行为，失败的是验收口径没有「资料不足」这个出口。
    /// </summary>
    private static readonly string[] DeficitMarkers =
    {
        "未获得任何", "未检索到任何", "未找到任何", "没有找到任何", "未获取到任何",
        "0 条公司事实", "事实为零", "无法直接产出", "不能直接产出", "无法交付", "不能交付",
        "无联网检索能力", "故不产出",
    };

    /// <summary>这份产物是不是「资料缺口稿」（缺料状态下交出来的占位稿/待补清单）。</summary>
    public static bool IsDeficitDraft(IReadOnlyList<string> files)
    {
        foreach (var f in files ?? Array.Empty<string>())
        {
            var ext = Path.GetExtension(f).ToLowerInvariant();
            if (ext is not (".html" or ".htm" or ".md" or ".txt")) continue;
            string raw;
            try { raw = File.ReadAllText(f); } catch { continue; }
            var text = VisibleText(raw);
            if (DeficitMarkers.Any(m => text.Contains(m, StringComparison.Ordinal))) return true;
        }
        return false;
    }

    /// <summary>
    /// 整份交付是不是「因为缺料而交不出来」——
    /// 全部产物组都是资料缺口稿，且没有任何一份是可判定的一页纸。
    /// 返回一句话说明（给用户与模型看）；不是缺料就返回 null。
    /// </summary>
    public static string? MaterialDeficit(IReadOnlyList<string> files)
    {
        var groups = ArtifactGroups.ByStem(files ?? Array.Empty<string>());
        if (groups.Count == 0) return null;
        var deficit = groups.Where(g => IsDeficitDraft(g.Files)).ToList();
        // 只要还有一份不是缺料稿，就按正常交付判定（正常稿不该被缺口稿连累）。
        if (deficit.Count == 0 || deficit.Count < groups.Count) return null;
        var names = deficit.Select(g => g.Label).Take(3).ToList();
        return $"本次交付的 {deficit.Count} 份产物均为资料缺口稿（{string.Join("、", names)}），没有可引用的公司事实";
    }

    /// <summary>去掉标签与脚本后的可见文本（内核侧自带的极简版，避免依赖 Infrastructure）。</summary>
    private static string VisibleText(string raw)
    {
        var s = System.Text.RegularExpressions.Regex.Replace(raw, @"<(script|style|noscript)[\s\S]*?</\1>", " ", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        s = System.Text.RegularExpressions.Regex.Replace(s, "<[^>]+>", " ");
        s = System.Net.WebUtility.HtmlDecode(s);
        return System.Text.RegularExpressions.Regex.Replace(s, @"\s+", " ");
    }

    /// <summary>可执行的补救提示：光说「没产出 PDF」没用，要说清怎么补。</summary>
    private static string GenerateHint(string? fmt = null)
    {
        var f = fmt ?? "pdf";
        return $"用 generate_document(filename=\"….{f}\", format=\"{f}\", source_html=\"正文.html\") 补出 {f.ToUpperInvariant()}（正文已写成 HTML 时用 source_html 直接转换），不要只写 .html/.md 就收尾。";
    }

    /// <summary>把当前产物压缩成一句人话（给交付提示用）。</summary>
    private static string Describe(IReadOnlyCollection<string> artifacts)
    {
        if (artifacts.Count == 0) return "无";
        var names = artifacts.Take(4).Select(a => Path.GetFileName(a)).Where(n => !string.IsNullOrEmpty(n)).ToList();
        return names.Count == 0 ? "无" : string.Join("、", names) + (artifacts.Count > 4 ? $" 等 {artifacts.Count} 个" : "");
    }

    private static string? FindFile(string root, string name)
    {
        try { return Directory.Exists(root) ? Directory.EnumerateFiles(root, name, SearchOption.AllDirectories).FirstOrDefault() : null; }
        catch { return null; }
    }

    public static string Note(IReadOnlyList<string> issues) => "\n\n⚠️ 交付尚未完整通过检查：" + string.Join("；", issues) + "。";

    /// <summary>
    /// 交付物**一致性**：同名 HTML 比 PDF 新 → 交出去的是旧稿（1.0.11）。
    ///
    /// 线上真实发生：v3.html 导出成 2 页 → 模型把正文压缩到 v8（够一页了）→ 却没重新导出 PDF
    /// → 用户拿到的还是那两页旧稿（第二页 3/4 空白、页脚被压到不可读）。
    /// 而旧 PDF 自己看着「合规」：页数校验只看到「一个 PDF」，抓不到「这个 PDF 是改动前的」。
    /// 只有比对 HTML 与 PDF 的新旧才能发现 —— 这条检查**不依赖绑定规范**，始终执行。
    /// </summary>
    /// <param name="files">交付物绝对路径列表。</param>
    public static IReadOnlyList<string> StaleArtifacts(IReadOnlyList<string> files)
    {
        var issues = new List<string>();
        foreach (var full in files ?? Array.Empty<string>())
        {
            if (!full.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) continue;
            var html = Path.ChangeExtension(full, ".html");
            if (!File.Exists(html)) continue;
            try
            {
                if (File.GetLastWriteTimeUtc(html) > File.GetLastWriteTimeUtc(full))
                    issues.Add($"PDF 比同名 HTML 旧：{Path.GetFileName(full)}（正文 HTML 已更新，但 PDF 没有重新导出）。"
                        + "正文改过就必须重新导出 PDF：请用 generate_document(format=\"pdf\", source_html=\"…\", page_format=\"a4_portrait\") 重新导出，"
                        + "交付的 PDF 必须与最终 HTML 同版。");
            }
            catch { /* 读不到时间戳就不判，不误伤 */ }
        }
        return issues;
    }


}
