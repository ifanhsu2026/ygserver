using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using YGServer.Kernel;

namespace YGServer.Launcher;

/// <summary>
/// 桌面可视化管理端的本机管理 API 客户端：
/// 通过 127.0.0.1 + X-YG-Control 令牌直接与本机 YGServer.Host 的 /api/v1/admin/** 通信，
/// 与网页管理界面共用完全一致的校验、存储、实时热更新与审计留痕。
/// </summary>
public sealed class AdminApiClient
{
    private readonly LauncherOps _ops;

    public AdminApiClient(LauncherOps ops)
    {
        _ops = ops;
    }

    public async Task<JsonNode?> GetAsync(string path, CancellationToken ct = default) =>
        await SendAsync(HttpMethod.Get, path, null, ct);

    public async Task<JsonNode?> PostAsync(string path, object? body = null, CancellationToken ct = default) =>
        await SendAsync(HttpMethod.Post, path, body ?? new { }, ct);

    public async Task<JsonNode?> PutAsync(string path, object body, CancellationToken ct = default) =>
        await SendAsync(HttpMethod.Put, path, body, ct);

    public async Task<JsonNode?> PatchAsync(string path, object body, CancellationToken ct = default) =>
        await SendAsync(HttpMethod.Patch, path, body, ct);

    public async Task<JsonNode?> DeleteAsync(string path, CancellationToken ct = default) =>
        await SendAsync(HttpMethod.Delete, path, null, ct);

    private async Task<JsonNode?> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var http = _ops.CreateControlHttpClient(TimeSpan.FromSeconds(60));
        var url = _ops.BaseUrl() + "/api/v1" + (path.StartsWith('/') ? path : "/" + path);
        using var req = new HttpRequestMessage(method, url);
        if (body != null)
        {
            var json = body is JsonNode node
                ? node.ToJsonString(new JsonSerializerOptions { WriteIndented = false })
                : JsonSerializer.Serialize(body, Json.Options);
            req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        HttpResponseMessage resp;
        try
        {
            resp = await http.SendAsync(req, ct);
        }
        catch (Exception e)
        {
            throw new InvalidOperationException($"无法连接到本机服务（{_ops.BaseUrl()}）。请点击顶部“▶ 一键启动服务”后再操作。（{e.Message}）");
        }

        using (resp)
        {
            var text = await resp.Content.ReadAsStringAsync(ct);
            JsonNode? parsed = null;
            if (!string.IsNullOrWhiteSpace(text))
            {
                try { parsed = JsonNode.Parse(text); } catch { }
            }

            if (!resp.IsSuccessStatusCode)
            {
                var msg = parsed?["message"]?.GetValue<string>()
                    ?? (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized || resp.StatusCode == System.Net.HttpStatusCode.Forbidden
                        ? "本机控制令牌未匹配（若服务由其它管理员账户启动，请以管理员身份运行 YGServer.exe，或点击重启服务刷新令牌）"
                        : $"请求失败（HTTP {(int)resp.StatusCode}）：{text}");
                throw new InvalidOperationException(msg);
            }
            return parsed;
        }
    }
}
