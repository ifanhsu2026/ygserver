using System.Text;
using System.Text.Json.Nodes;
using YGServer.Kernel;

namespace YGServer.Projects;

sealed class SearchResourcesTool(IProjectScope scope) : ITool
{
    public string Name => "search_resources";
    public string Description => "跨项目、跨会话检索研究资产：项目资料、网页快照、命题、证据、报告、工作日志、对话附件与研究索引。返回稳定 resource_ref、来源、版本与定位，可用 read_resource 继续读取。";
    public JsonObject Schema => ProjectTools.WithPid(ToolArgs.Schema(new[] { "query" },
        ("query", "string", "检索词"),
        ("limit", "integer", "最多返回条数，默认 20，最大 50")));
    public ToolCategory Category => ToolCategory.ReadOnly;

    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        var query = ToolArgs.Str(a, "query").Trim();
        if (query.Length == 0) return Task.FromResult(ToolResult.Fail("检索词不能为空", "invalid_arguments"));
        if (c.Services?.GetService(typeof(IResourceCatalog)) is not IResourceCatalog catalog)
            return Task.FromResult(ToolResult.Fail("当前环境未启用统一资料目录", "unavailable"));
        try
        {
            var result = catalog.Search(c.UserId, query, ProjectTools.PidOf(a, c), ToolArgs.Int(a, "limit", 20));
            if (result.Items.Count == 0 && result.Failures.Count == 0) return Task.FromResult(ToolResult.Ok("没有命中资料"));
            var sb = new StringBuilder();
            sb.AppendLine($"检索状态：{result.Status}；命中 {result.Items.Count} 条，失败来源 {result.Failures.Count} 个");
            var n = 0;
            foreach (var item in result.Items)
            {
                n++;
                sb.AppendLine($"[{n}] {item.Title}｜{item.Type}｜{item.ProjectName}｜{item.SourceStatus}");
                if (item.Version.HasValue) sb.AppendLine($"  版本：v{item.Version}");
                if (!string.IsNullOrEmpty(item.Locator)) sb.AppendLine($"  定位：{item.Locator}");
                sb.AppendLine($"  resource_ref={item.Ref}");
                if (!string.IsNullOrWhiteSpace(item.Excerpt)) sb.AppendLine("  " + item.Excerpt.Replace("\r", " ").Replace("\n", " "));
            }
            foreach (var failure in result.Failures) sb.AppendLine($"[来源失败] {failure.Source}：{failure.Message}");
            return Task.FromResult(ToolResult.Ok(sb.ToString()));
        }
        catch (NotFoundException) { return Task.FromResult(ToolResult.Fail("项目不存在或无权访问", "not_found")); }
        catch (Exception e) { return Task.FromResult(ToolResult.Fail("统一资料检索失败：" + e.Message, "query_failed")); }
    }
}

sealed class ReadResourceTool(IProjectScope scope) : ITool
{
    public string Name => "read_resource";
    public string Description => "按 search_resources 返回的 resource_ref 读取来源正文与元数据，支持 offset/limit 分页。";
    public JsonObject Schema => ToolArgs.Schema(new[] { "resource_ref" },
        ("resource_ref", "string", "资源稳定引用"),
        ("offset", "integer", "起始字符偏移，默认 0"),
        ("limit", "integer", "读取长度，默认 8000，最大 12000"));
    public ToolCategory Category => ToolCategory.ReadOnly;

    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        var reference = ToolArgs.Str(a, "resource_ref").Trim();
        if (reference.Length == 0) return Task.FromResult(ToolResult.Fail("缺少 resource_ref", "invalid_arguments"));
        if (c.Services?.GetService(typeof(IResourceCatalog)) is not IResourceCatalog catalog)
            return Task.FromResult(ToolResult.Fail("当前环境未启用统一资料目录", "unavailable"));
        try
        {
            var item = catalog.Read(c.UserId, reference, ToolArgs.Int(a, "offset", 0), ToolArgs.Int(a, "limit", 8000));
            if (item == null) return Task.FromResult(ToolResult.Fail("资源不存在或无权访问", "not_found"));
            var sb = new StringBuilder();
            sb.AppendLine($"{item.Title}｜{item.Type}｜{item.ProjectName}｜{item.SourceStatus}");
            if (item.Version.HasValue) sb.AppendLine($"版本：v{item.Version}");
            if (!string.IsNullOrEmpty(item.Locator)) sb.AppendLine($"定位：{item.Locator}");
            if (!string.IsNullOrEmpty(item.DownloadUrl)) sb.AppendLine($"链接：{item.DownloadUrl}");
            sb.AppendLine(item.Excerpt);
            if (item.NextOffset >= 0) sb.AppendLine($"[还有内容：下一页 offset={item.NextOffset}]");
            return Task.FromResult(ToolResult.Ok(sb.ToString()));
        }
        catch (Exception e) { return Task.FromResult(ToolResult.Fail("读取资源失败：" + e.Message, "read_failed")); }
    }
}
