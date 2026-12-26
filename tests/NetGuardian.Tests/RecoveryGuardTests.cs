using NetGuardian.Core.Models;
using NetGuardian.Core.Monitoring;
using NetGuardian.Core.Recovery;
using NetGuardian.Core.SystemCommands;
using NetGuardian.Core.Wifi;
using Xunit;

namespace NetGuardian.Tests;

public sealed class RecoveryGuardTests
{
    private readonly FakeWifiClient _wifi = new();
    private readonly FakeCommandRunner _commands = new();
    private MonitorPolicy _policy = new()
    {
        ConsecutiveFailuresBeforeRecovery = 1, HighRiskAfterFailedRounds = 1,
        EnableHighRiskRecovery = true, PreferEthernetWhenHealthy = false
    };

    private MonitoringEngine Create(ScriptedTester? tester = null) => new(_wifi,
        tester ?? new((_, _) => Task.FromResult(new ConnectivityReport { State = NetworkState.WifiDisconnected })),
        _commands, () => _policy, () => [new WifiProfile { Ssid = "Backup", CredentialSaved = true }])
        { HighRiskSettleDelay = TimeSpan.Zero };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 非明确故障仍要达到内存和主配置中较严的升级轮次(bool memory)
    {
        var clock = new RecordingTimeProvider();
        _policy.RecoveryCooldownSeconds = 0;
        _policy.EnableAutoSwitch = false;
        var disk = new MonitorPolicy
        {
            ConsecutiveFailuresBeforeRecovery = 1, HighRiskAfterFailedRounds = memory ? 1 : 2,
            RecoveryCooldownSeconds = 0, EnableHighRiskRecovery = true, PreferEthernetWhenHealthy = false
        };
        if (memory) _policy.HighRiskAfterFailedRounds = 2;
        using var engine = new MonitoringEngine(_wifi,
            new ScriptedTester((_, _) => Task.FromResult(new ConnectivityReport { State = NetworkState.WifiDisconnected })),
            _commands, () => _policy, () => [], clock, highRiskPolicy: () => disk)
            { HighRiskSettleDelay = TimeSpan.Zero };
        engine.Start();
        await engine.CheckNowAsync();
        Assert.Empty(_commands.Invocations);
        Assert.Equal(1, engine.FailedRecoveryRounds);
        clock.Now = clock.Now.AddMinutes(1);
        await engine.CheckNowAsync();
        Assert.Contains(_commands.Invocations, c => c.FileName == "net.exe" && c.Args == "stop WlanSvc");
    }

    [Fact]
    public async Task 查询失败不累计断网也不切换或重启()
    {
        _wifi.ReadConnection = () => new(false, false, Error: "权限不足");
        _wifi.ScanHandler = _ => Task.FromResult(FakeWifiClient.Visible("Backup"));
        using var engine = Create();
        ConnectivityReport? result = null;
        engine.CheckCompleted += (_, e) => result = e.Report;
        engine.Start();
        await engine.CheckNowAsync();
        Assert.Equal(NetworkState.Failed, result?.State);
        Assert.Equal(0, engine.FailureStreak);
        Assert.Empty(_wifi.ConnectAttempts);
        Assert.Empty(_commands.Invocations);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 仅见其他热点时不重启无线设备(bool autoSwitch)
    {
        _policy.EnableAutoSwitch = autoSwitch;
        _wifi.ScanHandler = _ => Task.FromResult(FakeWifiClient.Visible("Other"));
        using var engine = Create();
        engine.Start();
        await engine.CheckNowAsync();
        Assert.Empty(_commands.Invocations);
    }

    [Fact]
    public async Task 复测期间关闭高风险开关后不执行()
    {
        var probes = 0;
        using var engine = Create(new((_, _) =>
        {
            if (++probes == 2) _policy = new MonitorPolicy();
            return Task.FromResult(new ConnectivityReport { State = NetworkState.WifiDisconnected });
        }));
        engine.Start();
        await engine.CheckNowAsync();
        Assert.Empty(_commands.Invocations);
    }

    [Fact]
    public async Task 服务恢复中途暂停仍完成启动收尾但不重启网卡()
    {
        _commands.OnRun = _ => _policy.PauseRecoveryUntilUtc = DateTimeOffset.UtcNow.AddHours(1);
        using var engine = Create();
        engine.Start();
        await engine.CheckNowAsync();
        Assert.Equal(new[] { "stop WlanSvc", "start WlanSvc" }, _commands.Invocations.Select(i => i.Args));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 首步拒绝不能被收尾成功掩盖(bool wlan)
    {
        var service = new HighRiskRecoveryService(new FirstStepDenied());
        var result = wlan ? await service.RestartWlanServiceAsync() : await service.RestartAdapterAsync("WLAN");
        Assert.False(result.Ok);
        Assert.Equal(5, result.ExitCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Name : Wi-Fi\nState : connected")]
    [InlineData("名称 : WLAN\n状态 : 正在连接")]
    [InlineData("Name : Wi-Fi\nunrecognized")]
    public void 无法确认关联状态不能视为已断开(string output)
    {
        Assert.False(NetshWifiClient.ParseConnectionInfo(output).ReadSucceeded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 查询失败时仍独立确认公网(bool timeout)
    {
        _wifi.ReadConnection = () => timeout ? throw new TimeoutException() : new(false, false);
        using var engine = Create(new((_, _) => Task.FromResult(new ConnectivityReport { State = NetworkState.Healthy })));
        ConnectivityReport? result = null;
        engine.CheckCompleted += (_, e) => result = e.Report;
        engine.Start();
        await engine.CheckNowAsync();
        Assert.True(result?.WifiQueryFailed);
        Assert.True(result?.Ok);
        Assert.Empty(_wifi.ConnectAttempts);
        Assert.Empty(_commands.Invocations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DNS复测无法确认关联时不再切换(bool flush)
    {
        var reads = 0;
        _policy.EnableDnsFlush = flush;
        _wifi.ReadConnection = () => ++reads == 1 ? new(true, true, "Home") : new(false, false);
        _wifi.ScanHandler = _ => Task.FromResult(FakeWifiClient.Visible("Backup"));
        using var engine = Create(new((_, _) => Task.FromResult(new ConnectivityReport
        {
            CurrentSsid = "Home", State = NetworkState.DnsIssue, Probes = [new("Gateway ping", true)]
        })));
        engine.Start();
        await engine.CheckNowAsync();
        Assert.Equal(2, reads);
        Assert.Empty(_wifi.ConnectAttempts);
    }

    [Theory]
    [InlineData("撤权")]
    [InlineData("拒绝")]
    [InlineData("异常")]
    [InlineData("成功")]
    public async Task 预算后只记录实际完成的动作(string outcome)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var completed = new List<string>();
            if (outcome == "异常") _commands.OnRun = _ => throw new IOException();
            var service = new BudgetedRecoveryService(
                new HighRiskRecoveryService(outcome == "拒绝" ? new FirstStepDenied() : _commands),
                new RecoveryBudget(directory.FullName), () => TimeSpan.FromMinutes(1), completed.Add,
                _ => outcome != "撤权");
            if (outcome == "撤权")
            {
                await Assert.ThrowsAsync<RecoveryBudgetDeniedException>(() => service.RestartWlanServiceAsync());
                Assert.Empty(_commands.Invocations);
            }
            else if (outcome == "异常") await Assert.ThrowsAsync<IOException>(() => service.RestartWlanServiceAsync());
            else Assert.Equal(outcome == "成功", (await service.RestartWlanServiceAsync()).Ok);
            Assert.Equal(outcome == "成功" ? 1 : 0, completed.Count);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task 服务重启后已发现其他热点就不继续重启网卡()
    {
        _wifi.ScanHandler = _ => Task.FromResult(_commands.Invocations.Count == 0
            ? FakeWifiClient.Visible() : FakeWifiClient.Visible("Other"));
        using var engine = Create();
        engine.Start();
        await engine.CheckNowAsync();
        Assert.Equal(new[] { "stop WlanSvc", "start WlanSvc" }, _commands.Invocations.Select(i => i.Args));
    }

    private sealed class FirstStepDenied : ISystemCommandRunner
    {
        private int _calls;
        public Task<SystemCommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default)
            => Task.FromResult(++_calls == 1 ? new SystemCommandResult(5, "拒绝访问") : new(0, ""));
    }
}
