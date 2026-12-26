using NetGuardian.Core.Models;
using NetGuardian.Core.Monitoring;
using NetGuardian.Core.SystemCommands;
using NetGuardian.Core.Wifi;
using Xunit;

namespace NetGuardian.Tests;

public sealed class WifiRadioRecoveryTests
{
    [Fact]
    public async Task 管理已启用时只恢复关闭的无线电()
    {
        var radio = new FakeRadioController();
        var commands = new InterfaceCommands(1);
        var client = new NetshWifiClient(commands, radio);
        Assert.True(await client.TryEnableWifiAdapterAsync("WLAN"));
        Assert.Equal("WLAN", Assert.Single(radio.Attempts));
        Assert.Equal(new[] { "wlan", "show", "interfaces" }, Assert.Single(commands.Attempts).Arguments);
        Assert.Null(client.LastAdapterEnableFailure);
    }

    [Theory]
    [InlineData("On")]
    [InlineData("Off")]
    public async Task 管理启用失败不能被无线电成功掩盖(string software)
    {
        var commands = new InterfaceCommands(1) { Output = $"Name : WLAN\nState : disabled\nRadio status : Hardware On\n Software {software}" };
        var radio = new FakeRadioController();
        var client = new NetshWifiClient(commands, radio);
        Assert.False(await client.TryEnableWifiAdapterAsync("WLAN"));
        Assert.Contains("退出码 1", client.LastAdapterEnableFailure);
        Assert.Equal(2, commands.Attempts.Count);
        Assert.Equal(new[] { "interface", "set", "interface", "name=WLAN", "admin=enabled" }, commands.Attempts[1].Arguments);
        Assert.Empty(radio.Attempts);
    }

    [Theory]
    [InlineData("Off", 1)]
    [InlineData("On", 0)]
    public async Task 管理启用成功后只恢复关闭的无线电且不修改自动配置(string software, int expected)
    {
        var commands = new InterfaceCommands(0)
        {
            Output = $"Name : 其他\nState : connected\nName : WLAN\nState : 已禁用\nRadio status : Hardware On\n Software {software}"
        };
        var radio = new FakeRadioController();
        var client = new NetshWifiClient(commands, radio);
        Assert.True(await client.TryEnableWifiAdapterAsync("WLAN"));
        Assert.Equal(expected, radio.Attempts.Count);
        Assert.All(radio.Attempts, name => Assert.Equal("WLAN", name));
        Assert.Equal(2, commands.Attempts.Count);
        Assert.Equal(new[] { "interface", "set", "interface", "name=WLAN", "admin=enabled" }, commands.Attempts[1].Arguments);
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("disconnected")]
    public async Task 无线电失败不能被接口命令成功掩盖且保留错误码(string state)
    {
        var radio = new FakeRadioController { Succeeds = false, LastRadioFailure = "WlanSetInterface 错误码 5" };
        var commands = new InterfaceCommands(0) { Output = $"Name : WLAN\nState : {state}\nRadio status : Hardware On\n Software Off" };
        var client = new NetshWifiClient(commands, radio);
        Assert.False(await client.TryEnableWifiAdapterAsync("WLAN"));
        Assert.Contains("错误码 5", client.LastAdapterEnableFailure);
        Assert.Equal("WLAN", Assert.Single(radio.Attempts));
    }

    [Theory]
    [InlineData(5, "Name : WLAN\nState : disabled", "退出码 5")]
    [InlineData(0, "Name : WLAN\nState : ???", "未知")]
    [InlineData(0, "Name : 其他\nState : disabled", "目标")]
    [InlineData(0, "Name : WLAN\nState : disconnected\nRadio status : Hardware Off", "硬件")]
    public async Task 查询失败或目标不明确或硬件关闭时不得写入(int exit, string output, string cause)
    {
        var commands = new InterfaceCommands(0) { QueryExit = exit, Output = output };
        var radio = new FakeRadioController();
        var client = new NetshWifiClient(commands, radio);
        Assert.False(await client.TryEnableWifiAdapterAsync("WLAN"));
        Assert.Contains(cause, client.LastAdapterEnableFailure);
        Assert.Single(commands.Attempts);
        Assert.Empty(radio.Attempts);
    }

    [Theory]
    [InlineData(@"PCI\VEN_14C3&DEV_7925\TEST")]
    [InlineData(@"USB\VID_1234&PID_5678\TEST")]
    public async Task 禁用设备仅按精确实例启用且不修改其他无线电(string instance)
    {
        var commands = new InterfaceCommands(0);
        var radio = new FakeRadioController();
        var client = new NetshWifiClient(commands, radio);
        Assert.True(await client.TryEnableWifiAdapterAsync(instance));
        var command = Assert.Single(commands.Attempts);
        Assert.Equal("pnputil.exe", command.FileName);
        Assert.Equal(new[] { "/enable-device", instance }, command.Arguments);
        Assert.Empty(radio.Attempts);
    }

    [Fact]
    public async Task 取消后不执行启用命令或无线电写入()
    {
        var commands = new InterfaceCommands(0);
        var radio = new FakeRadioController();
        var client = new NetshWifiClient(commands, radio);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.TryEnableWifiAdapterAsync("WLAN", cancellation.Token));
        Assert.Empty(commands.Attempts);
        Assert.Empty(radio.Attempts);
    }

    [Fact]
    public async Task 接口命令期间取消后不再启用无线电()
    {
        using var cancellation = new CancellationTokenSource();
        var commands = new InterfaceCommands(1) { OnRun = cancellation.Cancel };
        var radio = new FakeRadioController();
        var client = new NetshWifiClient(commands, radio);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.TryEnableWifiAdapterAsync("WLAN", cancellation.Token));
        Assert.Single(commands.Attempts);
        Assert.Empty(radio.Attempts);
    }

    [Fact]
    public async Task 未启动监控时手动检测不得启用无线电()
    {
        var events = new List<EngineEventKind>();
        var wifi = new FakeWifiClient
        {
            Diagnostics = new("WLAN", true, false, true, false, "disconnected", "", AdapterEnabled: true)
        };
        using var engine = new MonitoringEngine(wifi, new FakeConnectivityTester(), new FakeCommandRunner(),
            () => new MonitorPolicy(), () => [])
        { AdapterEnableSettleDelay = TimeSpan.Zero };
        engine.EngineEvent += (_, args) => events.Add(args.Kind);
        await engine.CheckNowAsync();
        Assert.DoesNotContain(EngineEventKind.TryingEnableWifiAdapter, events);
        Assert.Empty(wifi.AdapterEnableAttempts);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task 只有监控运行且策略允许时才写入无线电(bool monitoring, bool policyEnabled, bool expected)
    {
        var wifi = new FakeWifiClient { Diagnostics = new("WLAN", true, false, true, false, "disconnected", "", AdapterEnabled: true) };
        using var engine = new MonitoringEngine(wifi, new FakeConnectivityTester(), new FakeCommandRunner(),
            () => new MonitorPolicy { EnableWifiAdapterAutoEnable = policyEnabled }, () => [])
        { AdapterEnableSettleDelay = TimeSpan.Zero };
        if (monitoring) engine.Start(TimeSpan.FromHours(1));
        await engine.CheckNowAsync();
        Assert.Equal(expected ? 1 : 0, wifi.AdapterEnableAttempts.Count);
        if (expected) Assert.Equal("WLAN", wifi.AdapterEnableAttempts[0]);
    }

    [Fact]
    public async Task 启用失败原因穿透无线客户端并写入监控错误事件()
    {
        var wifi = new FakeWifiClient
        {
            Diagnostics = new("WLAN", true, false, true, false, "disconnected", "", AdapterEnabled: true),
            AdapterEnableSucceeds = false,
            LastAdapterEnableFailure = "WlanSetInterface 错误码 5"
        };
        var events = new List<EngineEventArgs>();
        using var engine = new MonitoringEngine(new WifiClient(fallback: wifi,
            deviceInspector: new WifiDeviceInspector(new FakeCommandRunner())),
            new FakeConnectivityTester(), new FakeCommandRunner(), () => new MonitorPolicy(), () => [])
        { AdapterEnableSettleDelay = TimeSpan.Zero };
        engine.EngineEvent += (_, args) => events.Add(args);
        engine.Start(TimeSpan.FromHours(1));
        await engine.CheckNowAsync();
        Assert.Contains(events, args => args.Kind == EngineEventKind.WifiAdapterEnableFailed);
        Assert.DoesNotContain(events, args => args.Kind == EngineEventKind.WifiAdapterEnabled);
        Assert.Contains(events, args => args.Kind == EngineEventKind.CheckError
            && args.Args.Contains(wifi.LastAdapterEnableFailure));
    }

    [Fact]
    public async Task 命令成功但复核无线电仍关闭时只能记失败()
    {
        var wifi = new FakeWifiClient { Diagnostics = new("WLAN", true, false, true, false, "disconnected", "", AdapterEnabled: true) };
        var events = new List<EngineEventArgs>();
        using var engine = new MonitoringEngine(wifi, new FakeConnectivityTester(), new FakeCommandRunner(),
            () => new MonitorPolicy(), () => []) { AdapterEnableSettleDelay = TimeSpan.Zero };
        engine.EngineEvent += (_, args) => events.Add(args);
        engine.Start(TimeSpan.FromHours(1));
        await engine.CheckNowAsync();
        Assert.Single(wifi.AdapterEnableAttempts);
        Assert.DoesNotContain(events, e => e.Kind == EngineEventKind.WifiAdapterEnabled);
        var failure = Assert.Single(events, e => e.Kind == EngineEventKind.WifiAdapterEnableFailed);
        Assert.Contains(failure.Args, arg => arg?.ToString()?.Contains("软件无线电") == true);
    }

    [Fact]
    public async Task 活动接口变化时不得套用原接口的故障和无线电()
    {
        var wifi = new FakeWifiClient
        {
            Diagnostics = RadioOff with { ProblemCode = 10 },
            CurrentSsid = "主网", ConnectedAdapterName = "新接口"
        };
        var tester = new FakeConnectivityTester();
        using var engine = new MonitoringEngine(wifi, tester, new FakeCommandRunner(), () => new MonitorPolicy(), () => []);
        await engine.CheckNowAsync();
        var result = Assert.IsType<WifiAdapterDiagnostics>(tester.LastDiagnostics);
        Assert.Equal("新接口", result.AdapterName);
        Assert.True(result.AdapterUp);
        Assert.True(result.AdapterEnabled);
        Assert.Null(result.ProblemCode);
        Assert.Null(result.SoftwareRadioOn);
    }

    [Fact]
    public async Task 复核读取异常保留失败事件和异常原因()
    {
        var reads = 0;
        var wifi = new FakeWifiClient { ReadDiagnostics = () => ++reads == 1 ? RadioOff : throw new IOException("读取失败") };
        var events = new List<EngineEventArgs>();
        using var engine = new MonitoringEngine(wifi, new FakeConnectivityTester(), new FakeCommandRunner(),
            () => new MonitorPolicy(), () => []) { AdapterEnableSettleDelay = TimeSpan.Zero };
        engine.EngineEvent += (_, e) => events.Add(e);
        engine.Start(TimeSpan.FromHours(1));
        await engine.CheckNowAsync();
        var failed = Assert.Single(events, e => e.Kind == EngineEventKind.WifiAdapterEnableFailed);
        Assert.Contains("读取失败", failed.Args[1]?.ToString());
        Assert.DoesNotContain(events, e => e.Kind == EngineEventKind.WifiAdapterEnabled);
    }

    private static readonly WifiAdapterDiagnostics RadioOff =
        new("WLAN", true, false, true, false, "disconnected", "", AdapterEnabled: true);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 暂停或维护期间不尝试启用且不消耗冷却(bool paused)
    {
        var clock = new RecordingTimeProvider();
        var policy = new MonitorPolicy
        {
            PauseRecoveryUntilUtc = paused ? clock.Now.AddMinutes(1) : null,
            EnableMaintenanceWindow = !paused,
            MaintenanceStartTime = clock.GetLocalNow().ToString("HH:mm"),
            MaintenanceEndTime = clock.GetLocalNow().AddMinutes(1).ToString("HH:mm")
        };
        var wifi = new FakeWifiClient { Diagnostics = RadioOff };
        using var engine = new MonitoringEngine(wifi, new FakeConnectivityTester(), new FakeCommandRunner(),
            () => policy, () => [], clock) { AdapterEnableSettleDelay = TimeSpan.Zero };
        engine.Start();
        await engine.CheckNowAsync();
        Assert.Empty(wifi.AdapterEnableAttempts);
        policy.PauseRecoveryUntilUtc = null;
        policy.EnableMaintenanceWindow = false;
        await engine.CheckNowAsync();
        Assert.Single(wifi.AdapterEnableAttempts);
    }

    [Fact]
    public async Task 启用通知期间撤销策略不执行写入且不报告成功()
    {
        var policy = new MonitorPolicy();
        var wifi = new FakeWifiClient { Diagnostics = RadioOff };
        var events = new List<EngineEventKind>();
        using var engine = new MonitoringEngine(wifi, new FakeConnectivityTester(), new FakeCommandRunner(),
            () => policy, () => []) { AdapterEnableSettleDelay = TimeSpan.Zero };
        engine.EngineEvent += (_, e) =>
        {
            events.Add(e.Kind);
            if (e.Kind == EngineEventKind.TryingEnableWifiAdapter) policy.EnableWifiAdapterAutoEnable = false;
        };
        engine.Start(TimeSpan.FromHours(1));
        await engine.CheckNowAsync();
        Assert.Contains(EngineEventKind.TryingEnableWifiAdapter, events);
        Assert.Empty(wifi.AdapterEnableAttempts);
        Assert.DoesNotContain(EngineEventKind.WifiAdapterEnabled, events);
    }

    [Fact]
    public async Task 诊断期间替换的暂停策略在写入前生效()
    {
        var clock = new RecordingTimeProvider();
        var policy = new MonitorPolicy();
        var wifi = new FakeWifiClient { ReadDiagnostics = () =>
        {
            policy = new MonitorPolicy { PauseRecoveryUntilUtc = clock.Now.AddMinutes(1) };
            return RadioOff;
        } };
        using var engine = new MonitoringEngine(wifi, new FakeConnectivityTester(), new FakeCommandRunner(),
            () => policy, () => [], clock) { AdapterEnableSettleDelay = TimeSpan.Zero };
        engine.Start();
        await engine.CheckNowAsync();
        Assert.Empty(wifi.AdapterEnableAttempts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 命令失败和复核失败均执行独立的六十秒冷却(bool accepted)
    {
        var clock = new RecordingTimeProvider();
        var wifi = new FakeWifiClient { Diagnostics = RadioOff, AdapterEnableSucceeds = accepted };
        using var engine = new MonitoringEngine(wifi, new FakeConnectivityTester(), new FakeCommandRunner(),
            () => new MonitorPolicy { RecoveryCooldownSeconds = 300 }, () => [], clock)
            { AdapterEnableSettleDelay = TimeSpan.Zero };
        Assert.Equal(TimeSpan.FromSeconds(60), engine.AdapterEnableCooldown);
        engine.Start();
        await engine.CheckNowAsync();
        clock.Now = clock.Now.AddSeconds(59);
        await engine.CheckNowAsync();
        Assert.Single(wifi.AdapterEnableAttempts);
        clock.Now = clock.Now.AddSeconds(1);
        await engine.CheckNowAsync();
        Assert.Equal(2, wifi.AdapterEnableAttempts.Count);
    }

    [Theory]
    [InlineData(true, true, "WLAN", null, true)]
    [InlineData(true, null, "WLAN", null, false)]
    [InlineData(null, true, "WLAN", null, false)]
    [InlineData(false, true, "WLAN", null, false)]
    [InlineData(true, true, "其他", null, false)]
    [InlineData(true, true, "WLAN", 10, false)]
    [InlineData(true, true, null, null, false)]
    public async Task 复核相同接口且确认生效后才报告成功(bool? enabled, bool? software, string? name, int? code, bool success)
    {
        var reads = 0;
        var wifi = new FakeWifiClient { ReadDiagnostics = () => ++reads == 1 ? RadioOff : RadioOff with
        {
            AdapterPresent = name is not null, AdapterName = name, AdapterEnabled = enabled,
            SoftwareRadioOn = software, ProblemCode = code
        } };
        using var engine = new MonitoringEngine(wifi, new FakeConnectivityTester(), new FakeCommandRunner(),
            () => new MonitorPolicy(), () => []) { AdapterEnableSettleDelay = TimeSpan.Zero };
        var results = new List<(int Reads, EngineEventKind Kind)>();
        engine.EngineEvent += (_, e) =>
        {
            if (e.Kind is EngineEventKind.WifiAdapterEnabled or EngineEventKind.WifiAdapterEnableFailed)
                results.Add((reads, e.Kind));
        };
        engine.Start(TimeSpan.FromHours(1));
        await engine.CheckNowAsync();
        Assert.Equal((2, success ? EngineEventKind.WifiAdapterEnabled : EngineEventKind.WifiAdapterEnableFailed),
            Assert.Single(results));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task 查询接口或启用接口期间暂停不再写入下一个开关(int pauseOnCall)
    {
        var policy = new MonitorPolicy { EnableAutoSwitch = false, EnableCurrentWifiReconnect = false };
        var clock = new RecordingTimeProvider();
        var count = 0;
        var commands = new InterfaceCommands(0)
        {
            Output = "Name : WLAN\nState : disabled\nRadio status : Hardware On\n Software Off",
            OnRun = () =>
            {
                if (++count == pauseOnCall) policy.PauseRecoveryUntilUtc = clock.Now.AddMinutes(1);
            }
        };
        var radio = new FakeRadioController();
        var wifi = new NetshWifiClient(commands, radio);
        using var engine = new MonitoringEngine(wifi, new FakeConnectivityTester(), commands, () => policy,
            () => [], clock) { AdapterEnableSettleDelay = TimeSpan.Zero };
        var events = new List<EngineEventKind>();
        engine.EngineEvent += (_, e) => events.Add(e.Kind);
        engine.Start();
        await engine.CheckNowAsync();
        Assert.Contains(EngineEventKind.TryingEnableWifiAdapter, events);
        Assert.Empty(radio.Attempts);
        Assert.Equal(pauseOnCall == 2 ? 0 : 1, commands.Attempts.Count(c => c.Arguments.Contains("admin=enabled")));
        Assert.DoesNotContain(EngineEventKind.WifiAdapterEnabled, events);
        if (pauseOnCall == 2)
        {
            policy.PauseRecoveryUntilUtc = null;
            await engine.CheckNowAsync();
            Assert.Single(radio.Attempts);
        }
    }

    private sealed class InterfaceCommands(int exitCode) : ISystemCommandRunner
    {
        public List<(string FileName, string[] Arguments)> Attempts { get; } = [];
        public Action? OnRun { get; init; }
        public int QueryExit { get; init; }
        public string Output { get; init; } = "Name : WLAN\nState : disconnected\nRadio status : Hardware On\n Software Off";

        public Task<SystemCommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default)
        {
            Attempts.Add((fileName, arguments.ToArray()));
            OnRun?.Invoke();
            return Task.FromResult(arguments.SequenceEqual(["wlan", "show", "interfaces"])
                ? new SystemCommandResult(QueryExit, Output) : new SystemCommandResult(exitCode, "接口命令结果"));
        }
    }

    private sealed class FakeRadioController : IWifiRadioController
    {
        public List<string> Attempts { get; } = [];
        public bool Succeeds { get; init; } = true;
        public string? LastRadioFailure { get; init; }

        public bool TryEnableSoftwareRadio(string adapterName, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Attempts.Add(adapterName);
            return Succeeds;
        }
    }
}
