using System.Text.Json;
using YGServer.Infrastructure;
using YGServer.Kernel;

namespace YGServer.Host;

/// <summary>一个失效文件条目：归属对话/运行已被删除，文件还留在盘上。</summary>
public sealed class OrphanItem
{
    /// <summary>相对用户根目录的路径（如 files\attachments\<convId>）。</summary>
    public string Path { get; set; } = "";
    /// <summary>attachments / runs。</summary>
    public string Kind { get; set; } = "";
    public long Size { get; set; }
    public DateTimeOffset FoundAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>单个用户的孤儿扫描台账：待确认 + 已保留（保留的不再重复打扰）。</summary>
public sealed class OrphanState
{
    public List<OrphanItem> Items { get; set; } = new();
    public List<string> Kept { get; set; } = new();
    public DateTimeOffset LastScanAt { get; set; }
}

/// <summary>
/// 死链文件扫描（1.0.10）：对话删除时已连带删附件目录；扫描兜底两类残留——
/// ① 附件目录（files\attachments\&lt;convId&gt; 与旧版 attachments\&lt;convId&gt;）指向已不存在的对话（历史遗留/删除失败）；
/// ② runs\&lt;runId&gt; 目录指向已不存在的运行记录（崩溃遗留）。
/// 扫描结果按用户落盘 data\orphans\&lt;uid&gt;.json，**只报告不自动删**：由归属用户在界面确认「删除 / 保留」。
/// </summary>
public static class OrphanScan
{
    public static string StateDir(ServerPaths p) => Path.Combine(p.Data, "orphans");

    static string StatePath(ServerPaths p, string uid) => Path.Combine(StateDir(p), uid + ".json");

    public static OrphanState Load(ServerPaths p, string uid)
    {
        try
        {
            var f = StatePath(p, uid);
            return File.Exists(f) ? Json.Deserialize<OrphanState>(File.ReadAllText(f)) ?? new OrphanState() : new OrphanState();
        }
        catch { return new OrphanState(); }
    }

    public static void Save(ServerPaths p, string uid, OrphanState st)
    {
        Directory.CreateDirectory(StateDir(p));
        File.WriteAllText(StatePath(p, uid), Json.Serialize(st));
    }

    static long DirSize(string dir) { try { return Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length); } catch { return 0; } }

    /// <summary>
    /// 扫一个用户：返回本轮发现的孤儿（相对路径）。已保留（kept）与已登记（items）的不再重复打扰。
    /// 附件目录/运行目录若在盘上已消失（用户手工删了），顺手从台账清掉。
    /// </summary>
    public static List<OrphanItem> ScanUser(ServerPaths p, UserStores users, string uid, ILogger? log = null)
    {
        var st = Load(p, uid);
        var root = users.UserRoot(uid);
        var d = users.Docs(uid);
        var convIds = d.List<Conversation>(ConversationService.CConv, limit: 100000).Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
        var runIds = d.List<RunRecord>(ConversationService.CRun, limit: 100000).Select(x => x.Id).ToHashSet(StringComparer.Ordinal);

        var found = new List<OrphanItem>();
        void ScanDirSet(string relBase, string kind, HashSet<string> validIds)
        {
            var baseDir = Path.Combine(root, relBase);
            if (!Directory.Exists(baseDir)) return;
            foreach (var sub in Directory.GetDirectories(baseDir))
            {
                var id = Path.GetFileName(sub);
                if (validIds.Contains(id)) continue;
                var rel = Path.Combine(relBase, id);
                found.Add(new OrphanItem { Path = rel, Kind = kind, Size = DirSize(sub), FoundAt = DateTimeOffset.UtcNow });
            }
        }
        ScanDirSet(Path.Combine("files", "attachments"), "attachments", convIds);
        ScanDirSet("attachments", "attachments", convIds);
        ScanDirSet("runs", "runs", runIds);

        var known = st.Items.Select(i => i.Path).ToHashSet(StringComparer.OrdinalIgnoreCase)
                    .Concat(st.Kept).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = 0;
        foreach (var it in found)
        {
            if (known.Contains(it.Path)) continue;
            st.Items.Add(it); added++;
        }
        // 盘上已经消失的登记项清掉（用户手工清了，或对话恢复等场景）
        st.Items.RemoveAll(i => !Directory.Exists(Path.Combine(root, i.Path)) && !File.Exists(Path.Combine(root, i.Path)));
        st.LastScanAt = DateTimeOffset.UtcNow;
        Save(p, uid, st);
        if (added > 0) log?.LogInformation("用户 {Uid} 发现 {N} 个失效文件条目（待确认删除）", uid, added);
        return st.Items;
    }

    /// <summary>删除一个已确认的孤儿目录（必须仍在该用户根目录内）。</summary>
    public static bool DeleteItem(ServerPaths p, UserStores users, string uid, string relPath)
    {
        var root = Path.GetFullPath(users.UserRoot(uid));
        var full = Path.GetFullPath(Path.Combine(root, relPath));
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || full == root) return false;
        if (!Directory.Exists(full)) return false;
        Directory.Delete(full, true);
        var st = Load(p, uid);
        st.Items.RemoveAll(i => i.Path.Equals(relPath, StringComparison.OrdinalIgnoreCase));
        Save(p, uid, st);
        return true;
    }

    /// <summary>保留：从待确认清单移除并记入 kept，下次扫描不再打扰。</summary>
    public static void KeepItem(ServerPaths p, string uid, string relPath)
    {
        var st = Load(p, uid);
        st.Items.RemoveAll(i => i.Path.Equals(relPath, StringComparison.OrdinalIgnoreCase));
        if (!st.Kept.Contains(relPath, StringComparer.OrdinalIgnoreCase)) st.Kept.Add(relPath);
        Save(p, uid, st);
    }
}
