using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using Xunit;
using YGServer.Host;
using YGServer.Infrastructure;
using YGServer.Projects;

namespace YGServer.Tests;

/// <summary>
/// 0.14.1 的 P0 回归测试：把这一轮复审发现并修掉的缺陷钉死。
///
/// 覆盖五组：
/// ① **结论签发链不能被绕过** —— 重要/关键命题的结论只能团队长签发：
///    PATCH 直改 currentJudgment 与「提案顺带改 importance」两条旁路都要被堵住；
/// ② **成员关系表里不能有幽灵** —— 建共享项目时「创建人也是成员」那条必须用 userId（GUID），
///    不能用审计串（此前线上出现过 userId="admin" 的幽灵行）；
/// ③ **不完整的数据不能下结论** —— 初筛七维不齐时不给推进/观察/拒绝，只列出缺哪几维；
/// ④ **Office 文档解析有规模上限** —— 行数超限显式报错，不静默截断、不把内存撑爆。
/// </summary>
public sealed class P0FixRegressionTests
{
    sealed class Env : IDisposable
    {
        public TempDir Tmp = new();
        public SharedStores Shared;
        public ProjectServices Personal;
        public ProjectAccess Access;
        public SharedProjectAdmin Admin;
        public SharedResearch Research;
        public MaterialExtractor Extractor = new();

        public Env()
        {
            var paths = new ServerPaths(Tmp.Path);
            Shared = new SharedStores(paths.Data);
            Personal = new ProjectServices(new UserStores(paths.Data), Extractor);
            Access = new ProjectAccess(Personal, Shared, Extractor);
            Admin = new SharedProjectAdmin(Access, Shared, Extractor);
            Research = new SharedResearch(Access, Shared);
        }
        public void Dispose() { Shared.Dispose(); Tmp.Dispose(); }
    }

    const string Lead = "11111111-1111-1111-1111-111111111111";
    const string Member = "22222222-2222-2222-2222-222222222222";

    static (Env e, SharedProjectMeta meta) Setup(Env e)
    {
        var team = e.Admin.CreateTeam("投资一部", "admin");
        e.Admin.AddRoster(team.Id, Lead, "lead", "admin");
        e.Admin.AddRoster(team.Id, Member, "member", "admin");
        var meta = e.Admin.CreateSharedProject(team.Id, "A 公司初筛", "A公司", "企业服务", "", Lead, Lead, "user:test");
        e.Admin.AddMembers(meta.ProjectId, new[] { Member }, Lead);
        return (e, meta);
    }

    // ---------- ① 结论签发链 ----------

    /// <summary>重要 / 关键命题的结论，普通成员不能直改（PATCH 旁路）。</summary>
    [Fact]
    public void 重要命题_普通成员不能直改结论_团队长可以()
    {
        using var e = new Env();
        var (_, meta) = Setup(e);
        var thesis = e.Research.CreateThesis(meta.ProjectId, "客户", "头部客户续约率高", ThesisImportance.Important, Member, null, null, "run:1");

        // 普通成员直改结论 → 拒（服务层第二道闸）
        var ex = Assert.Throws<ArgumentException>(() =>
            e.Research.UpdateThesis(meta.ProjectId, thesis.Id, null, null, "我说了算", null, null, null, null, isLead: false, "user:member"));
        Assert.Contains("团队长", ex.Message);

        // 团队长可以
        var ok = e.Research.UpdateThesis(meta.ProjectId, thesis.Id, null, null, "团队长签发的结论", null, null, null, null, isLead: true, "user:lead");
        Assert.Equal("团队长签发的结论", ok.CurrentJudgment);
    }

    /// <summary>一般命题的结论，成员自己可以确认（不能把闸门收得过紧）。</summary>
    [Fact]
    public void 一般命题_成员可以自行确认结论()
    {
        using var e = new Env();
        var (_, meta) = Setup(e);
        var thesis = e.Research.CreateThesis(meta.ProjectId, "客户", "头部客户续约率高", ThesisImportance.Normal, Member, null, null, "run:1");

        var ok = e.Research.UpdateThesis(meta.ProjectId, thesis.Id, null, null, "一般命题，成员自己确认", null, null, null, null, isLead: false, "user:member");
        Assert.Equal("一般命题，成员自己确认", ok.CurrentJudgment);
    }

    /// <summary>提案不能顺带改命题重要性（否则可自行"关掉"签发规则）。</summary>
    [Fact]
    public void 提案采纳_不能顺带改命题重要性()
    {
        using var e = new Env();
        var (_, meta) = Setup(e);
        var thesis = e.Research.CreateThesis(meta.ProjectId, "客户", "头部客户续约率高", ThesisImportance.Normal, Member, null, null, "run:1");

        var payload = new System.Text.Json.Nodes.JsonObject
        {
            ["thesisId"] = thesis.Id,
            ["currentJudgment"] = "顺手写的结论",
            ["importance"] = "critical",
        };
        var proposal = e.Research.SubmitProposal(meta.ProjectId, SharedResearch.KThesis, payload.ToJsonString(), "预览", thesis.Version, Member, "run:1");

        var ex = Assert.Throws<ArgumentException>(() => e.Research.ResolveProposal(meta.ProjectId, proposal.Id, "adopt", "op-1", null, false, "user:member"));
        Assert.Contains("重要性", ex.Message);

        // 命题重要性没被改掉
        Assert.Equal(ThesisImportance.Normal, e.Research.GetThesis(meta.ProjectId, thesis.Id)!.Importance);
    }

    // ---------- ② 幽灵成员 ----------

    /// <summary>
    /// 建共享项目时「创建人也是成员」那条必须用**创建人的 userId（GUID）**：
    /// 负责人≠创建人时，创建人必须在成员表里能查到（否则当场失去项目访问权），
    /// 且成员表里不能出现任何非 GUID 的 userId（幽灵行）。
    /// </summary>
    [Fact]
    public void 建共享项目_创建人按userId入成员表_无幽灵行()
    {
        using var e = new Env();
        var team = e.Admin.CreateTeam("投资一部", "admin");
        e.Admin.AddRoster(team.Id, Lead, "lead", "admin");
        e.Admin.AddRoster(team.Id, Member, "member", "admin");

        // 负责人是 Lead，创建人是 Member（两者不同 → 会额外写一条「创建人也是成员」）
        var meta = e.Admin.CreateSharedProject(team.Id, "B 公司", "B公司", "企业服务", "", Lead, Member, "user:admin");

        var members = e.Shared.Project(meta.ProjectId).List<ProjectMember>(ProjectAccess.CMember, meta.ProjectId, limit: 100);
        var ids = members.Select(m => m.UserId).ToList();

        Assert.Contains(Lead, ids);              // 负责人
        Assert.Contains(Member, ids);            // 创建人（此前写的是审计串，查不到 → 幽灵）
        Assert.DoesNotContain(members, m => !Guid.TryParse(m.UserId, out _));   // 不允许非 GUID 的成员

        // 创建人真的能访问这个项目（成员资格成立）
        Assert.NotNull(e.Access.Resolve(Member, meta.ProjectId));
    }

    // ---------- ③ 初筛：数据不全不下结论 ----------

    /// <summary>七维不齐时不给建议结论，并把缺的维度列出来（缺维不是「很差」）。</summary>
    [Fact]
    public void 初筛维度不齐_不给结论_且列出缺维()
    {
        var note = new ScreeningNote
        {
            Dimensions = new Dictionary<string, int> { [ScreeningDimensions.Market] = 5 },
        };
        var eval = ScreeningEvaluation.Evaluate(note, Array.Empty<RiskFlag>());

        Assert.Equal("", eval.SuggestedOutcome);           // 不给结论
        Assert.Equal(6, eval.MissingDimensions.Count);    // 缺 6 维
        Assert.DoesNotContain(ScreeningDimensions.Market, eval.MissingDimensions);
        Assert.Empty(eval.LowDimensions);                  // 没填的维度不算短板
    }

    /// <summary>七维齐全时结论照常给（不能把闸门收得过紧）。</summary>
    [Fact]
    public void 初筛七维齐全_照常给结论()
    {
        var dims = ScreeningDimensions.All.ToDictionary(k => k, _ => 4);
        var note = new ScreeningNote { Dimensions = dims };
        var eval = ScreeningEvaluation.Evaluate(note, Array.Empty<RiskFlag>());

        Assert.Equal("推进", eval.SuggestedOutcome);
        Assert.Empty(eval.MissingDimensions);
    }

    // ---------- ④ Office 文档解析上限 ----------

    /// <summary>xlsx 行数超上限要显式报错，而不是把整个 sheet 读进内存。</summary>
    [Fact]
    public void xlsx_行数超上限_显式报错()
    {
        using var tmp = new TempDir();
        var path = Path.Combine(tmp.Path, "many-rows.xlsx");
        WriteXlsx(path, 10);

        var ex = Assert.Throws<InvalidOperationException>(() => DocTools.XlsxGrid(path, maxRows: 3));
        Assert.Contains("上限", ex.Message);

        // 上限之内正常解析
        var (headers, rows) = DocTools.XlsxGrid(path, maxRows: 50);
        Assert.Equal("公司名称", headers[0]);
        Assert.Equal(10, rows.Count);
    }

    /// <summary>写一个指定行数的 xlsx（表头 + 数据行）。</summary>
    static void WriteXlsx(string path, int dataRows)
    {
        using var doc = SpreadsheetDocument.Create(path, SpreadsheetDocumentType.Workbook);
        var wbPart = doc.AddWorkbookPart();
        wbPart.Workbook = new Workbook();
        var wsPart = wbPart.AddNewPart<WorksheetPart>();
        var sheetData = new SheetData();
        var header = new Row { RowIndex = 1 };
        header.Append(new Cell { CellReference = "A1", DataType = CellValues.InlineString, InlineString = new InlineString(new Text("公司名称")) });
        sheetData.Append(header);
        for (int i = 0; i < dataRows; i++)
        {
            var row = new Row { RowIndex = (uint)(i + 2) };
            row.Append(new Cell { CellReference = "A" + (i + 2), DataType = CellValues.InlineString, InlineString = new InlineString(new Text("公司" + i)) });
            sheetData.Append(row);
        }
        wsPart.Worksheet = new Worksheet(sheetData);
        var sheets = wbPart.Workbook.AppendChild(new Sheets());
        sheets.Append(new Sheet { Id = wbPart.GetIdOfPart(wsPart), SheetId = 1, Name = "Sheet1" });
        wbPart.Workbook.Save();
    }
}
