using NetGuardian.Core.Localization;
using NetGuardian.Core.Runtime;
using NetGuardian.Core.Settings;

namespace NetGuardian.Core.Diagnostics;

public enum HealthCheckSeverity
{
    Healthy,
    Warning,
    Error,
    Unknown
}

public enum HealthCheckIdentityScope
{
    CurrentUserSession,
    MachineOrSystem,
    GuardianRuntimeStatus
}

public enum ProcessVerificationState
{
    Verified,
    NotRunningOrMismatch,
    Inconclusive
}

public sealed record LocalizedMessageRef(string Key, IReadOnlyList<string>? Args = null)
{
    public string Format(Localizer localizer)
    {
        var template = localizer.T(Key);
        if (Args is null || Args.Count == 0) return template;
        try
        {
            return string.Format(template, Args.Cast<object>().ToArray());
        }
        catch (FormatException)
        {
            return template;
        }
    }
}

public sealed record UnattendedHealthItem(
    string Id,
    string CategoryKey,
    string TitleKey,
    HealthCheckSeverity Severity,
    HealthCheckIdentityScope IdentityScope,
    IReadOnlyList<LocalizedMessageRef> SummaryParts,
    string Detail,
    LocalizedMessageRef RecommendationRef,
    IReadOnlyList<LocalizedMessageRef>? RedactedSummaryParts = null)
{
    public string FormatSummary(Localizer localizer) => FormatParts(localizer, SummaryParts);

    public string FormatRedactedSummary(Localizer localizer) => FormatParts(localizer, RedactedSummaryParts ?? SummaryParts);

    private static string FormatParts(Localizer localizer, IEnumerable<LocalizedMessageRef> parts) =>
        string.Join(localizer.Language == "en-US" ? " · " : "；", parts.Select(part => part.Format(localizer)));

    public string FormatRecommendation(Localizer localizer) =>
        RecommendationRef.Format(localizer);
}

public sealed record UnattendedHealthReport(
    DateTimeOffset CheckedAtUtc,
    bool IsCurrentProcessAdmin,
    bool IsMachineMode,
    IReadOnlyList<UnattendedHealthItem> Items)
{
    public int HealthyCount => Items.Count(item => item.Severity == HealthCheckSeverity.Healthy);
    public int WarningCount => Items.Count(item => item.Severity == HealthCheckSeverity.Warning);
    public int ErrorCount => Items.Count(item => item.Severity == HealthCheckSeverity.Error);
    public int UnknownCount => Items.Count(item => item.Severity == HealthCheckSeverity.Unknown);
}

public sealed record ScheduledTaskInspection(
    string TaskName,
    bool QuerySucceeded,
    bool Exists,
    bool Enabled,
    string? State,
    string? ExecutePath,
    string? Arguments,
    string? PrincipalUserId,
    string? Error = null);

public sealed record GuardianStatusReadResult(
    GuardianStatus? Status,
    bool FromMachineDirectory,
    bool FileExists,
    string? Error = null);

public sealed record MachineSettingsReadResult(
    bool FileExists,
    bool ReadSucceeded,
    AppSettings? Settings,
    string? Error = null);

public sealed record WindowsServiceSnapshot(
    string ServiceName,
    bool QuerySucceeded,
    bool Exists,
    string? State,
    string? StartMode,
    string? Error = null);

public sealed record PowerPolicySnapshot(
    bool AcSleepQuerySucceeded,
    int? AcSleepTimeoutSeconds,
    bool WifiPowerQuerySucceeded,
    int? AcWifiPowerSavingMode,
    bool NicPowerOffQuerySucceeded,
    bool? WifiAllowPowerOffToSavePower,
    string? MatchedWifiAdapter = null,
    string? Error = null)
{
    public bool AnySucceeded => AcSleepQuerySucceeded || WifiPowerQuerySucceeded || NicPowerOffQuerySucceeded;
    public bool AllSucceeded => AcSleepQuerySucceeded && WifiPowerQuerySucceeded && NicPowerOffQuerySucceeded;
}

public sealed record PendingRebootSnapshot(
    bool QuerySucceeded,
    bool WindowsUpdateRebootRequired,
    bool ComponentServicingRebootPending,
    string? Error = null)
{
    public bool HasPendingReboot => WindowsUpdateRebootRequired || ComponentServicingRebootPending;
}

public sealed record RemoteAppCheckSnapshot(
    WatchedRemoteAppConfig App,
    WindowsServiceSnapshot? Service,
    bool ProcessRunning,
    bool HasRunKeyAutoStart);

public interface IUnattendedHealthEnvironment
{
    bool IsCurrentProcessAdministrator();
    MachineSettingsReadResult ReadMachineSettings();
    bool IsProtectedInstallPath(string? executePath);
    Task<ScheduledTaskInspection> QueryScheduledTaskAsync(string taskName, CancellationToken cancellationToken);
    GuardianStatusReadResult ReadMachineGuardianStatus();
    ProcessVerificationState VerifyGuardianProcess(int processId, DateTimeOffset expectedStartedAt);
    Task<PowerPolicySnapshot> InspectPowerPolicyAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<WindowsServiceSnapshot>> InspectServicesAsync(IReadOnlyList<string> serviceNames, CancellationToken cancellationToken);
    PendingRebootSnapshot InspectPendingReboot();
    Task<RemoteAppCheckSnapshot> InspectRemoteAppAsync(WatchedRemoteAppConfig app, CancellationToken cancellationToken);
}

public static class RemoteAppPresets
{
    public static IReadOnlyList<WatchedRemoteAppConfig> All { get; } =
    [
        new WatchedRemoteAppConfig { Id = "rustdesk", DisplayName = "RustDesk", ServiceName = "RustDesk", ProcessName = "rustdesk", Enabled = true },
        new WatchedRemoteAppConfig { Id = "todesk", DisplayName = "ToDesk", ServiceName = "ToDesk_Service", ProcessName = "ToDesk", Enabled = true },
        new WatchedRemoteAppConfig { Id = "sunlogin", DisplayName = "向日葵 / Sunlogin", ServiceName = "SunloginService", ProcessName = "SunloginClient", Enabled = true },
        new WatchedRemoteAppConfig { Id = "tailscale", DisplayName = "Tailscale", ServiceName = "Tailscale", ProcessName = "tailscaled", Enabled = true },
        new WatchedRemoteAppConfig { Id = "zerotier", DisplayName = "ZeroTier", ServiceName = "ZeroTierOneService", ProcessName = "zerotier-one_x64", Enabled = true },
        new WatchedRemoteAppConfig { Id = "sshd", DisplayName = "OpenSSH Server (sshd)", ServiceName = "sshd", ProcessName = "sshd", Enabled = true },
        new WatchedRemoteAppConfig { Id = "rdp", DisplayName = "Windows 远程桌面 (RDP)", ServiceName = "TermService", ProcessName = null, Enabled = true }
    ];

    public static bool IsPresetId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && All.Any(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
}
