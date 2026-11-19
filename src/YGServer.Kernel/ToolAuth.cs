using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace YGServer.Kernel;

/// <summary>工具权限三档。</summary>
public enum ToolPermission { Allow, Confirm, Deny }

/// <summary>
/// 工具授权（源自 ToolAuthorizationService）。
///
/// 安全默认：**未分类的新工具默认落到需确认**。
/// 「未分类」有两种情形——类别枚举里没有的值（新工具写错了类别），以及运行期动态注册、
/// 没有走常规分类表的工具（如按需工具的 invoke 通道）。两者都不允许静默放行。
/// </summary>
public static class ToolAuthorization
{
    /// <summary>
    /// 按工具名的显式覆盖（管理端可配；进程内设置）。
    ///
    /// 必须是并发容器：Resolve 在每次工具执行时都会读它（多线程），
    /// 原来这里是裸 Dictionary —— 任何一次并发写就会把读方一起带崩。
    /// </summary>
    public static readonly ConcurrentDictionary<string, ToolPermission> Overrides = new(StringComparer.OrdinalIgnoreCase);

    public static ToolPermission Resolve(string toolName, ToolCategory category)
    {
        if (string.IsNullOrEmpty(toolName)) return ToolPermission.Confirm;   // 没有名字的工具无从授权 → 需确认
        if (Overrides.TryGetValue(toolName, out var p)) return p;
        if (!Enum.IsDefined(typeof(ToolCategory), category)) return ToolPermission.Confirm;   // 未分类 → 需确认
        return category switch
        {
            ToolCategory.ReadOnly => ToolPermission.Allow,
            ToolCategory.WorkspaceWrite => ToolPermission.Allow,
            // 按需调度通道本身只是转发：真实权限在被调工具上判定（InvokeToolTool 内部按被调工具类别再判一次）
            ToolCategory.OnDemandDispatch => ToolPermission.Allow,
            ToolCategory.DestructiveFile => ToolPermission.Confirm,
            ToolCategory.StageChange => ToolPermission.Confirm,
            ToolCategory.AgentManagement => ToolPermission.Confirm,
            ToolCategory.ExternalCommunication => ToolPermission.Confirm,
            ToolCategory.SystemControl => ToolPermission.Confirm,
            _ => ToolPermission.Confirm,
        };
    }

    /// <summary>人类可读的档位说明（用于提示词与审计）。</summary>
    public static string Label(ToolPermission p) => p switch
    {
        ToolPermission.Allow => "直接执行",
        ToolPermission.Confirm => "需用户确认",
        _ => "已禁止",
    };
}

/// <summary>
/// 确认框的参数展示脱敏。
///
/// 两个必须解决的问题：
/// ① 确认框把原始参数直接发给前端，密钥/口令会明文出现在用户界面上；
/// ② 超长参数被静默截断时，用户会误以为已经审阅了全部参数。
/// 因此：敏感字段值替换为「&lt;已隐藏&gt;」→ JSON 按键排序输出 → 超长时显式告知省略了多少字符与参数哈希。
/// </summary>
public static class ConfirmSanitizer
{
    public const int MaxChars = 1200;

    /// <summary>敏感字段名（大小写不敏感，按分词后**全等**匹配命中）。</summary>
    public static readonly string[] SensitiveKeys =
    {
        "key", "token", "password", "passwd", "pwd", "secret", "auth",
        "apikey", "api_key", "credential", "cookie", "session", "signature",
        "authorization", "bearer", "passphrase", "private_key", "access_key",
    };

    public const string Placeholder = "<已隐藏>";

    /// <summary>脱敏 + 排序 + 截断（带显式省略提示）。</summary>
    public static string Sanitize(string? argsJson, int maxChars = MaxChars)
    {
        var text = Redacted(argsJson);
        if (text.Length <= maxChars) return text;
        var omitted = text.Length - maxChars;
        var hash = Sha12(text);
        return text[..maxChars] + $"\n…（已省略 {omitted} 字符 · 参数 SHA256 前12位 {hash}）";
    }

    /// <summary>只做脱敏与排序，不截断。</summary>
    public static string Redacted(string? argsJson)
    {
        var raw = string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson;
        try
        {
            var node = JsonNode.Parse(raw);
            if (node is null) return raw;
            Redact(node);
            var sorted = Sort(node);
            // 宽松编码：确认框要给人看，中文不该变成 \uXXXX 转义
            return sorted.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        }
        catch (JsonException)
        {
            // 不是合法 JSON：原样返回但仍做关键字兜底遮蔽
            return RegexMask(raw);
        }
    }

    private static JsonNode Sort(JsonNode node)
    {
        switch (node)
        {
            case JsonObject o:
                {
                    var res = new JsonObject();
                    foreach (var kv in o.OrderBy(k => k.Key, StringComparer.Ordinal)) res[kv.Key] = Sort(kv.Value?.DeepClone());
                    return res;
                }
            case JsonArray a:
                {
                    var res = new JsonArray();
                    foreach (var x in a) res.Add(Sort(x?.DeepClone()));
                    return res;
                }
            default:
                return node.DeepClone();
        }
    }

    private static void Redact(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var kv in o.ToList())
                {
                    if (IsSensitive(kv.Key)) { o[kv.Key] = Placeholder; continue; }
                    Redact(kv.Value);
                }
                break;
            case JsonArray a:
                foreach (var x in a) Redact(x);
                break;
        }
    }

    /// <summary>
    /// 敏感键判定：按 `_` / `-` / 空格分词后**全等**匹配。
    ///
    /// 原来用子串匹配（k.Contains(s)），于是 keyword / author / monkey 都会被误脱敏——
    /// 参数里最常见的普通字段被整片打码，用户在确认框里根本看不到自己要看的东西。
    /// 多词敏感名（如 api_key）要求分词后**连续出现**才算命中。
    /// </summary>
    public static bool IsSensitive(string key)
    {
        var parts = Tokenize(key);
        if (parts.Count == 0) return false;
        foreach (var s in SensitiveKeys)
        {
            var words = Tokenize(s);
            if (words.Count == 0) continue;
            if (words.Count == 1) { if (parts.Contains(words[0])) return true; }
            else if (ContainsSequence(parts, words)) return true;
        }
        return false;
    }

    /// <summary>按分隔符分词并小写化。</summary>
    private static List<string> Tokenize(string? key)
        => string.IsNullOrWhiteSpace(key)
            ? new List<string>()
            : key.ToLowerInvariant().Split(new[] { '_', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries).ToList();

    /// <summary>words 是否在 parts 中连续出现。</summary>
    private static bool ContainsSequence(List<string> parts, List<string> words)
    {
        for (var i = 0; i + words.Count <= parts.Count; i++)
        {
            var hit = true;
            for (var j = 0; j < words.Count; j++) if (parts[i + j] != words[j]) { hit = false; break; }
            if (hit) return true;
        }
        return false;
    }

    /// <summary>非 JSON 文本的兜底遮蔽（形如 key=abc / "token": "abc"）。</summary>
    private static string RegexMask(string raw)
    {
        var s = raw;
        foreach (var key in SensitiveKeys)
        {
            s = System.Text.RegularExpressions.Regex.Replace(s,
                $"(?i)([\"']?{System.Text.RegularExpressions.Regex.Escape(key)}[\"']?\\s*[:=]\\s*)(\"?)([^\\\"',\\s}}&]+)",
                m => m.Groups[1].Value + m.Groups[2].Value + Placeholder);
        }
        return s;
    }

    /// <summary>文本的 SHA256 前 12 位十六进制。</summary>
    public static string Sha12(string s)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..12].ToLowerInvariant();
}
