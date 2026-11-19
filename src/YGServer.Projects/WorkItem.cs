namespace YGServer.Projects;

public sealed class WorkItem : Entity
{
    public string ProjectId { get; set; } = "";
    public string ProjectName { get; set; } = "";
    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";
    public string Status { get; set; } = WorkItemStatuses.Open;
    public string Priority { get; set; } = WorkItemPriorities.Normal;
    public string Owner { get; set; } = "";
    public DateTimeOffset? DueAt { get; set; }
    public string SourceKind { get; set; } = "manual";
    public string SourceRef { get; set; } = "";
    public bool IsOverdue => DueAt is { } d && d < DateTimeOffset.UtcNow && Status is not (WorkItemStatuses.Done or WorkItemStatuses.Cancelled or WorkItemStatuses.Archived);
}

public static class WorkItemStatuses
{
    public const string Open = "open", InProgress = "in_progress", Blocked = "blocked", Done = "done", Cancelled = "cancelled", Archived = "archived";
    public static readonly string[] All = { Open, InProgress, Blocked, Done, Cancelled, Archived };
    public static string Label(string status) => status switch
    {
        InProgress => "进行中",
        Blocked => "阻塞",
        Done => "已完成",
        Cancelled => "已取消",
        Archived => "已归档",
        _ => "待办",
    };
}

public static class WorkItemPriorities
{
    public const string Low = "low", Normal = "normal", High = "high", Urgent = "urgent";
    public static readonly string[] All = { Low, Normal, High, Urgent };
    public static string Label(string priority) => priority switch { Low => "低", High => "高", Urgent => "紧急", _ => "普通" };
}

public sealed class WorkItemProgress
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string WorkItemId { get; set; } = "";
    public string Note { get; set; } = "";
    public string Status { get; set; } = "";
    public string Actor { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class WorkItemPatch
{
    public string? Title { get; set; }
    public string? Detail { get; set; }
    public string? Status { get; set; }
    public string? Priority { get; set; }
    public string? Owner { get; set; }
    public DateTimeOffset? DueAt { get; set; }
    public bool ClearDueAt { get; set; }
    public string? Note { get; set; }
}

public interface IWorkItemStore
{
    WorkItem Create(string userId, WorkItem item, string actor);
    WorkItem? Get(string userId, string id);
    IReadOnlyList<WorkItem> List(string userId, string? projectId, string? status, string? query);
    WorkItem Update(string userId, string id, WorkItemPatch patch, int? expectedVersion, string actor);
    IReadOnlyList<WorkItemProgress> Progress(string userId, string id);
}
