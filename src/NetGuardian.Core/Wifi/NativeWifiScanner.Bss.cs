using System.Runtime.InteropServices;
using NetGuardian.Core.Models;

namespace NetGuardian.Core.Wifi;

public sealed partial class NativeWifiScanner : IWifiBssScanner
{
    private const uint Dot11BssTypeAny = 3;
    private const uint WlanCurrentConnection = 7;
    private const int BssListHeaderSize = 8;
    private const int MaxInformationElementBytes = 2324;

    public async Task<IReadOnlyList<WifiBssEntry>> ScanBssListAsync(bool triggerFreshScan = true, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LastNativeError = null;
        var result = WlanOpenHandle(WlanClientVersion, IntPtr.Zero, out _, out var handle);
        if (result != ErrorSuccess)
        {
            LastNativeError = result;
            return [];
        }

        try
        {
            var interfaces = EnumerateInterfaces(handle, error => LastNativeError = error);
            if (triggerFreshScan)
                await ScanAndWaitAsync(handle, interfaces, cancellationToken, error => LastNativeError = error).ConfigureAwait(false);

            var entries = new List<WifiBssEntry>();
            foreach (var wlanInterface in interfaces)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var interfaceGuid = wlanInterface.InterfaceGuid;
                result = WlanGetNetworkBssList(handle, ref interfaceGuid, IntPtr.Zero, Dot11BssTypeAny, false, IntPtr.Zero, out var list);
                try
                {
                    if (result != ErrorSuccess) LastNativeError = result;
                    if (result == ErrorSuccess && list != IntPtr.Zero)
                        entries.AddRange(ParseBssList(list, GetConnectedBssid(handle, interfaceGuid)));
                }
                finally
                {
                    if (list != IntPtr.Zero) WlanFreeMemory(list);
                }
            }

            return entries.GroupBy(entry => (entry.Bssid, entry.FrequencyMhz))
                .Select(group => group.OrderByDescending(entry => entry.IsCurrentConnection).ThenByDescending(entry => entry.RssiDbm).First())
                .OrderByDescending(entry => entry.RssiDbm)
                .ToArray();
        }
        finally
        {
            WlanCloseHandle(handle, IntPtr.Zero);
        }
    }

    internal static IReadOnlyList<WifiBssEntry> ParseBssList(IntPtr list, string? connectedBssid)
    {
        var totalSize = Marshal.ReadInt32(list);
        if (totalSize < BssListHeaderSize) return [];

        var count = Marshal.ReadInt32(list, 4);
        var entrySize = Marshal.SizeOf<WlanBssEntry>();
        if (count < 0 || count > (totalSize - BssListHeaderSize) / entrySize) return [];

        var entries = new List<WifiBssEntry>(count);
        var entriesEnd = BssListHeaderSize + count * entrySize;
        for (var index = 0; index < count; index++)
        {
            var offset = BssListHeaderSize + index * entrySize;
            var entry = Marshal.PtrToStructure<WlanBssEntry>(IntPtr.Add(list, offset));
            var ieStart = (long)offset + entry.IeOffset;
            byte[] elements = [];
            // IE 偏移以条目为基准，整个缓冲区的大小包含所有固定条目以及 IE 数据。
            if (entry.IeSize is > 0 and <= MaxInformationElementBytes &&
                ieStart >= entriesEnd && ieStart + entry.IeSize <= totalSize)
            {
                elements = new byte[(int)entry.IeSize];
                Marshal.Copy(IntPtr.Add(list, (int)ieStart), elements, 0, elements.Length);
            }

            var bssid = FormatBssid(entry.Bssid);
            var frequency = (int)(entry.FrequencyKhz / 1000);
            var (band, primary) = WifiInformationElementParser.GetChannel(frequency);
            var layout = WifiInformationElementParser.Parse(band, primary, elements);
            entries.Add(new(DecodeSsid(entry.Ssid with { SsidLength = Math.Min(entry.Ssid.SsidLength, 32u) }),
                bssid, band, frequency, primary, layout.Center, layout.Width, layout.Start, layout.End, entry.Rssi,
                (int)Math.Min(entry.LinkQuality, 100u), FormatPhy(entry.PhyType, band),
                string.Equals(bssid, connectedBssid, StringComparison.OrdinalIgnoreCase), layout.SecondaryCenter));
        }

        return entries;
    }

    private static string? GetConnectedBssid(IntPtr handle, Guid interfaceGuid)
    {
        var result = WlanQueryInterface(handle, ref interfaceGuid, WlanCurrentConnection, IntPtr.Zero, out var size, out var data, out _);
        try
        {
            if (result != ErrorSuccess || data == IntPtr.Zero || size < Marshal.SizeOf<WlanConnectedBssid>()) return null;
            var connection = Marshal.PtrToStructure<WlanConnectedBssid>(data);
            return connection.State == 1 ? FormatBssid(connection.Bssid) : null;
        }
        finally
        {
            if (data != IntPtr.Zero) WlanFreeMemory(data);
        }
    }

    private static string FormatBssid(byte[] bytes) => BitConverter.ToString(bytes).Replace('-', ':');

    private static string FormatPhy(uint phy, string band) => phy switch
    {
        1 => "802.11 FHSS",
        2 => "802.11 DSSS",
        3 => "802.11 IR",
        4 => "802.11a",
        5 => "802.11b",
        6 => "802.11g",
        7 => "Wi-Fi 4",
        8 => "Wi-Fi 5",
        9 => "802.11ad",
        10 => band == WifiInformationElementParser.Band6 ? "Wi-Fi 6E" : "Wi-Fi 6",
        11 => "Wi-Fi 7",
        _ => "未知"
    };

    [DllImport("wlanapi.dll", ExactSpelling = true)]
    private static extern uint WlanGetNetworkBssList(IntPtr clientHandle, ref Guid interfaceGuid, IntPtr ssid,
        uint bssType, [MarshalAs(UnmanagedType.Bool)] bool securityEnabled, IntPtr reserved, out IntPtr bssList);

    [StructLayout(LayoutKind.Sequential)]
    private struct WlanRateSet
    {
        public uint Length;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 126)] public ushort[] Rates;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WlanBssEntry
    {
        public Dot11Ssid Ssid;
        public uint PhyId;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 6)] public byte[] Bssid;
        public uint BssType;
        public uint PhyType;
        public int Rssi;
        public uint LinkQuality;
        public byte InRegDomain;
        public ushort BeaconPeriod;
        public ulong Timestamp;
        public ulong HostTimestamp;
        public ushort CapabilityInformation;
        public uint FrequencyKhz;
        public WlanRateSet RateSet;
        public uint IeOffset;
        public uint IeSize;
    }

    // 只映射 WLAN_CONNECTION_ATTRIBUTES 与 WLAN_ASSOCIATION_ATTRIBUTES 到 BSSID 为止的字段。
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WlanConnectedBssid
    {
        public uint State;
        public uint ConnectionMode;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string ProfileName;
        public Dot11Ssid Ssid;
        public uint BssType;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 6)] public byte[] Bssid;
    }
}
