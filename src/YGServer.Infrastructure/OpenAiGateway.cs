using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using YGServer.Kernel;

namespace YGServer.Infrastructure;

/// <summary>
/// OpenAI Chat Completions 兼容网关（含 opencode / opencodego 变体）。流式 SSE 解析、请求体键序稳定（保证前缀缓存可命中）、
/// 空转超时、错误分类。Anthropic 协议本版未实现。
/// </summary>
public sealed class OpenAiGateway : IModelGateway
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5), ConnectTimeout = TimeSpan.FromSeconds(20), AutomaticDecompression = DecompressionMethods.All,
    }) { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> Slots = new();
    private static readonly string ProductVersion = typeof(OpenAiGateway).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0] ?? "unknown";

    private static void AddClientIdentity(HttpRequestMessage req, string? protocol)
    {
        if (protocol == "opencodego") req.Headers.TryAddWithoutValidation("User-Agent", $"YGServer/{ProductVersion}");
    }

    /// <summary>
    /// 释放某个模型的并发槽位。
    /// Slots 是进程级静态字典：模型被删除后条目会一直留着，长期运行会持续增长（内存泄漏）。
    /// 模型删除入口在 Host 层（ApiAdmin 的 DELETE /models/{id}），由 Host 在删除后调用本方法。
    /// </summary>
    public static void ReleaseSlot(string modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return;
        if (Guid.TryParse(modelId, out var g)) ReleaseSlot(g);
    }

    /// <summary>同上，按模型 ID 的原始类型（Guid）释放。</summary>
    public static void ReleaseSlot(Guid modelId)
    {
        // 只移除不 Dispose：可能还有在途请求正持有它，Dispose 会让在途请求抛 ObjectDisposedException。
        Slots.TryRemove(modelId, out _);
    }

    public static string Endpoint(string baseUrl)
    {
        var b = baseUrl.Trim().TrimEnd('/');
        return b.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase) ? b : b + "/chat/completions";
    }

    public static JsonNode Canonical(JsonNode? n) => n switch
    {
        JsonObject o => new JsonObject(o.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => KeyValuePair.Create(kv.Key, kv.Value is null ? null : Canonical(kv.Value)))),
        JsonArray a => new JsonArray(a.Select(x => x is null ? null : Canonical(x)).ToArray()),
        null => JsonValue.Create((string?)null)!,
        _ => n.DeepClone(),
    };

    public static string BuildBody(ModelRequest r)
    {
        var m = r.Model;
        var body = new JsonObject { ["model"] = m.Model, ["messages"] = BuildMessages(r.Messages, m), ["stream"] = true, ["stream_options"] = new JsonObject { ["include_usage"] = true } };
        if (r.Tools.Count > 0 && m.SupportsTools)
            body["tools"] = new JsonArray(r.Tools.OrderBy(t => t.Name, StringComparer.Ordinal).Select(t => (JsonNode)new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = t.Name, ["description"] = t.Description, ["parameters"] = Canonical(t.Schema) },
            }).ToArray());
        if (r.Params.Temperature is double te) body["temperature"] = te;
        if (r.Params.TopP is double tp) body["top_p"] = tp;
        if (r.Params.MaxTokens is int mt) body["max_tokens"] = mt;
        if (m.SupportsReasoning)
        {
            var effort = r.DisableThinking ? "none" : r.Params.ReasoningEffort;
            if (!string.IsNullOrEmpty(effort)) body["reasoning_effort"] = effort;
        }
        if (m.ExtraBody != null) foreach (var kv in m.ExtraBody) body[kv.Key] = kv.Value?.DeepClone();
        return Canonical(body).ToJsonString();
    }

    private static JsonArray BuildMessages(IReadOnlyList<ChatMessage> ms, ModelConfig? model)
    {
        var arr = new JsonArray();
        foreach (var x in ms)
        {
            var o = new JsonObject();
            switch (x.Role)
            {
                case Role.System: o["role"] = "system"; o["content"] = x.Content; break;
                case Role.User:
                    o["role"] = "user";
                    var text = x.Content;
                    if (x.Attachments != null)
                        foreach (var a in x.Attachments.Where(a => !string.IsNullOrWhiteSpace(a.ExtractedText)))
                            text += $"\n\n[附件：{a.FileName}]\n{a.ExtractedText}";
                    // 视觉模型：图片走 image_url，与文本并列成 content 数组
                    if (model is { SupportsVision: true } && x.Attachments is { Count: > 0 })
                    {
                        var imgs = x.Attachments.Where(a => a.Kind == "image" && !string.IsNullOrEmpty(a.Path)).ToList();
                        var parts = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = text } };
                        var anyImage = false;
                        foreach (var a in imgs)
                        {
                            var uri = ImagePrep.DataUri(a.Path);
                            if (uri == null) continue;
                            parts.Add(new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = uri } });
                            anyImage = true;
                        }
                        if (anyImage) { o["content"] = parts; break; }
                    }
                    o["content"] = text; break;
                case Role.Assistant:
                    o["role"] = "assistant"; o["content"] = AgentRunner.StripThink(x.Content);
                    if (x.ToolCalls is { Count: > 0 })
                        o["tool_calls"] = new JsonArray(x.ToolCalls.Select(c => (JsonNode)new JsonObject
                        { ["id"] = c.Id, ["type"] = "function", ["function"] = new JsonObject { ["name"] = c.Name, ["arguments"] = string.IsNullOrWhiteSpace(c.Arguments) ? "{}" : c.Arguments } }).ToArray());
                    break;
                default: o["role"] = "tool"; o["tool_call_id"] = x.ToolCallId ?? ""; o["content"] = x.Content; break;
            }
            arr.Add(o);
        }
        return arr;
    }

    public async Task<StreamResult> StreamAsync(ModelRequest request, Action<string> onContent, Action<string> onReasoning, CancellationToken ct)
    {
        var model = request.Model;
        var body = BuildBody(request);
        var digest = TransportCircuitBreaker.Digest(body);
        var slot = Slots.GetOrAdd(model.Id, _ => new SemaphoreSlim(Math.Max(1, model.Concurrency)));
        await slot.WaitAsync(ct);
        var sw = Stopwatch.StartNew();
        var started = false;
        try
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var firstTokenSec = Math.Max(request.IdleTimeoutSec * 3, 120);
            idle.CancelAfter(TimeSpan.FromSeconds(Math.Min(model.TimeoutSec, firstTokenSec)));
            using var req = new HttpRequestMessage(HttpMethod.Post, Endpoint(model.BaseUrl)) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (!string.IsNullOrEmpty(model.ApiKey)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", model.ApiKey);
            if (model.Protocol is "opencode" or "opencodego") req.Headers.TryAddWithoutValidation("x-opencode-session", string.IsNullOrEmpty(request.SessionId) ? Guid.NewGuid().ToString() : request.SessionId);
            AddClientIdentity(req, model.Protocol);
            if (model.ExtraHeaders != null) foreach (var kv in model.ExtraHeaders) req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);

            HttpResponseMessage resp;
            try { resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, idle.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new ModelException(ErrorClass.Timeout, "模型连接超时", true) { Elapsed = sw.Elapsed, BodyDigest = digest }; }
            catch (HttpRequestException e) { throw new ModelException(ErrorClass.Network, "无法连接模型服务：" + e.Message, true, e) { Elapsed = sw.Elapsed, BodyDigest = digest }; }
            using (resp)
            {
                if (!resp.IsSuccessStatusCode) throw await MapHttpError(resp, sw.Elapsed, digest);
                started = true;
                var result = new StreamResult { BodyDigest = digest };
                var isJson = resp.Content.Headers.ContentType?.MediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true;
                await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                var partials = new SortedDictionary<int, (string id, string name, StringBuilder args)>();
                var content = new StringBuilder(); var reasoning = new StringBuilder();
                var gotDone = false; var gotAny = false; var raw = new StringBuilder();
                var idleSpan = TimeSpan.FromSeconds(Math.Max(5, request.IdleTimeoutSec));
                try
                {
                    while (true)
                    {
                        idle.CancelAfter(gotAny ? idleSpan : TimeSpan.FromSeconds(Math.Min(model.TimeoutSec, firstTokenSec)));
                        var line = await reader.ReadLineAsync(idle.Token);
                        if (line == null) break;
                        if (isJson) { raw.AppendLine(line); continue; }
                        if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                        var data = line[5..].Trim();
                        if (data.Length == 0) continue;
                        if (data == "[DONE]") { gotDone = true; break; }
                        gotAny = true;
                        ApplyChunk(data, result, content, reasoning, partials, onContent, onReasoning);
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                { throw new ModelException(ErrorClass.Idle, "模型响应空转超时", true) { StreamStarted = started, Elapsed = sw.Elapsed, BodyDigest = digest }; }
                catch (Exception e) when (e is IOException or HttpRequestException)
                { throw new ModelException(ErrorClass.Disconnect, "模型响应中途断开：" + e.Message, true, e) { StreamStarted = started, Elapsed = sw.Elapsed, BodyDigest = digest }; }

                if (isJson && raw.Length > 0) ApplyWhole(raw.ToString(), result, content, reasoning, partials, onContent);
                else if (!gotDone && result.FinishReason == null && gotAny)
                    throw new ModelException(ErrorClass.Disconnect, "模型响应中途断开（未收到结束标记）", true) { StreamStarted = started, Elapsed = sw.Elapsed, BodyDigest = digest };

                result.Content = content.ToString();
                result.Reasoning = reasoning.ToString();
                result.ToolCalls = partials.Values.Where(p => !string.IsNullOrEmpty(p.name))
                    .Select((p, i) => new ToolCall(string.IsNullOrEmpty(p.id) ? $"call_{Guid.NewGuid():N}"[..13] : p.id, p.name, p.args.ToString())).ToList();
                // 工具参数不完整（被截断）时不执行
                if (result.FinishReason == "length" && result.ToolCalls.Any(c => !IsJsonObject(c.Arguments)))
                    result.ToolCalls = new();
                result.Elapsed = sw.Elapsed;
                return result;
            }
        }
        finally { slot.Release(); }
    }

    private static bool IsJsonObject(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return true;
        try { return JsonNode.Parse(s) is JsonObject; } catch { return false; }
    }

    private static void ApplyChunk(string data, StreamResult result, StringBuilder content, StringBuilder reasoning,
        SortedDictionary<int, (string id, string name, StringBuilder args)> partials, Action<string> onContent, Action<string> onReasoning)
    {
        JsonNode? n;
        try { n = JsonNode.Parse(data); } catch (JsonException e) { throw new ModelException(ErrorClass.Parse, "响应解析失败：" + e.Message, false, e); }
        if (n?["error"] is JsonNode err)
            throw new ModelException(ErrorClass.Server, "模型返回错误：" + (err["message"]?.ToString() ?? err.ToString()), true);
        if (n?["usage"] is JsonObject u) result.Usage = ParseUsage(u);
        var choice = n?["choices"]?[0];
        if (choice == null) return;
        if (choice["finish_reason"] is JsonNode fr && fr.GetValueKind() == JsonValueKind.String) result.FinishReason = fr.GetValue<string>();
        var delta = choice["delta"];
        if (delta == null) return;
        if (delta["content"] is JsonValue cv && cv.TryGetValue<string>(out var c) && c.Length > 0) { content.Append(c); onContent(c); }
        var rs = delta["reasoning_content"] ?? delta["reasoning"];
        if (rs is JsonValue rv && rv.TryGetValue<string>(out var rt) && rt.Length > 0) { reasoning.Append(rt); onReasoning(rt); }
        if (delta["tool_calls"] is JsonArray tcs)
            foreach (var tc in tcs)
            {
                var idx = tc?["index"]?.GetValue<int>() ?? 0;
                if (!partials.TryGetValue(idx, out var p)) p = ("", "", new StringBuilder());
                var id = tc?["id"]?.GetValue<string>(); var nm = tc?["function"]?["name"]?.GetValue<string>(); var ar = tc?["function"]?["arguments"]?.GetValue<string>();
                partials[idx] = (string.IsNullOrEmpty(id) ? p.id : id, nm != null && p.name.Length == 0 ? nm : p.name, ar != null ? p.args.Append(ar) : p.args);
            }
    }

    private static void ApplyWhole(string json, StreamResult result, StringBuilder content, StringBuilder reasoning,
        SortedDictionary<int, (string id, string name, StringBuilder args)> partials, Action<string> onContent)
    {
        var n = JsonNode.Parse(json);
        if (n?["usage"] is JsonObject u) result.Usage = ParseUsage(u);
        var ch = n?["choices"]?[0]; var msg = ch?["message"];
        result.FinishReason = ch?["finish_reason"]?.GetValue<string>();
        var c = msg?["content"]?.GetValue<string>() ?? "";
        if (c.Length > 0) { content.Append(c); onContent(c); }
        reasoning.Append((msg?["reasoning_content"] ?? msg?["reasoning"])?.ToString() ?? "");
        if (msg?["tool_calls"] is JsonArray tcs)
            for (var i = 0; i < tcs.Count; i++)
                partials[i] = (tcs[i]?["id"]?.GetValue<string>() ?? "", tcs[i]?["function"]?["name"]?.GetValue<string>() ?? "", new StringBuilder(tcs[i]?["function"]?["arguments"]?.GetValue<string>() ?? ""));
    }

    private static TokenUsage ParseUsage(JsonObject u)
    {
        int I(JsonNode? x) => x is JsonValue v && v.TryGetValue<int>(out var i) ? i : 0;
        int? cached = u["prompt_tokens_details"]?["cached_tokens"] is JsonNode cn ? I(cn) : (u["prompt_cache_hit_tokens"] is JsonNode c2 ? I(c2) : null);
        return new TokenUsage(I(u["prompt_tokens"]), I(u["completion_tokens"]), cached);
    }

    private static async Task<ModelException> MapHttpError(HttpResponseMessage resp, TimeSpan elapsed, string digest)
    {
        string text; try { text = await resp.Content.ReadAsStringAsync(); } catch { text = ""; }
        var status = (int)resp.StatusCode;
        TimeSpan? retryAfter = null;
        if (resp.Headers.RetryAfter is { } ra)
            retryAfter = ra.Delta ?? (ra.Date is { } d ? d - DateTimeOffset.UtcNow : null);
        if (retryAfter is { } t) retryAfter = t > TimeSpan.FromSeconds(120) ? TimeSpan.FromSeconds(120) : (t < TimeSpan.Zero ? TimeSpan.Zero : t);
        // 响应体只用于分类判断，绝不拼进异常消息：它会进运行记录，可能包含账号、提示词甚至密钥。
        var lower = text.ToLowerInvariant();
        ModelException Make(ErrorClass c, bool retry, string msg) => new(c, msg, retry) { HttpStatus = status, RetryAfter = retryAfter, Elapsed = elapsed, BodyDigest = digest };
        return status switch
        {
            401 or 403 => Make(ErrorClass.Auth, false, $"模型鉴权失败（HTTP {status}），请联系管理员检查密钥"),
            429 when lower.Contains("quota") || lower.Contains("insufficient") || lower.Contains("balance") || lower.Contains("余额") || lower.Contains("额度")
                => Make(ErrorClass.Quota, false, $"模型额度或余额已耗尽（HTTP {status}）"),
            429 => Make(ErrorClass.RateLimit, true, "模型限流（HTTP 429）"),
            >= 500 => Make(ErrorClass.Server, true, $"模型服务错误（HTTP {status}）"),
            400 when lower.Contains("context") && (lower.Contains("length") || lower.Contains("exceed") || lower.Contains("maximum")) => Make(ErrorClass.ContextExceeded, false, "上下文超出模型窗口"),
            _ => Make(ErrorClass.BadRequest, false, $"模型请求被拒绝（HTTP {status}）"),
        };
    }

    /// <summary>管理端“测试连接”：分项报告连通性/鉴权/模型/流式/工具调用。</summary>
    public static async Task<List<(string item, bool ok, string detail)>> TestAsync(ModelConfig m, CancellationToken ct)
    {
        var report = new List<(string, bool, string)>();
        var gw = new OpenAiGateway();
        try
        {
            var r = await gw.StreamAsync(new ModelRequest { Model = m, Messages = new[] { ChatMessage.User("回复“ok”两个字母即可。") }, Params = new GenerationParams { MaxTokens = 32 }, IdleTimeoutSec = 30 }, _ => { }, _ => { }, ct);
            report.Add(("连通性/鉴权/模型/流式", true, $"成功，耗时 {r.Elapsed.TotalMilliseconds:0}ms，回复：{PromptAssembler.Trim(r.Content.Trim(), 40)}"));
        }
        catch (ModelException e) { report.Add(("连通性/鉴权/模型/流式", false, $"{e.Class}：{e.Message}")); return report; }
        if (m.SupportsTools)
        {
            try
            {
                var spec = new ToolSpec { Name = "ping", Description = "必须调用此工具以回应用户", Schema = ToolArgs.Schema(new[] { "x" }, ("x", "string", "任意字符串")) };
                var r = await gw.StreamAsync(new ModelRequest { Model = m, Messages = new[] { ChatMessage.User("请调用 ping 工具，参数 x 设为 1。") }, Tools = new[] { spec }, Params = new GenerationParams { MaxTokens = 128 }, IdleTimeoutSec = 30 }, _ => { }, _ => { }, ct);
                report.Add(("工具调用", r.ToolCalls.Count > 0, r.ToolCalls.Count > 0 ? "模型返回了工具调用" : "模型没有发起工具调用（可能不支持）"));
            }
            catch (ModelException e) { report.Add(("工具调用", false, $"{e.Class}：{e.Message}")); }
        }
        return report;
    }

    public static async Task<List<string>> ListModelsAsync(string baseUrl, string apiKey, string? protocol, CancellationToken ct)
    {
        var url = baseUrl.Trim().TrimEnd('/');
        if (url.EndsWith("/chat/completions")) url = url[..^"/chat/completions".Length];
        using var req = new HttpRequestMessage(HttpMethod.Get, url + "/models");
        if (!string.IsNullOrEmpty(apiKey)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        AddClientIdentity(req, protocol);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct); cts.CancelAfter(TimeSpan.FromSeconds(20));
        using var resp = await Http.SendAsync(req, cts.Token);
        resp.EnsureSuccessStatusCode();
        var n = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct));
        return (n?["data"] as JsonArray)?.Select(x => x?["id"]?.GetValue<string>() ?? "").Where(x => x.Length > 0).OrderBy(x => x).ToList() ?? new();
    }
}
