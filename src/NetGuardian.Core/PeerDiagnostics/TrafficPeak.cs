namespace NetGuardian.Core.PeerDiagnostics;

// 常规网卡窗口和进程 UTC 整秒独立。只选择窗口中点所在的整秒，并保留交集大小。
public sealed record TrafficPeak(Guid Session, DateTimeOffset From, DateTimeOffset Until,
    DateTimeOffset Second, double Mbps, double OverlapMs)
{
    public static TrafficPeak? Find(IEnumerable<JournalEntry> rows, DateTimeOffset? from = null,
        DateTimeOffset? until = null, bool wholeWindow = false)
    {
        TrafficPeak? best = null;
        foreach (var window in Windows(rows,from,until,wholeWindow))
            if (best == null || window.Mbps > best.Mbps) best = window;
        return best;
    }

    internal static IEnumerable<TrafficPeak> Windows(IEnumerable<JournalEntry> rows, DateTimeOffset? from,
        DateTimeOffset? until, bool wholeWindow)
    {
        foreach (var row in rows)
        {
            if (row.SpeedTest != null || row.AnchorMs is not long anchor || row.Traffic is not { } w ||
                row.Frame.Local is not { Up: long up, Route: > 0 } local || up < 0 || row.Session == Guid.Empty ||
                anchor < 0 || w.StartMs < 0 || w.EndMs <= w.StartMs || w.EndMs - w.StartMs > 2500 ||
                Math.Abs(w.EndMs - anchor) > 2500 || local.At.Year is < 2000 or > 9900) continue;
            var start = local.At.ToUniversalTime().AddMilliseconds(w.StartMs - anchor);
            var end = local.At.ToUniversalTime().AddMilliseconds(w.EndMs - anchor);
            var point = start.AddTicks((end-start).Ticks/2);
            var second = DateTimeOffset.FromUnixTimeSeconds(point.ToUnixTimeSeconds());
            if (wholeWindow ? from > start || until < end : from > second || until < second.AddSeconds(1)) continue;
            var overlap = (Math.Min(end.UtcTicks,second.AddSeconds(1).UtcTicks) -
                Math.Max(start.UtcTicks,second.UtcTicks)) / (double)TimeSpan.TicksPerMillisecond;
            var mbps = up * 8d / 1_000_000;
            yield return new(row.Session,start,end,second,mbps,overlap);
        }
    }
}
