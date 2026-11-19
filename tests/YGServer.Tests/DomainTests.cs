using System.Text;
using YGServer.Host;
using YGServer.Infrastructure;
using YGServer.Kernel;
using YGServer.Projects;

namespace YGServer.Tests;

public class InfraTests
{
    [Theory] // I-03
    [InlineData("../x")] [InlineData("a/../../x")] [InlineData("C:\\Windows")] [InlineData("\\\\srv\\share\\f")] [InlineData("//srv/share")]
    [InlineData("/etc/passwd")] [InlineData("f.txt:ads")] [InlineData("CON")] [InlineData("nul.txt")] [InlineData("dir/COM1")] [InlineData("name.")] [InlineData("name ")]
    public void WorkspaceScope_Rejects(string rel)
    {
        using var t = new TempDir();
        Assert.Throws<WorkspaceException>(() => WorkspaceScope.Resolve(t.Path, rel));
    }

    [Fact]
    public void WorkspaceScope_AllowsNormalAndNested()
    {
        using var t = new TempDir();
        var p = WorkspaceScope.Resolve(t.Path, "报告/2026/a.docx");
        Assert.StartsWith(Path.GetFullPath(t.Path), p);
        Assert.Equal(Path.GetFullPath(t.Path), WorkspaceScope.Resolve(t.Path, "."));
        Assert.Equal("报告/2026/a.docx", WorkspaceScope.Relative(t.Path, p));
    }

    [Fact]
    public void WorkspaceScope_RejectsSymlinkEscape()
    {
        if (OperatingSystem.IsWindows()) return;
        using var t = new TempDir(); using var outside = new TempDir();
        Directory.CreateSymbolicLink(Path.Combine(t.Path, "link"), outside.Path);
        Assert.Throws<WorkspaceException>(() => WorkspaceScope.Resolve(t.Path, "link/secret.txt"));
    }

    [Fact]
    public async Task FileTools_WriteReadReplace_AndTrackArtifacts()
    {
        using var t = new TempDir();
        var tools = FileTools.Create().ToDictionary(x => x.Name);
        var ctx = new ToolContext { UserId = "u", WorkspaceRoot = t.Path, RunDir = t.Sub("run"), RootRunId = Guid.NewGuid() };
        var w = await tools["write_file"].ExecuteAsync(new() { ["path"] = "a/b.txt", ["content"] = "你好世界 你好" }, ctx, default);
        Assert.True(w.IsSuccess); Assert.Contains("a/b.txt", ctx.Artifacts);
        var empty = await tools["write_file"].ExecuteAsync(new() { ["path"] = "e.txt", ["content"] = "" }, ctx, default);
        Assert.False(empty.IsSuccess);
        var ambiguous = await tools["replace_content"].ExecuteAsync(new() { ["path"] = "a/b.txt", ["old"] = "你好", ["new"] = "再见" }, ctx, default);
        Assert.Equal("ambiguous", ambiguous.ErrorCode);
        var all = await tools["replace_content"].ExecuteAsync(new() { ["path"] = "a/b.txt", ["old"] = "你好", ["new"] = "再见", ["replace_all"] = true }, ctx, default);
        Assert.True(all.IsSuccess);
        Assert.Equal("再见世界 再见", (await tools["read_file"].ExecuteAsync(new() { ["path"] = "a/b.txt" }, ctx, default)).Output);
        var bad = await tools["read_file"].ExecuteAsync(new() { ["path"] = "../x" }, ctx, default);
        Assert.Equal("path_denied", bad.ErrorCode);
        var grep = await tools["grep_content"].ExecuteAsync(new() { ["query"] = "世界" }, ctx, default);
        Assert.Contains("a/b.txt:1", grep.Output);
    }

    [Theory] // I-05
    [InlineData("127.0.0.1")] [InlineData("10.1.2.3")] [InlineData("192.168.1.1")] [InlineData("172.20.0.1")] [InlineData("169.254.169.254")] [InlineData("::1")] [InlineData("fe80::1")] [InlineData("::ffff:127.0.0.1")] [InlineData("100.64.0.1")]
    public void SsrfGuard_BlocksPrivateAddresses(string ip) => Assert.True(SsrfGuard.IsBlocked(System.Net.IPAddress.Parse(ip)));

    [Fact]
    public async Task SsrfGuard_BlocksLiteralAndAllowsPublicLiteral()
    {
        Assert.NotNull(await SsrfGuard.CheckAsync(new Uri("http://169.254.169.254/latest/meta-data"), default));
        Assert.NotNull(await SsrfGuard.CheckAsync(new Uri("http://localhost:8080/"), default));
        Assert.NotNull(await SsrfGuard.CheckAsync(new Uri("ftp://example.com/"), default));
        Assert.Null(await SsrfGuard.CheckAsync(new Uri("http://8.8.8.8/"), default));
    }

    [Fact]
    public void Sqlite_ChineseFullText_AndDocs()
    {
        using var t = new TempDir(); using var db = new SqliteDb(Path.Combine(t.Path, "x.db"));
        db.Index("material", "m1", "p1", "财务报表", "公司2025年营业收入同比增长百分之三十，新能源材料业务贡献显著");
        db.Index("material", "m2", "p2", "法务", "股权结构穿透与代持核查");
        Assert.Contains(db.Query("新能源材料"), h => h.Id == "m1");
        Assert.Contains(db.Query("营业收入"), h => h.Id == "m1");
        Assert.DoesNotContain(db.Query("营业收入", "p2"), h => h.Id == "m1");
        Assert.Empty(db.Query("   "));
        Assert.Equal("财务报表", db.Query("营业收入")[0].Title);
        db.Remove("material", "m1"); Assert.Empty(db.Query("营业收入"));
        db.Put("c", "1", new TeamMember { Name = "张三" }, "k", null, "a");
        Assert.Equal("张三", db.Get<TeamMember>("c", "1")!.Name); Assert.Equal(1, db.Count("c", "k"));
        db.DeleteWhere("c", "k"); Assert.Null(db.Get<TeamMember>("c", "1"));
    }

    [Fact]
    public void Sqlite_BackupProducesReadableSnapshot_AndRejectsNewerSchema()
    {
        using var t = new TempDir(); var path = Path.Combine(t.Path, "x.db");
        using (var db = new SqliteDb(path)) { db.Put("c", "1", new TeamMember { Name = "李四" }); db.BackupTo(Path.Combine(t.Path, "snap", "x.db")); }
        using (var snap = new SqliteDb(Path.Combine(t.Path, "snap", "x.db"))) Assert.Equal("李四", snap.Get<TeamMember>("c", "1")!.Name);
        using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}")) { c.Open(); var cmd = c.CreateCommand(); cmd.CommandText = "UPDATE schema_version SET v=99"; cmd.ExecuteNonQuery(); }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Assert.Throws<InvalidOperationException>(() => new SqliteDb(path));
    }

    [Fact]
    public void UserStores_AreIsolatedPerUser()
    {
        using var t = new TempDir(); using var us = new UserStores(t.Path);
        var a = Guid.NewGuid().ToString(); var b = Guid.NewGuid().ToString();
        us.Docs(a).Put("c", "1", new TeamMember { Name = "A的" });
        Assert.Null(us.Docs(b).Get<TeamMember>("c", "1"));
        Assert.NotEqual(us.UserRoot(a), us.UserRoot(b));
        Assert.Throws<ArgumentException>(() => us.Docs("../evil"));
    }

    [Fact]
    public void SecretProtector_RoundTrip_AndMask()
    {
        var s = SecretProtector.Protect("sk-abcdef123456");
        Assert.DoesNotContain("abcdef", s); Assert.Equal("sk-abcdef123456", SecretProtector.Unprotect(s));
        Assert.Equal("sk-****3456", SecretProtector.Mask("sk-abcdef123456")); Assert.Equal("", SecretProtector.Protect(""));
    }

    [Fact]
    public async Task Extractor_Docx_Xlsx_Text_RoundTrip()
    {
        using var t = new TempDir(); var ex = new MaterialExtractor();
        var docx = Path.Combine(t.Path, "a.docx"); DocTools.WriteDocx(docx, "# 标题\n正文第一段\n- 要点一");
        var r1 = await ex.ExtractAsync(docx, "a.docx", default);
        Assert.Equal("done", r1.Status); Assert.Contains("正文第一段", r1.Text); Assert.Contains("要点一", r1.Text);
        var xlsx = Path.Combine(t.Path, "a.xlsx"); DocTools.WriteXlsx(xlsx, "项目\t金额\n甲\t100\n乙\t200");
        var r2 = await ex.ExtractAsync(xlsx, "a.xlsx", default);
        Assert.Equal("done", r2.Status); Assert.Contains("乙", r2.Text); Assert.Contains("200", r2.Text);
        var txt = Path.Combine(t.Path, "a.txt"); File.WriteAllText(txt, "纯文本");
        var r3 = await ex.ExtractAsync(txt, "a.txt", default);
        Assert.Equal("done", r3.Status); Assert.Equal("纯文本", r3.Text);
        var png = Path.Combine(t.Path, "a.png"); File.WriteAllBytes(png, new byte[] { 1, 2, 3 });
        Assert.Equal("ocr_unavailable", (await ex.ExtractAsync(png, "a.png", default)).Status);
    }

    [Fact]
    public async Task GenerateDocument_Formats_AndPdfFallbackWithoutRenderer()
    {
        using var t = new TempDir();
        // allowSystemBrowser:false —— 强制走「渲染包未安装」降级路径，不依赖机器上是否装了浏览器
        var tool = DocTools.Create(t.Sub("addons"), allowSystemBrowser: false).First(x => x.Name == "generate_document");
        var ctx = new ToolContext { UserId = "u", WorkspaceRoot = t.Sub("ws"), RunDir = t.Sub("run"), RootRunId = Guid.NewGuid() };
        Assert.True((await tool.ExecuteAsync(new() { ["filename"] = "r", ["format"] = "docx", ["content"] = "# 报告\n内容" }, ctx, default)).IsSuccess);
        Assert.True(File.Exists(Path.Combine(ctx.WorkspaceRoot, "r.docx")));
        var pdf = await tool.ExecuteAsync(new() { ["filename"] = "p.pdf", ["format"] = "pdf", ["content"] = "# 报告" }, ctx, default);
        Assert.Contains("渲染包未安装", pdf.Output); Assert.True(File.Exists(Path.Combine(ctx.WorkspaceRoot, "p.html"))); Assert.False(File.Exists(Path.Combine(ctx.WorkspaceRoot, "p.pdf")));
        var bad = await tool.ExecuteAsync(new() { ["filename"] = "../x", ["format"] = "docx", ["content"] = "x" }, ctx, default);
        Assert.Equal("path_denied", bad.ErrorCode);
    }

    [Fact]
    public async Task GenerateDocument_有渲染器时产出真实PDF()
    {
        var renderer = PdfRenderer.FindSystemBrowser();
        if (renderer == null) return; // 机器上没有 Chromium 内核浏览器时跳过
        using var t = new TempDir();
        var tool = DocTools.Create(t.Sub("addons")).First(x => x.Name == "generate_document");
        var ctx = new ToolContext { UserId = "u", WorkspaceRoot = t.Sub("ws"), RunDir = t.Sub("run"), RootRunId = Guid.NewGuid() };
        var res = await tool.ExecuteAsync(new() { ["filename"] = "out.pdf", ["format"] = "pdf", ["content"] = "# 晶圆代工行业研究\n\n正文内容。", ["page_format"] = "a4_portrait" }, ctx, default);
        Assert.True(res.IsSuccess, res.Output);
        var pdfPath = Path.Combine(ctx.WorkspaceRoot, "out.pdf");
        Assert.True(File.Exists(pdfPath));
        var head = System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(pdfPath), 0, 5);
        Assert.Equal("%PDF-", head);
        Assert.True(new FileInfo(pdfPath).Length > 1000);
    }

    [Fact]
    public void FileResources_LoadsSkillsAndStandards_AndPicksUpChanges()
    {
        using var t = new TempDir(); Directory.CreateDirectory(Path.Combine(t.Path, "skills", "s1")); Directory.CreateDirectory(Path.Combine(t.Path, "standards"));
        File.WriteAllText(Path.Combine(t.Path, "skills", "s1", "SKILL.md"), "---\nid: s1\nname: 研究方法\ndescription: 做行业研究\n---\n正文步骤");
        File.WriteAllText(Path.Combine(t.Path, "standards", "N-01.md"), "---\nid: N-01\ntitle: 规范一\nsummary: 摘要\n---\n条款");
        var r = new FileResources(t.Path);
        Assert.Equal("研究方法", r.Skills(new[] { "s1" })[0].Name); Assert.Equal("正文步骤", r.SkillBody("研究方法")!.Trim()); Assert.Equal("条款", r.StandardBody("N-01")!.Trim());
        Assert.Contains(r.SearchSkills("行业研究", new[] { "s1" }, 3), x => x.Id == "s1");
        Thread.Sleep(1100);
        File.WriteAllText(Path.Combine(t.Path, "standards", "N-01.md"), "---\nid: N-01\ntitle: 规范一\nsummary: 摘要\n---\n新条款");
        Assert.Equal("新条款", r.StandardBody("N-01")!.Trim());
        Assert.Contains("YGServer", new FileResources(Path.Combine(t.Path, "none")).Foundation);
    }

    [Fact]
    public void SystemStore_UserByLogin_PrefersActiveAccountOverDisabledDuplicate()
    {
        // reset-admin 只停用管理员、不释放登录名；随后用同名重建会产生两条同 login 记录。
        // 登录解析必须命中 active 的那条，否则新管理员永远登不上。
        using var t = new TempDir();
        using var sys = new SystemStore(t.Path);
        var old = new UserAccount { Login = "admin", DisplayName = "旧", Role = "admin", Status = "disabled", PasswordHash = "x", CreatedAt = DateTimeOffset.UtcNow.AddDays(-1) };
        var fresh = new UserAccount { Login = "admin", DisplayName = "新", Role = "admin", Status = "active", PasswordHash = "y", CreatedAt = DateTimeOffset.UtcNow };
        sys.SaveUser(old); sys.SaveUser(fresh);

        var found = sys.UserByLogin("admin");
        Assert.NotNull(found);
        Assert.Equal("新", found!.DisplayName);
        Assert.Equal("active", found.Status);
        Assert.Equal(2, sys.Users().Count);
        Assert.False(sys.HasAdmin() == false);   // 存在 active 管理员
    }
}

public class ProjectTests : IDisposable
{
    readonly TempDir _t = new(); readonly SqliteDb _db; readonly ProjectService _svc;
    public ProjectTests() { _db = new SqliteDb(Path.Combine(_t.Path, "u.db")); _svc = new ProjectService(_db, _db, Path.Combine(_t.Path, "mat"), new MaterialExtractor()); }
    public void Dispose() { _db.Dispose(); _t.Dispose(); }
    Project NewProject() => _svc.Create(new Project { Name = "星辰科技", CompanyName = "星辰科技有限公司" }, "user:1");

    [Fact] // F-05
    public void StageGates_ScreeningToInternalPitch_RequiresAdvanceNote_AndNoBlockingRisk()
    {
        var p = NewProject();
        _svc.ChangeStage(p.Id, Stages.Screening, "", null, "user:1");
        var ex = Assert.Throws<StageRejectedException>(() => _svc.ChangeStage(p.Id, Stages.InternalPitch, "", null, "user:1"));
        Assert.Contains(ex.Check.Reasons, r => r.Contains("初筛"));
        _svc.Save(ProjectService.CScreening, new ScreeningNote { ProjectId = p.Id, Outcome = "推进", Reason = "赛道契合" }, "user:1");
        _svc.Save(ProjectService.CRisk, new RiskFlag { ProjectId = p.Id, Category = "诚信", Description = "创始人履历存疑" }, "user:1");
        var ex2 = Assert.Throws<StageRejectedException>(() => _svc.ChangeStage(p.Id, Stages.InternalPitch, "", null, "user:1"));
        Assert.Contains(ex2.Check.Reasons, r => r.Contains("阻断类红旗"));
        var risk = _svc.List<RiskFlag>(ProjectService.CRisk, p.Id)[0]; risk.Status = "已处理"; _svc.Save(ProjectService.CRisk, risk, "user:1");
        Assert.Equal(Stages.InternalPitch, _svc.ChangeStage(p.Id, Stages.InternalPitch, "", null, "user:1").Stage);
        Assert.Contains(_svc.Activity(p.Id), a => a.Action == "project.stage" && a.Detail.Contains("立项"));
    }

    [Fact] // F-06
    public void Rejection_RequiresReason_AndIllegalTransitionsRefused()
    {
        var p = NewProject();
        _svc.ChangeStage(p.Id, Stages.Screening, "", null, "u");
        Assert.Throws<StageRejectedException>(() => _svc.ChangeStage(p.Id, Stages.Rejected, " ", null, "u"));
        Assert.Equal(Stages.Rejected, _svc.ChangeStage(p.Id, Stages.Rejected, "估值过高", null, "u").Stage);
        Assert.Throws<StageRejectedException>(() => _svc.ChangeStage(p.Id, Stages.Diligence, "", null, "u"));
        Assert.Equal(Stages.Archived, _svc.ChangeStage(p.Id, Stages.Archived, "", null, "u").Stage);
        Assert.Empty(VentureWorkflow.Targets(Stages.Archived));
        Assert.Equal(24, VentureWorkflow.Transitions.Count);
    }

    [Fact]
    public async Task FullPipeline_ThroughToInvested_WithGates()
    {
        var p = NewProject(); string S(string to, string r = "") => _svc.ChangeStage(p.Id, to, r, null, "u").Stage;
        S(Stages.Screening);
        _svc.Save(ProjectService.CScreening, new ScreeningNote { ProjectId = p.Id, Outcome = "推进", Reason = "好" }, "u"); S(Stages.InternalPitch);
        Assert.Throws<StageRejectedException>(() => S(Stages.Diligence));
        _svc.Update(p.Id, x => { x.OneLinerOpinion = "高成长"; x.SupportPoints = new() { "a" }; x.OpposePoints = new() { "b" }; }, null, "u"); S(Stages.Diligence);
        var urgent = _svc.Save(ProjectService.CTask, new ProjTask { ProjectId = p.Id, Title = "核验股权", Priority = "紧急" }, "u");
        Assert.Contains(Assert.Throws<StageRejectedException>(() => S(Stages.Ic)).Check.Reasons, r => r.Contains("资料库"));
        var (mat, dup) = await _svc.AddMaterialAsync(p.Id, "bp.txt", new MemoryStream(Encoding.UTF8.GetBytes("商业计划书内容")), "市场", "u"); Assert.False(dup);
        Assert.Contains(Assert.Throws<StageRejectedException>(() => S(Stages.Ic)).Check.Reasons, r => r.Contains("紧急尽调任务"));
        urgent.Status = "完成"; _svc.Save(ProjectService.CTask, urgent, "u"); S(Stages.Ic);
        Assert.Throws<StageRejectedException>(() => S(Stages.Closing));
        var (dm, _) = await _svc.AddMaterialAsync(p.Id, "ic.txt", new MemoryStream(Encoding.UTF8.GetBytes("决议材料")), "其他", "u");
        _svc.Save(ProjectService.CIc, new ICResolution { ProjectId = p.Id, Outcome = "通过", Date = DateTimeOffset.UtcNow, MaterialId = dm.Id }, "u"); S(Stages.Closing);
        Assert.Contains(Assert.Throws<StageRejectedException>(() => S(Stages.Invested)).Check.Reasons, r => r.Contains("已签署"));
        var (ts, _) = await _svc.AddMaterialAsync(p.Id, "ts.txt", new MemoryStream(Encoding.UTF8.GetBytes("TS")), "交易文件", "u"); ts.Signed = true; _svc.Save(ProjectService.CMaterial, ts, "u");
        Assert.Equal(Stages.Invested, S(Stages.Invested)); S(Stages.PostInvestment); Assert.Equal(Stages.Review, S(Stages.Review));
    }

    [Fact]
    public void GeneralTemplate_AllowsFreeStatusSwitch()
    {
        var p = _svc.Create(new Project { Name = "日常", Template = "general" }, "u");
        Assert.Equal("planning", p.Stage);
        Assert.Equal("completed", _svc.ChangeStage(p.Id, "completed", "", null, "u").Stage);
        Assert.Throws<StageRejectedException>(() => _svc.ChangeStage(p.Id, "bogus", "", null, "u"));
    }

    [Fact]
    public void Update_UsesOptimisticVersion_AndCannotChangeStage()
    {
        var p = NewProject();
        _svc.Update(p.Id, x => { x.NextStep = "约谈"; x.Stage = Stages.Invested; x.Template = "general"; }, p.Version, "u");
        var cur = _svc.Require(p.Id); Assert.Equal("约谈", cur.NextStep); Assert.Equal(Stages.Sourcing, cur.Stage); Assert.Equal("venture-standard", cur.Template);
        Assert.Throws<ConflictException>(() => _svc.Update(p.Id, x => x.NextStep = "x", p.Version, "u"));
        _svc.Update(p.Id, x => x.SupportPoints = new() { "1", "2", "3", "4", " " }, null, "u"); Assert.Equal(3, _svc.Require(p.Id).SupportPoints.Count);
    }

    [Fact]
    public async Task Materials_Dedup_Versions_Extraction_Search_Delete()
    {
        var p = NewProject();
        var (m1, d1) = await _svc.AddMaterialAsync(p.Id, "财务.txt", new MemoryStream(Encoding.UTF8.GetBytes("2025年营业收入一亿元")), "财务", "u"); Assert.False(d1);
        var (m1b, d2) = await _svc.AddMaterialAsync(p.Id, "另一个名字.txt", new MemoryStream(Encoding.UTF8.GetBytes("2025年营业收入一亿元")), "财务", "u"); Assert.True(d2); Assert.Equal(m1.Id, m1b.Id);
        var (m2, _) = await _svc.AddMaterialAsync(p.Id, "财务.txt", new MemoryStream(Encoding.UTF8.GetBytes("2026年营业收入两亿元")), "财务", "u");
        Assert.Equal(m1.GroupId, m2.GroupId); Assert.Equal(2, m2.DocVersion);
        await _svc.ExtractAsync(p.Id, m1.Id); await _svc.ExtractAsync(p.Id, m2.Id);
        Assert.Equal("done", _svc.GetChild<Material>(ProjectService.CMaterial, p.Id, m2.Id).ExtractStatus);
        Assert.Contains(_svc.Search("营业收入", p.Id), h => h.Id == m2.Id);
        var snap = _svc.Snapshot(p.Id, "营业收入"); Assert.Contains("[s1]", snap); Assert.Contains("两亿元", snap);
        Assert.Contains(_svc.MissingCategoryCheck(p.Id), x => x.category == "团队" && x.count == 0);
        using (var s = _svc.OpenMaterial(p.Id, m1.Id)) Assert.Equal("2025年营业收入一亿元", new StreamReader(s).ReadToEnd());
        _svc.SoftDeleteMaterial(p.Id, m2.Id, "u"); Assert.DoesNotContain(_svc.Search("两亿元", p.Id), h => h.Id == m2.Id);
        var other = _svc.Create(new Project { Name = "别的" }, "u");
        Assert.Throws<NotFoundException>(() => _svc.GetChild<Material>(ProjectService.CMaterial, other.Id, m1.Id));
    }

    [Fact]
    public void Report_And_DiligenceTemplates_AndDelete()
    {
        var p = NewProject();
        var tasks = _svc.GenerateDiligenceTasks(p.Id, "u", new[] { "财务" }); Assert.Equal(3, tasks.Count); Assert.Empty(_svc.GenerateDiligenceTasks(p.Id, "u", new[] { "财务" }));
        _svc.Save(ProjectService.CRisk, new RiskFlag { ProjectId = p.Id, Category = "股权", Description = "代持" }, "u");
        _svc.Save(ProjectService.CWorkLog, new WorkLog { ProjectId = p.Id, Title = "约谈创始人", Content = "已沟通融资节奏" }, "u");
        var rep = _svc.GenerateReport(p.Id, "u"); Assert.Contains("阻断类红旗未处理", rep.Content); Assert.Contains("约谈创始人", rep.Content);
        Assert.Contains(_svc.Search("融资节奏", p.Id), h => h.Kind == "worklog");
        _svc.Delete(p.Id, "u"); Assert.Null(_svc.Find(p.Id)); Assert.Empty(_svc.Search("融资节奏"));
    }

    // ---------- Agent 项目工具 ----------
    ToolContext Ctx(string pid, List<RunEvent> ev) => new() { UserId = "u", ProjectId = pid, RunId = Guid.NewGuid(), RootRunId = Guid.NewGuid(), WorkspaceRoot = _t.Sub("ws"), RunDir = _t.Sub("rd"), Emit = ev.Add };

    [Fact] // F-07
    public async Task AgentTools_WriteWhitelistedFields_EmitReceipts_AndAudit()
    {
        var p = NewProject(); var ev = new List<RunEvent>(); var ctx = Ctx(p.Id, ev);
        var tools = ProjectTools.Create(new UserScope(_ => _svc)).ToDictionary(t => t.Name);
        var r = await tools["update_project"].ExecuteAsync(new() { ["fields"] = new System.Text.Json.Nodes.JsonObject { ["nextStep"] = "约谈", ["supportPoints"] = new System.Text.Json.Nodes.JsonArray("a", "b") } }, ctx, default);
        Assert.True(r.IsSuccess); Assert.Equal("约谈", _svc.Require(p.Id).NextStep);
        Assert.Contains(ev, e => e.Type == "receipt");
        var bad = await tools["update_project"].ExecuteAsync(new() { ["fields"] = new System.Text.Json.Nodes.JsonObject { ["stage"] = "invested" } }, ctx, default);
        Assert.Equal("forbidden_field", bad.ErrorCode); Assert.Equal(Stages.Sourcing, _svc.Require(p.Id).Stage);
        var risk = await tools["add_risk"].ExecuteAsync(new() { ["description"] = "客户存疑", ["category"] = "客户真实性", ["severity"] = "高" }, ctx, default); Assert.True(risk.IsSuccess);
        var task = await tools["add_task"].ExecuteAsync(new() { ["title"] = "回访客户", ["priority"] = "紧急", ["due_in_days"] = 3 }, ctx, default); Assert.True(task.IsSuccess);
        Assert.Contains(_svc.Activity(p.Id), a => a.Actor.StartsWith("run:") && a.Action.StartsWith("risk"));
        Assert.Equal(ToolCategory.StageChange, StageCategory(tools["request_stage_change"]));
        Assert.Equal(ToolCategory.WorkspaceWrite, tools["update_project"].Category);
    }

    static ToolCategory StageCategory(ITool t) => t.Category;

    [Fact]
    public async Task AgentTools_StageChange_HonorsGates()
    {
        var p = NewProject(); var ctx = Ctx(p.Id, new());
        var t = ProjectTools.Create(new UserScope(_ => _svc)).First(x => x.Name == "request_stage_change");
        var ok = await t.ExecuteAsync(new() { ["to"] = "screening" }, ctx, default); Assert.True(ok.IsSuccess);
        var denied = await t.ExecuteAsync(new() { ["to"] = "internalPitch" }, ctx, default); Assert.Equal("stage_rejected", denied.ErrorCode); Assert.Contains("初筛", denied.Output);
        var noProject = await t.ExecuteAsync(new() { ["to"] = "screening", ["project_id"] = "missing" }, ctx, default); Assert.Equal("not_found", noProject.ErrorCode);
    }

    [Fact]
    public async Task AgentTools_ReadMaterial_Paginates_AndSearch()
    {
        var p = NewProject(); var ctx = Ctx(p.Id, new());
        var (m, _) = await _svc.AddMaterialAsync(p.Id, "长文.txt", new MemoryStream(Encoding.UTF8.GetBytes(new string('甲', 20000) + "尾部关键词")), "其他", "u"); await _svc.ExtractAsync(p.Id, m.Id);
        var tools = ProjectTools.Create(new UserScope(_ => _svc)).ToDictionary(t => t.Name);
        var page = await tools["read_material"].ExecuteAsync(new() { ["material_id"] = m.Id, ["limit"] = 5000 }, ctx, default);
        Assert.Contains("下一页 offset=5000", page.Output);
        var hits = await tools["search_materials"].ExecuteAsync(new() { ["query"] = "尾部关键词" }, ctx, default); Assert.Contains(m.Id, hits.Output);
    }
}
