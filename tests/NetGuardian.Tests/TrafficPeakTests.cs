using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.Tests;

public sealed class TrafficPeakTests
{
    [Fact]
    public void 峰值按真实计数区间投影且不借用六分钟前的代理()
    {
        var start = DateTimeOffset.UnixEpoch.AddYears(55);
        var id = Guid.NewGuid();
        var row = new JournalEntry(id,361,new(new(start.AddMilliseconds(361200),ExitKind.Ethernet,1,Up:15_000_000,Down:0)),
            new(360000,361000),TimedProbe.Unknown,TimedProbe.Unknown,TimedProbe.Unknown,361000,start);
        var peak = TrafficPeak.Find([row])!;
        Assert.Equal(start.AddSeconds(360),peak.Second);
        Assert.Equal(800,peak.OverlapMs);
        Assert.Equal(120,peak.Mbps);
        var snap = new TrafficSnapshot([new(Guid.NewGuid(),start,TrafficQuality.Measured,
            [new(1,0,1000,0,0,0)])],false,false,false);
        Assert.Empty(snap.Rank([],peak.Second,peak.Second.AddSeconds(1)).Upload);
        Assert.Null(TrafficPeak.Find([row with { AnchorMs=null }]));
        Assert.Null(TrafficPeak.Find([row with { SpeedTest=new(start,null) }]));
    }
}
