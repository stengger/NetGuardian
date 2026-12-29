namespace NetGuardian.Core.PeerDiagnostics;

// TCP 按段，UDP 按数据报，均指本机全部接口。UDP 接收错误不代表发送丢包。
public sealed record ProtocolCounters(long? TcpSent, long? TcpResent, long? UdpSent, long? UdpReceiveErrors)
{
    internal bool Valid => TcpSent is not < 0 && TcpResent is not < 0 && UdpSent is not < 0 && UdpReceiveErrors is not < 0;
    internal bool Available => TcpSent != null || TcpResent != null || UdpSent != null || UdpReceiveErrors != null;
}

public sealed record ProtocolInterval(SampleWindow Window, ProtocolCounters IPv4, ProtocolCounters IPv6)
{
    internal bool Valid => Window.StartMs >= 0 && Window.EndMs > Window.StartMs &&
        IPv4 is { Valid: true } && IPv6 is { Valid: true } && (IPv4.Available || IPv6.Available);

    public double? PerSecond(long? delta) => Valid && delta >= 0 ? delta * 1000d / (Window.EndMs - Window.StartMs) : null;
}

public sealed class TrafficBucket
{
    private (long At, ProtocolCounters? V4, ProtocolCounters? V6)? _last;

    public static long? Delta(long? previous, long? current) =>
        previous is >= 0 && current >= previous ? current - previous : null;

    public ProtocolInterval? Update(long tick, ProtocolCounters? v4, ProtocolCounters? v6)
    {
        var previous = _last;
        _last = (tick, v4, v6);
        if (previous is not { } last || tick <= last.At) return null;
        var interval = new ProtocolInterval(new(last.At, tick), Difference(last.V4, v4), Difference(last.V6, v6));
        return interval.Valid ? interval : null;
    }

    private static ProtocolCounters Difference(ProtocolCounters? a, ProtocolCounters? b) => new(
        Delta(a?.TcpSent, b?.TcpSent), Delta(a?.TcpResent, b?.TcpResent),
        Delta(a?.UdpSent, b?.UdpSent), Delta(a?.UdpReceiveErrors, b?.UdpReceiveErrors));
}
