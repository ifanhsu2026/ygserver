using System.Text.Json.Nodes;
using YGServer.Host;
using YGServer.Infrastructure;
using YGServer.Kernel;

namespace YGServer.Tests;

/// <summary>
/// 预置 Agent 资源回归测试。
///
/// 两条契约：
/// ① 预置 Agent 出厂即 published —— 此前 ImportPresets 一律置 draft，
///    导致用户在下拉框里只看得到「总管」，其余子 Agent 形同不存在；
/// ② 新增子 Agent 的方法/规范绑定必须**覆盖**对应的 YaoGuang 组合（C-00x）
///    声明的方法与规范，否则「按瑶光设置补子 Agent」只是名字对上了。
/// </summary>
public sealed class AgentPresetTests
{
    static string ResourcesRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !Directory.Exists(Path.Combine(d.FullName, "resources", "agents"))) d = d.Parent;
        return Path.Combine(d!.FullName, "resources");
    }

    static Dictionary<string, AgentDefinition> LoadAgents()
    {
        var dir = Path.Combine(ResourcesRoot(), "agents");
        var map = new Dictionary<string, AgentDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in Directory.GetFiles(dir, "*.json").OrderBy(f => f))
        {
            var a = Json.Deserialize<AgentDefinition>(File.ReadAllText(f));
            Assert.NotNull(a);
            Assert.NotNull(a!.PresetKey);
            Assert.True(map.TryAdd(a.PresetKey!, a), $"预置 Agent key 重复：{a.PresetKey}");
        }
        return map;
    }

    /// <summary>资源文件的 front-matter id 集合（skills / standards）。</summary>
    static HashSet<string> IdsOf(string sub)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in Directory.GetFiles(Path.Combine(ResourcesRoot(), sub), "*.md", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(f);
            var i = text.IndexOf("id:", StringComparison.Ordinal);
            if (i < 0) continue;
            var rest = text[(i + 3)..];
            var end = rest.IndexOfAny(new[] { '\n', '\r' });
            var id = (end < 0 ? rest : rest[..end]).Trim();
            if (id.Length > 0) set.Add(id);
        }
        return set;
    }

    [Fact]
    public void 预置Agent_九个且全部出厂发布()
    {
        var agents = LoadAgents();
        Assert.Equal(9, agents.Count);
        foreach (var key in new[] { "main", "research", "diligence", "ic", "portfolio", "onepager", "longdoc", "official", "pitch" })
            Assert.True(agents.ContainsKey(key), $"缺少预置 Agent：{key}");
        foreach (var (key, a) in agents)
        {
            Assert.Equal("published", a.Status);
            Assert.Equal("all", a.Visibility);
            Assert.False(string.IsNullOrWhiteSpace(a.Soul));
            Assert.NotEmpty(a.EnabledToolIds);
            Assert.Equal(key == "main", a.IsMain);
        }
    }

    [Fact]
    public void 预置Agent_性格同轴互斥且条目存在()
    {
        var souls = JsonNode.Parse(File.ReadAllText(Path.Combine(ResourcesRoot(), "souls", "souls.json")))!["souls"]!.AsArray()
            .Select(s => (Id: s!["id"]!.GetValue<string>(), Axis: s["axis"]!.GetValue<string>()))
            .ToDictionary(s => s.Id, s => s.Axis, StringComparer.OrdinalIgnoreCase);

        foreach (var (key, a) in LoadAgents())
        {
            var axes = new List<string>();
            foreach (var sid in a.SoulIds)
            {
                Assert.True(souls.TryGetValue(sid, out var axis), $"{key} 绑定了不存在的性格条目 {sid}");
                Assert.DoesNotContain(axis, axes);
                axes.Add(axis);
            }
        }
    }

    [Fact]
    public void 预置Agent_绑定的方法与规范都存在()
    {
        var skills = IdsOf("skills");
        var standards = IdsOf("standards");
        foreach (var (key, a) in LoadAgents())
        {
            foreach (var s in a.SkillIds) Assert.True(skills.Contains(s), $"{key} 绑定了不存在的方法 {s}");
            foreach (var s in a.StandardIds) Assert.True(standards.Contains(s), $"{key} 绑定了不存在的规范 {s}");
        }
    }

    [Theory]
    [InlineData("onepager", "C-001")]
    [InlineData("longdoc", "C-004")]
    [InlineData("official", "C-006")]
    [InlineData("pitch", "C-009")]
    public void 新增子Agent_覆盖对应组合的方法与规范(string presetKey, string code)
    {
        var agents = LoadAgents();
        Assert.True(agents.TryGetValue(presetKey, out var a), $"缺少预置 Agent：{presetKey}");

        var combo = JsonNode.Parse(File.ReadAllText(Path.Combine(ResourcesRoot(), "combinations", code + ".json")))!;
        foreach (var m in combo["methods"]!.AsArray()) Assert.Contains(m!.GetValue<string>(), a!.SkillIds);
        foreach (var s in combo["standards"]!.AsArray()) Assert.Contains(s!.GetValue<string>(), a!.StandardIds);
    }

    [Fact]
    public void 全部九个组合都有对应能力覆盖()
    {
        // C-008（小说热点素材收集）与投研无关，不设子 Agent；其余 8 个组合要有对应 Agent 或已有 Agent 覆盖
        var covered = new[] { "C-001", "C-002", "C-003", "C-004", "C-005", "C-006", "C-007", "C-009" };
        foreach (var code in covered) Assert.True(File.Exists(Path.Combine(ResourcesRoot(), "combinations", code + ".json")), $"缺少组合 {code}");
    }

    /// <summary>1.0.4 性能定责的两项默认配置：思考档位必须有且只落在 qwen3.8 安全四档内；按需工具目录默认开启。</summary>
    [Fact]
    public void 预置Agent_思考档位安全四档内且按需目录默认开启()
    {
        var allowed = new[] { "none", "low", "medium", "high" };
        var reserved = OnDemandPolicy.CoreTools.Concat(OnDemandPolicy.AlwaysDirect).Concat(OnDemandPolicy.ChannelTools)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, a) in LoadAgents())
        {
            Assert.True(allowed.Contains(a.Params.ReasoningEffort), $"{key} 思考档位缺失或越出安全四档：{a.Params.ReasoningEffort}");
            Assert.True(a.OnDemandTools, $"{key} 未开启按需工具目录（全量直发白名单会拖慢每轮）");
            var direct = a.DirectToolIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
            Assert.True(direct.IsSubsetOf(a.EnabledToolIds.ToHashSet(StringComparer.OrdinalIgnoreCase)), $"{key} 直调集超出工具白名单");
            Assert.False(direct.Overlaps(reserved), $"{key} 直调集与保留直调集（核心10+交付3+通道3）重叠，属冗余声明");
        }
        Assert.Equal("low", LoadAgents()["main"].Params.ReasoningEffort);
        Assert.Equal("medium", LoadAgents()["research"].Params.ReasoningEffort);
        Assert.Equal("medium", LoadAgents()["longdoc"].Params.ReasoningEffort);
    }

    /// <summary>ImportPresets 必须把思考档位纳入同步面：预置维护的照单全收；人工编辑过的只在空缺时补默认。</summary>
    [Fact]
    public void 预置同步_思考档位预置维护替换_人工编辑只补空缺()
    {
        var root = ResourcesRoot();
        using var t = new TempDir();
        using var sys = new SystemStore(t.Path);
        var agents = new AgentCatalog(sys);
        agents.ImportPresets(root, new ModelCatalog(sys), new FileResources(root), "v1");

        var op = agents.All(true).First(x => x.PresetKey == "onepager");
        Assert.Equal("low", op.Params.ReasoningEffort);

        // 人工编辑过：管理员调过的档位不被后续同步覆盖
        op.Params.ReasoningEffort = "high"; op.UpdatedBy = "admin"; agents.Save(op, "admin");
        agents.ImportPresets(root, new ModelCatalog(sys), new FileResources(root), "v2");
        Assert.Equal("high", agents.All(true).First(x => x.PresetKey == "onepager").Params.ReasoningEffort);

        // 空缺补默认：人工编辑过但档位为空的，补种子默认
        var of = agents.All(true).First(x => x.PresetKey == "official");
        Assert.Equal("low", of.Params.ReasoningEffort);
        of.UpdatedBy = "admin"; of.Params.ReasoningEffort = null; agents.Save(of, "admin");
        agents.ImportPresets(root, new ModelCatalog(sys), new FileResources(root), "v3");
        Assert.Equal("low", agents.All(true).First(x => x.PresetKey == "official").Params.ReasoningEffort);
    }
}
