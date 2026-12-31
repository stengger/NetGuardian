using System;
using System.Threading.Tasks;
using NetGuardian.Core.Diagnostics;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Runtime;
using NetGuardian.Core.Settings;

namespace NetGuardian.App.Presentation;

internal static class GuardianHandoff
{
    internal static string? SaveBlock(DesktopSettingsState state) => state switch
    {
        DesktopSettingsState.Registering => "ScheduledStartupEnabling",
        DesktopSettingsState.ReopenRequired => "SharedSettingsReopen",
        _ => null
    };

    internal static string? RegistrationBlock(DesktopSettingsState state, bool dirty, bool foregroundBusy) =>
        SaveBlock(state) ?? (dirty ? "ScheduledStartupUnsaved" :
            state == DesktopSettingsState.Local && foregroundBusy ? "ScheduledStartupForegroundBusy" : null);

    internal static async Task<(bool Success, bool TimedOut)> RegisterAsync(SettingsStore store,
        Func<Task<(bool Success, bool TimedOut)>> register, Action refresh)
    {
        store.BeginRegistration();
        (bool Success, bool TimedOut) outcome = default;
        try
        {
            refresh();
            outcome = await register();
            return outcome;
        }
        finally
        {
            store.EndRegistration(outcome.Success || outcome.TimedOut);
            refresh();
        }
    }

    internal static string StartupText(Localizer localizer, string statusKey, DesktopSettingsState state)
    {
        var text = localizer.T(statusKey);
        return state == DesktopSettingsState.ReopenRequired
            ? text + " " + localizer.T("SharedSettingsScope") : text;
    }

    // 只确认这一项的读取，不能由任务存在、无线盘点或旧心跳推断本次操作已经生效。
    internal static bool HasPauseRead(GuardianStatus? status, DateTimeOffset? until,
        DateTimeOffset savedAt, DateTimeOffset now, Func<int, DateTimeOffset, ProcessVerificationState> verify)
    {
        if (status is not { RunAccountKind: "SYSTEM", PauseRead: { } read } ||
            string.IsNullOrWhiteSpace(status.State) || status.State is "Stopped" or "ManualControl" ||
            status.ProcessId <= 0 || status.ProcessStartedAt == default ||
            read.UntilUtc != until || read.ReadStartedAt <= savedAt || read.ReadStartedAt < status.ProcessStartedAt ||
            read.ReadStartedAt > status.HeartbeatAt || status.HeartbeatAt > now ||
            now - read.ReadStartedAt >= TimeSpan.FromSeconds(30)) return false;
        return verify(status.ProcessId, status.ProcessStartedAt) == ProcessVerificationState.Verified;
    }

    internal static string PauseText(Localizer localizer, DateTimeOffset? until, DateTimeOffset now,
        bool shared, bool readByGuardian)
    {
        var setting = until is { } end && end > now
            ? string.Format(localizer.T("PauseRecoveryStatusActive"), end.ToLocalTime().ToString("yyyy-MM-dd HH:mm"))
            : localizer.T("PauseRecoveryStatusNone");
        return shared ? string.Format(localizer.T(readByGuardian ? "SharedPauseRead" : "SharedPausePending"), setting)
            : string.Format(localizer.T("LocalPauseSetting"), setting);
    }
}
