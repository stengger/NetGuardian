using NetGuardian.Core.Localization;
using NetGuardian.Core.Monitoring;

namespace NetGuardian.Core.Notifications;

/// <summary>桌面端与守护共用一次断网、独立设备动作及整轮结果的通知规则。</summary>
public sealed class MonitoringNotifications
{
    private int _offlineSent;
    private Task _pending = Task.CompletedTask;
    public bool HasPending => !Volatile.Read(ref _pending).IsCompleted;

    public AlertNotificationMessage? Check(CheckCompletedEventArgs check, int threshold, NotificationSettings settings,
        Localizer text, Func<string, string>? summary = null)
    {
        var report = check.Report;
        if (report.Ok)
        {
            Interlocked.Exchange(ref _offlineSent, 0);
            return null;
        }
        if (report.WifiQueryFailed || check.FailureStreak < threshold || !settings.ShouldNotify(AlertEventKind.OfflineDetected)
            || Interlocked.CompareExchange(ref _offlineSent, 1, 0) != 0) return null;
        return Message(AlertEventKind.OfflineDetected, report.CurrentSsid, text, "Offline", check.FailureStreak,
            text.T(report.State.ToString()), summary?.Invoke(report.Summary) ?? report.Summary);
    }

    public static AlertNotificationMessage? Round(RecoveryCompletedEventArgs result, NotificationSettings settings, Localizer text)
    {
        var ssid = result.Report.CurrentSsid;
        if (result.ReportSuccess && settings.ShouldNotify(AlertEventKind.RecoverySucceeded))
            return Message(AlertEventKind.RecoverySucceeded, ssid, text, "Recovered", ssid ?? "—");
        if (result.ReportFailure && settings.ShouldNotify(AlertEventKind.RecoveryFailed))
            return Message(AlertEventKind.RecoveryFailed, ssid, text, "RecoveryFailed", text.T(result.Report.State.ToString()));
        return null;
    }

    public static AlertNotificationMessage? Action(EngineEventArgs e, NotificationSettings settings, Localizer text)
    {
        if (e.Kind == EngineEventKind.PrimaryFailbackSucceeded && settings.ShouldNotify(AlertEventKind.PrimaryFailbackSucceeded))
            return Message(AlertEventKind.PrimaryFailbackSucceeded, e.Args[0]?.ToString(), text, "Failback", e.Args[0]);
        if (e.Kind == EngineEventKind.HighRiskActionCompleted && settings.ShouldNotify(AlertEventKind.HighRiskActionTriggered))
            return Message(AlertEventKind.HighRiskActionTriggered, e.Args.ElementAtOrDefault(5)?.ToString(), text,
                "HighRisk", e.Args[0], text.T(e.Args[1] is true ? "HighRiskCmdOk" : "HighRiskCmdFailed"),
                text.T(e.Args[4] is null ? "HighRiskNetUnknown" : e.Args[2] is true ? "HighRiskNetRecovered" : "HighRiskNetStillDown"));
        return null;
    }

    private static AlertNotificationMessage Message(AlertEventKind kind, string? ssid, Localizer text,
        string key, params object?[] args) => new(Guid.NewGuid().ToString("N"), kind, text.T($"Alert{key}Title"),
            string.Format(text.T($"Alert{key}Message"), args), ssid, DateTimeOffset.UtcNow);

    // 先登记顺序，再异步发送。恢复时的补发要等本次断网告警落盘，不让后到的成功消息越过它。
    public async Task InOrderAsync(Func<Task> deliver)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var previous = Interlocked.Exchange(ref _pending, finished.Task);
        try
        {
            await previous.ConfigureAwait(false);
            await Task.Run(deliver).ConfigureAwait(false);
        }
        finally { finished.TrySetResult(); }
    }
}
