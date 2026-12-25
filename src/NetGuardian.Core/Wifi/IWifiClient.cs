using NetGuardian.Core.Models;

namespace NetGuardian.Core.Wifi;

public interface IWifiClient
{
    string? LastAdapterEnableFailure => null;
    string? LastConnectionFailure => null;
    Task<IReadOnlyList<WifiNetwork>> ScanAsync(CancellationToken cancellationToken = default);
    /// <summary>只读读取系统当前缓存的附近 Wi-Fi 列表，不触发主动射频扫描。</summary>
    Task<IReadOnlyList<WifiNetwork>> GetCachedNetworksAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<WifiNetwork>>([]);
    async Task<WifiRecoveryScan> ScanForRecoveryAsync(CancellationToken cancellationToken = default) =>
        new(WifiScanStatus.Completed, await ScanAsync(cancellationToken));
    Task<string?> GetCurrentSsidAsync(CancellationToken cancellationToken = default);
    async Task<WifiConnectionInfo> GetConnectionInfoAsync(CancellationToken cancellationToken = default)
    {
        var ssid = await GetCurrentSsidAsync(cancellationToken);
        return new(true, !string.IsNullOrWhiteSpace(ssid), ssid);
    }
    Task<WifiAdapterDiagnostics> GetAdapterDiagnosticsAsync(CancellationToken cancellationToken = default);
    /// <summary>启用 PnP 设备后的复核需要核对重新出现的接口所属实例。</summary>
    Task<WifiAdapterDiagnostics> GetAdapterDiagnosticsAsync(string? expectedInstanceId, CancellationToken cancellationToken) =>
        GetAdapterDiagnosticsAsync(cancellationToken);
    Task<IReadOnlyList<string>> GetProfileNamesAsync(CancellationToken cancellationToken = default);
    Task<SavedWifiProfileInventory> GetSavedProfilesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new SavedWifiProfileInventory(false, [], "当前无线客户端不支持读取已保存网络。"));
    async Task<WifiProfileInventory> GetProfileInventoryAsync(CancellationToken cancellationToken = default) =>
        new(true, await GetProfileNamesAsync(cancellationToken));
    Task<bool> TryEnableWifiAdapterAsync(string? adapterName, CancellationToken cancellationToken = default);
    Task<string?> GetSavedPasswordAsync(string ssid, CancellationToken cancellationToken = default);
    Task<bool> SaveProfileAsync(string ssid, string? password, string authentication, CancellationToken cancellationToken = default);
    Task<bool> SaveProfileAsync(string profileName, string ssid, string? password, string authentication, CancellationToken cancellationToken = default);
    Task<bool> SavePermanentProfileAsync(string name, string ssid, string? password, string authentication, bool automatic,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();
    Task<bool> ConnectAsync(string ssid, CancellationToken cancellationToken = default);
    Task<bool> ConnectProfileAsync(string profileName, string ssid, CancellationToken cancellationToken = default);
    Task<bool> DeleteProfileAsync(string profileName, CancellationToken cancellationToken = default);
    Task<bool> DisconnectAsync(CancellationToken cancellationToken = default);
}
