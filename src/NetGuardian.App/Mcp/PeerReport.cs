using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NetGuardian.Core.PeerDiagnostics;

namespace NetGuardian.App.Mcp;

internal static class PeerReport
{
    private static object Sample(Reading r) => new
    {
        at = r.At, exit = r.Exit.ToString(), route = r.Route,
        gatewayMs = r.Gateway, publicAMs = r.PublicA, publicBMs = r.PublicB, wifiPercent = r.Signal,
        upMbps = Mbps(r.Up), downMbps = Mbps(r.Down), cpuPercent = r.Cpu, samplingDelayMs = r.Delay, app = r.App.ToString()
    };

    private static double? Mbps(double? bytesPerSecond) =>
        bytesPerSecond is { } n ? Math.Round(n * 8.0 / 1_000_000, 3) : null;

    private static object? DeliveryWindow(Delivery? d) => d == null ? null : new { missing = d.Missing, sent = d.Sent };

    public static object Describe(Frame frame)
    {
        var link = frame.Direct;
        var direct = link?.EffectiveMode == LinkMode.Direct ? link : null;
        return new
        {
            local = Sample(frame.Local), peer = link?.Peer is { } peer ? Sample(peer) : null,
            link = (link?.EffectiveMode ?? LinkMode.Unknown).ToString(), clockReliable = direct?.ClockReliable,
            probeRttMs = direct?.Rtt, outgoingWindow = DeliveryWindow(direct?.Outgoing),
            incomingWindow = DeliveryWindow(direct?.Incoming)
        };
    }

    public const string Limits = "速率为网卡总量。自然窗口统计排除已知本机测速时段，对端测速情况未知。Ping -1 表示未应答或失败，null 表示未知。直连探针与远控路径可能不同。收发缺包为滚动窗口，不能逐秒累加。仅摘要或时钟不可靠时不能精确对时。";

    private static object PingStats(IEnumerable<int?> source)
    {
        var values = source.ToArray();
        var ok = values.OfType<int>().Where(x => x >= 0).Order().ToArray();
        return new
        {
            replies = ok.Length, noReply = values.Count(x => x == -1), unknown = values.Count(x => x == null),
            p50Ms = Percentile(ok, .5), p95Ms = Percentile(ok, .95), maxMs = Percentile(ok, 1)
        };
    }

    private static int? Percentile(int[] sorted, double fraction) =>
        sorted.Length == 0 ? null : sorted[(int)Math.Ceiling(sorted.Length * fraction) - 1];

    private static object Summary(Reading[] data) => new
    {
        samples = data.Length, firstAt = data.FirstOrDefault()?.At, lastAt = data.LastOrDefault()?.At,
        gaps = data.Zip(data.Skip(1)).Count(pair => (pair.Second.At - pair.First.At).TotalSeconds > 2.5),
        gateway = PingStats(data.Select(x => x.Gateway)), publicA = PingStats(data.Select(x => x.PublicA)),
        publicB = PingStats(data.Select(x => x.PublicB)), bothPublicNoReply = data.Count(x => x.PublicA == -1 && x.PublicB == -1),
        wifiMinPercent = data.Min(x => x.Signal), upMbpsMax = Mbps(data.Max(x => x.Up)),
        upSamples = data.Count(x => x.Up.HasValue), upMbpsMean = Mbps(data.Average(x => (double?)x.Up)),
        downSamples = data.Count(x => x.Down.HasValue), downMbpsMean = Mbps(data.Average(x => (double?)x.Down)),
        downMbpsMax = Mbps(data.Max(x => x.Down)), cpuMaxPercent = data.Max(x => x.Cpu),
        samplingDelayMaxMs = data.Max(x => x.Delay), appHung = data.Count(x => x.App == AppState.Hung),
        routes = data.Select(x => x.Route).Where(n => n > 0).Distinct().Count()
    };

    // 同一对端样本可能连续出现在多条本机记录，统计按对端采样时刻去重。
    private static object Window(Frame[] all, int seconds, int offset, IReadOnlySet<DateTimeOffset>? speedSamples)
    {
        var end = all[^1].Local.At.AddSeconds(-offset);
        var start = end.AddSeconds(-seconds);
        var observed = all.Where(f => f.Local.At > start && f.Local.At <= end).ToArray();
        var frames = observed.Where(f => speedSamples?.Contains(f.Local.At) != true).ToArray();
        var direct = frames.Select(f => f.Direct).OfType<Link>().Where(l => l.EffectiveMode == LinkMode.Direct).ToArray();
        var peer = frames.Select(f => f.Direct?.Peer).OfType<Reading>().DistinctBy(r => r.At).OrderBy(r => r.At).ToArray();
        var seen = new HashSet<DateTimeOffset>();
        var candidates = frames.Where(f =>
        {
            var remote = f.Direct?.Peer is { } sample && seen.Add(sample.At) && Suspect(sample);
            return remote || Suspect(f.Local) || f.Direct is { EffectiveMode: LinkMode.Direct, Rtt: >= 100 };
        }).ToArray();
        return new
        {
            startExclusive = start, endInclusive = end, excludedSpeedSamples = observed.Length - frames.Length,
            coversEdges = frames.Length > 0 && frames[0].Local.At <= start.AddSeconds(1.5) && frames[^1].Local.At >= end.AddSeconds(-1.5),
            local = Summary(frames.Select(f => f.Local).ToArray()), peer = Summary(peer),
            directSamples = direct.Length, summaryOnlySamples = frames.Count(x => x.Direct?.EffectiveMode == LinkMode.SummaryOnly),
            reliableClockSamples = direct.Count(x => x.ClockReliable), probeRtt = PingStats(direct.Select(l => l.Rtt)),
            worstOutgoingWindow = Worst(direct.Select(l => l.Outgoing)), worstIncomingWindow = Worst(direct.Select(l => l.Incoming)),
            candidateCount = candidates.Length, latestCandidates = candidates.TakeLast(8).Select(Describe).ToArray()
        };
    }

    private static object? Worst(IEnumerable<Delivery?> windows) =>
        DeliveryWindow(windows.OfType<Delivery>().MaxBy(d => (double)d.Missing / d.Sent));

    private static bool Suspect(Reading r) => r.Gateway is -1 or >= 30 || r.PublicA is -1 or >= 100 ||
        r.PublicB is -1 or >= 100 || r.Cpu >= 95 || r.Delay >= 250 || r.App is AppState.Hung or AppState.AbnormalExit;

    public static McpReply Analyze(McpCall call, Frame[] frames, IReadOnlySet<DateTimeOffset>? speedSamples = null)
    {
        if (frames.Length == 0) return McpReply.Fail("no_samples");
        var seconds = call.Number("seconds", 1800);
        var lastAt = frames[^1].Local.At;
        if (call.Name == "analyze_window")
        {
            var offset = call.Number("endSecondsAgo");
            if (offset + seconds > 1800) return McpReply.Fail("outside_buffer");
            return new(new { lastAt, window = Window(frames, seconds, offset, speedSamples), limits = Limits });
        }
        var first = call.Number("firstEndSecondsAgo");
        var second = call.Number("secondEndSecondsAgo");
        if (Math.Abs(first - second) < seconds || Math.Max(first, second) + seconds > 1800)
            return McpReply.Fail("overlap_or_outside_buffer");
        return new(new { lastAt, first = Window(frames, seconds, first, speedSamples), second = Window(frames, seconds, second, speedSamples), limits = Limits });
    }

    private static object? Trigger(Clip clip) => clip.Trigger is { } t
        ? new { local = t.Local.ToString(), peer = t.Peer.ToString(), link = t.Link.ToString() } : null;

    private static object ClipInfo(FileInfo file, string id)
    {
        try
        {
            var clip = ClipStore.Read(file.FullName);
            return new { id, at = clip.At, kind = clip.Kind.ToString(), complete = clip.Complete, trigger = Trigger(clip) };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            return new { id, error = "clip_unavailable" };
        }
    }

    public static McpReply History(McpCall call, ClipStore history)
    {
        var files = history.ReadOnlyHistory().Select(f => (File: f, Parts: Path.GetFileNameWithoutExtension(f.Name).Split('-')))
            .Where(x => (x.Parts.Length == 3 || (x.Parts.Length == 4 && ClipStore.IsAutomatic(x.File))) &&
                Guid.TryParseExact(x.Parts[2], "N", out _) &&
                long.TryParse(x.Parts[1], out var t) && t > 0 && t <= DateTime.MaxValue.Ticks).ToArray();
        if (call.Name == "list_clips")
        {
            var offset = call.Arguments.ValueKind == System.Text.Json.JsonValueKind.Object ? call.Number("offset") : 0;
            return new(new { total = files.Length, offset, clips = files.Skip(offset).Take(30)
                .Select(x => ClipInfo(x.File, x.Parts[2])).ToArray() });
        }
        var id = call.Arguments.GetProperty("id").GetString();
        var file = files.FirstOrDefault(x => string.Equals(x.Parts[2], id, StringComparison.OrdinalIgnoreCase)).File;
        if (file == null || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) return McpReply.Fail("clip_unavailable");
        var clip = ClipStore.Read(file.FullName);
        return new(new { at = clip.At, kind = clip.Kind.ToString(), complete = clip.Complete, trigger = Trigger(clip),
            samples = clip.Frames.Select(Describe).ToArray(), limits = Limits });
    }
}
