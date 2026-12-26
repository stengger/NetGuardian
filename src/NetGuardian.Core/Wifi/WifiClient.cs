using NetGuardian.Core.Models;

namespace NetGuardian.Core.Wifi;

public sealed class WifiClient : IWifiClient
{
    private readonly NativeWifiScanner _nativeScanner = new();
    private readonly INativeWifiConnector _nativeConnector;
    private readonly INativeWifiProfileReader? _nativeProfileReader;
    private readonly IWifiClient _netsh;
    private readonly WifiDeviceInspector _deviceInspector;
    public string? LastConnectionFailure { get; private set; }
    public string? LastAdapterEnableFailure => _netsh.LastAdapterEnableFailure;
    public string? LastProfileError => _nativeScanner.LastProfileError;

    public WifiClient(INativeWifiConnector? nativeConnector = null, IWifiClient? fallback = null,
        WifiDeviceInspector? deviceInspector = null, INativeWifiProfileReader? nativeProfileReader = null)
    {
        _nativeConnector = nativeConnector ?? _nativeScanner;
        _nativeProfileReader = nativeProfileReader ?? (fallback is null ? _nativeScanner : null);
        _netsh = fallback ?? new NetshWifiClient();
        _deviceInspector = deviceInspector ?? new WifiDeviceInspector(new NetGuardian.Core.SystemCommands.ProcessCommandRunner());
    }

    public async Task<IReadOnlyList<WifiNetwork>> ScanAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var networks = await _nativeScanner.ScanAsync(cancellationToken);
            if (networks.Count > 0)
            {
                return networks;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            // Fall back to netsh; the UI reports the final result rather than implementation details.
        }

        return await _netsh.ScanAsync(cancellationToken);
    }

    public async Task<WifiLiveScanResult> ScanLiveAsync(CancellationToken cancellationToken = default)
    {
        WifiLiveScanResult nativeResult;
        try
        {
            nativeResult = await _nativeScanner.ScanLiveAsync(cancellationToken);
            if (nativeResult.Source == WifiLiveScanSource.Fresh)
            {
                return nativeResult;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            nativeResult = new(WifiLiveScanSource.Failed, [], $"原生实时扫描异常：{ex.Message}");
        }

        // 主动扫描未确认完成时只允许以 CachedFallback 标注回退数据，绝不伪装为 Fresh。
        if (nativeResult.Networks.Count > 0)
        {
            return nativeResult;
        }

        try
        {
            var fallback = await _netsh.GetCachedNetworksAsync(cancellationToken);
            if (fallback.Count > 0)
            {
                return new(WifiLiveScanSource.CachedFallback, fallback, nativeResult.Error ?? "主动扫描未完成，已回退显示系统缓存。");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
        }

        return nativeResult;
    }

    public async Task<IReadOnlyList<WifiNetwork>> GetCachedNetworksAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var networks = await _nativeScanner.GetCachedNetworksAsync(cancellationToken);
            if (networks.Count > 0 || _nativeScanner.LastNativeError is null)
            {
                return networks;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            // 原生 WLAN 句柄读取失败时回退到只读缓存查询。
        }

        return await _netsh.GetCachedNetworksAsync(cancellationToken);
    }

    public Task<WifiRecoveryScan> ScanForRecoveryAsync(CancellationToken cancellationToken = default) =>
        _nativeScanner.ScanForRecoveryAsync(cancellationToken);

    public Task<string?> GetCurrentSsidAsync(CancellationToken cancellationToken = default)
    {
        return _netsh.GetCurrentSsidAsync(cancellationToken);
    }

    public Task<WifiConnectionInfo> GetConnectionInfoAsync(CancellationToken cancellationToken = default)
        => _netsh.GetConnectionInfoAsync(cancellationToken);

    public async Task<WifiAdapterDiagnostics> GetAdapterDiagnosticsAsync(CancellationToken cancellationToken = default)
    {
        var result = await _netsh.GetAdapterDiagnosticsAsync(cancellationToken);
        if (result.AdapterPresent && result.AdapterEnabled != false) return result;
        var fault = await _deviceInspector.FindFaultAsync(cancellationToken, result.AdapterName);
        return fault is null ? result : result with
        {
            // PnP仍报告物理设备存在；禁用后没有WLAN接口不等于设备消失。
            AdapterPresent = true,
            AdapterName = fault.InstanceId,
            AdapterEnabled = fault.ProblemCode == 22 ? false : null,
            AdapterUp = false,
            State = fault.ProblemCode == 22 ? "已禁用" : "设备异常",
            DeviceInstanceId = fault.InstanceId,
            ProblemCode = fault.ProblemCode,
            Detail = $"无线设备管理器代码 {fault.ProblemCode}：{fault.Name}"
        };
    }

    public async Task<WifiAdapterDiagnostics> GetAdapterDiagnosticsAsync(string? expectedInstanceId, CancellationToken cancellationToken)
    {
        var current = await GetAdapterDiagnosticsAsync(cancellationToken);
        if (expectedInstanceId is null || current.DeviceInstanceId is not null || current.AdapterEnabled != true
            || string.IsNullOrWhiteSpace(current.AdapterName)) return current;
        var instance = await _deviceInspector.FindInstanceAsync(current.AdapterName, cancellationToken);
        return current with { DeviceInstanceId = instance };
    }

    public Task<IReadOnlyList<string>> GetProfileNamesAsync(CancellationToken cancellationToken = default)
    {
        return _netsh.GetProfileNamesAsync(cancellationToken);
    }

    public Task<WifiProfileInventory> GetProfileInventoryAsync(CancellationToken cancellationToken = default) =>
        _netsh.GetProfileInventoryAsync(cancellationToken);

    public async Task<SavedWifiProfileInventory> GetSavedProfilesAsync(CancellationToken cancellationToken = default)
    {
        if (_nativeProfileReader is { } reader)
        {
            try
            {
                var reading = Task.Run(() => reader.GetSavedProfiles(cancellationToken), cancellationToken);
                var inventory = await reading.WaitAsync(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (inventory.Success) return inventory;
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                // 原生 WLAN 查询不可用时，继续用 netsh 读取配置元数据。
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return await _netsh.GetSavedProfilesAsync(cancellationToken);
    }

    public Task<bool> TryEnableWifiAdapterAsync(string? adapterName, CancellationToken cancellationToken = default)
    {
        return _netsh.TryEnableWifiAdapterAsync(adapterName, cancellationToken);
    }

    public Task<bool> TryEnableWifiAdapterAsync(string? adapterName, Func<bool> beforeWrite, CancellationToken token) =>
        _netsh.TryEnableWifiAdapterAsync(adapterName, beforeWrite, token);

    public Task<string?> GetSavedPasswordAsync(string ssid, CancellationToken cancellationToken = default)
    {
        return _netsh.GetSavedPasswordAsync(ssid, cancellationToken);
    }

    public Task<WifiSavedProfileHandle?> SaveTemporaryProfileAsync(string profileName, string ssid, string? password,
        string authentication, Guid? preferredInterfaceGuid = null, CancellationToken cancellationToken = default) =>
        Task.Run(() => _nativeScanner.SaveProfileExact(profileName, ssid, password, authentication,
            automatic: false, allowOverwrite: false, preferredInterfaceGuid), cancellationToken);

    public Task<WifiSavedProfileHandle?> SaveFinalProfileAsync(string profileName, string ssid, string? password,
        string authentication, bool automatic, bool allowOverwrite, Guid? preferredInterfaceGuid = null,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => _nativeScanner.SaveProfileExact(profileName, ssid, password, authentication,
            automatic, allowOverwrite, preferredInterfaceGuid), cancellationToken);

    public Task<bool> ConnectAsync(string ssid, CancellationToken cancellationToken = default)
    {
        return ConnectProfileAsync(ssid, ssid, cancellationToken);
    }

    public Task<bool> ConnectProfileAsync(string profileName, string ssid, CancellationToken cancellationToken = default) =>
        ConnectCoreAsync(profileName, ssid, null, null, null, cancellationToken);

    // WLAN API 接收完整配置名。仅命令行回退需要进一步排除通配符。
    internal static bool IsRecoveryProfileName(string name) => !string.IsNullOrWhiteSpace(name)
        && !name.Contains('\0') && !SavedWifiProfileImporter.IsTemporaryVerifyProfileName(name);

    public Task<bool> ConnectForRecoveryAsync(string adapterName, string profileName, string ssid, Func<bool> beforeWrite,
        Func<CancellationToken, Task<bool>> confirmRoute, CancellationToken token) =>
        ConnectCoreAsync(profileName, ssid, adapterName, beforeWrite, confirmRoute, token);

    private async Task<bool> ConnectCoreAsync(string profileName, string ssid, string? adapterName, Func<bool>? beforeWrite,
        Func<CancellationToken, Task<bool>>? confirmRoute, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LastConnectionFailure = null;
        if (beforeWrite is not null && (!NetshWifiClient.IsExactName(adapterName)
            || !IsRecoveryProfileName(profileName)))
        {
            LastConnectionFailure = "无法确认原无线接口或配置，未发出自动连接请求。";
            return false;
        }
        string nativeFailure;
        var denied = false;
        async Task<bool> AuthorizeAsync()
        {
            denied = true;
            if (confirmRoute is not null && !await confirmRoute(cancellationToken).ConfigureAwait(false)) return false;
            cancellationToken.ThrowIfCancellationRequested();
            denied = beforeWrite?.Invoke() == false;
            return !denied;
        }
        try
        {
            // 原生接口同步提交，在工作线程内完成有界出口复核，不能在排队前预先授权。
            var accepted = await Task.Run(() => _nativeConnector.TryConnectProfile(profileName, adapterName,
                () => AuthorizeAsync().GetAwaiter().GetResult(), cancellationToken), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (denied) return false;
            if (accepted) return true;
            if (_nativeConnector.ConnectionFailureIsFinal)
            {
                LastConnectionFailure = _nativeConnector.LastConnectionFailure;
                return false;
            }
            nativeFailure = $"原生 WLAN 请求未接受，错误码：{_nativeConnector.LastNativeError?.ToString() ?? "未提供"}";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            LastConnectionFailure = _nativeConnector.LastConnectionFailure;
            throw;
        }
        catch (Exception ex) when (!denied && ex is not OperationCanceledException and not OutOfMemoryException)
        {
            nativeFailure = $"原生 WLAN 请求异常：{ex.Message}";
            if (_nativeConnector.ConnectionFailureIsFinal)
            {
                LastConnectionFailure = _nativeConnector.LastConnectionFailure ?? nativeFailure;
                return false;
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        // 临时凭据验证配置必须经原生 WLAN 核实目标配置名连接成功，禁止回退仅检查命令退出码的 netsh。
        if (SavedWifiProfileImporter.IsTemporaryVerifyProfileName(profileName)
            || adapterName is not null && !NetshWifiClient.IsExactName(profileName))
        {
            LastConnectionFailure = nativeFailure;
            return false;
        }
        if (confirmRoute is not null && !await AuthorizeAsync()) return false;
        cancellationToken.ThrowIfCancellationRequested();
        var connected = adapterName is null
            ? await _netsh.ConnectProfileAsync(profileName, ssid, cancellationToken)
            : await _netsh.ConnectOnInterfaceAsync(adapterName, profileName, ssid, cancellationToken);
        if (!connected) LastConnectionFailure = $"{nativeFailure}；{_netsh.LastConnectionFailure ?? "回退连接请求未接受。"}";
        return connected;
    }

    public Task<WifiProfileDeleteResult> DeleteExactProfileAsync(WifiSavedProfileHandle handle, CancellationToken cancellationToken = default) =>
        Task.Run(() => _nativeScanner.DeleteProfileExact(handle), cancellationToken);

    public Task<WifiProfileDeleteResult> RestoreProfileBackupAsync(WifiProfileBackup backup, CancellationToken cancellationToken = default) =>
        Task.Run(() => _nativeScanner.RestoreProfileBackup(backup), cancellationToken);

    public Task<int> CleanupTemporaryProfilesAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => _nativeScanner.CleanupTemporaryProfilesExact(cancellationToken), cancellationToken);

    public Task<bool> DisconnectAsync(CancellationToken cancellationToken = default)
    {
        return _netsh.DisconnectAsync(cancellationToken);
    }

    public Task<bool> DisconnectOnInterfaceAsync(string adapterName, CancellationToken cancellationToken = default) =>
        _netsh.DisconnectOnInterfaceAsync(adapterName, cancellationToken);

    public Task<WifiConnectionInfo> GetConnectionAfterDisconnectAsync(string adapterName, CancellationToken cancellationToken) =>
        _netsh.GetConnectionAfterDisconnectAsync(adapterName, cancellationToken);

    public async Task<bool> ConnectOnInterfaceAsync(string adapterName, string profileName, string ssid,
        CancellationToken cancellationToken = default)
    {
        var accepted = await _netsh.ConnectOnInterfaceAsync(adapterName, profileName, ssid, cancellationToken);
        LastConnectionFailure = _netsh.LastConnectionFailure;
        return accepted;
    }
}
