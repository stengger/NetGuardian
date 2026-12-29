using NetGuardian.Core.PeerDiagnostics;
using Xunit;
using static NetGuardian.Tests.EvidenceAnalysisTests;

namespace NetGuardian.Tests;

public sealed class UplinkBreakdownTests
{
    [Fact]
    public void 两个有效回复的中位数取中间两值均值()
    {
        var stats = UplinkBreakdown.Analyze([
            Row(0,0) with { PublicA = new(new(0,3),ProbeOutcome.Reply,3) },
            Row(1,10) with { PublicA = new(new(1000,1010),ProbeOutcome.Reply,10) }]);
        Assert.Equal(6.5,(double?)stats.PublicA.P50Ms);
        Assert.Equal(10,stats.PublicA.P95Ms);
    }

    [Fact]
    public void 同档超时反例缺测和等待期各自计数并保留网关和协议证据()
    {
        var a = Row(0,0,true) with { Gateway=new(new(0,500),ProbeOutcome.TimedOut,null),
            ProbeTraffic = new(new(0,750),9_600_000) };
        var b = Row(1,12_875_000) with { Gateway=new(new(1000,1001),ProbeOutcome.Reply,1),
            ProbeTraffic = new(new(1000,1012),500), Protocol = new(new(0,1000),new(3,1,7,null),new(5,null,6,null)) };
        var c = Row(2,12_812_500,true) with { PublicB=new(new(2000,2010),ProbeOutcome.Reply,10) };
        var d = Row(3,12_812_500) with { Gateway=new(new(3000,3200),ProbeOutcome.Reply,200),
            PublicB = new(new(3000,3010),ProbeOutcome.Failed,null) };
        var end = Row(4,12_812_500);
        var rows = new[] { a,b,c,d,end };
        var stats = UplinkBreakdown.Analyze(rows);
        var high = stats.Regular[3];
        Assert.Equal(3,high.Groups);
        Assert.Equal(1,high.BothTimeout);
        Assert.Equal(1,high.Normal);
        Assert.Equal(1,high.SingleIssue);
        Assert.Equal(1,high.Failed);
        Assert.Equal(1,high.GatewayReply);
        Assert.Equal(1,high.GatewayNoReply);
        Assert.Equal(1,high.GatewayUnknown);
        Assert.Equal(3000,high.DurationMs);
        Assert.Equal(1,stats.NoRegularWindow);
        Assert.Equal(1,stats.Waiting[3].Groups);
        Assert.Equal(1,stats.WaitTooShort);
        Assert.Equal(3,stats.WaitMissing);
        Assert.Equal(1,stats.PublicB.Failed);
        Assert.Equal(2,stats.PublicA.Timeouts);
        Assert.Equal(12,stats.PublicA.P95Ms);
        Assert.Equal(8,stats.Protocol.TcpSegments);
        Assert.Equal(13,stats.Protocol.UdpDatagrams);
        Assert.Equal(1,stats.Protocol.Windows);
        Assert.Equal(EvidenceAnalysis.Analyze(rows).Matched,stats.Regular.Sum(s => s.Groups));
        Assert.Equal(1,DiagnosticTimeline.Build(rows,10,[],[]).Uplink!.Regular[3].Normal);
    }

    [Fact]
    public void 跨出口测速越过窗口和无回复均不填零()
    {
        var a = Row(1,13_000_000,true);
        var b = Row(2,13_000_000,true);
        foreach (var next in new[] { Row(2,10,true,2), b with { Session=Guid.NewGuid() },
            b with { Traffic=new(8000,9000) }, b with { Sequence=77 },
            b with { SpeedTest=new(b.Frame.Local.At,null) } })
        {
            var stats = UplinkBreakdown.Analyze([a,next]);
            Assert.Equal(0,stats.Regular.Sum(x => x.Groups));
            Assert.Null(stats.PublicA.P50Ms);
            Assert.Null(stats.PublicB.P95Ms);
            Assert.Null(stats.Protocol.TcpSegments);
            Assert.Null(stats.Protocol.UdpDatagrams);
        }
    }

    [Fact]
    public void 档位边界互斥无效读数无档位()
    {
        Assert.Null(UplinkBreakdown.Band(null));
        Assert.Null(UplinkBreakdown.Band(double.NaN));
        Assert.Null(UplinkBreakdown.Band(-1));
        Assert.Equal(0,UplinkBreakdown.Band(0));
        Assert.Equal(1,UplinkBreakdown.Band(15));
        Assert.Equal(2,UplinkBreakdown.Band(40));
        Assert.Equal(3,UplinkBreakdown.Band(75));
    }
}
