using System.Drawing;
using System.Drawing.Imaging;
using System.Text;
using System.Text.Json.Nodes;
using YGServer.Infrastructure;
using YGServer.Kernel;

namespace YGServer.Tests;

/// <summary>M2 批次回归测试：附件多模态闭环（图片归一化 / 附件检索 / 跨会话研究库 / image_url）。</summary>
public sealed class M2Tests
{
    // ===== 图片归一化 =====

    /// <summary>造一张指定尺寸的 PNG。</summary>
    static string MakePng(string path, int w, int h)
    {
        using var bmp = new Bitmap(w, h);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.White);
            g.FillRectangle(new SolidBrush(Color.DarkBlue), 0, 0, w / 4, h / 4);
        }
        bmp.Save(path, ImageFormat.Png);
        return path;
    }

    [Fact]
    public void ImagePrep_大图降采样到1568且转PNG()
    {
        using var t = new TempDir();
        var src = MakePng(Path.Combine(t.Path, "big.png"), 3200, 1600);
        var r = ImagePrep.Normalize(src, "big.png", t.Sub("out"), "a1");
        Assert.NotNull(r.Path);
        Assert.Equal("image/png", r.Mime);
        Assert.Equal(1568, r.Width);
        Assert.Equal(784, r.Height);
        Assert.True(File.Exists(r.Path));
        // 扩展名与字节必须一致：声明 png 就必须是真 PNG
        var head = File.ReadAllBytes(r.Path!).Take(8).ToArray();
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, head);
    }

    [Fact]
    public void ImagePrep_小图不放大()
    {
        using var t = new TempDir();
        var src = MakePng(Path.Combine(t.Path, "s.png"), 100, 50);
        var r = ImagePrep.Normalize(src, "s.png", t.Sub("out"), "a2");
        Assert.Equal(100, r.Width);
        Assert.Equal(50, r.Height);
    }

    [Fact]
    public void ImagePrep_非图片不处理()
    {
        using var t = new TempDir();
        var src = Path.Combine(t.Path, "a.txt"); File.WriteAllText(src, "hi");
        var r = ImagePrep.Normalize(src, "a.txt", t.Sub("out"), "a3");
        Assert.Null(r.Path);
        Assert.Equal(0, r.Width);
    }

    [Fact]
    public void ImagePrep_不可解码格式不强行转换()
    {
        using var t = new TempDir();
        var src = Path.Combine(t.Path, "x.heic"); File.WriteAllBytes(src, new byte[] { 1, 2, 3, 4, 5 });
        var r = ImagePrep.Normalize(src, "x.heic", t.Sub("out"), "a4");
        Assert.Null(r.Path);                       // 不产出假装是 PNG 的假文件
        Assert.Contains("无法在本机解码", r.Note);
    }

    [Fact]
    public void ImagePrep_DataUri_合法且缺文件返回null()
    {
        using var t = new TempDir();
        var src = MakePng(Path.Combine(t.Path, "d.png"), 20, 20);
        var uri = ImagePrep.DataUri(src);
        Assert.NotNull(uri);
        Assert.StartsWith("data:image/png;base64,", uri);
        Assert.Null(ImagePrep.DataUri(Path.Combine(t.Path, "nope.png")));
    }

    [Fact]
    public void ImagePrep_非视觉模型说明明确不可见()
    {
        var s = ImagePrep.DescribeForTextOnly("chart.png", 800, 600, 12345, "800×600");
        Assert.Contains("chart.png", s);
        Assert.Contains("800×600", s);
        Assert.Contains("看不到", s);
        Assert.Contains("不要臆测", s);
    }

    [Fact]
    public void ImagePrep_MimeOf_按扩展名映射()
    {
        Assert.Equal("image/png", ImagePrep.MimeOf("a.png"));
        Assert.Equal("image/jpeg", ImagePrep.MimeOf("a.jpg"));
        Assert.Equal("image/webp", ImagePrep.MimeOf("a.webp"));
    }

    // ===== 附件检索工具 =====

    const string Conv1 = "22222222-2222-2222-2222-222222222222";
    const string Conv2 = "33333333-3333-3333-3333-333333333333";

    static ITool Tool(string name, Func<string, IFullText> fts)
        => AttachmentTools.Create(fts).First(t => t.Name == name);

    static ToolContext Ctx(TempDir t, string conv, string user = "11111111-1111-1111-1111-111111111111") => new()
    {
        UserId = user,
        ConversationId = Guid.Parse(conv),
        WorkspaceRoot = t.Path,
        RunDir = t.Path,
        RunId = Guid.NewGuid(),
        RootRunId = Guid.NewGuid(),
    };

    static JsonObject Args(params (string, JsonNode?)[] kv)
    {
        var o = new JsonObject();
        foreach (var (k, v) in kv) o[k] = v;
        return o;
    }

    [Fact]
    public async Task 附件检索_按内容命中并给出直读提示()
    {
        using var t = new TempDir(); using var db = new SqliteDb(Path.Combine(t.Path, "u.db"));
        db.Index("attachment", "att1", Conv1, "年报.pdf", "2025年营业收入同比增长百分之三十，新能源业务贡献显著");
        var tool = Tool("search_attachments", _ => db);
        var r = await tool.ExecuteAsync(Args(("query", "新能源业务")), Ctx(t, Conv1), default);
        Assert.True(r.IsSuccess);
        Assert.Contains("att1", r.Output);
        Assert.Contains("read_attachment", r.Output);
    }

    [Fact]
    public async Task 附件检索_按会话隔离()
    {
        using var t = new TempDir(); using var db = new SqliteDb(Path.Combine(t.Path, "u.db"));
        db.Index("attachment", "att1", Conv1, "年报.pdf", "晶圆代工产能扩张");
        var tool = Tool("search_attachments", _ => db);
        var r = await tool.ExecuteAsync(Args(("query", "晶圆代工")), Ctx(t, Conv2), default);
        Assert.True(r.IsSuccess);
        Assert.DoesNotContain("att1", r.Output);
    }

    [Fact]
    public async Task 附件读取_分页与关键词定位()
    {
        using var t = new TempDir(); using var db = new SqliteDb(Path.Combine(t.Path, "u.db"));
        var text = string.Join("\n", Enumerable.Range(1, 200).Select(i => $"第{i}行：内容{i}"));
        AttachmentTextStore.Put("11111111-1111-1111-1111-111111111111", "att9", text);
        var tool = Tool("read_attachment", _ => db);
        var r = await tool.ExecuteAsync(Args(("attachment_id", "att9"), ("query", "第150行")), Ctx(t, Conv1), default);
        Assert.True(r.IsSuccess);
        Assert.Contains("第150行", r.Output);

        var page = await tool.ExecuteAsync(Args(("attachment_id", "att9"), ("offset", 0), ("limit", 20)), Ctx(t, Conv1), default);
        Assert.True(page.IsSuccess);
        Assert.Contains("第1行", page.Output);
        Assert.Contains("还有内容", page.Output);
    }

    [Fact]
    public async Task 附件读取_缺附件返回失败()
    {
        using var t = new TempDir(); using var db = new SqliteDb(Path.Combine(t.Path, "u.db"));
        var tool = Tool("read_attachment", _ => db);
        var r = await tool.ExecuteAsync(Args(("attachment_id", "nope")), Ctx(t, Conv1), default);
        Assert.False(r.IsSuccess);
    }

    [Fact]
    public async Task 研究库_跨会话可检索()
    {
        using var t = new TempDir(); using var db = new SqliteDb(Path.Combine(t.Path, "u.db"));
        // projectId 为空 = 跨会话
        db.Index("research", "r1", "", "晶圆代工行业格局", "台积电扩产 先进制程 产能扩张");
        var tool = Tool("search_research", _ => db);
        var r = await tool.ExecuteAsync(Args(("query", "台积电")), Ctx(t, Conv2), default);
        Assert.True(r.IsSuccess);
        Assert.Contains("晶圆代工行业格局", r.Output);
    }

    [Fact]
    public async Task 研究库_未命中返回友好提示()
    {
        using var t = new TempDir(); using var db = new SqliteDb(Path.Combine(t.Path, "u.db"));
        var tool = Tool("search_research", _ => db);
        var r = await tool.ExecuteAsync(Args(("query", "不存在词")), Ctx(t, Conv1), default);
        Assert.True(r.IsSuccess);
        Assert.Contains("没有命中", r.Output);
    }

    // ===== 视觉模型请求体 =====

    static ModelRequest Req(ModelConfig m, params Attachment[] atts) => new()
    {
        Model = m,
        Messages = new[] { new ChatMessage(Role.User, "看看这张图") { Attachments = atts } },
    };

    [Fact]
    public void 视觉模型_图片走image_url与文本并列()
    {
        using var t = new TempDir();
        var png = MakePng(Path.Combine(t.Path, "v.png"), 32, 32);
        var m = new ModelConfig { Name = "v", Model = "gpt-vision", SupportsVision = true };
        var body = OpenAiGateway.BuildBody(Req(m, new Attachment("v.png", png, "image", "image/png", "图片附件", "a1")));
        var content = JsonNode.Parse(body)!["messages"]![0]!["content"]!.AsArray();
        // 文本与图片并列成 content 数组
        Assert.Contains(content, x => x!["type"]!.GetValue<string>() == "text" && x["text"]!.GetValue<string>().Contains("看看这张图"));
        var img = content.First(x => x!["type"]!.GetValue<string>() == "image_url");
        Assert.StartsWith("data:image/png;base64,", img["image_url"]!["url"]!.GetValue<string>());
    }

    [Fact]
    public void 非视觉模型_不产生image_url只给文本说明()
    {
        using var t = new TempDir();
        var png = MakePng(Path.Combine(t.Path, "v2.png"), 32, 32);
        var m = new ModelConfig { Name = "t", Model = "gpt-text", SupportsVision = false };
        var body = OpenAiGateway.BuildBody(Req(m, new Attachment("v2.png", png, "image", "image/png", "（图片附件：v2.png）", "a2")));
        var content = JsonNode.Parse(body)!["messages"]![0]!["content"]!;
        var text = content.GetValue<string>();
        Assert.Contains("图片附件", text);
        Assert.DoesNotContain("image_url", body);
        Assert.DoesNotContain("base64,", body);
    }

    [Fact]
    public void 视觉模型_无图片附件时仍是纯文本content()
    {
        var m = new ModelConfig { Name = "v", Model = "gpt-vision", SupportsVision = true };
        var body = OpenAiGateway.BuildBody(Req(m, new Attachment("a.txt", "x", "file", "text/plain", "正文", "a3")));
        var content = JsonNode.Parse(body)!["messages"]![0]!["content"]!;
        Assert.Contains("正文", content.GetValue<string>());
        Assert.DoesNotContain("image_url", body);
    }
}
