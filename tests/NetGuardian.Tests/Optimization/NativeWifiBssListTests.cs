using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using NetGuardian.Core.Wifi;
using Xunit;

namespace NetGuardian.Tests.Optimization;

public sealed class NativeWifiBssListTests
{
    [Fact]
    public void 原生列表读取多个条目的RSSI频率相对IE偏移和当前BSSID()
    {
        const int firstEntry = 8, entrySize = 360;
        const int secondEntry = firstEntry + entrySize;
        const int elementsStart = secondEntry + entrySize;
        var buffer = new byte[elementsStart + 7];
        Write32(buffer, 0, buffer.Length);
        Write32(buffer, 4, 2);

        WriteEntry(buffer.AsSpan(firstEntry, entrySize), "邻网", 1, -52, 5180000, 8);
        Write32(buffer, firstEntry + 352, int.MaxValue);
        Write32(buffer, firstEntry + 356, 7);
        WriteEntry(buffer.AsSpan(secondEntry, entrySize), "当前网", 2, -60, 5240000, 8);
        Write32(buffer, secondEntry + 352, elementsStart - secondEntry);
        Write32(buffer, secondEntry + 356, 7);
        byte[] elements = [192, 5, 1, 42, 0, 0, 0];
        elements.CopyTo(buffer, elementsStart);

        var pointer = Marshal.AllocHGlobal(buffer.Length);
        try
        {
            Marshal.Copy(buffer, 0, pointer, buffer.Length);
            var entries = NativeWifiScanner.ParseBssList(pointer, "aa:bb:cc:dd:ee:02");

            Assert.Collection(entries,
                entry => Assert.Equal(("邻网", 36, -52, 20, false), (entry.Ssid, entry.PrimaryChannel, entry.RssiDbm,
                    entry.ChannelWidthMhz, entry.IsCurrentConnection)),
                entry => Assert.Equal(("当前网", "AA:BB:CC:DD:EE:02", 5240, 48, 42, 80, 36, 48, -60, 100, "Wi-Fi 5", true),
                    (entry.Ssid, entry.Bssid, entry.FrequencyMhz, entry.PrimaryChannel, entry.CenterChannel, entry.ChannelWidthMhz,
                    entry.CoveredChannelStart, entry.CoveredChannelEnd, entry.RssiDbm, entry.LinkQualityPercent, entry.PhyType,
                    entry.IsCurrentConnection)));

            Marshal.WriteInt32(pointer, 4, 3);
            Assert.Empty(NativeWifiScanner.ParseBssList(pointer, null));
        }
        finally
        {
            Marshal.FreeHGlobal(pointer);
        }
    }

    private static void WriteEntry(Span<byte> buffer, string ssid, byte bssidSuffix, int rssi, int frequency, int phy)
    {
        var bytes = Encoding.UTF8.GetBytes(ssid);
        Write32(buffer, 0, bytes.Length);
        bytes.CopyTo(buffer[4..]);
        byte[] bssid = [0xAA, 0xBB, 0xCC, 0xDD, 0xEE, bssidSuffix];
        bssid.CopyTo(buffer[40..]);
        Write32(buffer, 48, 1);
        Write32(buffer, 52, phy);
        Write32(buffer, 56, rssi);
        Write32(buffer, 60, 105);
        Write32(buffer, 92, frequency);
    }

    private static void Write32(Span<byte> buffer, int offset, int value) =>
        BinaryPrimitives.WriteInt32LittleEndian(buffer[offset..], value);
}
