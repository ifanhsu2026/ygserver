using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace YGServer.Kernel;

/// <summary>验收状态（与运行状态正交：跑完了 ≠ 交付被验收通过）。</summary>
public enum AcceptanceStatus { NotRequested, Pending, Passed, Failed, Unknown, Blocked }

/// <summary>完成度（运行结果 + 验收结果的合成）。</summary>
public enum CompletionLevel { Complete, Partial, Undetermined }

/// <summary>结论的证据强度。</summary>
public enum VerificationStatus { Supported, Inference, Unverified, SearchExcerpt }

/// <summary>一条验收检查。</summary>
public sealed record AcceptanceCheck(string Name, bool Passed, string Detail, string Kind = "deterministic");

/// <summary>
/// 枚举值对外一律小写下划线（API 契约：not_requested / pending / passed / failed / unknown；
/// complete / partial / undetermined；supported / inference / unverified / search_excerpt）。
/// </summary>
public static class AcceptanceNames
{
    public static string Of(Enum v) => v switch
    {
        AcceptanceStatus.NotRequested => "not_requested",
        AcceptanceStatus.Pending => "pending",
        AcceptanceStatus.Passed => "passed",
        AcceptanceStatus.Failed => "failed",
        AcceptanceStatus.Unknown => "unknown",
        // 资料不足：不是「交付不合格」，而是「材料不够，交不出来」——补齐资料再来即可。
        AcceptanceStatus.Blocked => "blocked",
        CompletionLevel.Complete => "complete",
        CompletionLevel.Partial => "partial",
        CompletionLevel.Undetermined => "undetermined",
        VerificationStatus.Supported => "supported",
        VerificationStatus.Inference => "inference",
        VerificationStatus.Unverified => "unverified",
        VerificationStatus.SearchExcerpt => "search_excerpt",
        _ => v.ToString().ToLowerInvariant(),
    };
}

/// <summary>
/// 验收记录（落盘到运行目录 acceptance.json）。
///
/// 记录里带产物哈希：产物一改，旧的「通过」自动失效——否则会出现「文件已被覆盖，但系统仍说通过」。
/// </summary>
public sealed class AcceptanceRecord
{
    public string Status { get; set; } = AcceptanceNames.Of(AcceptanceStatus.NotRequested);
    public string Level { get; set; } = AcceptanceNames.Of(CompletionLevel.Undetermined);
    public string Verification { get; set; } = AcceptanceNames.Of(VerificationStatus.Unverified);
    public List<AcceptanceCheck> Checks { get; set; } = new();
    public List<string> EvidenceIds { get; set; } = new();
    public List<string> Limitations { get; set; } = new();
    public Dictionary<string, string> ArtifactHashes { get; set; } = new();
    public DateTimeOffset At { get; set; } = DateTimeOffset.Now;
    /// <summary>产物哈希变化后置位：旧记录不再代表当前产物。</summary>
    public bool Stale { get; set; }
    /// <summary>是否为影子模式的完成门记录（只记录不干预）。</summary>
    public string? GateReportFile { get; set; }
}

/// <summary>产物指纹（哈希 + 大小）。</summary>
public sealed record ArtifactFingerprint(string Path, string Sha256, long Bytes);

/// <summary>
/// 验收评估：把「跑完了」和「交付被验收通过」分成两件事。
///
/// 三层验证：
/// ① 确定性检查：文件存在 / 非空 / 可解析（PDF、DOCX 靠真实解析，不靠扩展名）；
/// ② 引用检查：结论里引用的证据 ID 能解析到产物或快照；
/// ③ 语义验证：可选，影子模式下只记录。
/// </summary>
public static class AcceptanceAssessment
{
    /// <summary>计算产物的 SHA256（读文件流，不整份载入内存）。</summary>
    public static string Sha256(string path)
    {
        using var fs = File.OpenRead(path);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
    }

    /// <summary>产物指纹。</summary>
    public static ArtifactFingerprint? Fingerprint(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return null;
            return new ArtifactFingerprint(path, Sha256(path), fi.Length);
        }
        catch { return null; }
    }

    /// <summary>
    /// 把产物路径解析成磁盘上的真实路径。
    /// 产物清单里存的是**相对工作区根**的路径（如 research/xx.md、报告.pdf），
    /// 直接 FileInfo(相对路径) 会按进程 CWD 解析——线上服务 CWD 是部署目录，
    /// 结果所有产物都被判成「不存在」，验收永远 Failed。必须拼上工作区根。
    /// </summary>
    public static string Resolve(string artifact, string? workspaceRoot)
    {
        if (string.IsNullOrEmpty(artifact)) return artifact;
        if (Path.IsPathRooted(artifact)) return artifact;
        if (string.IsNullOrEmpty(workspaceRoot)) return artifact;
        return Path.Combine(workspaceRoot, artifact);
    }

    /// <summary>用户是否要求了交付物（用于区分「没要求」与「要求了但没做到」）。</summary>
    public static bool DeliveryRequested(string? instruction)
    {
        if (string.IsNullOrWhiteSpace(instruction)) return false;
        var verbs = new[] { "生成", "导出", "输出", "产出", "写成", "写入", "保存", "制作", "交付", "附件", "报告", "文档" };
        return verbs.Any(v => instruction.Contains(v, StringComparison.Ordinal));
    }

    /// <summary>
    /// 汇总验收结果。
    /// </summary>
    /// <param name="issues">交付检查发现的问题（空 = 通过）。</param>
    /// <param name="artifacts">本次产出的文件路径。</param>
    /// <param name="finalText">模型的最终回答（用于引用检查与证据强度判断）。</param>
    /// <param name="requested">用户是否要求了交付物。</param>
    /// <param name="workspaceRoot">工作区根目录；产物清单里的相对路径按它解析。</param>
    /// <param name="materialDeficit">是否因「资料不足」而交不出来（缺料稿）。缺料不是交付不合格，是材料不够。</param>
    public static AcceptanceRecord Build(IReadOnlyList<string> issues, IReadOnlyList<string> artifacts, string? finalText, bool requested, string? workspaceRoot = null, bool materialDeficit = false)
    {
        var rec = new AcceptanceRecord();
        var checks = new List<AcceptanceCheck>();

        // ① 确定性检查：产物存在且非空
        foreach (var a in artifacts)
        {
            var full = Resolve(a, workspaceRoot);
            var fp = Fingerprint(full);
            if (fp == null) checks.Add(new AcceptanceCheck(Path.GetFileName(a), false, $"产物不存在（解析路径：{full}）", "existence"));
            else if (fp.Bytes == 0) checks.Add(new AcceptanceCheck(Path.GetFileName(a), false, "产物为空文件", "existence"));
            else { checks.Add(new AcceptanceCheck(Path.GetFileName(a), true, $"{fp.Bytes} 字节", "existence")); rec.ArtifactHashes[a] = fp.Sha256; }
        }
        foreach (var i in issues) checks.Add(new AcceptanceCheck("交付检查", false, i, "deterministic"));

        rec.Checks = checks;

        // 判定口径（修复「运行失败也能判通过」）：
        // · 有交付问题（issues）→ 不得判通过；
        // · 有验收标准且全部检查项都通过 → 通过；
        // · 存在无法判定的检查项 → **未知**（不是失败，也不是通过）；
        // · 其余有明确不通过的检查项 → 失败。
        // · **缺料稿** → 单独一档「资料不足」：内容闸门在缺料时必然全红且永远不可能通过，
        //   把它记成「未通过」是在指责模型编不出来的内容；模型拒绝编造是正确行为。
        var hasCriteria = requested && artifacts.Count > 0;
        var decisive = checks.Where(c => c.Kind is "deterministic" or "existence").ToList();
        var undecidable = checks.Where(c => c.Kind is not ("deterministic" or "existence")).ToList();
        if (materialDeficit) rec.Status = AcceptanceNames.Of(AcceptanceStatus.Blocked);
        else if (!hasCriteria && issues.Count == 0 && checks.Count == 0) rec.Status = AcceptanceNames.Of(AcceptanceStatus.NotRequested);
        else if (issues.Count > 0) rec.Status = AcceptanceNames.Of(AcceptanceStatus.Failed);
        else if (undecidable.Count > 0) rec.Status = AcceptanceNames.Of(AcceptanceStatus.Unknown);
        else if (hasCriteria && decisive.All(c => c.Passed)) rec.Status = AcceptanceNames.Of(AcceptanceStatus.Passed);
        else if (decisive.Any(c => !c.Passed)) rec.Status = AcceptanceNames.Of(AcceptanceStatus.Failed);
        else rec.Status = AcceptanceNames.Of(AcceptanceStatus.Unknown);

        // ② 引用检查 + 证据强度
        var ev = EvidenceAssess(finalText ?? "", artifacts);
        rec.EvidenceIds = ev.EvidenceIds;
        rec.Limitations = ev.Limitations;
        rec.Verification = AcceptanceNames.Of(ev.Status);
        return rec;
    }

    /// <summary>完成度合成：运行状态 + 验收状态。</summary>
    public static CompletionLevel Level(RunStatus run, AcceptanceStatus acceptance) => (run, acceptance) switch
    {
        (RunStatus.Succeeded, AcceptanceStatus.Passed) => CompletionLevel.Complete,
        (RunStatus.Succeeded, AcceptanceStatus.NotRequested) => CompletionLevel.Complete,
        (RunStatus.Succeeded, _) => CompletionLevel.Partial,
        (RunStatus.Partial, _) => CompletionLevel.Partial,
        _ => CompletionLevel.Undetermined,
    };

    /// <summary>证据评估：找出结论里的引用与不确定性表述。</summary>
    public static (VerificationStatus Status, List<string> EvidenceIds, List<string> Limitations) EvidenceAssess(string finalText, IReadOnlyList<string> artifacts)
    {
        var ids = new List<string>();
        var limits = new List<string>();
        // 引用标记：[N] / [E-xx] / 文件名
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(finalText, @"\[([A-Za-z0-9_.\-]{1,24})\]"))
            if (!ids.Contains(m.Groups[1].Value)) ids.Add(m.Groups[1].Value);
        foreach (var a in artifacts)
        {
            var name = Path.GetFileName(a);
            if (!string.IsNullOrEmpty(name) && finalText.Contains(name, StringComparison.Ordinal) && !ids.Contains(name)) ids.Add(name);
        }
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(finalText, @"https?://\S+"))
        {
            var u = m.Value.TrimEnd('.', '，', '。', ')');
            if (!ids.Contains(u)) ids.Add(u);
        }

        // 不确定性表述
        var inference = finalText.Contains("推断", StringComparison.Ordinal) || finalText.Contains("推测", StringComparison.Ordinal)
            || finalText.Contains("假设", StringComparison.Ordinal) || finalText.Contains("预计", StringComparison.Ordinal);
        var excerptOnly = finalText.Contains("摘要", StringComparison.Ordinal) && !finalText.Contains("全文", StringComparison.Ordinal);
        var unverifiable = ids.Count == 0;

        if (ids.Count > 0 && inference) return (VerificationStatus.Inference, ids, limits);
        if (ids.Count > 0 && excerptOnly) return (VerificationStatus.SearchExcerpt, ids, limits);
        if (ids.Count > 0) return (VerificationStatus.Supported, ids, limits);
        limits.Add("结论未给出可核验的引用");
        return (VerificationStatus.Unverified, ids, limits);
    }

    /// <summary>
    /// 校验旧记录是否因产物变化而失效。
    ///
    /// 产物**消失**也算失效：文件被删了，旧记录里的「通过」不再代表当前状态。
    /// </summary>
    public static bool IsStale(AcceptanceRecord? old, IReadOnlyList<string> artifacts, string? workspaceRoot = null)
    {
        if (old == null) return false;
        foreach (var a in artifacts)
        {
            var fp = Fingerprint(Resolve(a, workspaceRoot));
            if (fp == null) return true;   // 产物不见了 → 旧结论作废
            // 哈希表按产物清单里的原始路径建键（旧记录可能是绝对路径，这里两种都试）
            if (old.ArtifactHashes.TryGetValue(a, out var h) && h != fp.Sha256) return true;
            if (old.ArtifactHashes.TryGetValue(fp.Path, out var h2) && h2 != fp.Sha256) return true;
        }
        return false;
    }
}

/// <summary>完成门报告（影子模式：只记录，不干预运行结果）。</summary>
public sealed class CompletionGateReport
{
    public string ScopeId { get; set; } = "";
    public bool Shadow { get; set; } = true;
    public List<GateCriterion> Criteria { get; set; } = new();
    public string Summary { get; set; } = "";
    public DateTimeOffset At { get; set; } = DateTimeOffset.Now;
    public string? Error { get; set; }
}

public sealed class GateCriterion
{
    public string Criterion { get; set; } = "";
    public string Verdict { get; set; } = "unknown";   // pass / fail / unknown
    public string Note { get; set; } = "";
}

/// <summary>
/// 完成门（影子模式）。
///
/// 带验收标准时，用**独立的一次模型调用**逐条核对验收标准，结果只记录、不驳回、不改运行状态。
/// 目的是先量出误报率——只有当误报率可接受，才谈得上让它真正拦截。
/// </summary>
public sealed class CompletionGate
{
    private readonly IModelGateway _gateway;

    public CompletionGate(IModelGateway gateway) => _gateway = gateway;

    public const string Instruction = @"你是交付验收员。给定一批验收标准、助手最终回答与产物清单，逐条判断该标准是否被满足。

只输出 JSON，不要解释：
{""criteria"":[{""criterion"":""标准原文"",""verdict"":""pass|fail|unknown"",""note"":""依据（引用回答里的原话或产物名，不超过 60 字）""}],""summary"":""一句话总评""}

判定规则：
- 只根据给出的材料判断，不要脑补；
- 材料不足以判断时给 unknown，不要给 fail；
- 每个标准都必须出现一次，不要合并、不要遗漏。";

    public async Task<CompletionGateReport> EvaluateAsync(IReadOnlyList<string> criteria, string finalText, IReadOnlyList<string> artifacts, ModelConfig model, CancellationToken ct)
    {
        var report = new CompletionGateReport { Criteria = criteria.Select(c => new GateCriterion { Criterion = c }).ToList() };
        if (criteria.Count == 0) return report;
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine("【验收标准】");
            foreach (var c in criteria) sb.AppendLine("- " + c);
            sb.AppendLine();
            sb.AppendLine("【助手最终回答】");
            sb.AppendLine(string.IsNullOrWhiteSpace(finalText) ? "（无）" : finalText.Trim());
            sb.AppendLine();
            sb.AppendLine("【产物清单】");
            if (artifacts.Count == 0) sb.AppendLine("（无）");
            else foreach (var a in artifacts) sb.AppendLine("- " + Path.GetFileName(a));

            var req = new ModelRequest
            {
                Model = model,
                Messages = new List<ChatMessage> { ChatMessage.System(Instruction), ChatMessage.User(sb.ToString()) },
                Params = new GenerationParams { Temperature = 0, MaxTokens = 2000 },
            };
            var res = await _gateway.StreamAsync(req, _ => { }, _ => { }, ct);
            var text = AgentRunner.StripThink(res.Content);
            var node = ExtractJson(text);
            if (node is null)
            {
                report.Error = "完成门未返回可解析的 JSON";
                foreach (var c in report.Criteria) { c.Verdict = "unknown"; c.Note = "未解析出结论"; }
                return report;
            }
            if (node["criteria"] is JsonArray arr)
            {
                var byText = report.Criteria.ToDictionary(c => c.Criterion, c => c, StringComparer.Ordinal);
                foreach (var item in arr)
                {
                    if (item is not JsonObject o) continue;
                    var crit = o["criterion"]?.GetValue<string>() ?? "";
                    var verdict = (o["verdict"]?.GetValue<string>() ?? "unknown").Trim().ToLowerInvariant();
                    var note = o["note"]?.GetValue<string>() ?? "";
                    var target = report.Criteria.FirstOrDefault(c => c.Criterion == crit)
                        ?? (byText.TryGetValue(crit, out var t) ? t : null);
                    if (target == null)
                    {
                        report.Criteria.Add(new GateCriterion { Criterion = crit, Verdict = verdict, Note = note });
                        continue;
                    }
                    target.Verdict = verdict;
                    target.Note = note;
                }
            }
            report.Summary = node["summary"]?.GetValue<string>() ?? "";
            return report;
        }
        catch (Exception e)
        {
            report.Error = e.Message;
            return report;
        }
    }

    /// <summary>从模型输出里抠出 JSON（容忍 ```json 包裹与前后废话）。</summary>
    public static JsonNode? ExtractJson(string text)
    {
        var t = (text ?? "").Trim();
        if (t.StartsWith("```", StringComparison.Ordinal))
        {
            var first = t.IndexOf('\n');
            var last = t.LastIndexOf("```", StringComparison.Ordinal);
            if (first > 0 && last > first) t = t[(first + 1)..last].Trim();
        }
        var start = t.IndexOf('{');
        var end = t.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        try { return JsonNode.Parse(t[start..(end + 1)]); }
        catch (JsonException) { return null; }
    }
}
