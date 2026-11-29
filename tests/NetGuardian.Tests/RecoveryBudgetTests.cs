using NetGuardian.Core.Models;
using NetGuardian.Core.Recovery;
using NetGuardian.Core.Settings;
using Xunit;

namespace NetGuardian.Tests;

public sealed class RecoveryBudgetTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "NetGuardian-budget-" + Guid.NewGuid().ToString("N"));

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
        tracker.Record(NetworkState.AdapterFault, now.AddMinutes(-60));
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
        tracker.Record(NetworkState.AdapterFault, now);
        tracker.RecordRecoveryAttempt("WlanService");
        Assert.False(tracker.RecoveryAttemptsCompleted);
        tracker.RecordRecoveryAttempt("Adapter");
        Assert.True(tracker.RecoveryAttemptsCompleted);
        tracker.Record(state, now);
        Assert.False(tracker.RecoveryAttemptsCompleted);
        tracker.Record(NetworkState.AdapterFault, now);
        tracker.RecordRecoveryAttempt("Adapter");
        Assert.False(tracker.RecoveryAttemptsCompleted);
    }

    [Fact]
    public async Task 冷却跳过的动作不能计入整机重启前置条件()
    {
        var tracker = new DeviceFailureTracker();
        tracker.Record(NetworkState.AdapterFault, DateTimeOffset.UtcNow);
        var budget = new RecoveryBudget(_directory);
        Assert.True(budget.TryReserve("WlanService", DateTimeOffset.UtcNow, TimeSpan.FromHours(1)));
        var service = new BudgetedRecoveryService(new CompletedRecovery(), budget, () => TimeSpan.FromHours(1), tracker.RecordRecoveryAttempt);
        Assert.Equal(75, (await service.RestartWlanServiceAsync()).ExitCode);
        await service.RestartAdapterAsync("WLAN");
        Assert.False(tracker.RecoveryAttemptsCompleted);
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
        tracker.Record(NetworkState.AdapterFault, now.AddMinutes(-31));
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
