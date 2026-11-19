using YGServer.Infrastructure;
using YGServer.Kernel;
using YGServer.Projects;

namespace YGServer.Host;

public sealed class WorkItemStore : IWorkItemStore
{
    private const string CItems = "workitem", CProgress = "workitem_progress";
    private readonly ProjectAccess _access;
    private readonly UserStores _users;

    public WorkItemStore(ProjectAccess access, UserStores users) { _access = access; _users = users; }
    private IDocStore Docs(string userId) => _users.Docs(userId);

    public WorkItem Create(string userId, WorkItem item, string actor)
    {
        if (string.IsNullOrWhiteSpace(item.Title)) throw new ArgumentException("事项标题不能为空");
        if (Array.IndexOf(WorkItemStatuses.All, item.Status) < 0) throw new ArgumentException("事项状态无效");
        if (Array.IndexOf(WorkItemPriorities.All, item.Priority) < 0) throw new ArgumentException("事项优先级无效");
        if (!string.IsNullOrWhiteSpace(item.ProjectId))
        {
            var svc = _access.Resolve(userId, item.ProjectId) ?? throw new NotFoundException("项目不存在");
            item.ProjectName = svc.Require(item.ProjectId).Name;
        }
        else item.ProjectName = "个人事项";
        var docs = Docs(userId);
        if (!string.IsNullOrWhiteSpace(item.SourceRef))
        {
            var existing = docs.List<WorkItem>(CItems, limit: 5000).FirstOrDefault(x => x.SourceRef == item.SourceRef);
            if (existing != null) return existing;
        }
        return docs.Tx(() =>
        {
            if (!string.IsNullOrWhiteSpace(item.SourceRef))
            {
                var existing = docs.List<WorkItem>(CItems, limit: 5000).FirstOrDefault(x => x.SourceRef == item.SourceRef);
                if (existing != null) return existing;
            }
            item.Id = Guid.NewGuid().ToString("N");
            item.CreatedBy = actor;
            item.CreatedAt = item.UpdatedAt = DateTimeOffset.UtcNow;
            item.Version = 1;
            docs.Put(CItems, item.Id, item, item.ProjectId, item.Status, item.UpdatedAt.ToString("yyyyMMddHHmmssfff"));
            if (!string.IsNullOrWhiteSpace(item.ProjectId)) _access.Resolve(userId, item.ProjectId)!.Audit(item.ProjectId, actor, "workitem.create", "WorkItem", item.Id, $"新建事项：{item.Title}");
            return item;
        });
    }

    public WorkItem? Get(string userId, string id)
    {
        var item = Docs(userId).Get<WorkItem>(CItems, id);
        if (item == null) return null;
        if (!string.IsNullOrWhiteSpace(item.ProjectId) && _access.Resolve(userId, item.ProjectId) == null) return null;
        return item;
    }

    public IReadOnlyList<WorkItem> List(string userId, string? projectId, string? status, string? query)
    {
        if (!string.IsNullOrWhiteSpace(projectId) && _access.Resolve(userId, projectId) == null) throw new NotFoundException("项目不存在");
        return Docs(userId).List<WorkItem>(CItems, limit: 5000, descending: true)
            .Where(x => string.IsNullOrWhiteSpace(projectId) || x.ProjectId == projectId)
            .Where(x => string.IsNullOrWhiteSpace(status) || x.Status == status)
            .Where(x => string.IsNullOrWhiteSpace(query) || (x.Title + x.Detail + x.Owner + x.ProjectName).Contains(query!, StringComparison.OrdinalIgnoreCase))
            .Where(x => string.IsNullOrWhiteSpace(x.ProjectId) || _access.Resolve(userId, x.ProjectId) != null)
            .OrderBy(x => x.IsOverdue ? 0 : 1).ThenBy(x => x.DueAt ?? DateTimeOffset.MaxValue).ThenByDescending(x => x.UpdatedAt)
            .ToList();
    }

    public WorkItem Update(string userId, string id, WorkItemPatch patch, int? expectedVersion, string actor)
    {
        var docs = Docs(userId);
        return docs.Tx(() =>
        {
            var item = Get(userId, id) ?? throw new NotFoundException("事项不存在");
            if (expectedVersion.HasValue && expectedVersion.Value != item.Version) throw new ConflictException($"事项已被他人修改（当前版本 {item.Version}），请刷新后重试");
            if (patch.Title != null)
            {
                if (string.IsNullOrWhiteSpace(patch.Title)) throw new ArgumentException("事项标题不能为空");
                item.Title = patch.Title.Trim();
            }
            if (patch.Detail != null) item.Detail = patch.Detail;
            if (patch.Status != null)
            {
                if (Array.IndexOf(WorkItemStatuses.All, patch.Status) < 0) throw new ArgumentException("事项状态无效");
                item.Status = patch.Status;
            }
            if (patch.Priority != null)
            {
                if (Array.IndexOf(WorkItemPriorities.All, patch.Priority) < 0) throw new ArgumentException("事项优先级无效");
                item.Priority = patch.Priority;
            }
            if (patch.Owner != null) item.Owner = patch.Owner;
            if (patch.ClearDueAt) item.DueAt = null;
            else if (patch.DueAt.HasValue) item.DueAt = patch.DueAt;
            item.UpdatedAt = DateTimeOffset.UtcNow;
            item.Version += 1;
            docs.Put(CItems, item.Id, item, item.ProjectId, item.Status, item.UpdatedAt.ToString("yyyyMMddHHmmssfff"));
            if (!string.IsNullOrWhiteSpace(patch.Note))
                docs.Put(CProgress, Guid.NewGuid().ToString("N"), new WorkItemProgress { WorkItemId = item.Id, Note = patch.Note.Trim(), Status = item.Status, Actor = actor }, item.Id, item.Status, item.UpdatedAt.ToString("yyyyMMddHHmmssfff"));
            if (!string.IsNullOrWhiteSpace(item.ProjectId)) _access.Resolve(userId, item.ProjectId)!.Audit(item.ProjectId, actor, "workitem.update", "WorkItem", item.Id, string.IsNullOrWhiteSpace(patch.Note) ? $"更新事项：{item.Title}" : patch.Note.Trim());
            return item;
        });
    }

    public IReadOnlyList<WorkItemProgress> Progress(string userId, string id) =>
        Docs(userId).List<WorkItemProgress>(CProgress, id, limit: 1000, descending: true);
}
