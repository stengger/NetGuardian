using NetGuardian.Core.Models;

namespace NetGuardian.Core.Wifi;

public interface IWifiClient
{
    string? LastAdapterEnableFailure => null;
    string? LastConnectionFailure => null;
    string? LastProfileError => null;
    Task<IReadOnlyList<WifiNetwork>> ScanAsync(CancellationToken cancellationToken = default);
    /// <summary>执行带来源标记的实时扫描，区分真正的实时完成与缓存回退/失败。</summary>
    async Task<WifiLiveScanResult> ScanLiveAsync(CancellationToken cancellationToken = default) =>
        new(WifiLiveScanSource.Fresh, await ScanAsync(cancellationToken));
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
    Task<bool> TryEnableWifiAdapterAsync(string? adapterName, Func<bool> beforeWrite, CancellationToken token) =>
        beforeWrite() ? TryEnableWifiAdapterAsync(adapterName, token) : Task.FromResult(false);
    Task<string?> GetSavedPasswordAsync(string ssid, CancellationToken cancellationToken = default);
    /// <summary>创建仅手动、禁止覆盖的临时验证配置，并返回精确接口与配置句柄供回滚删除。</summary>
    Task<WifiSavedProfileHandle?> SaveTemporaryProfileAsync(string profileName, string ssid, string? password,
        string authentication, Guid? preferredInterfaceGuid = null, CancellationToken cancellationToken = default);
    /// <summary>提交正式无线配置，允许显式控制覆盖权限与目标接口。</summary>
    Task<WifiSavedProfileHandle?> SaveFinalProfileAsync(string profileName, string ssid, string? password,
        string authentication, bool automatic, bool allowOverwrite, Guid? preferredInterfaceGuid = null,
        CancellationToken cancellationToken = default);
    Task<bool> ConnectAsync(string ssid, CancellationToken cancellationToken = default);
    Task<bool> ConnectProfileAsync(string profileName, string ssid, CancellationToken cancellationToken = default);

    // 每次提交新请求前检查授权。原生连接失败后若要回退，先异步复核出口。
    Task<bool> ConnectForRecoveryAsync(string profileName, string ssid, Func<bool> beforeWrite,
        Func<CancellationToken, Task<bool>> confirmFallback, CancellationToken token) =>
        !beforeWrite() ? Task.FromResult(false) : profileName == ssid
            ? ConnectAsync(ssid, token) : ConnectProfileAsync(profileName, ssid, token);
    /// <summary>按精确接口与配置句柄删除配置并核实归属，不使用通配符。</summary>
    Task<WifiProfileDeleteResult> DeleteExactProfileAsync(WifiSavedProfileHandle handle, CancellationToken cancellationToken = default);
    /// <summary>覆盖既有系统配置后若事务失败，按备份还原原始配置并回读核验。</summary>
    Task<WifiProfileDeleteResult> RestoreProfileBackupAsync(WifiProfileBackup backup, CancellationToken cancellationToken = default) =>
        Task.FromResult(new WifiProfileDeleteResult(true));
    /// <summary>清理遗留的 NetGuardian-Verify-* 临时配置。</summary>
    Task<int> CleanupTemporaryProfilesAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
    Task<bool> DisconnectAsync(CancellationToken cancellationToken = default);

    // 自动软重连只能使用原接口。没有精确接口能力时不允许退回无范围限制的命令。
    Task<bool> DisconnectOnInterfaceAsync(string adapterName, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);
    Task<bool> ConnectOnInterfaceAsync(string adapterName, string profileName, string ssid,
        CancellationToken cancellationToken = default) => Task.FromResult(false);
    Task<WifiConnectionInfo> GetConnectionAfterDisconnectAsync(string adapterName, CancellationToken cancellationToken) =>
        GetConnectionInfoAsync(cancellationToken);
}
