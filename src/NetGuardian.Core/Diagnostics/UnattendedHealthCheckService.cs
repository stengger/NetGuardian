using System.Text.RegularExpressions;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Settings;

namespace NetGuardian.Core.Diagnostics;

/// <summary>无人值守环境只读健康检查服务：严格区分交互用户与 SYSTEM 身份，返回可动态重本地化与结构化脱敏的体检报告。</summary>
public sealed class UnattendedHealthCheckService
{
    public const string DefaultTaskName = "NetGuardian";
    public static readonly string[] CriticalNetworkServices = ["WlanSvc", "Dhcp", "Dnscache", "netprofm", "NlaSvc"];
    private static readonly HashSet<string> OnDemandNetworkServices = new(["netprofm", "NlaSvc"], StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan HeartbeatStaleThreshold = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan HeartbeatFutureSkewThreshold = TimeSpan.FromMinutes(2);

    private readonly IUnattendedHealthEnvironment _env;
    private readonly Func<DateTimeOffset> _clock;

    public UnattendedHealthCheckService(IUnattendedHealthEnvironment? env = null, Func<DateTimeOffset>? clock = null)
    {
        _env = env ?? new WindowsUnattendedHealthEnvironment();
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public async Task<UnattendedHealthReport> RunAsync(
        AppSettings settings,
        Localizer? localizer = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = _clock();
        var isAdmin = _env.IsCurrentProcessAdministrator();
        var machineSettings = _env.ReadMachineSettings();
        var isMachineMode = machineSettings.FileExists;
        var machineHeartbeat = _env.ReadMachineGuardianStatus();

        var mainTaskFuture = _env.QueryScheduledTaskAsync(DefaultTaskName, cancellationToken);
        var watchdogTaskFuture = _env.QueryScheduledTaskAsync($"{DefaultTaskName}-Watchdog", cancellationToken);
        var powerFuture = _env.InspectPowerPolicyAsync(cancellationToken);
        var servicesFuture = _env.InspectServicesAsync(CriticalNetworkServices, cancellationToken);

        await Task.WhenAll(mainTaskFuture, watchdogTaskFuture, powerFuture, servicesFuture).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var heartbeatEval = EvaluateGuardianHeartbeat(now, isMachineMode, machineHeartbeat);
        var systemGuardianActive = heartbeatEval.Severity == HealthCheckSeverity.Healthy;

        var items = new List<UnattendedHealthItem>
        {
            EvaluateGuardianTasks(await mainTaskFuture, await watchdogTaskFuture),
            heartbeatEval,
            EvaluateWifiProfilesForSystem(settings, machineSettings, systemGuardianActive),
            EvaluatePowerAndSleep(await powerFuture),
            EvaluateCriticalServices(await servicesFuture),
            EvaluatePendingReboot(_env.InspectPendingReboot())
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
                SummaryParts: [Msg("HealthRemoteAppsNotConfigured")],
                Detail: "—",
                RecommendationRef: Msg("HealthRemoteAppsNotConfiguredRec")));
        }
        else
        {
            var snapshots = new List<RemoteAppCheckSnapshot>(enabledRemoteApps.Length);
            foreach (var app in enabledRemoteApps)
            {
                cancellationToken.ThrowIfCancellationRequested();
                snapshots.Add(await _env.InspectRemoteAppAsync(app, cancellationToken).ConfigureAwait(false));
            }
            items.Add(EvaluateRemoteApps(snapshots));
        }

        return new UnattendedHealthReport(now, isAdmin, isMachineMode, items);
    }

    private UnattendedHealthItem EvaluateGuardianTasks(
        ScheduledTaskInspection main,
        ScheduledTaskInspection watchdog)
    {
        if (!main.QuerySucceeded || !watchdog.QuerySucceeded)
        {
            return new UnattendedHealthItem(
                "guardian-tasks", "HealthCatGuardian", "HealthTitleGuardianTasks",
                HealthCheckSeverity.Unknown, HealthCheckIdentityScope.MachineOrSystem,
                [Msg("HealthTasksQueryFailed")],
                $"{main.TaskName}: {main.Error ?? "OK"} | {watchdog.TaskName}: {watchdog.Error ?? "OK"}",
                Msg("HealthTasksQueryFailedRec"));
        }

        if (!main.Exists && !watchdog.Exists)
        {
            return new UnattendedHealthItem(
                "guardian-tasks", "HealthCatGuardian", "HealthTitleGuardianTasks",
                HealthCheckSeverity.Warning, HealthCheckIdentityScope.MachineOrSystem,
                [Msg("HealthTasksNotRegistered")],
                "Not registered",
                Msg("HealthTasksNotRegisteredRec"));
        }

        var issues = new List<LocalizedMessageRef>();
        if (!main.Exists || !main.Enabled) issues.Add(Msg("HealthTaskMissingOrDisabled", main.TaskName));
        if (!watchdog.Exists || !watchdog.Enabled) issues.Add(Msg("HealthTaskMissingOrDisabled", watchdog.TaskName));

        if (main.Exists)
        {
            if (!_env.IsProtectedInstallPath(main.ExecutePath)
                || !string.Equals(Path.GetFileName(main.ExecutePath?.Trim().Trim('"')), "NetGuardian.Guardian.exe", StringComparison.OrdinalIgnoreCase))
            {
                issues.Add(Msg("HealthTaskUnprotectedPath"));
            }
            if (!IsSystemPrincipal(main.PrincipalUserId))
            {
                issues.Add(Msg("HealthTaskNonSystemPrincipal", main.PrincipalUserId ?? "-"));
            }
        }

        if (watchdog.Exists)
        {
            if (!IsSystemPrincipal(watchdog.PrincipalUserId))
            {
                issues.Add(Msg("HealthTaskNonSystemPrincipal", $"{watchdog.TaskName}: {watchdog.PrincipalUserId ?? "-"}"));
            }
            var watchdogScriptPath = ExtractQuotedPathFromArgs(watchdog.Arguments, "watch-netguardian.ps1");
            if (watchdogScriptPath is null || !_env.IsProtectedInstallPath(watchdogScriptPath))
            {
                issues.Add(Msg("HealthWatchdogUnprotectedPath"));
            }
        }

        var detail = $"{main.TaskName}={main.State ?? "-"} ({main.PrincipalUserId ?? "-"}), {watchdog.TaskName}={watchdog.State ?? "-"} ({watchdog.PrincipalUserId ?? "-"})";
        if (issues.Count > 0)
        {
            return new UnattendedHealthItem(
                "guardian-tasks", "HealthCatGuardian", "HealthTitleGuardianTasks",
                HealthCheckSeverity.Error, HealthCheckIdentityScope.MachineOrSystem,
                issues,
                detail,
                Msg("HealthTasksFixRec"));
        }

        return new UnattendedHealthItem(
            "guardian-tasks", "HealthCatGuardian", "HealthTitleGuardianTasks",
            HealthCheckSeverity.Healthy, HealthCheckIdentityScope.MachineOrSystem,
            [Msg("HealthTasksHealthy")],
            detail,
            Msg("NoActionNeeded"));
    }

    private UnattendedHealthItem EvaluateGuardianHeartbeat(
        DateTimeOffset now,
        bool isMachineMode,
        GuardianStatusReadResult read)
    {
        if (!read.FileExists)
        {
            return new UnattendedHealthItem(
                "guardian-heartbeat", "HealthCatGuardian", "HealthTitleGuardianHeartbeat",
                isMachineMode ? HealthCheckSeverity.Error : HealthCheckSeverity.Warning,
                HealthCheckIdentityScope.GuardianRuntimeStatus,
                [Msg("HealthHeartbeatMissing")],
                "ProgramData\\NetGuardian\\guardian-status.json not found",
                Msg("HealthHeartbeatMissingRec"));
        }

        if (read.Status is null)
        {
            return new UnattendedHealthItem(
                "guardian-heartbeat", "HealthCatGuardian", "HealthTitleGuardianHeartbeat",
                HealthCheckSeverity.Unknown,
                HealthCheckIdentityScope.GuardianRuntimeStatus,
                [Msg("HealthHeartbeatUnreadable")],
                read.Error ?? "Unreadable guardian-status.json",
                Msg("HealthHeartbeatMissingRec"));
        }

        var status = read.Status;
        var skew = status.HeartbeatAt - now;
        if (skew > HeartbeatFutureSkewThreshold)
        {
            return new UnattendedHealthItem(
                "guardian-heartbeat", "HealthCatGuardian", "HealthTitleGuardianHeartbeat",
                HealthCheckSeverity.Warning,
                HealthCheckIdentityScope.GuardianRuntimeStatus,
                [Msg("HealthHeartbeatFutureClock", ((int)skew.TotalSeconds).ToString())],
                $"PID={status.ProcessId}, Heartbeat={status.HeartbeatAt:O}",
                Msg("HealthHeartbeatStaleRec"));
        }

        var age = now - status.HeartbeatAt;
        var procState = _env.VerifyGuardianProcess(status.ProcessId, status.ProcessStartedAt);
        var detail = $"PID={status.ProcessId}, Verify={procState}, State={status.State}, Age={Math.Max(0, (int)age.TotalSeconds)}s";

        if (age > HeartbeatStaleThreshold || procState == ProcessVerificationState.NotRunningOrMismatch)
        {
            return new UnattendedHealthItem(
                "guardian-heartbeat", "HealthCatGuardian", "HealthTitleGuardianHeartbeat",
                HealthCheckSeverity.Error, HealthCheckIdentityScope.GuardianRuntimeStatus,
                [Msg("HealthHeartbeatStale", Math.Max(0, (int)age.TotalSeconds).ToString())],
                detail,
                Msg("HealthHeartbeatStaleRec"));
        }

        if (procState == ProcessVerificationState.Inconclusive)
        {
            return new UnattendedHealthItem(
                "guardian-heartbeat", "HealthCatGuardian", "HealthTitleGuardianHeartbeat",
                HealthCheckSeverity.Unknown, HealthCheckIdentityScope.GuardianRuntimeStatus,
                [Msg("HealthHeartbeatProcessUnverified", Math.Max(0, (int)age.TotalSeconds).ToString())],
                detail,
                Msg("HealthHeartbeatProcessUnverifiedRec"));
        }

        return new UnattendedHealthItem(
            "guardian-heartbeat", "HealthCatGuardian", "HealthTitleGuardianHeartbeat",
            HealthCheckSeverity.Healthy, HealthCheckIdentityScope.GuardianRuntimeStatus,
            [Msg("HealthHeartbeatHealthy", status.State)],
            detail,
            Msg("NoActionNeeded"));
    }

    private static UnattendedHealthItem EvaluateWifiProfilesForSystem(
        AppSettings desktopSettings,
        MachineSettingsReadResult machineSettings,
        bool systemGuardianVerifiedOnline)
    {
        var desktopReady = desktopSettings.Profiles.Count(p => p.Enabled && p.AutoConnect && p.CredentialSaved);
        var desktopTotal = desktopSettings.Profiles.Count;

        if (!machineSettings.FileExists)
        {
            var sev = desktopReady < 2 ? HealthCheckSeverity.Error : HealthCheckSeverity.Warning;
            var msg = desktopReady < 2
                ? Msg("HealthWifiInsufficient", desktopReady.ToString())
                : Msg("HealthWifiUserScopeOnly");
            var rec = desktopReady < 2
                ? Msg("HealthWifiInsufficientRec")
                : Msg("HealthWifiUserScopeOnlyRec");
            return new UnattendedHealthItem(
                "system-wifi", "HealthCatNetwork", "HealthTitleSystemWifi",
                sev, HealthCheckIdentityScope.CurrentUserSession,
                [msg],
                $"UserProfiles: ready={desktopReady}/{desktopTotal}",
                rec);
        }

        if (!machineSettings.ReadSucceeded || machineSettings.Settings is null)
        {
            return new UnattendedHealthItem(
                "system-wifi", "HealthCatNetwork", "HealthTitleSystemWifi",
                HealthCheckSeverity.Unknown, HealthCheckIdentityScope.CurrentUserSession,
                [Msg("HealthWifiMachineSettingsUnreadable")],
                machineSettings.Error ?? "Machine settings unreadable",
                Msg("HealthWifiSystemUnverifiedRec"));
        }

        var machineReady = machineSettings.Settings.Profiles.Count(p => p.Enabled && p.AutoConnect && p.CredentialSaved);
        var machineEnabled = machineSettings.Settings.Profiles.Count(p => p.Enabled && p.AutoConnect);
        var machineTotal = machineSettings.Settings.Profiles.Count;
        var detail = $"MachineProfiles: ready={machineReady}, enabled={machineEnabled}, total={machineTotal}; UserReady={desktopReady}";

        if (machineReady < 2)
        {
            return new UnattendedHealthItem(
                "system-wifi", "HealthCatNetwork", "HealthTitleSystemWifi",
                HealthCheckSeverity.Error, HealthCheckIdentityScope.MachineOrSystem,
                [Msg("HealthWifiInsufficient", machineReady.ToString())],
                detail,
                Msg("HealthWifiInsufficientRec"));
        }

        if (!systemGuardianVerifiedOnline)
        {
            return new UnattendedHealthItem(
                "system-wifi", "HealthCatNetwork", "HealthTitleSystemWifi",
                HealthCheckSeverity.Unknown, HealthCheckIdentityScope.CurrentUserSession,
                [Msg("HealthWifiSystemUnverified")],
                detail,
                Msg("HealthWifiSystemUnverifiedRec"));
        }

        return new UnattendedHealthItem(
            "system-wifi", "HealthCatNetwork", "HealthTitleSystemWifi",
            HealthCheckSeverity.Healthy, HealthCheckIdentityScope.MachineOrSystem,
            [Msg("HealthWifiReady", machineReady.ToString())],
            detail,
            Msg("NoActionNeeded"));
    }

    private static UnattendedHealthItem EvaluatePowerAndSleep(PowerPolicySnapshot power)
    {
        if (!power.AnySucceeded)
        {
            return new UnattendedHealthItem(
                "power-policy", "HealthCatSystem", "HealthTitlePowerPolicy",
                HealthCheckSeverity.Unknown, HealthCheckIdentityScope.MachineOrSystem,
                [Msg("HealthPowerQueryFailed")],
                power.Error ?? "-",
                Msg("HealthPowerQueryFailedRec"));
        }

        var warnings = new List<LocalizedMessageRef>();
        if (power.AcSleepQuerySucceeded && power.AcSleepTimeoutSeconds is > 0)
        {
            warnings.Add(Msg("HealthPowerAcSleepEnabled", Math.Max(1, power.AcSleepTimeoutSeconds.Value / 60).ToString()));
        }
        if (power.WifiPowerQuerySucceeded && power.AcWifiPowerSavingMode is >= 2)
        {
            warnings.Add(Msg("HealthPowerWifiSavingAggressive", power.AcWifiPowerSavingMode.Value.ToString()));
        }
        if (power.NicPowerOffQuerySucceeded && power.WifiAllowPowerOffToSavePower == true)
        {
            warnings.Add(Msg("HealthPowerNicCanTurnOff"));
        }

        var missing = new List<string>();
        if (!power.AcSleepQuerySucceeded) missing.Add("AC Sleep");
        if (!power.WifiPowerQuerySucceeded) missing.Add("Wi-Fi PowerMode");
        if (!power.NicPowerOffQuerySucceeded) missing.Add("NIC PnPCapabilities");

        var detail = $"AC Sleep={(power.AcSleepQuerySucceeded ? power.AcSleepTimeoutSeconds?.ToString() + "s" : "Unknown")}, "
            + $"Wi-Fi PowerMode={(power.WifiPowerQuerySucceeded ? power.AcWifiPowerSavingMode?.ToString() : "Unknown")}, "
            + $"AllowNicOff={(power.NicPowerOffQuerySucceeded ? power.WifiAllowPowerOffToSavePower?.ToString() : "Unknown")}";

        if (warnings.Count > 0)
        {
            if (missing.Count > 0)
            {
                warnings.Add(Msg("HealthPowerPartialUnknown", string.Join(", ", missing)));
            }
            return new UnattendedHealthItem(
                "power-policy", "HealthCatSystem", "HealthTitlePowerPolicy",
                HealthCheckSeverity.Warning, HealthCheckIdentityScope.MachineOrSystem,
                warnings,
                detail,
                Msg("HealthPowerFixRec"));
        }

        if (missing.Count > 0)
        {
            return new UnattendedHealthItem(
                "power-policy", "HealthCatSystem", "HealthTitlePowerPolicy",
                HealthCheckSeverity.Unknown, HealthCheckIdentityScope.MachineOrSystem,
                [Msg("HealthPowerPartialUnknown", string.Join(", ", missing))],
                detail,
                Msg("HealthPowerQueryFailedRec"));
        }

        return new UnattendedHealthItem(
            "power-policy", "HealthCatSystem", "HealthTitlePowerPolicy",
            HealthCheckSeverity.Healthy, HealthCheckIdentityScope.MachineOrSystem,
            [Msg("HealthPowerHealthy")],
            detail,
            Msg("NoActionNeeded"));
    }

    private static UnattendedHealthItem EvaluateCriticalServices(IReadOnlyList<WindowsServiceSnapshot> services)
    {
        if (services.Count == 0 || services.Any(s => !s.QuerySucceeded))
        {
            return new UnattendedHealthItem(
                "critical-services", "HealthCatNetwork", "HealthTitleCriticalServices",
                HealthCheckSeverity.Unknown, HealthCheckIdentityScope.MachineOrSystem,
                [Msg("HealthServicesQueryFailed")],
                services.FirstOrDefault(s => !s.QuerySucceeded)?.Error ?? "-",
                Msg("HealthServicesQueryFailedRec"));
        }

        var bad = services.Where(s =>
        {
            var isDisabled = string.Equals(s.StartMode, "Disabled", StringComparison.OrdinalIgnoreCase);
            if (OnDemandNetworkServices.Contains(s.ServiceName))
            {
                // Windows 11 起 NlaSvc 默认改为手动且按需启动（核心职责由 netprofm 承载），仅在被显式禁用时判定异常。
                return isDisabled || (!s.Exists && string.Equals(s.ServiceName, "netprofm", StringComparison.OrdinalIgnoreCase));
            }
            return !s.Exists
                || !string.Equals(s.State, "Running", StringComparison.OrdinalIgnoreCase)
                || isDisabled;
        }).ToArray();

        var detail = string.Join(" | ", services.Select(s => $"{s.ServiceName}:{s.State ?? "Missing"}({s.StartMode ?? "-"})"));
        if (bad.Length > 0)
        {
            var names = string.Join(", ", bad.Select(s => s.ServiceName));
            return new UnattendedHealthItem(
                "critical-services", "HealthCatNetwork", "HealthTitleCriticalServices",
                HealthCheckSeverity.Error, HealthCheckIdentityScope.MachineOrSystem,
                [Msg("HealthServicesAbnormal", names)],
                detail,
                Msg("HealthServicesAbnormalRec"));
        }

        return new UnattendedHealthItem(
            "critical-services", "HealthCatNetwork", "HealthTitleCriticalServices",
            HealthCheckSeverity.Healthy, HealthCheckIdentityScope.MachineOrSystem,
            [Msg("HealthServicesHealthy")],
            detail,
            Msg("NoActionNeeded"));
    }

    private static UnattendedHealthItem EvaluatePendingReboot(PendingRebootSnapshot reboot)
    {
        if (!reboot.QuerySucceeded)
        {
            return new UnattendedHealthItem(
                "pending-reboot", "HealthCatSystem", "HealthTitlePendingReboot",
                HealthCheckSeverity.Unknown, HealthCheckIdentityScope.MachineOrSystem,
                [Msg("HealthRebootQueryFailed")],
                reboot.Error ?? "-",
                Msg("NoActionNeeded"));
        }

        if (reboot.HasPendingReboot)
        {
            var flags = new List<string>();
            if (reboot.WindowsUpdateRebootRequired) flags.Add("WindowsUpdate");
            if (reboot.ComponentServicingRebootPending) flags.Add("CBS");
            return new UnattendedHealthItem(
                "pending-reboot", "HealthCatSystem", "HealthTitlePendingReboot",
                HealthCheckSeverity.Warning, HealthCheckIdentityScope.MachineOrSystem,
                [Msg("HealthRebootPending")],
                string.Join(", ", flags),
                Msg("HealthRebootPendingRec"));
        }

        return new UnattendedHealthItem(
            "pending-reboot", "HealthCatSystem", "HealthTitlePendingReboot",
            HealthCheckSeverity.Healthy, HealthCheckIdentityScope.MachineOrSystem,
            [Msg("HealthRebootNone")],
            "WindowsUpdate=No, CBS=No",
            Msg("NoActionNeeded"));
    }

    private static UnattendedHealthItem EvaluateRemoteApps(IReadOnlyList<RemoteAppCheckSnapshot> snapshots)
    {
        var serviceReadyNames = new List<string>();
        var serviceReadyRedacted = new List<string>();
        var logonOnlyNames = new List<string>();
        var logonOnlyRedacted = new List<string>();
        var notReadyNames = new List<string>();
        var notReadyRedacted = new List<string>();
        var details = new List<string>();
        var customIndex = 0;

        foreach (var snap in snapshots)
        {
            var safeAlias = RemoteAppPresets.IsPresetId(snap.App.Id)
                ? snap.App.DisplayName
                : $"CustomApp-{++customIndex:D2}";

            var svcAuto = snap.Service is { QuerySucceeded: true, Exists: true }
                && string.Equals(snap.Service.StartMode, "Auto", StringComparison.OrdinalIgnoreCase);
            var svcRunning = snap.Service is { QuerySucceeded: true, Exists: true }
                && string.Equals(snap.Service.State, "Running", StringComparison.OrdinalIgnoreCase);

            if (svcAuto && svcRunning)
            {
                serviceReadyNames.Add(snap.App.DisplayName);
                serviceReadyRedacted.Add(safeAlias);
            }
            else if (snap.HasRunKeyAutoStart || snap.ProcessRunning)
            {
                logonOnlyNames.Add(snap.App.DisplayName);
                logonOnlyRedacted.Add(safeAlias);
            }
            else
            {
                notReadyNames.Add(snap.App.DisplayName);
                notReadyRedacted.Add(safeAlias);
            }

            var svcText = snap.Service is null ? "-" : $"{snap.Service.State ?? "Missing"}/{snap.Service.StartMode ?? "-"}";
            details.Add($"{snap.App.DisplayName}: svc={svcText}, proc={(snap.ProcessRunning ? "Up" : "Down")}, runKey={(snap.HasRunKeyAutoStart ? "Yes" : "No")}");
        }

        var summary = new List<LocalizedMessageRef>();
        var redacted = new List<LocalizedMessageRef>();
        if (notReadyNames.Count > 0)
        {
            summary.Add(Msg("HealthRemoteAppsWarning", string.Join(", ", notReadyNames)));
            redacted.Add(Msg("HealthRemoteAppsWarning", string.Join(", ", notReadyRedacted)));
        }
        if (logonOnlyNames.Count > 0)
        {
            summary.Add(Msg("HealthRemoteAppsLogonOnly", string.Join(", ", logonOnlyNames)));
            redacted.Add(Msg("HealthRemoteAppsLogonOnly", string.Join(", ", logonOnlyRedacted)));
        }

        if (summary.Count > 0)
        {
            return new UnattendedHealthItem(
                "remote-apps", "HealthCatRemoteApps", "HealthTitleRemoteApps",
                HealthCheckSeverity.Warning,
                notReadyNames.Count > 0 ? HealthCheckIdentityScope.MachineOrSystem : HealthCheckIdentityScope.CurrentUserSession,
                summary,
                string.Join(" | ", details),
                Msg("HealthRemoteAppsWarningRec"),
                redacted);
        }

        return new UnattendedHealthItem(
            "remote-apps", "HealthCatRemoteApps", "HealthTitleRemoteApps",
            HealthCheckSeverity.Healthy, HealthCheckIdentityScope.MachineOrSystem,
            [Msg("HealthRemoteAppsHealthy", string.Join(", ", serviceReadyNames))],
            string.Join(" | ", details),
            Msg("NoActionNeeded"),
            [Msg("HealthRemoteAppsHealthy", string.Join(", ", serviceReadyRedacted))]);
    }

    private static bool IsSystemPrincipal(string? principal) =>
        string.Equals(principal, "SYSTEM", StringComparison.OrdinalIgnoreCase)
        || (principal?.EndsWith("\\SYSTEM", StringComparison.OrdinalIgnoreCase) ?? false);

    internal static string? ExtractQuotedPathFromArgs(string? args, string expectedFileName)
    {
        if (string.IsNullOrWhiteSpace(args)) return null;
        foreach (Match match in Regex.Matches(args, "\"([^\"]+)\"|([^\\s]+)"))
        {
            var token = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
            if (token.EndsWith(expectedFileName, StringComparison.OrdinalIgnoreCase))
            {
                return token;
            }
        }
        return null;
    }

    private static LocalizedMessageRef Msg(string key, params string[] args) =>
        new(key, args.Length == 0 ? null : args);
}
