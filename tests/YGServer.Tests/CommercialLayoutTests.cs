using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using YGServer.Host;
using YGServer.Kernel;

namespace YGServer.Tests;

public sealed class CommercialLayoutTests
{
    [Fact]
    public void DeploymentLayout_ResolvesThreeFolderConvention_AndValidatesTargets()
    {
        using var tmp = new TempDir();
        var root = Path.Combine(tmp.Path, "YGserver");
        var source = Path.Combine(root, "source");
        var deployment = Path.Combine(root, "deployment");
        var data = Path.Combine(root, "data");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(deployment);

        // deployment 命名下默认数据目录为同级 data
        Assert.Equal(DeploymentLayout.TrimTrailingSeparator(data), DeploymentLayout.DefaultDataDirectory(deployment));

        // 兼容旧版 sibling data/config/server.json，保存后固定落入 deployment/config/server.json
        var legacyCfg = Path.Combine(data, "config", "server.json");
        Directory.CreateDirectory(Path.GetDirectoryName(legacyCfg)!);
        File.WriteAllText(legacyCfg, "{\"port\":9090}");
        Assert.Equal(legacyCfg, DeploymentLayout.ResolveConfigFile(deployment));

        var paths = new ServerPaths(deployment);
        var loaded = ServerConfig.Load(paths);
        Assert.Equal(9090, loaded.Port);
        loaded.DataDir = data;
        loaded.Save(paths);
        Assert.True(File.Exists(Path.Combine(deployment, "config", "server.json")));
        Assert.Equal(Path.Combine(deployment, "config", "server.json"), DeploymentLayout.ResolveConfigFile(deployment));

        // 路径安全边界校验
        Assert.NotNull(DeploymentLayout.ValidateDataDirectory(deployment, Path.GetPathRoot(deployment)));
        Assert.NotNull(DeploymentLayout.ValidateDataDirectory(deployment, deployment));
        Assert.NotNull(DeploymentLayout.ValidateDataDirectory(deployment, Path.Combine(deployment, "app", "sub")));
        Assert.NotNull(DeploymentLayout.ValidateDataDirectory(deployment, Path.Combine(deployment, "resources")));
        Assert.NotNull(DeploymentLayout.ValidateDataDirectory(deployment, Path.Combine(source, "testdata")));
        Assert.NotNull(DeploymentLayout.ValidateDataDirectory(deployment, Path.Combine(data, "nested"), data, copyCurrent: true));
        Assert.Null(DeploymentLayout.ValidateDataDirectory(deployment, Path.Combine(root, "data-custom"), data, copyCurrent: true));
    }

    [Fact]
    public async Task StorageApi_AndDesktopControlToken_CanManageAdminAndMigrateDataDir()
    {
        PasswordHasher.Iterations = 1000;
        using var tmp = new TempDir();
        var deployDir = Path.Combine(tmp.Path, "deployment");
        var initialDataDir = Path.Combine(tmp.Path, "data");
        var migratedDataDir = Path.Combine(tmp.Path, "data_migrated");
        Directory.CreateDirectory(deployDir);
        Directory.CreateDirectory(initialDataDir);

        var paths = new ServerPaths(deployDir);
        Assert.Equal(DeploymentLayout.TrimTrailingSeparator(initialDataDir), paths.Data);
        CopyDir(FindResources(), paths.Resources);

        var port = FreePort();
        await using (var app = HostApp.Build(Array.Empty<string>(), paths, new FakeGateway(), port, service: false))
        {
            await app.StartAsync();
            var webAdmin = new Client(port);
            var initCode = File.ReadAllText(Path.Combine(paths.ConfigDir, "init-code.txt")).Trim();
            Assert.Equal(HttpStatusCode.OK, (await webAdmin.Post("/api/v1/setup", new { code = initCode, login = "admin", password = "Admin#Pass123" })).code);
            await webAdmin.Login("admin", "Admin#Pass123");

            // 1. 验证桌面端 X-YG-Control 本机管理桥（免 Cookie/CSRF 可直接管理 Agent/规范/模型，错误令牌被拒）
            var controlToken = File.ReadAllText(Path.Combine(paths.ConfigDir, "control.token")).Trim();
            using var desktopHttp = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            using (var badReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/admin/agents"))
            {
                badReq.Headers.Add("X-YG-Control", "invalid-token");
                using var badResp = await desktopHttp.SendAsync(badReq);
                Assert.Equal(HttpStatusCode.Unauthorized, badResp.StatusCode);
            }

            desktopHttp.DefaultRequestHeaders.Add("X-YG-Control", controlToken);
            using (var agentResp = await desktopHttp.GetAsync("/api/v1/admin/agents"))
            {
                Assert.Equal(HttpStatusCode.OK, agentResp.StatusCode);
                var arr = JsonNode.Parse(await agentResp.Content.ReadAsStringAsync())!.AsArray();
                Assert.NotEmpty(arr);
            }

            using (var stdPut = new HttpRequestMessage(HttpMethod.Put, "/api/v1/admin/resources/standards/N-01")
            {
                Content = new StringContent("{\"summary\":\"桌面端更新摘要验证\"}", Encoding.UTF8, "application/json"),
            })
            using (var stdResp = await desktopHttp.SendAsync(stdPut))
            {
                Assert.Equal(HttpStatusCode.OK, stdResp.StatusCode);
            }

            // 2. 验证目录浏览、新建子文件夹与在线复制迁移数据目录
            var (bc, bj) = await webAdmin.Get($"/api/v1/admin/storage/browse?path={Uri.EscapeDataString(tmp.Path)}");
            Assert.Equal(HttpStatusCode.OK, bc);
            Assert.NotNull(bj!["directories"]);

            var (mc, mj) = await webAdmin.Post("/api/v1/admin/storage/mkdir", new { path = migratedDataDir });
            Assert.Equal(HttpStatusCode.OK, mc);
            Assert.True(Directory.Exists(migratedDataDir));

            // 非法路径（部署包内部 app 子目录）必须被拒绝
            var (badSwitchCode, _) = await webAdmin.Post("/api/v1/admin/storage/data-dir", new
            {
                dataDir = Path.Combine(deployDir, "app", "bad_data"),
                copyCurrent = true,
                restartNow = false,
            });
            Assert.Equal(HttpStatusCode.BadRequest, badSwitchCode);

            // 正常在线快照复制迁移
            var (sc, sj) = await webAdmin.Post("/api/v1/admin/storage/data-dir", new
            {
                dataDir = migratedDataDir,
                copyCurrent = true,
                restartNow = false,
            });
            Assert.Equal(HttpStatusCode.OK, sc);
            Assert.True(sj!["copied"]!.GetValue<bool>());
            Assert.True(File.Exists(Path.Combine(migratedDataDir, "system.db")));
            Assert.True(File.Exists(Path.Combine(deployDir, "config", "server.json")));

            await app.StopAsync();
        }

        // 3. 用迁移后的 deployment 配置重新拉起宿主，验证读取的是新数据目录且账号与规范修改完整保留
        var reloadedPaths = new ServerPaths(deployDir);
        var port2 = FreePort();
        await using (var app2 = HostApp.Build(Array.Empty<string>(), reloadedPaths, new FakeGateway(), port2, service: false))
        {
            await app2.StartAsync();
            Assert.Equal(DeploymentLayout.TrimTrailingSeparator(migratedDataDir), reloadedPaths.Data);

            var client2 = new Client(port2);
            await client2.Login("admin", "Admin#Pass123");
            var (stc, stj) = await client2.Get("/api/v1/admin/resources/standards/N-01");
            Assert.Equal(HttpStatusCode.OK, stc);
            Assert.Equal("桌面端更新摘要验证", stj!["summary"]!.GetValue<string>());
            await app2.StopAsync();
        }
    }

    private static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    private static string FindResources()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !Directory.Exists(Path.Combine(d.FullName, "resources"))) d = d.Parent;
        return Path.Combine(d!.FullName, "resources");
    }

    private static void CopyDir(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.GetFiles(src)) File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true);
        foreach (var d in Directory.GetDirectories(src)) CopyDir(d, Path.Combine(dst, Path.GetFileName(d)));
    }
}
