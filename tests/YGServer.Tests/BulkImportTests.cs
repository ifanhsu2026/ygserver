using Xunit;
using YGServer.Host;
using YGServer.Infrastructure;
using YGServer.Projects;

namespace YGServer.Tests;

/// <summary>
/// 台账批量导入的验收测试（0.9.1）。
///
/// 钉住四条口径（抄自瑶光的批量导入）：
/// ① 表头映射**与列顺序无关**；
/// ② 全空行静默跳过，有内容但缺公司名才报错；
/// ③ 重复行默认不勾选（可人工覆盖）；
/// ④ **重跑不重复导入**：同批已成功的行再次导入按「已存在」处理。
/// </summary>
public sealed class BulkImportTests
{
    sealed class Env : IDisposable
    {
        public TempDir Tmp = new();
        public SharedStores Shared;
        public ProjectServices Personal;
        public ProjectAccess Access;
        public SharedProjectAdmin Admin;
        public SharedBulkImport Import;
        public MaterialExtractor Extractor = new();

        public Env()
        {
            var paths = new ServerPaths(Tmp.Path);
            Shared = new SharedStores(paths.Data);
            Personal = new ProjectServices(new UserStores(paths.Data), Extractor);
            Access = new ProjectAccess(Personal, Shared, Extractor);
            Admin = new SharedProjectAdmin(Access, Shared, Extractor);
            Import = new SharedBulkImport(Access, Shared);
        }
        public void Dispose() { Shared.Dispose(); Tmp.Dispose(); }
    }

    const string Lead = "11111111-1111-1111-1111-111111111111";

    static (Env e, SharedProjectMeta meta) Setup(Env e)
    {
        var team = e.Admin.CreateTeam("投资一部", "admin");
        e.Admin.AddRoster(team.Id, Lead, "lead", "admin");
        var meta = e.Admin.CreateSharedProject(team.Id, "示例项目", "", "", "", Lead, Lead, "user:test");
        return (e, meta);
    }

    [Fact]
    public void 表头映射_与列顺序无关()
    {
        var headers = new List<string> { "赛道", "公司名称*", "负责人", "项目名" };
        var map = BulkImportService.MapHeaders(headers);
        Assert.False(map.MissingRequired);
        Assert.Equal("公司名称*", map.Mapping["companyName"]);
        Assert.Equal("项目名", map.Mapping["name"]);
        Assert.Equal("赛道", map.Mapping["sector"]);
        Assert.Equal("负责人", map.Mapping["ownerName"]);
    }

    [Fact]
    public void 表头映射_容忍尾注()
    {
        var headers = new List<string> { "公司名称", "投前估值（万元）", "负责人 (必填)" };
        var map = BulkImportService.MapHeaders(headers);
        // 「公司名称*」匹配不到「公司名称」时，仍应认出来（带 * 的必填标记是模板里的写法）
        Assert.Equal("公司名称", map.Mapping["companyName"]);
        Assert.Equal("投前估值（万元）", map.Mapping["valuation"]);
        Assert.Equal("负责人 (必填)", map.Mapping["ownerName"]);
    }

    [Fact]
    public void 缺公司名_报错_全空行_静默跳过()
    {
        var headers = new List<string> { "公司名称*", "项目名" };
        var rows = new List<List<string>>
        {
            new() { "", "只有项目名" },      // 第 2 行：有内容但缺公司名 → 报错
            new() { "", "" },               // 第 3 行：全空 → 跳过
            new() { "甲公司", "甲项目" },    // 第 4 行：正常
        };
        var map = BulkImportService.MapHeaders(headers);
        var results = BulkImportService.ParseRows(headers, rows, map, new HashSet<string>());

        Assert.Equal(2, results.Count);                 // 全空行不产生结果
        Assert.Equal(2, results[0].RowNumber);
        Assert.Contains("公司名称", results[0].Error!);
        Assert.False(results[0].Selected);
        Assert.Equal(4, results[1].RowNumber);
        Assert.True(results[1].Selected);
    }

    [Fact]
    public void 金额不是数字_该行报错()
    {
        var headers = new List<string> { "公司名称*", "融资金额" };
        var rows = new List<List<string>> { new() { "甲公司", "三千万" } };
        var map = BulkImportService.MapHeaders(headers);
        var results = BulkImportService.ParseRows(headers, rows, map, new HashSet<string>());
        Assert.Contains("融资金额", results[0].Error!);
    }

    [Fact]
    public void 重复行_默认不勾选()
    {
        var headers = new List<string> { "公司名称*", "项目名" };
        var rows = new List<List<string>> { new() { "甲公司", "甲项目" } };
        var map = BulkImportService.MapHeaders(headers);
        var existing = new HashSet<string> { "甲公司|甲项目" };
        var results = BulkImportService.ParseRows(headers, rows, map, existing);
        Assert.True(results[0].Duplicate);
        Assert.False(results[0].Selected);
    }

    [Fact]
    public void 落库_逐行成功_生成项目()
    {
        using var e = new Env();
        var (_, meta) = Setup(e);
        var headers = new List<string> { "公司名称*", "项目名", "赛道", "负责人" };
        var rows = new List<List<string>>
        {
            new() { "甲公司", "甲项目", "企业软件", "张三" },
            new() { "乙公司", "乙项目", "医疗", "李四" },
        };
        var map = BulkImportService.MapHeaders(headers);
        var parsed = BulkImportService.ParseRows(headers, rows, map, new HashSet<string>());
        var applied = e.Import.Apply(meta.ProjectId, parsed, "batch-1", "venture-standard", "线索", "admin");

        Assert.Equal(2, applied.Count);
        Assert.All(applied, r => Assert.Equal("imported", r.Outcome));
        var svc = e.Access.SharedService(meta.ProjectId)!;
        var projects = svc.ListProjects();
        // 示例项目 + 导入的两个
        Assert.Equal(3, projects.Count);
        Assert.Contains(projects, p => p.CompanyName == "甲公司" && p.Sector == "企业软件" && p.OwnerName == "张三");
    }

    [Fact]
    public void 重跑_不重复导入()
    {
        using var e = new Env();
        var (_, meta) = Setup(e);
        var headers = new List<string> { "公司名称*", "项目名" };
        var rows = new List<List<string>> { new() { "甲公司", "甲项目" } };
        var map = BulkImportService.MapHeaders(headers);
        var parsed = BulkImportService.ParseRows(headers, rows, map, new HashSet<string>());

        var first = e.Import.Apply(meta.ProjectId, parsed, "batch-2", "venture-standard", "线索", "admin");
        Assert.Equal("imported", first[0].Outcome);

        // 同批重跑 → 不再生成第二个项目
        var parsed2 = BulkImportService.ParseRows(headers, rows, map, new HashSet<string>());
        parsed2[0].Selected = true;   // 人工仍勾选（模拟用户直接再点一次导入）
        var second = e.Import.Apply(meta.ProjectId, parsed2, "batch-2", "venture-standard", "线索", "admin");
        Assert.Equal("exists", second[0].Outcome);

        var svc = e.Access.SharedService(meta.ProjectId)!;
        Assert.Equal(2, svc.ListProjects().Count);   // 示例项目 + 1 个导入项目，没有第二份
    }

    [Fact]
    public void 有错误的行_不落库_不影响其它行()
    {
        using var e = new Env();
        var (_, meta) = Setup(e);
        var headers = new List<string> { "公司名称*", "项目名", "融资金额" };
        var rows = new List<List<string>>
        {
            new() { "", "缺公司名的行", "100" },
            new() { "乙公司", "乙项目", "200" },
        };
        var map = BulkImportService.MapHeaders(headers);
        var parsed = BulkImportService.ParseRows(headers, rows, map, new HashSet<string>());
        var applied = e.Import.Apply(meta.ProjectId, parsed, "batch-3", "venture-standard", "线索", "admin");

        Assert.Equal("failed", applied[0].Outcome);
        Assert.Equal("imported", applied[1].Outcome);   // 另一行照样导入
        var svc = e.Access.SharedService(meta.ProjectId)!;
        Assert.Contains(svc.ListProjects(), p => p.CompanyName == "乙公司");
    }

    [Fact]
    public void 模板CSV_含表头与示例行()
    {
        var bytes = SharedBulkImport.TemplateCsv();
        var text = System.Text.Encoding.UTF8.GetString(bytes);
        Assert.Contains("公司名称*", text);
        Assert.Contains("示例公司", text);
    }
}
