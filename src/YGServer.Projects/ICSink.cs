namespace YGServer.Projects;

/// <summary>
/// 投委会 Memo 的写入能力（由宿主层实现，工具经 <c>ToolContext.Services</c> 取得）。
///
/// 项目工具在 Projects 层、投委会写入在 Host 层，直接引用会形成循环依赖，
/// 所以把接口下沉到这一层：工具取不到实现就如实提示不可用（绝不假装写成功）。
///
/// 口径：Agent 只能写**草稿分段**（fromAgent=true），人是唯一的编辑者；
/// 结论（outcome）由投委会投票与冻结产生，不在这里产生。
/// </summary>
public interface IICSink
{
    /// <summary>
    /// 新增或改写投委会 Memo 的一个分段。
    /// sectionId 为空表示新增一段；给了 sectionId 表示改那一段（宿主层找不到该段时按新增处理）。
    /// fromAgent=true 会在界面上标出「Agent 草稿·待人编辑」。
    /// </summary>
    ICDecision UpsertMemoSection(string projectId, string decisionId, string? sectionId, string title, string body, bool fromAgent, string actor);
}
