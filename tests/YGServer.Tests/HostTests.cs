using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using YGServer.Host;
using YGServer.Infrastructure;
using YGServer.Kernel;

namespace YGServer.Tests;

public sealed class Client
{
    public readonly HttpClient Http;
    public string Csrf = "";
    public Client(int port) { Http = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer(), UseCookies = true }) { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(30) }; }

    public async Task<(HttpStatusCode code, JsonNode? json)> Send(HttpMethod m, string url, object? body = null)
    {
        using var req = new HttpRequestMessage(m, url);
        if (m != HttpMethod.Get) req.Headers.Add("X-CSRF-Token", Csrf);
        if (body != null) req.Content = new StringContent(body is JsonNode n ? n.Js() : System.Text.Json.JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var resp = await Http.SendAsync(req);
        var text = await resp.Content.ReadAsStringAsync();
        return (resp.StatusCode, string.IsNullOrWhiteSpace(text) ? null : TryParse(text));
    }
    static JsonNode? TryParse(string t) { try { return JsonNode.Parse(t); } catch { return JsonValue.Create(t); } }
    public Task<(HttpStatusCode code, JsonNode? json)> Get(string u) => Send(HttpMethod.Get, u);
    public Task<(HttpStatusCode code, JsonNode? json)> Post(string u, object? b = null) => Send(HttpMethod.Post, u, b ?? new { });
    public Task<(HttpStatusCode code, JsonNode? json)> Put(string u, object b) => Send(HttpMethod.Put, u, b);
    public Task<(HttpStatusCode code, JsonNode? json)> Patch(string u, object b) => Send(HttpMethod.Patch, u, b);
    public Task<(HttpStatusCode code, JsonNode? json)> Delete(string u) => Send(HttpMethod.Delete, u);

    public async Task<JsonNode> Login(string login, string pw)
    {
        var (c, j) = await Post("/api/v1/auth/login", new { login, password = pw });
        Assert.Equal(HttpStatusCode.OK, c); Csrf = j!["csrf"]!.GetValue<string>(); return j;
    }

    public async Task<(HttpStatusCode code, JsonNode? json)> Upload(string url, string fileName, string content, Dictionary<string, string>? fields = null)
    {
        using var form = new MultipartFormDataContent();
        var fc = new ByteArrayContent(Encoding.UTF8.GetBytes(content)); fc.Headers.ContentType = new MediaTypeHeaderValue("text/plain"); form.Add(fc, "file", fileName);
        foreach (var kv in fields ?? new()) form.Add(new StringContent(kv.Value), kv.Key);
        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = form }; req.Headers.Add("X-CSRF-Token", Csrf);
        using var resp = await Http.SendAsync(req); var t = await resp.Content.ReadAsStringAsync();
        return (resp.StatusCode, string.IsNullOrWhiteSpace(t) ? null : TryParse(t));
    }

    /// <summary>读取 SSE 直到 run.finished；handler 可对事件作出响应（如确认）。</summary>
    public async Task<List<(string type, JsonNode data)>> Events(string runId, Func<string, JsonNode, Task>? onEvent = null, long after = 0)
    {
        var list = new List<(string, JsonNode)>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var req = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/runs/{runId}/events?after={after}");
        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var reader = new StreamReader(await resp.Content.ReadAsStreamAsync(cts.Token));
        string? type = null;
        while (await reader.ReadLineAsync(cts.Token) is { } line)
        {
            if (line.StartsWith("event: ")) type = line[7..];
            else if (line.StartsWith("data: ") && type != null)
            {
                var data = JsonNode.Parse(line[6..])!; list.Add((type, data));
                if (onEvent != null) await onEvent(type, data);
                if (type == "run.finished") break;
            }
        }
        return list;
    }
}

public sealed class HostFixture : IAsyncLifetime
{
    public TempDir Root = new(); public WebApplication App = null!; public int Port; public FakeGateway Gw = new();
    public ServerPaths Paths = null!; public Client Admin = null!, Bob = null!, Eve = null!;
    public const string AdminPw = "Admin#Pass123", BobPw = "Bob#Pass12345";
    public string MainAgentId = "", ResearchAgentId = "", ModelId = "", BobId = "", EveId = "";

    static int FreePort() { var l = new TcpListener(System.Net.IPAddress.Loopback, 0); l.Start(); var p = ((System.Net.IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }

    public async Task InitializeAsync()
    {
        PasswordHasher.Iterations = 1000;
        Paths = new ServerPaths(Root.Path);
        CopyDir(FindResources(), Paths.Resources);
        Port = FreePort();
        App = HostApp.Build(Array.Empty<string>(), Paths, Gw, Port, service: false);
        await App.StartAsync();
        Admin = new Client(Port); Bob = new Client(Port); Eve = new Client(Port);

        var (c0, j0) = await Admin.Get("/api/v1/setup/status"); Assert.True(j0!["needsSetup"]!.GetValue<bool>());
        var (cBad, _) = await Admin.Post("/api/v1/setup", new { code = "wrong", login = "root", password = AdminPw }); Assert.Equal(HttpStatusCode.Forbidden, cBad);
        var code = File.ReadAllText(Path.Combine(Paths.ConfigDir, "init-code.txt")).Trim();
        var (cw, _) = await Admin.Post("/api/v1/setup", new { code, login = "root", displayName = "管理员", password = "weak" }); Assert.Equal(HttpStatusCode.BadRequest, cw);
        var (cs, _) = await Admin.Post("/api/v1/setup", new { code, login = "root", displayName = "管理员", password = AdminPw }); Assert.Equal(HttpStatusCode.OK, cs);
        await Admin.Login("root", AdminPw);

        var (cm, jm) = await Admin.Post("/api/v1/admin/models", new { model = new { name = "测试模型", protocol = "openai", baseUrl = "http://127.0.0.1:9/v1", model = "fake", isDefault = true, enabled = true, supportsTools = true }, apiKey = "sk-secret-123456" });
        Assert.Equal(HttpStatusCode.OK, cm); ModelId = jm!["id"]!.GetValue<string>();
        var (_, agents) = await Admin.Get("/api/v1/admin/agents");
        foreach (var a in agents!.AsArray())
        {
            var key = a!["presetKey"]!.GetValue<string>();
            if (key is "main")
            {
                MainAgentId = a["id"]!.GetValue<string>(); var (cp, _) = await Admin.Post($"/api/v1/admin/agents/{MainAgentId}/publish"); Assert.Equal(HttpStatusCode.OK, cp);
                // 1.0.4 起预置 main 默认开启按需工具目录；接线回归测试的脚本 FakeGateway 是直调工具的，
                // 这里显式把 main 关回全量直发——按需协议本身由种子不变量测试（AgentPresetTests）覆盖。
                var (_, mainDef) = await Admin.Get($"/api/v1/admin/agents/{MainAgentId}");
                mainDef!["onDemandTools"] = false;
                var (cd, _) = await Admin.Put($"/api/v1/admin/agents/{MainAgentId}", mainDef);
                Assert.Equal(HttpStatusCode.OK, cd);
            }
            if (key is "research") ResearchAgentId = a["id"]!.GetValue<string>();
        }
        var (cu, ju) = await Admin.Post("/api/v1/admin/users", new { login = "bob", displayName = "Bob", password = BobPw }); Assert.Equal(HttpStatusCode.OK, cu); BobId = ju!["user"]!["id"]!.GetValue<string>();
        var (ce, je) = await Admin.Post("/api/v1/admin/users", new { login = "eve", displayName = "Eve", password = BobPw }); Assert.Equal(HttpStatusCode.OK, ce); EveId = je!["user"]!["id"]!.GetValue<string>();
        await Bob.Login("bob", BobPw); await Eve.Login("eve", BobPw);
    }

    public async Task DisposeAsync() { await App.StopAsync(); await App.DisposeAsync(); Root.Dispose(); }

    static string FindResources()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !Directory.Exists(Path.Combine(d.FullName, "resources", "agents"))) d = d.Parent;
        return Path.Combine(d!.FullName, "resources");
    }
    static void CopyDir(string src, string dst) { Directory.CreateDirectory(dst); foreach (var f in Directory.GetFiles(src)) File.Copy(f, Path.Combine(dst, Path.GetFileName(f))); foreach (var d in Directory.GetDirectories(src)) CopyDir(d, Path.Combine(dst, Path.GetFileName(d))); }

    public async Task<string> NewConv(Client c, string? projectId = null)
    {
        var (code, j) = await c.Post("/api/v1/conversations", new { agentId = MainAgentId, projectId });
        Assert.Equal(HttpStatusCode.OK, code); return j!["id"]!.GetValue<string>();
    }

    public async Task<string> StartRun(Client c, string conv, string text, string? key = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/conversations/{conv}/runs") { Content = new StringContent(new JsonObject { ["text"] = text }.Js(), Encoding.UTF8, "application/json") };
        req.Headers.Add("X-CSRF-Token", c.Csrf); if (key != null) req.Headers.Add("Idempotency-Key", key);
        using var resp = await c.Http.SendAsync(req); var body = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.StatusCode == HttpStatusCode.Accepted, body); return JsonNode.Parse(body)!["runId"]!.GetValue<string>();
    }
}

public class HostTests : IClassFixture<HostFixture>
{
    readonly HostFixture F;
    public HostTests(HostFixture f) { F = f; }

    [Fact]
    public async Task Auth_Csrf_Lockout_AndPasswordChange()
    {
        var c = new Client(F.Port);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.Get("/api/v1/me")).code);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.Post("/api/v1/auth/login", new { login = "bob", password = "nope" })).code);
        await c.Login("bob", HostFixture.BobPw);
        var (logoutCode, _) = await c.Send(HttpMethod.Post, "/api/v1/auth/logout");
        Assert.Equal(HttpStatusCode.OK, logoutCode);
        var c2 = new Client(F.Port); await c2.Login("bob", HostFixture.BobPw); c2.Csrf = "bad";
        Assert.Equal(HttpStatusCode.Forbidden, (await c2.Post("/api/v1/conversations", new { })).code);
        var locker = new Client(F.Port);
        for (var i = 0; i < 5; i++) await locker.Post("/api/v1/auth/login", new { login = "eve", password = "bad" + i });
        Assert.Equal(HttpStatusCode.TooManyRequests, (await locker.Post("/api/v1/auth/login", new { login = "eve", password = HostFixture.BobPw })).code);
        var pc = new Client(F.Port); await pc.Login("root", HostFixture.AdminPw);
        Assert.Equal(HttpStatusCode.BadRequest, (await pc.Put("/api/v1/me/password", new { old = HostFixture.AdminPw, @new = "short" })).code);
        Assert.Equal(HttpStatusCode.Forbidden, (await pc.Put("/api/v1/me/password", new { old = "wrong", @new = "Another#Pass1234" })).code);
        var (okc, j) = await pc.Put("/api/v1/me/password", new { old = HostFixture.AdminPw, @new = "Another#Pass1234" }); Assert.Equal(HttpStatusCode.OK, okc);
        pc.Csrf = j!["csrf"]!.GetValue<string>();
        Assert.Equal(HttpStatusCode.Unauthorized, (await F.Admin.Get("/api/v1/me")).code);
        await pc.Put("/api/v1/me/password", new { old = "Another#Pass1234", @new = HostFixture.AdminPw });
        await F.Admin.Login("root", HostFixture.AdminPw);
    }

    [Fact]
    public async Task SharedProjects_FeatureDisabled_ByDefault()
    {
        // 共享项目（团队协作）功能**默认关闭**：即使已登录、即使管理员，访问也应被拒并给出明确原因，
        // 而不是悄悄返回一个空列表（产品方案 §6：先在关闭状态验证兼容，再按团队灰度开启）。
        var (code, j) = await F.Bob.Get("/api/v1/shared-projects");
        Assert.Equal(HttpStatusCode.Forbidden, code);
        Assert.Equal("feature_disabled", j!["code"]!.GetValue<string>());

        var (code2, j2) = await F.Admin.Get("/api/v1/admin/teams");
        Assert.Equal(HttpStatusCode.Forbidden, code2);
        Assert.Equal("feature_disabled", j2!["code"]!.GetValue<string>());
    }

    [Fact] // I-04
    public async Task Permissions_UserCannotAccessAdmin_OrSeeDraftAgents()
    {
        Assert.Equal(HttpStatusCode.Forbidden, (await F.Bob.Get("/api/v1/admin/models")).code);
        Assert.Equal(HttpStatusCode.Forbidden, (await F.Bob.Post("/api/v1/admin/agents", new { name = "x" })).code);
        Assert.Equal(HttpStatusCode.Forbidden, (await F.Bob.Get("/api/v1/admin/users")).code);
        var (_, agents) = await F.Bob.Get("/api/v1/agents");
        var names = agents!.AsArray().Select(a => a!["name"]!.GetValue<string>()).ToList();
        Assert.Contains("总管", names);
        // 预置 Agent 出厂即发布：9 个预置都应可见（否则用户在下拉框里只能看到总管）
        foreach (var n in new[] { "研究员", "尽调", "投委会助手", "投后", "单页摘要师", "长文本分析师", "公文助手", "投决汇报" }) Assert.Contains(n, names);
        // 草稿仍不可见
        var (dc, dj) = await F.Admin.Post("/api/v1/admin/agents", new { name = "草稿Agent", soul = "你是草稿", status = "draft", enabledToolIds = new[] { "read_file" } });
        Assert.Equal(HttpStatusCode.OK, dc);
        var (_, agents2) = await F.Bob.Get("/api/v1/agents");
        Assert.DoesNotContain("草稿Agent", agents2!.AsArray().Select(a => a!["name"]!.GetValue<string>()));
        await F.Admin.Delete($"/api/v1/admin/agents/{dj!["id"]!.GetValue<string>()}");
        var (_, models) = await F.Admin.Get("/api/v1/admin/models");
        Assert.Equal("sk-****3456", models!.AsArray().First(m => m!["name"]!.GetValue<string>() == "测试模型")!["apiKeyMask"]!.GetValue<string>()); Assert.DoesNotContain("secret", models.Js());
    }

    [Fact] // F-03 + 幂等
    public async Task Chat_Run_Streams_Persists_AndIsIdempotent()
    {
        F.Gw.Script = (r, n) => FakeGateway.Text("你好，Bob");
        var conv = await F.NewConv(F.Bob);
        var run = await F.StartRun(F.Bob, conv, "你好", "key-1");
        var ev = await F.Bob.Events(run);
        Assert.Contains(ev, e => e.type == "run.accepted"); Assert.Contains(ev, e => e.type == "message.delta"); Assert.Contains(ev, e => e.type == "usage");
        Assert.Equal("succeeded", ev.Last(e => e.type == "run.finished").data["status"]!.GetValue<string>());
        var (_, msgs) = await F.Bob.Get($"/api/v1/conversations/{conv}/messages");
        Assert.Equal(new[] { "user", "assistant" }, msgs!.AsArray().Select(m => m!["role"]!.GetValue<string>()).ToArray());
        var (_, c) = await F.Bob.Get($"/api/v1/conversations/{conv}"); Assert.Equal("你好", c!["title"]!.GetValue<string>());
        Assert.Equal(run, await F.StartRun(F.Bob, conv, "你好", "key-1"));
        using var conflict = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/conversations/{conv}/runs") { Content = new StringContent("{\"text\":\"不同\"}", Encoding.UTF8, "application/json") };
        conflict.Headers.Add("X-CSRF-Token", F.Bob.Csrf); conflict.Headers.Add("Idempotency-Key", "key-1");
        Assert.Equal(HttpStatusCode.Conflict, (await F.Bob.Http.SendAsync(conflict)).StatusCode);
        var replay = await F.Bob.Events(run);
        Assert.Contains(replay, e => e.type == "run.finished");
        var later = await F.Bob.Events(run, after: 1);
        Assert.DoesNotContain(later, e => e.type == "run.accepted");
        var (_, usage) = await F.Bob.Get("/api/v1/usage/me"); Assert.True(usage!["runs"]!.GetValue<int>() >= 1);
    }

    [Fact] // I-01 / I-02 / AT-03
    public async Task Isolation_OtherUsersCannotSeeConversationsRunsProjectsOrFiles()
    {
        F.Gw.Script = (r, n) => FakeGateway.Text("私密内容");
        var conv = await F.NewConv(F.Bob); var run = await F.StartRun(F.Bob, conv, "私密问题"); await F.Bob.Events(run);
        var (_, proj) = await F.Bob.Post("/api/v1/projects", new { name = "Bob 的项目" }); var pid = proj!["project"]!["id"]!.GetValue<string>();
        foreach (var other in new[] { F.Eve, F.Admin })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await other.Get($"/api/v1/conversations/{conv}")).code);
            Assert.Equal(HttpStatusCode.NotFound, (await other.Get($"/api/v1/conversations/{conv}/messages")).code);
            Assert.Equal(HttpStatusCode.NotFound, (await other.Get($"/api/v1/runs/{run}")).code);
            Assert.Equal(HttpStatusCode.NotFound, (await other.Post($"/api/v1/runs/{run}/cancel")).code);
            Assert.Equal(HttpStatusCode.NotFound, (await other.Get($"/api/v1/projects/{pid}")).code);
            Assert.Equal(HttpStatusCode.NotFound, (await other.Get($"/api/v1/projects/{pid}/tasks")).code);
            Assert.Equal(HttpStatusCode.NotFound, (await other.Delete($"/api/v1/conversations/{conv}")).code);
            Assert.Equal(HttpStatusCode.NotFound, (await other.Get($"/api/v1/runs/{run}/events")).code);
            var (_, list) = await other.Get("/api/v1/projects"); Assert.DoesNotContain("Bob 的项目", list!.Js());
            var (_, convs) = await other.Get("/api/v1/conversations"); Assert.DoesNotContain(conv, convs!.Js());
        }
        File.WriteAllText(Path.Combine(F.App.Services.GetRequiredService<UserStores>().UserRoot(F.BobId), "files", "secret.txt"), "bob-secret");
        Assert.Equal(HttpStatusCode.OK, (await F.Bob.Get("/api/v1/files/download?path=secret.txt")).code);
        Assert.Equal(HttpStatusCode.NotFound, (await F.Eve.Get("/api/v1/files/download?path=secret.txt")).code);
        Assert.Equal(HttpStatusCode.BadRequest, (await F.Eve.Get("/api/v1/files/download?path=..%2Fsecret.txt")).code);
        var (_, adminRuns) = await F.Admin.Get("/api/v1/admin/runs"); Assert.DoesNotContain("私密", adminRuns!.Js());
    }

    [Fact] // F-05 via API
    public async Task ProjectApi_StageGates_Conflicts_Materials_Search()
    {
        var (_, j) = await F.Bob.Post("/api/v1/projects", new { name = "星辰科技", companyName = "星辰科技有限公司", raiseAmount = 5000, amountUnit = "万元" });
        var pid = j!["project"]!["id"]!.GetValue<string>(); var ver = j["project"]!["version"]!.GetValue<int>();
        var (cs, _) = await F.Bob.Post($"/api/v1/projects/{pid}/stage", new { to = "screening" }); Assert.Equal(HttpStatusCode.OK, cs);
        var (rc, rj) = await F.Bob.Post($"/api/v1/projects/{pid}/stage", new { to = "internalPitch" });
        Assert.Equal((HttpStatusCode)422, rc); Assert.Contains("初筛", rj!["details"]!["reasons"]!.Js());
        var (_, chk) = await F.Bob.Get($"/api/v1/projects/{pid}/stage/check?to=internalPitch"); Assert.False(chk!["allowed"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.OK, (await F.Bob.Post($"/api/v1/projects/{pid}/screening-notes", new { outcome = "推进", reason = "赛道契合" })).code);
        Assert.Equal(HttpStatusCode.BadRequest, (await F.Bob.Post($"/api/v1/projects/{pid}/screening-notes", new { outcome = "随便" })).code);
        Assert.Equal(HttpStatusCode.OK, (await F.Bob.Post($"/api/v1/projects/{pid}/stage", new { to = "internalPitch" })).code);
        var (_, cur) = await F.Bob.Get($"/api/v1/projects/{pid}"); var v2 = cur!["project"]!["version"]!.GetValue<int>();
        Assert.Equal(HttpStatusCode.OK, (await F.Bob.Patch($"/api/v1/projects/{pid}", new { oneLinerOpinion = "高成长", expectedVersion = v2 })).code);
        Assert.Equal(HttpStatusCode.Conflict, (await F.Bob.Patch($"/api/v1/projects/{pid}", new { nextStep = "x", expectedVersion = v2 })).code);
        var (_, patched) = await F.Bob.Patch($"/api/v1/projects/{pid}", new { stage = "invested", template = "general", name = "星辰科技2" });
        Assert.Equal("internalPitch", patched!["project"]!["stage"]!.GetValue<string>()); Assert.Equal("venture-standard", patched["project"]!["template"]!.GetValue<string>());
        var (mc, mj) = await F.Bob.Upload($"/api/v1/projects/{pid}/materials", "财务.txt", "2025年营业收入一亿元，新能源材料", new() { ["category"] = "财务" });
        Assert.Equal(HttpStatusCode.Created, mc); var mid = mj!["material"]!["id"]!.GetValue<string>();
        var (dc, dj) = await F.Bob.Upload($"/api/v1/projects/{pid}/materials", "copy.txt", "2025年营业收入一亿元，新能源材料", new() { ["category"] = "财务" });
        Assert.Equal(HttpStatusCode.OK, dc); Assert.True(dj!["duplicate"]!.GetValue<bool>());
        JsonNode? hits = null;
        for (var i = 0; i < 40; i++) { (_, hits) = await F.Bob.Get($"/api/v1/search?q={Uri.EscapeDataString("营业收入")}&projectId={pid}"); if (hits!.AsArray().Count > 0) break; await Task.Delay(100); }
        Assert.Contains(mid, hits!.Js());
        Assert.Equal(HttpStatusCode.OK, (await F.Bob.Get($"/api/v1/projects/{pid}/materials/{mid}/download")).code);
        Assert.Equal(HttpStatusCode.NotFound, (await F.Eve.Get($"/api/v1/projects/{pid}/materials/{mid}/download")).code);
        var (_, snap) = await F.Bob.Get($"/api/v1/projects/{pid}/snapshot?focus=营业收入"); Assert.Contains("[s1]", snap!.ToString());
        var (tc, tj) = await F.Bob.Post($"/api/v1/projects/{pid}/tasks/generate", new { areas = new[] { "财务" } }); Assert.Equal(HttpStatusCode.OK, tc); Assert.Equal(3, tj!.AsArray().Count);
        var (rep, repJ) = await F.Bob.Post($"/api/v1/projects/{pid}/reports"); Assert.Equal(HttpStatusCode.OK, rep);
        Assert.Equal(HttpStatusCode.OK, (await F.Bob.Get($"/api/v1/projects/{pid}/reports/{repJ!["id"]!.GetValue<string>()}/export?format=docx")).code);
        var (_, act) = await F.Bob.Get($"/api/v1/projects/{pid}/activity"); Assert.True(act!.AsArray().Count >= 5);
        Assert.Equal(HttpStatusCode.OK, (await F.Bob.Delete($"/api/v1/projects/{pid}")).code);
    }

    [Fact] // F-07 + F-08
    public async Task AgentProjectTools_Receipts_AndStageConfirmationFlow()
    {
        var (_, pj) = await F.Bob.Post("/api/v1/projects", new { name = "对话项目" }); var pid = pj!["project"]!["id"]!.GetValue<string>();
        var conv = await F.NewConv(F.Bob, pid);
        F.Gw.Script = (r, n) => r.Messages.Any(m => m.Role == Role.Tool)
            ? FakeGateway.Text("已更新")
            : FakeGateway.Call("update_project", "{\"fields\":{\"nextStep\":\"约谈创始人\"}}");
        var run = await F.StartRun(F.Bob, conv, "把下一步改成约谈创始人");
        var ev = await F.Bob.Events(run);
        Assert.Contains(ev, e => e.type == "receipt" && e.data["summary"]!.GetValue<string>().Contains("nextStep"));
        var (_, p) = await F.Bob.Get($"/api/v1/projects/{pid}"); Assert.Equal("约谈创始人", p!["project"]!["nextStep"]!.GetValue<string>());
        var (_, act) = await F.Bob.Get($"/api/v1/projects/{pid}/activity"); Assert.Contains("run:", act!.Js());
        Assert.Contains("当前关联项目快照", F.Gw.Requests.Last(r => r.Messages.Any(m => m.Role == Role.User && m.Content.Contains("当前关联项目快照"))).Messages.Last(m => m.Role == Role.User).Content);

        F.Gw.Script = (r, n) => r.Messages.Any(m => m.Role == Role.Tool) ? FakeGateway.Text("处理完毕") : FakeGateway.Call("request_stage_change", "{\"to\":\"screening\"}");
        var run2 = await F.StartRun(F.Bob, conv, "推进到初筛");
        var ev2 = await F.Bob.Events(run2, async (t, d) => { if (t == "confirm.required") await F.Bob.Post($"/api/v1/runs/{run2}/confirmations/{d["callId"]}", new { approve = true, hash = d["hash"]!.GetValue<string>() }); });
        Assert.Contains(ev2, e => e.type == "confirm.required"); Assert.Contains(ev2, e => e.type == "confirm.resolved" && e.data["approved"]!.GetValue<bool>());
        var (_, p2) = await F.Bob.Get($"/api/v1/projects/{pid}"); Assert.Equal("screening", p2!["project"]!["stage"]!.GetValue<string>());

        F.Gw.Script = (r, n) => r.Messages.Any(m => m.Role == Role.Tool) ? FakeGateway.Text("被拒绝了") : FakeGateway.Call("request_stage_change", "{\"to\":\"internalPitch\"}");
        var run4 = await F.StartRun(F.Bob, conv, "再试一次推进到立项");
        var ev4 = await F.Bob.Events(run4, async (t, d) => { if (t == "confirm.required") await F.Bob.Post($"/api/v1/runs/{run4}/confirmations/{d["callId"]}", new { approve = false }); });
        Assert.Contains(ev4, e => e.type == "tool.finished" && e.data["errorCode"]?.GetValue<string>() == "user_denied");
        var (_, p3) = await F.Bob.Get($"/api/v1/projects/{pid}"); Assert.Equal("screening", p3!["project"]!["stage"]!.GetValue<string>());
    }

    [Fact] // 他人不能确认
    public async Task Confirmation_CannotBeResolvedByAnotherUser()
    {
        var (_, pj) = await F.Bob.Post("/api/v1/projects", new { name = "确认项目" }); var pid = pj!["project"]!["id"]!.GetValue<string>(); var conv = await F.NewConv(F.Bob, pid);
        F.Gw.Script = (r, n) => r.Messages.Any(m => m.Role == Role.Tool) ? FakeGateway.Text("好") : FakeGateway.Call("request_stage_change", "{\"to\":\"screening\"}");
        var run = await F.StartRun(F.Bob, conv, "推进");
        var ev = await F.Bob.Events(run, async (t, d) =>
        {
            if (t != "confirm.required") return;
            Assert.Equal(HttpStatusCode.NotFound, (await F.Eve.Post($"/api/v1/runs/{run}/confirmations/{d["callId"]}", new { approve = true })).code);
            Assert.Equal(HttpStatusCode.Conflict, (await F.Bob.Post($"/api/v1/runs/{run}/confirmations/{d["callId"]}", new { approve = true, hash = "tampered" })).code);
            Assert.Equal(HttpStatusCode.OK, (await F.Bob.Post($"/api/v1/runs/{run}/confirmations/{d["callId"]}", new { approve = false })).code);
        });
        Assert.Contains(ev, e => e.type == "run.finished");
    }

    [Fact] // 停止 + 接续
    public async Task Failed_Run_CanBeResumed_WithEarlierToolResultsPreserved()
    {
        var conv = await F.NewConv(F.Bob);
        F.Gw.Script = (r, n) => r.Messages.Any(m => m.Content.Contains("接续执行")) ? FakeGateway.Text("接续完成")
            : r.Messages.Any(m => m.Role == Role.Tool) ? throw new ModelException(ErrorClass.Auth, "鉴权失败", false) : FakeGateway.Call("list_files");
        var run = await F.StartRun(F.Bob, conv, "列出文件");
        var ev = await F.Bob.Events(run); Assert.Equal("failed", ev.Last(e => e.type == "run.finished").data["status"]!.GetValue<string>());
        var (rc, rj) = await F.Bob.Post($"/api/v1/runs/{run}/resume"); Assert.Equal(HttpStatusCode.Accepted, rc);
        var run2 = rj!["runId"]!.GetValue<string>(); var ev2 = await F.Bob.Events(run2);
        Assert.Equal("succeeded", ev2.Last(e => e.type == "run.finished").data["status"]!.GetValue<string>());
        Assert.Contains(F.Gw.Requests.Last().Messages, m => m.Role == Role.Tool && m.ToolName == "list_files");
        Assert.Equal(HttpStatusCode.Conflict, (await F.Bob.Post($"/api/v1/runs/{run2}/resume")).code);
    }

    [Fact] // USR-04 / I-06
    public async Task DisablingUser_RevokesSessions_AndCancelsRuns()
    {
        var (_, u) = await F.Admin.Post("/api/v1/admin/users", new { login = "temp1", displayName = "T", password = HostFixture.BobPw }); var tid = u!["user"]!["id"]!.GetValue<string>();
        var t = new Client(F.Port); await t.Login("temp1", HostFixture.BobPw);
        var (_, pj) = await t.Post("/api/v1/projects", new { name = "p" }); var pid = pj!["project"]!["id"]!.GetValue<string>();
        var conv = await F.NewConv(t, pid);
        F.Gw.Script = (r, n) => FakeGateway.Call("request_stage_change", "{\"to\":\"screening\"}");
        var run = await F.StartRun(t, conv, "推进");
        var reader = Task.Run(() => t.Events(run, async (type, d) => { if (type == "confirm.required") { var (c, j) = await F.Admin.Post($"/api/v1/admin/users/{tid}/disable"); Assert.Equal(HttpStatusCode.OK, c); } }));
        var ev = await reader;
        Assert.Equal("cancelled", ev.Last(e => e.type == "run.finished").data["status"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.Unauthorized, (await t.Get("/api/v1/me")).code);
        Assert.Equal(HttpStatusCode.Unauthorized, (await t.Post("/api/v1/auth/login", new { login = "temp1", password = HostFixture.BobPw })).code);
    }

    [Fact]
    public async Task Admin_AgentLifecycle_ModelInUse_Settings_AndAudit()
    {
        var (_, models) = await F.Admin.Get("/api/v1/admin/models");
        Assert.Equal(HttpStatusCode.BadRequest, (await F.Admin.Post("/api/v1/admin/models", new { model = new { name = "坏", protocol = "anthropic", baseUrl = "http://x", model = "y" } })).code);
        var (gc, gj) = await F.Admin.Post("/api/v1/admin/models", new { model = new { name = "Go 协议", protocol = "opencodego", baseUrl = "http://127.0.0.1:9/inference/go/openai/v1", model = "deepseek-v4.1-flash", enabled = true } });
        Assert.Equal(HttpStatusCode.OK, gc); Assert.Equal("opencodego", gj!["protocol"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.OK, (await F.Admin.Delete($"/api/v1/admin/models/{gj["id"]!.GetValue<string>()}")).code);
        var (_, m2) = await F.Admin.Post("/api/v1/admin/models", new { model = new { name = "二号", protocol = "openai", baseUrl = "http://127.0.0.1:9/v1", model = "m2", enabled = true }, apiKey = "k" }); var m2id = m2!["id"]!.GetValue<string>();
        var (ac, aj) = await F.Admin.Post("/api/v1/admin/agents", new { name = "自建 Agent", soul = "你是测试", status = "published", enabledToolIds = new[] { "read_file" }, modelIds = new[] { m2id }, defaultModelId = m2id });
        Assert.Equal(HttpStatusCode.OK, ac); var aid = aj!["id"]!.GetValue<string>();
        var (dc, dj) = await F.Admin.Delete($"/api/v1/admin/models/{m2id}"); Assert.Equal(HttpStatusCode.Conflict, dc); Assert.Contains("自建 Agent", dj!.Js());
        var (_, visible) = await F.Bob.Get("/api/v1/agents"); Assert.Contains("自建 Agent", visible!.Js());
        var (_, upd) = await F.Admin.Put($"/api/v1/admin/agents/{aid}", new { name = "自建 Agent", soul = "你是测试 v2", status = "published", enabledToolIds = new[] { "read_file" }, modelIds = new[] { m2id }, defaultModelId = m2id });
        Assert.Equal(2, upd!["version"]!.GetValue<int>());
        Assert.Equal(HttpStatusCode.OK, (await F.Admin.Post($"/api/v1/admin/agents/{aid}/disable")).code);
        var (_, hidden) = await F.Bob.Get("/api/v1/agents"); Assert.DoesNotContain("自建 Agent", hidden!.Js());
        var (_, cj) = await F.Bob.Post("/api/v1/conversations", new { agentId = aid }); Assert.Contains("不存在或不可用", cj!.Js());
        Assert.Equal(HttpStatusCode.OK, (await F.Admin.Delete($"/api/v1/admin/agents/{aid}")).code);
        Assert.Equal(HttpStatusCode.OK, (await F.Admin.Delete($"/api/v1/admin/models/{m2id}")).code);
        var (_, mainReset) = await F.Admin.Post($"/api/v1/admin/agents/{F.MainAgentId}/reset-to-preset"); Assert.Equal("总管", mainReset!["name"]!.GetValue<string>());
        // reset-to-preset 会把种子默认带回来（1.0.4 起预置 main 开按需工具目录）；
        // 本类接线用例的脚本 FakeGateway 是直调工具的，重新关回全量直发（与 HostFixture.InitializeAsync 同策略）。
        mainReset!["onDemandTools"] = false;
        Assert.Equal(HttpStatusCode.OK, (await F.Admin.Put($"/api/v1/admin/agents/{F.MainAgentId}", mainReset)).code);
        var (_, st) = await F.Admin.Get("/api/v1/admin/settings"); var settings = st!["settings"]!.DeepClone(); settings["maxIterations"] = 8;
        var (sc, sj) = await F.Admin.Put("/api/v1/admin/settings", new JsonObject { ["settings"] = settings, ["search"] = new JsonObject { ["provider"] = "tavily", ["apiKeys"] = new JsonArray("tvly-secret-key-1") } });
        Assert.Equal(HttpStatusCode.OK, sc); Assert.Equal(8, sj!["settings"]!["maxIterations"]!.GetValue<int>()); Assert.DoesNotContain("tvly-secret", sj.Js()); Assert.Equal(1, sj["search"]!["keyCount"]!.GetValue<int>());
        var (_, sys) = await F.Admin.Get("/api/v1/admin/system"); Assert.True(sys!["users"]!.GetValue<int>() >= 3);
        var (_, audit) = await F.Admin.Get("/api/v1/admin/audit"); Assert.Contains("agent.publish", audit!.Js());
        Assert.Equal(HttpStatusCode.BadRequest, (await F.Admin.Post("/api/v1/admin/agents", new { name = "外部", kind = "external" })).code);
        Assert.Equal(HttpStatusCode.Conflict, (await F.Admin.Post($"/api/v1/admin/users/{(await F.Admin.Get("/api/v1/me")).json!["id"]}/disable")).code);
    }

    [Fact]
    public async Task GlobalQueue_FIFOCancelQueuedRun_AndHotUpdateLimit()
    {
        var (_, settingsJson) = await F.Admin.Get("/api/v1/admin/settings");
        var original = settingsJson!["settings"]!.DeepClone();
        var constrained = (JsonObject)settingsJson["settings"]!.DeepClone();
        constrained["globalRuns"] = 1; constrained["perUserRuns"] = 1;
        using var bobStarted = new ManualResetEventSlim();
        using var releaseBob = new ManualResetEventSlim();
        Task<List<(string type, JsonNode data)>>? bobEventsTask = null; Task<List<(string type, JsonNode data)>>? eveEventsTask = null; Task<List<(string type, JsonNode data)>>? eve2EventsTask = null;
        try
        {
            Assert.Equal(HttpStatusCode.OK, (await F.Admin.Put("/api/v1/admin/settings", new { settings = constrained })).code);

            var bobConv = await F.NewConv(F.Bob); var eveConv = await F.NewConv(F.Eve);
            static string TextOf(ModelRequest r) => r.Messages.Last(m => m.Role == Role.User).Content;
            F.Gw.Script = (r, n) =>
            {
                if (TextOf(r).Contains("Bob任务")) { bobStarted.Set(); releaseBob.Wait(); return FakeGateway.Text("Bob完成"); }
                return FakeGateway.Text(TextOf(r).Contains("Eve第二任务") ? "Eve第二完成" : "Eve完成");
            };
            var bobRun = await F.StartRun(F.Bob, bobConv, "Bob任务");
            bobEventsTask = Task.Run(async () => await F.Bob.Events(bobRun));
            Assert.True(bobStarted.Wait(TimeSpan.FromSeconds(5)), "Bob 任务没有进入运行状态");

            var eveRun = await F.StartRun(F.Eve, eveConv, "Eve第一任务");
            var eveQueued = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var eveRunning = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
            Func<string, JsonNode, Task> onEveState = (type, d) =>
            {
                if (type == "run.state" && d["state"]?.GetValue<string>() == "queued") eveQueued.TrySetResult(d);
                if (type == "run.state" && d["state"]?.GetValue<string>() == "running") eveRunning.TrySetResult(d);
                return Task.CompletedTask;
            };
            eveEventsTask = Task.Run(async () => await F.Eve.Events(eveRun, onEveState));
            var queued = await eveQueued.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, queued!["queuePosition"]!.GetValue<int>());
            Assert.Equal(1, queued["queuedRuns"]!.GetValue<int>());

            var (_, systemWhileQueued) = await F.Admin.Get("/api/v1/admin/system");
            Assert.Equal(1, systemWhileQueued!["runningRuns"]!.GetValue<int>());
            Assert.Equal(1, systemWhileQueued["queuedRuns"]!.GetValue<int>());
            Assert.Equal(1, systemWhileQueued["globalRunLimit"]!.GetValue<int>());

            Assert.Equal(HttpStatusCode.Accepted, (await F.Admin.Post($"/api/v1/admin/runs/{eveRun}/cancel")).code);
            var eveEvents = await eveEventsTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("cancelled", eveEvents.Last(e => e.type == "run.finished").data["status"]!.GetValue<string>());

            constrained["globalRuns"] = 2;
            Assert.Equal(HttpStatusCode.OK, (await F.Admin.Put("/api/v1/admin/settings", new { settings = constrained })).code);
            var eve2Run = await F.StartRun(F.Eve, eveConv, "Eve第二任务");
            var eve2Running = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
            Func<string, JsonNode, Task> onEve2State = (type, d) =>
            {
                if (type == "run.state" && d["state"]?.GetValue<string>() == "running") eve2Running.TrySetResult(d);
                return Task.CompletedTask;
            };
            eve2EventsTask = Task.Run(async () => await F.Eve.Events(eve2Run, onEve2State));
            await eve2Running.Task.WaitAsync(TimeSpan.FromSeconds(5));

            releaseBob.Set();
            var bobEvents = await bobEventsTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("succeeded", bobEvents.Last(e => e.type == "run.finished").data["status"]!.GetValue<string>());
            var eve2Events = await eve2EventsTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("succeeded", eve2Events.Last(e => e.type == "run.finished").data["status"]!.GetValue<string>());
        }
        finally
        {
            releaseBob.Set();
            try { await Task.WhenAll(new[] { bobEventsTask, eveEventsTask, eve2EventsTask }.Where(t => t != null).Cast<Task>()).WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            await F.Admin.Put("/api/v1/admin/settings", new { settings = original });
        }
    }

    [Fact] // PKG: 升级控制面
    public async Task ControlApi_RequiresLocalToken_Drains_AndRejectsNewRuns()
    {
        var anon = new Client(F.Port);
        Assert.Equal(HttpStatusCode.Forbidden, (await anon.Get("/api/v1/control/status")).code);
        var token = File.ReadAllText(Path.Combine(F.Paths.ConfigDir, "control.token")).Trim();
        async Task<(HttpStatusCode, JsonNode?)> Ctl(HttpMethod m, string url) { using var r = new HttpRequestMessage(m, url); r.Headers.Add("X-YG-Control", token); using var resp = await anon.Http.SendAsync(r); var t = await resp.Content.ReadAsStringAsync(); return (resp.StatusCode, JsonNode.Parse(t)); }
        async Task<(HttpStatusCode, JsonNode?)> CtlPut(string url, object body) { using var r = new HttpRequestMessage(HttpMethod.Put, url) { Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") }; r.Headers.Add("X-YG-Control", token); using var resp = await anon.Http.SendAsync(r); var t = await resp.Content.ReadAsStringAsync(); return (resp.StatusCode, JsonNode.Parse(t)); }
        Assert.Equal(HttpStatusCode.OK, (await Ctl(HttpMethod.Get, "/api/v1/control/status")).Item1);
        var (qc, qj) = await Ctl(HttpMethod.Get, "/api/v1/control/queue"); Assert.Equal(HttpStatusCode.OK, qc);
        Assert.True(qj!["globalLimit"]!.GetValue<int>() >= 1); Assert.True(qj["perUserLimit"]!.GetValue<int>() >= 1);
        var (uc, uj) = await CtlPut("/api/v1/control/queue", new { globalRuns = 8, perUserRuns = 2 }); Assert.Equal(HttpStatusCode.OK, uc);
        Assert.Equal(8, uj!["globalLimit"]!.GetValue<int>()); Assert.Equal(2, uj["perUserLimit"]!.GetValue<int>());
        var (bc, bj) = await Ctl(HttpMethod.Post, "/api/v1/control/backup"); Assert.Equal(HttpStatusCode.OK, bc);
        var dir = bj!["dir"]!.GetValue<string>(); Assert.True(File.Exists(Path.Combine(dir, "system.db"))); Assert.True(File.Exists(Path.Combine(dir, "users", F.BobId.Replace("-", ""), "user.db")));
        Assert.Equal(HttpStatusCode.OK, (await Ctl(HttpMethod.Post, "/api/v1/control/drain?seconds=1")).Item1);
        var conv = await F.NewConv(F.Bob);
        using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/conversations/{conv}/runs") { Content = new StringContent("{\"text\":\"x\"}", Encoding.UTF8, "application/json") }; req.Headers.Add("X-CSRF-Token", F.Bob.Csrf);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await F.Bob.Http.SendAsync(req)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Ctl(HttpMethod.Post, "/api/v1/control/resume-accepting")).Item1);
        F.Gw.Script = (r, n) => FakeGateway.Text("恢复");
        await F.Bob.Events(await F.StartRun(F.Bob, conv, "恢复后"));
    }

    [Fact]
    public async Task Healthz_Version_AndStaticFallback()
    {
        var c = new Client(F.Port);
        Assert.Equal(HttpStatusCode.OK, (await c.Get("/healthz")).code);
        Assert.Equal(HttpStatusCode.OK, (await c.Get("/api/v1/version")).code);
        var (nf, _) = await c.Get("/api/v1/does-not-exist"); Assert.True(nf is HttpStatusCode.Unauthorized or HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Attachment_TextIsInjectedIntoModelRequest()
    {
        var conv = await F.NewConv(F.Bob);
        var (c, j) = await F.Bob.Upload($"/api/v1/conversations/{conv}/attachments", "资料.txt", "附件里的独特内容ZXQ"); Assert.Equal(HttpStatusCode.OK, c);
        F.Gw.Script = (r, n) => FakeGateway.Text("收到");
        using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/conversations/{conv}/runs") { Content = new StringContent(new JsonObject { ["text"] = "看附件", ["attachmentIds"] = new JsonArray(j!["id"]!.GetValue<string>()) }.Js(), Encoding.UTF8, "application/json") };
        req.Headers.Add("X-CSRF-Token", F.Bob.Csrf); using var resp = await F.Bob.Http.SendAsync(req);
        var run = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!["runId"]!.GetValue<string>(); await F.Bob.Events(run);
        var sent = YGServer.Infrastructure.OpenAiGateway.BuildBody(F.Gw.Requests.Last()); Assert.Contains("ZXQ", sent);
        var (_, other) = await F.Eve.Upload($"/api/v1/conversations/{conv}/attachments", "x.txt", "x"); Assert.Equal("not_found", other!["code"]!.GetValue<string>());
    }

    [Fact] // 验收结论必须透出到 API：跑完了 ≠ 交付被验收通过，界面要能显示差在哪
    public async Task RunDto_ExposesAcceptanceStatus()
    {
        // FakeGateway.Script 的 n 是跨用例累计的请求计数，不能用它判断「本次第几次」——用本地计数器
        var calls = 0;
        F.Gw.Script = (r, n) => (calls++ == 0)
            ? FakeGateway.Call("write_file", "{\"path\":\"说明.txt\",\"content\":\"内容\"}", "c1")
            : FakeGateway.Text("已完成，文件已交付。");
        var conv = await F.NewConv(F.Bob);
        var run = await F.StartRun(F.Bob, conv, "输出一份说明");
        await F.Bob.Events(run);

        var (_, rj) = await F.Bob.Get($"/api/v1/runs/{run}");
        var (_, msgs) = await F.Bob.Get($"/api/v1/conversations/{conv}/messages");
        var note = string.Join(" || ", msgs!.AsArray().Where(m => m!["role"]!.GetValue<string>() == "assistant").Select(m => m["content"]!.GetValue<string>()));
        Assert.DoesNotContain("校验未通过", note);
        Assert.DoesNotContain("无法自动判定", note);
        Assert.DoesNotContain("未产出", note);
        Assert.Equal("passed", rj!["run"]!["acceptanceStatus"]!.GetValue<string>());
        Assert.Equal("complete", rj["run"]!["completionLevel"]!.GetValue<string>());
        Assert.Empty(rj["run"]!["acceptanceIssues"]!.AsArray());
        Assert.Empty(rj["run"]!["acceptanceIssues"]!.AsArray());

        var (_, runs) = await F.Bob.Get($"/api/v1/conversations/{conv}/runs");
        Assert.Equal("passed", runs!.AsArray()[0]!["acceptanceStatus"]!.GetValue<string>());

        // 产物缺失时必须判未通过，并说清缺什么
        F.Gw.Script = (r, n) => FakeGateway.Text("我只说完成了，没有写文件。");
        var conv2 = await F.NewConv(F.Bob);
        var run2 = await F.StartRun(F.Bob, conv2, "输出一份报告.pdf");
        await F.Bob.Events(run2);
        var (_, rj2) = await F.Bob.Get($"/api/v1/runs/{run2}");
        Assert.Equal("failed", rj2!["run"]!["acceptanceStatus"]!.GetValue<string>());
        Assert.NotEmpty(rj2["run"]!["acceptanceIssues"]!.AsArray());
        Assert.Contains(rj2["run"]!["acceptanceIssues"]!.AsArray().Select(x => x!.GetValue<string>()), s => s.Contains("PDF"));
    }
}

static class JsonExt
{
    static readonly System.Text.Json.JsonSerializerOptions Relaxed = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    public static string Js(this JsonNode n) => n.ToJsonString(Relaxed);
}
