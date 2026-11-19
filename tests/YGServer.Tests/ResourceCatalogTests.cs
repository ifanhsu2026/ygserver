using Microsoft.Data.Sqlite;
using Xunit;
using YGServer.Host;
using YGServer.Infrastructure;
using YGServer.Projects;

namespace YGServer.Tests;

public sealed class ResourceCatalogTests
{
    const string Lead = "11111111-1111-1111-1111-111111111111";
    const string Outsider = "33333333-3333-3333-3333-333333333333";

    sealed class Env : IDisposable
    {
        public TempDir Tmp = new();
        public UserStores Users;
        public SharedStores Shared;
        public ProjectServices Personal;
        public ProjectAccess Access;
        public SharedProjectAdmin Admin;
        public SharedResearch Research;
        public ResourceCatalog Catalog;

        public Env()
        {
            var paths = new ServerPaths(Tmp.Path);
            Users = new UserStores(paths.Data);
            Shared = new SharedStores(paths.Data);
            Personal = new ProjectServices(Users, new MaterialExtractor());
            Access = new ProjectAccess(Personal, Shared, new MaterialExtractor());
            Admin = new SharedProjectAdmin(Access, Shared, new MaterialExtractor());
            Research = new SharedResearch(Access, Shared);
            Catalog = new ResourceCatalog(Access, Users, Research);
        }

        public void Dispose() { Shared.Dispose(); Users.Dispose(); Tmp.Dispose(); }
    }

    static (Env e, Project personal, SharedProjectMeta shared) Setup(Env e)
    {
        var personal = e.Personal.For(Lead).Create(new Project { Name = "目录公司", CompanyName = "目录公司" }, "user:1");
        e.Personal.For(Lead).Save(ProjectService.CWorkLog, new WorkLog { ProjectId = personal.Id, Title = "客户复核", Content = "续约率 92%，客户仍在扩购", Tags = new List<string> { "客户" } }, "user:1");
        using (var content = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("客户续约率 92%，今年新增 3 家大客户")))
        {
            var (material, _) = e.Personal.For(Lead).AddMaterialAsync(personal.Id, "客户.txt", content, "客户", "user:1").GetAwaiter().GetResult();
            e.Personal.For(Lead).ExtractAsync(personal.Id, material.Id).GetAwaiter().GetResult();
        }
        e.Personal.For(Lead).AddWebCapture(personal.Id, new WebCapture { Url = "https://example.com/market", Title = "行业规模", Body = "市场规模 100 亿元", Status = "ok" });

        var team = e.Admin.CreateTeam("投资一部", "admin");
        e.Admin.AddRoster(team.Id, Lead, "lead", "admin");
        var shared = e.Admin.CreateSharedProject(team.Id, "共享研究公司", "共享研究公司", "企业服务", "", Lead, Lead, "user:test");
        var thesis = e.Research.CreateThesis(shared.ProjectId, "客户", "头部客户续约率高", ThesisImportance.Normal, Lead, null, new List<string> { "续约率如何统计" }, "run:1");
        var evidenceMaterial = e.Personal.For(Lead).List<Material>(ProjectService.CMaterial, personal.Id)[0];
        e.Research.AddEvidence(shared.ProjectId, thesis.Id, "support", evidenceMaterial.Id, 1, "text_line.1", "客户续约率 92%", "2025", "", "run:1");
        return (e, personal, shared);
    }

    [Fact]
    public void 统一检索能读项目资料与定位()
    {
        using var e = new Env();
        var (_, personal, _) = Setup(e);
        var result = e.Catalog.Search(Lead, "续约率", personal.Id, 20);
        Assert.Contains(result.Items, x => x.Type == "material" && x.Excerpt.Contains("92%"));
        Assert.Contains(result.Items, x => x.Type == "worklog");

        var material = result.Items.First(x => x.Type == "material");
        var read = e.Catalog.Read(Lead, material.Ref, 0, 8000)!;
        Assert.Contains("新增 3 家", read.Excerpt);
        Assert.Equal("text_line", read.LocatorKind);
        Assert.Equal("", read.Locator);
    }

    [Fact]
    public void 共享命题证据可见但外部用户不可见()
    {
        using var e = new Env();
        var (_, _, shared) = Setup(e);
        var result = e.Catalog.Search(Lead, "续约率", shared.ProjectId, 20);
        Assert.Contains(result.Items, x => x.Type == "thesis");
        Assert.Contains(result.Items, x => x.Type == "evidence" && x.Locator == "text_line.1");

        Assert.Throws<NotFoundException>(() => e.Catalog.Search(Outsider, "续约率", shared.ProjectId, 20));
        var reference = result.Items.First(x => x.Type == "thesis").Ref;
        Assert.Null(e.Catalog.Read(Outsider, reference, 0, 100));
    }

    [Fact]
    public void 对话附件与研究索引用同一目录检索()
    {
        using var e = new Env();
        var att = new AttachmentDoc { Id = "a1", ConversationId = "c1", FileName = "访谈.txt", Text = "客户提到国产替代率 51%", ExtractStatus = "done", Path = "a1.txt" };
        e.Users.Docs(Lead).Put("att", att.Id, att, att.ConversationId);
        e.Users.Text(Lead).Index("attachment", att.Id, att.ConversationId, att.FileName, att.Text);
        e.Users.Text(Lead).Index("research", "r1", "", "行业研究", "人工智能行业规模 100 亿元");

        var attachment = e.Catalog.Search(Lead, "国产替代率", null, 20).Items.Single(x => x.Type == "attachment");
        Assert.Contains("51%", e.Catalog.Read(Lead, attachment.Ref, 0, 100)!.Excerpt);
        Assert.Single(e.Catalog.Search(Lead, "人工智能", null, 20).Items, x => x.Type == "research");
    }

    [Fact]
    public void 一个来源失败时其他结果保留并明确标部分成功()
    {
        using var e = new Env();
        var (_, personal, shared) = Setup(e);
        using (var con = new SqliteConnection($"Data Source={Path.Combine(e.Users.UserRoot(Lead), "user.db")}"))
        {
            con.Open();
            using var cmd = con.CreateCommand(); cmd.CommandText = "DROP TABLE fts"; cmd.ExecuteNonQuery();
        }
        var result = e.Catalog.Search(Lead, "续约率", null, 50);
        Assert.Equal("partial", result.Status);
        Assert.NotEmpty(result.Failures);
        Assert.Contains(result.Items, x => x.Type is "thesis" or "evidence");
    }

    [Fact]
    public void 空结果不是失败()
    {
        var outcome = new ResourceSearchOutcome(Array.Empty<ResourceItem>(), Array.Empty<ResourceFailure>());
        Assert.Equal("success", outcome.Status);
    }
}
