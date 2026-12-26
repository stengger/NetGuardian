using NetGuardian.Core.Connectivity;
using NetGuardian.Core.Models;
using NetGuardian.Core.Runtime;
using NetGuardian.Core.Settings;
using NetGuardian.Core.Wifi;
using Xunit;

namespace NetGuardian.Tests;

public sealed class GuardianDiagnosticsTests
{
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public void 联网健康但缺少备用候选时不能通过无人值守诊断(int available, bool expected)
    {
        var profiles = Enumerable.Range(0, 2).Select(index => new DiagnosticProfile($"网络{index}", true, true, index < available)).ToArray();
        var result = new GuardianDiagnosticReport(true, null, profiles,
            new WifiAdapterDiagnostics("测试", true, true, true, true, "connected", ""),
            new ConnectivityReport { State = NetworkState.Healthy });
        Assert.Equal(expected, result.ReadyForUnattendedRecovery);
    }

    [Fact]
    public void 两条同名配置不证明存在两个恢复网络()
    {
        var duplicate = new DiagnosticProfile("同一网络", true, true, true);
        var result = new GuardianDiagnosticReport(true, null, [duplicate, duplicate],
            new WifiAdapterDiagnostics("测试", true, true, true, true, "connected", ""),
            new ConnectivityReport { State = NetworkState.Healthy });
        Assert.False(result.ReadyForUnattendedRecovery);
    }

    [Fact]
    public async Task 部署诊断只读取配置与联网状态且不执行恢复()
    {
        var settings = new AppSettings { Profiles = [new WifiProfile { Ssid = "独立备用", CredentialSaved = false }] };
        var result = await GuardianDiagnostics.RunAsync(settings, new ReadOnlyWifi(), new FakeConnectivityTester { NextState = NetworkState.WifiDisabled });
        Assert.True(result.InventorySuccess);
        Assert.True(result.Profiles.Single().Available);
        Assert.Equal(NetworkState.WifiDisabled, result.Connectivity.State);
    }

    [Fact]
    public async Task 最近盘点失败仅运行候选回退且不额外扫描()
    {
        var tracker = new GuardianInventoryTracker();
        var wifi = new ReadOnlyWifi();
        var settings = new AppSettings { Profiles = [new() { Ssid = "独立备用" }, new() { Ssid = "旧记录", CredentialSaved = true }] };
        await tracker.RefreshAsync(settings, wifi, _ => throw new InvalidOperationException(), default);
        Assert.True(tracker.Latest!.Success);
        Assert.Equal(1, tracker.Latest.Candidates);
        wifi.Inventory = new(false, ["旧记录"], "不可读取");
        await tracker.RefreshAsync(settings, wifi, _ => throw new InvalidOperationException(), default);
        Assert.False(tracker.Latest!.Success);
        Assert.Null(tracker.Latest.ConfigurationStamp);
        Assert.Equal(0, tracker.Latest.Candidates);
        tracker.Apply(settings);
        Assert.True(settings.Profiles[0].IsRecoveryCandidate);
        Assert.False(settings.Profiles[1].IsRecoveryCandidate);
        Assert.Equal(2, wifi.InventoryCalls);
        var report = await GuardianDiagnostics.RunAsync(settings, wifi, new FakeConnectivityTester());
        Assert.Equal(0, report.CandidateCount);
        Assert.False(report.InventorySuccess);
        Assert.DoesNotContain(report.Profiles, p => p.Available);
        wifi.Inventory = new(true, []);
        await tracker.RefreshAsync(settings, wifi, _ => throw new InvalidOperationException(), default);
        tracker.Apply(settings);
        Assert.DoesNotContain(settings.Profiles, p => p.CredentialSaved);
        Assert.Equal(4, wifi.InventoryCalls);
    }

    private sealed class ReadOnlyWifi : IWifiClient
    {
        public WifiProfileInventory Inventory { get; set; } = new(true, ["独立备用"]);
        public int InventoryCalls { get; private set; }
        public Task<WifiProfileInventory> GetProfileInventoryAsync(CancellationToken cancellationToken = default)
        {
            InventoryCalls++;
            return Task.FromResult(Inventory);
        }
        public Task<string?> GetCurrentSsidAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<WifiAdapterDiagnostics> GetAdapterDiagnosticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new WifiAdapterDiagnostics("测试", true, false, true, true, "disconnected", ""));
        public Task<IReadOnlyList<string>> GetProfileNamesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>(["独立备用"]);
        public Task<IReadOnlyList<WifiNetwork>> ScanAsync(CancellationToken cancellationToken = default) => throw new InvalidOperationException("诊断不应扫描或修改网络");
        public Task<bool> TryEnableWifiAdapterAsync(string? adapterName, CancellationToken cancellationToken = default) => throw new InvalidOperationException("不应启用网卡");
        public Task<string?> GetSavedPasswordAsync(string ssid, CancellationToken cancellationToken = default) => throw new InvalidOperationException("不应读取密码");
        public Task<WifiSavedProfileHandle?> SaveTemporaryProfileAsync(string profileName, string ssid, string? password, string authentication, Guid? preferredInterfaceGuid = null, CancellationToken cancellationToken = default) => throw new InvalidOperationException("不应保存凭据");
        public Task<WifiSavedProfileHandle?> SaveFinalProfileAsync(string profileName, string ssid, string? password, string authentication, bool automatic, bool allowOverwrite, Guid? preferredInterfaceGuid = null, CancellationToken cancellationToken = default) => throw new InvalidOperationException("不应保存凭据");
        public Task<bool> ConnectAsync(string ssid, CancellationToken cancellationToken = default) => throw new InvalidOperationException("不应连接网络");
        public Task<bool> ConnectProfileAsync(string profileName, string ssid, CancellationToken cancellationToken = default) => throw new InvalidOperationException("不应连接网络");
        public Task<WifiProfileDeleteResult> DeleteExactProfileAsync(WifiSavedProfileHandle handle, CancellationToken cancellationToken = default) => throw new InvalidOperationException("不应删除配置");
        public Task<bool> DisconnectAsync(CancellationToken cancellationToken = default) => throw new InvalidOperationException("不应断开网络");
    }
}
