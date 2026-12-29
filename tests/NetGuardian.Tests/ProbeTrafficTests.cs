using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.Tests;

public sealed class ProbeTrafficTests
{
    [Fact]
    public void 等待期与常规窗口独立拒绝换网倒退和零时长()
    {
        var result = ProbeTraffic.Between(2,2,new(1000,1400),100,5_900_100);
        Assert.NotNull(result);
        Assert.Equal(118d,result.Mbps,6);
        Assert.Null(ProbeTraffic.Between(2,3,new(1000,1400),0,1));
        Assert.Null(ProbeTraffic.Between(2,2,new(1000,1000),0,1));
        Assert.Null(ProbeTraffic.Between(2,2,new(1000,1001),2,1));
        Assert.Null(ProbeTraffic.Between(2,2,new(-1,1001),0,1));
        Assert.Null(ProbeTraffic.Between(0,0,new(1000,1400),0,1));
    }

    [Fact]
    public void 过短或末次快照滞后只保留原计数()
    {
        var ok = new TimedProbe(new(1000,1400),ProbeOutcome.TimedOut,null);
        Assert.True(new ProbeTraffic(new(1000,1400),10).Comparable(ok,ok,ok));
        Assert.False(new ProbeTraffic(new(1000,1490),10).Comparable(ok,ok,ok));
        var quick = ok with { Window = new SampleWindow(1000,1010) };
        Assert.False(new ProbeTraffic(new(1000,1010),10).Comparable(quick,quick,quick));
    }
}
