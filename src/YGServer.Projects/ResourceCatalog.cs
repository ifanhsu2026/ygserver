namespace YGServer.Projects;

public sealed class ResourceItem
{
    public string Ref { get; set; } = "";
    public string Module { get; set; } = "";
    public string Type { get; set; } = "";
    public string Id { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string ProjectName { get; set; } = "";
    public string Title { get; set; } = "";
    public string Text { get; set; } = "";
    public string Excerpt { get; set; } = "";
    public string DownloadUrl { get; set; } = "";
    public string Locator { get; set; } = "";
    public string LocatorKind { get; set; } = "";
    public int? Version { get; set; }
    public string SourceStatus { get; set; } = "";
    public DateTimeOffset? UpdatedAt { get; set; }
    public int NextOffset { get; set; }
}

public sealed record ResourceFailure(string Source, string Message);

/// <summary>
/// 建卡建议（0.15.0）：检索词像一家公司、且本人项目里**没有**同名公司时给出。
/// 前端据此自动开一张待确认的项目要素卡 —— 搜索公司之后不再需要手工誊台账。
/// </summary>
/// <param name="CompanyName">公司名（先取检索词，人可改）。</param>
/// <param name="SourceArtifact">出处：命中的资源类型与标题。</param>
/// <param name="SourceQuote">出处：命中片段原文（无出处不建卡）。</param>
/// <param name="SourceRef">命中资源的引用串（可回溯到具体位置）。</param>
public sealed record ResourceCardSuggestion(string CompanyName, string SourceArtifact, string SourceQuote, string SourceRef);

public sealed record ResourceSearchOutcome(IReadOnlyList<ResourceItem> Items, IReadOnlyList<ResourceFailure> Failures, ResourceCardSuggestion? CardSuggestion = null)
{
    public string Status => Items.Count > 0 ? Failures.Count > 0 ? "partial" : "success" : Failures.Count > 0 ? "failure" : "success";
}

public interface IResourceCatalog
{
    ResourceSearchOutcome Search(string userId, string query, string? projectId, int limit);
    ResourceItem? Read(string userId, string reference, int offset, int limit);
}
