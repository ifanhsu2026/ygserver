using YGServer.Infrastructure;
using YGServer.Kernel;
using YGServer.Projects;

namespace YGServer.Host;

public sealed class ResourceCatalog : IResourceCatalog
{
    private readonly ProjectAccess _access;
    private readonly UserStores _users;
    private readonly SharedResearch _research;
    private readonly Func<bool> _sharedEnabled;

    public ResourceCatalog(ProjectAccess access, UserStores users, SharedResearch research, Func<bool>? sharedEnabled = null)
    {
        _access = access; _users = users; _research = research; _sharedEnabled = sharedEnabled ?? (() => true);
    }

    public ResourceSearchOutcome Search(string userId, string query, string? projectId, int limit)
    {
        query = (query ?? "").Trim();
        if (query.Length == 0) throw new ArgumentException("检索词不能为空");
        limit = Math.Clamp(limit, 1, 50);
        var items = new List<ResourceItem>();
        var failures = new List<ResourceFailure>();

        if (!string.IsNullOrWhiteSpace(projectId) && _access.Resolve(userId, projectId) == null)
            throw new NotFoundException("项目不存在");

        foreach (var (svc, project) in _access.ListVisible(userId))
        {
            if (!string.IsNullOrWhiteSpace(projectId) && project.Id != projectId) continue;
            if (_access.IsShared(project.Id) && !_sharedEnabled()) continue;
            try
            {
                if (Match(project.Name, project.CompanyName, project.Sector, query)) items.Add(Project(project, query));
                foreach (var hit in svc.Search(query, project.Id, limit)) items.Add(Hit(svc, project, hit));
                foreach (var capture in svc.WebCaptures(project.Id).Where(w => Match(w.Title, w.Url, w.Body, query)).Take(limit)) items.Add(WebCapture(project, capture, query));
                foreach (var report in svc.List<Report>(ProjectService.CReport, project.Id).Where(r => Match(r.Title, r.Content, r.Summary, query)).Take(limit)) items.Add(Report(project, report, query));
                if (_access.IsShared(project.Id))
                {
                    foreach (var thesis in _research.ListTheses(project.Id).Where(t => Match(t.Statement, t.CurrentJudgment, string.Join(' ', t.OpenQuestions), query)).Take(limit)) items.Add(Thesis(project, thesis, query));
                    foreach (var evidence in _research.ListEvidence(project.Id).Where(e => Match(e.Quote, e.DataPeriod, e.Url, query)).Take(limit)) items.Add(Evidence(project, evidence, query));
                }
            }
            catch (Exception e) { failures.Add(new ResourceFailure(project.Name, e.Message)); }
        }

        if (string.IsNullOrWhiteSpace(projectId))
        {
            try
            {
                foreach (var hit in _users.Text(userId).Query(query, null, null, limit))
                {
                    if (hit.Kind == "attachment") items.Add(Attachment(userId, hit.Id, hit.Title, hit.Snippet, query));
                    else if (hit.Kind == "research") items.Add(Research(hit, query));
                }
            }
            catch (Exception e) { failures.Add(new ResourceFailure("对话附件与研究索引", e.Message)); }
        }

        return new ResourceSearchOutcome(items.GroupBy(x => x.Ref).Select(g => g.First())
            .OrderByDescending(x => x.UpdatedAt ?? DateTimeOffset.MinValue).Take(limit).ToList(), failures,
            SuggestCard(userId, query, items));
    }

    /// <summary>
    /// 建卡建议（0.15.0）：检索词像一家公司、命中了**外部资料**、且本人项目里没有同名公司时给出建议。
    ///
    /// 三道闸缺一不可：
    /// ① 检索词像个**实体**（排除赛道词/行业词/纯数字 —— 那些不该开项目卡）；
    /// ② 命中了**非项目**资源（网页采集 / 对话附件 / 研究库）—— 说明确实查到了这家公司的东西，
    ///    而不是搜了个概念词；
    /// ③ 本人项目里**没有同名公司** —— 已有就不该再开一张卡，否则每次搜索都多一张噪声卡。
    /// </summary>
    private ResourceCardSuggestion? SuggestCard(string userId, string query, List<ResourceItem> items)
    {
        if (!ProjectFactsService.CouldBeCompany(query)) return null;
        // 只认**外部**资料命中：项目自身的命中说明这家公司已经在项目里了
        var hit = items.FirstOrDefault(i => i.Module != "project" && !string.IsNullOrWhiteSpace(i.Title));
        if (hit == null) return null;
        if (HasSameCompany(userId, query)) return null;
        var artifact = $"{hit.Module}·{hit.Title}";
        if (artifact.Length > 120) artifact = artifact[..120];
        var quote = (hit.Excerpt ?? "").Trim();
        if (quote.Length > 300) quote = quote[..300];
        return new ResourceCardSuggestion(query.Trim(), artifact, quote, hit.Ref);
    }

    /// <summary>本人可见的项目里是否已有同名公司（含共享项目，按同一口径比对）。</summary>
    private bool HasSameCompany(string userId, string company)
    {
        var n = ProjectFactsService.Norm(company);
        if (n.Length == 0) return false;
        return _access.ListVisible(userId).Any(p =>
            ProjectFactsService.Norm(p.Project.CompanyName) == n || ProjectFactsService.Norm(p.Project.Name) == n);
    }

    public ResourceItem? Read(string userId, string reference, int offset, int limit)
    {
        var parts = (reference ?? "").Split(':', 4);
        if (parts.Length != 4) throw new ArgumentException("资源引用格式无效");
        var (module, scope, type, id) = (parts[0], parts[1], parts[2], parts[3]);
        ResourceItem? item;
        if (module == "attachment") item = Attachment(userId, id, "", "", "");
        else if (module == "research") item = Research(new TextHit(type, id, scope, "", ""), "");
        else if (module == "project")
        {
            var svc = _access.Resolve(userId, scope);
            if (svc == null || (_access.IsShared(scope) && !_sharedEnabled())) return null;
            var project = svc.Require(scope);
            item = type switch
            {
                "project" => Project(project, ""),
                "material" => Material(svc, project, svc.FindMaterial(id), ""),
                "worklog" => WorkLog(project, svc.GetChild<WorkLog>(ProjectService.CWorkLog, scope, id), ""),
                "webcapture" => WebCapture(project, svc.FindWebCapture(id), ""),
                "report" => Report(project, svc.GetChild<Report>(ProjectService.CReport, scope, id), ""),
                "thesis" => Thesis(project, _research.GetThesis(scope, id), ""),
                "evidence" => Evidence(project, _research.ListEvidence(scope).FirstOrDefault(e => e.Id == id), ""),
                _ => throw new ArgumentException("不支持的资源类型"),
            };
        }
        else throw new ArgumentException("不支持的资源模块");

        if (item == null) return null;
        offset = Math.Clamp(offset, 0, item.Text.Length);
        limit = Math.Clamp(limit, 1, 12000);
        var count = Math.Min(limit, item.Text.Length - offset);
        var text = item.Text.Substring(offset, count);
        item.NextOffset = offset + count < item.Text.Length ? offset + count : -1;
        item.Excerpt = text;
        return item;
    }

    static bool Match(string? a, string? b, string? c, string q) =>
        (a ?? "").Contains(q, StringComparison.OrdinalIgnoreCase) ||
        (b ?? "").Contains(q, StringComparison.OrdinalIgnoreCase) ||
        (c ?? "").Contains(q, StringComparison.OrdinalIgnoreCase);

    static string Ref(string module, string scope, string type, string id) => $"{module}:{scope}:{type}:{id}";

    static ResourceItem Project(Project p, string q) => new()
    {
        Ref = Ref("project", p.Id, "project", p.Id), Module = "project", Type = "project", Id = p.Id,
        ProjectId = p.Id, ProjectName = p.Name, Title = $"{p.Name}（{p.CompanyName}）", Text = p.Description,
        Excerpt = ProjectService.RelevantExcerpt(p.Description ?? "", q, 500), DownloadUrl = $"/projects/{p.Id}",
        SourceStatus = p.Stage, Version = p.Version, UpdatedAt = p.UpdatedAt,
    };

    static ResourceItem Hit(ProjectService svc, Project p, TextHit hit) => hit.Kind switch
    {
        "material" => Material(svc, p, svc.FindMaterial(hit.Id), hit.Snippet),
        "worklog" => WorkLog(p, svc.GetChild<WorkLog>(ProjectService.CWorkLog, p.Id, hit.Id), hit.Snippet),
        _ => new ResourceItem
        {
            Ref = Ref("project", p.Id, hit.Kind, hit.Id), Module = "project", Type = hit.Kind, Id = hit.Id,
            ProjectId = p.Id, ProjectName = p.Name, Title = hit.Title, Text = hit.Snippet, Excerpt = hit.Snippet,
        },
    };

    static ResourceItem Material(ProjectService svc, Project p, Material? m, string q)
    {
        if (m == null) return null!;
        var text = svc.MaterialText(m.Id) ?? "";
        var locator = svc.MaterialFragments(m.Id).FirstOrDefault()?.Locator ?? "";
        return new ResourceItem
        {
            Ref = Ref("project", p.Id, "material", m.Id), Module = "project", Type = "material", Id = m.Id,
            ProjectId = p.Id, ProjectName = p.Name, Title = $"{m.Title}（v{m.DocVersion}）", Text = text,
            Excerpt = ProjectService.RelevantExcerpt(text, q, 600), DownloadUrl = $"/api/v1/projects/{p.Id}/materials/{m.Id}/download",
            Version = m.DocVersion, Locator = locator, LocatorKind = m.LocatorKind, SourceStatus = m.ExtractStatus, UpdatedAt = m.UpdatedAt,
        };
    }

    static ResourceItem WorkLog(Project p, WorkLog? log, string q)
    {
        if (log == null) return null!;
        return new ResourceItem
        {
            Ref = Ref("project", p.Id, "worklog", log.Id), Module = "project", Type = "worklog", Id = log.Id,
            ProjectId = p.Id, ProjectName = p.Name, Title = log.Title, Text = log.Content,
            Excerpt = ProjectService.RelevantExcerpt(log.Content, q, 600), SourceStatus = log.Source,
            Version = log.Version, UpdatedAt = log.UpdatedAt,
        };
    }

    static ResourceItem WebCapture(Project p, WebCapture? capture, string q)
    {
        if (capture == null) return null!;
        return new ResourceItem
        {
            Ref = Ref("project", p.Id, "webcapture", capture.Id), Module = "project", Type = "webcapture", Id = capture.Id,
            ProjectId = p.Id, ProjectName = p.Name, Title = capture.Title, Text = capture.Body,
            Excerpt = ProjectService.RelevantExcerpt(capture.Body, q, 600), DownloadUrl = capture.Url,
            Locator = $"web.{capture.Id}", SourceStatus = capture.ExcerptOnly ? "摘要，待核实" : capture.Status,
            UpdatedAt = DateTimeOffset.TryParse(capture.FetchedAt, out var at) ? at : null,
        };
    }

    static ResourceItem Report(Project p, Report? report, string q)
    {
        if (report == null) return null!;
        return new ResourceItem
        {
            Ref = Ref("project", p.Id, "report", report.Id), Module = "project", Type = "report", Id = report.Id,
            ProjectId = p.Id, ProjectName = p.Name, Title = report.Title, Text = report.Content,
            Excerpt = ProjectService.RelevantExcerpt(report.Content, q, 600), DownloadUrl = report.FileRef,
            SourceStatus = report.GeneratedBy, Version = report.Version, UpdatedAt = report.UpdatedAt,
        };
    }

    static ResourceItem Thesis(Project p, Thesis? thesis, string q)
    {
        if (thesis == null) return null!;
        var text = $"命题：{thesis.Statement}\n当前判断：{thesis.CurrentJudgment}\n待验证问题：{string.Join("；", thesis.OpenQuestions)}";
        return new ResourceItem
        {
            Ref = Ref("project", p.Id, "thesis", thesis.Id), Module = "project", Type = "thesis", Id = thesis.Id,
            ProjectId = p.Id, ProjectName = p.Name, Title = thesis.Statement, Text = text,
            Excerpt = ProjectService.RelevantExcerpt(text, q, 600), Version = thesis.Version,
            SourceStatus = thesis.Status, UpdatedAt = thesis.UpdatedAt,
        };
    }

    static ResourceItem Evidence(Project p, Evidence? evidence, string q)
    {
        if (evidence == null) return null!;
        return new ResourceItem
        {
            Ref = Ref("project", p.Id, "evidence", evidence.Id), Module = "project", Type = "evidence", Id = evidence.Id,
            ProjectId = p.Id, ProjectName = p.Name, Title = $"{(evidence.Direction == "support" ? "支持" : "反驳")}证据（{evidence.DataPeriod}）",
            Text = evidence.Quote, Excerpt = ProjectService.RelevantExcerpt(evidence.Quote, q, 600),
            DownloadUrl = evidence.Url, Version = evidence.MaterialVersion, Locator = evidence.Locator,
            SourceStatus = evidence.ReviewStatus, UpdatedAt = evidence.AddedAt,
        };
    }

    ResourceItem Attachment(string userId, string id, string title, string snippet, string q)
    {
        var att = _users.Docs(userId).Get<AttachmentDoc>("att", id);
        if (att == null) return new ResourceItem
        {
            Ref = Ref("attachment", att?.ConversationId ?? "", "attachment", id), Module = "attachment", Type = "attachment", Id = id,
            Title = title, Text = snippet, Excerpt = snippet, SourceStatus = "索引缺失",
        };
        return new ResourceItem
        {
            Ref = Ref("attachment", att.ConversationId, "attachment", att.Id), Module = "attachment", Type = "attachment", Id = att.Id,
            ProjectId = att.ConversationId, ProjectName = "对话附件", Title = att.FileName, Text = att.Text,
            Excerpt = ProjectService.RelevantExcerpt(att.Text, q, 600), DownloadUrl = $"/api/v1/attachments/{att.Id}/download",
            SourceStatus = att.ExtractStatus, UpdatedAt = null,
        };
    }

    static ResourceItem Research(TextHit hit, string q) => new()
    {
        Ref = Ref("research", hit.ProjectId, "research", hit.Id), Module = "research", Type = "research", Id = hit.Id,
        ProjectId = hit.ProjectId, ProjectName = "跨会话研究库", Title = hit.Title, Text = hit.Snippet,
        Excerpt = ProjectService.RelevantExcerpt(hit.Snippet, q, 600), SourceStatus = "研究索引摘要",
    };
}
