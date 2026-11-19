using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using YGServer.Infrastructure;
using YGServer.Kernel;

// 本文件里的用例会改进程级环境变量（密钥环），必须串行执行，避免与其它用例互相干扰。
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace YGServer.Tests;

/// <summary>
/// 测试进程初始化：给非 Windows 平台提供默认的密钥环密钥。
/// 原因：SecretProtector 现在是 fail-closed 的（缺少 YGS_KEYRING_SECRET 就拒绝保存密钥），
/// 既有用例 DomainTests.SecretProtector_RoundTrip_AndMask 依赖 Protect/Unprotect 往返，
/// 若不提供默认值它会因为这次行为变更而失败。生产环境仍然必须显式配置 YGS_KEYRING_SECRET。
/// </summary>
internal static class InfraTestBootstrap
{
    [ModuleInitializer]
    internal static void Init()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(SecretProtector.KeyringEnvVar)))
            Environment.SetEnvironmentVariable(SecretProtector.KeyringEnvVar, "ygserver-infra-fix-tests-default-keyring-secret");
    }
}

/// <summary>基础设施层缺陷修复的回归用例。</summary>
public class InfraFixTests
{
    // ===== C13 密钥保护 =====

    [Fact]
    public void SecretProtector_保护后能还原且不出现明文()
    {
        var saved = Environment.GetEnvironmentVariable(SecretProtector.KeyringEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(SecretProtector.KeyringEnvVar, "unit-test-keyring-secret");
            var stored = SecretProtector.Protect("sk-abcdef123456");
            Assert.DoesNotContain("abcdef", stored);
            Assert.DoesNotContain("sk-abcdef", stored);
            Assert.Equal("sk-abcdef123456", SecretProtector.Unprotect(stored));
            Assert.Equal("", SecretProtector.Protect(""));
            // 非 Windows 走 AES-GCM，不再产生明文前缀
            if (!OperatingSystem.IsWindows()) Assert.StartsWith("aesgcm:", stored);
        }
        finally { Environment.SetEnvironmentVariable(SecretProtector.KeyringEnvVar, saved); }
    }

    [Fact]
    public void SecretProtector_非Windows缺少密钥环时拒绝落盘()
    {
        if (OperatingSystem.IsWindows()) return;   // Windows 用 DPAPI，不依赖环境变量
        var saved = Environment.GetEnvironmentVariable(SecretProtector.KeyringEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(SecretProtector.KeyringEnvVar, null);
            var ex = Assert.Throws<PlatformNotSupportedException>(() => { _ = SecretProtector.Protect("sk-secret"); });
            Assert.Contains(SecretProtector.KeyringEnvVar, ex.Message);
        }
        finally { Environment.SetEnvironmentVariable(SecretProtector.KeyringEnvVar, saved); }
    }

    [Fact]
    public void SecretProtector_历史plain值仍可读()
    {
        var legacy = "plain:" + Convert.ToBase64String(Encoding.UTF8.GetBytes("sk-legacy"));
        Assert.Equal("sk-legacy", SecretProtector.Unprotect(legacy));
    }

    // ===== C6 交付校验：文本来源与「无法判定」 =====

    [Fact]
    public void 交付校验_同名HTML比PDF新时不得用它兜底()
    {
        using var t = new TempDir();
        var pdf = Path.Combine(t.Path, "x.pdf");
        var html = Path.Combine(t.Path, "x.html");
        File.WriteAllText(pdf, "%PDF-1.4\n(PDFONLY)\n%%EOF");
        File.WriteAllText(html, "<html>HTMLONLY</html>");
        File.SetLastWriteTimeUtc(html, DateTime.UtcNow.AddMinutes(5));   // HTML 更新 → 与 PDF 已分叉

        var report = DeliveryChecker.Check(new[] { pdf }, new[] { new CheckItem("pdf.required", "HTMLONLY") });
        var r = report.Results[0];
        Assert.Equal("fail", r.Verdict);
        Assert.Contains("PDF 文本层", r.Detail);
        Assert.DoesNotContain("HTML", r.Detail);
    }

    [Fact]
    public void 交付校验_同名HTML不晚于PDF时可用它兜底()
    {
        using var t = new TempDir();
        var pdf = Path.Combine(t.Path, "x.pdf");
        var html = Path.Combine(t.Path, "x.html");
        File.WriteAllText(pdf, "%PDF-1.4\n(PDFONLY)\n%%EOF");
        File.WriteAllText(html, "<html>HTMLONLY</html>");
        File.SetLastWriteTimeUtc(html, DateTime.UtcNow.AddMinutes(-5));   // HTML 更早 → 同源未分叉

        var report = DeliveryChecker.Check(new[] { pdf }, new[] { new CheckItem("pdf.required", "HTMLONLY") });
        var r = report.Results[0];
        Assert.Equal("pass", r.Verdict);
        Assert.Contains("同名 HTML 源", r.Detail);
    }

    [Fact]
    public void 交付校验_文本不可靠时判无法判定而不是失败()
    {
        using var t = new TempDir();
        var pdf = Path.Combine(t.Path, "u.pdf");
        // /ToUnicode + CID 十六进制串 → 文本提取不可靠（嵌入子集字体）
        File.WriteAllText(pdf, "%PDF-1.4 /ToUnicode <0041> Tj (SOMETHING)\n%%EOF");

        var report = DeliveryChecker.Check(new[] { pdf }, new[] { new CheckItem("pdf.required", "根本不存在的词") });
        var r = report.Results[0];
        Assert.Equal("unknown", r.Verdict);
        Assert.True(report.HasUnknown);
        Assert.Equal(0, report.FailCount);
        Assert.False(report.Passed);
    }

    // ===== C7 解压炸弹 =====

    [Fact]
    public void 交付校验_解压炸弹被提前中止()
    {
        // 30MB 的 0（高压缩比）：如果先解完再判断上限，判断之前内存就已经被吃满。
        var payload = DeflateWithZlibHeader(new byte[30 * 1024 * 1024]);
        Assert.True(payload.Length < 1024 * 1024, "构造的数据应当是高压缩比的");

        var m = typeof(PdfInspect).GetMethod("Inflate", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(m);
        var result = m!.Invoke(null, new object?[] { payload, 0, payload.Length });
        Assert.Null(result);   // 超限 → 立刻中止并返回 null
    }

    /// <summary>造一个 zlib 头 + raw deflate 的数据（Inflate 会跳过前 2 字节 zlib 头）。</summary>
    private static byte[] DeflateWithZlibHeader(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var ds = new System.IO.Compression.DeflateStream(ms, System.IO.Compression.CompressionMode.Compress, leaveOpen: true))
            ds.Write(data, 0, data.Length);
        var raw = ms.ToArray();
        var payload = new byte[raw.Length + 2];
        Buffer.BlockCopy(raw, 0, payload, 2, raw.Length);
        return payload;
    }

    // ===== C9 附件正文缓存 =====

    [Fact]
    public void 附件正文缓存_有容量上限()
    {
        var user = "u-" + Guid.NewGuid().ToString("N");
        for (var i = 0; i < AttachmentTextStore.MaxEntries + 50; i++)
            AttachmentTextStore.Put(user, "att" + i, "正文" + i);

        Assert.True(AttachmentTextStore.Count <= AttachmentTextStore.MaxEntries,
            "缓存条目数必须受上限约束，否则长期运行会 OOM");
        Assert.Null(AttachmentTextStore.Get(user, "att0"));                       // 最早的条目被淘汰
        Assert.NotNull(AttachmentTextStore.Get(user, "att" + (AttachmentTextStore.MaxEntries + 49)));  // 最新的还在
    }

    [Fact]
    public void 附件正文缓存_Remove能删掉条目()
    {
        var user = "u-" + Guid.NewGuid().ToString("N");
        AttachmentTextStore.Put(user, "att-x", "正文");
        Assert.NotNull(AttachmentTextStore.Get(user, "att-x"));
        AttachmentTextStore.Remove(user, "att-x");
        Assert.Null(AttachmentTextStore.Get(user, "att-x"));
    }

    // ===== C10 记忆存储 =====

    [Fact]
    public void 记忆存储_文件不存在返回空()
    {
        using var t = new TempDir();
        using var db = new SqliteDb(Path.Combine(t.Path, "u.db"));
        var store = new MemoryStore(_ => t.Path, _ => db);
        Assert.Empty(store.ReadCore("u1"));
        Assert.Equal("", store.ReadDaily("u1", DateTimeOffset.Now));
    }

    [Fact]
    public void 记忆存储_读取失败必须抛异常而不是当成没有记忆()
    {
        using var t = new TempDir();
        using var db = new SqliteDb(Path.Combine(t.Path, "u.db"));
        // 用目录占住 MEMORY.md 的位置 → 读取必然失败
        Directory.CreateDirectory(Path.Combine(t.Path, MemoryDoc.CoreFile));
        var store = new MemoryStore(_ => t.Path, _ => db);
        Assert.Throws<IOException>(() => { _ = store.ReadCore("u1"); });
    }

    // ===== C3 / C5 搜索错误文案 =====

    [Fact]
    public void 搜索_区分用户取消与客户端超时()
    {
        Assert.Equal("请求超时（30 秒内未响应）", SearchEngine.Describe(new TaskCanceledException()));
        Assert.Equal("已取消（用户中止）", SearchEngine.Describe(new OperationCanceledException(), userCanceled: true));
        Assert.Contains("已取消", SearchEngine.Describe(new OperationCanceledException()));
    }

    [Fact]
    public void 搜索_供应商错误不回传响应正文()
    {
        var msg = SearchEngine.StatusMessage(System.Net.HttpStatusCode.InternalServerError, "内部提示：你的 key 是 sk-secret-1234");
        Assert.Equal("HTTP 500", msg);
        Assert.DoesNotContain("sk-secret", msg);
    }
}
