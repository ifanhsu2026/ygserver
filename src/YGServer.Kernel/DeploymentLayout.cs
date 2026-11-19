namespace YGServer.Kernel;

/// <summary>
/// 商业化三目录布局规范（source / deployment / data）：
/// - 引导配置固定存放在部署目录 config/server.json（向后兼容旧版 data/config/server.json）；
/// - 数据目录（data）与部署包（deployment）解耦，可在管理端动态选择与平滑迁移；
/// - 运行期凭据（config/control.token、init-code.txt、证书）、日志（logs）、快照备份（backup）统一随数据目录存储。
/// </summary>
public static class DeploymentLayout
{
    public static readonly string[] ProtectedSubdirs = { "app", "web", "resources", "addons", "update", "config", "source", "packages" };

    public static string BootstrapConfigFile(string root) =>
        Path.Combine(TrimTrailingSeparator(Path.GetFullPath(root)), "config", "server.json");

    public static string LegacyConfigFile(string root) =>
        Path.Combine(TrimTrailingSeparator(Path.GetFullPath(root)), "data", "config", "server.json");

    public static string ResolveConfigFile(string root)
    {
        var full = TrimTrailingSeparator(Path.GetFullPath(root));
        var current = BootstrapConfigFile(full);
        if (File.Exists(current)) return current;
        var legacy = LegacyConfigFile(full);
        if (File.Exists(legacy)) return legacy;
        if (Path.GetFileName(full).Equals("deployment", StringComparison.OrdinalIgnoreCase))
        {
            var siblingLegacy = Path.Combine(Directory.GetParent(full)?.FullName ?? full, "data", "config", "server.json");
            if (File.Exists(siblingLegacy)) return siblingLegacy;
        }
        return current;
    }

    public static string DefaultDataDirectory(string root)
    {
        var full = TrimTrailingSeparator(Path.GetFullPath(root));
        if (Path.GetFileName(full).Equals("deployment", StringComparison.OrdinalIgnoreCase))
            return Path.Combine(Directory.GetParent(full)?.FullName ?? full, "data");
        return Path.Combine(full, "data");
    }

    public static string NormalizeDataDirectory(string root, string? configured)
    {
        var fullRoot = TrimTrailingSeparator(Path.GetFullPath(root));
        if (string.IsNullOrWhiteSpace(configured)) return DefaultDataDirectory(fullRoot);
        var raw = configured.Trim();
        return TrimTrailingSeparator(Path.GetFullPath(Path.IsPathRooted(raw) ? raw : Path.Combine(fullRoot, raw)));
    }

    public static string? ResolveCertPath(string root, string dataDir, string? configuredCert)
    {
        if (string.IsNullOrWhiteSpace(configuredCert)) return null;
        var raw = configuredCert.Trim();
        var fullRoot = TrimTrailingSeparator(Path.GetFullPath(root));
        var direct = Path.IsPathRooted(raw) ? raw : Path.GetFullPath(Path.Combine(fullRoot, raw));
        if (File.Exists(direct)) return direct;
        var fileName = Path.GetFileName(raw);
        if (!string.IsNullOrEmpty(fileName))
        {
            var inDataConfig = Path.Combine(ConfigDirectory(dataDir), fileName);
            if (File.Exists(inDataConfig)) return inDataConfig;
            var inDeployConfig = Path.Combine(fullRoot, "config", fileName);
            if (File.Exists(inDeployConfig)) return inDeployConfig;
        }
        return direct;
    }

    public static string ConfigDirectory(string data) => Path.Combine(data, "config");
    public static string LogsDirectory(string data) => Path.Combine(data, "logs");
    public static string BackupDirectory(string data) => Path.Combine(data, "backup");
    public static string SecretsDirectory(string data) => Path.Combine(data, "secrets");
    public static string BudgetDirectory(string data) => Path.Combine(data, "budget");

    public static string? ValidateDataDirectory(string root, string? candidate, string? current = null, bool copyCurrent = false)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return "数据目录路径不能为空";
        string target;
        try { target = TrimTrailingSeparator(Path.GetFullPath(candidate.Trim())); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return "数据目录路径格式无效"; }

        var pathRoot = Path.GetPathRoot(target);
        if (!string.IsNullOrEmpty(pathRoot) && PathsEqual(TrimTrailingSeparator(pathRoot), target))
            return "数据目录不能直接设为磁盘根目录，请选择具体子文件夹（如 D:\\YGserver\\data）";

        var fullRoot = TrimTrailingSeparator(Path.GetFullPath(root));
        if (PathsEqual(fullRoot, target)) return "数据目录不能与部署包目录相同";

        foreach (var part in ProtectedSubdirs)
            if (IsWithin(Path.Combine(fullRoot, part), target))
                return $"数据目录不能放在部署目录的 {part} 子目录内";

        if (Path.GetFileName(fullRoot).Equals("deployment", StringComparison.OrdinalIgnoreCase))
        {
            var parent = Directory.GetParent(fullRoot)?.FullName;
            if (!string.IsNullOrEmpty(parent) && IsWithin(Path.Combine(parent, "source"), target))
                return "数据目录不能放在源码目录（source）内";
        }

        if (!string.IsNullOrWhiteSpace(current))
        {
            var source = TrimTrailingSeparator(Path.GetFullPath(current));
            if (copyCurrent && PathsEqual(source, target))
                return "目标目录与当前正在使用的数据目录相同";
            if (copyCurrent && (IsWithin(source, target) || IsWithin(target, source)))
                return "复制迁移时，新数据目录与当前数据目录不能互相包含";
        }
        return null;
    }

    public static bool IsWithin(string parent, string candidate)
    {
        var comp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var p = TrimTrailingSeparator(Path.GetFullPath(parent));
        var c = TrimTrailingSeparator(Path.GetFullPath(candidate));
        if (string.Equals(p, c, comp)) return true;
        var prefix = p + Path.DirectorySeparatorChar;
        return c.StartsWith(prefix, comp);
    }

    public static bool PathsEqual(string a, string b)
    {
        var comp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(TrimTrailingSeparator(Path.GetFullPath(a)), TrimTrailingSeparator(Path.GetFullPath(b)), comp);
    }

    public static string TrimTrailingSeparator(string path)
    {
        if (string.IsNullOrEmpty(path)) return path;
        var root = Path.GetPathRoot(path);
        if (!string.IsNullOrEmpty(root) && string.Equals(path, root, StringComparison.OrdinalIgnoreCase)) return path;
        return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }
}
