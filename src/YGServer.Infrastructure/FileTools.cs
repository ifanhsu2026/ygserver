using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using YGServer.Kernel;

namespace YGServer.Infrastructure;

/// <summary>文件工具：全部限定在当前用户工作区内，路径统一经 WorkspaceScope 解析。</summary>
public static class FileTools
{
    public const int MaxWriteBytes = 5 * 1024 * 1024;
    public const int ReadHardCap = 16_000;

    public static IEnumerable<ITool> Create(string? templatesRoot = null) => new ITool[]
    {
        new ListFiles(), new ReadFile(), new WriteFile(templatesRoot), new AppendFile(), new FindFiles(), new GrepContent(), new ReplaceContent(),
        new MoveFile(), new CopyFile(), new DeleteFile(), new CreateDirectory(),
    };

    internal static ToolResult Guard(Func<ToolResult> f)
    {
        try { return f(); }
        catch (WorkspaceException e) { return ToolResult.Fail(e.Message, "path_denied"); }
        catch (IOException e) { return ToolResult.Fail("文件操作失败：" + e.Message, "io_error"); }
        catch (UnauthorizedAccessException) { return ToolResult.Fail("没有权限访问该路径", "path_denied"); }
    }

    internal static void Track(ToolContext c, string full)
    {
        var rel = WorkspaceScope.Relative(c.WorkspaceRoot, full);
        // 产物清单是并发容器（后台子 Agent 会同时登记产物）：
        // 「先 Contains 再 Add」的读改写在这里会与并发写撞车，必须走原子接口。
        c.AddArtifact(rel);
    }
}

sealed class ListFiles : ITool
{
    public string Name => "list_files";
    public string Description => "列出工作区目录内容（文件名、大小）。path 为相对路径，默认根目录。";
    public JsonObject Schema => ToolArgs.Schema(null, ("path", "string", "相对目录"));
    public ToolCategory Category => ToolCategory.ReadOnly;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct) => Task.FromResult(FileTools.Guard(() =>
    {
        var dir = WorkspaceScope.Resolve(c.WorkspaceRoot, ToolArgs.Str(a, "path"));
        if (!Directory.Exists(dir)) return ToolResult.Fail("目录不存在", "not_found");
        var entries = Directory.EnumerateFileSystemEntries(dir).Select(e => new FileInfo(e)).OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).Take(300)
            .Select(e => Directory.Exists(e.FullName) ? e.Name + "/" : $"{e.Name}  ({e.Length} B)").ToList();
        return ToolResult.Ok(entries.Count == 0 ? "（空目录）" : string.Join("\n", entries));
    }));
}

sealed class ReadFile : ITool
{
    public string Name => "read_file";
    public string Description => "读取工作区文件文本，支持 offset/limit（字符，limit 最大 16000）分页。PDF / 图片 / Office 文档会自动返回抽取出的正文（扫描件走 OCR），不会返回二进制乱码。";
    public JsonObject Schema => ToolArgs.Schema(new[] { "path" }, ("path", "string", "相对路径"), ("offset", "integer", "起始字符偏移"), ("limit", "integer", "读取长度"));
    public ToolCategory Category => ToolCategory.ReadOnly;

    /// <summary>需要正文兜底抽取的扩展名（其余按纯文本读）。</summary>
    private static readonly HashSet<string> BinaryExts = new(StringComparer.OrdinalIgnoreCase)
    { ".pdf", ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff", ".gif", ".webp", ".docx", ".xlsx", ".pptx" };

    public async Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct)
    {
        var rel = ToolArgs.Str(a, "path");
        string p;
        try { p = WorkspaceScope.Resolve(c.WorkspaceRoot, rel); }
        catch (WorkspaceException e) { return ToolResult.Fail(e.Message, "path_denied"); }

        if (!File.Exists(p)) return ToolResult.Fail("文件不存在", "not_found");
        var info = new FileInfo(p);
        if (info.Length > 20 * 1024 * 1024) return ToolResult.Fail("文件过大（>20MB），请使用 grep_content 检索", "too_large");

        string text;
        var ext = Path.GetExtension(p);
        if (BinaryExts.Contains(ext))
        {
            // 二进制文件：走正文抽取兜底（附件 → OCR / 文本层），绝不把字节流喂给模型
            var provider = c.Services?.GetService(typeof(IExtractedTextProvider)) as IExtractedTextProvider;
            if (provider == null)
                return ToolResult.Fail($"这是二进制文件（{ext}），当前环境无法抽取正文，请改用文本格式的文件。", "not_text");
            ExtractedText? res;
            try { res = await provider.TryExtractAsync(c.UserId, c.WorkspaceRoot, rel, ct); }
            catch (Exception e) { return ToolResult.Fail($"抽取正文失败：{e.Message}", "extract_failed"); }
            if (res == null)
                return ToolResult.Fail($"这是二进制文件（{ext}），没有可读文本层，请改用文本格式的文件。", "not_text");
            if (string.IsNullOrWhiteSpace(res.Text))
                return ToolResult.Fail(res.Source, "no_text_layer");
            text = res.Text;
        }
        else
        {
            try { text = File.ReadAllText(p); }
            catch (IOException e) { return ToolResult.Fail("文件操作失败：" + e.Message, "io_error"); }
            catch (UnauthorizedAccessException) { return ToolResult.Fail("没有权限访问该路径", "path_denied"); }
        }

        var off = Math.Clamp(ToolArgs.Int(a, "offset", 0), 0, text.Length);
        var len = Math.Clamp(ToolArgs.Int(a, "limit", FileTools.ReadHardCap), 1, FileTools.ReadHardCap);
        var seg = text.Substring(off, Math.Min(len, text.Length - off));
        return ToolResult.Ok(seg + (off + seg.Length < text.Length ? $"\n[还有内容：下一页 offset={off + seg.Length}，总长 {text.Length}]" : ""));
    }
}

sealed class WriteFile(string? templatesRoot = null) : ITool
{
    public string Name => "write_file";
    public string Description => "写入（覆盖）工作区文件，自动创建目录。单次内容不超过 5MB；长文档请分段 write_file + append_file。";
    public JsonObject Schema => ToolArgs.Schema(new[] { "path", "content" }, ("path", "string", "相对路径"), ("content", "string", "文件内容"));
    public ToolCategory Category => ToolCategory.WorkspaceWrite;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct) => Task.FromResult(FileTools.Guard(() =>
    {
        var content = ToolArgs.Str(a, "content");
        if (content.Length == 0) return ToolResult.Fail("content 为空，拒绝写入 0 字节文件", "invalid_arguments");
        if (Encoding.UTF8.GetByteCount(content) > FileTools.MaxWriteBytes) return ToolResult.Fail("内容超过 5MB", "too_large");
        var p = WorkspaceScope.Resolve(c.WorkspaceRoot, ToolArgs.Str(a, "path"));
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        // HTML 落盘前注入模板样式：模板里只留 <style data-yg-template="NAME"></style> 标记，样式由系统注入。
        // 无标记的 HTML 原样写入，兼容用户工作区里带内嵌样式的旧模板。
        var payload = content;
        var note = "";
        if (IsHtml(p))
        {
            var inlined = TemplateStyleInliner.Inline(content, c.WorkspaceRoot, templatesRoot);
            payload = inlined.Html;
            note = TemplateStyleInliner.Note(inlined);
        }
        File.WriteAllText(p, payload);
        FileTools.Track(c, p);
        return ToolResult.Ok($"已写入 {WorkspaceScope.Relative(c.WorkspaceRoot, p)}（{payload.Length} 字）{note}");
    }));

    internal static bool IsHtml(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".html" or ".htm";
    }
}

sealed class AppendFile : ITool
{
    public string Name => "append_file";
    public string Description => "向工作区文件末尾追加内容（文件不存在则创建）。";
    public JsonObject Schema => ToolArgs.Schema(new[] { "path", "content" }, ("path", "string", "相对路径"), ("content", "string", "追加内容"));
    public ToolCategory Category => ToolCategory.WorkspaceWrite;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct) => Task.FromResult(FileTools.Guard(() =>
    {
        var content = ToolArgs.Str(a, "content");
        if (content.Length == 0) return ToolResult.Fail("content 为空", "invalid_arguments");
        var p = WorkspaceScope.Resolve(c.WorkspaceRoot, ToolArgs.Str(a, "path"));
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        if (File.Exists(p) && new FileInfo(p).Length + Encoding.UTF8.GetByteCount(content) > 50 * 1024 * 1024) return ToolResult.Fail("文件将超过 50MB", "too_large");
        File.AppendAllText(p, content);
        FileTools.Track(c, p);
        return ToolResult.Ok($"已追加到 {WorkspaceScope.Relative(c.WorkspaceRoot, p)}（+{content.Length} 字）");
    }));
}

sealed class FindFiles : ITool
{
    public string Name => "find_files";
    public string Description => "按文件名通配符（如 *.docx）在工作区递归查找。";
    public JsonObject Schema => ToolArgs.Schema(new[] { "pattern" }, ("pattern", "string", "通配符"), ("path", "string", "起始目录"));
    public ToolCategory Category => ToolCategory.ReadOnly;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct) => Task.FromResult(FileTools.Guard(() =>
    {
        var dir = WorkspaceScope.Resolve(c.WorkspaceRoot, ToolArgs.Str(a, "path"));
        if (!Directory.Exists(dir)) return ToolResult.Fail("目录不存在", "not_found");
        var list = Directory.EnumerateFiles(dir, ToolArgs.Str(a, "pattern", "*"), new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
            .Take(200).Select(f => WorkspaceScope.Relative(c.WorkspaceRoot, f)).ToList();
        return ToolResult.Ok(list.Count == 0 ? "没有匹配的文件" : string.Join("\n", list));
    }));
}

sealed class GrepContent : ITool
{
    public string Name => "grep_content";
    public string Description => "在工作区文本文件中检索字符串或正则（regex=true），返回 文件:行号:内容，最多 100 条。";
    public JsonObject Schema
    {
        get { var s = ToolArgs.Schema(new[] { "query" }, ("query", "string", "检索内容"), ("path", "string", "起始目录"), ("glob", "string", "文件名通配符，默认 *")); ((JsonObject)s["properties"]!)["regex"] = new JsonObject { ["type"] = "boolean", ["description"] = "按正则匹配" }; return s; }
    }
    public ToolCategory Category => ToolCategory.ReadOnly;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct) => Task.FromResult(FileTools.Guard(() =>
    {
        var dir = WorkspaceScope.Resolve(c.WorkspaceRoot, ToolArgs.Str(a, "path"));
        if (!Directory.Exists(dir)) return ToolResult.Fail("目录不存在", "not_found");
        var q = ToolArgs.Str(a, "query");
        Regex? rx = null;
        try { if (ToolArgs.Bool(a, "regex", false)) rx = new Regex(q, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2)); } catch (ArgumentException e) { return ToolResult.Fail("正则无效：" + e.Message, "invalid_arguments"); }
        var hits = new List<string>();
        foreach (var f in Directory.EnumerateFiles(dir, ToolArgs.Str(a, "glob", "*"), new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
        {
            ct.ThrowIfCancellationRequested();
            if (new FileInfo(f).Length > 5 * 1024 * 1024) continue;
            var n = 0;
            try
            {
                foreach (var line in File.ReadLines(f))
                {
                    n++;
                    if (line.Contains('\0')) break;
                    if (rx != null ? rx.IsMatch(line) : line.Contains(q, StringComparison.OrdinalIgnoreCase))
                    { hits.Add($"{WorkspaceScope.Relative(c.WorkspaceRoot, f)}:{n}:{PromptAssembler.Trim(line.Trim(), 200)}"); if (hits.Count >= 100) break; }
                }
            }
            catch (IOException) { }
            if (hits.Count >= 100) break;
        }
        return ToolResult.Ok(hits.Count == 0 ? "没有匹配" : string.Join("\n", hits));
    }));
}

sealed class ReplaceContent : ITool
{
    public string Name => "replace_content";
    public string Description => "替换文件中的文本。old 必须在文件中唯一出现，除非 replace_all=true。";
    public JsonObject Schema
    {
        get { var s = ToolArgs.Schema(new[] { "path", "old", "new" }, ("path", "string", "相对路径"), ("old", "string", "原文本"), ("new", "string", "新文本")); ((JsonObject)s["properties"]!)["replace_all"] = new JsonObject { ["type"] = "boolean", ["description"] = "替换全部" }; return s; }
    }
    public ToolCategory Category => ToolCategory.WorkspaceWrite;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct) => Task.FromResult(FileTools.Guard(() =>
    {
        var p = WorkspaceScope.Resolve(c.WorkspaceRoot, ToolArgs.Str(a, "path"));
        if (!File.Exists(p)) return ToolResult.Fail("文件不存在", "not_found");
        var text = File.ReadAllText(p); var old = ToolArgs.Str(a, "old");
        if (old.Length == 0) return ToolResult.Fail("old 不能为空", "invalid_arguments");
        var count = Regex.Matches(text, Regex.Escape(old)).Count;
        if (count == 0) return ToolResult.Fail("未找到要替换的文本", "not_found");
        if (count > 1 && !ToolArgs.Bool(a, "replace_all", false)) return ToolResult.Fail($"old 出现 {count} 次，不唯一；请提供更长的上下文或设 replace_all=true", "ambiguous");
        File.WriteAllText(p, text.Replace(old, ToolArgs.Str(a, "new")));
        FileTools.Track(c, p);
        return ToolResult.Ok($"已替换 {count} 处");
    }));
}

sealed class MoveFile : ITool
{
    public string Name => "move_file";
    public string Description => "移动/重命名工作区文件或目录（需用户确认）。";
    public JsonObject Schema => ToolArgs.Schema(new[] { "from", "to" }, ("from", "string", "源路径"), ("to", "string", "目标路径"));
    public ToolCategory Category => ToolCategory.DestructiveFile;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct) => Task.FromResult(FileTools.Guard(() =>
    {
        var f = WorkspaceScope.Resolve(c.WorkspaceRoot, ToolArgs.Str(a, "from")); var t = WorkspaceScope.Resolve(c.WorkspaceRoot, ToolArgs.Str(a, "to"));
        if (!File.Exists(f) && !Directory.Exists(f)) return ToolResult.Fail("源不存在", "not_found");
        if (File.Exists(t) || Directory.Exists(t)) return ToolResult.Fail("目标已存在", "conflict");
        Directory.CreateDirectory(Path.GetDirectoryName(t)!);
        if (Directory.Exists(f)) Directory.Move(f, t); else File.Move(f, t);
        return ToolResult.Ok("已移动");
    }));
}

sealed class CopyFile : ITool
{
    public string Name => "copy_file";
    public string Description => "复制工作区文件。目标已存在时失败。";
    public JsonObject Schema => ToolArgs.Schema(new[] { "from", "to" }, ("from", "string", "源路径"), ("to", "string", "目标路径"));
    public ToolCategory Category => ToolCategory.WorkspaceWrite;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct) => Task.FromResult(FileTools.Guard(() =>
    {
        var f = WorkspaceScope.Resolve(c.WorkspaceRoot, ToolArgs.Str(a, "from")); var t = WorkspaceScope.Resolve(c.WorkspaceRoot, ToolArgs.Str(a, "to"));
        if (!File.Exists(f)) return ToolResult.Fail("源文件不存在", "not_found");
        if (File.Exists(t)) return ToolResult.Fail("目标已存在", "conflict");
        Directory.CreateDirectory(Path.GetDirectoryName(t)!); File.Copy(f, t); FileTools.Track(c, t);
        return ToolResult.Ok("已复制");
    }));
}

sealed class DeleteFile : ITool
{
    public string Name => "delete_file";
    public string Description => "删除工作区文件或空目录（需用户确认）。";
    public JsonObject Schema => ToolArgs.Schema(new[] { "path" }, ("path", "string", "相对路径"));
    public ToolCategory Category => ToolCategory.DestructiveFile;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct) => Task.FromResult(FileTools.Guard(() =>
    {
        var p = WorkspaceScope.Resolve(c.WorkspaceRoot, ToolArgs.Str(a, "path"));
        if (string.Equals(p, Path.GetFullPath(c.WorkspaceRoot), StringComparison.OrdinalIgnoreCase)) return ToolResult.Fail("不能删除工作区根目录", "path_denied");
        if (File.Exists(p)) { File.Delete(p); c.RemoveArtifact(WorkspaceScope.Relative(c.WorkspaceRoot, p)); return ToolResult.Ok("已删除文件"); }
        if (Directory.Exists(p)) { Directory.Delete(p, false); return ToolResult.Ok("已删除目录"); }
        return ToolResult.Fail("路径不存在", "not_found");
    }));
}

sealed class CreateDirectory : ITool
{
    public string Name => "create_directory";
    public string Description => "创建工作区目录。";
    public JsonObject Schema => ToolArgs.Schema(new[] { "path" }, ("path", "string", "相对路径"));
    public ToolCategory Category => ToolCategory.WorkspaceWrite;
    public Task<ToolResult> ExecuteAsync(JsonObject a, ToolContext c, CancellationToken ct) => Task.FromResult(FileTools.Guard(() =>
    { Directory.CreateDirectory(WorkspaceScope.Resolve(c.WorkspaceRoot, ToolArgs.Str(a, "path"))); return ToolResult.Ok("已创建"); }));
}
