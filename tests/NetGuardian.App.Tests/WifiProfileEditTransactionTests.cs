using System.IO;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Models;
using NetGuardian.Core.Wifi;
using Xunit;

namespace NetGuardian.App.Tests;

public sealed class WifiProfileEditTransactionTests
{
    private readonly WifiProfile _profile = new() { Ssid = "校园网", WindowsProfileName = "保存名称", CredentialSaved = true };
    private readonly Editor _editor = new();

    [Fact]
    public async Task 切换前恢复旧字段且同步后保留凭据()
    {
        _profile.AutoConnect = false;
        _profile.ParticipatesInRecovery = true;
        Assert.True(_profile.TakeRequestedMode());
        Assert.True(_profile.Enabled);
        Assert.False(_profile.AutoConnect);
        foreach (var automatic in new[] { true, false })
        {
            await WifiProfileEditTransaction.SetModeAsync(_editor, _profile, automatic,
                () => Assert.Equal(automatic, _profile.ParticipatesInRecovery), default);
            Assert.Equal(automatic, _editor.Mode);
            Assert.Equal(automatic, _profile.WindowsAutoConnect);
            Assert.False(_profile.HasModeConflict);
            Assert.True(_profile.CredentialSaved);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 系统或本地保存失败恢复原模式(bool systemFailure)
    {
        _editor.Reject = systemFailure;
        await Assert.ThrowsAsync<IOException>(() => WifiProfileEditTransaction.SetModeAsync(_editor, _profile, false,
            () => throw new IOException(), default));
        Assert.True(_profile.ParticipatesInRecovery);
        Assert.True(_editor.Mode);
        Assert.Equal(systemFailure ? 1 : 2, _editor.Calls);
    }

    [Fact]
    public async Task 忘记时校验配置名且仅移除目标()
    {
        var other = new WifiProfile { Ssid = "其他" };
        List<WifiProfile> profiles = [other, _profile];
        await WifiProfileEditTransaction.ForgetAsync(_editor, profiles, _profile, () => Assert.Single(profiles), default);
        Assert.Same(other, Assert.Single(profiles));
        Assert.Equal(1, _editor.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 忘记失败保留原位置且本地保存失败不删除系统配置(bool systemFailure)
    {
        List<WifiProfile> profiles = [new(), _profile];
        _editor.Reject = systemFailure;
        var writes = 0;
        await Assert.ThrowsAsync<IOException>(() => WifiProfileEditTransaction.ForgetAsync(_editor, profiles, _profile,
            () => { writes++; if (!systemFailure && profiles.Count == 1) throw new IOException(); }, default));
        Assert.Equal(systemFailure ? 2 : 1, writes);
        Assert.Same(_profile, profiles[1]);
        Assert.Equal(systemFailure ? 1 : 0, _editor.Calls);
    }

    [Fact]
    public async Task 取消后不写入也不忘记()
    {
        var token = new CancellationToken(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WifiProfileEditTransaction.ForgetAsync(
            _editor, [_profile], _profile, () => Assert.Fail(), token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WifiProfileEditTransaction.SetModeAsync(
            _editor, _profile, false, () => Assert.Fail(), token));
        Assert.Equal(0, _editor.Calls);
    }

    private sealed class Editor : ISavedWifiEditor
    {
        public bool Mode = true;
        public bool Reject;
        public int Calls;
        private void Check(string name, string ssid)
        {
            Assert.Equal("保存名称", name);
            Assert.Equal("校园网", ssid);
            Calls++;
            if (Reject) throw new IOException();
        }
        public Task<bool> SetAutoConnectAsync(string name, string ssid, bool automatic, CancellationToken token)
        {
            Check(name, ssid);
            var previous = Mode;
            Mode = automatic;
            return Task.FromResult(previous);
        }
        public Task ForgetAsync(string name, string ssid, CancellationToken token)
        {
            Check(name, ssid);
            return Task.CompletedTask;
        }
    }
}
