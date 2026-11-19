using System.Text.Json.Nodes;
using Xunit;
using YGServer.Infrastructure;
using YGServer.Kernel;

namespace YGServer.Tests;

/// <summary>
/// read_file 读到 PDF / 图片 / Office 文档时的行为：
/// 必须返回**抽取正文**（附件走 OCR），绝不把字节流喂给模型。
/// </summary>
public sealed class AttachmentReadTests
{
    sealed class FakeProvider(ExtractedText? result) : IExtractedTextProvider
    {
        public string? LastPath { get; private set; }
        public Task<ExtractedText?> TryExtractAsync(string userId, string workspaceRoot, string relativePath, CancellationToken ct)
        {
            LastPath = relativePath;
            return Task.FromResult(result);
        }
    }

    /// <summary>最小 IServiceProvider：只认一个服务。</summary>
    sealed class SingleServiceProvider(object service) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType.IsInstanceOfType(service) ? service : null;
    }

    static ITool ReadFileTool() => FileTools.Create().First(t => t.Name == "read_file");

    [Fact]
    public async Task 读PDF附件_返回抽取正文而不是二进制()
    {
        using var t = new TempDir();
        var dir = t.Sub("attachments/conv-1");
        File.WriteAllBytes(Path.Combine(dir, "att1.pdf"), new byte[] { 1, 2, 3, 4 });
        var provider = new FakeProvider(new ExtractedText("NASTACK 全球能源转型趋势下的新型钠电解决方案", "附件《BP》抽取正文"));
        var ctx = new ToolContext
        {
            UserId = "u1", WorkspaceRoot = t.Path, RunDir = t.Path,
            Services = new SingleServiceProvider(provider),
        };

        var res = await ReadFileTool().ExecuteAsync(new JsonObject { ["path"] = "attachments/conv-1/att1.pdf" }, ctx, default);

        Assert.True(res.IsSuccess, res.Output);
        Assert.Contains("NASTACK", res.Output);
        Assert.DoesNotContain("%PDF", res.Output);
        Assert.Equal("attachments/conv-1/att1.pdf", provider.LastPath);
    }

    [Fact]
    public async Task 读二进制抽不出正文_给明确错误而不是乱码()
    {
        using var t = new TempDir();
        var dir = t.Sub("attachments/conv-1");
        File.WriteAllBytes(Path.Combine(dir, "att1.pdf"), new byte[] { 1, 2, 3, 4 });
        var provider = new FakeProvider(new ExtractedText("", "附件《BP》抽取失败（failed）：没有可用正文"));
        var ctx = new ToolContext
        {
            UserId = "u1", WorkspaceRoot = t.Path, RunDir = t.Path,
            Services = new SingleServiceProvider(provider),
        };

        var res = await ReadFileTool().ExecuteAsync(new JsonObject { ["path"] = "attachments/conv-1/att1.pdf" }, ctx, default);

        Assert.False(res.IsSuccess);
        Assert.Equal("no_text_layer", res.ErrorCode);
        Assert.Contains("抽取失败", res.Output);
        Assert.DoesNotContain("%PDF", res.Output);
    }

    [Fact]
    public async Task 没有provider时二进制文件也给明确错误()
    {
        using var t = new TempDir();
        var dir = t.Sub("attachments/conv-1");
        File.WriteAllBytes(Path.Combine(dir, "att1.pdf"), new byte[] { 1, 2, 3, 4 });
        var ctx = new ToolContext { UserId = "u1", WorkspaceRoot = t.Path, RunDir = t.Path };

        var res = await ReadFileTool().ExecuteAsync(new JsonObject { ["path"] = "attachments/conv-1/att1.pdf" }, ctx, default);

        Assert.False(res.IsSuccess);
        Assert.Equal("not_text", res.ErrorCode);
    }

    [Fact]
    public async Task 读普通文本_行为不变且不分页截断()
    {
        using var t = new TempDir();
        File.WriteAllText(Path.Combine(t.Path, "a.md"), "# 标题\n正文内容");
        var ctx = new ToolContext { UserId = "u1", WorkspaceRoot = t.Path, RunDir = t.Path };

        var res = await ReadFileTool().ExecuteAsync(new JsonObject { ["path"] = "a.md" }, ctx, default);

        Assert.True(res.IsSuccess, res.Output);
        Assert.Contains("正文内容", res.Output);
    }

    [Fact]
    public async Task 读文本支持offset分页()
    {
        using var t = new TempDir();
        File.WriteAllText(Path.Combine(t.Path, "a.txt"), "0123456789");
        var ctx = new ToolContext { UserId = "u1", WorkspaceRoot = t.Path, RunDir = t.Path };

        var res = await ReadFileTool().ExecuteAsync(new JsonObject { ["path"] = "a.txt", ["offset"] = 3, ["limit"] = 4 }, ctx, default);

        Assert.True(res.IsSuccess, res.Output);
        Assert.StartsWith("3456", res.Output);
        Assert.Contains("offset=7", res.Output);
    }
}
