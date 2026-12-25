using System.Runtime.InteropServices;
using System.Text;
using NetGuardian.Core.Models;

namespace NetGuardian.Core.Wifi;

public sealed partial class NativeWifiScanner : INativeWifiConnector
{
    private const uint WlanClientVersion = 2;
    private const uint WlanAvailableNetworkIncludeAllAdhocProfiles = 0x00000001;
    private const uint WlanAvailableNetworkIncludeAllManualHiddenProfiles = 0x00000002;
    private const uint WlanNotificationSourceAcm = 0x00000008;
    private const uint WlanNotificationAcmScanComplete = 7;
    private const uint WlanNotificationAcmScanFail = 8;
    private const uint ErrorSuccess = 0;
    private static readonly TimeSpan ScanFallbackDelay = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ScanNotificationTimeout = TimeSpan.FromSeconds(4);
    public uint? LastNativeError { get; private set; }

    public async Task<IReadOnlyList<WifiNetwork>> ScanAsync(CancellationToken cancellationToken = default)
        => (await ScanCoreAsync(requireFresh: false, cancellationToken)).Networks;

    /// <summary>只读读取 Windows WLAN 缓存的附近网络，不调用 WlanScan，避免远控或通话时触发切信道抖动。</summary>
    public Task<IReadOnlyList<WifiNetwork>> GetCachedNetworksAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => ReadCachedNetworks(cancellationToken), cancellationToken);

    private IReadOnlyList<WifiNetwork> ReadCachedNetworks(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LastNativeError = null;
        var openResult = WlanOpenHandle(WlanClientVersion, IntPtr.Zero, out _, out var handle);
        if (openResult != ErrorSuccess)
        {
            LastNativeError = openResult;
            return [];
        }

        try
        {
            var interfaces = EnumerateInterfaces(handle, error => LastNativeError = error);
            var networks = new List<WifiNetwork>();
            foreach (var wlanInterface in interfaces)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var available = GetAvailableNetworks(handle, wlanInterface.InterfaceGuid, requireFresh: false, error => LastNativeError = error);
                if (available is not null) networks.AddRange(available);
            }

            return NormalizeNetworks(networks);
        }
        finally
        {
            WlanCloseHandle(handle, IntPtr.Zero);
        }
    }

    public Task<WifiRecoveryScan> ScanForRecoveryAsync(CancellationToken cancellationToken = default) =>
        ScanCoreAsync(requireFresh: true, cancellationToken);

    private async Task<WifiRecoveryScan> ScanCoreAsync(bool requireFresh, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LastNativeError = null;
        var openResult = WlanOpenHandle(WlanClientVersion, IntPtr.Zero, out _, out var handle);
        if (openResult != ErrorSuccess)
        {
            LastNativeError = openResult;
            return new(WifiScanStatus.Failed, []);
        }

        try
        {
            var interfaces = EnumerateInterfaces(handle, error => LastNativeError = error);
            var (completed, timedOut) = await ScanAndWaitAsync(handle, interfaces, cancellationToken, error => LastNativeError = error);
            cancellationToken.ThrowIfCancellationRequested();
            // 恢复候选只使用此次收到完成通知的接口，避免把缓存或已保存的隐藏配置算成可见。
            var networks = new List<WifiNetwork>();
            var readSucceeded = false;
            foreach (var wlanInterface in interfaces)
            {
                if (requireFresh && !completed.Contains(wlanInterface.InterfaceGuid)) continue;
                var available = GetAvailableNetworks(handle, wlanInterface.InterfaceGuid, requireFresh, error => LastNativeError = error);
                if (available is null) continue;
                readSucceeded = true;
                networks.AddRange(available);
            }

            if (!readSucceeded) return new(timedOut ? WifiScanStatus.TimedOut : WifiScanStatus.Failed, []);
            return new(WifiScanStatus.Completed, NormalizeNetworks(networks));
        }
        finally
        {
            WlanCloseHandle(handle, IntPtr.Zero);
        }
    }

    internal static IReadOnlyList<WifiNetwork> NormalizeNetworks(IEnumerable<WifiNetwork> networks) =>
        networks
            .Where(network => !string.IsNullOrWhiteSpace(network.Ssid))
            .GroupBy(network => network.Ssid)
            .Select(group => group.OrderByDescending(network => network.IsConnectable).ThenByDescending(network => network.SignalPercent).First())
            .OrderByDescending(network => network.SignalPercent)
            .ThenBy(network => network.Ssid)
            .ToList();

    public bool SaveProfile(string ssid, string? password, string authentication)
    {
        return SaveProfile(ssid, ssid, password, authentication);
    }

    public bool SaveProfile(string profileName, string ssid, string? password, string authentication, bool automatic = false)
    {
        var openResult = WlanOpenHandle(WlanClientVersion, IntPtr.Zero, out _, out var handle);
        if (openResult != ErrorSuccess)
        {
            return false;
        }

        try
        {
            var interfaces = EnumerateInterfaces(handle);
            if (interfaces.Count == 0)
            {
                return false;
            }

            string xml;
            try
            {
                xml = NetshWifiClient.BuildWlanProfileXml(profileName, ssid, password, authentication, automatic);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                LastProfileError = ex.Message;
                return false;
            }
            var interfaceGuid = interfaces[0].InterfaceGuid;

            var result = WlanSetProfile(
                handle,
                ref interfaceGuid,
                0, // 0 = no special flags
                xml,
                null,
                true, // overwrite
                IntPtr.Zero,
                out var reasonCode);

            return result == ErrorSuccess;
        }
        finally
        {
            WlanCloseHandle(handle, IntPtr.Zero);
        }
    }

    private static IReadOnlyList<WlanInterfaceInfo> EnumerateInterfaces(IntPtr handle, Action<uint>? reportError = null)
    {
        var result = WlanEnumInterfaces(handle, IntPtr.Zero, out var listPointer);
        try
        {
            if (result != ErrorSuccess || listPointer == IntPtr.Zero)
            {
                if (result != ErrorSuccess) reportError?.Invoke(result);
                return [];
            }

            var numberOfItems = Marshal.ReadInt32(listPointer);
            var current = IntPtr.Add(listPointer, 8);
            var itemSize = Marshal.SizeOf<WlanInterfaceInfo>();
            var interfaces = new List<WlanInterfaceInfo>();
            for (var index = 0; index < numberOfItems; index++)
            {
                var item = Marshal.PtrToStructure<WlanInterfaceInfo>(current);
                interfaces.Add(item);
                current = IntPtr.Add(current, itemSize);
            }

            return interfaces;
        }
        finally
        {
            if (listPointer != IntPtr.Zero) WlanFreeMemory(listPointer);
        }
    }

    private static IReadOnlyList<WifiNetwork>? GetAvailableNetworks(IntPtr handle, Guid interfaceGuid,
        bool requireFresh, Action<uint> reportError)
    {
        var flags = requireFresh ? 0u : WlanAvailableNetworkIncludeAllAdhocProfiles | WlanAvailableNetworkIncludeAllManualHiddenProfiles;
        var result = WlanGetAvailableNetworkList(handle, ref interfaceGuid, flags, IntPtr.Zero, out var listPointer);
        if (result != ErrorSuccess || listPointer == IntPtr.Zero)
        {
            if (result != ErrorSuccess) reportError(result);
            return null;
        }

        try
        {
            return ParseAvailableNetworks(listPointer, requireFresh);
        }
        finally
        {
            WlanFreeMemory(listPointer);
        }
    }

    /// <summary>解析 WLAN_AVAILABLE_NETWORK_LIST；恢复扫描只保留本次扫描实际看到的网络。</summary>
    internal static List<WifiNetwork> ParseAvailableNetworks(IntPtr listPointer, bool requireFresh)
    {
        var numberOfItems = Marshal.ReadInt32(listPointer);
        var itemSize = Marshal.SizeOf<WlanAvailableNetwork>();
        var networks = new List<WifiNetwork>();

        for (var index = 0; index < numberOfItems; index++)
        {
            // 按序号定位条目；跳过条目时不能停留在原地址，否则会漏掉其后的全部网络。
            var item = Marshal.PtrToStructure<WlanAvailableNetwork>(IntPtr.Add(listPointer, 8 + index * itemSize));
            if (requireFresh && item.NumberOfBssids == 0) continue;
            var ssid = DecodeSsid(item.Dot11Ssid);
            networks.Add(new WifiNetwork(
                ssid,
                (int)item.WlanSignalQuality,
                FormatAuth(item.Dot11DefaultAuthAlgorithm),
                FormatCipher(item.Dot11DefaultCipherAlgorithm),
                item.SecurityEnabled,
                item.NetworkConnectable));
        }

        return networks;
    }

    private static async Task<(HashSet<Guid> Completed, bool TimedOut)> ScanAndWaitAsync(
        IntPtr handle,
        IReadOnlyList<WlanInterfaceInfo> interfaces,
        CancellationToken cancellationToken, Action<uint>? reportError = null)
    {
        if (interfaces.Count == 0)
        {
            return ([], false);
        }

        var completed = new HashSet<Guid>();
        var pending = interfaces.Select(wlanInterface => wlanInterface.InterfaceGuid).ToHashSet();
        var syncRoot = new object();
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        WlanNotificationCallback? callback = (ref WlanNotificationData notificationData, IntPtr _) =>
        {
            if ((notificationData.NotificationSource & WlanNotificationSourceAcm) == 0)
            {
                return;
            }

            if (notificationData.NotificationCode is not (WlanNotificationAcmScanComplete or WlanNotificationAcmScanFail))
            {
                return;
            }

            lock (syncRoot)
            {
                if (!pending.Remove(notificationData.InterfaceGuid)) return;
                if (notificationData.NotificationCode == WlanNotificationAcmScanComplete)
                    completed.Add(notificationData.InterfaceGuid);
                if (pending.Count == 0) completion.TrySetResult(true);
            }
        };

        var notificationResult = WlanRegisterNotification(
            handle,
            WlanNotificationSourceAcm,
            false,
            callback,
            IntPtr.Zero,
            IntPtr.Zero,
            out _);
        var notificationRegistered = notificationResult == ErrorSuccess;

        try
        {
            foreach (var wlanInterface in interfaces)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var interfaceGuid = wlanInterface.InterfaceGuid;
                var scanResult = WlanScan(handle, ref interfaceGuid, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                if (scanResult != ErrorSuccess)
                {
                    reportError?.Invoke(scanResult);
                    lock (syncRoot)
                    {
                        pending.Remove(interfaceGuid);
                    }
                }
            }

            lock (syncRoot)
            {
                if (pending.Count == 0)
                {
                    completion.TrySetResult(true);
                }
            }

            if (!notificationRegistered)
            {
                await Task.Delay(ScanFallbackDelay, cancellationToken);
                return ([], false);
            }

            using var timeout = new CancellationTokenSource(ScanNotificationTimeout);
            using var timeoutRegistration = timeout.Token.Register(
                static state => ((TaskCompletionSource<bool>)state!).TrySetResult(true),
                completion);
            using var cancellationRegistration = cancellationToken.Register(
                static state => ((TaskCompletionSource<bool>)state!).TrySetCanceled(),
                completion);

            await completion.Task.ConfigureAwait(false);
            lock (syncRoot) return (new HashSet<Guid>(completed), timeout.IsCancellationRequested);
        }
        finally
        {
            if (notificationRegistered)
            {
                WlanRegisterNotification(handle, 0, false, null, IntPtr.Zero, IntPtr.Zero, out _);
            }

            GC.KeepAlive(callback);
        }
    }

    internal static string DecodeSsid(Dot11Ssid ssid)
    {
        var length = Math.Min((int)ssid.SsidLength, ssid.SsidBytes.Length);
        return Encoding.UTF8.GetString(ssid.SsidBytes, 0, length);
    }

    private static string FormatAuth(Dot11AuthAlgorithm value)
    {
        return value switch
        {
            Dot11AuthAlgorithm.Open => "Open",
            Dot11AuthAlgorithm.Wpa => "WPA",
            Dot11AuthAlgorithm.WpaPsk => "WPA-PSK",
            Dot11AuthAlgorithm.WpaNone => "WPA-None",
            Dot11AuthAlgorithm.Rsna => "WPA2",
            Dot11AuthAlgorithm.RsnaPsk => "WPA2-PSK",
            Dot11AuthAlgorithm.Wpa3 => "WPA3",
            Dot11AuthAlgorithm.Wpa3Sae => "WPA3-SAE",
            Dot11AuthAlgorithm.Owe => "OWE",
            _ => value.ToString()
        };
    }

    private static string FormatCipher(Dot11CipherAlgorithm value)
    {
        return value switch
        {
            Dot11CipherAlgorithm.None => "None",
            Dot11CipherAlgorithm.Wep40 => "WEP-40",
            Dot11CipherAlgorithm.Tkip => "TKIP",
            Dot11CipherAlgorithm.Ccmp => "AES/CCMP",
            Dot11CipherAlgorithm.Wep104 => "WEP-104",
            Dot11CipherAlgorithm.Gcmp => "GCMP",
            Dot11CipherAlgorithm.Gcmp256 => "GCMP-256",
            Dot11CipherAlgorithm.Ccmp256 => "CCMP-256",
            _ => value.ToString()
        };
    }

    [DllImport("wlanapi.dll")]
    private static extern uint WlanOpenHandle(
        uint clientVersion,
        IntPtr reserved,
        out uint negotiatedVersion,
        out IntPtr clientHandle);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanCloseHandle(IntPtr clientHandle, IntPtr reserved);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanEnumInterfaces(
        IntPtr clientHandle,
        IntPtr reserved,
        out IntPtr interfaceList);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanScan(
        IntPtr clientHandle,
        ref Guid interfaceGuid,
        IntPtr dot11Ssid,
        IntPtr ieData,
        IntPtr reserved);

    [DllImport("wlanapi.dll", ExactSpelling = true)]
    private static extern uint WlanConnect(IntPtr clientHandle, ref Guid interfaceGuid,
        ref WlanConnectionParameters parameters, IntPtr reserved);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanGetAvailableNetworkList(
        IntPtr clientHandle,
        ref Guid interfaceGuid,
        uint flags,
        IntPtr reserved,
        out IntPtr availableNetworkList);

    [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)]
    private static extern uint WlanSetProfile(
        IntPtr clientHandle,
        ref Guid interfaceGuid,
        uint flags,
        [MarshalAs(UnmanagedType.LPWStr)] string profileXml,
        [MarshalAs(UnmanagedType.LPWStr)] string? allUserProfileSecurityDescriptor,
        bool overwrite,
        IntPtr reserved,
        out uint reasonCode);

    [DllImport("wlanapi.dll")]
    private static extern void WlanFreeMemory(IntPtr memory);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanRegisterNotification(
        IntPtr clientHandle,
        uint notificationSource,
        bool ignoreDuplicate,
        WlanNotificationCallback? notificationCallback,
        IntPtr callbackContext,
        IntPtr reserved,
        out uint previousNotificationSource);

    private delegate void WlanNotificationCallback(ref WlanNotificationData notificationData, IntPtr context);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WlanInterfaceInfo
    {
        public Guid InterfaceGuid;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string InterfaceDescription;

        public uint InterfaceState;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WlanNotificationData
    {
        public uint NotificationSource;
        public uint NotificationCode;
        public Guid InterfaceGuid;
        public uint DataSize;
        public IntPtr DataPtr;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WlanConnectionParameters
    {
        public uint ConnectionMode;
        [MarshalAs(UnmanagedType.LPWStr)] public string ProfileName;
        public IntPtr Ssid;
        public IntPtr DesiredBssids;
        public uint BssType;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Dot11Ssid
    {
        public uint SsidLength;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] SsidBytes;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct WlanAvailableNetwork
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string ProfileName;

        public Dot11Ssid Dot11Ssid;
        public uint Dot11BssType;
        public uint NumberOfBssids;

        [MarshalAs(UnmanagedType.Bool)]
        public bool NetworkConnectable;

        public uint NotConnectableReason;
        public uint NumberOfPhyTypes;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
        public uint[] Dot11PhyTypes;

        [MarshalAs(UnmanagedType.Bool)]
        public bool MorePhyTypes;

        public uint WlanSignalQuality;

        [MarshalAs(UnmanagedType.Bool)]
        public bool SecurityEnabled;

        public Dot11AuthAlgorithm Dot11DefaultAuthAlgorithm;
        public Dot11CipherAlgorithm Dot11DefaultCipherAlgorithm;
        public uint Flags;
        public uint Reserved;
    }

    internal enum Dot11AuthAlgorithm : uint
    {
        Open = 1,
        SharedKey = 2,
        Wpa = 3,
        WpaPsk = 4,
        WpaNone = 5,
        Rsna = 6,
        RsnaPsk = 7,
        Wpa3 = 8,
        Wpa3Sae = 9,
        Owe = 10
    }

    internal enum Dot11CipherAlgorithm : uint
    {
        None = 0x00,
        Wep40 = 0x01,
        Tkip = 0x02,
        Ccmp = 0x04,
        Wep104 = 0x05,
        Gcmp = 0x08,
        Gcmp256 = 0x09,
        Ccmp256 = 0x0A,
        Wep = 0x101
    }
}
