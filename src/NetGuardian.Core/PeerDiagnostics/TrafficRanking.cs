namespace NetGuardian.Core.PeerDiagnostics;

public sealed record AppTotal(Guid Capture, int App, long Sent, long Received);
public sealed record TrafficMinute(Guid Capture, DateTimeOffset First, DateTimeOffset Through, int Seconds, AppTotal[] Apps);
public sealed record TrafficRanking(DateTimeOffset? First, DateTimeOffset? Through, int CoveredSeconds,
    bool Complete, bool BoundaryExcluded, AppTotal[] Upload, AppTotal[] Download)
{
    // 先按实际 UTC 秒排重，再分桶；墙钟日期仅由调用者给定的两个带偏移边界决定。
    public static TrafficMinute[] Minutes(IEnumerable<AppTrafficSecond> rows)
    {
        var valid = rows.GroupBy(row => row.At).Where(group =>
        {
            var first = group.First();
            return first.Capture != Guid.Empty && first.Quality == TrafficQuality.Measured &&
                first.At.UtcTicks % TimeSpan.TicksPerSecond == 0 &&
                group.All(row => row.Capture == first.Capture && row.Quality == first.Quality &&
                    row.Totals.SequenceEqual(first.Totals));
        }).Select(g => g.First());
        return valid.GroupBy(row => (row.Capture, Minute: row.At.UtcTicks / TimeSpan.TicksPerMinute))
            .Select(group => new TrafficMinute(group.Key.Capture, group.Min(row => row.At).ToUniversalTime(),
                group.Max(row => row.At).ToUniversalTime().AddSeconds(1), group.Count(),
                group.SelectMany(row => row.Totals).GroupBy(item => item.App)
                    .Select(app => new AppTotal(group.Key.Capture, app.Key,
                        app.Sum(row => checked(row.TcpUp + row.UdpUp)),
                        app.Sum(row => checked(row.TcpDown + row.UdpDown)))).ToArray()))
            .OrderBy(row => row.First).ToArray();
    }

    public static TrafficRanking Query(IEnumerable<TrafficMinute> minutes, DateTimeOffset from, DateTimeOffset until)
    {
        if (until <= from) throw new ArgumentOutOfRangeException(nameof(until));
        var overlap = minutes.Where(m => m.First < until && m.Through > from).ToArray();
        // 分钟聚合没有逐秒明细，绝不按时长比例分摊边沿字节。
        var usable = overlap.Where(m => m.First >= from && m.Through <= until).ToArray();
        var covered = usable.Sum(m => m.Seconds);
        var apps = usable.SelectMany(m => m.Apps).GroupBy(row => (row.Capture, row.App))
            .Select(g => new AppTotal(g.Key.Capture, g.Key.App, g.Sum(row => row.Sent), g.Sum(row => row.Received)))
            .ToArray();
        return new(usable.Min(m => (DateTimeOffset?)m.First), usable.Max(m => (DateTimeOffset?)m.Through),
            covered, covered == (until - from).TotalSeconds, usable.Length != overlap.Length,
            apps.OrderByDescending(item => item.Sent).ThenBy(item => item.App).ToArray(),
            apps.OrderByDescending(item => item.Received).ThenBy(item => item.App).ToArray());
    }
}
