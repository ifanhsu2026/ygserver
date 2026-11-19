using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using YGServer.Kernel;
using YGServer.Projects;

namespace YGServer.Host;

/// <summary>
/// 项目要素嗅探的落库侧（0.9.5）。
///
/// 口径（与 0.9.1 台账导入、瑶光的「无出处不编造」保持一致）：
/// - **要素卡落在个人项目库里**（用户自己的 user.db）—— 只有本人可见，天然不泄露；
/// - **必须有出处**：原文选段与产出文件都空的要素不收。没出处的"要素"就是编的；
/// - **幂等**：同一份产出里的同一批要素重复提交，返回已存在的那张卡，不产生第二张；
/// - **只补空字段**：关联已有项目时只填空字段，绝不覆盖人已经填好的值；
/// - **按公司名匹配**：只匹配**本人的个人项目**，命中唯一才建议关联，命中多个交给人挑。
///
/// 匹配结果只是**建议** —— 真正落地必须由人点确认（要素卡 pending → applied）。
/// </summary>
public sealed class ProjectFactsService : IProjectFactsSink
{
    /// <summary>个人库里的集合名。</summary>
    public const string CFacts = "projectfacts";

    private readonly IUserStores _users;
    private readonly ProjectServices _projects;

    public ProjectFactsService(IUserStores users, ProjectServices projects) { _users = users; _projects = projects; }

    private IDocStore Docs(string userId) => _users.Docs(userId);

    /// <summary>本人的个人项目服务（要素只往这里落，不碰共享项目）。</summary>
    private ProjectService Personal(string userId) => _projects.For(userId);

    // ==================== 提交（Agent → 待确认卡） ====================

    public ProjectFacts Submit(string userId, string? projectId, ProjectFacts facts, string actor)
    {
        facts.CompanyName = (facts.CompanyName ?? "").Trim();
        facts.Name = (facts.Name ?? "").Trim();
        if (facts.CompanyName.Length == 0) throw new ArgumentException("公司名称不能为空（没有公司名就没法建项目）");
        if (string.IsNullOrWhiteSpace(facts.SourceQuote) && string.IsNullOrWhiteSpace(facts.SourceArtifact))
            throw new ArgumentException("要素必须有出处：给出原文选段（source_quote）或产出文件名（source_artifact），否则不予采信");

        // 原样重试返回同一张卡；任一来源或要素字段变化都形成新卡，避免修正内容被静默丢弃。
        var key = IdemKey(facts);
        facts.IdempotencyKey = key;
        var docs = Docs(userId);
        return docs.Tx(() =>
        {
            var exist = docs.List<ProjectFacts>(CFacts, key2: key, limit: 1).FirstOrDefault();
            if (exist != null) return exist;

            facts.Id = Guid.NewGuid().ToString();
            facts.Status = ProjectFacts.SPending;
            facts.CreatedBy = actor;
            facts.CreatedAt = DateTimeOffset.UtcNow;
            facts.UpdatedAt = facts.CreatedAt;
            docs.Put(CFacts, facts.Id, facts, userId, key, facts.CreatedAt.UtcDateTime.ToString("yyyyMMddHHmmssfff"));
            return facts;
        });
    }

    static string IdemKey(ProjectFacts f)
    {
        var fields = new[]
        {
            f.SourceRunId, Norm(f.CompanyName), Norm(f.Name), f.SourceArtifact.Trim(), f.SourceQuote.Trim(),
            f.Sector.Trim(), f.Round.Trim(), f.RaiseAmount.ToString("R", CultureInfo.InvariantCulture),
            f.Valuation.ToString("R", CultureInfo.InvariantCulture), f.AmountUnit.Trim(), f.OwnerName.Trim(),
            f.Team.Trim(), f.OneLinerOpinion.Trim(), f.Description.Trim(),
        };
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(fields))));
    }

    /// <summary>公司名归一化：去空白 + 忽略大小写。匹配与幂等都用它。</summary>
    internal static string Norm(string s) => new string((s ?? "").Where(ch => !char.IsWhiteSpace(ch)).ToArray()).ToLowerInvariant();

    // ==================== 自动建卡（0.15.0） ====================

    /// <summary>自动建卡的结果。</summary>
    /// <param name="Card">新建或已存在的待确认卡；已有同名项目时为 null。</param>
    /// <param name="ExistingProject">本人项目里已存在的同名项目（有它就不该再开卡）。</param>
    /// <param name="Created">本次是否**新建**了一张卡（false = 命中幂等，返回的是原来那张）。</param>
    public sealed record AutoCardResult(ProjectFacts? Card, Project? ExistingProject, bool Created);

    /// <summary>
    /// 自动建卡（0.15.0）：**搜索公司之后**给这家公司开一张待确认的项目要素卡。
    ///
    /// 与 Agent 手交要素卡是同一套纪律，不另起一套：
    /// ① 公司名必填；② **出处必填**（检索命中的资料标题 + 定位符），没出处就是编的；
    /// ③ **本人项目里已有同名公司就不建卡** —— 否则每搜一次就多一张要人丢弃的噪声卡；
    /// ④ 幂等：同一（公司名 + 出处）重复触发只产生一张卡。
    ///
    /// 仍然只是**待确认卡**：要素不是结论，签发权在人（落地要人在要素卡页点确认）。
    /// </summary>
    public AutoCardResult AutoCard(string userId, string companyName, string sourceArtifact, string sourceQuote, string actor,
        string sourceKind = ProjectFacts.SourceSearch, string sourceRunId = "", string sourceConversationId = "")
    {
        companyName = (companyName ?? "").Trim();
        if (companyName.Length == 0) throw new ArgumentException("公司名称不能为空（没有公司名就没法建项目）");
        if (string.IsNullOrWhiteSpace(sourceQuote) && string.IsNullOrWhiteSpace(sourceArtifact))
            throw new ArgumentException("要素必须有出处：给出原文选段（source_quote）或产出文件名（source_artifact），否则不予采信");

        // 已有同名项目 → 不建卡（把已有项目返回去，前端提示"这家公司已在项目里"）
        var existing = Candidates(userId, companyName).FirstOrDefault();
        if (existing != null) return new AutoCardResult(null, existing, false);

        var facts = new ProjectFacts
        {
            CompanyName = companyName,
            Name = companyName,
            SourceArtifact = (sourceArtifact ?? "").Trim(),
            SourceQuote = (sourceQuote ?? "").Trim(),
            SourceKind = sourceKind,
            SourceRunId = sourceRunId,
            SourceConversationId = sourceConversationId,
            CreatedBy = actor,
        };
        // 先看幂等键在不在：Submit 命中已有卡时会把老卡返回给你，光看返回的 Id 分不清是新建还是命中
        var key = IdemKey(facts);
        var existed = Docs(userId).List<ProjectFacts>(CFacts, key2: key, limit: 1).FirstOrDefault();
        var card = Submit(userId, null, facts, actor);
        return new AutoCardResult(card, null, existed == null);
    }

    /// <summary>
    /// 明显**不是公司名**的词：赛道、行业、政策、报告类。
    /// 检索框里也可能输的是这些（"低空经济""2024 融资统计"），那不是一家公司，不该给它开项目卡片。
    /// </summary>
    private static readonly string[] NotCompanyWords =
    {
        "经济", "产业", "赛道", "行业", "市场", "领域", "板块", "政策", "报告", "白皮书",
        "融资额", "融资统计", "规模", "份额", "头部", "案例", "研究", "统计", "综述", "排行榜",
    };

    /// <summary>
    /// 这个检索词**能不能当成一家公司**（检索路径用，比 <see cref="LooksLikeCompany"/> 宽）。
    ///
    /// 与 <see cref="LooksLikeCompany"/> 的区别：后者要求带公司后缀（用于 Agent 路径的严格场景）；
    /// 这里只排除明显的赛道/行业词与纯数字 —— "宁德时代""某某科技"没有"公司"后缀但确实是公司。
    /// </summary>
    public static bool CouldBeCompany(string name)
    {
        var n = (name ?? "").Trim();
        if (n.Length < 2 || n.Length > 40) return false;
        if (n.Any(char.IsWhiteSpace)) return false;
        if (n.Any(char.IsDigit)) return false;                                   // 数字/年份
        if (NotCompanyWords.Any(w => n.Contains(w, StringComparison.Ordinal))) return false;  // 赛道/行业类
        return true;
    }

    /// <summary>
    /// 这个检索词**像不像一个公司名**（用于决定要不要自动开卡）。
    ///
    /// 为什么要有这道闸：检索框里也可能输的是赛道词、产品名、数字（"低空经济""2024 融资"），
    /// 那不是一家公司，不该给它开项目卡片。所以只认两种形态：
    /// ① 带公司后缀（中英文）；
    /// ② 被"强信号"确认（Agent 明确拿它当检索词去搜公司，且产出里出现了它）。
    /// </summary>
    public static bool LooksLikeCompany(string name)
    {
        var n = (name ?? "").Trim();
        if (n.Length < 3 || n.Length > 40) return false;
        // 中文名不该带空格；英文公司名（Acme Robotics Inc）带空格是正常的
        if (HasCjk(n) && n.Any(char.IsWhiteSpace)) return false;
        var suffixes = new[] { "有限公司", "股份有限公司", "有限责任公司", "集团", "控股", "科技", "股份", "公司", "Inc", "Ltd", "LLC", "Corp", "GmbH", "S.A." };
        return suffixes.Any(s => n.EndsWith(s, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>是否含中日韩字符。</summary>
    private static bool HasCjk(string s)
        => s.Any(ch => ch >= 0x4E00 && ch <= 0x9FFF);

    /// <summary>
    /// 从一轮运行的产出里嗅探公司名（0.15.0），作为"模型忘了交要素卡"时的兜底。
    ///
    /// 口径刻意保守，宁可漏建也不乱建：
    /// ① 只认 **web_search 的检索词** —— 模型明确搜过它；
    /// ② 检索词必须**带公司后缀**（<see cref="LooksLikeCompany"/>）—— 赛道词、行业词不算公司；
    /// ③ 检索词必须出现在**最终回答**里 —— 搜了却没写进结论 = 没真研究这家，不建卡；
    /// ④ 模型本轮**已经自己交过**要素卡 → 不再自动建（避免同一件事两张卡）；
    /// ⑤ 每轮最多 2 张 —— 一轮跑出十几张卡是噪声，不是效率。
    /// </summary>
    public IReadOnlyList<(string Company, string Quote)> SniffCompanyCandidates(
        string finalText, IEnumerable<string> searchQueries, bool alreadySubmitted)
    {
        var result = new List<(string, string)>();
        if (alreadySubmitted) return result;
        if (string.IsNullOrWhiteSpace(finalText)) return result;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in searchQueries)
        {
            var name = (raw ?? "").Trim();
            if (!LooksLikeCompany(name)) continue;
            if (!seen.Add(name)) continue;
            var idx = finalText.IndexOf(name, StringComparison.Ordinal);
            if (idx < 0) continue;                       // 最终回答里没提 → 不建卡
            result.Add((name, SentenceAround(finalText, name, idx)));
            if (result.Count >= 2) break;
        }
        return result;
    }

    /// <summary>取包含给定词的那一句作为出处选段（上限 240 字）。</summary>
    private static string SentenceAround(string text, string word, int index)
    {
        var start = 0;
        for (int i = index; i >= 0; i--)
        {
            var ch = text[i];
            if (ch is '。' or '！' or '？' or '\n' or '；') { start = i + 1; break; }
            if (index - i > 200) { start = Math.Max(0, index - 200); break; }
        }
        var end = text.Length;
        for (int i = index; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch is '。' or '！' or '？' or '\n' or '；') { end = i + 1; break; }
            if (i - index > 240) { end = Math.Min(text.Length, index + 240); break; }
        }
        var s = text[start..end].Trim();
        return s.Length > 240 ? s[..240] : s;
    }

    // ==================== 读取 ====================

    public IReadOnlyList<ProjectFacts> List(string userId)
        => Docs(userId).List<ProjectFacts>(CFacts, limit: 1000, descending: true);

    public ProjectFacts? Get(string userId, string id) => Docs(userId).Get<ProjectFacts>(CFacts, id);

    /// <summary>
    /// 按公司名在**本人的个人项目**里找候选。
    /// 返回空 = 没有命中（可新建）；返回 1 条 = 唯一命中（建议关联）；多条 = 让人挑。
    /// </summary>
    public IReadOnlyList<Project> Candidates(string userId, string companyName)
    {
        var n = Norm(companyName);
        if (n.Length == 0) return Array.Empty<Project>();
        return Personal(userId).ListProjects()
            .Where(p => Norm(p.CompanyName) == n || Norm(p.Name) == n)
            .OrderBy(p => p.UpdatedAt)
            .ToList();
    }

    // ==================== 落地（人确认后） ====================

    /// <summary>
    /// 把要素落地到项目。
    /// mode = "link"：补进已有项目的**空字段**；mode = "create"：用要素新建一个项目。
    /// </summary>
    public (ProjectFacts Card, Project Project) Apply(string userId, string id, string mode, string? targetProjectId, string actor)
        => Docs(userId).Tx(() => ApplyCore(userId, id, mode, targetProjectId, actor));

    (ProjectFacts Card, Project Project) ApplyCore(string userId, string id, string mode, string? targetProjectId, string actor)
    {
        var docs = Docs(userId);
        var card = docs.Get<ProjectFacts>(CFacts, id) ?? throw new NotFoundException("要素卡不存在");
        if (card.Status != ProjectFacts.SPending) throw new ConflictException("这张要素卡已经处理过了");

        var svc = Personal(userId);
        Project project;
        var filled = new List<string>();

        if (mode == "link")
        {
            if (string.IsNullOrWhiteSpace(targetProjectId)) throw new ArgumentException("关联模式需要指定项目 ID");
            project = svc.Find(targetProjectId) ?? throw new NotFoundException("项目不存在");
            filled = FillEmpty(project, card);
            if (filled.Count > 0)
            {
                svc.Update(project.Id, cur =>
                {
                    cur.CompanyName = string.IsNullOrWhiteSpace(cur.CompanyName) ? card.CompanyName : cur.CompanyName;
                    cur.Sector = string.IsNullOrWhiteSpace(cur.Sector) ? card.Sector : cur.Sector;
                    cur.Round = string.IsNullOrWhiteSpace(cur.Round) ? card.Round : cur.Round;
                    if (cur.RaiseAmount <= 0 && card.RaiseAmount > 0) cur.RaiseAmount = card.RaiseAmount;
                    if (cur.Valuation <= 0 && card.Valuation > 0) cur.Valuation = card.Valuation;
                    if (string.IsNullOrWhiteSpace(cur.AmountUnit)) cur.AmountUnit = card.AmountUnit;
                    cur.OwnerName = string.IsNullOrWhiteSpace(cur.OwnerName) ? card.OwnerName : cur.OwnerName;
                    cur.Team = string.IsNullOrWhiteSpace(cur.Team) ? card.Team : cur.Team;
                    cur.OneLinerOpinion = string.IsNullOrWhiteSpace(cur.OneLinerOpinion) ? card.OneLinerOpinion : cur.OneLinerOpinion;
                    cur.Description = string.IsNullOrWhiteSpace(cur.Description) ? card.Description : cur.Description;
                }, null, actor, "从产出嗅探到的项目要素补全");
            }
            svc.Audit(project.Id, actor, "projectfacts.link", "ProjectFacts", card.Id,
                $"关联要素卡（来源：{SrcDesc(card)}）→ 补全字段：{(filled.Count == 0 ? "无空字段可补" : string.Join("、", filled))}", card.SourceRunId);
        }
        else if (mode == "create")
        {
            var p = new Project
            {
                Name = string.IsNullOrWhiteSpace(card.Name) ? card.CompanyName : card.Name,
                Template = "venture-standard",
                CompanyName = card.CompanyName,
                Sector = card.Sector,
                Round = card.Round,
                RaiseAmount = card.RaiseAmount,
                Valuation = card.Valuation,
                AmountUnit = string.IsNullOrWhiteSpace(card.AmountUnit) ? "万元" : card.AmountUnit,
                OwnerName = card.OwnerName,
                Team = card.Team,
                OneLinerOpinion = card.OneLinerOpinion,
                Description = card.Description,
            };
            project = svc.Create(p, actor);
            filled = FieldsOf(card).Where(f => !string.IsNullOrWhiteSpace(ValOf(card, f))).Select(f => LabelOf(f)).ToList();
            svc.Audit(project.Id, actor, "projectfacts.create", "ProjectFacts", card.Id,
                $"由要素卡新建项目（来源：{SrcDesc(card)}）", card.SourceRunId);
        }
        else throw new ArgumentException("落地方式只能是 link（补进已有项目）或 create（新建项目）");

        card.Status = ProjectFacts.SApplied;
        card.ApplyMode = mode;
        card.AppliedProjectId = project.Id;
        card.FilledFields = filled;
        card.UpdatedAt = DateTimeOffset.UtcNow;
        docs.Put(CFacts, card.Id, card, userId, card.Status, card.CreatedAt.UtcDateTime.ToString("yyyyMMddHHmmssfff"));
        return (card, project);
    }

    /// <summary>丢弃要素卡（人不要了）。</summary>
    public ProjectFacts Discard(string userId, string id, string actor)
    {
        var docs = Docs(userId);
        return docs.Tx(() =>
        {
            var card = docs.Get<ProjectFacts>(CFacts, id) ?? throw new NotFoundException("要素卡不存在");
            if (card.Status != ProjectFacts.SPending) throw new ConflictException("这张要素卡已经处理过了");
            card.Status = ProjectFacts.SDiscarded;
            card.UpdatedAt = DateTimeOffset.UtcNow;
            docs.Put(CFacts, card.Id, card, userId, card.Status, card.CreatedAt.UtcDateTime.ToString("yyyyMMddHHmmssfff"));
            return card;
        });
    }

    // ==================== 字段口径 ====================

    /// <summary>要素字段（与台账导入同一套口径）。</summary>
    internal static readonly string[] FieldNames =
    {
        "companyName", "name", "sector", "round", "raiseAmount", "valuation", "amountUnit", "ownerName", "team", "oneLinerOpinion", "description",
    };

    static readonly Dictionary<string, string> Labels = new()
    {
        ["companyName"] = "公司名称", ["name"] = "项目名", ["sector"] = "赛道", ["round"] = "轮次",
        ["raiseAmount"] = "融资金额", ["valuation"] = "投前估值", ["amountUnit"] = "金额单位",
        ["ownerName"] = "负责人", ["team"] = "投资归属", ["oneLinerOpinion"] = "一句话观点", ["description"] = "描述",
    };

    internal static string LabelOf(string field) => Labels.TryGetValue(field, out var l) ? l : field;

    internal static string? ValOf(ProjectFacts f, string field) => field switch
    {
        "companyName" => f.CompanyName, "name" => f.Name, "sector" => f.Sector, "round" => f.Round,
        "raiseAmount" => f.RaiseAmount > 0 ? f.RaiseAmount.ToString("0.##") : null,
        "valuation" => f.Valuation > 0 ? f.Valuation.ToString("0.##") : null,
        "amountUnit" => f.AmountUnit, "ownerName" => f.OwnerName, "team" => f.Team,
        "oneLinerOpinion" => f.OneLinerOpinion, "description" => f.Description,
        _ => null,
    };

    internal static IEnumerable<string> FieldsOf(ProjectFacts f) => FieldNames;

    /// <summary>只补空字段：返回实际补了哪些字段的标签。</summary>
    static List<string> FillEmpty(Project p, ProjectFacts c)
    {
        var filled = new List<string>();
        if (string.IsNullOrWhiteSpace(p.CompanyName) && !string.IsNullOrWhiteSpace(c.CompanyName)) filled.Add(LabelOf("companyName"));
        if (string.IsNullOrWhiteSpace(p.Sector) && !string.IsNullOrWhiteSpace(c.Sector)) filled.Add(LabelOf("sector"));
        if (string.IsNullOrWhiteSpace(p.Round) && !string.IsNullOrWhiteSpace(c.Round)) filled.Add(LabelOf("round"));
        if (p.RaiseAmount <= 0 && c.RaiseAmount > 0) filled.Add(LabelOf("raiseAmount"));
        if (p.Valuation <= 0 && c.Valuation > 0) filled.Add(LabelOf("valuation"));
        if (string.IsNullOrWhiteSpace(p.AmountUnit) && !string.IsNullOrWhiteSpace(c.AmountUnit)) filled.Add(LabelOf("amountUnit"));
        if (string.IsNullOrWhiteSpace(p.OwnerName) && !string.IsNullOrWhiteSpace(c.OwnerName)) filled.Add(LabelOf("ownerName"));
        if (string.IsNullOrWhiteSpace(p.Team) && !string.IsNullOrWhiteSpace(c.Team)) filled.Add(LabelOf("team"));
        if (string.IsNullOrWhiteSpace(p.OneLinerOpinion) && !string.IsNullOrWhiteSpace(c.OneLinerOpinion)) filled.Add(LabelOf("oneLinerOpinion"));
        if (string.IsNullOrWhiteSpace(p.Description) && !string.IsNullOrWhiteSpace(c.Description)) filled.Add(LabelOf("description"));
        return filled;
    }

    /// <summary>出处的简短描述（人看的）。</summary>
    internal static string SrcDesc(ProjectFacts c)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(c.SourceArtifact)) parts.Add(c.SourceArtifact);
        if (!string.IsNullOrWhiteSpace(c.SourceQuote)) parts.Add("原文：" + Trim(c.SourceQuote, 60));
        return parts.Count == 0 ? "未标注出处" : string.Join("；", parts);
    }

    static string Trim(string s, int n)
    {
        s = s.Replace("\r", " ").Replace("\n", " ").Trim();
        return s.Length <= n ? s : s[..n] + "…";
    }
}
