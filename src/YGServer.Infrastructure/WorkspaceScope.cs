using System.Security.Cryptography;
using System.Text;

namespace YGServer.Infrastructure;

public sealed class WorkspaceException(string message) : Exception(message);

/// <summary>
/// 用户工作区路径解析：规范化后必须仍在根目录内。拒绝绝对路径、UNC、驱动器号、`..`、NTFS ADS、保留名、
/// 尾点/尾随空格，以及沿途的 reparse point（junction/symlink）。
/// </summary>
public static class WorkspaceScope
{
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    public static string Resolve(string root, string? relative)
    {
        relative ??= "";
        if (relative.Length == 0 || relative == ".") return Path.GetFullPath(root);
        if (relative.IndexOf('\0') >= 0) throw new WorkspaceException("路径包含非法字符");
        if (relative.StartsWith("\\\\") || relative.StartsWith("//")) throw new WorkspaceException("不允许 UNC 路径");
        if (Path.IsPathRooted(relative) || relative.StartsWith("/") || relative.StartsWith("\\")) throw new WorkspaceException("只能使用相对于工作区的路径");
        if (relative.Contains(':')) throw new WorkspaceException("路径不允许包含冒号（驱动器号/备用数据流）");
        var segs = relative.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var s in segs)
        {
            if (s == "..") throw new WorkspaceException("路径不允许包含 ..");
            if (s == ".") continue;
            if (s.EndsWith('.') || s.EndsWith(' ')) throw new WorkspaceException($"路径段不能以点或空格结尾：{s}");
            var stem = s.Split('.')[0].TrimEnd();
            if (Reserved.Contains(stem)) throw new WorkspaceException($"不允许使用保留名：{s}");
            foreach (var ch in s) if (ch < 32 || "<>\"|?*".Contains(ch)) throw new WorkspaceException($"路径段含非法字符：{s}");
        }
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var full = Path.GetFullPath(Path.Combine(rootFull, string.Join(Path.DirectorySeparatorChar, segs)));
        if (!full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && !string.Equals(full, rootFull, StringComparison.OrdinalIgnoreCase))
            throw new WorkspaceException("路径超出工作区");
        var cur = rootFull;
        foreach (var s in segs.Where(s => s != "."))
        {
            cur = Path.Combine(cur, s);
            if (!File.Exists(cur) && !Directory.Exists(cur)) break;
            if ((File.GetAttributes(cur) & FileAttributes.ReparsePoint) != 0) throw new WorkspaceException("不允许通过链接/联接点访问：" + s);
        }
        return full;
    }

    public static string Relative(string root, string full) =>
        Path.GetRelativePath(Path.GetFullPath(root), full).Replace('\\', '/');
}

/// <summary>
/// 密钥保护：Windows 用 DPAPI（LocalMachine）；其他平台用 AES-GCM，密钥由环境变量派生。
/// 非 Windows 上绝不落明文：以前是 "plain:" + Base64（等同明文），现在改为 fail-closed。
/// 历史 "plain:" 值仍可读（避免老数据无法解密），但 Protect 不再产生 plain:。
/// </summary>
public static class SecretProtector
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("YGServer.v1");

    /// <summary>非 Windows 平台的密钥环环境变量名。</summary>
    public const string KeyringEnvVar = "YGS_KEYRING_SECRET";

    private const string PlainPrefix = "plain:";
    private const string DpapiPrefix = "dpapi:";
    private const string AesGcmPrefix = "aesgcm:";
    private const int NonceSize = 12;
    private const int TagSize = 16;

    public static string Protect(string plain)
    {
        if (string.IsNullOrEmpty(plain)) return "";
        var bytes = Encoding.UTF8.GetBytes(plain);
        if (OperatingSystem.IsWindows())
            return DpapiPrefix + Convert.ToBase64String(ProtectedData.Protect(bytes, Entropy, DataProtectionScope.LocalMachine));

        // 非 Windows：AES-GCM 加密。密钥从环境变量派生；没配置就抛异常，绝不退回明文。
        var key = DeriveKey();
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var tag = new byte[TagSize];
        var cipher = new byte[bytes.Length];
        using (var aes = new AesGcm(key, TagSize))
            aes.Encrypt(nonce, bytes, cipher, tag);
        var payload = new byte[NonceSize + TagSize + cipher.Length];
        Buffer.BlockCopy(nonce, 0, payload, 0, NonceSize);
        Buffer.BlockCopy(tag, 0, payload, NonceSize, TagSize);
        Buffer.BlockCopy(cipher, 0, payload, NonceSize + TagSize, cipher.Length);
        return AesGcmPrefix + Convert.ToBase64String(payload);
    }

    public static string Unprotect(string stored)
    {
        if (string.IsNullOrEmpty(stored)) return "";
        // 历史兼容：老版本在非 Windows 上写的是 plain:（等同明文），必须还能读出来。
        if (stored.StartsWith(PlainPrefix)) return Encoding.UTF8.GetString(Convert.FromBase64String(stored[PlainPrefix.Length..]));
        if (stored.StartsWith(DpapiPrefix))
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("DPAPI 密钥只能在 Windows 上解密");
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored[DpapiPrefix.Length..]), Entropy, DataProtectionScope.LocalMachine));
        }
        if (stored.StartsWith(AesGcmPrefix))
        {
            var payload = Convert.FromBase64String(stored[AesGcmPrefix.Length..]);
            if (payload.Length < NonceSize + TagSize) throw new CryptographicException("密钥数据已损坏");
            var nonce = payload[..NonceSize];
            var tag = payload[NonceSize..(NonceSize + TagSize)];
            var cipher = payload[(NonceSize + TagSize)..];
            var plain = new byte[cipher.Length];
            using (var aes = new AesGcm(DeriveKey(), TagSize))
                aes.Decrypt(nonce, cipher, tag, plain);
            return Encoding.UTF8.GetString(plain);
        }
        return stored;
    }

    /// <summary>派生 AES 密钥；环境变量缺失时 fail-closed（抛异常，绝不落明文）。</summary>
    private static byte[] DeriveKey()
    {
        var secret = Environment.GetEnvironmentVariable(KeyringEnvVar);
        if (string.IsNullOrWhiteSpace(secret))
            throw new PlatformNotSupportedException(
                $"未设置环境变量 {KeyringEnvVar}，无法安全保存密钥。请先设置它（建议 32 字节以上随机串，例如 `setx {KeyringEnvVar} <随机串>`）再重试；"
                + "在此之前系统不会把密钥以明文形式写入磁盘。");
        return SHA256.HashData(Encoding.UTF8.GetBytes(secret));
    }

    public static string Mask(string plain) => string.IsNullOrEmpty(plain) ? "" : plain.Length <= 8 ? "****" : plain[..3] + "****" + plain[^4..];
}
