using System.Text.Json.Nodes;
using YGServer.Infrastructure;
using YGServer.Kernel;

namespace YGServer.Tests;

/// <summary>
/// 模板样式注入回归测试（对齐 YaoGuang 的 TemplateStyleInliner）。
///
/// 背景：规范 F-06 / F-07 / D-02 里的模板路径都写作 assets/templates/…，
/// 模板 HTML 里只保留一行空标记 &lt;style data-yg-template="名称"&gt;&lt;/style&gt;，
/// 样式由系统在落盘 / 导出时注入。缺了这一步，Agent 照模板写出来的产物就是「没有样式的骨架」——
/// 这正是此前「模板没发挥作用」的根因。
/// </summary>
public sealed class TemplateStyleInlinerTests
{
    static string TempDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "yg_tpl_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(d);
        return d;
    }

    /// <summary>在工作区造一个模板目录：assets/templates/名称/名称.css</summary>
    static string WorkspaceWithTemplate(string ws, string name, string css)
    {
        var dir = Path.Combine(ws, "assets", "templates", name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, name + ".css"), css);
        return ws;
    }

    /// <summary>在随包 templates 根下造一个模板目录：名称/名称.css</summary>
    static string BundledWithTemplate(string templatesRoot, string name, string css)
    {
        var dir = Path.Combine(templatesRoot, name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, name + ".css"), css);
        return templatesRoot;
    }

    [Fact]
    public void Inline_空标记被替换为实际样式()
    {
        var ws = TempDir();
        try
        {
            WorkspaceWithTemplate(ws, "单页投资摘要固定格式", ".page{width:210mm}");
            var html = "<html><head><style data-yg-template=\"单页投资摘要固定格式\"></style></head><body>x</body></html>";
            var o = TemplateStyleInliner.Inline(html, ws);
            Assert.Equal(new[] { "单页投资摘要固定格式" }, o.Injected);
            Assert.Empty(o.Missing);
            Assert.Contains(".page{width:210mm}", o.Html);
            Assert.Contains("data-yg-injected=\"1\"", o.Html);
        }
        finally { try { Directory.Delete(ws, true); } catch { } }
    }

    [Fact]
    public void Inline_幂等_已注入的不再叠加()
    {
        var ws = TempDir();
        try
        {
            WorkspaceWithTemplate(ws, "T", ".a{color:red}");
            var html = "<style data-yg-template=\"T\"></style>";
            var once = TemplateStyleInliner.Inline(html, ws);
            var twice = TemplateStyleInliner.Inline(once.Html, ws);
            // 第二次没有可匹配的**空**标记 → 不再注入
            Assert.Empty(twice.Injected);
            Assert.Equal(once.Html, twice.Html);
        }
        finally { try { Directory.Delete(ws, true); } catch { } }
    }

    [Fact]
    public void Inline_无标记原样返回()
    {
        var ws = TempDir();
        try
        {
            var html = "<html><head><style>body{color:#333}</style></head></html>";
            var o = TemplateStyleInliner.Inline(html, ws);
            Assert.True(o.IsEmpty);
            Assert.Equal(html, o.Html);
        }
        finally { try { Directory.Delete(ws, true); } catch { } }
    }

    [Fact]
    public void Inline_找不到样式时报告缺失且不改内容()
    {
        var ws = TempDir();
        try
        {
            var html = "<style data-yg-template=\"不存在\"></style>";
            var o = TemplateStyleInliner.Inline(html, ws);
            Assert.Empty(o.Injected);
            Assert.Equal(new[] { "不存在" }, o.Missing);
            Assert.Equal(html, o.Html);
            Assert.Contains("未找到模板样式", TemplateStyleInliner.Note(o));
        }
        finally { try { Directory.Delete(ws, true); } catch { } }
    }

    [Theory]
    [InlineData("../越界")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("  ")]
    public void Inline_危险模板名被拒绝(string name)
    {
        Assert.False(TemplateStyleInliner.IsSafeName(name));
    }

    [Fact]
    public void Inline_越界名不进missing注入路径()
    {
        var ws = TempDir();
        try
        {
            // 工作区外放一个同名 css，模板名带 .. 时不得被读到
            var html = "<style data-yg-template=\"../x\"></style>";
            var o = TemplateStyleInliner.Inline(html, ws);
            Assert.Empty(o.Injected);
            Assert.Equal(new[] { "../x" }, o.Missing);
        }
        finally { try { Directory.Delete(ws, true); } catch { } }
    }

    [Fact]
    public void ReadCss_工作区优先于随包()
    {
        var ws = TempDir();
        var bundled = TempDir();
        try
        {
            WorkspaceWithTemplate(ws, "T", ".ws{}");
            BundledWithTemplate(bundled, "T", ".bundled{}");
            Assert.Equal(".ws{}", TemplateStyleInliner.ReadCss(ws, "T", bundled));
            // 工作区没有时回落到随包
            Assert.Equal(".bundled{}", TemplateStyleInliner.ReadCss(Path.Combine(ws, "none"), "T", bundled));
        }
        finally { try { Directory.Delete(ws, true); } catch { } try { Directory.Delete(bundled, true); } catch { } }
    }

    static JsonObject Args(params (string, JsonNode?)[] kv)
    {
        var o = new JsonObject();
        foreach (var (k, v) in kv) o[k] = v;
        return o;
    }

    [Fact]
    public async Task WriteFile_写HTML时注入模板样式()
    {
        var ws = TempDir();
        try
        {
            WorkspaceWithTemplate(ws, "T", ".page{color:#123}");
            var ctx = TestContext(ws);
            var tool = FileTools.Create(Path.Combine(ws, "assets", "templates")).First(t => t.Name == "write_file");
            var res = await tool.ExecuteAsync(Args(("path", "out/a.html"), ("content", "<style data-yg-template=\"T\"></style>")), ctx, default);
            Assert.True(res.IsSuccess, res.Output);
            var written = File.ReadAllText(Path.Combine(ws, "out", "a.html"));
            Assert.Contains(".page{color:#123}", written);
            Assert.Contains("已注入模板样式", res.Output);
        }
        finally { try { Directory.Delete(ws, true); } catch { } }
    }

    [Fact]
    public async Task WriteFile_非HTML不注入()
    {
        var ws = TempDir();
        try
        {
            WorkspaceWithTemplate(ws, "T", ".page{color:#123}");
            var ctx = TestContext(ws);
            var tool = FileTools.Create(Path.Combine(ws, "assets", "templates")).First(t => t.Name == "write_file");
            var res = await tool.ExecuteAsync(Args(("path", "out/a.md"), ("content", "<style data-yg-template=\"T\"></style>")), ctx, default);
            Assert.True(res.IsSuccess, res.Output);
            var written = File.ReadAllText(Path.Combine(ws, "out", "a.md"));
            Assert.DoesNotContain(".page{color:#123}", written);
        }
        finally { try { Directory.Delete(ws, true); } catch { } }
    }

    static ToolContext TestContext(string ws) => new()
    {
        UserId = "u1", WorkspaceRoot = ws, RunDir = Path.Combine(ws, ".run"), RunId = Guid.NewGuid(),
    };

    /// <summary>找到源码根下的 resources 目录（向上找含 resources/agents 的那层）。</summary>
    static string? ResourcesRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !Directory.Exists(Path.Combine(d.FullName, "resources", "agents"))) d = d.Parent;
        return d == null ? null : Path.Combine(d.FullName, "resources");
    }

    /// <summary>
    /// 用**真实的随包模板文件**验证注入：单页摘要模板 HTML 里那行空标记必须被填上真 CSS。
    /// 这条测的是「模板真的能用」，不是构造出来的字符串。
    /// </summary>
    [Fact]
    public void 真实随包模板_空标记被填入真样式()
    {
        var res = ResourcesRoot();
        Assert.NotNull(res);
        var name = "单页投资摘要固定格式";
        var tpl = Path.Combine(res!, "templates", name, name + "_模板.html");
        var css = Path.Combine(res!, "templates", name, name + ".css");
        Assert.True(File.Exists(tpl), $"随包模板缺失：{tpl}");
        Assert.True(File.Exists(css), $"随包样式缺失：{css}");

        var html = File.ReadAllText(tpl);
        Assert.Contains($"data-yg-template=\"{name}\"", html);

        // 工作区给一个不存在的根 → 必须落到随包兜底
        var o = TemplateStyleInliner.Inline(html, Path.Combine(Path.GetTempPath(), "yg_no_ws_" + Guid.NewGuid().ToString("N")[..6]), Path.Combine(res!, "templates"));
        Assert.Equal(new[] { name }, o.Injected);
        Assert.Empty(o.Missing);
        Assert.Contains("data-yg-injected=\"1\"", o.Html);
        // CSS 正文真的进去了（取随包 CSS 的第一条 :root 变量做特征串）
        var probe = File.ReadAllText(css).Trim().Split('\n')[0].Trim();
        Assert.Contains(probe, o.Html);
        // 原空标记已被替换掉
        Assert.DoesNotContain($"<style data-yg-template=\"{name}\"></style>", o.Html);
    }
}

