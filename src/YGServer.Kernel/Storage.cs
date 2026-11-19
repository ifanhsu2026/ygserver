namespace YGServer.Kernel;

/// <summary>文档型存储：每个集合按 id 存 JSON，带两个可过滤键和一个排序键。系统库与每用户库共用此接口。</summary>
public interface IDocStore
{
    T? Get<T>(string coll, string id) where T : class;
    void Put<T>(string coll, string id, T doc, string? key1 = null, string? key2 = null, string? sort = null) where T : class;
    bool Delete(string coll, string id);
    int DeleteWhere(string coll, string key1);
    IReadOnlyList<T> List<T>(string coll, string? key1 = null, string? key2 = null, int limit = 5000, bool descending = false) where T : class;
    int Count(string coll, string? key1 = null);

    /// <summary>
    /// 在**一个事务**里执行若干写入：全部成功才提交，任一异常整体回滚。
    ///
    /// 共享项目的授权变更、项目写入、审计与幂等记录必须同事务提交（产品方案 §5.1），
    /// 否则会出现「权限改了但记录没写」或「记录写了但权限没改」的中间态。
    ///
    /// 语义：
    /// ① 嵌套调用安全 —— 已在事务里时直接执行，由外层事务统一提交/回滚；
    /// ② body 抛异常 → 回滚并把异常继续抛给调用方（不吞异常）；
    /// ③ 线程安全 —— 与本存储的单连接写锁共用一把锁。
    /// </summary>
    T Tx<T>(Func<T> body);
}

public sealed record TextHit(string Kind, string Id, string ProjectId, string Title, string Snippet);

public interface IFullText
{
    void Index(string kind, string id, string projectId, string title, string body);
    void Remove(string kind, string id);
    IReadOnlyList<TextHit> Query(string query, string? projectId = null, string? kind = null, int limit = 20);
}

/// <summary>按用户取得其独立存储（物理隔离的 user.db）。</summary>
public interface IUserStores
{
    IDocStore Docs(string userId);
    IFullText Text(string userId);
    string UserRoot(string userId);
    void Delete(string userId);
}
