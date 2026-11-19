using YGServer.Projects;

namespace YGServer.Host;

public static partial class Api
{
    static void MapConclusionReview(RouteGroupBuilder g)
    {
        g.MapGet("/shared-projects/{id}/conclusion-review", (HttpContext c, string id) =>
        {
            var pid = ResolveResearchProject(c, id);
            if (pid == null) return Err(404, "not_found", "项目不存在");
            try { return Results.Ok(c.Svc<ConclusionReview>().Review(U(c).Id, pid)); }
            catch (NotFoundException) { return Err(404, "not_found", "项目不存在"); }
            catch (ArgumentException e) { return Err(400, "bad_request", e.Message); }
        });
    }
}
