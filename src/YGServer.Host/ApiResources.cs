using System.Text.Json.Nodes;
using YGServer.Infrastructure;
using YGServer.Kernel;

namespace YGServer.Host;

public static partial class Api
{
    // ===== 资源库（规范 / 技能 / 子库 / 组合 / Soul）管理端 =====

    public sealed class SkillBody
    {
        public string? Name { get; set; }
        public string? Category { get; set; }
        public string? Summary { get; set; }
        public string? Io { get; set; }
        public string? Body { get; set; }
    }

    public sealed class StandardBody
    {
        public string? Name { get; set; }
        public string? Applies { get; set; }
        public string? Summary { get; set; }
        public string? Body { get; set; }
    }

    public sealed class CombinationBody
    {
        public string? Name { get; set; }
        public string? Scene { get; set; }
        public List<string>? Triggers { get; set; }
        public List<string>? Methods { get; set; }
        public List<string>? Standards { get; set; }
    }

    public sealed class SoulBody
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public string? Axis { get; set; }
        public string? Summary { get; set; }
        public string? Content { get; set; }
        public bool? Enabled { get; set; }
        public string? Source { get; set; }
    }

    static object SkillDto(SkillDoc s, bool detail = false)
    {
        var o = new Dictionary<string, object?>
        {
            ["id"] = s.Id, ["name"] = s.Name, ["category"] = s.Category, ["summary"] = s.Summary, ["io"] = s.Io,
            ["prefix"] = s.Id.Length > 1 && s.Id[1] == '-' ? s.Id[..1] : "",
        };
        if (detail) o["body"] = s.Body;
        return o;
    }

    static object StandardDto(StandardDoc s, bool detail = false)
    {
        var o = new Dictionary<string, object?>
        {
            ["id"] = s.Id, ["name"] = s.Name, ["prefix"] = s.Prefix, ["applies"] = s.Applies, ["summary"] = s.Summary,
            ["checks"] = s.Checks.Select(c => new { key = c.Key, value = c.Value }),
            ["templates"] = s.Templates,
        };
        if (detail) o["body"] = s.Body;
        return o;
    }

    static object CombinationDto(CombinationDoc x, bool detail = false)
    {
        var o = new Dictionary<string, object?>
        {
            ["code"] = x.Code, ["name"] = x.Name, ["scene"] = x.Scene,
            ["triggers"] = x.Triggers, ["methods"] = x.Methods, ["standards"] = x.Standards,
        };
        if (detail) o["text"] = x.Scene + "\n触发词：" + string.Join("、", x.Triggers);
        return o;
    }

    static object SoulDto(SoulDoc s) => new
    {
        id = s.Id, name = s.Name, axis = s.Axis, axisLabel = SoulAxis.Label(s.Axis),
        summary = s.Summary, content = s.Content, source = s.Source, enabled = s.Enabled,
    };

    static void MapResourceAdmin(RouteGroupBuilder a)
    {
        var r = a.MapGroup("/resources");

        // ---- 总览 ----
        r.MapGet("/overview", (HttpContext c) =>
        {
            var res = c.Svc<IPromptResources>();
            return Results.Ok(new
            {
                sublibraries = res.SubLibraries.Select(x => new { prefix = x.Prefix, name = x.Name, query = x.Query }),
                skillCount = res.AllSkills.Count,
                standardCount = res.AllStandards.Count,
                combinationCount = res.Combinations.Count,
                soulCount = res.Souls.Count,
                axes = SoulAxis.All.Select(x => new { key = x, label = SoulAxis.Label(x) }),
                skillsByPrefix = res.AllSkills.GroupBy(s => s.Id.Length > 1 && s.Id[1] == '-' ? s.Id[..1] : "其他")
                    .ToDictionary(g => g.Key, g => g.Count()),
                standardsByPrefix = res.AllStandards.GroupBy(s => s.Prefix)
                    .ToDictionary(g => g.Key, g => g.Count()),
            });
        });

        // ---- 元方法（技能）----
        r.MapGet("/skills", (HttpContext c, string? prefix, string? q) =>
        {
            var res = c.Svc<IPromptResources>();
            var list = res.AllSkills.AsEnumerable();
            if (!string.IsNullOrWhiteSpace(prefix)) list = list.Where(s => s.Id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(q))
            {
                var hits = res.SearchSkills(q, res.AllSkills.Select(s => s.Id), 50).Select(h => h.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                list = list.Where(s => hits.Contains(s.Id) || (s.Name + s.Summary + s.Category).Contains(q, StringComparison.OrdinalIgnoreCase));
            }
            return Results.Ok(list.OrderBy(s => s.Id).Select(s => SkillDto(s)));
        });
        r.MapGet("/skills/{id}", (HttpContext c, string id) =>
        {
            var s = c.Svc<IPromptResources>().AllSkills.FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            return s == null ? Err(404, "not_found", "技能不存在") : Results.Ok(SkillDto(s, true));
        });
        r.MapPut("/skills/{id}", (HttpContext c, string id, SkillBody b) =>
        {
            var res = c.Svc<IPromptResources>();
            var cur = res.AllSkills.FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            var doc = new SkillDoc(id,
                b.Name ?? cur?.Name ?? id,
                b.Category ?? cur?.Category ?? "",
                b.Summary ?? cur?.Summary ?? "",
                b.Io ?? cur?.Io ?? "",
                b.Body ?? cur?.Body ?? "");
            c.Svc<SystemResourceStore>().SaveSkill(doc);
            c.Svc<SystemStore>().AdminAudit(U(c).Login, "resource.skill.update", id);
            return Results.Ok(SkillDto(doc, true));
        });

        // ---- 规范 ----
        r.MapGet("/standards", (HttpContext c, string? prefix, string? q) =>
        {
            var res = c.Svc<IPromptResources>();
            var list = res.AllStandards.AsEnumerable();
            if (!string.IsNullOrWhiteSpace(prefix)) list = list.Where(s => s.Prefix.Equals(prefix, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(q))
            {
                var hits = res.SearchStandards(q, 100).Select(h => h.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                list = list.Where(s => hits.Contains(s.Id) || (s.Name + s.Summary + s.Applies).Contains(q, StringComparison.OrdinalIgnoreCase));
            }
            return Results.Ok(list.OrderBy(s => s.Id).Select(s => StandardDto(s)));
        });
        r.MapGet("/standards/{id}", (HttpContext c, string id) =>
        {
            var s = c.Svc<IPromptResources>().AllStandards.FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            return s == null ? Err(404, "not_found", "规范不存在") : Results.Ok(StandardDto(s, true));
        });
        r.MapPut("/standards/{id}", (HttpContext c, string id, StandardBody b) =>
        {
            var res = c.Svc<IPromptResources>();
            var cur = res.AllStandards.FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (cur == null) return Err(404, "not_found", "规范不存在");
            var body = b.Body ?? cur.Body;
            // 机器校验项从正文解析：改正文即改验收标准
            var checks = CheckSpec.Parse(body);
            var prefix = cur.Prefix.Length > 0 ? cur.Prefix : (id.Length > 1 && id[1] == '-' ? id[..1] : "");
            var doc = new StandardDoc(id, prefix, b.Name ?? cur.Name, b.Applies ?? cur.Applies, b.Summary ?? cur.Summary, body)
            {
                Checks = checks,
                Templates = CheckSpec.Templates(body),
            };
            c.Svc<SystemResourceStore>().SaveStandard(doc);
            c.Svc<SystemStore>().AdminAudit(U(c).Login, "resource.standard.update", id);
            return Results.Ok(StandardDto(doc, true));
        });

        // ---- 子库 ----
        r.MapGet("/sublibraries", (HttpContext c) => Results.Ok(c.Svc<IPromptResources>().SubLibraries.Select(x => new { prefix = x.Prefix, name = x.Name, query = x.Query, body = x.Body })));
        r.MapGet("/sublibraries/{prefix}", (HttpContext c, string prefix) =>
        {
            var res = c.Svc<IPromptResources>();
            var s = res.SubLibraries.FirstOrDefault(x => x.Prefix.Equals(prefix, StringComparison.OrdinalIgnoreCase));
            if (s == null) return Err(404, "not_found", "子库不存在");
            return Results.Ok(new { prefix = s.Prefix, name = s.Name, query = s.Query, body = res.SubLibraryBody(s.Prefix) ?? s.Body });
        });

        // ---- 组合 ----
        r.MapGet("/combinations", (HttpContext c, string? q) =>
        {
            var res = c.Svc<IPromptResources>();
            var list = res.Combinations.AsEnumerable();
            if (!string.IsNullOrWhiteSpace(q))
            {
                var hits = res.SearchCombinations(q, 100).Select(h => h.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                list = list.Where(x => hits.Contains(x.Code) || (x.Name + x.Scene + string.Join(" ", x.Triggers)).Contains(q, StringComparison.OrdinalIgnoreCase));
            }
            return Results.Ok(list.Select(x => CombinationDto(x)));
        });
        r.MapGet("/combinations/{code}", (HttpContext c, string code) =>
        {
            var res = c.Svc<IPromptResources>();
            var x = res.Combinations.FirstOrDefault(y => y.Code.Equals(code, StringComparison.OrdinalIgnoreCase));
            if (x == null) return Err(404, "not_found", "组合不存在");
            return Results.Ok(new { code = x.Code, name = x.Name, scene = x.Scene, triggers = x.Triggers, methods = x.Methods, standards = x.Standards, text = res.CombinationBody(x.Code) });
        });
        r.MapPut("/combinations/{code}", (HttpContext c, string code, CombinationBody b) =>
        {
            var res = c.Svc<IPromptResources>();
            var cur = res.Combinations.FirstOrDefault(x => x.Code.Equals(code, StringComparison.OrdinalIgnoreCase));
            if (cur == null) return Err(404, "not_found", "组合不存在");
            // 引用完整性：方法与规范必须真实存在，否则模型会去读不存在的编号
            var skillIds = res.AllSkills.Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var stdIds = res.AllStandards.Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var methods = b.Methods ?? cur.Methods;
            var standards = b.Standards ?? cur.Standards;
            var badM = methods.Where(m => !skillIds.Contains(m)).ToList();
            var badS = standards.Where(s => !stdIds.Contains(s)).ToList();
            if (badM.Count > 0) return Err(400, "bad_request", "方法编号不存在：" + string.Join("、", badM));
            if (badS.Count > 0) return Err(400, "bad_request", "规范编号不存在：" + string.Join("、", badS));
            var doc = new CombinationDoc(code, b.Name ?? cur.Name, b.Scene ?? cur.Scene, b.Triggers ?? cur.Triggers, methods, standards);
            c.Svc<SystemResourceStore>().SaveCombination(doc);
            c.Svc<SystemStore>().AdminAudit(U(c).Login, "resource.combination.update", code);
            return Results.Ok(CombinationDto(doc));
        });

        // ---- Soul ----
        r.MapGet("/souls", (HttpContext c) =>
        {
            var res = c.Svc<IPromptResources>();
            var store = c.Svc<SystemResourceStore>();
            var file = res.Souls.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
            var over = store.SoulOverrides();
            var all = new Dictionary<string, SoulDoc>(file, StringComparer.OrdinalIgnoreCase);
            foreach (var kv in over) all[kv.Key] = kv.Value;
            return Results.Ok(all.Values
                .OrderBy(s => Array.IndexOf(SoulAxis.All, s.Axis) is var i && i >= 0 ? i : 99)
                .ThenBy(s => s.Name)
                .Select(s => new { id = s.Id, name = s.Name, axis = s.Axis, axisLabel = SoulAxis.Label(s.Axis), summary = s.Summary, content = s.Content, source = s.Source, enabled = s.Enabled, edited = over.ContainsKey(s.Id) }));
        });
        r.MapPost("/souls", (HttpContext c, SoulBody b) =>
        {
            if (string.IsNullOrWhiteSpace(b.Name)) return Err(400, "bad_request", "名称不能为空");
            var axis = (b.Axis ?? "").Trim().ToLowerInvariant();
            if (!SoulAxis.IsValid(axis)) return Err(400, "bad_request", "性格轴必须是 drive / style / risk / free");
            var id = string.IsNullOrWhiteSpace(b.Id) ? "S-" + axis.ToUpperInvariant() + "-" + DateTimeOffset.UtcNow.ToString("MMddHHmmss") : b.Id.Trim();
            var doc = new SoulDoc(id, b.Name.Trim(), axis, b.Summary ?? "", b.Content ?? "", b.Source ?? "user", b.Enabled ?? true);
            c.Svc<SystemResourceStore>().SaveSoul(doc);
            c.Svc<SystemStore>().AdminAudit(U(c).Login, "resource.soul.create", id);
            return Results.Ok(SoulDto(doc));
        });
        r.MapPut("/souls/{id}", (HttpContext c, string id, SoulBody b) =>
        {
            var res = c.Svc<IPromptResources>();
            var store = c.Svc<SystemResourceStore>();
            var cur = res.Souls.FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
                      ?? store.SoulOverrides().Values.FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (cur == null) return Err(404, "not_found", "性格条目不存在");
            var axis = string.IsNullOrWhiteSpace(b.Axis) ? cur.Axis : b.Axis.Trim().ToLowerInvariant();
            if (!SoulAxis.IsValid(axis)) return Err(400, "bad_request", "性格轴必须是 drive / style / risk / free");
            var doc = new SoulDoc(id, b.Name ?? cur.Name, axis, b.Summary ?? cur.Summary, b.Content ?? cur.Content, cur.Source, b.Enabled ?? cur.Enabled);
            store.SaveSoul(doc);
            c.Svc<SystemStore>().AdminAudit(U(c).Login, "resource.soul.update", id);
            return Results.Ok(SoulDto(doc));
        });
        r.MapDelete("/souls/{id}", (HttpContext c, string id) =>
        {
            var store = c.Svc<SystemResourceStore>();
            store.DeleteSoul(id);
            c.Svc<SystemStore>().AdminAudit(U(c).Login, "resource.soul.delete", id);
            return Results.Ok(new { ok = true });
        });

        // ---- Agent 绑定性格的互斥预检（保存期前端调用）----
        r.MapPost("/souls/check", (HttpContext c, JsonObject body) =>
        {
            var ids = (body["soulIds"] as JsonArray)?.Select(x => x?.GetValue<string>() ?? "").Where(x => x.Length > 0).ToList() ?? new List<string>();
            var souls = c.Svc<IPromptResources>().Souls;
            var picked = new List<SoulDoc>();
            var missing = new List<string>();
            foreach (var id in ids)
            {
                var s = souls.FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
                if (s == null) missing.Add(id); else picked.Add(s);
            }
            var conflicts = SoulGuard.Conflicts(picked);
            return Results.Ok(new { ok = conflicts.Count == 0 && missing.Count == 0, conflicts, missing });
        });
    }
}
