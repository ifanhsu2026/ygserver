using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using YGServer.Host;
using YGServer.Infrastructure;
using YGServer.Kernel;
using YGServer.Projects;

namespace YGServer.Tests;

public sealed class WorkItemTests
{
    const string Lead = "11111111-1111-1111-1111-111111111111";
    const string Outsider = "33333333-3333-3333-3333-333333333333";

    sealed class Env : IDisposable
    {
        public TempDir Tmp = new();
        public UserStores Users;
        public SharedStores Shared;
        public ProjectAccess Access;
        public SharedProjectAdmin Admin;
        public SharedFollowUp FollowUp;
        public WorkItemStore Store;

        public Env()
        {
            var paths = new ServerPaths(Tmp.Path);
            Users = new UserStores(paths.Data);
            Shared = new SharedStores(paths.Data);
            var personal = new ProjectServices(Users, new MaterialExtractor());
            Access = new ProjectAccess(personal, Shared, new MaterialExtractor());
            Admin = new SharedProjectAdmin(Access, Shared, new MaterialExtractor());
            Store = new WorkItemStore(Access, Users);
            FollowUp = new SharedFollowUp(Access, Shared, Store);
        }
        public void Dispose() { Shared.Dispose(); Users.Dispose(); Tmp.Dispose(); }
    }

    static SharedProjectMeta SharedProject(Env e)
    {
        var team = e.Admin.CreateTeam("投资一部", "admin");
        e.Admin.AddRoster(team.Id, Lead, "lead", "admin");
        return e.Admin.CreateSharedProject(team.Id, "事项公司", "事项公司", "企业服务", "", Lead, Lead, "user:test");
    }

    [Fact]
    public void 统一事项创建更新与进展历史()
    {
        using var e = new Env();
        var item = e.Store.Create(Lead, new WorkItem { Title = "补齐续约数据", Detail = "拿到前五大客户明细", Owner = "张三", SourceRef = "manual:renewal" }, "user:1");
        var duplicate = e.Store.Create(Lead, new WorkItem { Title = "补齐续约数据", SourceRef = "manual:renewal" }, "user:1");
        Assert.Equal(item.Id, duplicate.Id);

        var updated = e.Store.Update(Lead, item.Id, new WorkItemPatch { Status = "done", Note = "资料已收齐" }, 1, "user:1");
        Assert.Equal("done", updated.Status);
        Assert.Equal(2, updated.Version);
        Assert.Single(e.Store.Progress(Lead, item.Id));
        Assert.Throws<ConflictException>(() => e.Store.Update(Lead, item.Id, new WorkItemPatch { Status = "open" }, 1, "user:1"));
    }

    [Fact]
    public void 会后确认生成关联事项且重复操作幂等()
    {
        using var e = new Env();
        var meta = SharedProject(e);
        var f = e.FollowUp.Submit(meta.ProjectId, FollowUpTypes.ActionItem, "补交财务明细", "周五前", "张三", "周五", DateTimeOffset.UtcNow.AddDays(2), "原文：补交财务明细", "text_line.1", "", "run:1");
        e.FollowUp.ConfirmForUser(Lead, meta.ProjectId, f.Id, "op-1", null, Lead);
        e.FollowUp.ConfirmForUser(Lead, meta.ProjectId, f.Id, "op-1", null, Lead);

        var items = e.Store.List(Lead, meta.ProjectId, null, null);
        var item = Assert.Single(items);
        Assert.Equal($"followup:{f.Id}", item.SourceRef);
        Assert.Equal(meta.ProjectId, item.ProjectId);
        Assert.Null(e.Store.Get(Outsider, item.Id));
    }

    sealed class Scope(ProjectAccess access) : IProjectScope
    {
        public ProjectService? Resolve(string userId, string projectId) => access.Resolve(userId, projectId);
        public IReadOnlyList<(ProjectService Service, Project Project)> ListVisible(string userId) => access.ListVisible(userId);
    }

    [Fact]
    public async Task Agent能记录查询并更新事项()
    {
        using var e = new Env();
        var meta = SharedProject(e);
        var services = new ServiceCollection().AddSingleton<IWorkItemStore>(e.Store).BuildServiceProvider();
        var tools = ProjectTools.Create(new Scope(e.Access));
        var capture = tools.First(x => x.Name == "capture_work_item");
        var context = new ToolContext { UserId = Lead, ProjectId = meta.ProjectId, RunId = Guid.NewGuid(), WorkspaceRoot = "", RunDir = "", Services = services };
        var result = await capture.ExecuteAsync(new JsonObject { ["title"] = "安排客户访谈", ["owner"] = "李四", ["priority"] = "high" }, context, default);
        Assert.True(result.IsSuccess, result.Output);
        var item = Assert.Single(e.Store.List(Lead, meta.ProjectId, null, null));

        var update = tools.First(x => x.Name == "update_work_item");
        var updated = await update.ExecuteAsync(new JsonObject { ["id"] = item.Id, ["status"] = "done", ["note"] = "访谈已安排", ["expected_version"] = 1 }, context, default);
        Assert.True(updated.IsSuccess, updated.Output);
        Assert.Equal("done", e.Store.Get(Lead, item.Id)!.Status);
        var list = tools.First(x => x.Name == "list_work_items");
        var listed = await list.ExecuteAsync(new JsonObject { ["status"] = "done" }, context, default);
        Assert.Contains("安排客户访谈", listed.Output);
    }
}
