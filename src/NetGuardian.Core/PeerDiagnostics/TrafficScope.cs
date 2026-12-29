namespace NetGuardian.Core.PeerDiagnostics;

public enum TrafficScope { Unknown, Loopback, SameHost, OnLink, OffLink }

public static class TrafficScopeRules
{
    public static TrafficScope Classify(bool? loopback, bool? sameHost, bool? onLink, bool tunnelAmbiguous)
    {
        if (loopback == true) return TrafficScope.Loopback;
        if (loopback == null) return TrafficScope.Unknown;
        if (sameHost == true) return TrafficScope.SameHost;
        if (sameHost == null || onLink == null || tunnelAmbiguous) return TrafficScope.Unknown;
        return onLink.Value ? TrafficScope.OnLink : TrafficScope.OffLink;
    }

    internal static bool Valid(AppTrafficSecond row)
    {
        if (row.Physical is { } p && (p.From >= p.Until || p.Until - p.From > TimeSpan.FromSeconds(3)
            || p.From >= row.At.AddSeconds(1) || p.Until <= row.At || p.Sent is < 0 or > 1L << 40
            || p.Received is < 0 or > 1L << 40 || p.Adapters is < 1 or > 64)) return false;
        if (row.Parts is not { } parts) return true;
        if (parts.Length > MaxParts || parts.Any(p => p?.Bytes == null || p.Bytes.Route != 0 ||
            !Enum.IsDefined(p.Path.Scope) || !Enum.IsDefined(p.Path.Interface) ||
            p.Path.Proxy && (p.Path.Scope is not (TrafficScope.Loopback or TrafficScope.SameHost)
                || p.Bytes.UdpUp != 0 || p.Bytes.UdpDown != 0) ||
            p.Path.Scope is TrafficScope.Loopback or TrafficScope.SameHost && p.Path.Interface != TrafficInterface.Unknown ||
            p.Bytes.TcpUp is < 0 or > 1L << 37 || p.Bytes.TcpDown is < 0 or > 1L << 37 ||
            p.Bytes.UdpUp is < 0 or > 1L << 37 || p.Bytes.UdpDown is < 0 or > 1L << 37) ||
            parts.DistinctBy(p => (p.Bytes.App,p.Path)).Count() != parts.Length) return false;
        var groups = parts.ToLookup(p => p.Bytes.App, p => p.Bytes);
        return groups.Count == row.Totals.Length && row.Totals.All(a => groups.Contains(a.App) &&
            Sum(a.App, groups[a.App]) == a);
    }

    public const int MaxParts = 1024;
    public static AppBytes Sum(int app,IEnumerable<AppBytes> rows) =>
        new(app,0,rows.Sum(a => a.TcpUp),rows.Sum(a => a.TcpDown),rows.Sum(a => a.UdpUp),rows.Sum(a => a.UdpDown));
}

public enum TrafficInterface { Unknown, Physical, VirtualOrTunnel, Other }

// 接口是本地绑定证据。代理提示是既有分类的子集，均不增加原始发送量。
public readonly record struct TrafficPath(TrafficScope Scope, TrafficInterface Interface = TrafficInterface.Unknown,
    bool Proxy = false);
public sealed record TrafficPart(TrafficPath Path, AppBytes Bytes);
public sealed record PhysicalTraffic(DateTimeOffset From, DateTimeOffset Until, long Sent, long Received, int Adapters);

public sealed record TrafficDetail(AppBytes Protocols, TrafficPart[] Parts, long UnclassifiedSent, long UnclassifiedReceived)
{
    public long ProxySent => Sent(p => p.Proxy);
    public long UnknownReceived => Received(p => p.Scope == TrafficScope.Unknown);
    public long OffLinkSent => Sent(p => p.Scope == TrafficScope.OffLink);

    public long Sent(Func<TrafficPath,bool> match) => Parts.Where(p => match(p.Path)).Sum(p => p.Bytes.TcpUp + p.Bytes.UdpUp);
    public long Received(Func<TrafficPath,bool> match) => Parts.Where(p => match(p.Path)).Sum(p => p.Bytes.TcpDown + p.Bytes.UdpDown);
}
