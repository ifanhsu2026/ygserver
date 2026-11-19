using System.Security.Cryptography;
using System.Text.Json;

namespace YGServer.Kernel;

public sealed class ManifestFile { public string Path { get; set; } = ""; public string Sha256 { get; set; } = ""; public long Size { get; set; } }

public sealed class ManifestModule { public string Name { get; set; } = ""; public string Version { get; set; } = ""; public string Sha256 { get; set; } = ""; public int Abi { get; set; } }

/// <summary>app.manifest.json / resources.manifest.json：版本 + 文件哈希。启动与升级预检共用。</summary>
public sealed class Manifest
{
    public string Version { get; set; } = "";
    public int Abi { get; set; } = 1;
    public int SchemaVersion { get; set; } = 1;
    public string BuiltAt { get; set; } = "";
    public List<ManifestModule> Modules { get; set; } = new();
    public List<ManifestFile> Files { get; set; } = new();

    public static Manifest? Load(string path) => File.Exists(path) ? Json.Deserialize<Manifest>(File.ReadAllText(path)) : null;

    public static string Sha(string file)
    {
        using var s = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();
    }

    /// <summary>以 baseDir 为根校验清单内全部文件，返回问题列表（空 = 通过）。</summary>
    public List<string> Verify(string baseDir)
    {
        var issues = new List<string>();
        foreach (var f in Files)
        {
            var full = System.IO.Path.GetFullPath(System.IO.Path.Combine(baseDir, f.Path));
            if (!full.StartsWith(System.IO.Path.GetFullPath(baseDir), StringComparison.OrdinalIgnoreCase)) { issues.Add($"清单路径越界：{f.Path}"); continue; }
            if (!File.Exists(full)) { issues.Add($"缺少文件：{f.Path}"); continue; }
            if (!string.Equals(Sha(full), f.Sha256, StringComparison.OrdinalIgnoreCase)) issues.Add($"文件被修改或损坏：{f.Path}");
        }
        return issues;
    }

    public static Manifest Build(string baseDir, string version, string[]? exclude = null)
    {
        var m = new Manifest { Version = version, BuiltAt = DateTimeOffset.UtcNow.ToString("O") };
        foreach (var f in Directory.EnumerateFiles(baseDir, "*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal))
        {
            var rel = System.IO.Path.GetRelativePath(baseDir, f).Replace('\\', '/');
            if (rel.EndsWith(".manifest.json") || (exclude?.Any(e => rel.StartsWith(e)) ?? false)) continue;
            m.Files.Add(new ManifestFile { Path = rel, Sha256 = Sha(f), Size = new FileInfo(f).Length });
            if (rel.EndsWith(".dll") && rel.StartsWith("YGServer.", StringComparison.OrdinalIgnoreCase))
                m.Modules.Add(new ManifestModule { Name = System.IO.Path.GetFileNameWithoutExtension(rel), Version = version, Sha256 = m.Files[^1].Sha256, Abi = m.Abi });
        }
        return m;
    }
}
