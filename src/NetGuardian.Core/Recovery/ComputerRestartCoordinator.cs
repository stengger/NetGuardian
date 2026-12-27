using System.Text.Json.Serialization;
using NetGuardian.Core.Models;
using NetGuardian.Core.Runtime;
using NetGuardian.Core.Settings;
using NetGuardian.Core.SystemCommands;
using NetGuardian.Core.Wifi;

namespace NetGuardian.Core.Recovery;

[JsonConverter(typeof(JsonStringEnumConverter<ComputerRestartStage>))]
public enum ComputerRestartStage
{
    Suppressed, DeviceChanged, Unverified, BudgetUnavailable, CoolingDown,
    Reserved, Requested, Accepted, Rejected, TimedOut, Cancelled, Failed
}

public sealed record ComputerRestartResult(DateTimeOffset AtUtc, ComputerRestartStage Stage, bool BudgetReserved,
    bool CommandRequested, int? ExitCode = null)
{
    public bool CommandAccepted => Stage == ComputerRestartStage.Accepted;
    // 发出定时重启后，Windows 仍可能取消。发令进程不能确认机器已经重启。
    public bool RestartConfirmed => false;
}

/// <summary>仅由 Guardian 注入。检测、设备动作和最终复核全程共享引擎的单轮互斥与取消令牌。</summary>
public sealed class ComputerRestartCoordinator(string settingsPath, Func<AppSettings> currentSettings,
    RecoveryBudget budget, Action<ComputerRestartResult> record)
{
    internal static readonly TimeSpan RestartCooldown = TimeSpan.FromHours(24);
    private readonly SettingsStore _store = new(settingsPath);
    private readonly string _directory = GuardianPaths.GetDirectoryForSettingsPath(settingsPath);
    private readonly DeviceFailureTracker _tracker = new();
    private ComputerRestartResult? _latest;
    private DateTimeOffset? _deferUntil;

    public DateTimeOffset? FailedSince => _tracker.FailedSince;
    public bool RecoveryAttemptsCompleted => _tracker.RecoveryAttemptsCompleted;
    public ComputerRestartResult? Latest => Volatile.Read(ref _latest);

    internal void Clear() => _tracker.Clear();
    internal void BeginAttempt(string action) => _tracker.BeginAttempt(action);

    internal void Observe(NetworkState state, WifiAdapterDiagnostics? diagnostic, DateTimeOffset now, string? succeeded = null)
    {
        var previous = _tracker.Fault;
        _tracker.Record(state, now, diagnostic);
        // 命令返回成功后还必须完成同一故障的复测。设备更换、故障消失、未知或超时均不累计。
        if (succeeded is not null && previous is not null && ReferenceEquals(previous, _tracker.Fault))
            _tracker.RecordRecoveryAttempt(succeeded);
    }

    internal async Task EvaluateAsync(IWifiClient wifi, ISystemCommandRunner commands, TimeProvider clock, int failureStreak,
        Func<MonitorPolicy, CancellationToken, Task<(bool Healthy, string? AdapterName)>> checkWired,
        CancellationToken token, CancellationToken stopToken)
    {
        var fault = _tracker.Fault;
        if (fault is null || !RecoveryAttemptsCompleted || clock.GetUtcNow() < _deferUntil) return;
        var reserved = false;
        var requested = false;
        var checkedWired = false;

        void Report(ComputerRestartStage stage, int? code = null)
        {
            var result = new ComputerRestartResult(clock.GetUtcNow(), stage, reserved, requested, code);
            var previous = Interlocked.Exchange(ref _latest, result);
            if (previous?.Stage != stage || reserved || requested) record(result);
        }

        bool Allowed(AppSettings settings) =>
            failureStreak >= settings.Policy.ConsecutiveFailuresBeforeRecovery
            && ComputerRestartPlanner.ShouldRestart(settings, NetworkState.AdapterFault, FailedSince,
                clock.GetUtcNow(), RecoveryAttemptsCompleted);

        bool Authorized(out MonitorPolicy? policy)
        {
            token.ThrowIfCancellationRequested();
            policy = null;
            if (!_store.TryLoadPrimary(out var primary) || !ReferenceEquals(fault, _tracker.Fault) || !_tracker.IsRecent(clock.GetUtcNow())
                || ManualControlRequestStore.BlocksRecovery(_directory, clock.GetUtcNow())) return false;
            var current = currentSettings();
            if (!Allowed(primary) || !Allowed(current)) return false;
            policy = primary.Policy.PreferEthernetWhenHealthy ? primary.Policy : current.Policy;
            return true;
        }

        bool DeviceChanged()
        {
            Clear();
            Report(ComputerRestartStage.DeviceChanged);
            return false;
        }

        async Task<bool> VerifyAsync()
        {
            if (!Authorized(out _)) { Report(ComputerRestartStage.Suppressed); return false; }
            if ((await wifi.GetConnectionInfoAsync(token).WaitAsync(token)).Connected) return DeviceChanged();
            var device = await wifi.GetAdapterDiagnosticsAsync(token).WaitAsync(token);
            if (!fault.Matches(device)) return DeviceChanged();

            // PnP 查询可能耗时。查询期间另一张网卡可能已经联网，预算前后都按最新策略复核出口。
            if (!Authorized(out var policy)) { Report(ComputerRestartStage.Suppressed); return false; }
            checkedWired = policy!.PreferEthernetWhenHealthy;
            if (checkedWired && (await checkWired(policy, token).WaitAsync(token)).Healthy)
            {
                Report(ComputerRestartStage.Suppressed);
                return false;
            }
            // 有线探测也可能跨越设备更换或管理禁用，前后必须仍是同一故障。
            if (checkedWired && !fault.Matches(await wifi.GetAdapterDiagnosticsAsync(token).WaitAsync(token)))
                return DeviceChanged();
            if ((await wifi.GetConnectionInfoAsync(token).WaitAsync(token)).Connected) return DeviceChanged();
            if (!Authorized(out var latest) || !checkedWired && latest!.PreferEthernetWhenHealthy)
            {
                Report(ComputerRestartStage.Suppressed);
                return false;
            }
            return true;
        }

        try
        {
            if (!Allowed(currentSettings()) || !await VerifyAsync()) return;
            var now = clock.GetUtcNow();
            var reservation = budget.Reserve("ComputerRestart", now, RestartCooldown);
            if (!reservation.Granted)
            {
                var cooling = reservation.Decision == RecoveryBudgetDecision.CoolingDown;
                _deferUntil = now + (cooling ? TimeSpan.FromTicks(Math.Min(reservation.Remaining.Ticks, RestartCooldown.Ticks))
                    : TimeSpan.FromMinutes(1));
                Report(cooling ? ComputerRestartStage.CoolingDown : ComputerRestartStage.BudgetUnavailable);
                return;
            }

            reserved = true;
            _deferUntil = now + RestartCooldown;
            Report(ComputerRestartStage.Reserved);
            if (!await VerifyAsync()) return;
            Task<SystemCommandResult> pending;
            // 与桌面接管及配置事务互斥到命令交给执行器为止。任何拒绝或异常都不退还预算。
            using (var manual = new FileStream(Path.Combine(_directory, "manual-control.lock"), FileMode.OpenOrCreate,
                       FileAccess.ReadWrite, FileShare.None))
            using (AtomicStateFile.Acquire(_store.Path))
            {
                if (!Authorized(out var latest) || !checkedWired && latest!.PreferEthernetWhenHealthy)
                {
                    Report(ComputerRestartStage.Suppressed);
                    return;
                }
                token.ThrowIfCancellationRequested();
                requested = true;
                pending = commands.RunAsync("shutdown.exe", ["/r", "/t", "60", "/c",
                    "NetGuardian：持续无线设备故障，执行已授权的恢复重启"], token);
            }
            Report(ComputerRestartStage.Requested);
            var command = await pending;
            Report(command.ExitCode switch
            {
                0 => ComputerRestartStage.Accepted,
                124 => ComputerRestartStage.TimedOut,
                _ => ComputerRestartStage.Rejected
            }, command.ExitCode);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Report(stopToken.IsCancellationRequested ? ComputerRestartStage.Cancelled : ComputerRestartStage.TimedOut);
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!requested) Clear();
            Report(ex is TimeoutException or OperationCanceledException ? ComputerRestartStage.TimedOut
                : requested ? ComputerRestartStage.Failed : ComputerRestartStage.Unverified);
        }
    }
}
