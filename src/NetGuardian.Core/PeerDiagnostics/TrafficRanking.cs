namespace NetGuardian.Core.PeerDiagnostics;

public sealed record AppTotal(Guid Capture, int App, long Sent, long Received);
public sealed record TrafficMinute(Guid Capture, DateTimeOffset First, DateTimeOffset Through, int Seconds, AppTotal[] Apps);
public sealed record TrafficRanking(DateTimeOffset? First, DateTimeOffset? Through, int CoveredSeconds,
    bool Complete, bool BoundaryExcluded, AppTotal[] Upload, AppTotal[] Download)
{
    public int DetailedSeconds { get; private init; }
    public int ClassifiedSeconds { get; private init; }
    public PhysicalTraffic? Physical { get; private init; }
    public int PhysicalWindows { get; private init; }
    private Dictionary<(Guid, int),TrafficDetail> Details { get; init; } = [];

    public TrafficDetail? Detail(AppTotal app) => Details.GetValueOrDefault((app.Capture,app.App));

    internal TrafficRanking WithDetails(AppTrafficSecond[] rows)
    {
        var details = new Dictionary<(Guid,int),TrafficDetail>();
        var totals = Upload.ToDictionary(x => (x.Capture,x.App));
        var parts = rows.SelectMany(r => (r.Parts ?? []).Select(p => (r.Capture, Part:p)))
            .ToLookup(x => (x.Capture,x.Part.Bytes.App),x => x.Part);
        foreach (var group in rows.SelectMany(r => r.Totals.Select(a => (r.Capture, Bytes:a)))
            .GroupBy(x => (x.Capture,x.Bytes.App),x => x.Bytes))
        {
            if (!totals.TryGetValue(group.Key,out var app)) continue;
            var protocols = TrafficScopeRules.Sum(app.App,group);
            var paths = parts[group.Key].GroupBy(p => p.Path,p => p.Bytes)
                .Select(g => new TrafficPart(g.Key,TrafficScopeRules.Sum(app.App,g))).ToArray();
            var classified = TrafficScopeRules.Sum(app.App,paths.Select(p => p.Bytes));
            details[group.Key] = new(protocols,paths,app.Sent - classified.TcpUp - classified.UdpUp,
                app.Received - classified.TcpDown - classified.UdpDown);
        }
        // 只合并无缝相接的同次采集窗口，缺口或换卡不伪造成连续读数。
        var windows = rows.Where(r => r.Physical != null).OrderBy(r => r.Physical!.From).ToArray();
        var physical = windows.FirstOrDefault()?.Physical;
        for (int i = 1; i < windows.Length && physical != null; i++)
        {
            var next = windows[i].Physical!;
            physical = next.From == physical.Until && next.Adapters == physical.Adapters &&
                windows[i].Capture == windows[0].Capture
                ? physical with { Until = next.Until, Sent = physical.Sent + next.Sent,
                    Received = physical.Received + next.Received } : null;
        }
        return this with { DetailedSeconds = rows.Length, ClassifiedSeconds = rows.Count(r => r.Parts != null),
            Details = details, Physical = physical, PhysicalWindows = windows.Length };
    }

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
