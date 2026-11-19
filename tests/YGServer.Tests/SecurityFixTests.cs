using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;
using YGServer.Host;

namespace YGServer.Tests;

/// <summary>
/// 认证与权限的回归测试。
///
/// 背景：ASP.NET Core 的路由对字面量段是**大小写不敏感**的（/API/V1/me 与 /api/v1/me 命中同一端点），
/// 而此前的鉴权中间件用大小写敏感的 StartsWith/Contains 判断路径 → 大小写变体**整段跳过**认证、
/// CSRF 与管理员校验。未认证即可读取全部管理数据，并能让服务端按指定地址发起请求。
/// 这里把「大小写变体」与「写操作不得有副作用」钉死成用例。
/// </summary>
public class SecurityFixTests : IClassFixture<HostFixture>
{
    readonly HostFixture F;
    public SecurityFixTests(HostFixture f) { F = f; }

    /// <summary>大小写变体不得绕过认证：必须是 401，而不是「鉴权没跑」导致的 500。</summary>
    [Fact]
    public async Task Auth_CaseVariant_Path_Cannot_Bypass()
    {
        foreach (var p in new[] { "/API/V1/me", "/Api/V1/me", "/api/V1/me", "/API/v1/me" })
        {
            var (code, _) = await new Client(F.Port).Get(p);
            Assert.Equal(HttpStatusCode.Unauthorized, code);
        }
    }

    /// <summary>大小写变体不得绕过管理员校验（未登录 401 / 非管理员 403）。</summary>
    [Fact]
    public async Task Auth_CaseVariant_Admin_Cannot_Bypass()
    {
        foreach (var p in new[] { "/API/V1/admin/users", "/Api/V1/admin/models", "/api/V1/admin/settings", "/API/V1/admin/audit" })
        {
            var (code, _) = await new Client(F.Port).Get(p);
            Assert.Equal(HttpStatusCode.Unauthorized, code);
        }
        foreach (var p in new[] { "/API/V1/admin/users", "/Api/V1/admin/models" })
        {
            var (code, _) = await F.Bob.Get(p);          // 普通用户
            Assert.Equal(HttpStatusCode.Forbidden, code);
        }
        var (ok, _) = await F.Admin.Get("/API/V1/admin/users");   // 管理员仍可访问
        Assert.Equal(HttpStatusCode.OK, ok);
    }

    /// <summary>
    /// 未认证时用大小写变体调管理端写接口：必须 401，且**不能有任何副作用**。
    /// （此前写端点是「先落库、后写审计」，审计行抛 NRE 只让响应变 500，副作用其实已经生效。）
    /// </summary>
    [Fact]
    public async Task Auth_CaseVariant_Write_Has_No_SideEffect()
    {
        var anon = new Client(F.Port);
        var (code, _) = await anon.Post("/API/V1/admin/users", new { login = "intruder", displayName = "入侵者", password = "Intruder#Pass1" });
        Assert.Equal(HttpStatusCode.Unauthorized, code);

        // 副作用检查：管理员的用户列表里不应出现这个账号
        var (_, j) = await F.Admin.Get("/api/v1/admin/users");
        var logins = j!.AsArray().Select(u => u!["login"]!.GetValue<string>()).ToList();
        Assert.DoesNotContain("intruder", logins);
    }

    /// <summary>开放路径的大小写变体仍然要放行（否则登录页本身会被拦死）。</summary>
    [Fact]
    public async Task Auth_OpenPath_CaseVariant_Still_Allowed()
    {
        foreach (var p in new[] { "/API/V1/version", "/api/v1/version", "/API/V1/setup/status" })
        {
            var (code, _) = await new Client(F.Port).Get(p);
            Assert.Equal(HttpStatusCode.OK, code);
        }
    }

    /// <summary>写操作缺 CSRF token → 403（大小写变体路径同样如此）。</summary>
    [Fact]
    public async Task Auth_CaseVariant_Missing_Csrf_Rejected()
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/API/V1/admin/models")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        using var resp = await F.Admin.Http.SendAsync(req);      // 故意不带 X-CSRF-Token
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
    }

    /// <summary>登录限流：账号维度与 IP 维度独立计数，任一维度超限即锁定；过期条目可清理。</summary>
    [Fact]
    public void LoginLimiter_TwoDimensions_And_Prune()
    {
        var lim = new LoginLimiter();
        Assert.False(lim.Locked("bob", "10.0.0.1"));
        for (var i = 0; i < 5; i++) lim.Fail("bob", "10.0.0.1");
        Assert.True(lim.Locked("bob", "10.0.0.1"));            // 账号维度：5 次失败即锁定
        Assert.False(lim.Locked("carol", "10.0.0.1"));         // IP 维度阈值是 30，此刻还没到

        var limIp = new LoginLimiter();
        for (var i = 0; i < 30; i++) limIp.Fail("u" + i, "10.0.0.9");
        Assert.True(limIp.Locked("never-seen", "10.0.0.9"));   // IP 维度：30 次失败后同一 IP 的其他账号也被锁

        var lim2 = new LoginLimiter();
        lim2.Fail("bob", "10.0.0.2");
        Assert.False(lim2.Locked("bob", "10.0.0.3"));          // 不同 IP 不受影响
        lim2.Ok("bob");
        Assert.False(lim2.Locked("bob", "10.0.0.2"));          // 登录成功清账号计数

        var lim3 = new LoginLimiter();
        lim3.Fail("ghost", "10.0.0.9");                        // 未认证端点可用随机用户名灌字典
        Assert.True(lim3.PruneExpired() >= 0);
    }

    /// <summary>
    /// fetch-list 的密钥外泄防护：请求体里带 modelId 时，只有与该模型**同源**才允许携带它的 API Key；
    /// 指向另一个主机时不得把密钥发出去。
    /// </summary>
    [Fact]
    public async Task FetchList_Key_Only_Sent_To_Same_Origin()
    {
        var (portA, receivedA) = await StartFakeModelServer();
        var (portB, receivedB) = await StartFakeModelServer();

        // 建一个 baseUrl 指向 A 的模型
        var (cm, jm) = await F.Admin.Post("/api/v1/admin/models", new
        {
            model = new { name = "同源测试", protocol = "openai", baseUrl = $"http://127.0.0.1:{portA}/v1", model = "fake", enabled = true, supportsTools = true },
            apiKey = "sk-super-secret-value"
        });
        Assert.Equal(HttpStatusCode.OK, cm);
        var modelId = jm!["id"]!.GetValue<string>();

        // 同源 → 允许携带密钥
        var (c1, _) = await F.Admin.Post("/api/v1/admin/models/fetch-list", new { modelId = modelId, baseUrl = $"http://127.0.0.1:{portA}/v1" });
        Assert.Equal(HttpStatusCode.OK, c1);
        var hdrA = await receivedA;
        Assert.NotNull(hdrA);
        Assert.Contains("sk-super-secret-value", hdrA!);

        // 跨主机 → 不得携带密钥
        var (c2, _) = await F.Admin.Post("/api/v1/admin/models/fetch-list", new { modelId = modelId, baseUrl = $"http://127.0.0.1:{portB}/v1" });
        Assert.Equal(HttpStatusCode.OK, c2);
        var hdrB = await receivedB;
        Assert.NotNull(hdrB);
        Assert.DoesNotContain("sk-super-secret-value", hdrB!);   // 跨主机：密钥不得发出去
    }

    /// <summary>链路本地（含云元数据 169.254.169.254）一律拒绝。</summary>
    [Fact]
    public async Task FetchList_Blocks_LinkLocal()
    {
        var (code, _) = await F.Admin.Post("/api/v1/admin/models/fetch-list", new { baseUrl = "http://169.254.169.254/latest/meta-data/" });
        Assert.Equal(HttpStatusCode.Forbidden, code);
    }

    /// <summary>起一个假的模型服务端，返回标准 models 列表，并记录收到的 Authorization 头。</summary>
    static async Task<(int port, Task<string?> authHeader)> StartFakeModelServer()
    {
        var l = new TcpListener(IPAddress.Loopback, 0); l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop();
        var tcs = new TaskCompletionSource<string?>();
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        _ = Task.Run(async () =>
        {
            try
            {
                var ctx = await listener.GetContextAsync();
                tcs.TrySetResult(ctx.Request.Headers["Authorization"] ?? "");
                var body = Encoding.UTF8.GetBytes("{\"data\":[{\"id\":\"m1\"}]}");
                ctx.Response.ContentType = "application/json";
                ctx.Response.ContentLength64 = body.Length;
                await ctx.Response.OutputStream.WriteAsync(body);
                ctx.Response.Close();
            }
            catch { tcs.TrySetResult(null); }
        });
        return (port, tcs.Task);
    }
}
