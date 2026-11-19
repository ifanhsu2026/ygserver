using System.Text.Json.Nodes;
using YGServer.Projects;

namespace YGServer.Host;

public static partial class Api
{
    /// <summary>初筛七维：只校验「已填的维度合法」——**允许人先记不完整的笔记**。</summary>
    /// <remarks>
    /// 缺维不等于「很差」，写笔记时不该拒（人可能只填了一部分）。
    /// 真正要防的是「拿不完整的数据下结论」：那由 <see cref="ScreeningEvaluation.Evaluate"/>
    /// 负责 —— 维度不全时不给推进/观察/拒绝，只列出缺哪几维。
    /// Agent 工具层（submit_screening_assessment）则要求七维齐全：它是结构化产出，不是随手记。
    /// </remarks>
    static bool ValidScreening(ScreeningNote note) =>
        note.Dimensions.All(kv => ScreeningDimensions.All.Contains(kv.Key) && kv.Value is >= 0 and <= 5)
        && note.Confidence is >= 0 and <= 1 && note.StrategyFit is >= 0 and <= 1;

    static void MapScreeningDiligence(RouteGroupBuilder g)
    {
        g.MapGet("/projects/{pid}/screening-evaluation", (HttpContext c, string pid) =>
        {
            if (Reject(c, pid, out var acc) is { } err) return err;
            var note = acc.Service.List<ScreeningNote>(ProjectService.CScreening, pid).FirstOrDefault() ?? new ScreeningNote();
            var risks = acc.Service.List<RiskFlag>(ProjectService.CRisk, pid);
            return Results.Ok(ScreeningEvaluation.Evaluate(note, risks));
        });

        g.MapGet("/projects/{pid}/diligence-matrix", (HttpContext c, string pid) =>
        {
            if (Reject(c, pid, out var acc) is { } err) return err;
            return Results.Ok(c.Svc<DiligenceMatrix>().Get(U(c).Id, pid));
        });

        g.MapPost("/projects/{pid}/diligence-matrix/generate", (HttpContext c, string pid, JsonObject? body) =>
        {
            if (Reject(c, pid, out var acc) is { } err) return err;
            var areas = (body?["areas"] as JsonArray)?.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToList();
            var created = acc.Service.GenerateDiligenceTasks(pid, Actor(c), areas);
            return Results.Ok(new { created = created.Count, tasks = created, matrix = c.Svc<DiligenceMatrix>().Get(U(c).Id, pid) });
        });
    }
}
