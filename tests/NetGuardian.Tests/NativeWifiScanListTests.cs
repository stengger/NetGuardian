using System.Runtime.InteropServices;
using System.Text;
using NetGuardian.Core.Wifi;
using Xunit;
using Network = NetGuardian.Core.Wifi.NativeWifiScanner.WlanAvailableNetwork;

namespace NetGuardian.Tests;

public sealed class NativeWifiScanListTests
{
    [Fact]
    public void 恢复扫描跳过未实际看到的网络后仍保留后续网络()
    {
        var networks = Parse(requireFresh: true, Item("主网", 1), Item("缓存旧网", 0), Item("备用网", 2));
        Assert.Equal(["主网", "备用网"], networks.Select(network => network.Ssid));
    }

    [Fact]
    public void 恢复扫描连续跳过多个条目时不会重复读取同一条目()
    {
        var networks = Parse(requireFresh: true, Item("旧网甲", 0), Item("旧网乙", 0), Item("可见网", 3), Item("旧网丙", 0));
        Assert.Equal(["可见网"], networks.Select(network => network.Ssid));
    }

    [Fact]
    public void 普通扫描保留全部条目及其属性()
    {
        var networks = Parse(requireFresh: false, Item("甲", 1, quality: 70), Item("乙", 0, quality: 40));
        Assert.Equal(["甲", "乙"], networks.Select(network => network.Ssid));
        Assert.Equal([70, 40], networks.Select(network => network.SignalPercent));
        Assert.All(networks, network => Assert.Equal("WPA2-PSK", network.Authentication));
    }

    private static List<NetGuardian.Core.Models.WifiNetwork> Parse(bool requireFresh, params Network[] items)
    {
        var itemSize = Marshal.SizeOf<Network>();
        var list = Marshal.AllocHGlobal(8 + items.Length * itemSize);
        try
        {
            Marshal.WriteInt32(list, items.Length);
            Marshal.WriteInt32(list, 4, 0);
            for (var index = 0; index < items.Length; index++)
                Marshal.StructureToPtr(items[index], IntPtr.Add(list, 8 + index * itemSize), false);
            return NativeWifiScanner.ParseAvailableNetworks(list, requireFresh);
        }
        finally
        {
            Marshal.FreeHGlobal(list);
        }
    }

    private static Network Item(string ssid, uint bssids, uint quality = 80)
    {
        var bytes = Encoding.UTF8.GetBytes(ssid);
        var padded = new byte[32];
        bytes.CopyTo(padded, 0);
        return new Network
        {
            ProfileName = ssid,
            Dot11Ssid = new NativeWifiScanner.Dot11Ssid { SsidLength = (uint)bytes.Length, SsidBytes = padded },
            Dot11BssType = 1,
            NumberOfBssids = bssids,
            NetworkConnectable = true,
            Dot11PhyTypes = new uint[8],
            WlanSignalQuality = quality,
            SecurityEnabled = true,
            Dot11DefaultAuthAlgorithm = NativeWifiScanner.Dot11AuthAlgorithm.RsnaPsk,
            Dot11DefaultCipherAlgorithm = NativeWifiScanner.Dot11CipherAlgorithm.Ccmp
        };
    }
}
