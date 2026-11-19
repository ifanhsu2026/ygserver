using Microsoft.Extensions.DependencyInjection;
using Xunit;
using YGServer.Host;
using YGServer.Infrastructure;
using YGServer.Projects;

namespace YGServer.Tests;

/// <summary>
/// 锁序回归测试（0.14.1）。
///
/// 背景：0.14.0 之前，「项目级互等」用一把**独立**的项目锁（ProjectService.LockOf）实现，
/// 而数据库事务自己还持有该库的写锁。两把锁交叉获取就会形成**锁序反转**：
///
///   路径 A（要素落地 Apply）：持 user.db 事务锁 → 要项目锁
///   路径 B（项目字段编辑 Update）：持项目锁 → 要 user.db 锁
///
/// 两把锁是不同的监视器对象、互不可重入且没有超时 → 并发时两个请求线程永久互等，
/// 并连带阻塞该用户整库的其它写入（表现为「服务挂住」，且不会抛任何异常）。
///
/// 修复：项目级互等统一交给数据库事务的写锁（ProjectService 内部改用 _docs.Tx），
/// 全局只剩一把锁，逆序在结构上不可能发生。
///
/// 本测试钉住的是**行为**：并发执行「要素落地」与「项目字段编辑」时，
/// 两者都必须在有限时间内返回，不允许互锁。
/// </summary>
public sealed class LockOrderRegressionTests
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

    const string Uid = "22222222-2222-2222-2222-222222222222";

    static ProjectFacts Card(string company, string run) => new()
    {
        SourceRunId = run,
        CompanyName = company,
        Name = company + " A 轮",
        Sector = "商业航天",
        SourceQuote = "本轮计划融资 5000 万元。",
    };

    /// <summary>
    /// 并发「要素落地（事务内改项目）」与「项目字段编辑」：两条路径都必须在超时内结束。
    /// 修复前这里会互锁（两个线程永久等待），用看门狗兜住而不是让整个测试套件挂死。
    /// </summary>
    [Fact]
    public async Task 要素落地与项目字段编辑并发_不互锁()
    {
        // 注意：这里**故意不用 using** 释放 Env。
        // 若真的发生死锁，库的写锁会被死锁线程永久持有，连 Dispose 都会卡住 → 整个测试宿主挂死、
        // 表现成「测试跑不完」而不是「测试失败」。所以失败路径下宁可泄漏一个临时目录，
        // 也要让断言干净地失败，把问题暴露成一条可读的失败信息。
        var e = new Env();
        var svc = e.Personal.For(Uid);
        var project = svc.Create(new Project { Name = "中科卫星 A 轮", CompanyName = "中科卫星" }, "user:1");

        // 预置一批要素卡：每轮用一张新卡，避免「卡已处理」提前返回掩盖并发。
        var cards = Enumerable.Range(0, 30)
            .Select(i => e.Facts.Submit(Uid, null, Card("中科卫星" + i, "run-" + i), "run:" + i))
            .ToList();

        var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var tasks = new List<Task>();

        for (int i = 0; i < cards.Count; i++)
        {
            var card = cards[i];

            // 路径 A：要素落地 —— 事务内调用项目更新
            tasks.Add(Task.Run(() =>
            {
                try { e.Facts.Apply(Uid, card.Id, "link", project.Id, "user:1"); } catch (Exception) { /* 冲突属预期 */ }
            }, stop.Token));

            // 路径 B：项目字段编辑 —— 项目级临界区内写库
            tasks.Add(Task.Run(() =>
            {
                try { svc.Update(project.Id, p => { p.Sector = "并发编辑-" + i; }, null, "user:1"); } catch (Exception) { /* 冲突属预期 */ }
            }, stop.Token));

            // 让两个线程有机会交叉到「各持一把锁」的瞬间
            await Task.Delay(1);
        }

        var all = Task.WhenAll(tasks);
        var finished = await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(30), stop.Token));
        Assert.True(finished == all, "并发路径疑似互锁：30 秒内未全部返回（修复前为 AB-BA 死锁）");

        // 不能只看「没挂住」：要素落地必须真的生效（原子性没被破坏）。
        var applied = cards.Count(c => e.Facts.Get(Uid, c.Id)!.Status == ProjectFacts.SApplied);
        Assert.True(applied > 0, "要素落地应至少成功一张（并发下允许部分因冲突失败，但不能全失败）");

        e.Dispose();
    }

    /// <summary>
    /// 同一要素卡被并发落地两次：只能有一张成功落地到同一个项目，
    /// 且不得出现「项目字段改了、卡片状态没改」的中间态（事务原子性）。
    /// </summary>
    [Fact]
    public async Task 同一张要素卡并发落地_只成功一次()
    {
        using var e = new Env();
        var svc = e.Personal.For(Uid);
        var project = svc.Create(new Project { Name = "中科卫星 A 轮", CompanyName = "中科卫星" }, "user:1");
        var card = e.Facts.Submit(Uid, null, Card("中科卫星", "run-1"), "run:1");

        var tasks = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            try { e.Facts.Apply(Uid, card.Id, "link", project.Id, "user:1"); return true; }
            catch { return false; }
        })).ToArray();

        var results = await Task.WhenAll(tasks);
        Assert.Equal(1, results.Count(ok => ok));

        // 卡片状态与项目字段必须一致落地（要么都成，要么都没成）
        var st = e.Facts.Get(Uid, card.Id)!.Status;
        var proj = svc.Find(project.Id)!;
        if (st == ProjectFacts.SApplied) Assert.Equal("商业航天", proj.Sector);
        else Assert.NotEqual("商业航天", proj.Sector);
    }
}
