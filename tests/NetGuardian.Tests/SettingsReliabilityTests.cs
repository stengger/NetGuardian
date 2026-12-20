using System.Text.Json;
using NetGuardian.Core.Models;
using NetGuardian.Core.Notifications;
using NetGuardian.Core.Settings;
using Xunit;

namespace NetGuardian.Tests;

public sealed class SettingsReliabilityTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "NetGuardian-settings-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void 旧配置默认开启更新偏好且没有历史记录()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "settings.json");
        File.WriteAllText(path, """{"language":"en-US","startMinimizedToTray":true}""");

        var store = new SettingsStore(path);
        Assert.True(store.TryLoad(out var settings));
        Assert.Equal("en-US", settings.Language);
        Assert.True(settings.AutoDownloadUpdates);
        Assert.True(settings.ShowReleaseNotesAfterUpdate);
        Assert.Null(settings.LastSeenReleaseNotesVersion);
        Assert.Null(settings.LastAutoUpdateCheckUtc);
    }

    [Theory]
    [InlineData("{\"policy\":null}")]
    [InlineData("{\"profiles\":null}")]
    [InlineData("{\"profiles\":[null]}")]
    [InlineData("{\"notifications\":123}")]
    [InlineData("{\"notifications\":{\"webhookUrl\":123}}")]
    [InlineData("[]")]
    [InlineData("null")]
    public void 结构损坏的配置回退最近有效备份(string invalidJson)
    {
        var path = Path.Combine(_directory, "settings.json");
        var store = new SettingsStore(path);
        store.Save(new AppSettings { Profiles = [new WifiProfile { Ssid = "备用网络" }] });
        store.Save(new AppSettings { Profiles = [new WifiProfile { Ssid = "新网络" }] });
        File.WriteAllText(path, invalidJson);
        Assert.False(store.TryLoadPrimary(out _));
        Assert.Equal("备用网络", store.Load().Profiles.Single().Ssid);
    }

    [Theory]
    [InlineData("dpapi:v1:not-valid-base64!!!")]
    [InlineData("dpapi:v1:AQIDBAUGBwgJ")]
    public void 无法解密的Webhook密文不阻断主配置读取也不回退旧授权(string brokenCiphertext)
    {
        if (!OperatingSystem.IsWindows()) return;

        var path = Path.Combine(_directory, "settings.json");
        var store = new SettingsStore(path);
        // 备份中曾开启高风险与整机重启；主配置已显式撤销这些授权。
        store.Save(new AppSettings
        {
            EnableComputerRestart = true,
            Policy = new MonitorPolicy { EnableHighRiskRecovery = true },
            Profiles = [new WifiProfile { Ssid = "OldBackup" }]
        });
        store.Save(new AppSettings
        {
            Language = "zh-CN",
            EnableComputerRestart = false,
            Policy = new MonitorPolicy { EnableHighRiskRecovery = false },
            Profiles = [new WifiProfile { Ssid = "PrimaryNet" }],
            Notifications = new NotificationSettings { Enabled = true, WebhookUrl = "https://example.invalid/hook" }
        });

        // 模拟跨机迁移或系统重装导致 DPAPI 密文不可解密。
        var raw = File.ReadAllText(path);
        using var doc = JsonDocument.Parse(raw);
        var mutated = System.Text.Json.Nodes.JsonNode.Parse(raw)!.AsObject();
        mutated["notifications"]!.AsObject()["webhookUrl"] = brokenCiphertext;
        File.WriteAllText(path, mutated.ToJsonString());

        Assert.True(store.TryLoadPrimary(out var primary));
        Assert.False(primary.EnableComputerRestart);
        Assert.False(primary.Policy.EnableHighRiskRecovery);
        Assert.Equal("PrimaryNet", primary.Profiles.Single().Ssid);
        Assert.True(primary.Notifications.WebhookSecretUnreadable);
        Assert.Equal(string.Empty, primary.Notifications.WebhookUrl);
        Assert.False(primary.Notifications.IsConfigured());

        // 普通设置修改保存后仍保留原密文，不静默清空，也不恢复旧备份。
        primary.Language = "en-US";
        store.Save(primary);
        Assert.Contains(brokenCiphertext, File.ReadAllText(path), StringComparison.Ordinal);

        var reloaded = store.Load();
        Assert.Equal("en-US", reloaded.Language);
        Assert.False(reloaded.EnableComputerRestart);
        Assert.True(reloaded.Notifications.WebhookSecretUnreadable);

        // 用户显式重新配置有效地址后清除不可解密状态。
        reloaded.Notifications.WebhookUrl = "https://example.invalid/new-hook";
        store.Save(reloaded);
        var fixedSettings = store.Load();
        Assert.False(fixedSettings.Notifications.WebhookSecretUnreadable);
        Assert.True(fixedSettings.Notifications.IsConfigured());
        Assert.Equal("https://example.invalid/new-hook", fixedSettings.Notifications.WebhookUrl);
    }

    [Fact]
    public void 主配置局部更新保留其他字段且损坏时不回退覆盖()
    {
        var path = Path.Combine(_directory, "settings.json");
        var store = new SettingsStore(path);
        var credId = Guid.NewGuid().ToString("N");

        store.Save(new AppSettings
        {
            EnableComputerRestart = true,
            Profiles =
            [
                new WifiProfile
                {
                    Ssid = "CampusNet",
                    PortalAuth = new PortalAuthConfig
                    {
                        Enabled = true,
                        Ready = true,
                        CredentialId = credId,
                        AllowedOrigin = "https://portal.campus.invalid",
                        UsernameSelector = "#u",
                        PasswordSelector = "#p",
                        SubmitSelector = "#s"
                    }
                }
            ]
        });

        // 另一进程关闭了整机重启授权。
        var latest = store.Load();
        latest.EnableComputerRestart = false;
        store.Save(latest);

        // 后台局部更新门户暂停状态必须保留主配置最新授权。
        var updated = store.TryUpdatePrimary(current =>
        {
            var target = current.Profiles.Single(p => p.Ssid == "CampusNet");
            if (target.PortalAuth?.CredentialId != credId) return false;
            target.PortalAuth.Paused = true;
            target.PortalAuth.PauseReason = "密码错误";
            return true;
        }, out var result);

        Assert.True(updated);
        Assert.NotNull(result);
        Assert.False(result!.EnableComputerRestart);
        Assert.True(result.Profiles.Single().PortalAuth!.Paused);

        var disk = store.Load();
        Assert.False(disk.EnableComputerRestart);
        Assert.True(disk.Profiles.Single().PortalAuth!.Paused);
        Assert.Equal("密码错误", disk.Profiles.Single().PortalAuth!.PauseReason);

        // 主文件损坏时 TryUpdatePrimary 必须拒绝写入，不从 .bak 恢复旧授权覆盖主文件。
        File.WriteAllText(path, "{corrupt");
        Assert.False(store.TryUpdatePrimary(_ => true, out _));
        Assert.Equal("{corrupt", File.ReadAllText(path));
    }

    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }
}
