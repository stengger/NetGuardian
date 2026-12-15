using NetGuardian.Core.Models;
using NetGuardian.Core.Monitoring;
using NetGuardian.Core.Wifi;
using NetGuardian.Core.SystemCommands;
using Xunit;

namespace NetGuardian.Tests;

public sealed class DisabledDeviceRecoveryTests
{
    [Fact]
    public async Task 无WLAN接口但PnP设备仍在时应保留存在状态供自动启用()
    {
        var fallback = new FakeWifiClient { Diagnostics = new(null, false, false, null, null, "", "") };
        var inspector = new WifiDeviceInspector(new DisabledDeviceCommands());
        var client = new WifiClient(fallback: fallback, deviceInspector: inspector);
        var diagnostics = await client.GetAdapterDiagnosticsAsync();
        Assert.True(diagnostics.AdapterPresent);
        Assert.Equal(22, diagnostics.ProblemCode);
        Assert.False(diagnostics.AdapterEnabled);
        Assert.False(diagnostics.AdapterUp);
        Assert.Equal(@"PCI\VEN_14C3&DEV_7925\TEST", diagnostics.AdapterName);
        Assert.True(RecoveryPlanner.ShouldTryEnableWifi(new MonitorPolicy(), diagnostics));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public async Task 接口存在且未明确禁用时不启动故障查询(bool? enabled)
    {
        var original = new WifiAdapterDiagnostics("WLAN", true, false, true, true, "disconnected", "", AdapterEnabled: enabled);
        var commands = new FakeCommandRunner();
        var client = new WifiClient(fallback: new FakeWifiClient { Diagnostics = original },
            deviceInspector: new WifiDeviceInspector(commands));
        Assert.Same(original, await client.GetAdapterDiagnosticsAsync());
        Assert.Empty(commands.Invocations);
    }

    [Fact]
    public async Task 管理禁用时仅接受目标接口的故障且缺少目标时不任选故障设备()
    {
        var inspector = new WifiDeviceInspector(new DisabledDeviceCommands("""
            [{"InstanceId":"PCI\\A","Name":"Wi-Fi A","ProblemCode":22,"AdapterName":"A"},
             {"InstanceId":"PCI\\B","Name":"Wi-Fi B","ProblemCode":10,"AdapterName":"B"}]
            """));
        var original = new WifiAdapterDiagnostics("B", true, false, null, null, "disabled", "", AdapterEnabled: false);
        var fallback = new FakeWifiClient { Diagnostics = original };
        var client = new WifiClient(fallback: fallback, deviceInspector: inspector);
        var fault = await client.GetAdapterDiagnosticsAsync();
        Assert.Equal(10, fault.ProblemCode);
        Assert.Equal(@"PCI\B", fault.DeviceInstanceId);
        Assert.False(RecoveryPlanner.ShouldTryEnableWifi(new(), fault));
        fallback.Diagnostics = original with { AdapterName = "C" };
        Assert.Same(fallback.Diagnostics, await client.GetAdapterDiagnosticsAsync());
        Assert.Null(await inspector.FindFaultAsync());
    }

    [Theory]
    [InlineData("A", true)]
    [InlineData("B", false)]
    [InlineData("未知", false)]
    public async Task 设备启用后按实例核对新出现的接口(string name, bool success)
    {
        var inspector = new WifiDeviceInspector(new DisabledDeviceCommands("""
            [{"InstanceId":"PCI\\A","AdapterName":"A"},{"InstanceId":"PCI\\B","AdapterName":"B"}]
            """));
        var reads = 0;
        var fallback = new FakeWifiClient { ReadDiagnostics = () => ++reads == 1
            ? new(@"PCI\A", true, false, null, null, "已禁用", "", @"PCI\A", 22, false)
            : new(name, true, false, true, true, "disconnected", "", AdapterEnabled: true) };
        using var engine = new MonitoringEngine(new WifiClient(fallback: fallback, deviceInspector: inspector),
            new FakeConnectivityTester(), new FakeCommandRunner(), () => new MonitorPolicy(), () => [])
            { AdapterEnableSettleDelay = TimeSpan.Zero };
        var events = new List<EngineEventKind>();
        engine.EngineEvent += (_, e) => events.Add(e.Kind);
        engine.Start(TimeSpan.FromHours(1));
        await engine.CheckNowAsync();
        Assert.Equal(@"PCI\A", Assert.Single(fallback.AdapterEnableAttempts));
        Assert.Equal(success, events.Contains(EngineEventKind.WifiAdapterEnabled));
        Assert.Equal(!success, events.Contains(EngineEventKind.WifiAdapterEnableFailed));
    }

    private sealed class DisabledDeviceCommands(string? output = null) : ISystemCommandRunner
    {
        public Task<SystemCommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SystemCommandResult(0, output ?? """{"InstanceId":"PCI\\VEN_14C3&DEV_7925\\TEST","Name":"MediaTek Wi-Fi 7 MT7925","ProblemCode":22}"""));
    }

    [Fact]
    public async Task 禁用的PnP无线设备按实例启用而不是当成接口名称()
    {
        var commands = new FakeCommandRunner();
        var client = new NetshWifiClient(commands);
        const string instance = @"PCI\VEN_14C3&DEV_7925\TEST";
        Assert.True(await client.TryEnableWifiAdapterAsync(instance));
        var command = Assert.Single(commands.Invocations);
        Assert.Equal("pnputil.exe", command.FileName);
        Assert.Equal("/enable-device " + instance, command.Args);
    }

    [Theory]
    [InlineData(10, false)]
    [InlineData(22, true)]
    public void 只有被禁用的设备错误允许直接启用(int problemCode, bool expected)
    {
        var diagnostics = new WifiAdapterDiagnostics("设备", true, false, null, null, "", "", ProblemCode: problemCode);
        Assert.Equal(expected, RecoveryPlanner.ShouldTryEnableWifi(new MonitorPolicy(), diagnostics));
    }
}
