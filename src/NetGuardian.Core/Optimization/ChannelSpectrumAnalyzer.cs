using NetGuardian.Core.Models;
using NetGuardian.Core.Wifi;
using static NetGuardian.Core.Wifi.WifiInformationElementParser;

namespace NetGuardian.Core.Optimization;

public enum SpectrumHealth { Good, Moderate, Congested }

public sealed record ChannelInterference(int PrimaryChannel, int ChannelWidthMhz, int CoveredChannelStart,
    int CoveredChannelEnd, double InterferencePower, bool IsDfs);

public sealed record ChannelRecommendation(int PrimaryChannel, int ChannelWidthMhz, LocalizedOptimizationText Reason);

public sealed record BandSpectrumAnalysis(string Band, IReadOnlyList<ChannelInterference> Channels,
    ChannelRecommendation? Recommendation);

public sealed record DualBandMergedSsid(string Ssid, WifiBssEntry TwoPointFourGhz, WifiBssEntry FiveGhz,
    int RssiDifferenceDb, bool SameOui);

public sealed record SpectrumAnalysisResult(WifiBssEntry? CurrentBss, SpectrumHealth? Health,
    BandSpectrumAnalysis TwoPointFourGhz, BandSpectrumAnalysis FiveGhz, IReadOnlyList<WifiBssEntry> StrongInterferers,
    bool Has160MhzInterference, IReadOnlyList<DualBandMergedSsid> MergedSsids, IReadOnlyList<WifiBssEntry> Entries)
{
    public ChannelRecommendation? Recommendation => CurrentBss?.Band switch
    {
        Band24 => TwoPointFourGhz.Recommendation,
        Band5 => FiveGhz.Recommendation,
        _ => null
    };
}

public sealed class ChannelSpectrumAnalyzer
{
    private static readonly int[] Recommended24 = [1, 6, 11];
    private static readonly int[] Channels5 = [36, 40, 44, 48, 52, 56, 60, 64, 149, 153, 157, 161, 165];
    private static readonly double[] Overlap24 = [1, 0.8, 0.6, 0.4, 0.2];
    private static readonly double AcceptablePower = Power(-72);
    private static readonly double NearTiePower = Power(-80);

    public SpectrumAnalysisResult Analyze(IReadOnlyList<WifiBssEntry> bssEntries,
        WifiConnectionInfo? currentConnection, bool preferAppleAwdlChannel149 = false)
    {
        var current = FindCurrent(bssEntries, currentConnection);
        var entries = bssEntries.Select(entry => entry with
        {
            IsCurrentConnection = current is not null &&
                (ReferenceEquals(entry, current) || SameBssid(entry, current))
        }).ToArray();
        var markedCurrent = current is null ? null : current with { IsCurrentConnection = true };
        var external = entries.Where(entry => !entry.IsCurrentConnection && entry.PrimaryChannel > 0).ToArray();
        var strong = current is null ? [] : external
            .Where(entry => entry.Band == current.Band && Overlap(current, entry) > 0 &&
                (entry.RssiDbm >= current.RssiDbm - 8 || entry.RssiDbm >= -65))
            .OrderByDescending(entry => entry.RssiDbm).ToArray();
        var wideInterference = strong.Any(entry => entry.ChannelWidthMhz == 160);
        SpectrumHealth? health = current is null ? null
            : wideInterference || strong.Length >= 2 || current.RssiDbm < -75 ? SpectrumHealth.Congested
            : strong.Length == 1 || current.RssiDbm < -67 ? SpectrumHealth.Moderate : SpectrumHealth.Good;

        return new(markedCurrent, health, Analyze24(external), Analyze5(external, preferAppleAwdlChannel149),
            strong, wideInterference, FindMergedSsids(entries), entries);
    }

    private static WifiBssEntry? FindCurrent(IReadOnlyList<WifiBssEntry> entries, WifiConnectionInfo? connection)
    {
        if (connection is null)
            return entries.Where(entry => entry.IsCurrentConnection).MaxBy(entry => entry.RssiDbm);
        if (!connection.Connected) return null;

        var matches = string.IsNullOrWhiteSpace(connection.Bssid)
            ? entries.Where(entry => !string.IsNullOrWhiteSpace(connection.Ssid) &&
                entry.Ssid == connection.Ssid && entry.PrimaryChannel == connection.Channel)
            : entries.Where(entry => string.Equals(entry.Bssid, connection.Bssid, StringComparison.OrdinalIgnoreCase));
        return matches.OrderByDescending(entry => entry.Band == connection.Band)
            .ThenByDescending(entry => entry.PrimaryChannel == connection.Channel)
            .ThenByDescending(entry => entry.IsCurrentConnection).ThenByDescending(entry => entry.RssiDbm).FirstOrDefault();
    }

    private static BandSpectrumAnalysis Analyze24(IReadOnlyList<WifiBssEntry> external)
    {
        var neighbors = external.Where(entry => entry.Band == Band24).ToArray();
        var channels = Enumerable.Range(1, 13).Select(channel => Score(Band24, channel, 20, channel, channel, neighbors)).ToArray();
        var best = channels.Where(item => Recommended24.Contains(item.PrimaryChannel)).MinBy(item => item.InterferencePower)!;
        return new(Band24, channels, new(best.PrimaryChannel, 20,
            new("在信道 1、6、11 中，该信道的同频与邻频干扰最低。",
                "This channel has the lowest combined co-channel and adjacent-channel interference among channels 1, 6 and 11.")));
    }

    private static BandSpectrumAnalysis Analyze5(IReadOnlyList<WifiBssEntry> external, bool preferAwdl)
    {
        var neighbors = external.Where(entry => entry.Band == Band5).ToArray();
        var channels = Channels5.Select(channel => Score(Band5, channel, 20, channel, channel, neighbors)).ToList();
        foreach (var first in new[] { 36, 44, 52, 60, 149, 157 })
            channels.Add(Score(Band5, first, 40, first, first + 4, neighbors));
        foreach (var first in new[] { 36, 52, 149 })
        {
            var block = Score(Band5, first, 80, first, first + 12, neighbors);
            channels.Add(block);
            if (!block.IsDfs) channels.Add(block with { PrimaryChannel = first + 8 });
        }

        var awdl = channels.Single(item => item.PrimaryChannel == 149 && item.ChannelWidthMhz == 80);
        var best = channels.Where(item => item.ChannelWidthMhz == 80 && !item.IsDfs).MinBy(item => item.InterferencePower)!;
        if (preferAwdl && awdl.InterferencePower <= AcceptablePower && awdl.InterferencePower <= best.InterferencePower * 1.25 + NearTiePower)
            return new(Band5, channels, new(149, 80,
                new("信道 149 的干扰可接受，且与其他非 DFS 80 MHz 候选接近，可对齐 Apple AWDL。",
                    "Channel 149 has acceptable interference close to the other non-DFS 80 MHz option and aligns with Apple AWDL.")));

        LocalizedOptimizationText reason;
        if (best.InterferencePower <= AcceptablePower)
        {
            reason = new("该非 DFS 80 MHz 频段的重叠干扰最低。", "This non-DFS 80 MHz block has the lowest overlapping interference.");
        }
        else
        {
            var narrower = channels.Where(item => item.ChannelWidthMhz < 80)
                .OrderBy(item => item.InterferencePower)
                .ThenBy(item => item.IsDfs).ThenByDescending(item => item.ChannelWidthMhz).First();
            if (narrower.InterferencePower < best.InterferencePower)
            {
                best = narrower;
                reason = new("非 DFS 80 MHz 频段干扰较强，缩窄带宽可减少重叠。",
                    "Narrower bandwidth reduces overlap when the non-DFS 80 MHz blocks are congested.");
            }
            else
            {
                reason = new("候选频段均有较强干扰，该非 DFS 80 MHz 频段的评分最低。",
                    "The candidate blocks have elevated interference. This non-DFS 80 MHz block has the lowest score.");
            }
        }

        return new(Band5, channels, new(best.PrimaryChannel, best.ChannelWidthMhz, reason));
    }

    private static ChannelInterference Score(string band, int primary, int width, int start, int end,
        IReadOnlyList<WifiBssEntry> external)
    {
        var power = external.Sum(entry => Power(entry.RssiDbm) *
            (band == Band24 ? Weight24(primary, entry) : CountOverlap(start, end, entry) / (width / 20d)));
        return new(primary, width, start, end, power, band == Band5 && start is >= 52 and <= 64);
    }

    private static double Overlap(WifiBssEntry current, WifiBssEntry neighbor)
    {
        if (current.Band == Band24)
        {
            var weight = Weight24(current.CoveredChannelStart, neighbor);
            return current.ChannelWidthMhz == 40 ? Math.Max(weight, Weight24(current.CoveredChannelEnd, neighbor)) : weight;
        }

        var overlap = CountOverlap(current.CoveredChannelStart, current.CoveredChannelEnd, neighbor);
        if (current.SecondaryCenterChannel is int other)
            overlap += CountOverlap(other - 6, other + 6, neighbor);
        return overlap;
    }

    private static double Weight24(int channel, WifiBssEntry entry)
    {
        var distance = Math.Abs(channel - entry.CoveredChannelStart);
        if (entry.ChannelWidthMhz == 40)
            distance = Math.Min(distance, Math.Abs(channel - entry.CoveredChannelEnd));
        return distance < Overlap24.Length ? Overlap24[distance] : 0;
    }

    private static int CountOverlap(int start, int end, WifiBssEntry entry)
    {
        var overlap = 0;
        for (var channel = start; channel <= end; channel += 4)
        {
            if (Contains(channel, entry.CoveredChannelStart, entry.CoveredChannelEnd) ||
                entry.SecondaryCenterChannel is int other && Contains(channel, other - 6, other + 6))
                overlap++;
        }
        return overlap;
    }

    private static bool Contains(int channel, int start, int end) =>
        channel >= start && channel <= end && (channel - start) % 4 == 0;

    private static double Power(int rssiDbm) => Math.Pow(10, rssiDbm / 10d);

    private static bool SameBssid(WifiBssEntry first, WifiBssEntry second) =>
        !string.IsNullOrWhiteSpace(first.Bssid) && string.Equals(first.Bssid, second.Bssid, StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<DualBandMergedSsid> FindMergedSsids(IEnumerable<WifiBssEntry> entries)
    {
        var results = new List<DualBandMergedSsid>();
        foreach (var group in entries.Where(entry => !string.IsNullOrWhiteSpace(entry.Ssid)).GroupBy(entry => entry.Ssid))
        {
            var low = group.Where(entry => entry.Band == Band24).MaxBy(entry => entry.RssiDbm);
            var high = group.Where(entry => entry.Band == Band5).MaxBy(entry => entry.RssiDbm);
            if (low is null || high is null) continue;
            var sameOui = low.Bssid.Length == 17 && high.Bssid.Length == 17 &&
                low.Bssid.AsSpan(0, 8).Equals(high.Bssid.AsSpan(0, 8), StringComparison.OrdinalIgnoreCase);
            results.Add(new(group.Key, low, high, Math.Abs(low.RssiDbm - high.RssiDbm), sameOui));
        }
        return results;
    }
}
