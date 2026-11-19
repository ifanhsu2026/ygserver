using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using YGServer.Infrastructure;
using YGServer.Kernel;

namespace YGServer.Tests;

public sealed class OpenCodeGoTests
{
    [Fact]
    public async Task StreamAsync_SendsGoHeadersAndParsesSse()
    {
        const string sse = """
data: {"choices":[{"delta":{"content":"ok"},"finish_reason":"stop"}]}

data: [DONE]

""";
        using var upstream = new FakeUpstream(sse, "text/event-stream");
        var model = new ModelConfig
        {
            Name = "OpenCode Go",
            Protocol = "opencodego",
            BaseUrl = upstream.BaseUrl,
            ApiKey = "test-key",
            Model = "deepseek-v4.1-flash",
            TimeoutSec = 10,
        };
        var request = new ModelRequest
        {
            Model = model,
            Messages = new[] { ChatMessage.User("回复 ok") },
            SessionId = "conversation-42",
            IdleTimeoutSec = 5,
        };

        var result = await new OpenAiGateway().StreamAsync(request, _ => { }, _ => { }, CancellationToken.None);
        var seen = await upstream.Request.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("ok", result.Content);
        Assert.Equal("stop", result.FinishReason);
        Assert.Equal("/inference/go/openai/v1/chat/completions", seen.Path);
        Assert.Equal("conversation-42", seen.SessionId);
        Assert.StartsWith("YGServer/", seen.UserAgent);
        Assert.Equal("Bearer test-key", seen.Authorization);
        var body = JsonNode.Parse(seen.Body)!;
        Assert.Equal("deepseek-v4.1-flash", body["model"]!.GetValue<string>());
        Assert.True(body["stream"]!.GetValue<bool>());
    }

    [Fact]
    public async Task ListModelsAsync_UsesOpenAiBaseAndSendsClientIdentity()
    {
        using var upstream = new FakeUpstream("{\"data\":[{\"id\":\"glm-5.3\"},{\"id\":\"deepseek-v4.1-flash\"}]}", "application/json");

        var models = await OpenAiGateway.ListModelsAsync(upstream.BaseUrl + "/chat/completions", "", "opencodego", CancellationToken.None);
        var seen = await upstream.Request.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(new[] { "deepseek-v4.1-flash", "glm-5.3" }, models);
        Assert.Equal("/inference/go/openai/v1/models", seen.Path);
        Assert.StartsWith("YGServer/", seen.UserAgent);
        Assert.Null(seen.SessionId);
    }

    private sealed record ObservedRequest(string Path, string? SessionId, string? UserAgent, string? Authorization, string Body);

    private sealed class FakeUpstream : IDisposable
    {
        private readonly HttpListener _listener = new();

        public FakeUpstream(string responseBody, string contentType)
        {
            var tcp = new TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            var port = ((IPEndPoint)tcp.LocalEndpoint).Port;
            tcp.Stop();
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            BaseUrl = $"http://127.0.0.1:{port}/inference/go/openai/v1";
            Request = CaptureAsync(responseBody, contentType);
        }

        public string BaseUrl { get; }
        public Task<ObservedRequest> Request { get; }

        private async Task<ObservedRequest> CaptureAsync(string responseBody, string contentType)
        {
            var ctx = await _listener.GetContextAsync();
            using var reader = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding);
            var observed = new ObservedRequest(
                ctx.Request.Url?.AbsolutePath ?? "",
                ctx.Request.Headers["x-opencode-session"],
                ctx.Request.UserAgent,
                ctx.Request.Headers["Authorization"],
                await reader.ReadToEndAsync());
            var bytes = Encoding.UTF8.GetBytes(responseBody);
            ctx.Response.ContentType = contentType;
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes);
            ctx.Response.Close();
            return observed;
        }

        public void Dispose() => _listener.Close();
    }
}
