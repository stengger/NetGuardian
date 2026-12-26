using NetGuardian.Core.Models;
using NetGuardian.Core.Monitoring;
using NetGuardian.Core.Recovery;
using NetGuardian.Core.Settings;
using NetGuardian.Core.Wifi;
using Xunit;

namespace NetGuardian.Tests;

public sealed class RecoveryBudgetTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "NetGuardian-budget-" + Guid.NewGuid().ToString("N"));
    private static readonly WifiAdapterDiagnostics Fault = new(@"PCI\TEST\A", true, false, null, null,
        "设备异常", "", @"PCI\TEST\A", 10);

    [Theory]
    [InlineData("noId")]
    [InlineData("swapped")]
    [InlineData("newCode")]
    [InlineData("missing")]
    [InlineData("unknown")]
    [InlineData("disabled")]
    [InlineData("clockBack")]
    [InlineData("sleep")]
    public void 设备证据中断后不能沿用先前计时和动作(string reason)
    {
        var tracker = new DeviceFailureTracker();
        var now = DateTimeOffset.UtcNow;
        tracker.Record(NetworkState.AdapterFault, now, Fault);
        tracker.RecordRecoveryAttempt("Adapter");
        tracker.RecordRecoveryAttempt("WlanService");
        Assert.True(tracker.RecoveryAttemptsCompleted);
        var next = reason switch
        {
            "noId" => Fault with { DeviceInstanceId = null },
            "swapped" => Fault with { DeviceInstanceId = @"USB\OTHER\B" },
            "newCode" => Fault with { ProblemCode = 43 },
            "missing" => Fault with { AdapterPresent = false },
            "disabled" => Fault with { ProblemCode = 22 },
            "unknown" => null,
            _ => Fault
        };
        var after = reason switch { "clockBack" => now.AddMinutes(-2), "sleep" => now.AddHours(1), _ => now.AddSeconds(20) };
        tracker.Record(NetworkState.AdapterFault, after, next);
        Assert.False(tracker.RecoveryAttemptsCompleted);
        Assert.NotEqual(now, tracker.FailedSince);
    }

    [Theory]
    [InlineData("""{"ComputerRestart":"2026-10-18T00:00:00Z","ComputerRestart":"2026-10-10T00:00:00Z"}""")]
    [InlineData("""{"computerrestart":"2026-10-18T00:00:00Z"}""")]
    [InlineData("""{"ComputerRestart":"0001-01-01T00:00:00Z"}""")]
    public void 预算键冲突大小写变化或无效时间不能绕过二十四小时上限(string json)
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Path.Combine(_directory, "recovery-budget.json"), json);
        var now = new DateTimeOffset(2026, 10, 18, 2, 0, 0, TimeSpan.Zero);
        Assert.False(new RecoveryBudget(_directory).TryReserve("ComputerRestart", now, TimeSpan.FromHours(24)));
    }

    [Theory]
    [InlineData(false, true, true, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, true, true, true)]
    [InlineData(true, false, false, true)]
    public void 已完成恢复后仍须遵守当前高风险策略(bool master, bool wlan, bool adapter, bool expected)
    {
        var now = DateTimeOffset.UtcNow;
        var settings = new AppSettings
        {
            EnableComputerRestart = true,
            Policy = new MonitorPolicy
            {
                EnableHighRiskRecovery = true,
                EnableWlanServiceRestart = true,
                EnableAdapterRestart = true
            }
        };
        var tracker = new DeviceFailureTracker();
        tracker.Record(NetworkState.AdapterFault, now.AddMinutes(-60), Fault);
        tracker.RecordRecoveryAttempt("WlanService");
        tracker.RecordRecoveryAttempt("Adapter");
        Assert.True(ComputerRestartPlanner.ShouldRestart(settings, NetworkState.AdapterFault, tracker.FailedSince, now,
            tracker.RecoveryAttemptsCompleted));

        settings.Policy.EnableHighRiskRecovery = master;
        settings.Policy.EnableWlanServiceRestart = wlan;
        settings.Policy.EnableAdapterRestart = adapter;

        Assert.Equal(expected, ComputerRestartPlanner.ShouldRestart(settings, NetworkState.AdapterFault, tracker.FailedSince,
            now, tracker.RecoveryAttemptsCompleted));
    }

    [Fact]
    public void 未确认两种设备恢复均执行过不得整机重启()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.False(ComputerRestartPlanner.ShouldRestart(true, NetworkState.AdapterFault, now.AddMinutes(-60), now, 30));
    }

    [Theory]
    [InlineData(NetworkState.Healthy)]
    [InlineData(NetworkState.InternetIssue)]
    public void 恢复或上游故障会清除已完成设备动作证据(NetworkState state)
    {
        var tracker = new DeviceFailureTracker();
        var now = DateTimeOffset.UtcNow;
        tracker.Record(NetworkState.AdapterFault, now, Fault);
        tracker.RecordRecoveryAttempt("WlanService");
        Assert.False(tracker.RecoveryAttemptsCompleted);
        tracker.RecordRecoveryAttempt("Adapter");
        Assert.True(tracker.RecoveryAttemptsCompleted);
        tracker.Record(state, now);
        Assert.False(tracker.RecoveryAttemptsCompleted);
        tracker.Record(NetworkState.AdapterFault, now, Fault);
        tracker.RecordRecoveryAttempt("Adapter");
        Assert.False(tracker.RecoveryAttemptsCompleted);
    }

    [Fact]
    public async Task 冷却跳过的动作不能计入整机重启前置条件()
    {
        var tracker = new DeviceFailureTracker();
        tracker.Record(NetworkState.AdapterFault, DateTimeOffset.UtcNow, Fault);
        var budget = new RecoveryBudget(_directory);
        Assert.True(budget.TryReserve("WlanService", DateTimeOffset.UtcNow, TimeSpan.FromHours(1)));
        var service = new BudgetedRecoveryService(new CompletedRecovery(), budget, () => TimeSpan.FromHours(1), tracker.RecordRecoveryAttempt);
        await Assert.ThrowsAsync<RecoveryBudgetDeniedException>(() => service.RestartWlanServiceAsync());
        await service.RestartAdapterAsync("WLAN");
        Assert.False(tracker.RecoveryAttemptsCompleted);
    }

    [Fact]
    public void 其他进程持有预算写锁时禁止重复执行()
    {
        Directory.CreateDirectory(_directory);
        var budget = new RecoveryBudget(_directory);
        var now = DateTimeOffset.UtcNow;
        using (File.Create(Path.Combine(_directory, "recovery-budget.json.write.lock")))
            Assert.Equal(RecoveryBudgetDecision.Unavailable, budget.Reserve("Adapter", now, TimeSpan.FromHours(1)).Decision);
        Assert.True(budget.TryReserve("Adapter", now, TimeSpan.FromHours(1)));
    }

    [Fact]
    public void 冷却中的预约返回剩余时间()
    {
        var now = DateTimeOffset.UtcNow;
        var budget = new RecoveryBudget(_directory);
        Assert.True(budget.TryReserve("Adapter", now, TimeSpan.FromMinutes(30)));
        var denied = budget.Reserve("Adapter", now.AddMinutes(10), TimeSpan.FromMinutes(30));
        Assert.Equal(RecoveryBudgetDecision.CoolingDown, denied.Decision);
        Assert.Equal(TimeSpan.FromMinutes(20), denied.Remaining);
    }

    [Fact]
    public void 记录损坏时另存原文件并在一个冷却期后恢复()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "recovery-budget.json");
        File.WriteAllText(path, "{坏数据");
        var now = DateTimeOffset.UtcNow;
        var budget = new RecoveryBudget(_directory);

        var first = budget.Reserve("WlanService", now, TimeSpan.FromMinutes(30));
        Assert.Equal(RecoveryBudgetDecision.Unavailable, first.Decision);
        Assert.Contains("recovery-budget.json.corrupt", first.Reason);
        Assert.Equal("{坏数据", File.ReadAllText(path + ".corrupt"));
        // 无法得知损坏前的执行时间，冷却期内所有动作都按刚执行过处理。
        Assert.Equal(RecoveryBudgetDecision.CoolingDown, budget.Reserve("Adapter", now.AddMinutes(1), TimeSpan.FromMinutes(30)).Decision);
        Assert.True(budget.TryReserve("WlanService", now.AddMinutes(31), TimeSpan.FromMinutes(30)));
    }

    [Fact]
    public async Task 持久化冷却拒绝的高风险动作不等待复测也不按已执行上报()
    {
        var now = DateTimeOffset.UtcNow;
        var budget = new RecoveryBudget(_directory);
        Assert.True(budget.TryReserve("WlanService", now, TimeSpan.FromHours(1)));
        Assert.True(budget.TryReserve("Adapter", now, TimeSpan.FromHours(1)));
        var (engine, commands, events) = BudgetedEngine(budget);
        using (engine)
        {
            engine.Start();
            // 复测前的等待设为 5 分钟；拒绝后若仍等待，这里会超时。
            await engine.CheckNowAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }

        Assert.DoesNotContain(events, e => e.Kind == EngineEventKind.HighRiskActionCompleted);
        Assert.Equal(2, events.Count(e => e.Kind == EngineEventKind.HighRiskCooldownActive));
        Assert.DoesNotContain(commands.Invocations, i => i.FileName is "net.exe" or "netsh.exe");
    }

    [Fact]
    public async Task 预算记录损坏时给出可区分的诊断而不按已执行上报()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Path.Combine(_directory, "recovery-budget.json"), "{坏数据");
        var (engine, commands, events) = BudgetedEngine(new RecoveryBudget(_directory));
        using (engine)
        {
            engine.Start();
            await engine.CheckNowAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }

        Assert.DoesNotContain(events, e => e.Kind == EngineEventKind.HighRiskActionCompleted);
        Assert.Contains(events, e => e.Kind == EngineEventKind.CheckError
            && e.Args[0]?.ToString()?.Contains("recovery-budget.json.corrupt") == true);
        Assert.DoesNotContain(commands.Invocations, i => i.FileName is "net.exe" or "netsh.exe");
    }

    private static (MonitoringEngine Engine, FakeCommandRunner Commands, List<EngineEventArgs> Events) BudgetedEngine(RecoveryBudget budget)
    {
        var commands = new FakeCommandRunner();
        var policy = new MonitorPolicy
        {
            CheckIntervalSeconds = 3600, ConsecutiveFailuresBeforeRecovery = 1, RecoveryCooldownSeconds = 0,
            EnableAutoSwitch = false, EnableCurrentWifiReconnect = false, EnableWifiAdapterAutoEnable = false,
            PreferEthernetWhenHealthy = false, EnableHighRiskRecovery = true, HighRiskAfterFailedRounds = 1
        };
        var service = new BudgetedRecoveryService(new HighRiskRecoveryService(commands), budget, () => TimeSpan.FromHours(1));
        var engine = new MonitoringEngine(new FakeWifiClient(), new FakeConnectivityTester { NextState = NetworkState.WifiDisconnected },
            commands, () => policy, () => [], highRiskService: service)
        {
            HighRiskSettleDelay = TimeSpan.FromMinutes(5), SsidPollInterval = TimeSpan.Zero, AdapterEnableSettleDelay = TimeSpan.Zero
        };
        var events = new List<EngineEventArgs>();
        engine.EngineEvent += (_, e) => { lock (events) events.Add(e); };
        return (engine, commands, events);
    }

    private sealed class CompletedRecovery : IHighRiskRecoveryService
    {
        public Task<NetGuardian.Core.SystemCommands.SystemCommandResult> RestartWlanServiceAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new NetGuardian.Core.SystemCommands.SystemCommandResult(0, "已执行"));
        public Task<NetGuardian.Core.SystemCommands.SystemCommandResult> RestartAdapterAsync(string adapterName, CancellationToken cancellationToken = default) =>
            Task.FromResult(new NetGuardian.Core.SystemCommands.SystemCommandResult(0, "已执行"));
    }

    [Fact]
    public void 进程重新创建不能绕过持久化动作冷却()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.True(new RecoveryBudget(_directory).TryReserve("Adapter", now, TimeSpan.FromMinutes(30)));
        Assert.False(new RecoveryBudget(_directory).TryReserve("Adapter", now.AddMinutes(1), TimeSpan.FromMinutes(30)));
        Assert.True(new RecoveryBudget(_directory).TryReserve("Adapter", now.AddMinutes(31), TimeSpan.FromMinutes(30)));
    }

    [Fact]
    public void 记录损坏时禁止破坏性动作()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Path.Combine(_directory, "recovery-budget.json"), "{坏数据");
        Assert.False(new RecoveryBudget(_directory).TryReserve("ComputerRestart", DateTimeOffset.UtcNow, TimeSpan.FromHours(24)));
    }

    [Theory]
    [InlineData(NetworkState.Healthy)]
    [InlineData(NetworkState.InternetIssue)]
    [InlineData(NetworkState.DnsIssue)]
    public void 设备恢复后立即清除重启计时而不等待下一轮(NetworkState finalState)
    {
        var tracker = new DeviceFailureTracker();
        var now = DateTimeOffset.UtcNow;
        tracker.Record(NetworkState.AdapterFault, now.AddMinutes(-31), Fault);
        Assert.NotNull(tracker.FailedSince);
        tracker.Record(finalState, now);
        Assert.Null(tracker.FailedSince);
        Assert.False(ComputerRestartPlanner.ShouldRestart(true, NetworkState.AdapterFault, tracker.FailedSince, now, 30));
    }

    [Theory]
    [InlineData(false, NetworkState.AdapterFault, 60, false)]
    [InlineData(true, NetworkState.InternetIssue, 60, false)]
    [InlineData(true, NetworkState.AdapterFault, 29, false)]
    [InlineData(true, NetworkState.AdapterFault, 30, true)]
    public void 整机重启仅适用于明确开启且持续的设备故障(bool enabled, NetworkState state, int minutes, bool expected)
    {
        var now = DateTimeOffset.UtcNow;
        Assert.Equal(expected, ComputerRestartPlanner.ShouldRestart(enabled, state, now.AddMinutes(-minutes), now, 30, recoveryAttemptsCompleted: true));
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(0, true)]
    [InlineData(30, false)]
    public void 整机重启遵守临时暂停截止时间(int pauseMinutes, bool expected)
    {
        var now = DateTimeOffset.UtcNow;
        var settings = new AppSettings { EnableComputerRestart = true };
        settings.Policy.EnableHighRiskRecovery = true;
        settings.Policy.PauseRecoveryUntilUtc = now.AddMinutes(pauseMinutes);
        Assert.Equal(expected, ComputerRestartPlanner.ShouldRestart(settings, NetworkState.AdapterFault,
            now.AddHours(-1), now, recoveryAttemptsCompleted: true));
    }

    [Theory]
    [InlineData(1, 59, false)]
    [InlineData(2, 0, true)]
    [InlineData(4, 59, true)]
    [InlineData(5, 0, false)]
    public void 整机重启遵守本地维护窗口边界(int hour, int minute, bool suppressed)
    {
        var local = new DateTimeOffset(2026, 11, 29, hour, minute, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 11, 29, hour, minute, 0)));
        var settings = new AppSettings { EnableComputerRestart = true };
        settings.Policy.EnableHighRiskRecovery = true;
        settings.Policy.EnableMaintenanceWindow = true;
        settings.Policy.MaintenanceStartTime = "02:00";
        settings.Policy.MaintenanceEndTime = "05:00";
        Assert.Equal(!suppressed, ComputerRestartPlanner.ShouldRestart(settings, NetworkState.AdapterFault,
            local.AddHours(-1), local.ToUniversalTime(), true));
        settings.Policy.MaintenanceStartTime = "23:00";
        settings.Policy.MaintenanceEndTime = "05:00";
        Assert.Equal(hour < 5, !ComputerRestartPlanner.ShouldRestart(settings, NetworkState.AdapterFault,
            local.AddHours(-1), local.ToUniversalTime(), true));
    }

    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }
}
