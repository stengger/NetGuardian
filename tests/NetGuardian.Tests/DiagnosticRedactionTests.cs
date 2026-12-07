using System.IO.Compression;
using System.Text.Json;
using NetGuardian.Core.Logging;
using NetGuardian.Core.Network;
using NetGuardian.Core.Notifications;
using NetGuardian.Core.Settings;
using Xunit;

namespace NetGuardian.Tests;

public sealed class DiagnosticRedactionTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("NetGuardian-redaction-").FullName;

    [Fact]
    public void 脱敏配置包含更新偏好和版本基线()
    {
        var output = Path.Combine(directory, "update-settings.zip");
        var settings = new AppSettings
        {
            AutoDownloadUpdates = false,
            ShowReleaseNotesAfterUpdate = true,
            LastSeenReleaseNotesVersion = "1.3.5",
            LastAutoUpdateCheckUtc = DateTimeOffset.UtcNow
        };
        DiagnosticBundleExporter.Export(output, settings, directory,
            new ProxyAndVpnSnapshot(false, null, null, null, null, null, [], [], DateTimeOffset.UtcNow));

        using var archive = ZipFile.OpenRead(output);
        using var stream = archive.GetEntry("settings.redacted.json")!.Open();
        using var json = JsonDocument.Parse(stream);
        Assert.False(json.RootElement.GetProperty("autoDownloadUpdates").GetBoolean());
        Assert.True(json.RootElement.GetProperty("showReleaseNotesAfterUpdate").GetBoolean());
        Assert.Equal("1.3.5", json.RootElement.GetProperty("lastSeenReleaseNotesVersion").GetString());
        Assert.False(json.RootElement.TryGetProperty("lastAutoUpdateCheckUtc", out _));
    }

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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 优化文件存在时脱敏并写入诊断包(bool includeOptimization)
    {
        const string secret = "FAKE_OPTIMIZATION_SECRET";
        const string snapshots = """{"latestRoaming":{"samples":[{"bssid":"aa:BB:cc:DD:EE:ff"}],"events":[{"fromBssid":"11:22:33:44:55:66","toBssid":"77:88:99:aa:bb:cc"}]},"ssid":"FAKE_OPTIMIZATION_SECRET"}""";
        const string backup = """[{"displayName":"FAKE_OPTIMIZATION_SECRET","originalRegistryValue":"1"}]""";
        var snapshotsPath = Path.Combine(directory, "optimization-snapshots.json");
        var backupPath = Path.Combine(directory, "adapter-tuning-backup.json");
        if (includeOptimization)
        {
            File.WriteAllText(snapshotsPath, snapshots);
            File.WriteAllText(backupPath, backup);
        }
        var settings = new AppSettings
        {
            Notifications = new NotificationSettings { WebhookUrl = $"https://example.invalid/?token={secret}" }
        };
        var output = Path.Combine(directory, "bundle.zip");
        DiagnosticBundleExporter.Export(output, settings, directory,
            new ProxyAndVpnSnapshot(false, null, null, null, null, null, [], [], DateTimeOffset.UtcNow));
        using var archive = ZipFile.OpenRead(output);
        var snapshotEntry = archive.GetEntry("optimization/optimization-snapshots.json");
        var backupEntry = archive.GetEntry("optimization/adapter-tuning-backup.json");
        if (!includeOptimization)
        {
            Assert.Null(snapshotEntry);
            Assert.Null(backupEntry);
            Assert.Equal(3, archive.Entries.Count);
            return;
        }

        using var snapshotReader = new StreamReader(snapshotEntry!.Open());
        using var backupReader = new StreamReader(backupEntry!.Open());
        var redacted = snapshotReader.ReadToEnd();
        Assert.Contains("aa:BB:cc:**:**:**", redacted);
        Assert.Contains("11:22:33:**:**:**", redacted);
        Assert.Contains("77:88:99:**:**:**", redacted);
        Assert.DoesNotContain(secret, redacted);
        Assert.DoesNotContain(secret, backupReader.ReadToEnd());
        Assert.Equal(snapshots, File.ReadAllText(snapshotsPath));
        Assert.Equal(backup, File.ReadAllText(backupPath));
    }

    public void Dispose() => Directory.Delete(directory, true);
}
