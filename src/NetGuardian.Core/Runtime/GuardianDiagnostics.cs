using NetGuardian.Core.Connectivity;
using NetGuardian.Core.Models;
using NetGuardian.Core.Settings;
using NetGuardian.Core.Wifi;

namespace NetGuardian.Core.Runtime;

public sealed record DiagnosticProfile(string Ssid, bool Enabled, bool AutoConnect, bool Available, bool Eligible = true);
public sealed record GuardianDiagnosticReport(bool InventorySuccess, string? InventoryError,
    IReadOnlyList<DiagnosticProfile> Profiles, WifiAdapterDiagnostics Adapter, ConnectivityReport Connectivity)
{
    public int CandidateCount => Profiles.Where(p => p.Enabled && p.AutoConnect && p.Available && p.Eligible)
        .Select(p => p.Ssid).Distinct(StringComparer.Ordinal).Count();

    // 兼容既有退出码，仅表示执行诊断的身份和当前出口。另一网络未实际切换验证。
    public bool ReadyForUnattendedRecovery => InventorySuccess && Connectivity.Ok && CandidateCount >= 2;
}

public static class GuardianDiagnostics
{
    /// <summary>在实际运行身份下只读检查，不执行启用、重连、切换或凭据导出。</summary>
    public static async Task<GuardianDiagnosticReport> RunAsync(AppSettings settings, IWifiClient wifi,
        IConnectivityTester tester, CancellationToken cancellationToken = default)
    {
        var inventory = await wifi.GetProfileInventoryAsync(cancellationToken);
        var saved = inventory.Names.ToHashSet(StringComparer.Ordinal);
        var configured = GuardianWifiInventory.Configured(settings).ToHashSet();
        var ssid = await wifi.GetCurrentSsidAsync(cancellationToken);
        var adapter = await wifi.GetAdapterDiagnosticsAsync(cancellationToken);
        var report = await tester.RunFullCheckAsync(settings.Policy, ssid, adapter, cancellationToken);
        return new GuardianDiagnosticReport(inventory.Success, inventory.Error,
            settings.Profiles.Select(profile => new DiagnosticProfile(profile.Ssid, profile.Enabled, profile.AutoConnect,
                inventory.Success && saved.Contains(profile.ConnectionProfileName), configured.Contains(profile))).ToArray(),
            adapter, report);
    }
}
