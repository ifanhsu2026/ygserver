using System.Net;
using Microsoft.Extensions.DependencyInjection;
using YGServer.Host;
using YGServer.Infrastructure;
using YGServer.Kernel;

namespace YGServer.Tests;

/// <summary>
/// 1.0.10 三件修复回归：
/// ① 产物卡过滤——过程文件（research/ 检索快照、提纲笔记 md、日志）不上产物清单，真交付件不受影响；
/// ② 对话删除——连带删除 files\attachments\&lt;convId&gt; 与旧版 attachments\&lt;convId&gt; 文件夹；
/// ③ 死链文件扫描——失效附件/运行目录只报告不自动删，归属用户确认「删除 / 保留」，保留后不再打扰。
/// </summary>
public sealed class OrphanAndArtifactTests : IClassFixture<HostFixture>
{
    readonly HostFixture _f;
    public OrphanAndArtifactTests(HostFixture f) { _f = f; }

    // ---------- ① 产物过滤 ----------

    [Fact]
    public void 产物过滤_过程文件剔除_交付件保留()
    {
        var items = new[]
        {
            "research/search-20261119-012505-507f111a.md",          // 检索快照
            "research/notes/sub/dir/deep.md",                        // 检索目录深层
            "提纲.md", "笔记.json", "debug.log", "style.css",        // 过程文件（扩展名）
            "卡尔动力_单页投资摘要固定格式.html",                      // 真交付件
            "卡尔动力_单页投资摘要固定格式.pdf",
            "报告.docx", "数据.csv", "说明.txt", "图.png",
        };
        var kept = Deliverables.Filter(items);
        Assert.DoesNotContain(kept, x => x.Contains("research/"));
        Assert.DoesNotContain(kept, x => x.EndsWith(".md") || x.EndsWith(".json") || x.EndsWith(".log") || x.EndsWith(".css"));
        Assert.Contains("卡尔动力_单页投资摘要固定格式.html", kept);
        Assert.Contains("卡尔动力_单页投资摘要固定格式.pdf", kept);
        Assert.Contains("报告.docx", kept);
        Assert.Contains("数据.csv", kept);
        Assert.Contains("说明.txt", kept);
        Assert.Contains("图.png", kept);
        // 空与重复
        Assert.Empty(Deliverables.Filter(null));
        Assert.Single(Deliverables.Filter(new[] { "a.html", "a.html" }));
    }

    // ---------- ② 对话删除连带删附件文件夹 ----------

    [Fact]
    public async Task 删除对话_附件文件夹一并删除_新旧路径都清()
    {
        var users = _f.App.Services.GetRequiredService<UserStores>();
        var (_, me) = await _f.Admin.Get("/api/v1/me");
        var adminId = me!["id"]!.GetValue<string>();
        var conv = await _f.NewConv(_f.Admin);
        var root = users.UserRoot(adminId);

        var newPath = Path.Combine(root, "files", "attachments", conv);
        var legacyPath = Path.Combine(root, "attachments", conv);
        Directory.CreateDirectory(newPath); File.WriteAllText(Path.Combine(newPath, "a.pdf"), "pdf");
        Directory.CreateDirectory(legacyPath); File.WriteAllText(Path.Combine(legacyPath, "b.pdf"), "pdf");

        Assert.Equal(HttpStatusCode.OK, (await _f.Admin.Delete($"/api/v1/conversations/{conv}")).code);
        Assert.False(Directory.Exists(newPath), "新路径附件目录应随对话删除");
        Assert.False(Directory.Exists(legacyPath), "旧路径附件目录应随对话删除");
    }

    // ---------- ③ 死链扫描 → 用户确认 ----------

    [Fact]
    public async Task 死链扫描_报告不自动删_确认删除生效_保留不再打扰()
    {
        var users = _f.App.Services.GetRequiredService<UserStores>();
        var paths = _f.Paths;
        var (_, me) = await _f.Admin.Get("/api/v1/me");
        var adminId = me!["id"]!.GetValue<string>();
        var root = users.UserRoot(adminId);

        // 建一个真对话（不该被报）+ 两个孤儿（假 conv、假 run）+ 一个保留过的
        var conv = await _f.NewConv(_f.Admin);
        var orphanAtt = Path.Combine(root, "files", "attachments", Guid.NewGuid().ToString("N"));
        var orphanLegacy = Path.Combine(root, "attachments", Guid.NewGuid().ToString("N"));
        var orphanRun = Path.Combine(root, "runs", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(orphanAtt); File.WriteAllText(Path.Combine(orphanAtt, "x.pdf"), "x");
        Directory.CreateDirectory(orphanLegacy);
        Directory.CreateDirectory(orphanRun);

        OrphanScan.ScanUser(paths, users, adminId);

        var (cg, list) = await _f.Admin.Get("/api/v1/me/orphans");
        Assert.Equal(HttpStatusCode.OK, cg);
        var paths_ = (list!.AsArray().Select(x => x!["path"]!.GetValue<string>()).ToList());
        Assert.Contains(paths_, p => p.EndsWith(orphanAtt.Split('\\', '/').Last()) && p.Contains("files") && p.Contains("attachments"));
        Assert.Contains(paths_, p => p.Contains("runs"));

        // 只报告不自动删：目录还在盘上
        Assert.True(Directory.Exists(orphanAtt));
        var orphanAttRel = Path.GetRelativePath(root, orphanAtt);
        var orphanRunRel = Path.GetRelativePath(root, orphanRun);
        var orphanLegacyRel = Path.GetRelativePath(root, orphanLegacy);

        // 确认删除 → 目录消失
        var (cd, _) = await _f.Admin.Post("/api/v1/me/orphans/resolve", new { path = orphanAttRel, action = "delete" });
        Assert.Equal(HttpStatusCode.OK, cd);
        Assert.False(Directory.Exists(orphanAtt));

        // 保留 → 不再出现在清单里，再扫一遍也不回来
        var (ck, _) = await _f.Admin.Post("/api/v1/me/orphans/resolve", new { path = orphanRunRel, action = "keep" });
        Assert.Equal(HttpStatusCode.OK, ck);
        OrphanScan.ScanUser(paths, users, adminId);
        var (_, list2) = await _f.Admin.Get("/api/v1/me/orphans");
        var paths2 = list2!.AsArray().Select(x => x!["path"]!.GetValue<string>()).ToList();
        Assert.DoesNotContain(orphanRunRel, paths2);
        Assert.Contains(orphanLegacyRel, paths2);   // 旧的还在待确认（未处理过）

        // 越权：path 指到用户根目录外 → 拒绝
        Assert.Equal(HttpStatusCode.NotFound, (await _f.Admin.Post("/api/v1/me/orphans/resolve", new { path = "../escape", action = "delete" })).code);
    }
}
