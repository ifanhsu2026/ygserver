using System.Text.Json.Nodes;
using YGServer.Projects;

namespace YGServer.Host;

/// <summary>
/// 项目 KPI 与结项复盘的接口（0.9.2）。
///
/// KPI 回答「这个项目现在什么状态」，复盘回答「这个项目怎么走到这儿的」。
/// 两者都只汇总**已有事实**，不下新结论 —— 结论仍由人签发。
/// </summary>
public static partial class Api
{
    static void MapProjectKpi(RouteGroupBuilder g)
    {
        // 项目概览 KPI
        g.MapGet("/shared-projects/{id}/kpi", (HttpContext c, string id) =>
        {
            if (RequireSharedProjects(c) is { } r0) return r0;
            if (c.Svc<ProjectAccess>().Resolve(c, id) == null) return Err(404, "not_found", "项目不存在或无权访问");
            return Results.Ok(c.Svc<SharedProjectKpi>().Kpi(id));
        });

        // 结项复盘（Markdown + 同一份 KPI）
        g.MapGet("/shared-projects/{id}/review", (HttpContext c, string id) =>
        {
            if (RequireSharedProjects(c) is { } r0) return r0;
            if (c.Svc<ProjectAccess>().Resolve(c, id) == null) return Err(404, "not_found", "项目不存在或无权访问");
            var (md, kpi) = c.Svc<SharedProjectKpi>().Review(id);
            return Results.Ok(new { markdown = md, kpi });
        });
    }
}
