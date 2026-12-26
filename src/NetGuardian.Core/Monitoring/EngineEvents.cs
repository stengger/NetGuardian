using NetGuardian.Core.Models;

namespace NetGuardian.Core.Monitoring;

/// <summary>Structured, localization-agnostic events emitted by <see cref="MonitoringEngine"/>.</summary>
public enum EngineEventKind
{
    MonitorStarted,
    MonitorStopped,
    TryingEnableWifiAdapter,
    WifiAdapterEnabled,
    WifiAdapterEnableFailed,
    CheckError,
    RecoveryCooldownActive,
    RecoveryStarted,
    RecoveryDnsFlush,
    RecoveryDnsFlushCompleted,
    RecoveryPortalAuthStarted,
    RecoveryPortalAuthCompleted,
    RecoveryPortalAuthPaused,
    RecoveryReconnectCurrent,
    RecoverySwitchWifi,
    RecoveryWifiConnected,
    RecoveryNoActionsEnabled,
    RecoveryFailed,
    HighRiskCooldownActive,
    HighRiskActionStarted,
    HighRiskActionCompleted,
    RecoveryWifiSwitchSummary,
    RecoverySuppressedByMaintenanceOrPause,
    RecoverySuppressedByHealthyEthernet,
    PrimaryFailbackStarted,
    PrimaryFailbackSucceeded,
    PrimaryFailbackRolledBack,
    PrimaryFailbackRollbackFailed
}

public sealed class EngineEventArgs : EventArgs
{
    public EngineEventArgs(EngineEventKind kind, params object?[] args)
    {
        Kind = kind;
        Args = args;
    }

    public EngineEventKind Kind { get; }

    /// <summary>Positional arguments for the UI to format into a localized message.</summary>
    public IReadOnlyList<object?> Args { get; }
}

/// <summary>一轮自动恢复的唯一结论。冷却期复扫不重复报告上轮失败。</summary>
public enum RecoveryOutcome
{
    Recovered, Failed, Suppressed, BudgetDenied, NotExecuted, Cancelled, TimedOut, Inconclusive
}

public sealed class RecoveryCompletedEventArgs(
    RecoveryOutcome outcome, ConnectivityReport report, bool issued, bool retry, string? wifiSuccess,
    bool verifiedAfterAction, bool failureAlreadyReported) : EventArgs
{
    public RecoveryOutcome Outcome { get; } = outcome;
    public ConnectivityReport Report { get; } = report;
    public bool Issued { get; } = issued;
    public bool Retry { get; } = retry;
    public string? WifiSuccess { get; } = wifiSuccess;

    // 公网自行恢复时更新检测状态，但不把结果归功于未执行的操作。
    public bool ReportSuccess => Issued && verifiedAfterAction && Outcome == RecoveryOutcome.Recovered;
    public bool ReportFailure => Issued && !failureAlreadyReported && Outcome == RecoveryOutcome.Failed;
}

public sealed class CheckCompletedEventArgs : EventArgs
{
    public CheckCompletedEventArgs(ConnectivityReport report, int failureStreak)
    {
        Report = report;
        FailureStreak = failureStreak;
    }

    public ConnectivityReport Report { get; }
    public int FailureStreak { get; }
}

public sealed class ProfileRecoveryResultEventArgs : EventArgs
{
    public ProfileRecoveryResultEventArgs(string ssid, bool succeeded)
    {
        Ssid = ssid;
        Succeeded = succeeded;
    }

    public string Ssid { get; }
    public bool Succeeded { get; }
}
