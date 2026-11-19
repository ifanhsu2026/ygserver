using System.Text;
using System.Text.Json.Nodes;
using YGServer.Kernel;

namespace YGServer.Projects;

sealed class CaptureWorkItemTool(IProjectScope scope) : ITool
{
    public string Name => "capture_work_item";
    public string Description => "快速记录一个个人或项目事项：标题、负责人、截止时间、优先级和来源。项目事项会校验项目权限，重复来源自动幂等。";
    public JsonObject Schema => ProjectTools.WithPid(ToolArgs.Schema(new[] { "title" },
        ("title", "string", "事项标题"),
        ("detail", "string", "具体要求与背景"),
        ("owner", "string", "负责人"),
        ("due_at", "string", "截止时间（ISO 8601）"),
        ("priority", "string", "low / normal / high / urgent"),
        ("source_ref", "string", "可选来源幂等键")));
    public ToolCategory Category => ToolCategory.WorkspaceWrite;

    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        if (c.Services?.GetService(typeof(IWorkItemStore)) is not IWorkItemStore store)
            return Task.FromResult(ToolResult.Fail("当前环境未启用统一事项", "unavailable"));
        var title = ToolArgs.Str(a, "title").Trim();
        if (title.Length == 0) return Task.FromResult(ToolResult.Fail("事项标题不能为空", "invalid_arguments"));
        var projectId = ProjectTools.PidOf(a, c) ?? "";
        if (projectId.Length > 0 && scope.Resolve(c.UserId, projectId) == null)
            return Task.FromResult(ToolResult.Fail("项目不存在或无权访问", "not_found"));
        var dueText = ToolArgs.Str(a, "due_at");
        if (dueText.Length > 0 && !DateTimeOffset.TryParse(dueText, out var _)) return Task.FromResult(ToolResult.Fail("due_at 必须是 ISO 8601 时间", "invalid_arguments"));
        var item = new WorkItem
        {
            ProjectId = projectId,
            Title = title,
            Detail = ToolArgs.Str(a, "detail"),
            Owner = ToolArgs.Str(a, "owner"),
            DueAt = dueText.Length > 0 ? DateTimeOffset.Parse(dueText) : null,
            Priority = ToolArgs.Str(a, "priority", WorkItemPriorities.Normal),
            SourceKind = "agent",
            SourceRef = ToolArgs.Str(a, "source_ref") is { Length: > 0 } source ? source : $"agent:{c.RunId}:{title.ToLowerInvariant()}",
        };
        try
        {
            var created = store.Create(c.UserId, item, ProjectTools.Actor(c));
            ProjectTools.Receipt(c, "capture_work_item", projectId, $"已记录事项：{created.Title}");
            return Task.FromResult(ToolResult.Ok($"已记录事项（{created.Id}）：{created.Title}｜{WorkItemStatuses.Label(created.Status)}"));
        }
        catch (Exception e) { return Task.FromResult(ToolResult.Fail("记录事项失败：" + e.Message, "write_failed")); }
    }
}

sealed class ListWorkItemsTool(IProjectScope scope) : ITool
{
    public string Name => "list_work_items";
    public string Description => "查询当前用户的统一事项，可按项目、状态和关键词筛选，显示期限、优先级和来源。";
    public JsonObject Schema => ProjectTools.WithPid(ToolArgs.Schema(null,
        ("status", "string", "open / in_progress / blocked / done / cancelled / archived"),
        ("q", "string", "标题、详情、负责人或项目关键词")));
    public ToolCategory Category => ToolCategory.ReadOnly;

    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        if (c.Services?.GetService(typeof(IWorkItemStore)) is not IWorkItemStore store)
            return Task.FromResult(ToolResult.Fail("当前环境未启用统一事项", "unavailable"));
        try
        {
            var items = store.List(c.UserId, ProjectTools.PidOf(a, c), ToolArgs.Str(a, "status"), ToolArgs.Str(a, "q"));
            if (items.Count == 0) return Task.FromResult(ToolResult.Ok("没有匹配的事项"));
            var sb = new StringBuilder();
            foreach (var item in items.Take(50)
                .Where(x => ProjectTools.PidOf(a, c) is not { Length: > 0 } || x.ProjectId == ProjectTools.PidOf(a, c)))
                sb.AppendLine($"- [{WorkItemStatuses.Label(item.Status)}] {item.Title}｜{item.ProjectName}｜{item.Owner}｜{item.DueAt:yyyy-MM-dd}｜{WorkItemPriorities.Label(item.Priority)}｜id={item.Id}");
            return Task.FromResult(ToolResult.Ok(sb.ToString()));
        }
        catch (NotFoundException) { return Task.FromResult(ToolResult.Fail("项目不存在或无权访问", "not_found")); }
    }
}

sealed class UpdateWorkItemTool(IProjectScope scope) : ITool
{
    public string Name => "update_work_item";
    public string Description => "更新统一事项的状态、负责人、期限或追加进展历史，支持 expectedVersion 防止覆盖他人修改。";
    public JsonObject Schema => ToolArgs.Schema(new[] { "id" },
        ("id", "string", "事项 ID"),
        ("status", "string", "open / in_progress / blocked / done / cancelled / archived"),
        ("owner", "string", "负责人"),
        ("due_at", "string", "新的截止时间（ISO 8601）"),
        ("clear_due_at", "boolean", "是否清除截止时间"),
        ("note", "string", "追加的进展记录"),
        ("expected_version", "integer", "当前事项版本号"));
    public ToolCategory Category => ToolCategory.WorkspaceWrite;

    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        if (c.Services?.GetService(typeof(IWorkItemStore)) is not IWorkItemStore store)
            return Task.FromResult(ToolResult.Fail("当前环境未启用统一事项", "unavailable"));
        var dueText = ToolArgs.Str(a, "due_at");
        if (dueText.Length > 0 && !DateTimeOffset.TryParse(dueText, out var _)) return Task.FromResult(ToolResult.Fail("due_at 必须是 ISO 8601 时间", "invalid_arguments"));
        var patch = new WorkItemPatch
        {
            Status = ToolArgs.Str(a, "status") is { Length: > 0 } status ? status : null,
            Owner = ToolArgs.Str(a, "owner") is { Length: > 0 } owner ? owner : null,
            DueAt = dueText.Length > 0 ? DateTimeOffset.Parse(dueText) : null,
            ClearDueAt = ToolArgs.Bool(a, "clear_due_at", false),
            Note = ToolArgs.Str(a, "note") is { Length: > 0 } note ? note : null,
        };
        try
        {
            var id = ToolArgs.Str(a, "id");
            var item = store.Update(c.UserId, id, patch, ToolArgs.Int(a, "expected_version", 0) is { } v && v > 0 ? v : (int?)null, ProjectTools.Actor(c));
            return Task.FromResult(ToolResult.Ok($"事项已更新（{item.Id}）：{item.Title}｜{WorkItemStatuses.Label(item.Status)}｜版本 {item.Version}"));
        }
        catch (NotFoundException) { return Task.FromResult(ToolResult.Fail("事项不存在", "not_found")); }
        catch (ConflictException e) { return Task.FromResult(ToolResult.Fail(e.Message, "conflict")); }
        catch (Exception e) { return Task.FromResult(ToolResult.Fail("更新事项失败：" + e.Message, "write_failed")); }
    }
}
