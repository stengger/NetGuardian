using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.Tests;

public sealed class TrafficScopeTests
{
    [Fact]
    public void 回环转发保留两次进程发送且离开链路不等同于物理发送()
    {
        const long n = 10L * 1024 * 1024;
        var first = TrafficScopeRules.Classify(true, true, false, false);
        var second = TrafficScopeRules.Classify(false, false, false, false);
        Assert.Equal(TrafficScope.Loopback, first);
        Assert.Equal(TrafficScope.OffLink, second);
        Assert.Equal(TrafficScope.Unknown, TrafficScopeRules.Classify(null, false, false, false));
        var legs = new[] { (scope: first, bytes: n), (scope: second, bytes: n) };
        Assert.Equal(2 * n, legs.Sum(x => x.bytes));
        Assert.Equal(n, legs.Where(x => x.scope == TrafficScope.OffLink).Sum(x => x.bytes));
    }

    [Fact]
    public void 同机和链路分开且隧道与缺字段保留未知()
    {
        Assert.Equal(TrafficScope.SameHost, TrafficScopeRules.Classify(false, true, null, true));
        Assert.Equal(TrafficScope.OnLink, TrafficScopeRules.Classify(false, false, true, false));
        Assert.Equal(TrafficScope.Unknown, TrafficScopeRules.Classify(false, false, true, true));
        Assert.Equal(TrafficScope.Unknown, TrafficScopeRules.Classify(false, null, true, false));
        Assert.Equal(TrafficScope.Unknown, TrafficScopeRules.Classify(false, false, null, false));
    }
}
