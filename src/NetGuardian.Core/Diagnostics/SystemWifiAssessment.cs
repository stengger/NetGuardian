using NetGuardian.Core.Models;
using NetGuardian.Core.Runtime;
using NetGuardian.Core.Settings;

namespace NetGuardian.Core.Diagnostics;

/// <summary>体检与诊断摘要共享同一组证据。仅接收已经核实进程、来源和心跳时效的状态。</summary>
internal sealed record SystemWifiAssessment(int? Configured, string? UnverifiedReason,
    GuardianWifiInventory? Inventory = null, bool SwitchingSuppressed = false)
{
    public HealthCheckSeverity Severity => (Configured, Inventory) switch
    {
        (< 2, _) or (_, { Candidates: < 2 }) => HealthCheckSeverity.Error,
        (_, null) => HealthCheckSeverity.Unknown,
        (_, var i) when SwitchingSuppressed || i.MissingCredentials > 0 || i.UnavailableCredentials > 0
            || i.InactivePortals > 0 || i.UnverifiedCredentials > 0 => HealthCheckSeverity.Warning,
        _ => HealthCheckSeverity.Healthy
    };

    internal static string Account(string? account) =>
        account is "SYSTEM" or "ElevatedAdmin" or "StandardUser" ? account : "Unknown";

    internal static string State(string? state) =>
        state is "Starting" or "Running" or "Monitoring" or "ManualControl" or "Stopped"
            || (state is not null && Enum.IsDefined(typeof(NetworkState), state)) ? state : "Unknown";

    public static SystemWifiAssessment Evaluate(MachineSettingsReadResult machine, GuardianStatus? verified, DateTimeOffset now)
    {
        if (machine is not { FileExists: true, ReadSucceeded: true, Settings: { } settings } || settings.Source?.ReadOnly == true)
            return new(null, "HealthWifiMachineSettingsUnreadable");
        var configured = GuardianWifiInventory.Configured(settings);
        var count = configured.Count;
        if (verified?.RunAccountKind != "SYSTEM" || State(verified.State) is "Unknown" or "Stopped")
            return new(count, "HealthWifiSystemUnverified");
        if (verified.WifiInventory is not { } inventory)
            return new(count, "HealthWifiInventoryMissing");
        // 守护每分钟盘点。心跳仍在刷新也不得延长旧盘点的有效期。
        if (inventory.CheckedAtUtc < verified.ProcessStartedAt || inventory.CheckedAtUtc > verified.HeartbeatAt
            || now - inventory.CheckedAtUtc > TimeSpan.FromMinutes(3))
            return new(count, "HealthWifiInventoryStale");
        if (!inventory.Success) return new(count, "HealthWifiInventoryFailed");
        if (!string.Equals(inventory.ConfigurationStamp, GuardianWifiInventory.Stamp(settings), StringComparison.Ordinal))
            return new(count, "HealthWifiInventoryChanged");
        if (!CountsConsistent(inventory, settings, configured)) return new(count, "HealthWifiInventoryInvalid");
        return new(count, null, inventory, verified.State == "ManualControl" || !settings.Policy.EnableAutoSwitch
            || settings.Policy.IsRecoverySuppressed(now.ToLocalTime(), out _));
    }

    private static bool CountsConsistent(GuardianWifiInventory i, AppSettings settings, IReadOnlyList<WifiProfile> configured)
    {
        var all = settings.Profiles.Select(p => p.ConnectionProfileName).Distinct(StringComparer.Ordinal).Count();
        if (i.Candidates < 0 || i.Candidates > configured.Count || i.ReadableProfiles < i.Candidates
            || i.ReadableProfiles > all || i.ReadableProfiles - i.Candidates > all - configured.Count
            || i.MissingCredentials < 0 || i.UnavailableCredentials < 0 || i.UnverifiedCredentials < 0 || i.InactivePortals < 0)
            return false;
        var forms = configured.Count(p => p.PortalAuth is { Enabled: true, Mode: PortalAuthMode.CredentialsForm });
        var portals = configured.Count(p => p.PortalAuth is { Enabled: true } a
            && (a.Mode != PortalAuthMode.OneClickConsent || !a.CanAutoAuthenticate));
        var files = (long)i.MissingCredentials + i.UnavailableCredentials + i.UnverifiedCredentials;
        var total = files + i.InactivePortals;
        return files <= forms && total <= Math.Min(portals, i.Candidates)
            && total >= portals - (configured.Count - i.Candidates);
    }
}
