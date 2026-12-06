using NetGuardian.Core.Models;
using NetGuardian.Core.Optimization;
using NetGuardian.Core.Wifi;
using Xunit;

namespace NetGuardian.Tests.Optimization;

public sealed class ChannelSpectrumAnalyzerTests
{
    [Fact]
    public void 强160兆赫邻居压制当前连接时推荐高频段80兆赫()
    {
        var result = new ChannelSpectrumAnalyzer().Analyze(
            [Entry("当前", "AA:BB:CC:00:00:01", "5 GHz", 48, -54, 36, 48, 80),
             Entry("邻居", "DD:EE:FF:00:00:01", "5 GHz", 36, -52, 36, 64, 160)],
            new(true, true, "当前", Bssid: "aa:bb:cc:00:00:01"));

        Assert.True(result.Has160MhzInterference);
        Assert.True(result.CurrentBss!.IsCurrentConnection);
        Assert.Equal(-52, Assert.Single(result.StrongInterferers).RssiDbm);
        Assert.Equal((149, 80), (result.FiveGhz.Recommendation!.PrimaryChannel, result.FiveGhz.Recommendation.ChannelWidthMhz));
        Assert.Equal(SpectrumHealth.Congested, result.Health);
    }

    [Fact]
    public void 二点四吉赫邻频按距离衰减并从标准信道推荐()
    {
        var result = new ChannelSpectrumAnalyzer().Analyze([Entry("邻居", "AA:BB:CC:00:00:01", "2.4 GHz", 3, -50, 3, 3)], null);
        var band = result.TwoPointFourGhz;

        Assert.Equal(13, band.Channels.Count);
        Assert.True(band.Channels.Single(item => item.PrimaryChannel == 1).InterferencePower >
                    band.Channels.Single(item => item.PrimaryChannel == 6).InterferencePower);
        Assert.Equal(11, band.Recommendation!.PrimaryChannel);
    }

    [Fact]
    public void 双频合一保留两频段地址信号差及OUI线索()
    {
        var result = new ChannelSpectrumAnalyzer().Analyze(
            [Entry("同名", "A0:BB:CC:00:00:01", "2.4 GHz", 1, -53, 1, 1),
             Entry("同名", "a0:bb:cc:00:00:02", "5 GHz", 44, -60, 44, 44)],
            new(true, true, "同名", Band: "5 GHz", Channel: 44));

        var merged = Assert.Single(result.MergedSsids);
        Assert.Equal(7, merged.RssiDifferenceDb);
        Assert.True(merged.SameOui);
        Assert.Equal(44, result.CurrentBss!.PrimaryChannel);
    }

    [Fact]
    public void 空闲信道分值相同且开启偏好时选择AWDL信道()
    {
        var analyzer = new ChannelSpectrumAnalyzer();
        var entries = new[] { Entry("当前", "A0:BB:CC:00:00:01", "5 GHz", 36, -55, 36, 48, 80) };
        var connection = new WifiConnectionInfo(true, true, "当前", Band: "5 GHz", Channel: 36);
        Assert.Equal(36, analyzer.Analyze(entries, connection).FiveGhz.Recommendation!.PrimaryChannel);
        var recommendation = analyzer.Analyze(entries, connection, preferAppleAwdlChannel149: true).FiveGhz.Recommendation!;
        Assert.Equal(149, recommendation.PrimaryChannel);
        Assert.Contains("Apple AWDL", recommendation.Reason.Zh);
    }

    internal static WifiBssEntry Entry(string ssid, string bssid, string band, int channel, int rssi, int start, int end, int width = 20)
        => new(ssid, bssid, band, 0, channel, (start + end) / 2, width, start, end, rssi, 75, "Wi-Fi 6", false);
}
