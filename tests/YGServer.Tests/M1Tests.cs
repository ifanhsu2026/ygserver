using System.Text;
using YGServer.Infrastructure;
using YGServer.Kernel;

namespace YGServer.Tests;

/// <summary>M1 批次回归测试：搜索套件升级。</summary>
public sealed class M1Tests
{
    static M1Tests() { try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); } catch { } }

    /// <summary>按代码页取编码（gb2312 等需要 CodePages 提供程序）。</summary>
    static Encoding Cp(int cp) => Encoding.GetEncoding(cp);
    // ===== 免费通道：Bing HTML 解析 =====

    private const string BingHtml = """
        <html><body><ol id="b_results">
        <li class="b_algo"><h2><a href="https://example.com/a">晶圆代工行业格局</a></h2>
        <div class="b_caption"><p>全球晶圆代工市场规模与主要厂商份额概览。</p></div></li>
        <li class="b_algo"><h2><a href="https://news.example.org/b">台积电扩产最新进展</a></h2>
        <div class="b_caption"><p>先进制程产能扩张与资本开支计划。</p></div></li>
        </ol></body></html>
        """;

    [Fact]
    public void ParseBing_解析标题链接与摘要()
    {
        var hits = SearchEngine.ParseBing(BingHtml, 10);
        Assert.Equal(2, hits.Count);
        Assert.Equal("晶圆代工行业格局", hits[0].Title);
        Assert.Equal("https://example.com/a", hits[0].Url);
        Assert.Contains("晶圆代工", hits[0].Snippet);
        Assert.Equal("news.example.org", SearchEngine.DomainOf(hits[1].Url));
    }

    [Fact]
    public void ParseBing_去重与上限()
    {
        var dup = BingHtml + "\n<li class=\"b_algo\"><h2><a href=\"https://example.com/a\">重复</a></h2></li>";
        Assert.Equal(2, SearchEngine.ParseBing(dup, 10).Count);
        Assert.Single(SearchEngine.ParseBing(BingHtml, 1));
    }

    // ===== 编码嗅探 =====

    [Fact]
    public void TextDecoder_按meta_charset解码GB2312()
    {
        var body = Cp(936).GetBytes("<html><head><meta charset=\"gb2312\"></head><body>晶圆代工</body></html>");
        var text = TextDecoder.Decode(body, "text/html");
        Assert.Contains("晶圆代工", text);
        Assert.DoesNotContain("�", text);
    }

    [Fact]
    public void TextDecoder_按ContentType_charset解码()
    {
        var body = Cp(54936).GetBytes("中文内容");
        var text = TextDecoder.Decode(body, "text/html; charset=gb18030");
        Assert.Equal("中文内容", text);
    }

    [Fact]
    public void TextDecoder_无声明时UTF8优先且GB18030兜底()
    {
        var utf8 = Encoding.UTF8.GetBytes("中文 UTF-8");
        Assert.Equal("中文 UTF-8", TextDecoder.Decode(utf8, null));

        var gb = Cp(54936).GetBytes("中文 GBK");
        var decoded = TextDecoder.Decode(gb, null);
        Assert.False(string.IsNullOrWhiteSpace(decoded));
        Assert.DoesNotContain("�", decoded);
    }

    // ===== 配置与降级链 =====

    [Fact]
    public void SearchSettings_Providers_解析逗号降级链()
    {
        var s = new SearchSettings { Provider = "tavily, free" };
        Assert.Equal(new[] { "tavily", "free" }, s.Providers);
        Assert.Empty(new SearchSettings { Provider = "none" }.Providers.Where(p => p != "none"));
    }

    [Fact]
    public void ValidateBaseUrl_拒绝明文http外发密钥()
    {
        Assert.NotNull(SearchEngine.ValidateBaseUrl("http://evil.example.com"));
        Assert.NotNull(SearchEngine.ValidateBaseUrl("ftp://x"));
        Assert.Null(SearchEngine.ValidateBaseUrl("https://api.tavily.com"));
        Assert.Null(SearchEngine.ValidateBaseUrl("http://127.0.0.1:8080"));
        Assert.Null(SearchEngine.ValidateBaseUrl("http://localhost:9000"));
        Assert.Null(SearchEngine.ValidateBaseUrl(""));
    }

    // ===== 结果格式 =====

    [Fact]
    public void Format_统一编号标题域名与完整URL()
    {
        var hits = new List<SearchHit>
        {
            new("标题一", "https://www.example.com/p1", "摘要一"),
            new("标题二", "https://other.org/p2", new string('长', 300)),
        };
        var text = SearchEngine.Format(hits, null);
        Assert.Contains("1. **标题一** · `example.com`", text);
        Assert.Contains("   URL: https://www.example.com/p1", text);
        Assert.Contains("2. **标题二** · `other.org`", text);
        Assert.Contains("…", text); // 摘要截断到 180
    }

    [Fact]
    public void Format_AI摘要在末尾且标注仅供参考()
    {
        var text = SearchEngine.Format(new List<SearchHit> { new("t", "https://a.com", "s") }, "这是 AI 摘要");
        Assert.EndsWith("（仅供参考，勿直接引用）】这是 AI 摘要", text);
    }

    // ===== 诊断文案 =====

    [Fact]
    public void Describe_输出可定位原因而非原始异常()
    {
        Assert.Equal("请求超时（30 秒内未响应）", SearchEngine.Describe(new TaskCanceledException()));
        Assert.Contains("网络请求失败", SearchEngine.Describe(new HttpRequestException("boom")));
        Assert.Equal("服务返回的内容不是合法 JSON", SearchEngine.Describe(new System.Text.Json.JsonException()));
    }

    [Fact]
    public void StatusMessage_区分鉴权与限流()
    {
        Assert.Contains("401", SearchEngine.StatusMessage(System.Net.HttpStatusCode.Unauthorized, ""));
        Assert.Contains("403", SearchEngine.StatusMessage(System.Net.HttpStatusCode.Forbidden, ""));
        Assert.Contains("429", SearchEngine.StatusMessage(System.Net.HttpStatusCode.TooManyRequests, ""));
    }

    // ===== 未配置时的行为 =====

    [Fact]
    public async Task SearchAsync_未配置provider_提示可用免费通道()
    {
        var s = new SearchSettings { Provider = "none" };
        var ex = await Assert.ThrowsAsync<SearchProviderException>(() => SearchEngine.SearchAsync(s, "测试", CancellationToken.None));
        Assert.Contains("free", ex.Message);
    }
}
