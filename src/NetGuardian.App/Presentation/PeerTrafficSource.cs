using System;
using System.Net.NetworkInformation;
using System.Security;
using NetGuardian.Core.PeerDiagnostics;

namespace NetGuardian.App.Presentation;

internal sealed class PeerTrafficSource(Func<bool, (long Sent, long Resent)> tcp,
    Func<bool, (long Sent, long Errors)> udp)
{
    private readonly TrafficBucket _bucket = new();

    public PeerTrafficSource() : this(v6 =>
    {
        var global = IPGlobalProperties.GetIPGlobalProperties();
        var s = v6 ? global.GetTcpIPv6Statistics() : global.GetTcpIPv4Statistics();
        return (s.SegmentsSent, s.SegmentsResent);
    }, v6 =>
    {
        var global = IPGlobalProperties.GetIPGlobalProperties();
        var s = v6 ? global.GetUdpIPv6Statistics() : global.GetUdpIPv4Statistics();
        return (s.DatagramsSent, s.IncomingDatagramsWithErrors);
    }) { }

    internal ProtocolInterval? Read(long tick) => _bucket.Update(tick, ReadFamily(false), ReadFamily(true));

    private ProtocolCounters ReadFamily(bool v6)
    {
        var a = TryRead(tcp, v6);
        var b = TryRead(udp, v6);
        return new(a?.Sent, a?.Other, b?.Sent, b?.Other);
    }

    private static (long Sent, long Other)? TryRead(Func<bool, (long, long)> read, bool v6)
    {
        try { return read(v6); }
        catch (Exception e) when (e is NetworkInformationException or UnauthorizedAccessException or
            SecurityException or NotSupportedException or InvalidOperationException) { return null; }
    }
}
