using System.Text;

namespace YGServer.Kernel;

/// <summary>
/// 模型端点不可用时的「材料收尾」。
///
/// 场景：模型服务连发几次网络重试后彻底失败（Network/Timeout/Server/Disconnect…），
/// 此时运行会以异常收场——但上下文里**已经攒下了大量工具结果**（检索到的资料、读到的原文）。
/// 以前这些材料随异常一起丢掉，用户只看到一句报错，等于前面十几分钟白跑。
///
/// 这里做的是：不编造结论，只把「已经拿到的材料」如实交回，并说清哪些没做完。
/// </summary>
public static class PartialSummary
{
    /// <summary>构造收尾说明；没有可用材料时返回空串（调用方保持原有失败语义）。</summary>
    public static string Build(IReadOnlyList<ChatMessage> messages, IReadOnlyList<string> artifacts, string reason)
    {
        var tools = (messages ?? Array.Empty<ChatMessage>()).Where(m => m.Role == Role.Tool).ToList();
        var calls = (messages ?? Array.Empty<ChatMessage>())
            .SelectMany(m => m.ToolCalls ?? new List<ToolCall>())
            .Where(c => !string.IsNullOrEmpty(c.Name))
            .ToList();

        var hasMaterial = tools.Count > 0 || artifacts.Count > 0;
        if (!hasMaterial) return "";

        var sb = new StringBuilder();
        sb.Append("⚠️ 模型服务在本轮调用时中断，未能生成最终结论。以下是本轮**已经获取到**的材料，供你直接查看或让我接着做（也可以点「接续」继续本轮）。");
        if (!string.IsNullOrWhiteSpace(reason)) sb.Append($"\n中断原因：{reason}");

        // ① 工具调用概览：让人一眼看出这轮干了什么
        if (calls.Count > 0)
        {
            var census = calls.GroupBy(c => c.Name).Select(g => $"{g.Key}×{g.Count()}").OrderBy(x => x, StringComparer.Ordinal).ToList();
            sb.Append($"\n\n**已执行 {calls.Count} 次工具调用**：{string.Join("、", census)}");
        }

        // ② 最近几条工具结果：材料本体（截断，避免刷屏）
        if (tools.Count > 0)
        {
            var picked = tools.Skip(Math.Max(0, tools.Count - 3)).ToList();
            sb.Append($"\n\n**最近取回的内容**（最后 {picked.Count} 条）：");
            foreach (var m in picked)
            {
                var c = (m.Content ?? "").Replace("\r", "").Trim();
                if (c.Length == 0) continue;
                if (c.Length > 700) c = c[..700] + "…（已截断）";
                sb.Append($"\n- {m.ToolName ?? "工具"}：{c}");
            }
        }

        // ③ 已落盘的产物
        if (artifacts.Count > 0)
        {
            var names = artifacts.Select(Path.GetFileName).Where(n => !string.IsNullOrEmpty(n)).Distinct().Take(10).ToList();
            sb.Append($"\n\n**已落盘 {artifacts.Count} 个文件**：{string.Join("、", names)}");
        }

        sb.Append("\n\n未核实/未完成的部分不在上面——需要我基于这些材料继续，请点「接续」或直接说「接着做」。");
        return sb.ToString();
    }
}
