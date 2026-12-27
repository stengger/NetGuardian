using System.IO.Compression;
using System.Text.Json;
using NetGuardian.Core.Logging;
using NetGuardian.Core.Models;
using NetGuardian.Core.Network;
using NetGuardian.Core.Notifications;
using NetGuardian.Core.Settings;
using Xunit;

namespace NetGuardian.Tests;

public sealed class DiagnosticRedactionTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("NetGuardian-redaction-").FullName;

    [Theory]
    [InlineData(DiagnosticExportMode.Privacy)]
    [InlineData(DiagnosticExportMode.Detailed)]
    public void 事件中间一行含残缺字符时不留半行内容也不覆盖相邻记录(DiagnosticExportMode mode)
    {
        var logs = Directory.CreateDirectory(Path.Combine(directory, "logs"));
        File.WriteAllText(Path.Combine(logs.FullName, "events-202612.jsonl"), """
            {"ts":"2026-12-25T07:00:00Z","type":"computer-restart","action":"Reserved"}
            {"ts":"2026-12-25T07:00:01Z","type":"partial-text","detail":"\uD800"}
            {"ts":"2026-12-25T07:00:02Z","type":"computer-restart","action":"Cancelled"}
            """);
        var now = new DateTimeOffset(2026, 12, 25, 8, 0, 0, TimeSpan.Zero);
        var zip = Path.Combine(directory, "mixed.zip");
        var proxy = new ProxyAndVpnSnapshot(false, null, null, null, null, null, [], [], now);
        DiagnosticBundleExporter.ExportAt(zip, new(), directory, proxy, 3, mode, now);
        using var archive = ZipFile.OpenRead(zip);
        using var reader = new StreamReader(archive.GetEntry("logs/events-202612.jsonl")!.Open());
        var text = reader.ReadToEnd();
        Assert.DoesNotContain("partial-text", text);
        var rows = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
        Assert.Equal(3, rows.Length);
        Assert.Equal("Reserved", rows[0].GetProperty("action").GetString());
        Assert.Equal("invalid-json", rows[1].GetProperty("redacted").GetString());
        Assert.Equal("Cancelled", rows[2].GetProperty("action").GetString());
    }

    [Fact]
    public void 默认隐私包跨文件关联网络标识并保留诊断数据()
    {
        const string name = "Lab-宿舍\"A\\B";
        const string device = @"PCI\VEN_8086&DEV_1234\3&123&0&FF";
        var settings = new AppSettings
        {
            Profiles = [new WifiProfile { Ssid = "Lab" }, new WifiProfile { Ssid = name }],
            ExcludedWifiSsids = ["Guest"],
            LastSeenReleaseNotesVersion = "1.7.11"
        };
        var stamp = DateTimeOffset.Now.ToString("O");
        var status = JsonSerializer.Serialize(new
        {
            CurrentSsid = name, Gateway = "192.168.1.20", Address = "2001:db8::42",
            Bssid = "AA-BB-CC-DD-EE-FF", DeviceId = device, SignalPercent = 86,
            State = "Offline", Time = stamp, Detail = "EventOnly"
        });
        Directory.CreateDirectory(Path.Combine(directory, "alerts"));
        var now = DateTime.Now;
        var logs = Directory.CreateDirectory(Path.Combine(directory, "logs")).FullName;
        foreach (var file in new[] { "guardian-status.json", "recovery-budget.json", "alerts/pending-notifications.json", "adapter-tuning-backup.json" })
            File.WriteAllText(Path.Combine(directory, file), status);
        File.WriteAllText(Path.Combine(logs, $"events-{now:yyyyMM}.jsonl"), status + "\n" + """{"ssid":"EventOnly","type":"incident"}""");
        File.WriteAllText(Path.Combine(logs, $"app-{now:yyyyMMdd}.log"),
            $"Lab {name} Guest EventOnly 192.168.1.20 2001:0db8::42 aa:bb:cc:dd:ee:ff {device} 1.7.11 12345 ms 08:09:10 SSID=LogOnly\n" +
            $"embedded={JsonSerializer.Serialize(name)}");
        var snapshot = new ProxyAndVpnSnapshot(true, "http=office.internal:80;https=192.168.1.20:443", null,
            "https://office.internal/a.pac", true, null, [], [], DateTimeOffset.UtcNow);
        var output = Path.Combine(directory, "privacy.zip");
        DiagnosticBundleExporter.Export(output, settings, directory, snapshot);
        using var archive = ZipFile.OpenRead(output);
        string Read(string file)
        {
            using var reader = new StreamReader(archive.GetEntry(file)!.Open());
            return reader.ReadToEnd();
        }
        using var manifest = JsonDocument.Parse(Read("manifest.json"));
        Assert.Equal("privacy", manifest.RootElement.GetProperty("exportMode").GetString());
        using var config = JsonDocument.Parse(Read("settings.redacted.json"));
        Assert.Equal("WiFi-01", config.RootElement.GetProperty("profiles")[0].GetProperty("Ssid").GetString());
        Assert.Equal("WiFi-02", config.RootElement.GetProperty("profiles")[1].GetProperty("Ssid").GetString());
        Assert.Equal("WiFi-03", config.RootElement.GetProperty("excludedWifiSsids")[0].GetString());
        Assert.Equal("1.7.11", config.RootElement.GetProperty("lastSeenReleaseNotesVersion").GetString());
        foreach (var file in new[] { "runtime/guardian-status.json", "runtime/recovery-budget.json", "alerts/pending-notifications.json",
                 "optimization/adapter-tuning-backup.json", $"logs/events-{now:yyyyMM}.jsonl" })
        {
            using var json = JsonDocument.Parse(file.EndsWith(".jsonl") ? Read(file).Split('\n')[0] : Read(file));
            var root = json.RootElement;
            Assert.Equal("WiFi-02", root.GetProperty("CurrentSsid").GetString());
            Assert.Equal("IP-01", root.GetProperty("Gateway").GetString());
            Assert.Equal("IPv6-01", root.GetProperty("Address").GetString());
            Assert.Equal("MAC-01", root.GetProperty("Bssid").GetString());
            Assert.Equal("Device-01", root.GetProperty("DeviceId").GetString());
            Assert.Equal(86, root.GetProperty("SignalPercent").GetInt32());
            Assert.Equal("Offline", root.GetProperty("State").GetString());
            Assert.Equal(stamp, root.GetProperty("Time").GetString());
            Assert.Matches(@"^WiFi-\d+$", root.GetProperty("Detail").GetString());
        }
        var proxy = Read("environment/proxy-vpn.json");
        Assert.Contains("http=Host-01:80;https=IP-01:443", proxy);
        Assert.Contains("https://Host-01/a.pac", proxy);
        Assert.Contains("embedded=\"WiFi-02\"", Read($"logs/app-{now:yyyyMMdd}.log"));
        Assert.Matches(@"WiFi-01 WiFi-02 WiFi-03 WiFi-\d+ IP-01 IPv6-01 MAC-01 Device-01 1\.7\.11 12345 ms 08:09:10 SSID=WiFi-\d+",
            Read($"logs/app-{now:yyyyMMdd}.log"));
        foreach (var entry in archive.Entries)
            foreach (var original in new[] { "Lab", "Guest", "office.internal", "EventOnly", "LogOnly", "VEN_8086", "192.168.1.20", "2001:", "AA-BB" })
                Assert.DoesNotContain(original, Read(entry.FullName));
    }

    [Fact]
    public void 数字网络名与代理地址不遮盖版本时间和故障数字()
    {
        var settings = new AppSettings { Profiles = [new WifiProfile { Ssid = "12" }] };
        var logs = Directory.CreateDirectory(Path.Combine(directory, "logs")).FullName;
        var path = Path.Combine(logs, $"app-{DateTime.Now:yyyyMMdd}.log");
        File.WriteAllText(path, "2026-12-12 12:12:12 SSID=12 v1.7.12 12 ms 12% proxy.lan:8888 IPv6:2001:db8::5\n" +
            "SSID=\"Cafe North\" BSSID=aa-bb-cc-dd-ee-ff\n" +
            """{"Ssid":"Cafe North","Password":"NEVER_SEE"}""");
        var snapshot = new ProxyAndVpnSnapshot(true, "proxy.lan:8888", "<local>;*.lan", null, true, "[2001:db8::5]:80",
            [new("ALL_PROXY", "socks5://user:NEVER_SEE@proxy.lan:8888"), new("NO_PROXY", "2001:db8::5,proxy.lan")],
            [], DateTimeOffset.UtcNow);
        var output = Path.Combine(directory, "numbers.zip");
        DiagnosticBundleExporter.Export(output, settings, directory, snapshot);
        using var archive = ZipFile.OpenRead(output);
        using var reader = new StreamReader(archive.GetEntry($"logs/{Path.GetFileName(path)}")!.Open());
        var text = reader.ReadToEnd();
        Assert.Contains("2026-12-12 12:12:12 SSID=WiFi-01 v1.7.12 12 ms 12% Host-01:8888 IPv6:IPv6-01", text);
        Assert.Contains("SSID=\"WiFi-02\" BSSID=MAC-01", text);
        Assert.DoesNotContain("Cafe North", text);
        Assert.DoesNotContain("NEVER_SEE", text);
        using var proxy = new StreamReader(archive.GetEntry("environment/proxy-vpn.json")!.Open());
        var info = proxy.ReadToEnd();
        Assert.Contains("socks5://Host-01:8888", info);
        Assert.Contains("IPv6-01,Host-01", info);
        Assert.DoesNotContain("NEVER_SEE", info);
    }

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
    public void 详细诊断包所有条目脱敏并且原始日志不变()
    {
        const string secret = "FAKE_PAC_SECRET_456";
        var log = $"代理 https://example.invalid/proxy.pac?token={secret}\npassword=FAKE_PASSWORD_789\n正常诊断：网关正常\n" +
            "MyWifi 192.168.1.2 2001:db8::1 AA-BB-CC-DD-EE-FF USB\\VID_ABCD\\123\n" +
            "Cookie: a=FAKE_COOKIE; b=FAKE_COOKIE2\nAuthorization: Bearer FAKE_AUTH\nFAKE_HOOK FAKE_ID";
        Directory.CreateDirectory(Path.Combine(directory, "logs"));
        var path = Path.Combine(directory, "logs", $"app-{DateTime.Now:yyyyMMdd}.log");
        File.WriteAllText(path, log);
        File.WriteAllText(Path.Combine(directory, "guardian-status.json"), JsonSerializer.Serialize(new
        {
            token = "FAKE_STATUS_SECRET_123", WifiPassword = "FAKE_密码", CredentialId = "FAKE_OLD",
            Url = "https://u:FAKE_USERINFO@test.invalid/path?id=1&cookie=FAKE_URL"
        }));
        Directory.CreateDirectory(Path.Combine(directory, "portal-credentials"));
        File.WriteAllText(Path.Combine(directory, "portal-credentials", "private.dat"), "FAKE_PRIVATE");
        var snapshot = new ProxyAndVpnSnapshot(false, null, null,
            $"https://example.invalid/proxy.pac?token={secret}", null, null, [], [], DateTimeOffset.UtcNow);
        var output = Path.Combine(directory, "bundle.zip");
        var settings = new AppSettings
        {
            Profiles = [new WifiProfile { Ssid = "MyWifi", PortalAuth = new PortalAuthConfig { CredentialId = "FAKE_ID" } }],
            Notifications = new NotificationSettings { WebhookUrl = "https://example.invalid/hook/FAKE_HOOK?key=FAKE_KEY" }
        };
        DiagnosticBundleExporter.Export(output, settings, directory, snapshot, mode: DiagnosticExportMode.Detailed);
        using var archive = ZipFile.OpenRead(output);
        Assert.DoesNotContain(archive.Entries, entry => entry.FullName.Contains("portal-credentials"));
        foreach (var entry in archive.Entries)
        {
            using var reader = new StreamReader(entry.Open());
            var text = reader.ReadToEnd();
            if (entry.FullName.EndsWith(".json"))
            {
                using var parsed = System.Text.Json.JsonDocument.Parse(text);
            }
            Assert.DoesNotContain("FAKE_", text);
            if (entry.FullName == "manifest.json")
            {
                using var manifest = JsonDocument.Parse(text);
                Assert.Equal("detailed", manifest.RootElement.GetProperty("exportMode").GetString());
            }
            if (entry.FullName.EndsWith(".log"))
                Assert.Contains(@"MyWifi 192.168.1.2 2001:db8::1 AA-BB-CC-DD-EE-FF USB\VID_ABCD\123", text);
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
    [InlineData("wifiPassword=FAKE_SECRET")]
    [InlineData("PortalCredentialId=FAKE_SECRET")]
    [InlineData("Authorization: Bearer FAKE_SECRET")]
    [InlineData("Cookie: sid=123; session=FAKE_SECRET")]
    [InlineData("socks5://user:FAKE_SECRET@host:8888")]
    [InlineData("https://open.feishu.cn/open-apis/bot/v2/hook/FAKE_SECRET")]
    [InlineData("Wi-Fi 密码：FAKE_SECRET")]
    [InlineData("Cookie: first=\"FAKE_SECRET\"; id=FAKE_SECRET")]
    [InlineData("https://example.invalid/path?authorization=Bearer%20FAKE_SECRET&next=1")]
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
            // 基础条目包含 settings.redacted.json、environment/proxy-vpn.json、runtime/recovery-summary.json 与 manifest.json。
            Assert.NotNull(archive.GetEntry("runtime/recovery-summary.json"));
            Assert.Equal(4, archive.Entries.Count);
            return;
        }

        using var snapshotReader = new StreamReader(snapshotEntry!.Open());
        using var backupReader = new StreamReader(backupEntry!.Open());
        var redacted = snapshotReader.ReadToEnd();
        Assert.Contains("MAC-01", redacted);
        Assert.Contains("MAC-02", redacted);
        Assert.Contains("MAC-03", redacted);
        Assert.DoesNotContain("aa:BB:cc", redacted);
        Assert.DoesNotContain("11:22:33", redacted);
        Assert.DoesNotContain("77:88:99", redacted);
        Assert.DoesNotContain(secret, redacted);
        Assert.DoesNotContain(secret, backupReader.ReadToEnd());
        Assert.Equal(snapshots, File.ReadAllText(snapshotsPath));
        Assert.Equal(backup, File.ReadAllText(backupPath));
    }

    public void Dispose() => Directory.Delete(directory, true);
}
