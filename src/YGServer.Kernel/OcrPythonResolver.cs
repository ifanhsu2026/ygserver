namespace YGServer.Kernel;

/// <summary>
/// 定位 OCR 子进程需要的 Python 解释器。
///
/// 为什么需要它：YGServer 以 Windows 系统服务（<c>NT AUTHORITY\LocalService</c>）运行时，
/// **机器级 PATH 里没有 python** —— python 通常只装在某个交互式用户的**用户级** PATH 下，
/// 而服务账户不加载用户级环境变量。此前 OCR 子进程写死 <c>FileName = "python"</c>，
/// 于是服务进程里 <c>Process.Start("python")</c> 必然抛「系统找不到指定的文件」，
/// **所有扫描版 PDF 与图片的文字抽取全部失败**（extractStatus=failed、正文为空）。
/// 而 Doctor 自检只检查「扩展包目录是否存在」，照样报绿灯，把故障完全掩盖了。
///
/// 解析优先级（先到先用，全部要求**绝对路径**，不依赖调用方的 PATH）：
///   1. 配置项 <c>ocrPython</c>（config/server.json，由安装器写入）
///   2. 环境变量 <c>YG_OCR_PYTHON</c>
///   3. 扩展包自带解释器（addons/ocr-rapidocr/python/python.exe 等）
///   4. 常见安装位置扫描（用户级 Python、系统级 Python、Anaconda 等）
///   5. 当前进程 PATH
/// </summary>
public static class OcrPythonResolver
{
    /// <summary>环境变量名：可手工指定 OCR 解释器（绝对路径）。</summary>
    public const string EnvVar = "YG_OCR_PYTHON";

    /// <summary>解析解释器绝对路径；解析不到返回 null。</summary>
    public static string? Resolve(string? addonRoot, string? configured = null)
    {
        foreach (var c in Candidates(addonRoot, configured))
        {
            var hit = ResolveOne(c);
            if (hit != null) return hit;
        }
        return null;
    }

    /// <summary>
    /// 单个候选 → 绝对路径。绝对路径要求文件存在；
    /// 裸命令名（如 python3）先按当前目录找，再按当前进程 PATH 找。
    /// </summary>
    private static string? ResolveOne(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return null;
        try
        {
            if (Path.IsPathRooted(candidate))
                return File.Exists(candidate) ? Path.GetFullPath(candidate) : null;
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
            foreach (var exe in FromPath(Path.GetFileNameWithoutExtension(candidate))) return exe;
            return null;
        }
        catch { return null; }
    }

    /// <summary>
    /// 只在**当前进程**的 PATH 里找解释器（安装器用：它跑在交互式用户会话里，
    /// 此时用户级 PATH 可见；服务账户里则通常找不到）。
    /// </summary>
    public static string? ResolveFromPath(string exeName = "python")
    {
        foreach (var p in FromPath(exeName)) return p;
        return null;
    }

    /// <summary>候选解释器路径（按优先级）。</summary>
    public static IEnumerable<string> Candidates(string? addonRoot, string? configured = null)
    {
        if (!string.IsNullOrWhiteSpace(configured)) yield return configured.Trim();

        var env = SafeEnv(EnvVar);
        if (!string.IsNullOrWhiteSpace(env)) yield return env.Trim();

        if (!string.IsNullOrWhiteSpace(addonRoot))
        {
            // 扩展包自带解释器（**最优先**：服务账户只能读部署目录，读不到任何用户目录）
            yield return Path.Combine(addonRoot, "runtime", "python.exe");
            yield return Path.Combine(addonRoot, "runtime", "python3.exe");
            yield return Path.Combine(addonRoot, "python", "python.exe");
            yield return Path.Combine(addonRoot, "python.exe");
            yield return Path.Combine(addonRoot, "python", "Scripts", "python.exe");
            yield return Path.Combine(addonRoot, "bin", "python.exe");
        }

        foreach (var p in WellKnownLocations()) yield return p;
        foreach (var p in FromPath()) yield return p;
    }

    /// <summary>常见安装位置（Windows）。用户级安装最常见，排在最前。</summary>
    public static IEnumerable<string> WellKnownLocations()
    {
        if (!OperatingSystem.IsWindows()) yield break;

        // 1) 用户级：C:\Users\<用户>\AppData\Local\Programs\Python\Python3xx\python.exe
        //    —— 服务账户（LocalService）不加载用户级 PATH，但只要目录 ACL 可读就能直接跑这个绝对路径
        foreach (var userDir in EnumerateDirs(Path.Combine("C:", "Users")))
        {
            foreach (var exe in EnumeratePythonInstalls(Path.Combine(userDir, "AppData", "Local", "Programs", "Python")))
                yield return exe;
            foreach (var exe in EnumeratePythonInstalls(Path.Combine(userDir, "AppData", "Local", "Programs")))
                yield return exe;
        }

        // 2) 系统级：C:\Program Files\Python3xx\python.exe
        foreach (var exe in EnumeratePythonInstalls(Path.Combine("C:", "Program Files")))
            yield return exe;

        // 3) 盘根直装：C:\Python3xx\python.exe
        foreach (var exe in EnumeratePythonInstalls("C:\\"))
            yield return exe;

        // 4) 当前用户 LOCALAPPDATA（交互式会话下即本用户）
        var local = SafeEnv("LOCALAPPDATA");
        if (!string.IsNullOrWhiteSpace(local))
            foreach (var exe in EnumeratePythonInstalls(Path.Combine(local, "Programs", "Python")))
                yield return exe;

        // 5) Anaconda / Miniconda
        yield return Path.Combine("C:", "ProgramData", "Anaconda3", "python.exe");
        yield return Path.Combine("C:", "ProgramData", "Miniconda3", "python.exe");
    }

    /// <summary>列出一级子目录（忽略无权限项）。</summary>
    private static IEnumerable<string> EnumerateDirs(string root)
    {
        List<string> dirs = [];
        try
        {
            if (!Directory.Exists(root)) yield break;
            dirs.AddRange(Directory.EnumerateDirectories(root).Take(64));
        }
        catch { yield break; }
        foreach (var d in dirs) yield return d;
    }

    /// <summary>当前进程 PATH 里的 python（Windows 下按 PATH 目录逐个找）。</summary>
    public static IEnumerable<string> FromPath(string exeName = "python")
    {
        var path = SafeEnv("PATH");
        if (string.IsNullOrWhiteSpace(path)) yield break;
        var exts = OperatingSystem.IsWindows()
            ? (SafeEnv("PATHEXT") ?? ".EXE;.CMD;.BAT").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : new[] { "" };
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var ext in exts)
            {
                var candidate = Path.Combine(dir.Trim(), exeName + (ext.Length > 0 ? ext.ToLowerInvariant() : ""));
                if (File.Exists(candidate)) { yield return candidate; yield break; }
                var upper = Path.Combine(dir.Trim(), exeName + (ext.Length > 0 ? ext.ToUpperInvariant() : ""));
                if (File.Exists(upper)) { yield return upper; yield break; }
            }
        }
    }

    /// <summary>在给定根目录下找 Python3xx\python.exe（按版本号从新到旧）。</summary>
    private static IEnumerable<string> EnumeratePythonInstalls(string root)
    {
        List<string> dirs = [];
        try
        {
            if (!Directory.Exists(root)) yield break;
            dirs.AddRange(Directory.EnumerateDirectories(root, "Python3*").Take(50));
        }
        catch { yield break; }

        foreach (var d in dirs.OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
        {
            var exe = Path.Combine(d, "python.exe");
            if (File.Exists(exe)) yield return exe;
        }
    }

    private static string? SafeEnv(string name)
    {
        try { return Environment.GetEnvironmentVariable(name); } catch { return null; }
    }
}
