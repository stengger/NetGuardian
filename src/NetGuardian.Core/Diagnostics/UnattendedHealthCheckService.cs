using NetGuardian.Core.Localization;
using NetGuardian.Core.Settings;

namespace NetGuardian.Core.Diagnostics;

/// <summary>无人值守环境只读健康检查服务：评估电源/睡眠、关键服务、Guardian 任务与心跳、SYSTEM Wi-Fi 可用性、待重启更新及可选远控软件。</summary>
public sealed class UnattendedHealthCheckService
{
    public const string DefaultTaskName = "NetGuardian";
    public static readonly string[] CriticalNetworkServices = ["WlanSvc", "Dhcp", "Dnscache", "NlaSvc"];
    private static readonly TimeSpan HeartbeatStaleThreshold = TimeSpan.FromMinutes(3);

    private readonly IUnattendedHealthEnvironment _env;
    private readonly Func<DateTimeOffset> _clock;

    public UnattendedHealthCheckService(IUnattendedHealthEnvironment? env = null, Func<DateTimeOffset>? clock = null)
    {
        _env = env ?? new WindowsUnattendedHealthEnvironment();
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public async Task<UnattendedHealthReport> RunAsync(
        AppSettings settings,
        Localizer localizer,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = _clock();
        var isAdmin = _env.IsCurrentProcessAdministrator();
        var isMachineMode = _env.IsMachineConfigPresent();

        var mainTaskFuture = _env.QueryScheduledTaskAsync(DefaultTaskName, cancellationToken);
        var watchdogTaskFuture = _env.QueryScheduledTaskAsync($"{DefaultTaskName}-Watchdog", cancellationToken);
        var powerFuture = _env.InspectPowerPolicyAsync(cancellationToken);
        var servicesFuture = _env.InspectServicesAsync(CriticalNetworkServices, cancellationToken);

        await Task.WhenAll(mainTaskFuture, watchdogTaskFuture, powerFuture, servicesFuture).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var items = new List<UnattendedHealthItem>
        {
            EvaluateGuardianTasks(await mainTaskFuture, await watchdogTaskFuture, localizer),
            EvaluateGuardianHeartbeat(now, isMachineMode, localizer),
            EvaluateWifiProfilesForSystem(settings, isMachineMode, isAdmin, localizer),
            EvaluatePowerAndSleep(await powerFuture, localizer),
            EvaluateCriticalServices(await servicesFuture, localizer),
            EvaluatePendingReboot(_env.InspectPendingReboot(), localizer)
        };

        var enabledRemoteApps = (settings.WatchedRemoteApps ?? []).Where(app => app.Enabled).ToArray();
        if (enabledRemoteApps.Length == 0)
        {
            items.Add(new UnattendedHealthItem(
                Id: "remote-apps",
                CategoryKey: "HealthCatRemoteApps",
                TitleKey: "HealthTitleRemoteApps",
                Severity: HealthCheckSeverity.Unknown,
                IdentityScope: HealthCheckIdentityScope.CurrentUserSession,
                Summary: localizer.T("HealthRemoteAppsNotConfigured"),
                Detail: localizer.T("HealthRemoteAppsNotConfiguredDetail"),
                Recommendation: localizer.T("HealthRemoteAppsNotConfiguredRec")));
        }
        else
        {
            var snapshots = new List<RemoteAppCheckSnapshot>(enabledRemoteApps.Length);
            foreach (var app in enabledRemoteApps)
            {
                cancellationToken.ThrowIfCancellationRequested();
                snapshots.Add(await _env.InspectRemoteAppAsync(app, cancellationToken).ConfigureAwait(false));
            }
            items.Add(EvaluateRemoteApps(snapshots, localizer));
        }

        return new UnattendedHealthReport(now, isAdmin, isMachineMode, items);
    }

    private UnattendedHealthItem EvaluateGuardianTasks(
        ScheduledTaskInspection main,
        ScheduledTaskInspection watchdog,
        Localizer l)
    {
        if (!main.QuerySucceeded || !watchdog.QuerySucceeded)
        {
            return new UnattendedHealthItem(
                "guardian-tasks", "HealthCatGuardian", "HealthTitleGuardianTasks",
                HealthCheckSeverity.Unknown, HealthCheckIdentityScope.MachineOrSystem,
                l.T("HealthTasksQueryFailed"),
                $"{main.TaskName}: {main.Error ?? "OK"} | {watchdog.TaskName}: {watchdog.Error ?? "OK"}",
                l.T("HealthTasksQueryFailedRec"));
        }

        if (!main.Exists && !watchdog.Exists)
        {
            return new UnattendedHealthItem(
                "guardian-tasks", "HealthCatGuardian", "HealthTitleGuardianTasks",
                HealthCheckSeverity.Warning, HealthCheckIdentityScope.MachineOrSystem,
                l.T("HealthTasksNotRegistered"),
                l.T("HealthTasksNotRegisteredDetail"),
                l.T("HealthTasksNotRegisteredRec"));
        }

        var issues = new List<string>();
        if (!main.Exists || !main.Enabled) issues.Add(string.Format(l.T("HealthTaskMissingOrDisabled"), main.TaskName));
        if (!watchdog.Exists || !watchdog.Enabled) issues.Add(string.Format(l.T("HealthTaskMissingOrDisabled"), watchdog.TaskName));
        if (main.Exists && !_env.IsProtectedInstallPath(main.ExecutePath))
            issues.Add(l.T("HealthTaskUnprotectedPath"));
        if (main.Exists && !string.Equals(main.PrincipalUserId, "SYSTEM", StringComparison.OrdinalIgnoreCase)
            && !(main.PrincipalUserId?.EndsWith("\\SYSTEM", StringComparison.OrdinalIgnoreCase) ?? false))
            issues.Add(string.Format(l.T("HealthTaskNonSystemPrincipal"), main.PrincipalUserId ?? "-"));

        var detail = $"{main.TaskName}={main.State ?? "-"} ({main.PrincipalUserId ?? "-"}), {watchdog.TaskName}={watchdog.State ?? "-"}";
        if (issues.Count > 0)
        {
            return new UnattendedHealthItem(
                "guardian-tasks", "HealthCatGuardian", "HealthTitleGuardianTasks",
                HealthCheckSeverity.Error, HealthCheckIdentityScope.MachineOrSystem,
                string.Join("；", issues),
                detail,
                l.T("HealthTasksFixRec"));
        }

        return new UnattendedHealthItem(
            "guardian-tasks", "HealthCatGuardian", "HealthTitleGuardianTasks",
            HealthCheckSeverity.Healthy, HealthCheckIdentityScope.MachineOrSystem,
            l.T("HealthTasksHealthy"),
            detail,
            l.T("NoActionNeeded"));
    }

    private UnattendedHealthItem EvaluateGuardianHeartbeat(DateTimeOffset now, bool isMachineMode, Localizer l)
    {
        var status = _env.ReadGuardianStatus();
        if (status is null)
        {
            return new UnattendedHealthItem(
                "guardian-heartbeat", "HealthCatGuardian", "HealthTitleGuardianHeartbeat",
                isMachineMode ? HealthCheckSeverity.Error : HealthCheckSeverity.Warning,
                HealthCheckIdentityScope.GuardianRuntimeStatus,
                l.T("HealthHeartbeatMissing"),
                l.T("HealthHeartbeatMissingDetail"),
                l.T("HealthHeartbeatMissingRec"));
        }

        var age = now - status.HeartbeatAt;
        var alive = _env.IsProcessRunning(status.ProcessId);
        var detail = $"PID={status.ProcessId}, State={status.State}, Heartbeat={status.HeartbeatAt.ToLocalTime():HH:mm:ss} ({Math.Max(0, (int)age.TotalSeconds)}s)";

        if (!alive || age > HeartbeatStaleThreshold)
        {
            return new UnattendedHealthItem(
                "guardian-heartbeat", "HealthCatGuardian", "HealthTitleGuardianHeartbeat",
                HealthCheckSeverity.Error, HealthCheckIdentityScope.GuardianRuntimeStatus,
                string.Format(l.T("HealthHeartbeatStale"), Math.Max(0, (int)age.TotalSeconds)),
                detail,
                l.T("HealthHeartbeatStaleRec"));
        }

        return new UnattendedHealthItem(
            "guardian-heartbeat", "HealthCatGuardian", "HealthTitleGuardianHeartbeat",
            HealthCheckSeverity.Healthy, HealthCheckIdentityScope.GuardianRuntimeStatus,
            string.Format(l.T("HealthHeartbeatHealthy"), status.State),
            detail,
            l.T("NoActionNeeded"));
    }

    private UnattendedHealthItem EvaluateWifiProfilesForSystem(AppSettings settings, bool isMachineMode, bool isAdmin, Localizer l)
    {
        var readyCount = settings.Profiles.Count(profile => profile.Enabled && profile.AutoConnect && profile.CredentialSaved);
        var enabledCount = settings.Profiles.Count(profile => profile.Enabled && profile.AutoConnect);
        var detail = string.Format(l.T("HealthWifiCountDetail"), readyCount, enabledCount, settings.Profiles.Count);

        if (readyCount < 2)
        {
            return new UnattendedHealthItem(
                "system-wifi", "HealthCatNetwork", "HealthTitleSystemWifi",
                HealthCheckSeverity.Error,
                isMachineMode ? HealthCheckIdentityScope.MachineOrSystem : HealthCheckIdentityScope.CurrentUserSession,
                string.Format(l.T("HealthWifiInsufficient"), readyCount),
                detail,
                l.T("HealthWifiInsufficientRec"));
        }

        if (!isMachineMode)
        {
            return new UnattendedHealthItem(
                "system-wifi", "HealthCatNetwork", "HealthTitleSystemWifi",
                HealthCheckSeverity.Warning, HealthCheckIdentityScope.CurrentUserSession,
                l.T("HealthWifiUserScopeOnly"),
                detail,
                l.T("HealthWifiUserScopeOnlyRec"));
        }

        var guardianStatus = _env.ReadGuardianStatus();
        if (guardianStatus is null && !isAdmin)
        {
            return new UnattendedHealthItem(
                "system-wifi", "HealthCatNetwork", "HealthTitleSystemWifi",
                HealthCheckSeverity.Unknown, HealthCheckIdentityScope.CurrentUserSession,
                l.T("HealthWifiSystemUnverified"),
                detail,
                l.T("HealthWifiSystemUnverifiedRec"));
        }

        return new UnattendedHealthItem(
            "system-wifi", "HealthCatNetwork", "HealthTitleSystemWifi",
            HealthCheckSeverity.Healthy, HealthCheckIdentityScope.MachineOrSystem,
            string.Format(l.T("HealthWifiReady"), readyCount),
            detail,
            l.T("NoActionNeeded"));
    }

    private UnattendedHealthItem EvaluatePowerAndSleep(PowerPolicySnapshot power, Localizer l)
    {
        if (!power.QuerySucceeded)
        {
            return new UnattendedHealthItem(
                "power-policy", "HealthCatSystem", "HealthTitlePowerPolicy",
                HealthCheckSeverity.Unknown, HealthCheckIdentityScope.MachineOrSystem,
                l.T("HealthPowerQueryFailed"),
                power.Error ?? "-",
                l.T("HealthPowerQueryFailedRec"));
        }

        var warnings = new List<string>();
        if (power.AcSleepTimeoutSeconds is > 0)
        {
            warnings.Add(string.Format(l.T("HealthPowerAcSleepEnabled"), Math.Max(1, power.AcSleepTimeoutSeconds.Value / 60)));
        }
        if (power.AcWifiPowerSavingMode is >= 2)
        {
            warnings.Add(string.Format(l.T("HealthPowerWifiSavingAggressive"), power.AcWifiPowerSavingMode.Value));
        }
        if (power.WifiAllowPowerOffToSavePower == true)
        {
            warnings.Add(l.T("HealthPowerNicCanTurnOff"));
        }

        var sleepText = power.AcSleepTimeoutSeconds switch
        {
            null => "-",
            0 => l.T("HealthPowerNever"),
            int s => $"{s}s"
        };
        var detail = $"AC Sleep={sleepText}, Wi-Fi PowerMode={power.AcWifiPowerSavingMode?.ToString() ?? "-"}, AllowNicOff={power.WifiAllowPowerOffToSavePower?.ToString() ?? "-"}";

        if (warnings.Count > 0)
        {
            return new UnattendedHealthItem(
                "power-policy", "HealthCatSystem", "HealthTitlePowerPolicy",
                HealthCheckSeverity.Warning, HealthCheckIdentityScope.MachineOrSystem,
                string.Join("；", warnings),
                detail,
                l.T("HealthPowerFixRec"));
        }

        return new UnattendedHealthItem(
            "power-policy", "HealthCatSystem", "HealthTitlePowerPolicy",
            HealthCheckSeverity.Healthy, HealthCheckIdentityScope.MachineOrSystem,
            l.T("HealthPowerHealthy"),
            detail,
            l.T("NoActionNeeded"));
    }

    private UnattendedHealthItem EvaluateCriticalServices(IReadOnlyList<WindowsServiceSnapshot> services, Localizer l)
    {
        if (services.Count == 0 || services.All(s => !s.QuerySucceeded))
        {
            return new UnattendedHealthItem(
                "critical-services", "HealthCatNetwork", "HealthTitleCriticalServices",
                HealthCheckSeverity.Unknown, HealthCheckIdentityScope.MachineOrSystem,
                l.T("HealthServicesQueryFailed"),
                services.FirstOrDefault()?.Error ?? "-",
                l.T("HealthServicesQueryFailedRec"));
        }

        var bad = services.Where(s =>
            !s.Exists
            || !string.Equals(s.State, "Running", StringComparison.OrdinalIgnoreCase)
            || string.Equals(s.StartMode, "Disabled", StringComparison.OrdinalIgnoreCase)).ToArray();

        var detail = string.Join(" | ", services.Select(s => $"{s.ServiceName}:{s.State ?? "Missing"}({s.StartMode ?? "-"})"));
        if (bad.Length > 0)
        {
            var names = string.Join(", ", bad.Select(s => s.ServiceName));
            return new UnattendedHealthItem(
                "critical-services", "HealthCatNetwork", "HealthTitleCriticalServices",
                HealthCheckSeverity.Error, HealthCheckIdentityScope.MachineOrSystem,
                string.Format(l.T("HealthServicesAbnormal"), names),
                detail,
                l.T("HealthServicesAbnormalRec"));
        }

        return new UnattendedHealthItem(
            "critical-services", "HealthCatNetwork", "HealthTitleCriticalServices",
            HealthCheckSeverity.Healthy, HealthCheckIdentityScope.MachineOrSystem,
            l.T("HealthServicesHealthy"),
            detail,
            l.T("NoActionNeeded"));
    }

    private UnattendedHealthItem EvaluatePendingReboot(PendingRebootSnapshot reboot, Localizer l)
    {
        if (!reboot.QuerySucceeded)
        {
            return new UnattendedHealthItem(
                "pending-reboot", "HealthCatSystem", "HealthTitlePendingReboot",
                HealthCheckSeverity.Unknown, HealthCheckIdentityScope.MachineOrSystem,
                l.T("HealthRebootQueryFailed"),
                reboot.Error ?? "-",
                l.T("NoActionNeeded"));
        }

        if (reboot.HasPendingReboot)
        {
            var flags = new List<string>();
            if (reboot.WindowsUpdateRebootRequired) flags.Add("WindowsUpdate");
            if (reboot.ComponentServicingRebootPending) flags.Add("CBS");
            return new UnattendedHealthItem(
                "pending-reboot", "HealthCatSystem", "HealthTitlePendingReboot",
                HealthCheckSeverity.Warning, HealthCheckIdentityScope.MachineOrSystem,
                l.T("HealthRebootPending"),
                string.Join(", ", flags),
                l.T("HealthRebootPendingRec"));
        }

        return new UnattendedHealthItem(
            "pending-reboot", "HealthCatSystem", "HealthTitlePendingReboot",
            HealthCheckSeverity.Healthy, HealthCheckIdentityScope.MachineOrSystem,
            l.T("HealthRebootNone"),
            l.T("HealthRebootNoneDetail"),
            l.T("NoActionNeeded"));
    }

    private UnattendedHealthItem EvaluateRemoteApps(IReadOnlyList<RemoteAppCheckSnapshot> snapshots, Localizer l)
    {
        var readyNames = new List<string>();
        var warnNames = new List<string>();
        var details = new List<string>();

        foreach (var snap in snapshots)
        {
            var svcAuto = snap.Service is { Exists: true }
                && string.Equals(snap.Service.StartMode, "Auto", StringComparison.OrdinalIgnoreCase);
            var svcRunning = snap.Service is { Exists: true }
                && string.Equals(snap.Service.State, "Running", StringComparison.OrdinalIgnoreCase);

            var ready = (svcAuto && svcRunning) || (snap.HasRunKeyAutoStart && snap.ProcessRunning);
            if (ready) readyNames.Add(snap.App.DisplayName);
            else warnNames.Add(snap.App.DisplayName);

            var svcText = snap.Service is null ? "-" : $"{snap.Service.State ?? "Missing"}/{snap.Service.StartMode ?? "-"}";
            details.Add($"{snap.App.DisplayName}: svc={svcText}, proc={(snap.ProcessRunning ? "Up" : "Down")}, runKey={(snap.HasRunKeyAutoStart ? "Yes" : "No")}");
        }

        if (warnNames.Count > 0)
        {
            return new UnattendedHealthItem(
                "remote-apps", "HealthCatRemoteApps", "HealthTitleRemoteApps",
                HealthCheckSeverity.Warning, HealthCheckIdentityScope.MachineOrSystem,
                string.Format(l.T("HealthRemoteAppsWarning"), string.Join(", ", warnNames)),
                string.Join(" | ", details),
                l.T("HealthRemoteAppsWarningRec"));
        }

        return new UnattendedHealthItem(
            "remote-apps", "HealthCatRemoteApps", "HealthTitleRemoteApps",
            HealthCheckSeverity.Healthy, HealthCheckIdentityScope.MachineOrSystem,
            string.Format(l.T("HealthRemoteAppsHealthy"), string.Join(", ", readyNames)),
            string.Join(" | ", details),
            l.T("NoActionNeeded"));
    }
}
