using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using YGServer.Host;
using YGServer.Kernel;
using YGServer.Projects;

namespace YGServer.Tests;

/// <summary>
/// 「宿主容器 → Agent 工具」的接线回归测试（0.9.2）。
///
/// **钉住的是什么**：Projects 层的项目工具（研究域 / 会后跟进 / 投委会 Memo）不直接引用宿主实现，
/// 而是通过 <c>ToolContext.Services</c> 取 <c>IResearchSink</c> / <c>IFollowUpSink</c> / <c>IICSink</c>。
/// 这条链一旦断在「AgentRunner 没拿到容器」那一环，工具不会报错退出，而是**如实报「未启用」**——
/// 看起来像功能没做，其实是接线漏了。所以必须用测试把「容器确实接上了、工具确实写进去了」钉住。
///
/// 2026-11-18 实际发生：0.8.0~0.9.2 期间 <c>RunManager</c> 构造 <c>AgentRunner</c> 时没传 <c>services</c>，
/// 三个 sink 类工具在生产上全部是死的（接口层与单元测试都过，只有真实 Agent 调用才暴露）。
/// </summary>
public sealed class ToolSinkWiringTests : IClassFixture<HostFixture>
{
    readonly HostFixture _f;
    public ToolSinkWiringTests(HostFixture f) { _f = f; }

    /// <summary>AgentRunner 拿到的容器必须能解析出三个 sink 的宿主实现。</summary>
    [Fact]
    public void AgentRunner拿到的容器能解析三个sink()
    {
        var rm = _f.App.Services.GetRequiredService<RunManager>();
        Assert.NotNull(rm.ToolServices);                       // 断在这里 = 三个 sink 工具全部失效
        Assert.IsType<SharedIC>(rm.ToolServices!.GetService<IICSink>());
        Assert.IsType<SharedResearch>(rm.ToolServices.GetService<IResearchSink>());
        Assert.IsType<SharedFollowUp>(rm.ToolServices.GetService<IFollowUpSink>());
    }

    /// <summary>投委会 Memo 工具要真的写进 Memo（不是「未启用」）。</summary>
    [Fact]
    public async Task draft_ic_memo工具能真的写进Memo()
    {
        var admin = _f.Admin;
        // 打开共享项目开关
        var (_, st) = await admin.Get("/api/v1/admin/settings");
        st!["settings"]!["sharedProjectsEnabled"] = true;
        var (cs, _) = await admin.Put("/api/v1/admin/settings", new { settings = st["settings"], search = st["search"] });
        Assert.Equal(HttpStatusCode.OK, cs);

        // 管理员本人 + 团队长身份
        var (_, me) = await admin.Get("/api/v1/me");
        var adminId = me!["id"]!.GetValue<string>();
        var (ct, jt) = await admin.Post("/api/v1/admin/teams", new { name = "接线测试团队" });
        Assert.Equal(HttpStatusCode.OK, ct);
        var teamId = jt!["id"]!.GetValue<string>();
        var (cr, _) = await admin.Post($"/api/v1/admin/teams/{teamId}/roster", new { userId = adminId, role = "lead" });
        Assert.Equal(HttpStatusCode.OK, cr);
        var (cp, jp) = await admin.Post("/api/v1/shared-projects", new { teamId, name = "接线测试项目", company = "接线公司", track = "", goal = "" });
        Assert.Equal(HttpStatusCode.OK, cp);
        var pid = jp!["projectId"]!.GetValue<string>();

        // 建一条投委会决议
        var (cd, jd) = await admin.Post($"/api/v1/shared-projects/{pid}/ic-decisions", new { title = "接线测试决议" });
        Assert.Equal(HttpStatusCode.OK, cd);
        var did = jd!["id"]!.GetValue<string>();

        // 走真实的工具入口（和 Agent 调用的是同一条路）
        var access = _f.App.Services.GetRequiredService<ProjectAccess>();
        var rm = _f.App.Services.GetRequiredService<RunManager>();
        var tool = ProjectTools.Create(access).First(t => t.Name == "draft_ic_memo");
        var ctx = new ToolContext
        {
            UserId = adminId,
            ProjectId = pid,
            WorkspaceRoot = _f.Root.Path,
            RunDir = Path.Combine(_f.Root.Path, "run"),
            Services = rm.ToolServices,          // ← 这一行就是断过的地方
        };
        var args = new JsonObject { ["project_id"] = pid, ["decision_id"] = did, ["title"] = "背景", ["body"] = "接线测试正文" };
        var res = await tool.ExecuteAsync(args, ctx, CancellationToken.None);
        Assert.True(res.IsSuccess, $"工具失败：{res.Output}");

        // 真的落库了，并且标成 Agent 草稿
        var (_, jdec) = await admin.Get($"/api/v1/shared-projects/{pid}/ic-decisions/{did}");
        var sections = jdec!["sections"]!.AsArray();
        Assert.Single(sections);
        Assert.Equal("背景", sections[0]!["title"]!.GetValue<string>());
        Assert.Equal("接线测试正文", sections[0]!["body"]!.GetValue<string>());
        Assert.True(sections[0]!["fromAgent"]!.GetValue<bool>(), "Agent 写的内容必须标成草稿");
    }

    /// <summary>拿不到宿主实现时，工具必须如实报「未启用」，不能假装写成功。</summary>
    [Fact]
    public async Task 拿不到宿主实现时工具如实报未启用()
    {        var admin = _f.Admin;
        var (_, st) = await admin.Get("/api/v1/admin/settings");
        st!["settings"]!["sharedProjectsEnabled"] = true;
        await admin.Put("/api/v1/admin/settings", new { settings = st["settings"], search = st["search"] });

        var (_, me) = await admin.Get("/api/v1/me");
        var adminId = me!["id"]!.GetValue<string>();
        var (ct, jt) = await admin.Post("/api/v1/admin/teams", new { name = "接线测试团队B" });
        Assert.Equal(HttpStatusCode.OK, ct);
        var teamId = jt!["id"]!.GetValue<string>();
        await admin.Post($"/api/v1/admin/teams/{teamId}/roster", new { userId = adminId, role = "lead" });
        var (cp, jp) = await admin.Post("/api/v1/shared-projects", new { teamId, name = "接线测试项目B", company = "", track = "", goal = "" });
        Assert.Equal(HttpStatusCode.OK, cp);
        var pid = jp!["projectId"]!.GetValue<string>();
        var (cd, jd) = await admin.Post($"/api/v1/shared-projects/{pid}/ic-decisions", new { title = "接线测试决议B" });
        Assert.Equal(HttpStatusCode.OK, cd);
        var did = jd!["id"]!.GetValue<string>();

        var access = _f.App.Services.GetRequiredService<ProjectAccess>();
        var tool = ProjectTools.Create(access).First(t => t.Name == "draft_ic_memo");
        var ctx = new ToolContext
        {
            UserId = adminId,
            ProjectId = pid,
            WorkspaceRoot = _f.Root.Path,
            RunDir = Path.Combine(_f.Root.Path, "run"),
            Services = null,                    // 模拟容器没接上
        };
        var args = new JsonObject { ["project_id"] = pid, ["decision_id"] = did, ["title"] = "背景", ["body"] = "正文" };
        var res = await tool.ExecuteAsync(args, ctx, CancellationToken.None);
        Assert.False(res.IsSuccess);
        Assert.Contains("未启用", res.Output ?? "");
    }
}

/// <summary>
/// 预置 Agent 的工具白名单可达性（0.9.4）。
///
/// 为什么要单独钉：白名单（EnabledToolIds）是**权限边界** —— 工具在目录里、接线也通了，
/// 但预置 Agent 没勾它，模型就永远调不到。这条链断在「预置文件 → ImportPresets → 工具装配」，
/// 症状同样是「功能像是没做」，所以必须用测试钉住「装配出来的工具集里真的有它」。
/// </summary>
public sealed class PresetToolReachabilityTests : IClassFixture<HostFixture>
{
    readonly HostFixture _f;
    public PresetToolReachabilityTests(HostFixture f) { _f = f; }

    static readonly Dictionary<string, string[]> Expect = new()
    {
        ["main"] = new[] { "propose_thesis", "propose_evidence", "submit_proposal", "submit_followup", "list_followups", "draft_ic_memo", "submit_project_facts", "search_resources", "read_resource", "review_project_conclusions", "submit_screening_assessment", "get_diligence_matrix", "generate_diligence_tasks", "capture_work_item", "list_work_items", "update_work_item" },
        ["research"] = new[] { "propose_thesis", "propose_evidence", "submit_proposal", "submit_followup", "list_followups", "submit_project_facts", "search_resources", "read_resource", "review_project_conclusions", "submit_screening_assessment", "get_diligence_matrix", "generate_diligence_tasks", "capture_work_item", "list_work_items", "update_work_item" },
        ["ic"] = new[] { "draft_ic_memo", "submit_proposal", "list_followups", "submit_followup", "search_resources", "read_resource", "review_project_conclusions", "submit_screening_assessment", "get_diligence_matrix", "capture_work_item", "list_work_items", "update_work_item" },
        ["diligence"] = new[] { "propose_thesis", "propose_evidence", "submit_proposal", "submit_followup", "submit_project_facts", "search_resources", "read_resource", "review_project_conclusions", "submit_screening_assessment", "get_diligence_matrix", "generate_diligence_tasks", "capture_work_item", "list_work_items", "update_work_item" },
        // 一页纸研究做完就能把要素交上来（0.9.5 的主场景）
        ["onepager"] = new[] { "submit_project_facts", "search_resources", "read_resource" },
    };

    [Fact]
    public void 预置Agent的工具白名单带上了sink工具()
    {
        var dir = Path.Combine(FindResourcesLocal(), "agents");
        Assert.True(Directory.Exists(dir), "找不到预置 Agent 目录");
        foreach (var (key, tools) in Expect)
        {
            var f = Path.Combine(dir, key + ".json");
            Assert.True(File.Exists(f), $"缺少预置文件 {key}.json");
            var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(f));
            var ids = doc.RootElement.GetProperty("enabledToolIds").EnumerateArray().Select(x => x.GetString()!).ToList();
            foreach (var t in tools)
                Assert.Contains(t, ids);          // 预置文件里必须勾上
        }
    }

    static string FindResourcesLocal()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !Directory.Exists(Path.Combine(d.FullName, "resources", "agents"))) d = d.Parent;
        return Path.Combine(d!.FullName, "resources");
    }

    [Fact]
    public void 装配出来的工具集里真的有sink工具()
    {
        // 从库里读回预置 Agent（走 ImportPresets 的同步结果），再装配工具集看它到底能不能被调用
        var (code, json) = _f.Admin.Get("/api/v1/admin/agents").GetAwaiter().GetResult();
        Assert.Equal(HttpStatusCode.OK, code);
        var factory = _f.App.Services.GetRequiredService<ToolFactory>();
        var catalog = _f.App.Services.GetRequiredService<AgentCatalog>();
        var seen = new HashSet<string>();
        foreach (var a in json!.AsArray())
        {
            var key = a!["presetKey"]?.GetValue<string>();
            if (key == null || !Expect.ContainsKey(key)) continue;
            seen.Add(key);
            var def = catalog.All(true).First(x => x.PresetKey == key);
            var plan = factory.Plan(def);
            // 可达 = 直调工具集 ∪ 按需目录（目录里的工具由模型用 load_tools/invoke_tool 取用）
            var names = plan.Tools.All.Select(t => t.Name).ToHashSet();
            names.UnionWith(plan.Catalog.Entries.Select(e => e.Name));
            foreach (var t in Expect[key])
                Assert.Contains(t, names);        // 装配后必须真的能被调用
        }
        foreach (var key in Expect.Keys)
            Assert.Contains(key, seen);          // 预置 Agent 确实被播种了
    }
}
