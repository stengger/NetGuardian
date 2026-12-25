using NetGuardian.App.Presentation;
using NetGuardian.Core.Models;
using NetGuardian.Core.Wifi;
using Xunit;

namespace NetGuardian.App.Tests;

public sealed class WifiActionAvailabilityTests
{
    [Fact]
    public void 周围网络已保存时可直接连接且不能重复添加()
    {
        var saved = new WifiProfile { Ssid = "网络", CredentialSaved = true };
        var state = WifiActionAvailability.Create([saved], null, "网络", false, nearbyIsSecure: true, nearbyAuthentication: "WPA2-Enterprise");
        Assert.Same(saved, state.ConnectTarget);
        Assert.True(state.CanConnect);
        Assert.Equal(WifiConnectMode.SavedProfile, state.ConnectMode);
        Assert.False(state.CanAdd);
        Assert.True(state.CanEdit);
    }

    [Fact]
    public void 无密码开放热点未加入列表也可直接一键连接()
    {
        var saved = new WifiProfile { Ssid = "Office", CredentialSaved = true };
        var state = WifiActionAvailability.Create([saved], null, "Campus-Free", false, nearbyIsSecure: false, nearbyAuthentication: "Open");
        Assert.Null(state.ConnectTarget);
        Assert.True(state.CanConnect);
        Assert.Equal(WifiConnectMode.DirectOpen, state.ConnectMode);
        Assert.True(state.CanAdd);
        Assert.True(state.CanEdit);

        var savedOpen = new WifiProfile { Ssid = "Guest", Security = "Open", CredentialSaved = false };
        state = WifiActionAvailability.Create([savedOpen], savedOpen, null, false);
        Assert.Same(savedOpen, state.ConnectTarget);
        Assert.True(state.CanConnect);
        Assert.Equal(WifiConnectMode.DirectOpen, state.ConnectMode);
    }

    [Fact]
    public void 加密且缺少凭据时按认证类型决定弹窗直连或明确拦截不支持类型()
    {
        var saved = new WifiProfile { Ssid = "Office", Security = "WPA3-SAE", CredentialSaved = false };
        var state = WifiActionAvailability.Create([saved], saved, null, false);
        Assert.True(state.CanConnect);
        Assert.Equal(WifiConnectMode.PromptCredential, state.ConnectMode);
        Assert.True(state.CanEdit);

        state = WifiActionAvailability.Create([saved], null, "office", false, nearbyIsSecure: true, nearbyAuthentication: "WPA2-PSK");
        Assert.True(state.CanAdd);
        Assert.Null(state.ConnectTarget);
        Assert.True(state.CanConnect);
        Assert.Equal(WifiConnectMode.PromptCredential, state.ConnectMode);

        // 企业网、802.1X、OWE / Enhanced Open 禁止静默降级直连。
        foreach (var unsupported in new[] { "WPA2-Enterprise", "WPA2", "802.1X", "OWE", "Enhanced Open" })
        {
            var blocked = WifiActionAvailability.Create([], null, "Corp", false, nearbyIsSecure: true, nearbyAuthentication: unsupported);
            Assert.False(blocked.CanConnect);
            Assert.Equal(WifiConnectMode.UnsupportedSecurity, blocked.ConnectMode);
        }
        Assert.NotEqual(WifiAuthKind.Open, WifiAuthenticationPolicy.Classify("Enhanced Open"));
        Assert.NotEqual(WifiAuthKind.Open, WifiAuthenticationPolicy.Classify("OWE"));
    }

    [Fact]
    public async Task 实时扫描会话准确区分Fresh完成与缓存回退失败()
    {
        var session = new WifiScanSession();
        var fallbackNet = new WifiNetwork("OnlyCurrent", 85, "WPA2-PSK", "AES/CCMP", true, true);
        await session.RunLiveAsync(
            _ => Task.FromResult(new WifiLiveScanResult(WifiLiveScanSource.CachedFallback, [fallbackNet], "驱动未返回扫描完成通知")),
            () => { });

        Assert.Equal(WifiScanPhase.Failed, session.Phase);
        Assert.Equal(WifiLiveScanSource.CachedFallback, session.LastSource);
        Assert.Contains("扫描完成通知", session.Error);
        Assert.Single(session.Networks!);

        var freshNet = new WifiNetwork("Neighbor-5G", 72, "WPA3-SAE", "AES/CCMP", true, true);
        await session.RunLiveAsync(
            _ => Task.FromResult(new WifiLiveScanResult(WifiLiveScanSource.Fresh, [fallbackNet, freshNet])),
            () => { });

        Assert.Equal(WifiScanPhase.Complete, session.Phase);
        Assert.Equal(WifiLiveScanSource.Fresh, session.LastSource);
        Assert.Null(session.Error);
        Assert.Equal(2, session.Networks!.Count);
    }

    [Fact]
    public void 自动导入配置事务保留无法解密的告警密文()
    {
        var settings = new NetGuardian.Core.Settings.AppSettings();
        settings.Notifications.WebhookUrl = "";
        settings.Notifications.WebhookSecretUnreadable = true;
        settings.Notifications.PreservedProtectedWebhookUrl = "dpapi:import-preserved-secret";
        NetGuardian.Core.Settings.AppSettings? persisted = null;

        var inventory = new SavedWifiProfileInventory(true, [new SavedWifiProfile("Imported-5G", "Imported-5G", "WPA2-Personal", true)]);
        var (snapshot, result) = WifiProfileImportTransaction.PrepareAndSave(
            settings, [], inventory, "Imported-5G", s => persisted = s);

        Assert.True(result.Changed);
        Assert.NotNull(persisted);
        Assert.True(persisted!.Notifications.WebhookSecretUnreadable);
        Assert.Equal("dpapi:import-preserved-secret", persisted.Notifications.PreservedProtectedWebhookUrl);
        Assert.True(snapshot.Notifications.WebhookSecretUnreadable);
    }

    [Fact]
    public void 未选中或操作期间不可连接或编辑()
    {
        var saved = new WifiProfile { Ssid = "网络", CredentialSaved = true };
        var none = WifiActionAvailability.Create([saved], null, null, false);
        Assert.False(none.CanConnect);
        Assert.Equal(WifiConnectMode.None, none.ConnectMode);

        foreach (var selected in new WifiProfile?[] { saved, null })
        {
            var state = WifiActionAvailability.Create([saved], selected, "网络", true, nearbyIsSecure: false, nearbyAuthentication: "Open");
            Assert.False(state.CanConnect);
            Assert.Equal(WifiConnectMode.None, state.ConnectMode);
            Assert.False(state.CanAdd);
            Assert.False(state.CanEdit);
        }
    }
}
