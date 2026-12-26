using NetGuardian.Core.Models;
using NetGuardian.Core.Wifi;

namespace NetGuardian.Core.Monitoring;

public sealed partial class MonitoringEngine
{
    public event EventHandler<RecoveryCompletedEventArgs>? RecoveryCompleted;

    private void RecordIssued(RecoveryRound round, IncidentStepKind kind, string? target, string detail)
    {
        if (!round.Failback && !_attemptLogged)
        {
            _attemptLogged = true;
            Observe(IncidentStepKind.RoundStarted, null, $"已达到恢复阈值，连续失败 {_failureStreak} 次");
        }
        Observe(kind, target, detail);
    }

    // 探针先留原始证据，只有复核通过的样本可以更新前后台状态和下一次检查时间。
    private void AcceptSample(RecoveryRound round, ConnectivityReport report, bool afterAction, string? wifiSuccess = null)
    {
        round.Latest = report;
        round.Outcome = report.Ok ? RecoveryOutcome.Recovered : null;
        round.WifiSuccess = report.Ok ? wifiSuccess : null;
        round.VerifiedAfterAction = report.Ok && afterAction && round.Issued && !round.Failback;
        // 主网的计划试探不产生断网事件。原网回滚后仍失败时，另由最终报告确认故障。
        if (round.Failback && !report.Ok)
            Observe(IncidentStepKind.ActionResult, report.CurrentSsid, $"回切复测：{report.State} · {report.Summary}", report);
        else ObserveReport(report, round.VerifiedAfterAction);
    }

    private void CompleteRecovery(RecoveryRound round, ConnectivityReport initial)
    {
        var outcome = round.Outcome ?? (round.Stopped ? RecoveryOutcome.Inconclusive
            : round.Issued ? RecoveryOutcome.Failed : RecoveryOutcome.NotExecuted);
        var report = round.Latest ?? initial;
        if (outcome is not (RecoveryOutcome.Cancelled or RecoveryOutcome.TimedOut or RecoveryOutcome.Inconclusive) && round.Latest is not null)
        {
            if (outcome == RecoveryOutcome.Recovered)
            {
                lock (_lifecycle)
                {
                    _lastCheckHealthy = true;
                    _failureStreak = _failedRecoveryRounds = 0;
                }
                ResetBackupRetry();
                _previousSwitchFailures.Clear();
                RememberVerifiedWifi(report.CurrentSsid);
                if (round.WifiSuccess is { } ssid) PublishProfileResult(ssid, true);
            }
            CheckCompleted?.Invoke(this, new CheckCompletedEventArgs(report, _failureStreak));
        }
        var result = new RecoveryCompletedEventArgs(outcome, report, round.Issued, round.Retry, round.WifiSuccess,
            round.VerifiedAfterAction, _failureReported);
        if (result.ReportFailure) _failureReported = true;
        RecoveryCompleted?.Invoke(this, result);
        // 保留已有订阅者使用的分类事件。告警及统计只消费上面的整轮结果。
        if (result.ReportSuccess && result.WifiSuccess is { } wifi) Raise(EngineEventKind.RecoveryWifiConnected, wifi);
        if (result.ReportFailure) Raise(EngineEventKind.RecoveryFailed);
    }

    private void PublishProfileResult(string ssid, bool succeeded)
    {
        RecordProfileResult(ssid, succeeded);
        ProfileRecoveryResult?.Invoke(this, new ProfileRecoveryResultEventArgs(ssid, succeeded));
    }

    private async Task<ConnectivityReport?> ProbeDeviceAsync(RecoveryRound round,
        WifiAdapterDiagnostics diagnostics, bool afterAction, CancellationToken token, string? succeeded = null)
    {
        var before = await ReadConnectionAsync(token);
        var report = await ProbeAsync(diagnostics, token, before);
        if (report.WifiQueryFailed || report.Ok && !SameRoute(before, await ReadConnectionAsync(token)))
        {
            Observe(IncidentStepKind.Inconclusive, report.CurrentSsid, "设备复测时无线出口改变或无法确认", report);
            round.Stopped = true;
            round.Outcome = RecoveryOutcome.Inconclusive;
            return null;
        }
        token.ThrowIfCancellationRequested();
        _computerRestart?.Observe(report.State, diagnostics, _time.GetUtcNow(), succeeded);
        AcceptSample(round, report, afterAction);
        return report;
    }
}
