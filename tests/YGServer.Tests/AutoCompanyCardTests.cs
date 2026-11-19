using Xunit;
using YGServer.Host;
using YGServer.Infrastructure;
using YGServer.Projects;

namespace YGServer.Tests;

/// <summary>
/// 「搜索公司之后自动建立项目卡片」的验收测试（0.15.0）。
///
/// 钉住六件事：
/// ① **能建卡**：公司名 + 出处齐了 → 生成一张 pending 待确认卡；
/// ② **没出处不建**（无出处就是编的）；
/// ③ **已有同名项目不建卡** —— 否则每搜一次就多一张要人丢弃的噪声卡；
/// ④ **幂等**：同一（公司名 + 出处）重复触发只产生一张卡；
/// ⑤ **形态闸门**：赛道词 / 数字 / 带空格的不当成公司；
/// ⑥ **Agent 收尾兜底**：只认 web_search 检索词、必须出现在最终回答里、模型已交过就不重复建。
/// </summary>
public sealed class AutoCompanyCardTests
{
    sealed class Env : IDisposable
    {
        public TempDir Tmp = new();
        public UserStores Users;
        public ProjectServices Personal;
        public ProjectFactsService Facts;
        public MaterialExtractor Extractor = new();

        public Env()
        {
            var paths = new ServerPaths(Tmp.Path);
            Users = new UserStores(paths.Data);
            Personal = new ProjectServices(Users, Extractor);
            Facts = new ProjectFactsService(Users, Personal);
        }
        public void Dispose() { Users.Dispose(); Tmp.Dispose(); }
    }

    const string Uid = "44444444-4444-4444-4444-444444444444";

    // ---------- ① 能建卡 ----------

    [Fact]
    public void 搜索公司后自动建卡_生成待确认卡()
    {
        using var e = new Env();
        var r = e.Facts.AutoCard(Uid, "星海智能", "网页快照·星海智能官网", "星海智能成立于 2019 年，主营工业机器人。", "tester", ProjectFacts.SourceSearch);

        Assert.NotNull(r.Card);
        Assert.True(r.Created);
        Assert.Null(r.ExistingProject);
        Assert.Equal(ProjectFacts.SPending, r.Card!.Status);       // 只是待确认，不直接落项目
        Assert.Equal("星海智能", r.Card.CompanyName);
        Assert.Equal("网页快照·星海智能官网", r.Card.SourceArtifact);
        Assert.Equal(ProjectFacts.SourceSearch, r.Card.SourceKind);
        Assert.Single(e.Facts.List(Uid));
    }

    // ---------- ② 没出处不建卡 ----------

    [Fact]
    public void 自动建卡_没有出处_拒绝()
    {
        using var e = new Env();
        var ex = Assert.Throws<ArgumentException>(() => e.Facts.AutoCard(Uid, "星海智能", "", "", "tester"));
        Assert.Contains("出处", ex.Message);
        Assert.Empty(e.Facts.List(Uid));
    }

    // ---------- ③ 已有同名项目不建卡 ----------

    [Fact]
    public void 自动建卡_已有同名项目_不建卡()
    {
        using var e = new Env();
        e.Personal.For(Uid).Create(new Project { Name = "星海智能 A 轮", CompanyName = "星海智能" }, "tester");

        var r = e.Facts.AutoCard(Uid, "星海智能", "网页快照·官网", "星海智能成立于 2019 年。", "tester");

        Assert.Null(r.Card);                 // 不建卡
        Assert.NotNull(r.ExistingProject);   // 指向已有项目
        Assert.Equal("星海智能", r.ExistingProject!.CompanyName);
        Assert.Empty(e.Facts.List(Uid));     // 一张卡都没产生
    }

    // ---------- ④ 幂等 ----------

    [Fact]
    public void 自动建卡_同一公司同一出处_只产生一张卡()
    {
        using var e = new Env();
        var a = e.Facts.AutoCard(Uid, "星海智能", "网页快照·官网", "星海智能成立于 2019 年。", "tester");
        var b = e.Facts.AutoCard(Uid, "星海智能", "网页快照·官网", "星海智能成立于 2019 年。", "tester");

        Assert.True(a.Created);
        Assert.False(b.Created);             // 第二次命中幂等，没新建
        Assert.Equal(a.Card!.Id, b.Card!.Id);
        Assert.Single(e.Facts.List(Uid));
    }

    // ---------- ⑤ 形态闸门 ----------

    [Theory]
    [InlineData("星海智能科技", true)]     // 带公司后缀
    [InlineData("星海智能有限公司", true)]
    [InlineData("Acme Robotics Inc", true)]
    [InlineData("星海智能", false)]         // 没后缀：Agent 路径不认（检索路径认）
    [InlineData("低空经济", false)]
    [InlineData("2024 融资统计", false)]
    [InlineData("宁德", false)]             // 太短
    public void 公司名形态判定_只认带公司后缀的(string name, bool expected)
        => Assert.Equal(expected, ProjectFactsService.LooksLikeCompany(name));

    [Theory]
    [InlineData("宁德时代", true)]          // 没后缀但是公司：检索路径要认
    [InlineData("星海智能", true)]
    [InlineData("低空经济", false)]         // 赛道词：不开卡
    [InlineData("2024 融资统计", false)]    // 含数字：不开卡
    [InlineData("新能源 产业", false)]
    public void 检索词能否当公司_排除赛道词与数字(string name, bool expected)
        => Assert.Equal(expected, ProjectFactsService.CouldBeCompany(name));

    // ---------- ⑥ Agent 收尾兜底 ----------

    [Fact]
    public void 收尾兜底_只认web_search检索词且必须出现在最终回答里()
    {
        using var e = new Env();

        // 搜了、但最终回答里没提 → 不建卡
        var none = e.Facts.SniffCompanyCandidates("这轮没提到具体公司。", new[] { "星海智能有限公司" }, false);
        Assert.Empty(none);

        // 搜了、最终回答里提到了 → 建卡候选
        var hits = e.Facts.SniffCompanyCandidates("星海智能有限公司这轮完成了尽调。", new[] { "星海智能有限公司" }, false);
        Assert.Single(hits);
        Assert.Equal("星海智能有限公司", hits[0].Company);
        Assert.Contains("星海智能有限公司", hits[0].Quote);
    }

    [Fact]
    public void 收尾兜底_模型已自己交过要素卡_不再自动建()
    {
        using var e = new Env();
        var hits = e.Facts.SniffCompanyCandidates("星海智能有限公司这轮完成了尽调。", new[] { "星海智能有限公司" }, alreadySubmitted: true);
        Assert.Empty(hits);
    }

    [Fact]
    public void 收尾兜底_赛道词不建卡_每轮最多两张()
    {
        using var e = new Env();
        var queries = new[] { "低空经济", "商业航天", "星海智能有限公司", "云海数据科技有限公司", "某某制造有限公司" };
        var hits = e.Facts.SniffCompanyCandidates("本轮研究了星海智能有限公司、云海数据科技有限公司与某某制造有限公司。", queries, false);

        Assert.Equal(2, hits.Count);                                   // 每轮最多两张
        Assert.All(hits, h => Assert.EndsWith("有限公司", h.Company));  // 赛道词不在其中
    }

    [Fact]
    public void 收尾兜底_建出来的卡仍需人确认才落项目()
    {
        using var e = new Env();
        var card = e.Facts.AutoCard(Uid, "星海智能有限公司", "星海智能_单页.pdf", "星海智能有限公司完成 A 轮融资。", "auto:tester", ProjectFacts.SourceAuto);

        Assert.Equal(ProjectFacts.SPending, card.Card!.Status);
        Assert.Empty(e.Personal.For(Uid).ListProjects());   // 还没落进项目库
    }
}
