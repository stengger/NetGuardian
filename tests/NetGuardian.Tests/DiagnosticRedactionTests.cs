using System.IO.Compression;
using NetGuardian.Core.Logging;
using NetGuardian.Core.Network;
using NetGuardian.Core.Settings;
using Xunit;

namespace NetGuardian.Tests;

public sealed class DiagnosticRedactionTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("NetGuardian-redaction-").FullName;

    [Fact]
    public void 诊断包所有条目脱敏并且原始日志不变()
    {
        const string secret = "FAKE_PAC_SECRET_456";
        var log = $"代理 https://example.invalid/proxy.pac?token={secret}\npassword=FAKE_PASSWORD_789\n正常诊断：网关正常";
        Directory.CreateDirectory(Path.Combine(directory, "logs"));
        var path = Path.Combine(directory, "logs", $"app-{DateTime.Now:yyyyMMdd}.log");
        File.WriteAllText(path, log);
        File.WriteAllText(Path.Combine(directory, "guardian-status.json"), "{\"token\":\"FAKE_STATUS_SECRET_123\"}");
        var snapshot = new ProxyAndVpnSnapshot(false, null, null,
            $"https://example.invalid/proxy.pac?token={secret}", null, null, [], [], DateTimeOffset.UtcNow);
        var output = Path.Combine(directory, "bundle.zip");
        DiagnosticBundleExporter.Export(output, new AppSettings(), directory, snapshot);
        using var archive = ZipFile.OpenRead(output);
        foreach (var entry in archive.Entries)
        {
            using var reader = new StreamReader(entry.Open());
            var text = reader.ReadToEnd();
            if (entry.FullName.EndsWith(".json"))
            {
                using var parsed = System.Text.Json.JsonDocument.Parse(text);
            }
            Assert.DoesNotContain(secret, text);
            Assert.DoesNotContain("FAKE_PASSWORD_789", text);
            Assert.DoesNotContain("FAKE_STATUS_SECRET_123", text);
        }
        Assert.Equal(log, File.ReadAllText(path));
        using var proxyReader = new StreamReader(archive.GetEntry("environment/proxy-vpn.json")!.Open());
        Assert.Contains("example.invalid/proxy.pac", proxyReader.ReadToEnd());
    }

    [Theory]
    [InlineData("https://user:FAKE_SECRET@example.invalid/proxy.pac?ToKeN=FAKE_SECRET")]
    [InlineData("https://example.invalid/proxy.pac?%74oken=FAKE_SECRET")]
    [InlineData("https://example.invalid/proxy.pac?normal=1\\u0026token=FAKE_SECRET")]
    [InlineData("{\"Password\":\"FAKE_SECRET\",\"ok\":true}")]
    [InlineData("password=FAKE_SECRET 正常诊断")]
    public void 导出清洗识别常见秘密格式(string text)
    {
        Assert.DoesNotContain("FAKE_SECRET", DiagnosticTextRedactor.Redact(text, []));
    }

    [Fact]
    public void 大日志丢弃残缺行并保留中文且可跳过锁定文件()
    {
        var logs = Directory.CreateDirectory(Path.Combine(directory, "logs")).FullName;
        File.WriteAllText(Path.Combine(logs, $"app-{DateTime.Now:yyyyMMdd}.log"), new string('a', 6 * 1024 * 1024) + "\n中文完整行\n");
        var status = Path.Combine(directory, "guardian-status.json");
        File.WriteAllText(status, "secret");
        using var locked = new FileStream(status, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var output = Path.Combine(directory, "large.zip");
        DiagnosticBundleExporter.Export(output, new AppSettings(), directory, new ProxyAndVpnSnapshot(false, null, null, null, null, null, [], [], DateTimeOffset.UtcNow));
        using var archive = ZipFile.OpenRead(output);
        using var reader = new StreamReader(archive.Entries.Single(e => e.FullName.StartsWith("logs/")).Open());
        var text = reader.ReadToEnd();
        Assert.Contains("中文完整行", text);
        Assert.DoesNotContain("aaaa", text);
        Assert.DoesNotContain("\uFFFD", text);
        Assert.Null(archive.GetEntry("runtime/guardian-status.json"));
    }

    public void Dispose() => Directory.Delete(directory, true);
}
