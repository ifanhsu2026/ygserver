using System.Text.Json;
using System.Text.Json.Nodes;
using YGServer.Projects;

namespace YGServer.Host;

public static partial class Api
{
    static object WorkItemDto(WorkItem item) => new
    {
        item.Id,
        item.ProjectId,
        item.ProjectName,
        item.Title,
        item.Detail,
        item.Status,
        statusLabel = WorkItemStatuses.Label(item.Status),
        item.Priority,
        priorityLabel = WorkItemPriorities.Label(item.Priority),
        item.Owner,
        item.DueAt,
        item.SourceKind,
        item.SourceRef,
        item.CreatedBy,
        item.CreatedAt,
        item.UpdatedAt,
        item.Version,
        isOverdue = item.IsOverdue,
    };

    static DateTimeOffset? Due(JsonNode? node) => DateTimeOffset.TryParse(Str(node), out var value) ? value : null;

    static WorkItemPatch Patch(JsonObject body) => new()
    {
        Title = Str(body["title"]),
        Detail = Str(body["detail"]),
        Status = Str(body["status"]),
        Priority = Str(body["priority"]),
        Owner = Str(body["owner"]),
        DueAt = Due(body["dueAt"]),
        ClearDueAt = body["clearDueAt"] is JsonValue clear && clear.GetValueKind() == JsonValueKind.True,
        Note = Str(body["note"]),
    };

    static void MapWorkItems(RouteGroupBuilder g)
    {
        g.MapGet("/work-items", (HttpContext c, string? projectId, string? status, string? q) =>
        {
            try { return Results.Ok(c.Svc<WorkItemStore>().List(U(c).Id, projectId, status, q).Select(WorkItemDto).ToList()); }
            catch (NotFoundException) { return Err(404, "not_found", "项目不存在"); }
        });

        g.MapGet("/work-items/{id}", (HttpContext c, string id) =>
        {
            var item = c.Svc<WorkItemStore>().Get(U(c).Id, id);
            return item == null ? Err(404, "not_found", "事项不存在") : Results.Ok(WorkItemDto(item));
        });

        g.MapPost("/work-items", (HttpContext c, JsonObject body) =>
        {
            try
            {
                var item = new WorkItem
                {
                    ProjectId = Str(body["projectId"]) ?? "",
                    Title = Str(body["title"]) ?? "",
                    Detail = Str(body["detail"]) ?? "",
                    Status = Str(body["status"]) ?? WorkItemStatuses.Open,
                    Priority = Str(body["priority"]) ?? WorkItemPriorities.Normal,
                    Owner = Str(body["owner"]) ?? "",
                    DueAt = Due(body["dueAt"]),
                    SourceKind = Str(body["sourceKind"]) ?? "manual",
                    SourceRef = Str(body["sourceRef"]) ?? "",
                };
                return Results.Ok(WorkItemDto(c.Svc<WorkItemStore>().Create(U(c).Id, item, Actor(c))));
            }
            catch (NotFoundException) { return Err(404, "not_found", "项目不存在"); }
            catch (ArgumentException e) { return Err(400, "bad_request", e.Message); }
        });

        g.MapPatch("/work-items/{id}", (HttpContext c, string id, JsonObject body) =>
        {
            try { return Results.Ok(WorkItemDto(c.Svc<WorkItemStore>().Update(U(c).Id, id, Patch(body), Int(body["expectedVersion"]), Actor(c)))); }
            catch (NotFoundException) { return Err(404, "not_found", "事项不存在"); }
            catch (ConflictException e) { return Err(409, "conflict", e.Message); }
            catch (ArgumentException e) { return Err(400, "bad_request", e.Message); }
        });

        g.MapGet("/work-items/{id}/progress", (HttpContext c, string id) =>
            Results.Ok(c.Svc<WorkItemStore>().Progress(U(c).Id, id)));

        g.MapPost("/work-items/{id}/progress", (HttpContext c, string id, JsonObject body) =>
        {
            if (string.IsNullOrWhiteSpace(Str(body["note"]))) return Err(400, "bad_request", "进展内容不能为空");
            try { return Results.Ok(WorkItemDto(c.Svc<WorkItemStore>().Update(U(c).Id, id, Patch(body), Int(body["expectedVersion"]), Actor(c)))); }
            catch (NotFoundException) { return Err(404, "not_found", "事项不存在"); }
            catch (ConflictException e) { return Err(409, "conflict", e.Message); }
            catch (ArgumentException e) { return Err(400, "bad_request", e.Message); }
        });
    }
}
