using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using YGServer.Host;
using YGServer.Infrastructure;
using YGServer.Kernel;
using YGServer.Projects;

namespace YGServer.Tests;

/// <summary>
/// 项目要素嗅探的验收测试（0.9.5）。
///
/// 钉住：
/// ① **无出处不采信** —— 没有原文选段也没有产出文件的要素不收；
/// ② **公司名必填** —— 没有公司名就没法建项目，直接拒；
/// ③ **幂等** —— 同一份产出里的同一批要素重复提交，不产生第二张卡；
/// ④ **只补空字段** —— 关联已有项目时不覆盖人已经填好的值；
/// ⑤ **匹配只是建议** —— 落地必须由人点确认，处理过的卡不能再处理。
/// </summary>
public sealed class ProjectFactsTests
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

    const string Uid = "11111111-1111-1111-1111-111111111111";

    static ProjectFacts Raw(string company = "中科卫星", string run = "run-1") => new()
    {
        SourceRunId = run,
        CompanyName = company,
        Name = "中科卫星 A 轮",
        Sector = "商业航天",
        Round = "A 轮",
        RaiseAmount = 5000,
        Valuation = 30000,
        AmountUnit = "万元",
        OwnerName = "张三",
        Team = "投资一部",
        OneLinerOpinion = "低轨星座组网需求确定",
        Description = "做卫星制造与组网。",
        SourceQuote = "本轮计划融资 5000 万元，投前估值 3 亿元。",
        SourceArtifact = "中科卫星_单页投资摘要固定格式.html",
    };

    [Fact]
    public void 提交要素卡_落成待确认()
    {
        using var e = new Env();
        var card = e.Facts.Submit(Uid, null, Raw(), "run:1");
        Assert.Equal(ProjectFacts.SPending, card.Status);
        Assert.Equal("中科卫星", card.CompanyName);
        Assert.Equal(5000, card.RaiseAmount);
        Assert.Single(e.Facts.List(Uid));
    }

    [Fact]
    public void 缺公司名_拒收()
    {
        using var e = new Env();
        var ex = Assert.Throws<ArgumentException>(() => e.Facts.Submit(Uid, null, Raw(company: "  "), "run:1"));
        Assert.Contains("公司名称", ex.Message);
        Assert.Empty(e.Facts.List(Uid));
    }

    [Fact]
    public void 无出处_拒收()
    {
        using var e = new Env();
        var f = Raw();
        f.SourceQuote = ""; f.SourceArtifact = "";
        var ex = Assert.Throws<ArgumentException>(() => e.Facts.Submit(Uid, null, f, "run:1"));
        Assert.Contains("出处", ex.Message);
        Assert.Empty(e.Facts.List(Uid));
    }

    [Fact]
    public void 同一份产出重复提交_只有一张卡()
    {
        using var e = new Env();
        var a = e.Facts.Submit(Uid, null, Raw(), "run:1");
        var b = e.Facts.Submit(Uid, null, Raw(), "run:1");
        Assert.Equal(a.Id, b.Id);
        Assert.Single(e.Facts.List(Uid));
    }

    [Fact]
    public void 不同产出的同一要素_是两张卡()
    {
        using var e = new Env();
        e.Facts.Submit(Uid, null, Raw(run: "run-1"), "run:1");
        e.Facts.Submit(Uid, null, Raw(run: "run-2"), "run:2");
        Assert.Equal(2, e.Facts.List(Uid).Count);
    }

    [Fact]
    public void 同一次运行修正要素_生成新卡且保留旧卡()
    {
        using var e = new Env();
        var first = e.Facts.Submit(Uid, null, Raw(), "run:1");
        var changed = Raw();
        changed.Sector = "修正后的赛道";
        changed.SourceQuote = "更新后的原文出处";
        var second = e.Facts.Submit(Uid, null, changed, "run:1");

        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal("商业航天", e.Facts.Get(Uid, first.Id)!.Sector);
        Assert.Equal("修正后的赛道", e.Facts.Get(Uid, second.Id)!.Sector);
        Assert.Equal(2, e.Facts.List(Uid).Count);
    }

    [Fact]
    public void 按公司名匹配本人项目()
    {
        using var e = new Env();
        var svc = e.Personal.For(Uid);
        svc.Create(new Project { Name = "中科卫星 A 轮", CompanyName = "中科卫星" }, "user:1");
        svc.Create(new Project { Name = "别的公司", CompanyName = "别家" }, "user:1");

        var hits = e.Facts.Candidates(Uid, "中科卫星");
        Assert.Single(hits);
        Assert.Equal("中科卫星", hits[0].CompanyName);

        // 大小写与空白不影响匹配
        Assert.Single(e.Facts.Candidates(Uid, " 中科 卫星 "));
        // 没命中
        Assert.Empty(e.Facts.Candidates(Uid, "查无此公司"));
    }

    [Fact]
    public void 关联落地_只补空字段不覆盖已有值()
    {
        using var e = new Env();
        var svc = e.Personal.For(Uid);
        var p = svc.Create(new Project { Name = "中科卫星 A 轮", CompanyName = "中科卫星", Sector = "已填写的赛道" }, "user:1");

        var card = e.Facts.Submit(Uid, null, Raw(), "run:1");
        var (c2, applied) = e.Facts.Apply(Uid, card.Id, "link", p.Id, "user:1");

        Assert.Equal(ProjectFacts.SApplied, c2.Status);
        Assert.Equal("link", c2.ApplyMode);
        Assert.Equal(p.Id, applied.Id);

        var after = svc.Find(p.Id)!;
        Assert.Equal("已填写的赛道", after.Sector);      // 已有值不被覆盖
        Assert.Equal("A 轮", after.Round);                // 空字段被补上
        Assert.Equal(5000, after.RaiseAmount);
        Assert.Equal(30000, after.Valuation);
        Assert.Equal("张三", after.OwnerName);
        // FilledFields 存的是中文字段名（人看的）
        Assert.DoesNotContain("赛道", c2.FilledFields);   // 已有值的字段不算"补了"
        Assert.Contains("轮次", c2.FilledFields);
        Assert.Contains("负责人", c2.FilledFields);
    }

    [Fact]
    public void 新建落地_按要素建出新项目()
    {
        using var e = new Env();
        var svc = e.Personal.For(Uid);
        var card = e.Facts.Submit(Uid, null, Raw(), "run:1");
        var (c2, p) = e.Facts.Apply(Uid, card.Id, "create", null, "user:1");

        Assert.Equal(ProjectFacts.SApplied, c2.Status);
        Assert.Equal("create", c2.ApplyMode);
        Assert.Equal(p.Id, c2.AppliedProjectId);
        Assert.Equal("中科卫星 A 轮", p.Name);
        Assert.Equal("中科卫星", p.CompanyName);
        Assert.Equal("商业航天", p.Sector);
        Assert.Equal(5000, p.RaiseAmount);
        Assert.Single(svc.ListProjects());   // 之前没有项目，现在只有新建的那个
    }

    [Fact]
    public void 处理过的卡不能重复处理()
    {
        using var e = new Env();
        var card = e.Facts.Submit(Uid, null, Raw(), "run:1");
        e.Facts.Apply(Uid, card.Id, "create", null, "user:1");
        Assert.Throws<ConflictException>(() => e.Facts.Apply(Uid, card.Id, "create", null, "user:1"));
    }

    [Fact]
    public void 丢弃后不能再落地()
    {
        using var e = new Env();
        var card = e.Facts.Submit(Uid, null, Raw(), "run:1");
        var d = e.Facts.Discard(Uid, card.Id, "user:1");
        Assert.Equal(ProjectFacts.SDiscarded, d.Status);
        Assert.Throws<ConflictException>(() => e.Facts.Apply(Uid, card.Id, "create", null, "user:1"));
    }

    [Fact]
    public async Task 并发确认同一张卡_只创建一个项目()
    {
        using var e = new Env();
        var card = e.Facts.Submit(Uid, null, Raw(), "run:1");
        const int count = 16;
        using var barrier = new Barrier(count);
        var outcomes = new ConcurrentBag<string>();
        var tasks = Enumerable.Range(0, count).Select(_ => Task.Run(() =>
        {
            barrier.SignalAndWait();
            try { e.Facts.Apply(Uid, card.Id, "create", null, "user:1"); outcomes.Add("applied"); }
            catch (ConflictException) { outcomes.Add("conflict"); }
        })).ToArray();

        await Task.WhenAll(tasks);
        Assert.Single(outcomes, x => x == "applied");
        Assert.Equal(count - 1, outcomes.Count(x => x == "conflict"));
        Assert.Single(e.Personal.For(Uid).ListProjects());
        Assert.Equal(ProjectFacts.SApplied, e.Facts.Get(Uid, card.Id)!.Status);
    }

    [Fact]
    public void 别人的要素卡看不见()
    {
        using var e = new Env();
        const string Other = "22222222-2222-2222-2222-222222222222";
        var card = e.Facts.Submit(Uid, null, Raw(), "run:1");
        Assert.Single(e.Facts.List(Uid));
        Assert.Empty(e.Facts.List(Other));
        Assert.Null(e.Facts.Get(Other, card.Id));
    }

    // ==================== 工具层 ====================

    static ITool FactsTool(Env e)
    {
        var sc = new ServiceCollection();
        sc.AddSingleton<IProjectFactsSink>(e.Facts);
        return ProjectTools.Create(new NoScope()).First(t => t.Name == "submit_project_facts");
    }

    /// <summary>工具的可见性判定用不到（要素不强制绑项目），这里给一个空实现。</summary>
    sealed class NoScope : IProjectScope
    {
        public ProjectService? Resolve(string userId, string projectId) => null;
        public IReadOnlyList<(ProjectService Service, Project Project)> ListVisible(string userId) => Array.Empty<(ProjectService, Project)>();
    }

    static ToolContext Ctx(Env e, string? projectId = null) => new()
    {
        UserId = Uid,
        ProjectId = projectId,
        RunId = Guid.NewGuid(),
        WorkspaceRoot = e.Tmp.Path,
        RunDir = Path.Combine(e.Tmp.Path, "run"),
        Services = new ServiceCollection().AddSingleton<IProjectFactsSink>(e.Facts).BuildServiceProvider(),
    };

    static JsonObject Args(string company = "中科卫星", string quote = "本轮计划融资 5000 万元", string artifact = "中科卫星_一页纸.html")
        => new()
        {
            ["project_id"] = null,
            ["company_name"] = company,
            ["sector"] = "商业航天",
            ["round"] = "A 轮",
            ["raise_amount"] = 5000d,
            ["valuation"] = 30000d,
            ["amount_unit"] = "万元",
            ["owner_name"] = "张三",
            ["one_liner_opinion"] = "需求确定",
            ["source_quote"] = quote,
            ["source_artifact"] = artifact,
        };

    [Fact]
    public async Task 工具_成功提交要素卡()
    {
        using var e = new Env();
        var tool = FactsTool(e);
        var res = await tool.ExecuteAsync(Args(), Ctx(e), CancellationToken.None);
        Assert.True(res.IsSuccess, res.Output);
        var card = Assert.Single(e.Facts.List(Uid));
        Assert.Equal("中科卫星", card.CompanyName);
        Assert.Equal(5000, card.RaiseAmount);
    }

    [Fact]
    public async Task 工具_只有产出文件_通过运行时参数校验并成功提交()
    {
        using var e = new Env();
        var tool = FactsTool(e);
        var args = Args(quote: "");
        Assert.Null(ToolArgs.Validate(tool.Schema, args));
        var res = await tool.ExecuteAsync(args, Ctx(e), CancellationToken.None);

        Assert.True(res.IsSuccess, res.Output);
        var card = Assert.Single(e.Facts.List(Uid));
        Assert.Empty(card.SourceQuote);
        Assert.Equal("中科卫星_一页纸.html", card.SourceArtifact);
    }

    [Fact]
    public async Task 工具_无出处_明确失败()
    {
        using var e = new Env();
        var tool = FactsTool(e);
        var res = await tool.ExecuteAsync(Args(quote: "", artifact: ""), Ctx(e), CancellationToken.None);
        Assert.False(res.IsSuccess);
        Assert.Contains("出处", res.Output);
        Assert.Empty(e.Facts.List(Uid));
    }

    [Fact]
    public async Task 工具_缺公司名_明确失败()
    {
        using var e = new Env();
        var tool = FactsTool(e);
        var res = await tool.ExecuteAsync(Args(company: ""), Ctx(e), CancellationToken.None);
        Assert.False(res.IsSuccess);
        Assert.Contains("公司名称", res.Output);
    }

    [Fact]
    public async Task 工具_金额不是纯数字_明确失败()
    {
        using var e = new Env();
        var tool = FactsTool(e);
        var a = Args();
        a["raise_amount"] = "5000万元";      // 带单位的写法不收
        var res = await tool.ExecuteAsync(a, Ctx(e), CancellationToken.None);
        Assert.False(res.IsSuccess);
        Assert.Contains("纯数字", res.Output);
        Assert.Empty(e.Facts.List(Uid));
    }

    [Fact]
    public async Task 工具_金额是数字字符串_接受()
    {
        using var e = new Env();
        var tool = FactsTool(e);
        var a = Args();
        a["raise_amount"] = "5000";
        var res = await tool.ExecuteAsync(a, Ctx(e), CancellationToken.None);
        Assert.True(res.IsSuccess, res.Output);
        Assert.Equal(5000, Assert.Single(e.Facts.List(Uid)).RaiseAmount);
    }
}
