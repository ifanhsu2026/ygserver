using YGServer.Projects;

namespace YGServer.Host;

public static partial class Api
{
    static object ResourceDto(ResourceItem item) => new
    {
        @ref = item.Ref,
        module = item.Module,
        type = item.Type,
        id = item.Id,
        projectId = item.ProjectId,
        projectName = item.ProjectName,
        title = item.Title,
        excerpt = item.Excerpt,
        downloadUrl = item.DownloadUrl,
        locator = item.Locator,
        locatorKind = item.LocatorKind,
        version = item.Version,
        sourceStatus = item.SourceStatus,
        updatedAt = item.UpdatedAt,
        nextOffset = item.NextOffset,
    };

    static void MapResourceCatalog(RouteGroupBuilder g)
    {
        g.MapGet("/resources/search", (HttpContext c, string q, string? projectId, int? limit) =>
        {
            try
            {
                var result = c.Svc<ResourceCatalog>().Search(U(c).Id, q, projectId, limit ?? 20);
                // cardSuggestion（0.15.0）：检索词像一家公司且本人项目里没有同名公司时给出建议，
                // 前端据此**自动**开一张待确认的项目要素卡 —— 搜完公司就有项目卡片，不用手工誊台账。
                var sug = result.CardSuggestion;
                return Results.Ok(new
                {
                    status = result.Status,
                    items = result.Items.Select(ResourceDto).ToList(),
                    failures = result.Failures,
                    cardSuggestion = sug == null ? null : new
                    {
                        companyName = sug.CompanyName,
                        sourceArtifact = sug.SourceArtifact,
                        sourceQuote = sug.SourceQuote,
                        sourceRef = sug.SourceRef,
                    },
                });
            }
            catch (NotFoundException) { return Err(404, "not_found", "项目不存在"); }
            catch (ArgumentException e) { return Err(400, "bad_request", e.Message); }
        });

        g.MapGet("/resources/{reference}", (HttpContext c, string reference, int? offset, int? limit) =>
        {
            try
            {
                var item = c.Svc<ResourceCatalog>().Read(U(c).Id, reference, offset ?? 0, limit ?? 8000);
                if (item == null) return Err(404, "not_found", "资源不存在或无权访问");
                return Results.Ok(ResourceDto(item));
            }
            catch (ArgumentException e) { return Err(400, "bad_request", e.Message); }
        });
    }
}
