using System.Text.Json.Nodes;
using YGServer.Projects;

namespace YGServer.Host;

/// <summary>
/// 项目要素嗅探的接口层（0.9.5）。
///
/// 口径与其它接口一致，不另起一套：
/// - **要素卡只属于提交它的那个人**：接口一律按当前登录用户取，不存在"看见别人的要素"；
/// - **落地必须显式**：只有 pending 的卡能落地/丢弃，处理过再处理 → 409；
/// - **关联目标必须是本人可见的项目**：不可见 → 404（不透露项目是否存在）；
/// - **只补空字段**：已有值不覆盖（服务层判，接口不抄一份规则）。
/// </summary>
public static partial class Api
{
    /// <summary>要素卡 → 接口返回结构（字段清单与匹配建议一并给出，前端直接渲染）。</summary>
    static object FactsDto(ProjectFacts f, IReadOnlyList<Project> candidates)
        => new
        {
            id = f.Id,
            status = f.Status,
            companyName = f.CompanyName,
            name = f.Name,
            sector = f.Sector,
            round = f.Round,
            raiseAmount = f.RaiseAmount,
            valuation = f.Valuation,
            amountUnit = f.AmountUnit,
            ownerName = f.OwnerName,
            team = f.Team,
            oneLinerOpinion = f.OneLinerOpinion,
            description = f.Description,
            sourceRunId = f.SourceRunId,
            sourceConversationId = f.SourceConversationId,
            sourceArtifact = f.SourceArtifact,
            sourceQuote = f.SourceQuote,
            // 来源类型：agent（Agent 交的）/ search（检索后自动开卡）/ auto（收尾兜底开卡）
            sourceKind = f.SourceKind,
            applyMode = f.ApplyMode,
            appliedProjectId = f.AppliedProjectId,
            filledFields = f.FilledFields,
            createdAt = f.CreatedAt,
            // 非空字段清单：前端按这个渲染，不用自己判断哪些字段有值
            fields = ProjectFactsService.FieldNames
                .Select(k => new { key = k, label = ProjectFactsService.LabelOf(k), value = ProjectFactsService.ValOf(f, k) })
                .Where(x => !string.IsNullOrEmpty(x.value)).ToList(),
            // 按公司名匹配到的本人项目：0 个 = 可新建；1 个 = 建议关联；多个 = 让人挑
            candidates = candidates.Select(p => new { id = p.Id, name = p.Name, companyName = p.CompanyName, stage = p.Stage, stageLabel = Stages.Label(p.Stage) }).ToList(),
        };

    static void MapProjectFacts(RouteGroupBuilder g)
    {
        // ---- 我的要素卡列表 ----
        g.MapGet("/project-facts", (HttpContext c) =>
        {
            var svc = c.Svc<ProjectFactsService>();
            var uid = U(c).Id;
            return Results.Ok(svc.List(uid).Select(f => FactsDto(f, svc.Candidates(uid, f.CompanyName))).ToList());
        });

        // ---- 单张要素卡 ----
        g.MapGet("/project-facts/{id}", (HttpContext c, string id) =>
        {
            var svc = c.Svc<ProjectFactsService>();
            var uid = U(c).Id;
            var f = svc.Get(uid, id);
            if (f == null) return Err(404, "not_found", "要素卡不存在");
            return Results.Ok(FactsDto(f, svc.Candidates(uid, f.CompanyName)));
        });

        // ---- 自动建卡（0.15.0）：搜索公司之后给这家公司开一张待确认卡片 ----
        // 口径与 Agent 手交的要素卡完全一致：公司名必填、出处必填、本人项目里已有同名公司则不建卡、
        // 同一（公司名 + 出处）幂等。仍然只是**待确认卡** —— 落地要人在要素卡页点确认。
        g.MapPost("/project-facts/auto", (HttpContext c, JsonObject body) =>
        {
            var svc = c.Svc<ProjectFactsService>();
            var uid = U(c).Id;
            var company = Str(body["companyName"]) ?? "";
            var artifact = Str(body["sourceArtifact"]) ?? "";
            var quote = Str(body["sourceQuote"]) ?? "";
            var kind = Str(body["sourceKind"]) ?? ProjectFacts.SourceSearch;
            if (kind is not (ProjectFacts.SourceSearch or ProjectFacts.SourceAuto or ProjectFacts.SourceAgent)) kind = ProjectFacts.SourceSearch;
            try
            {
                var r = svc.AutoCard(uid, company, artifact, quote, Actor(c), kind);
                if (r.ExistingProject != null)
                    return Results.Ok(new { created = false, existing = new { id = r.ExistingProject.Id, name = r.ExistingProject.Name, companyName = r.ExistingProject.CompanyName }, card = (object?)null });
                return Results.Ok(new { created = r.Created, existing = (object?)null, card = FactsDto(r.Card!, Array.Empty<Project>()) });
            }
            catch (ArgumentException ex) { return Err(400, "bad_request", ex.Message); }
        });

        // ---- 落地：补进已有项目 / 新建项目 ----
        g.MapPost("/project-facts/{id}/apply", (HttpContext c, string id, JsonObject body) =>
        {
            var svc = c.Svc<ProjectFactsService>();
            var uid = U(c).Id;
            var mode = Str(body["mode"]) ?? "";
            if (mode != "link" && mode != "create") return Err(400, "bad_request", "落地方式只能是 link（补进已有项目）或 create（新建项目）");

            var target = Str(body["targetProjectId"]);
            // 没指定目标时按公司名自动匹配：命中唯一才敢用；命中多个必须让人挑（否则可能写错项目）
            if (mode == "link" && string.IsNullOrWhiteSpace(target))
            {
                var f0 = svc.Get(uid, id);
                if (f0 == null) return Err(404, "not_found", "要素卡不存在");
                var cands = svc.Candidates(uid, f0.CompanyName);
                if (cands.Count == 0) return Err(400, "bad_request", "没有匹配到已有项目，请指定目标项目或改为新建项目");
                if (cands.Count > 1) return Err(409, "conflict", "匹配到多个同名项目，请指定要补进哪一个");
                target = cands[0].Id;
            }

            try
            {
                var (card, project) = svc.Apply(uid, id, mode, target, Actor(c));
                return Results.Ok(new { card = FactsDto(card, Array.Empty<Project>()), projectId = project.Id, projectName = project.Name });
            }
            catch (NotFoundException) { return Err(404, "not_found", "要素卡或项目不存在"); }
            catch (ConflictException ex) { return Err(409, "conflict", ex.Message); }
            catch (ArgumentException ex) { return Err(400, "bad_request", ex.Message); }
        });

        // ---- 丢弃 ----
        g.MapPost("/project-facts/{id}/discard", (HttpContext c, string id) =>
        {
            try
            {
                var card = c.Svc<ProjectFactsService>().Discard(U(c).Id, id, Actor(c));
                return Results.Ok(FactsDto(card, Array.Empty<Project>()));
            }
            catch (NotFoundException) { return Err(404, "not_found", "要素卡不存在"); }
            catch (ConflictException ex) { return Err(409, "conflict", ex.Message); }
        });
    }
}
