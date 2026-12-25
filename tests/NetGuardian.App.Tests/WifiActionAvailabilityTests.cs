using NetGuardian.App.Presentation;
using NetGuardian.Core.Models;
using Xunit;

namespace NetGuardian.App.Tests;

public sealed class WifiActionAvailabilityTests
{
    [Fact]
    public void 周围网络已保存时可直接连接且不能重复添加()
    {
        var saved = new WifiProfile { Ssid = "网络", CredentialSaved = true };
        var state = WifiActionAvailability.Create([saved], null, "网络", false, nearbyIsSecure: true);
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
        var state = WifiActionAvailability.Create([saved], null, "Campus-Free", false, nearbyIsSecure: false);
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
    public void 加密且缺少凭据时允许点击连接弹密码框并区分大小写不同的附近网络()
    {
        var saved = new WifiProfile { Ssid = "Office", Security = "WPA2-PSK", CredentialSaved = false };
        var state = WifiActionAvailability.Create([saved], saved, null, false);
        Assert.True(state.CanConnect);
        Assert.Equal(WifiConnectMode.PromptCredential, state.ConnectMode);
        Assert.True(state.CanEdit);

        state = WifiActionAvailability.Create([saved], null, "office", false, nearbyIsSecure: true);
        Assert.True(state.CanAdd);
        Assert.Null(state.ConnectTarget);
        Assert.True(state.CanConnect);
        Assert.Equal(WifiConnectMode.PromptCredential, state.ConnectMode);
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
            var state = WifiActionAvailability.Create([saved], selected, "网络", true, nearbyIsSecure: false);
            Assert.False(state.CanConnect);
            Assert.Equal(WifiConnectMode.None, state.ConnectMode);
            Assert.False(state.CanAdd);
            Assert.False(state.CanEdit);
        }
    }
}
