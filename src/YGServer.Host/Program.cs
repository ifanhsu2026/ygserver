using System.Net;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.FileProviders;
using YGServer.Infrastructure;
using YGServer.Kernel;
using YGServer.Projects;

namespace YGServer.Host;

public static class HostApp
{
    /// <summary>单次请求体/上传的默认上限（256 MB）；server.json 的 maxUploadBytes 可覆盖。</summary>
    public const long DefaultMaxUploadBytes = 256L * 1024 * 1024;

    public static WebApplication Build(string[] args, ServerPaths? pathsOverride = null, IModelGateway? gateway = null, int? portOverride = null, bool service = true)
    {
        var paths = pathsOverride ?? ServerPaths.Detect();
        if (pathsOverride == null && Environment.GetEnvironmentVariable("YGSERVER_SKIP_VERIFY") != "1")
        {
            var mf = Manifest.Load(Path.Combine(paths.App, "app.manifest.json"));
            if (mf == null)
                throw new InvalidOperationException("缺少或无法解析 app.manifest.json，拒绝启动；如确需跳过校验请设置环境变量 YGSERVER_SKIP_VERIFY=1");
            var bad = mf.Verify(paths.App);
            if (bad.Count > 0) throw new InvalidOperationException("程序文件校验失败，拒绝启动：" + string.Join("；", bad.Take(10)));
        }
        var cfg = ServerConfig.Load(paths);
        if (pathsOverride == null || !string.IsNullOrWhiteSpace(cfg.DataDir))
            paths.Data = DeploymentLayout.NormalizeDataDirectory(paths.Root, cfg.DataDir);
        Directory.CreateDirectory(paths.Data);
        var resolvedCertPath = DeploymentLayout.ResolveCertPath(paths.Root, paths.Data, cfg.CertPath);
        // 上传上限：server.json 可覆盖，默认 256 MB（原实现硬编码 2 GB，单次请求可打满磁盘）
        var maxUpload = cfg.MaxUploadBytes > 0 ? cfg.MaxUploadBytes : DefaultMaxUploadBytes;
        // 明文 HTTP + 局域网监听的启动告警：会话 Cookie 会随 IsHttps=false 失去 Secure 标志，口令可被同网段嗅探
        // 配了额外的 HTTPS 端口（httpsPort + 证书）时，明文端口只应作为内网/回源用途 —— 提示但不强阻。
        if (cfg.Lan && (string.IsNullOrEmpty(resolvedCertPath) || !File.Exists(resolvedCertPath)))
            Console.Error.WriteLine("[YGServer] 警告：当前以明文 HTTP 对局域网监听（lan=true 且未配置 certPath），会话 Cookie 与登录口令可能被同网段嗅探；建议配置证书，或改回仅回环监听。");
        else if (cfg.Lan && cfg.HttpsPort > 0)
            Console.Error.WriteLine($"[YGServer] 提示：明文端口 {cfg.Port} 与 HTTPS 端口 {cfg.HttpsPort} 并存。公网入口请只走 HTTPS（{cfg.HttpsPort}），明文端口仅限内网/回源。");

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = paths.Root });
        if (service) builder.Host.UseWindowsService(o => o.ServiceName = "YGServer");
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(new FileLoggerProvider(paths.Logs));
        if (!service) builder.Logging.AddConsole();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Limits.MaxRequestBodySize = maxUpload;
            var port = portOverride ?? cfg.Port;
            void Bind(Action<ListenOptions>? o) { if (cfg.Lan) k.ListenAnyIP(port, o ?? (_ => { })); else k.Listen(IPAddress.Loopback, port, o ?? (_ => { })); }
            // 证书：优先读 certPath（PKCS#12）；没有证书但配了密码 → 明确报错，别静默走明文。
            X509Certificate2? cert = null;
            if (!string.IsNullOrEmpty(resolvedCertPath) && File.Exists(resolvedCertPath))
                cert = X509CertificateLoader.LoadPkcs12FromFile(resolvedCertPath, cfg.CertPassword);
            else if (!string.IsNullOrEmpty(resolvedCertPath))
                throw new InvalidOperationException($"配置的证书不存在：{resolvedCertPath}");

            if (cert != null)
            {
                // 额外的 HTTPS 端口：与明文端口**并存**（0.14.1 起）。
                // 之前配了 certPath 就把 cfg.Port 整个换成 HTTPS，依赖明文回源的链路会被打断。
                if (cfg.HttpsPort > 0 && cfg.HttpsPort != port)
                {
                    // 明文端口照常监听（内网 / 反代回源），HTTPS 另开一个端口
                    Bind(null);
                    if (cfg.Lan) k.ListenAnyIP(cfg.HttpsPort, l => l.UseHttps(cert));
                    else k.Listen(IPAddress.Loopback, cfg.HttpsPort, l => l.UseHttps(cert));
                    Console.Error.WriteLine($"[YGServer] HTTPS 监听已启用：{(cfg.Lan ? "0.0.0.0" : "127.0.0.1")}:{cfg.HttpsPort}（明文端口 {port} 保留）");
                }
                else Bind(l => l.UseHttps(cert));
            }
            else Bind(null);
        });
        builder.Services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
            o.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        });
        builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(o => o.MultipartBodyLengthLimit = maxUpload);

        var s = builder.Services;
        s.AddSingleton(paths); s.AddSingleton(cfg);
        s.AddSingleton(new SystemStore(paths.Data));
        s.AddSingleton(sp => new UserStores(paths.Data));
        s.AddSingleton<IUserStores>(sp => sp.GetRequiredService<UserStores>());
        s.AddSingleton<ModelCatalog>(); s.AddSingleton<IModelCatalog>(sp => sp.GetRequiredService<ModelCatalog>());
        s.AddSingleton<AgentCatalog>(); s.AddSingleton<IAgentCatalog>(sp => sp.GetRequiredService<AgentCatalog>());
        s.AddSingleton<AuthService>(); s.AddSingleton<LoginLimiter>();
        s.AddSingleton(new FileResources(paths.Resources));
        s.AddSingleton<SystemResourceStore>();
        s.AddSingleton<IResourceStore>(sp => sp.GetRequiredService<SystemResourceStore>());
        // 运行时视图 = 随包文件版 + 管理端编辑版（编辑优先）
        s.AddSingleton<IPromptResources>(sp => new MergedResources(sp.GetRequiredService<FileResources>(), sp.GetRequiredService<IResourceStore>()));
        s.AddSingleton(sp => new RapidOcrRunner(Path.Combine(paths.Addons, "ocr-rapidocr"), cfg.OcrPython));
        s.AddSingleton<IMaterialExtractor>(sp => new MaterialExtractor(sp.GetRequiredService<RapidOcrRunner>()));
        // read_file 读到 PDF / 图片时返回抽取正文（而不是字节流）
        s.AddSingleton<IExtractedTextProvider, AttachmentTextProvider>();
        s.AddSingleton<ProjectServices>();
        // 共享项目（团队协作）：共享存储 + 授权判定 + 写入侧。功能由设置开关控制，默认关闭。
        // SharedStores 需要数据根目录，DI 解析不了 string → 用工厂注册
        s.AddSingleton<SharedStores>(sp => new SharedStores(sp.GetRequiredService<ServerPaths>().Data));
        s.AddSingleton<ProjectAccess>();
        s.AddSingleton<SharedProjectAdmin>();
        // 研究域（命题/证据/提案）：Projects 层的工具通过 IResearchSink 拿实现
        s.AddSingleton<SharedResearch>();
        s.AddSingleton<IResearchSink>(sp => sp.GetRequiredService<SharedResearch>());
        s.AddSingleton(sp => new ResourceCatalog(sp.GetRequiredService<ProjectAccess>(), sp.GetRequiredService<UserStores>(), sp.GetRequiredService<SharedResearch>(),
            () => sp.GetRequiredService<SystemStore>().Settings().SharedProjectsEnabled));
        s.AddSingleton<IResourceCatalog>(sp => sp.GetRequiredService<ResourceCatalog>());
        s.AddSingleton<ConclusionReview>();
        s.AddSingleton<IConclusionReview>(sp => sp.GetRequiredService<ConclusionReview>());
        s.AddSingleton<DiligenceMatrix>();
        s.AddSingleton<IDiligenceMatrix>(sp => sp.GetRequiredService<DiligenceMatrix>());
        s.AddSingleton<WorkItemStore>();
        s.AddSingleton<IWorkItemStore>(sp => sp.GetRequiredService<WorkItemStore>());
        // 会后跟进（候选 → 确认落地 → 会前简报）
        s.AddSingleton(sp => new SharedFollowUp(sp.GetRequiredService<ProjectAccess>(), sp.GetRequiredService<SharedStores>(), sp.GetRequiredService<IWorkItemStore>()));
        s.AddSingleton<IFollowUpSink>(sp => sp.GetRequiredService<SharedFollowUp>());
        // 投委会决议（Memo + 投票 + 意见 + 版本冻结）
        s.AddSingleton<SharedIC>();
        s.AddSingleton<IICSink>(sp => sp.GetRequiredService<SharedIC>());
        // 项目级 KPI 与结项复盘
        s.AddSingleton<SharedProjectKpi>();
        // 项目要素嗅探（0.9.5）：要素卡落个人项目库；Projects 层的工具经 IProjectFactsSink 拿实现
        s.AddSingleton<ProjectFactsService>();
        s.AddSingleton<IProjectFactsSink>(sp => sp.GetRequiredService<ProjectFactsService>());
        // 网页采集快照的写入通道：工具层（Infrastructure）通过 ToolContext.Services 取得它
        s.AddSingleton<IWebCaptureSink, WebCaptureSink>();
        s.AddSingleton<IModelGateway>(gateway ?? new OpenAiGateway());
        s.AddSingleton<ConfirmationBroker>(); s.AddSingleton<ConversationService>();
        s.AddSingleton<IDeliveryChecker, FileDeliveryChecker>();
        s.AddSingleton<BackupService>();
        s.AddSingleton<StorageAdminService>();
        s.AddSingleton(sp => new TaskTreeBudget(Path.Combine(paths.Data, "budget")));
        s.AddSingleton<ToolFactory>(sp =>
        {
            var sys = sp.GetRequiredService<SystemStore>(); var res = sp.GetRequiredService<IPromptResources>();
            var users = sp.GetRequiredService<UserStores>();
            var tools = new List<ITool>();
            tools.AddRange(KernelTools.Create(res, sp.GetRequiredService<IAgentCatalog>()));
            tools.AddRange(FileTools.Create(Path.Combine(paths.Resources, "templates")));
            tools.AddRange(WebTools.Create(() => Unprotected(sys.Settings().Search), uid => users.Text(uid)));
            tools.AddRange(DocTools.Create(paths.Addons, true, Path.Combine(paths.Resources, "templates")));
            tools.AddRange(PptxTemplateTools.Create());
            tools.AddRange(AttachmentTools.Create(uid => users.Text(uid)));
            tools.AddRange(MemoryTools.Create(uid => Path.Combine(users.UserRoot(uid), "memory"), uid => users.Text(uid)));
            var ps = sp.GetRequiredService<ProjectServices>();
            tools.AddRange(ProjectTools.Create(sp.GetRequiredService<ProjectAccess>()));
            return new ToolFactory(tools);
        });
        s.AddSingleton<RunManager>(sp => new RunManager(sp.GetRequiredService<SystemStore>(), sp.GetRequiredService<UserStores>(), sp.GetRequiredService<AgentCatalog>(), sp.GetRequiredService<ModelCatalog>(),
            sp.GetRequiredService<IPromptResources>(), sp.GetRequiredService<IModelGateway>(), sp.GetRequiredService<ConfirmationBroker>(), sp.GetRequiredService<ToolFactory>(),
            sp.GetRequiredService<ConversationService>(), sp.GetRequiredService<ProjectServices>().For, sp.GetRequiredService<ILogger<RunManager>>(),
            sp.GetRequiredService<IDeliveryChecker>(), sp.GetRequiredService<TaskTreeBudget>(), sp.GetRequiredService<ProjectAccess>(),
            sp));
        s.AddHostedService<DrainOnStopService>();
        s.AddHostedService<Bootstrapper>();
        // 停机排空最长 20 秒，宿主超时留到 25 秒，避免排空被宿主提前掐断
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(25));

        var app = builder.Build();
        // OCR 可用性在启动时就落进日志文件：Windows 服务模式下 Console 输出无处可去，
        // 此前「装了 OCR 扩展但服务账户找不到 python」属于完全静默的失效。
        try
        {
            var runner = app.Services.GetRequiredService<RapidOcrRunner>();
            var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("YGServer.OCR");
            if (!runner.PackageInstalled)
                log.LogWarning("OCR 扩展未安装：扫描版 PDF 与图片将无法抽取文字（可在 YGServer.exe 中一键安装 RapidOCR 扩展包）");
            else if (runner.PythonExecutable == null)
                log.LogWarning("OCR 扩展已安装但不可用：{Reason}。请重装「中文 RapidOCR 扩展包」以写入解释器路径。", runner.UnavailableReason ?? "未知原因");
            else
                log.LogInformation("OCR 扩展可用，解释器 {Python}", runner.PythonExecutable);
        }
        catch (Exception e)
        {
            app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("YGServer.OCR")
                .LogWarning(e, "OCR 可用性自检失败：{Message}", e.Message);
        }
        Pipeline(app, paths);
        Api.Map(app, paths);
        return app;
    }

    public static SearchSettings Unprotected(SearchSettings s) => new()
    {
        Provider = s.Provider, BaseUrl = s.BaseUrl,
        ApiKeys = s.ApiKeys.Select(k => { try { return SecretProtector.Unprotect(k); } catch { return ""; } }).Where(k => k.Length > 0).ToList(),
        SearchDepth = s.SearchDepth, IncludeAnswer = s.IncludeAnswer, IncludeRawContent = s.IncludeRawContent,
        MaxResults = s.MaxResults, KeyCycleLimit = s.KeyCycleLimit, ResearchLibrary = s.ResearchLibrary,
    };


    private static void Pipeline(WebApplication app, ServerPaths paths)
    {
        app.UseExceptionHandler(a => a.Run(async ctx =>
        {
            var ex = ctx.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>()?.Error;
            var (status, code, msg, details) = ex switch
            {
                ConflictException => (409, "conflict", ex.Message, (object?)null),
                NotFoundException => (404, "not_found", ex.Message, null),
                StageRejectedException sr => (422, "stage_rejected", ex.Message, new { reasons = sr.Check.Reasons }),
                ArgumentException => (400, "bad_request", ex.Message, null),
                WorkspaceException => (400, "path_denied", ex.Message, null),
                Microsoft.AspNetCore.Http.BadHttpRequestException => (400, "bad_request", ex.Message, null),
                InvalidOperationException io when io.Message.Contains("维护") => (503, "draining", ex.Message, null),
                _ => (500, "internal", "服务内部错误", null),
            };
            if (status == 500) app.Logger.LogError(ex, "unhandled {Path}", ctx.Request.Path);
            ctx.Response.StatusCode = status; ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync(JsonSerializer.Serialize(new { code, message = msg, traceId = ctx.TraceIdentifier, retryable = status >= 500, details }, Json.Options));
        }));

        // 身份填充中间件：**只负责解析会话并把身份放进 Items**，不做放行/拒绝。
        // 放行/拒绝统一由 Api.AuthGate（挂在 /api/v1 组上的端点过滤器）判定，
        // 避免「路由大小写不敏感、鉴权大小写敏感」这类口径错位导致整段绕过。
        app.Use(async (ctx, next) =>
        {
            var path = (ctx.Request.Path.Value ?? "").ToLowerInvariant();
            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
            ctx.Response.Headers["Referrer-Policy"] = "same-origin";
            // /api/v1/control 由它自己的闸门（环回 IP + 一次性 token）把守
            if (path.StartsWith("/api/v1/control", StringComparison.Ordinal)) { await next(); return; }
            if (path.StartsWith("/api/v1", StringComparison.Ordinal))
            {
                ctx.Response.Headers["Cache-Control"] = "no-store";
                if (path.StartsWith("/api/v1/admin", StringComparison.Ordinal)
                    && IPAddress.IsLoopback(ctx.Connection.RemoteIpAddress ?? IPAddress.None)
                    && Bootstrapper.ControlToken != null
                    && Api.FixedTimeEquals(ctx.Request.Headers["X-YG-Control"].ToString(), Bootstrapper.ControlToken))
                {
                    ctx.Items["u"] = new UserAccount
                    {
                        Id = Guid.Empty.ToString(),
                        Login = "desktop-admin",
                        DisplayName = "桌面管理端",
                        Role = "admin",
                        Status = "active",
                    };
                    ctx.Items["local_control"] = true;
                }
                else if (!Api.OpenPaths.Contains(path.TrimEnd('/'), StringComparer.OrdinalIgnoreCase))
                {
                    var r = ctx.RequestServices.GetRequiredService<AuthService>().Resolve(ctx.Request.Cookies[AuthService.Cookie]);
                    // 解析失败不直接拒绝：交给 AuthGate 统一判定，口径只有一处
                    if (r != null) { ctx.Items["u"] = r.Value.user; ctx.Items["s"] = r.Value.session; }
                }
            }
            await next();
        });

        if (Directory.Exists(paths.Web))
        {
            var fp = new PhysicalFileProvider(paths.Web);
            app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = fp });
            app.UseStaticFiles(new StaticFileOptions { FileProvider = fp, OnPrepareResponse = c => { if (c.File.Name is "index.html" or "version.json") c.Context.Response.Headers["Cache-Control"] = "no-cache"; } });
            app.MapFallback(async ctx =>
            {
                // 大小写不敏感：路由认 /API/...，这里的 404 判断也得认，否则大写路径会落到 SPA 页面
                if ((ctx.Request.Path.Value ?? "").StartsWith("/api/", StringComparison.OrdinalIgnoreCase)) { await Api.WriteError(ctx, 404, "not_found", "接口不存在"); return; }
                var index = fp.GetFileInfo("index.html"); if (!index.Exists) { ctx.Response.StatusCode = 404; return; }
                ctx.Response.ContentType = "text/html; charset=utf-8"; ctx.Response.Headers["Cache-Control"] = "no-cache";
                await ctx.Response.SendFileAsync(index);
            });
        }
    }
}

/// <summary>
/// 停机排空：宿主停止时 await 完成排空，替代原先在 ApplicationStopping 里同步阻塞 async 的写法
/// （那版会把线程卡满 20 秒，且异常被空 catch 吞掉，失败无声）。
/// </summary>
public sealed class DrainOnStopService(RunManager runs, ILogger<DrainOnStopService> log) : IHostedService
{
    public Task StartAsync(CancellationToken ct) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken ct)
    {
        try
        {
            var left = await runs.DrainAsync(TimeSpan.FromSeconds(20));
            if (left > 0) log.LogWarning("停机排空超时：还有 {Left} 个运行未自然结束，已强制取消", left);
        }
        catch (Exception e) { log.LogError(e, "停机排空失败"); }
    }
}

public static class EntryPoint
{
    public static async Task<int> Main(string[] args)
    {
        var app = HostApp.Build(args, service: !Environment.UserInteractive || args.Contains("--service"));
        await app.RunAsync();
        return 0;
    }
}
