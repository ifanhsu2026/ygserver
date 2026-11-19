using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace YGServer.Kernel;

public enum Role { System, User, Assistant, Tool }

public sealed record ToolCall(string Id, string Name, string Arguments);

public enum ToolStatus { Succeeded, Failed }

public sealed record ToolResult(string CallId, string Output, ToolStatus Status = ToolStatus.Succeeded,
    string? ErrorCode = null, string? OutputRef = null, string? ToolName = null)
{
    [JsonIgnore] public bool IsSuccess => Status == ToolStatus.Succeeded;
    public static ToolResult Ok(string output) => new("", output);
    public static ToolResult Fail(string output, string? code = null) => new("", output, ToolStatus.Failed, code);
}

public sealed record Attachment(string FileName, string Path, string Kind = "file", string? Mime = null, string? ExtractedText = null, string? Id = null);

public sealed record ChatMessage(Role Role, string Content)
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public IReadOnlyList<ToolCall>? ToolCalls { get; init; }
    public string? ToolCallId { get; init; }
    public string? ToolName { get; init; }
    public string? OutputRef { get; init; }
    public IReadOnlyList<Attachment>? Attachments { get; init; }
    public DateTimeOffset Ts { get; init; } = DateTimeOffset.UtcNow;
    public int? InputTokens { get; init; }
    public int? OutputTokens { get; init; }
    public static ChatMessage System(string c) => new(Role.System, c);
    public static ChatMessage User(string c) => new(Role.User, c);
    public static ChatMessage Assistant(string c) => new(Role.Assistant, c);
}

public sealed record TokenUsage(int Input, int Output, int? Cached = null)
{
    public static TokenUsage operator +(TokenUsage? a, TokenUsage b) =>
        a is null ? b : new(a.Input + b.Input, a.Output + b.Output,
            a.Cached is null && b.Cached is null ? null : (a.Cached ?? 0) + (b.Cached ?? 0));
}

public sealed class GenerationParams
{
    public double? Temperature { get; set; }
    public double? TopP { get; set; }
    public int? MaxTokens { get; set; }
    public string? ReasoningEffort { get; set; }
}

public sealed class ModelConfig
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Protocol { get; set; } = "openai";
    public string BaseUrl { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "";
    public int ContextWindow { get; set; } = 128_000;
    public int MaxOutput { get; set; } = 8_192;
    public bool SupportsTools { get; set; } = true;
    public bool SupportsVision { get; set; }
    public bool SupportsReasoning { get; set; }
    public int Concurrency { get; set; } = 4;
    public int TimeoutSec { get; set; } = 300;
    public Guid? FallbackModelId { get; set; }
    public bool Enabled { get; set; } = true;
    public bool IsDefault { get; set; }
    public Dictionary<string, string>? ExtraHeaders { get; set; }
    public JsonObject? ExtraBody { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public enum ModelBindingMode { Fixed, UserSelectable }

public sealed class AgentDefinition
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Avatar { get; set; } = "";
    public string Description { get; set; } = "";
    public string Kind { get; set; } = "llm";
    public bool IsMain { get; set; }
    /// all / users / hidden
    public string Visibility { get; set; } = "all";
    public List<Guid> VisibleToUsers { get; set; } = new();
    /// draft / published / disabled
    public string Status { get; set; } = "draft";
    /// <summary>自由文本性格（旧字段，保留兼容）。</summary>
    public string Soul { get; set; } = "";
    /// <summary>绑定的 Soul 库条目 id（同轴互斥：同一轴最多一条）。</summary>
    public List<string> SoulIds { get; set; } = new();
    public List<string> PersonaIds { get; set; } = new();
    public List<string> SkillIds { get; set; } = new();
    public List<string> StandardIds { get; set; } = new();
    public List<string> EnabledToolIds { get; set; } = new();
    /// <summary>启用按需工具模式：白名单内的工具分成「直调集」与「按需目录」，目录里的要先 load_tools 再 invoke_tool。</summary>
    public bool OnDemandTools { get; set; }
    /// <summary>验收标准（完成门影子模式逐条核对；只记录不拦截）。</summary>
    public List<string> AcceptanceCriteria { get; set; } = new();
    /// <summary>按需模式下额外保持直调的工具名（核心 10 工具与交付类工具始终直调）。</summary>
    public List<string> DirectToolIds { get; set; } = new();
    public ModelBindingMode BindingMode { get; set; } = ModelBindingMode.Fixed;
    public List<Guid> ModelIds { get; set; } = new();
    public Guid? DefaultModelId { get; set; }
    public GenerationParams Params { get; set; } = new();
    public int? MaxToolIterations { get; set; }
    public int? IdleTimeoutSec { get; set; }
    public int? LoopThreshold { get; set; }
    public bool ProjectAware { get; set; }
    public bool IsTemporary { get; set; }
    public Guid? CreatedByRunId { get; set; }
    /// <summary>预置来源键（预置 Agent 用；自建为 null）。</summary>
    public string? PresetKey { get; set; }
    /// <summary>已同步到的资源版本（预置 Agent 专用）：资源库升级时据此补齐新增绑定，不覆盖用户改过的内容。</summary>
    public string? PresetVersion { get; set; }
    public string? ExternalEndpoint { get; set; }
    public string? ExternalApiKey { get; set; }
    public string? ExternalModel { get; set; }
    public int Version { get; set; } = 1;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public string UpdatedBy { get; set; } = "system";
}

public enum RunStatus { Succeeded, Partial, Failed, Cancelled, Interrupted }

public sealed record RunEvent(string Type, object? Data = null);

/// <summary>模型调用失败分类。</summary>
public enum ErrorClass { Network, Timeout, RateLimit, Quota, Auth, Server, BadRequest, Idle, Parse, Disconnect, ContextExceeded, Other }

public sealed class ModelException : Exception
{
    public ErrorClass Class { get; }
    public bool Retryable { get; }
    public TimeSpan? RetryAfter { get; init; }
    public bool StreamStarted { get; init; }
    public TimeSpan Elapsed { get; init; }
    public string BodyDigest { get; init; } = "";
    public int? HttpStatus { get; init; }
    public ModelException(ErrorClass cls, string message, bool retryable, Exception? inner = null) : base(message, inner)
    { Class = cls; Retryable = retryable; }
}

public sealed class ToolSpec
{
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public JsonObject Schema { get; init; } = new();
}

public sealed class ModelRequest
{
    public required ModelConfig Model { get; init; }
    public required IReadOnlyList<ChatMessage> Messages { get; init; }
    public IReadOnlyList<ToolSpec> Tools { get; init; } = Array.Empty<ToolSpec>();
    public GenerationParams Params { get; init; } = new();
    public string SessionId { get; init; } = "";
    public bool DisableThinking { get; init; }
    public int IdleTimeoutSec { get; init; } = 180;
}

public sealed class StreamResult
{
    public string Content { get; set; } = "";
    public string Reasoning { get; set; } = "";
    public List<ToolCall> ToolCalls { get; set; } = new();
    public string? FinishReason { get; set; }
    public TokenUsage? Usage { get; set; }
    public string BodyDigest { get; set; } = "";
    public TimeSpan Elapsed { get; set; }
}
