using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NetGuardian.Core.Models;

namespace NetGuardian.Core.Wifi;

public sealed partial class NativeWifiScanner
{
    private const uint ErrorAlreadyExists = 183;
    private const uint ErrorNotFound = 1168;

    public string? LastProfileError { get; private set; }

    /// <summary>执行带来源标记的实时扫描：仅当至少一个接口收到 ACM ScanComplete 且成功读取列表才标为 Fresh；否则显式返回回退或失败状态。</summary>
    public async Task<WifiLiveScanResult> ScanLiveAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LastNativeError = null;
        var openResult = WlanOpenHandle(WlanClientVersion, IntPtr.Zero, out _, out var handle);
        if (openResult != ErrorSuccess)
        {
            LastNativeError = openResult;
            return new(WifiLiveScanSource.Failed, [], $"无法打开 Windows 无线服务句柄（错误码 {openResult}）。");
        }

        try
        {
            uint? enumError = null;
            var interfaces = EnumerateInterfaces(handle, error => { LastNativeError = error; enumError = error; });
            if (interfaces.Count == 0)
            {
                var detail = enumError is { } enumCode
                    ? $"枚举无线网卡失败（错误码 {enumCode}）。"
                    : "未检测到可用的无线网卡接口。";
                return new(WifiLiveScanSource.Failed, [], detail);
            }

            uint? scanError = null;
            var (completed, timedOut) = await ScanAndWaitAsync(handle, interfaces, cancellationToken,
                error => { LastNativeError = error; scanError = error; });
            cancellationToken.ThrowIfCancellationRequested();

            uint? freshReadError = null;
            if (completed.Count > 0)
            {
                var freshNetworks = new List<WifiNetwork>();
                var readSucceeded = false;
                foreach (var wlanInterface in interfaces)
                {
                    if (!completed.Contains(wlanInterface.InterfaceGuid)) continue;
                    var available = GetAvailableNetworks(handle, wlanInterface.InterfaceGuid, requireFresh: true,
                        error => { LastNativeError = error; freshReadError ??= error; });
                    if (available is null) continue;
                    readSucceeded = true;
                    freshNetworks.AddRange(available);
                }

                if (readSucceeded)
                {
                    return new(WifiLiveScanSource.Fresh, NormalizeNetworks(freshNetworks));
                }
            }

            // 主动扫描未确认完成或读取新鲜列表失败时只读回退缓存，不把缓存伪装为实时扫描成功。
            var cachedNetworks = new List<WifiNetwork>();
            var cacheReadSucceeded = false;
            foreach (var wlanInterface in interfaces)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var available = GetAvailableNetworks(handle, wlanInterface.InterfaceGuid, requireFresh: false, error => LastNativeError = error);
                if (available is null) continue;
                cacheReadSucceeded = true;
                cachedNetworks.AddRange(available);
            }

            var reason = completed.Count > 0
                ? freshReadError is { } readCode
                    ? $"实时扫描已完成，但读取附近网络列表失败（错误码 {readCode}）。"
                    : "实时扫描已完成，但未能读取附近网络列表。"
                : timedOut
                    ? "无线网卡实时扫描等待超时。"
                    : scanError is { } scanCode
                        ? $"Windows 拒绝或未能启动实时扫描（错误码 {scanCode}）。"
                        : "无线网卡未返回实时扫描完成通知。";

            if (cacheReadSucceeded && cachedNetworks.Count > 0)
            {
                return new(WifiLiveScanSource.CachedFallback, NormalizeNetworks(cachedNetworks), reason);
            }

            return new(timedOut && completed.Count == 0 ? WifiLiveScanSource.TimedOut : WifiLiveScanSource.Failed, [], reason);
        }
        finally
        {
            WlanCloseHandle(handle, IntPtr.Zero);
        }
    }

    internal static string UpdateOpenConnectionMode(string name, string ssid, string xml, uint flags, bool automatic)
    {
        ValidateTarget(name, ssid, xml, flags);
        if (WifiAuthenticationPolicy.Classify(ParseProfileXml(name, xml)?.Authentication) != WifiAuthKind.Open)
            throw new InvalidOperationException("系统无线配置已不是开放网络，已中止修改，请重新扫描。");
        return WithConnectionMode(xml, automatic);
    }

    public WifiSavedProfileHandle? SaveProfileExact(
        string profileName,
        string ssid,
        string? password,
        string authentication,
        bool automatic,
        bool allowOverwrite,
        Guid? preferredInterfaceGuid = null)
    {
        LastNativeError = null;
        LastProfileError = null;
        var editOpenMode = allowOverwrite && WifiAuthenticationPolicy.Classify(authentication) == WifiAuthKind.Open;
        string xml;
        try
        {
            xml = NetshWifiClient.BuildWlanProfileXml(profileName, ssid, password, authentication, automatic);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            LastProfileError = ex.Message;
            return null;
        }

        var openResult = WlanOpenHandle(WlanClientVersion, IntPtr.Zero, out _, out var handle);
        if (openResult != ErrorSuccess)
        {
            LastNativeError = openResult;
            LastProfileError = $"无法打开 Windows 无线服务句柄（错误码 {openResult}）。";
            return null;
        }

        try
        {
            var interfaces = EnumerateInterfaces(handle, error => LastNativeError = error);
            if (interfaces.Count == 0)
            {
                LastProfileError = "未找到可用的无线网卡接口。";
                return null;
            }

            Guid interfaceGuid;
            if (preferredInterfaceGuid is { } preferred && preferred != Guid.Empty)
            {
                var matched = interfaces.FirstOrDefault(item => item.InterfaceGuid == preferred);
                if (matched.InterfaceGuid == Guid.Empty)
                {
                    LastProfileError = "目标无线网卡接口已不可用，已中止写入以防误写到其他网卡。";
                    return null;
                }
                interfaceGuid = matched.InterfaceGuid;
            }
            else if (allowOverwrite && interfaces.Count > 1)
            {
                // 多网卡覆盖且未指定目标接口时，必须先确认配置仅存在于唯一接口上。
                var matchedInterfaces = new List<Guid>();
                foreach (var adapter in interfaces)
                {
                    var names = GetSavedProfileNames(handle, adapter.InterfaceGuid, out var adapterErr);
                    if (names is null)
                    {
                        LastNativeError = adapterErr;
                        LastProfileError = $"无法读取全部无线网卡配置列表（错误码 {adapterErr}），已中止覆盖。";
                        return null;
                    }
                    if (names.Any(n => string.Equals(n, profileName, StringComparison.OrdinalIgnoreCase)))
                        matchedInterfaces.Add(adapter.InterfaceGuid);
                }
                if (matchedInterfaces.Count != 1)
                {
                    LastProfileError = "未能定位唯一的既有无线配置接口，已中止覆盖。";
                    return null;
                }
                interfaceGuid = matchedInterfaces[0];
            }
            else
            {
                interfaceGuid = interfaces[0].InterfaceGuid;
            }

            var existingNames = GetSavedProfileNames(handle, interfaceGuid, out var listResult);
            if (existingNames is null)
            {
                LastNativeError = listResult;
                LastProfileError = $"无法读取目标无线网卡配置列表（错误码 {listResult}）。";
                return null;
            }

            var existedBefore = existingNames.Any(n => string.Equals(n, profileName, StringComparison.OrdinalIgnoreCase));
            if (editOpenMode && !existedBefore)
            {
                LastProfileError = "既有开放网络配置已不存在，已中止修改，请重新扫描。";
                return null;
            }
            if (existedBefore && !allowOverwrite)
            {
                LastNativeError = ErrorAlreadyExists;
                LastProfileError = $"目标无线网卡已存在同名配置“{profileName}”，已禁止覆盖。";
                return null;
            }

            uint targetFlags = 0;
            WifiProfileBackup? backup = null;
            if (existedBefore && allowOverwrite)
            {
                var existingXml = ReadProfileXml(handle, interfaceGuid, profileName, out var readResult, out var existingFlags);
                if (existingXml is null || ParseProfileXml(profileName, existingXml) is not { } parsed)
                {
                    LastNativeError = readResult == ErrorSuccess ? ErrorAlreadyExists : readResult;
                    LastProfileError = $"无法读取既有配置“{profileName}”，已中止覆盖。";
                    return null;
                }
                bool originalAutoConnect;
                try
                {
                    // 复用原生编辑器的目标校验：拒绝覆盖组策略、临时配置或多 SSID 配置。
                    if (editOpenMode)
                    {
                        xml = UpdateOpenConnectionMode(profileName, ssid, existingXml, existingFlags, automatic);
                        originalAutoConnect = parsed.AutoConnect!.Value;
                    }
                    else
                    {
                        originalAutoConnect = ValidateTarget(profileName, ssid, existingXml, existingFlags);
                    }
                }
                catch (InvalidOperationException ex)
                {
                    LastProfileError = ex.Message;
                    return null;
                }
                // 禁止用个人直连配置覆盖企业网/802.1X/OWE 等不受支持类型的既有系统配置。
                if (WifiAuthenticationPolicy.Classify(parsed.Authentication) == WifiAuthKind.Unsupported)
                {
                    LastProfileError = $"既有系统配置“{profileName}”为不受直连管理的认证类型（{parsed.Authentication}），已禁止覆盖。";
                    return null;
                }
                targetFlags = existingFlags;
                backup = new WifiProfileBackup(interfaceGuid, profileName, ssid, existingXml, existingFlags, originalAutoConnect);
            }

            var result = WlanSetProfile(
                handle,
                ref interfaceGuid,
                targetFlags,
                xml,
                null,
                allowOverwrite,
                IntPtr.Zero,
                out var reasonCode);

            if (result != ErrorSuccess)
            {
                LastNativeError = result;
                LastProfileError = reasonCode != 0
                    ? $"写入无线配置失败（错误码 {result}，原因码 {reasonCode}）。"
                    : $"写入无线配置失败（错误码 {result}）。";
                return null;
            }

            if (editOpenMode && backup is not null)
            {
                var readBack = ReadProfileXml(handle, interfaceGuid, profileName, out _, out var flags);
                if (readBack is null || ParseProfileXml(profileName, readBack) is not { } actual
                    || flags != targetFlags || actual.Ssid != ssid
                    || WifiAuthenticationPolicy.Classify(actual.Authentication) != WifiAuthKind.Open)
                {
                    LastProfileError = "无法确认开放网络配置归属，已停止后续写入，请检查 Windows Wi-Fi 设置。";
                    return null;
                }
                if (actual.AutoConnect != automatic)
                {
                    var rollback = RestoreProfileBackup(backup);
                    LastProfileError = rollback.Deleted ? "开放网络模式回读不一致，已恢复原配置。"
                        : $"开放网络模式回读不一致，还原失败：{rollback.Error}";
                    return null;
                }
            }
            return new WifiSavedProfileHandle(interfaceGuid, profileName, ssid, CreatedNew: !existedBefore, Backup: backup);
        }
        finally
        {
            WlanCloseHandle(handle, IntPtr.Zero);
        }
    }

    /// <summary>按备份还原覆盖前的原始 Windows 配置 XML 与作用域标志，并回读验证。</summary>
    public WifiProfileDeleteResult RestoreProfileBackup(WifiProfileBackup backup)
    {
        LastNativeError = null;
        if (backup.InterfaceGuid == Guid.Empty || string.IsNullOrWhiteSpace(backup.ProfileName) || string.IsNullOrWhiteSpace(backup.OriginalXml))
        {
            return new(false, "缺少有效的原配置备份信息。");
        }

        var openResult = WlanOpenHandle(WlanClientVersion, IntPtr.Zero, out _, out var handle);
        if (openResult != ErrorSuccess)
        {
            LastNativeError = openResult;
            return new(false, $"还原原配置时无法打开 Windows 无线服务句柄（错误码 {openResult}）。");
        }

        try
        {
            var interfaceGuid = backup.InterfaceGuid;
            var result = WlanSetProfile(
                handle,
                ref interfaceGuid,
                backup.OriginalFlags,
                backup.OriginalXml,
                null,
                true,
                IntPtr.Zero,
                out var reasonCode);
            if (result != ErrorSuccess)
            {
                LastNativeError = result;
                return new(false, $"还原原配置“{backup.ProfileName}”失败（错误码 {result}，原因码 {reasonCode}）。");
            }

            var readBack = ReadProfileXml(handle, interfaceGuid, backup.ProfileName, out var readResult, out _);
            if (readBack is null || ParseProfileXml(backup.ProfileName, readBack) is not { } parsed
                || !string.Equals(parsed.Ssid, backup.Ssid, StringComparison.Ordinal)
                || parsed.AutoConnect != backup.OriginalAutoConnect)
            {
                LastNativeError = readResult;
                return new(false, $"还原原配置“{backup.ProfileName}”后回读校验未通过。");
            }

            return new(true);
        }
        finally
        {
            WlanCloseHandle(handle, IntPtr.Zero);
        }
    }

    /// <summary>按记录的接口 GUID 与精确配置名删除，并先复核归属 SSID，不使用任何通配符。</summary>
    public WifiProfileDeleteResult DeleteProfileExact(WifiSavedProfileHandle target)
    {
        LastNativeError = null;
        if (string.IsNullOrWhiteSpace(target.ProfileName))
        {
            return new(false, "配置名为空。");
        }

        var openResult = WlanOpenHandle(WlanClientVersion, IntPtr.Zero, out _, out var handle);
        if (openResult != ErrorSuccess)
        {
            LastNativeError = openResult;
            return new(false, $"无法打开 Windows 无线服务句柄（错误码 {openResult}）。");
        }

        try
        {
            var interfaceGuid = target.InterfaceGuid;
            if (interfaceGuid == Guid.Empty)
            {
                return new(false, "缺少目标无线网卡接口标识，拒绝按名称模糊删除。");
            }

            var existingXml = ReadProfileXml(handle, interfaceGuid, target.ProfileName, out var readResult, out _);
            if (existingXml is null)
            {
                if (readResult == ErrorNotFound)
                {
                    return new(true);
                }
                LastNativeError = readResult;
                return new(false, $"删除前核实配置失败（错误码 {readResult}）。");
            }

            var parsed = ParseProfileXml(target.ProfileName, existingXml);
            if (parsed is null || !string.Equals(parsed.Ssid, target.Ssid, StringComparison.Ordinal))
            {
                return new(false, $"配置“{target.ProfileName}”归属已变化，已中止删除。");
            }

            var deleteResult = WlanDeleteProfile(handle, ref interfaceGuid, target.ProfileName, IntPtr.Zero);
            if (deleteResult == ErrorSuccess || deleteResult == ErrorNotFound)
            {
                return new(true);
            }

            LastNativeError = deleteResult;
            return new(false, $"原生删除无线配置失败（错误码 {deleteResult}）。");
        }
        finally
        {
            WlanCloseHandle(handle, IntPtr.Zero);
        }
    }

    /// <summary>按原生接口精确清理遗留的严格 GUID 格式临时验证配置，不使用 netsh 通配符。</summary>
    public int CleanupTemporaryProfilesExact(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var openResult = WlanOpenHandle(WlanClientVersion, IntPtr.Zero, out _, out var handle);
        if (openResult != ErrorSuccess) return 0;
        var removed = 0;
        try
        {
            foreach (var wlanInterface in EnumerateInterfaces(handle))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var interfaceGuid = wlanInterface.InterfaceGuid;
                var names = GetSavedProfileNames(handle, interfaceGuid, out _);
                if (names is null) continue;
                foreach (var name in names.Where(SavedWifiProfileImporter.IsTemporaryVerifyProfileName))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var result = WlanDeleteProfile(handle, ref interfaceGuid, name, IntPtr.Zero);
                    if (result == ErrorSuccess) removed++;
                }
            }
        }
        finally
        {
            WlanCloseHandle(handle, IntPtr.Zero);
        }
        return removed;
    }
}
