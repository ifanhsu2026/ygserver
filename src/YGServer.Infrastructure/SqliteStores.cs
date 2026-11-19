using System.Collections.Concurrent;
using System.Text;
using Microsoft.Data.Sqlite;
using YGServer.Kernel;

namespace YGServer.Infrastructure;

/// <summary>单个 SQLite 文件：WAL、文档表 + FTS5。单连接加锁，写入串行。</summary>
public sealed class SqliteDb : IDocStore, IFullText, IDisposable
{
    public const int SchemaVersion = 1;
    private readonly SqliteConnection _c;
    private readonly object _g = new();
    public string Path { get; }

    public SqliteDb(string path)
    {
        Path = path;
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!);
        _c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Cache = SqliteCacheMode.Private }.ToString());
        _c.Open();
        Exec("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000; PRAGMA foreign_keys=ON;");
        Migrate();
    }

    private void Migrate()
    {
        Exec("CREATE TABLE IF NOT EXISTS schema_version(v INTEGER NOT NULL)");
        var v = Scalar("SELECT v FROM schema_version LIMIT 1");
        if (v == null)
        {
            Exec(@"CREATE TABLE IF NOT EXISTS docs(coll TEXT NOT NULL, id TEXT NOT NULL, k1 TEXT, k2 TEXT, sort TEXT, json TEXT NOT NULL, PRIMARY KEY(coll,id));
                   CREATE INDEX IF NOT EXISTS ix_docs_k1 ON docs(coll,k1,sort);
                   CREATE INDEX IF NOT EXISTS ix_docs_k2 ON docs(coll,k2);
                   CREATE VIRTUAL TABLE IF NOT EXISTS fts USING fts5(title, body, kind UNINDEXED, id UNINDEXED, project UNINDEXED, tokenize='unicode61');
                   INSERT INTO schema_version(v) VALUES (1);");
        }
        else if (Convert.ToInt32(v) > SchemaVersion) throw new InvalidOperationException($"数据库 {Path} 的 schema 版本 {v} 高于程序支持的 {SchemaVersion}，请使用匹配的程序版本或恢复快照");
    }

    private void Exec(string sql, params (string, object?)[] ps) { lock (_g) { using var cmd = Cmd(sql, ps); cmd.ExecuteNonQuery(); } }
    private object? Scalar(string sql, params (string, object?)[] ps) { lock (_g) { using var cmd = Cmd(sql, ps); var r = cmd.ExecuteScalar(); return r is DBNull ? null : r; } }
    private SqliteCommand Cmd(string sql, (string, object?)[] ps)
    {
        var cmd = _c.CreateCommand(); cmd.CommandText = sql;
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return cmd;
    }

    private bool _inTx;

    /// <summary>
    /// 单事务执行：全部成功才提交，任一异常整体回滚。
    /// 与本库的单连接写锁共用 `_g`（lock 可重入，嵌套 Tx 安全）。
    /// </summary>
    public T Tx<T>(Func<T> body)
    {
        lock (_g)
        {
            if (_inTx) return body();     // 已在事务里：由外层事务统一提交/回滚
            using var tx = _c.BeginTransaction();
            _inTx = true;
            try { var r = body(); tx.Commit(); return r; }
            catch { try { tx.Rollback(); } catch { } throw; }
            finally { _inTx = false; }
        }
    }

    public T? Get<T>(string coll, string id) where T : class
    {
        var j = Scalar("SELECT json FROM docs WHERE coll=$c AND id=$i", ("$c", coll), ("$i", id)) as string;
        return j == null ? null : Json.Deserialize<T>(j);
    }

    public void Put<T>(string coll, string id, T doc, string? key1 = null, string? key2 = null, string? sort = null) where T : class =>
        Exec("INSERT INTO docs(coll,id,k1,k2,sort,json) VALUES($c,$i,$k1,$k2,$s,$j) ON CONFLICT(coll,id) DO UPDATE SET k1=$k1,k2=$k2,sort=$s,json=$j",
            ("$c", coll), ("$i", id), ("$k1", key1), ("$k2", key2), ("$s", sort), ("$j", Json.Serialize(doc)));

    public bool Delete(string coll, string id)
    {
        lock (_g) { using var cmd = Cmd("DELETE FROM docs WHERE coll=$c AND id=$i", new (string, object?)[] { ("$c", coll), ("$i", id) }); return cmd.ExecuteNonQuery() > 0; }
    }

    public int DeleteWhere(string coll, string key1)
    {
        lock (_g) { using var cmd = Cmd("DELETE FROM docs WHERE coll=$c AND k1=$k", new (string, object?)[] { ("$c", coll), ("$k", key1) }); return cmd.ExecuteNonQuery(); }
    }

    public IReadOnlyList<T> List<T>(string coll, string? key1 = null, string? key2 = null, int limit = 5000, bool descending = false) where T : class
    {
        var sql = "SELECT json FROM docs WHERE coll=$c" + (key1 != null ? " AND k1=$k1" : "") + (key2 != null ? " AND k2=$k2" : "") +
                  $" ORDER BY sort {(descending ? "DESC" : "ASC")}, id LIMIT $l";
        var ps = new List<(string, object?)> { ("$c", coll), ("$l", limit) };
        if (key1 != null) ps.Add(("$k1", key1)); if (key2 != null) ps.Add(("$k2", key2));
        var list = new List<T>();
        lock (_g)
        {
            using var cmd = Cmd(sql, ps.ToArray()); using var r = cmd.ExecuteReader();
            while (r.Read()) { var d = Json.Deserialize<T>(r.GetString(0)); if (d != null) list.Add(d); }
        }
        return list;
    }

    public int Count(string coll, string? key1 = null) =>
        Convert.ToInt32(Scalar("SELECT COUNT(*) FROM docs WHERE coll=$c" + (key1 != null ? " AND k1=$k" : ""), key1 != null ? new (string, object?)[] { ("$c", coll), ("$k", key1) } : new (string, object?)[] { ("$c", coll) }));

    // ---- 全文 ----
    /// <summary>中文逐字切分（ASCII 字母数字保留整词），与瑶光 ProjectStore.tokenizeForFTS 同构。</summary>
    public static string Tokenize(string text)
    {
        var sb = new StringBuilder(text.Length * 2);
        var inWord = false;
        foreach (var ch in text)
        {
            if (ch < 0x2E80 && char.IsLetterOrDigit(ch)) { sb.Append(ch); inWord = true; }
            else
            {
                if (inWord) sb.Append(' '); inWord = false;
                if (ch >= 0x2E80 && !char.IsWhiteSpace(ch) && !char.IsPunctuation(ch)) sb.Append(ch).Append(' ');
            }
        }
        return sb.ToString();
    }

    public void Index(string kind, string id, string projectId, string title, string body)
    {
        Remove(kind, id);
        Exec("INSERT INTO fts(title,body,kind,id,project) VALUES($t,$b,$k,$i,$p)", ("$t", Tokenize(title)), ("$b", Tokenize(body)), ("$k", kind), ("$i", id), ("$p", projectId));
    }

    public void Remove(string kind, string id) => Exec("DELETE FROM fts WHERE kind=$k AND id=$i", ("$k", kind), ("$i", id));

    public IReadOnlyList<TextHit> Query(string query, string? projectId = null, string? kind = null, int limit = 20)
    {
        var toks = Tokenize(query).Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(t => "\"" + t.Replace("\"", "\"\"") + "\"").ToList();
        if (toks.Count == 0) return Array.Empty<TextHit>();
        var match = string.Join(" ", toks);
        var sql = "SELECT kind,id,project,title,snippet(fts,1,'[',']','…',24) FROM fts WHERE fts MATCH $m" + (projectId != null ? " AND project=$p" : "") + (kind != null ? " AND kind=$k" : "") + " ORDER BY rank LIMIT $l";
        var ps = new List<(string, object?)> { ("$m", match), ("$l", limit) };
        if (projectId != null) ps.Add(("$p", projectId)); if (kind != null) ps.Add(("$k", kind));
        var list = new List<TextHit>();
        lock (_g)
        {
            using var cmd = Cmd(sql, ps.ToArray()); using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(new(r.GetString(0), r.GetString(1), r.GetString(2), Untokenize(r.GetString(3)), Untokenize(r.GetString(4))));
        }
        return list;
    }

    private static readonly System.Text.RegularExpressions.Regex CjkGap = new(@"(?<=[\u2E80-\uFFFF\]])[ ](?=[\u2E80-\uFFFF\[])", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static string Untokenize(string s) => CjkGap.Replace(s, "").Trim();

    /// <summary>一致性在线快照（SQLite Online Backup API）。</summary>
    public void BackupTo(string destPath)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(destPath))!);
        // 用 SqliteConnectionStringBuilder 构造连接串：路径里的 ';' 会被字符串插值当成连接串关键字。
        var cs = new SqliteConnectionStringBuilder { DataSource = destPath, Mode = SqliteOpenMode.ReadWriteCreate }.ToString();
        lock (_g) { using var dest = new SqliteConnection(cs); dest.Open(); _c.BackupDatabase(dest); }
    }

    public void Dispose() { lock (_g) { _c.Dispose(); } SqliteConnection.ClearAllPools(); }
}

/// <summary>每用户一个 user.db，目录布局见 PRD §9.1。</summary>
public sealed class UserStores : IUserStores, IDisposable
{
    private readonly string _root;
    // 用 Lazy 而不是直接存实例：ConcurrentDictionary.GetOrAdd 的工厂可能并发执行多次，
    // 落败的那个 SqliteDb 没人 Dispose → 连接与文件句柄泄漏，且同一 user.db 上多写连接会放大 SQLITE_BUSY。
    private readonly ConcurrentDictionary<string, Lazy<SqliteDb>> _dbs = new();
    public UserStores(string dataRoot) { _root = System.IO.Path.Combine(dataRoot, "users"); Directory.CreateDirectory(_root); }
    public string UserRoot(string userId) => System.IO.Path.Combine(_root, Safe(userId));
    private SqliteDb Db(string userId)
    {
        var key = Safe(userId);   // 先算好并捕获，避免闭包误捕获循环变量
        var lazy = _dbs.GetOrAdd(key, _ => new Lazy<SqliteDb>(
            () => new SqliteDb(System.IO.Path.Combine(UserRoot(key), "user.db")),
            LazyThreadSafetyMode.ExecutionAndPublication));
        return lazy.Value;
    }
    public IDocStore Docs(string userId) => Db(userId);
    public IFullText Text(string userId) => Db(userId);
    public SqliteDb DbFor(string userId) => Db(userId);
    public IEnumerable<string> KnownUserIds() => Directory.Exists(_root) ? Directory.GetDirectories(_root).Select(System.IO.Path.GetFileName)!.Select(x => x!) : Array.Empty<string>();
    public void Delete(string userId)
    {
        if (_dbs.TryRemove(Safe(userId), out var lazy) && lazy is { IsValueCreated: true }) lazy.Value.Dispose();
        var dir = UserRoot(userId); if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }
    private static string Safe(string id)
    {
        if (!Guid.TryParse(id, out var g)) throw new ArgumentException("非法用户 ID");
        return g.ToString("N");
    }
    public void Dispose()
    {
        foreach (var lazy in _dbs.Values) if (lazy is { IsValueCreated: true }) lazy.Value.Dispose();
        _dbs.Clear();
    }
}

/// <summary>
/// 共享项目存储（0.7.0 起）。
///
/// 布局：
/// <code>
/// data/
///   shared/roster.db            团队名册（Team / RosterEntry）—— 跨项目的全局数据
///   projects/&lt;projectId&gt;/
///     project.db                 该项目的文档库 + FTS5
///     materials/                 该项目的资料版本
/// </code>
///
/// **每个共享项目一个独立 SQLite 库**，而不是所有项目挤在一个库里：
/// ① 隔离天然 —— 不会出现「忘了加 projectId 过滤」导致的越权（这正是共享库最怕的坑）；
/// ② 现有 <c>ProjectService</c> 一行不用改 —— 它本来就靠注入 IDocStore/IFullText/materialsRoot，
///    换个实例就是换个项目；
/// ③ 事务边界正好落在项目内 —— 授权变更 + 项目写入 + 审计可以同事务提交。
///
/// 代价：跨项目的「我参与的项目」要遍历各项目库（首批规模小可接受；规模上来再加索引库）。
/// </summary>
public sealed class SharedStores : IDisposable
{
    private readonly string _dataRoot;
    private readonly ConcurrentDictionary<string, Lazy<SqliteDb>> _roster = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<SqliteDb>> _projects = new(StringComparer.Ordinal);

    public SharedStores(string dataRoot)
    {
        _dataRoot = System.IO.Path.Combine(dataRoot, "projects");
        Directory.CreateDirectory(_dataRoot);
        Directory.CreateDirectory(RosterDir);
    }

    /// <summary>团队名册库所在目录（data\shared）。</summary>
    public string RosterDir => System.IO.Path.Combine(System.IO.Path.GetDirectoryName(_dataRoot)!, "shared");

    /// <summary>共享项目根目录（data\projects）。</summary>
    public string Root => _dataRoot;

    public SqliteDb Roster => _roster.GetOrAdd("roster", _ => new Lazy<SqliteDb>(
        () => new SqliteDb(System.IO.Path.Combine(RosterDir, "roster.db")),
        LazyThreadSafetyMode.ExecutionAndPublication)).Value;

    /// <summary>项目 ID 必须是 GUID 形态（服务端生成），杜绝路径穿越。</summary>
    public static string SafeProjectId(string projectId)
    {
        if (!Guid.TryParse(projectId, out var g)) throw new ArgumentException("非法项目 ID");
        return g.ToString("N");
    }

    public string ProjectDir(string projectId) => System.IO.Path.Combine(_dataRoot, SafeProjectId(projectId));

    public SqliteDb Project(string projectId) => _projects.GetOrAdd(SafeProjectId(projectId), id => new Lazy<SqliteDb>(
        () => new SqliteDb(System.IO.Path.Combine(ProjectDir(id), "project.db")),
        LazyThreadSafetyMode.ExecutionAndPublication)).Value;

    /// <summary>项目资料目录（资料版本、正式报告、运行暂存）。</summary>
    public string ProjectMaterials(string projectId) => System.IO.Path.Combine(ProjectDir(projectId), "materials");

    /// <summary>
    /// 把项目库连接移出缓存并关闭：删除共享项目前必须先调，否则 Windows 上库文件被本进程锁住删不掉。
    /// </summary>
    public void ForgetProject(string projectId)
    {
        var id = SafeProjectId(projectId);
        if (_projects.TryRemove(id, out var lazy) && lazy is { IsValueCreated: true }) lazy.Value.Dispose();
    }

    /// <summary>已建库的共享项目 ID（用于「我参与的项目」遍历）。</summary>
    public IEnumerable<string> KnownProjectIds() => Directory.Exists(_dataRoot)
        ? Directory.GetDirectories(_dataRoot).Select(System.IO.Path.GetFileName).Where(x => x != null).Select(x => x!)
        : Array.Empty<string>();

    public void Dispose()
    {
        foreach (var lazy in _roster.Values) if (lazy is { IsValueCreated: true }) lazy.Value.Dispose();
        foreach (var lazy in _projects.Values) if (lazy is { IsValueCreated: true }) lazy.Value.Dispose();
        _roster.Clear(); _projects.Clear();
    }
}
