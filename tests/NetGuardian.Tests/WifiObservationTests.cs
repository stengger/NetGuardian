using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.Tests;

public sealed class WifiObservationTests
{
    [Fact]
    public void 不等间隔不同帧数的固定非零重试只能标为待核()
    {
        (int Ms,long Sent,long Retry,long Multi)[] rows =
            [(400,2867,1035,102),(1000,3593,1035,102),(1600,140,1035,102),(2100,800,1035,102),
             (870,191,1035,102),(3200,17,1035,102),(330,2526,1035,102)];
        Assert.True(RetryQuality.FixedStep(rows));
        Assert.True(RetryQuality.FixedStep(rows.Select(x => (x.Ms,x.Sent,4L,0L)).ToArray()));
        Assert.False(RetryQuality.FixedStep(rows[..3]));
        Assert.False(RetryQuality.FixedStep(rows.Select(x => (x.Ms,x.Sent,0L,0L)).ToArray()));
        Assert.False(RetryQuality.FixedStep(rows.Select(x => (x.Ms,x.Sent,x.Sent/3,0L)).ToArray()));
        Assert.False(RetryQuality.FixedStep(rows.Select(x => (400,x.Sent,4L,1L)).ToArray()));
        Assert.False(RetryQuality.FixedStep(rows.Select(x => (x.Ms,1L,4L,1L)).ToArray()));
    }

    [Fact]
    public void 缺字段回退和跨出口会话中断计数连续段()
    {
        var session = Guid.NewGuid();
        var quality = new RetryQuality();
        bool Check(int ms, int route=1, long? retry=30) =>
            quality.Observe(session, route, ms, ms+44, retry, 3);
        Assert.False(Check(200));
        Assert.False(Check(600));
        Assert.False(Check(800));
        Assert.False(Check(900,retry:null));
        Assert.False(Check(200));
        Assert.False(Check(600));
        Assert.False(Check(800));
        Assert.False(Check(900,retry:-1));
        Assert.False(Check(400));
        Assert.False(Check(200));
        Assert.False(Check(600));
        Assert.False(Check(800,2));
        Assert.False(Check(400,2));
        Assert.False(Check(300,2));
        session = Guid.NewGuid();
        Assert.False(Check(700,2));
        Assert.False(Check(100,2));
        Assert.False(Check(800,2));
        Assert.True(Check(500,2));
        Assert.False(Check(400,2,18));
    }
}
