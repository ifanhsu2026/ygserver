using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Features;
using YGServer.Infrastructure;
using YGServer.Kernel;
using YGServer.Projects;

namespace YGServer.Host;

public static partial class Api
{
    static object AgentCard(AgentDefinition a, ModelCatalog models) => new
    {
        id = a.Id, name = a.Name, avatar = a.Avatar, description = a.Description, isMain = a.IsMain, projectAware = a.ProjectAware,
        bindingMode = a.BindingMode, defaultModelId = a.DefaultModelId,
        models = a.BindingMode == ModelBindingMode.UserSelectable ? a.ModelIds.Select(models.Raw).Where(m => m is { Enabled: true }).Select(m => new { id = m!.Id, name = m.Name }).ToList() : null,
    };

    static object ConvDto(Conversation c) => new { id = c.Id, agentId = c.AgentId, agentVersion = c.AgentVersion, projectId = c.ProjectId, title = c.Title, pinned = c.Pinned, customPrompt = c.CustomPrompt, modelId = c.ModelId, createdAt = c.CreatedAt, lastActiveAt = c.LastActiveAt };

    static object MsgDto(ChatMessage m) => new
    {
        id = m.Id, role = m.Role, content = m.Content, toolCalls = m.ToolCalls, toolCallId = m.ToolCallId, toolName = m.ToolName, outputRef = m.OutputRef,
        attachments = m.Attachments?.Select(a => new { a.Id, a.FileName, a.Kind, a.Mime, size = a.ExtractedText?.Length ?? 0 }), ts = m.Ts, inputTokens = m.InputTokens, outputTokens = m.OutputTokens,
    };

    static object RunDto(RunRecord r) => new
    {
        id = r.Id, conversationId = r.ConversationId, agentId = r.AgentId, agentVersion = r.AgentVersion, modelId = r.ModelId, status = r.Status, startedAt = r.StartedAt, endedAt = r.EndedAt,
        inputTokens = r.InputTokens, outputTokens = r.OutputTokens, cachedTokens = r.CachedTokens, errorClass = r.ErrorClass, error = r.ErrorMessage, checkpoint = r.Checkpoint,
        artifacts = Deliverables.Filter(r.Artifacts), resumedFrom = r.ResumedFrom, metrics = r.Metrics,
        acceptanceStatus = r.AcceptanceStatus, completionLevel = r.CompletionLevel, acceptanceIssues = r.AcceptanceIssues,
    };

    static long DirSize(string dir) { try { return Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) : 0; } catch { return 0; } }

    /// <summary>
    /// 取运行管理器，并把项目授权入口补齐。
    /// 宿主若已在启动时把 ProjectAccess 注进 RunManager，这里就是空操作；
    /// 否则在这里兜底，保证「入队前校验项目访问权」不会因为装配顺序而漏掉。
    /// </summary>
    static RunManager RM(HttpContext c)
    {
        var rm = c.Svc<RunManager>();
        rm.Access ??= c.Svc<ProjectAccess>();
        return rm;
    }

    static object AttDto(AttachmentDoc a) => new
    {
        a.Id, a.FileName, a.Size, a.Mime, a.ExtractStatus,
        chars = a.Text?.Length ?? 0,
        downloadUrl = $"/api/v1/attachments/{a.Id}/download",
    };

    /// <summary>定位附件文件：新路径（工作区 files\attachments）与旧路径（attachments\）都兼容，且必须留在用户根目录内。</summary>
    static string? ResolveAttachmentPath(HttpContext c, AttachmentDoc att)
    {
        var root = Path.GetFullPath(c.Svc<UserStores>().UserRoot(U(c).Id)).TrimEnd(Path.DirectorySeparatorChar);
        var file = Path.GetFileName(att.Path);
        var candidates = new[]
        {
            att.Path,
            Path.Combine(root, "files", "attachments", att.ConversationId, file),
            Path.Combine(root, "attachments", att.ConversationId, file),
        };
        foreach (var p in candidates)
        {
            if (string.IsNullOrEmpty(p)) continue;
            string full;
            try { full = Path.GetFullPath(p); } catch { continue; }
            if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
            if (File.Exists(full)) return full;
        }
        return null;
    }

    static string? CheckQuota(HttpContext c, long incoming)
    {
        var sys = c.Svc<SystemStore>(); var st = sys.Settings(); var u = U(c);
        if (incoming > st.MaxFileBytes) return $"文件超过单文件上限 {st.MaxFileBytes / 1024 / 1024} MB";
        var quota = u.QuotaBytes > 0 ? u.QuotaBytes : st.DefaultQuotaBytes;
        var root = c.Svc<UserStores>().UserRoot(u.Id);
        var used = new[] { "files", "materials", "attachments" }.Sum(d => DirSize(Path.Combine(root, d)));
        return used + incoming > quota ? "磁盘配额不足" : null;
    }

    static void MapChat(RouteGroupBuilder g, ServerPaths paths)
    {
        g.MapGet("/agents", (HttpContext c) => Results.Ok(c.Svc<AgentCatalog>().VisibleTo(U(c)).Select(a => AgentCard(a, c.Svc<ModelCatalog>()))));

        g.MapGet("/conversations", (HttpContext c, string? projectId) => Results.Ok(c.Svc<ConversationService>().List(U(c).Id).Where(x => projectId == null || x.ProjectId == projectId).Select(ConvDto)));
        g.MapPost("/conversations", (HttpContext c, ConvBody b) =>
        {
            var u = U(c); var agents = c.Svc<AgentCatalog>();
            var agent = b.AgentId is Guid id ? agents.Get(id) : agents.VisibleTo(u).FirstOrDefault();
            if (agent == null || !agents.VisibleTo(u).Any(a => a.Id == agent.Id)) return Err(404, "not_found", "Agent 不存在或不可用");
            // 项目可见性只认 ProjectAccess：共享项目要求有效成员，个人项目只对本人可见。
            // 不可见一律 404，不透露项目是否存在，也防止把自己的会话挂到别人的共享项目上。
            if (!string.IsNullOrEmpty(b.ProjectId) && c.Svc<ProjectAccess>().Resolve(u.Id, b.ProjectId) == null) return Err(404, "not_found", "项目不存在或无权访问");
            var conv = new Conversation { AgentId = agent.Id, AgentVersion = agent.Version, ProjectId = b.ProjectId, Title = b.Title ?? "", ManualTitle = !string.IsNullOrWhiteSpace(b.Title), CustomPrompt = b.CustomPrompt, ModelId = b.ModelId };
            c.Svc<ConversationService>().Save(u.Id, conv);
            u.LastAgentId = agent.Id.ToString(); c.Svc<SystemStore>().SaveUser(u);
            return Results.Ok(ConvDto(conv));
        });
        g.MapGet("/conversations/{id}", (HttpContext c, string id) => c.Svc<ConversationService>().Get(U(c).Id, id) is { } conv ? Results.Ok(ConvDto(conv)) : Err(404, "not_found", "对话不存在"));
        g.MapPatch("/conversations/{id}", (HttpContext c, string id, JsonObject b) =>
        {
            var svc = c.Svc<ConversationService>(); var conv = svc.Get(U(c).Id, id); if (conv == null) return Err(404, "not_found", "对话不存在");
            if (b.ContainsKey("title")) { conv.Title = ToolArgs.Str(b, "title"); conv.ManualTitle = conv.Title.Length > 0; }
            if (b.ContainsKey("pinned")) conv.Pinned = ToolArgs.Bool(b, "pinned", false);
            if (b.ContainsKey("customPrompt")) conv.CustomPrompt = ToolArgs.Str(b, "customPrompt");
            if (b.ContainsKey("projectId"))
            {
                var pid = ToolArgs.Str(b, "projectId");
                // 改挂项目同样要过授权：成员被撤销后不能再把会话挂回共享项目
                if (pid.Length > 0 && c.Svc<ProjectAccess>().Resolve(U(c).Id, pid) == null) return Err(404, "not_found", "项目不存在或无权访问");
                conv.ProjectId = pid.Length == 0 ? null : pid;
            }
            if (b.ContainsKey("modelId")) conv.ModelId = Guid.TryParse(ToolArgs.Str(b, "modelId"), out var mid) ? mid : null;
            svc.Save(U(c).Id, conv); return Results.Ok(ConvDto(conv));
        });
        g.MapDelete("/conversations/{id}", (HttpContext c, string id) =>
        {
            var svc = c.Svc<ConversationService>(); if (svc.Get(U(c).Id, id) == null) return Err(404, "not_found", "对话不存在");
            if (c.Svc<RunManager>().LiveRuns.Any(h => h.UserId == U(c).Id && h.ConversationId == id)) return Err(409, "busy", "对话中有正在运行的任务，请先停止");
            svc.Delete(U(c).Id, id); return Results.Ok(new { ok = true });
        });
        g.MapGet("/conversations/{id}/messages", (HttpContext c, string id) =>
        {
            var svc = c.Svc<ConversationService>(); if (svc.Get(U(c).Id, id) == null) return Err(404, "not_found", "对话不存在");
            return Results.Ok(svc.Messages(U(c).Id, id).TakeLast(1000).Select(MsgDto));
        });
        g.MapGet("/conversations/{id}/runs", (HttpContext c, string id) =>
        {
            var svc = c.Svc<ConversationService>(); if (svc.Get(U(c).Id, id) == null) return Err(404, "not_found", "对话不存在");
            return Results.Ok(svc.Runs(U(c).Id, id).Select(RunDto));
        });

        // ---- 附件 ----
        g.MapPost("/conversations/{id}/attachments", async (HttpContext c, string id) =>
        {
            var u = U(c); var conv = c.Svc<ConversationService>().Get(u.Id, id); if (conv == null) return Err(404, "not_found", "对话不存在");
            if (!c.Request.HasFormContentType) return Err(400, "bad_request", "需要 multipart/form-data");
            var form = await c.Request.ReadFormAsync(c.RequestAborted);
            var file = form.Files.FirstOrDefault(); if (file == null) return Err(400, "bad_request", "没有文件");
            if (file.Length == 0) return Err(400, "bad_request", "文件为空");
            if (CheckQuota(c, file.Length) is { } qe) return Err(413, "quota", qe);
            var users = c.Svc<UserStores>();
            // 附件落进工作区 files\attachments\<convId>\：这样 /files/download 能直接取到，前端也有下载入口
            var dir = Path.Combine(users.UserRoot(u.Id), "files", "attachments", id); Directory.CreateDirectory(dir);
            var attId = Guid.NewGuid().ToString("N"); var name = Path.GetFileName(file.FileName);
            var path = Path.Combine(dir, attId + Path.GetExtension(name));
            await using (var fs = File.Create(path)) await file.CopyToAsync(fs, c.RequestAborted);

            // 图片：归一化（转 PNG + 降采样），扩展名与字节必须一致，否则视觉模型会收到坏图
            var kind = "file"; var mime = file.ContentType; string? imagePath = null; var imgNote = ""; var iw = 0; var ih = 0;
            if (ImagePrep.IsImage(name))
            {
                kind = "image";
                var norm = ImagePrep.Normalize(path, name, dir, attId);
                imgNote = norm.Note; iw = norm.Width; ih = norm.Height;
                if (norm.Path != null) { imagePath = norm.Path; mime = "image/png"; }
                else mime = ImagePrep.MimeOf(path);
            }

            var ex = await c.Svc<IMaterialExtractor>().ExtractAsync(path, name, c.RequestAborted);
            var status = ex.Status; var text = ex.Text;
            if (kind == "image" && text.Length == 0)
            {
                // 图片没有文本层：给非视觉模型一段「有这张图」的说明，而不是让它以为看过图
                text = ImagePrep.DescribeForTextOnly(name, iw, ih, file.Length, imgNote);
                status = "image";
            }
            if (text.Length > 200_000) text = text[..200_000] + "\n…（附件文本过长已截断）";
            var att = new AttachmentDoc { Id = attId, ConversationId = id, FileName = name, Path = path, Size = file.Length, Mime = mime, ExtractStatus = status, Text = text, Kind = kind, ImagePath = imagePath };
            users.Docs(u.Id).Put("att", attId, att, id);
            // 索引附件文本，供 search_attachments 按内容检索
            if (kind != "image" && text.Length > 0) users.Text(u.Id).Index("attachment", attId, id, name, text);
            if (text.Length > 0) AttachmentTextStore.Put(u.Id, attId, text);
            return Results.Ok(new { id = attId, fileName = name, size = file.Length, mime = mime, extractStatus = status, chars = text.Length, kind, downloadUrl = $"/api/v1/attachments/{attId}/download" });
        });

        // 附件列表
        g.MapGet("/conversations/{id}/attachments", (HttpContext c, string id) =>
        {
            var u = U(c); var conv = c.Svc<ConversationService>().Get(u.Id, id); if (conv == null) return Err(404, "not_found", "对话不存在");
            var docs = c.Svc<UserStores>().Docs(u.Id);
            return Results.Ok(docs.List<AttachmentDoc>("att", id).Select(AttDto).ToList());
        });

        // 附件下载
        g.MapGet("/attachments/{aid}/download", (HttpContext c, string aid) =>
        {
            var u = U(c); var docs = c.Svc<UserStores>().Docs(u.Id);
            var att = docs.Get<AttachmentDoc>("att", aid); if (att == null) return Err(404, "not_found", "附件不存在");
            var full = ResolveAttachmentPath(c, att);
            if (full == null) return Err(404, "not_found", "附件文件已不存在");
            c.Response.Headers["Content-Security-Policy"] = "sandbox; default-src 'none'";
            return Results.File(File.OpenRead(full), string.IsNullOrEmpty(att.Mime) ? "application/octet-stream" : att.Mime, att.FileName);
        });

        // 附件删除
        g.MapDelete("/attachments/{aid}", (HttpContext c, string aid) =>
        {
            var u = U(c); var docs = c.Svc<UserStores>().Docs(u.Id);
            var att = docs.Get<AttachmentDoc>("att", aid); if (att == null) return Err(404, "not_found", "附件不存在");
            var full = ResolveAttachmentPath(c, att);
            if (full != null) { try { if (File.Exists(full)) File.Delete(full); } catch { } }
            docs.Delete("att", aid);
            // 同步清掉正文缓存：附件已经删了，缓存还留着就是内存单调增长
            AttachmentTextStore.Remove(u.Id, aid);
            return Results.Ok(new { ok = true });
        });

        // ---- 运行 ----
        g.MapPost("/conversations/{id}/runs", (HttpContext c, string id, RunBody b) =>
        {
            var u = U(c); var convs = c.Svc<ConversationService>(); var conv = convs.Get(u.Id, id);
            if (conv == null) return Err(404, "not_found", "对话不存在");
            if (string.IsNullOrWhiteSpace(b.Text)) return Err(400, "bad_request", "消息不能为空");
            var agent = c.Svc<AgentCatalog>().Get(conv.AgentId);
            if (agent == null || agent.Status != "published") return Err(409, "agent_unavailable", "该 Agent 已停用或被删除，不能继续发送");
            var models = c.Svc<ModelCatalog>();
            var effective = b.ModelId is Guid m && agent.BindingMode == ModelBindingMode.UserSelectable && agent.ModelIds.Contains(m) ? m : (Guid?)null;
            if (b.ModelId != null && effective == null) return Err(403, "forbidden", "该 Agent 不允许选择此模型");
            if (effective != null && conv.ModelId != effective) { conv.ModelId = effective; convs.Save(u.Id, conv); }
            var checkModel = (effective ?? agent.DefaultModelId ?? agent.ModelIds.FirstOrDefault()) is Guid mm && mm != Guid.Empty ? models.Raw(mm) : models.Default();
            if (checkModel is not { Enabled: true }) return Err(409, "no_model", "该 Agent 绑定的模型不可用，请联系管理员");
            var atts = new List<Attachment>();
            foreach (var aid in b.AttachmentIds ?? new())
            {
                var d = c.Svc<UserStores>().Docs(u.Id).Get<AttachmentDoc>("att", aid);
                if (d == null || d.ConversationId != id) return Err(404, "not_found", "附件不存在");
                atts.Add(new Attachment(d.FileName, d.ImagePath ?? d.Path, d.Kind == "image" ? "image" : "file", d.Mime, string.IsNullOrEmpty(d.Text) ? null : d.Text, d.Id));
            }
            var key = c.Request.Headers["Idempotency-Key"].ToString();
            // 幂等去重在 RunManager.Start 里原子完成（占位与创建同一把锁）：并发同键请求只会创建一个运行
            var h = RM(c).Start(new StartRunArgs { User = u, Conversation = conv, Text = b.Text, Attachments = atts, IdempotencyKey = string.IsNullOrEmpty(key) ? null : key });
            return Results.Json(new { runId = h.Id, status = h.Status }, Json.Options, statusCode: 202);
        });
        g.MapGet("/runs/{id}", (HttpContext c, string id) =>
        {
            var r = c.Svc<ConversationService>().Run(U(c).Id, id); if (r == null) return Err(404, "not_found", "运行不存在");
            var live = Guid.TryParse(id, out var gid) ? c.Svc<RunManager>().Live(gid) : null;
            return Results.Ok(new { run = RunDto(r), live = live != null, pendingConfirmations = c.Svc<ConfirmationBroker>().PendingFor(id) });
        });
        g.MapPost("/runs/{id}/cancel", (HttpContext c, string id) =>
        {
            if (c.Svc<ConversationService>().Run(U(c).Id, id) == null) return Err(404, "not_found", "运行不存在");
            return Results.Json(new { accepted = Guid.TryParse(id, out var gid) && c.Svc<RunManager>().Cancel(U(c).Id, gid) }, Json.Options, statusCode: 202);
        });
        g.MapPost("/runs/{id}/resume", (HttpContext c, string id) =>
        {
            var u = U(c); var convs = c.Svc<ConversationService>(); var prev = convs.Run(u.Id, id);
            if (prev == null) return Err(404, "not_found", "运行不存在");
            if (prev.Status is not ("interrupted" or "failed" or "cancelled" or "partial")) return Err(409, "bad_state", "只有中断/失败/已停止的运行可以接续");
            var conv = convs.Get(u.Id, prev.ConversationId); if (conv == null) return Err(404, "not_found", "对话不存在");
            var userMsg = convs.Messages(u.Id, conv.Id).FirstOrDefault(m => m.Id == prev.UserMessageId);
            var h = RM(c).Start(new StartRunArgs { User = u, Conversation = conv, Text = userMsg?.Content ?? "请继续完成上次未完成的任务。", ResumeFromRunId = id });
            return Results.Json(new { runId = h.Id }, Json.Options, statusCode: 202);
        });
        g.MapPost("/runs/{id}/confirmations/{callId}", (HttpContext c, string id, string callId, ConfirmBody b) =>
        {
            if (c.Svc<ConversationService>().Run(U(c).Id, id) == null) return Err(404, "not_found", "运行不存在");
            return c.Svc<ConfirmationBroker>().Resolve(id, callId, U(c).Id, b.Approve, b.Hash) ? Results.Ok(new { ok = true }) : Err(409, "not_pending", "该确认已失效或参数已变化");
        });
        g.MapGet("/runs/{id}/events", async (HttpContext c, string id, long? after) =>
        {
            var u = U(c); var rec = c.Svc<ConversationService>().Run(u.Id, id);
            if (rec == null) { await WriteError(c, 404, "not_found", "运行不存在"); return; }
            // 共享项目的成员被撤销后，实时事件流必须立刻停：否则被撤销的成员还能继续看到项目内容的后续输出。
            // 个人项目的访问权不会因成员撤销而失效（它就在本人库里），所以维持原行为不断流。
            var conv = c.Svc<ConversationService>().Get(u.Id, rec.ConversationId);
            var pid = conv?.ProjectId;
            var access = c.Svc<ProjectAccess>();
            bool ProjectVisible()
            {
                if (string.IsNullOrEmpty(pid)) return true;
                if (!access.IsShared(pid!)) return true;
                return access.Resolve(u.Id, pid!) != null;
            }
            if (!ProjectVisible()) { await WriteError(c, 403, "forbidden", "你已失去该项目的访问权限，无法查看该运行的实时事件"); return; }
            var last = after ?? (long.TryParse(c.Request.Headers["Last-Event-ID"].ToString(), out var l) ? l : 0);
            c.Response.ContentType = "text/event-stream"; c.Response.Headers["Cache-Control"] = "no-cache"; c.Response.Headers["X-Accel-Buffering"] = "no";
            c.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            async Task Send(SeqEvent e) { await c.Response.WriteAsync($"id: {e.Seq}\nevent: {e.Type}\ndata: {e.Data.GetRawText()}\n\n", c.RequestAborted); await c.Response.Body.FlushAsync(c.RequestAborted); }
            var handle = Guid.TryParse(id, out var gid) ? c.Svc<RunManager>().Live(gid) : null;
            // SSE 的结束方式本来就多：客户端切页/刷新会断开、运行结束会自然收尾、
            // 响应已经发完后再写会被 Kestrel 拒绝（NotSupportedException）。
            // 这些都不该以「未处理异常」的形态冒出来 —— 会污染日志，也会让前端看到 500。
            var sseLog = c.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("YGServer.Host.SSE");
            try
            {
            if (handle == null)
            {
                var file = Path.Combine(c.Svc<UserStores>().UserRoot(u.Id), "runs", id, "events.jsonl");
                if (File.Exists(file))
                    foreach (var line in File.ReadLines(file))
                    {
                        using var doc = JsonDocument.Parse(line); var r = doc.RootElement;
                        var seq = r.GetProperty("seq").GetInt64(); if (seq <= last) continue;
                        await Send(new SeqEvent(seq, r.GetProperty("ts").GetDateTimeOffset(), r.GetProperty("type").GetString()!, r.GetProperty("data").Clone()));
                    }
                else await Send(new SeqEvent(1, DateTimeOffset.UtcNow, "run.finished", JsonSerializer.SerializeToElement(new { status = rec.Status, snapshot = true }, Json.Options)));
                return;
            }
            var auth = c.Svc<AuthService>(); var token = c.Request.Cookies[AuthService.Cookie];
            await using var en = handle.Subscribe(last, c.RequestAborted).GetAsyncEnumerator(c.RequestAborted);
            var next = en.MoveNextAsync().AsTask();
            while (true)
            {
                var done = await Task.WhenAny(next, Task.Delay(TimeSpan.FromSeconds(15), c.RequestAborted));
                if (done != next)
                {
                    if (auth.Resolve(token) == null) return;
                    // 订阅期间成员被撤销：立刻断流并给出原因（撤权必须立即生效，不能等到前端重连才发现）
                    if (!ProjectVisible())
                    {
                        var revoked = JsonSerializer.SerializeToElement(new { code = "forbidden", message = "你已失去该项目的访问权限，实时事件流已结束" }, Json.Options);
                        await c.Response.WriteAsync($"event: run.revoked\ndata: {revoked.GetRawText()}\n\n", c.RequestAborted);
                        await c.Response.Body.FlushAsync(c.RequestAborted);
                        return;
                    }
                    await c.Response.WriteAsync(": ping\n\n", c.RequestAborted); await c.Response.Body.FlushAsync(c.RequestAborted); continue;
                }
                if (!await next) return;
                await Send(en.Current);
                next = en.MoveNextAsync().AsTask();
            }
            }
            catch (OperationCanceledException) { /* 客户端断开：SSE 的正常结束 */ }
            catch (NotSupportedException ex) { sseLog.LogWarning(ex, "SSE 事件流在响应已结束后继续写入，已结束该流（run={Run}）", id); }
            catch (Exception ex) { sseLog.LogError(ex, "SSE 事件流出错（run={Run}）", id); }
        });

        // ---- 文件 ----
        g.MapGet("/workspace/tree", (HttpContext c, string? path) =>
        {
            var root = Path.Combine(c.Svc<UserStores>().UserRoot(U(c).Id), "files"); Directory.CreateDirectory(root);
            var dir = WorkspaceScope.Resolve(root, path);
            if (!Directory.Exists(dir)) return Err(404, "not_found", "目录不存在");
            return Results.Ok(Directory.EnumerateFileSystemEntries(dir).Select(e => new FileInfo(e)).OrderBy(e => !Directory.Exists(e.FullName)).ThenBy(e => e.Name)
                .Take(500).Select(e => new { name = e.Name, dir = Directory.Exists(e.FullName), size = Directory.Exists(e.FullName) ? 0 : e.Length, modified = e.LastWriteTimeUtc, path = WorkspaceScope.Relative(root, e.FullName) }));
        });
        g.MapGet("/files/download", (HttpContext c, string path) =>
        {
            var root = Path.Combine(c.Svc<UserStores>().UserRoot(U(c).Id), "files");
            var full = WorkspaceScope.Resolve(root, path);
            if (!File.Exists(full)) return Err(404, "not_found", "文件不存在");
            c.Response.Headers["Content-Security-Policy"] = "sandbox; default-src 'none'";
            return Results.File(File.OpenRead(full), "application/octet-stream", Path.GetFileName(full));
        });
        g.MapGet("/usage/me", (HttpContext c) =>
        {
            var rows = c.Svc<SystemStore>().Docs.List<UsageRecord>(SystemStore.CUsage, U(c).Id, limit: 500, descending: true);
            return Results.Ok(new { totalInput = rows.Sum(r => r.Input), totalOutput = rows.Sum(r => r.Output), runs = rows.Sum(r => r.Runs), daily = rows.GroupBy(r => r.Date).Select(x => new { date = x.Key, input = x.Sum(r => r.Input), output = x.Sum(r => r.Output), runs = x.Sum(r => r.Runs) }).OrderByDescending(x => x.date).Take(30) });
        });
    }
}

public sealed class AttachmentDoc { public string Id { get; set; } = ""; public string ConversationId { get; set; } = ""; public string FileName { get; set; } = ""; public string Path { get; set; } = ""; public long Size { get; set; } public string? Mime { get; set; } public string ExtractStatus { get; set; } = ""; public string Text { get; set; } = ""; public string Kind { get; set; } = "file"; public string? ImagePath { get; set; } }
public sealed record ConvBody(Guid? AgentId, string? ProjectId, string? Title, string? CustomPrompt, Guid? ModelId);
public sealed record RunBody(string? Text, List<string>? AttachmentIds, Guid? ModelId);
public sealed record ConfirmBody(bool Approve, string? Hash);
