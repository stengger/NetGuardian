using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.Tests;

public sealed class TrafficRankingTests
{
    private static readonly DateTimeOffset Midnight = new(2026, 12, 29, 0, 0, 0, TimeSpan.FromHours(8));

    [Fact]
    public void 只计有效区间并按用户选择的时区划分当天()
    {
        var capture = Guid.NewGuid();
        var rows = Enumerable.Range(-60, 360).Select(i =>
            new AppTrafficSecond(capture, Midnight.AddSeconds(i), TrafficQuality.Measured,
                [new(1, 1, 100, 10, 5, 1), new(0, 0, 0, 300, 0, 0)])).ToArray();
        var data = TrafficRanking.Minutes(rows);
        Assert.Equal(6, data.Length);
        var today = TrafficRanking.Query(data, Midnight, Midnight.AddDays(1));
        Assert.Equal(300, today.CoveredSeconds);
        Assert.Equal(Midnight, today.First);
        Assert.Equal(Midnight.AddMinutes(5), today.Through);
        Assert.False(today.Complete);
        Assert.Equal(31500, today.Upload[0].Sent);
        Assert.Equal(3300, today.Upload[0].Received);
        Assert.Equal(0, today.Download[0].App);
        Assert.Equal(90000, today.Download[0].Received);
        var utcMidnight = Midnight.ToOffset(TimeSpan.Zero).Date;
        var utc = new DateTimeOffset(utcMidnight, TimeSpan.Zero);
        Assert.Equal(360, TrafficRanking.Query(data, utc, utc.AddDays(1)).CoveredSeconds);
        Assert.Empty(TrafficRanking.Query([], Midnight, Midnight.AddDays(1)).Upload);
    }

    [Fact]
    public void 不估算跨边界分钟且独立采集的同号应用不会混合()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        AppTrafficSecond Item(Guid id, int n) => new(id, Midnight.AddSeconds(n), TrafficQuality.Measured,
            [new(1, 1, 0, 1, 100, 0)]);
        var data = TrafficRanking.Minutes([Item(a, 1), Item(a, 1), Item(a, 15),
            Item(a, 16) with { Quality = TrafficQuality.Lost }, Item(b, 30), Item(b, 60)]);
        var both = TrafficRanking.Query(data, Midnight, Midnight.AddMinutes(2));
        Assert.Equal(4, both.CoveredSeconds);
        Assert.Equal(2, both.Upload.Length);
        var partial = TrafficRanking.Query(data, Midnight.AddSeconds(5), Midnight.AddSeconds(61));
        Assert.True(partial.BoundaryExcluded);
        Assert.Equal(2, partial.CoveredSeconds);
        Assert.Equal(b, Assert.Single(partial.Upload).Capture);
        Assert.Equal(200, partial.Upload[0].Sent);
    }

    [Fact]
    public void 相冲突的同秒数据不能双计覆盖()
    {
        var item = new AppTrafficSecond(Guid.NewGuid(), Midnight, TrafficQuality.Measured, []);
        var data = TrafficRanking.Minutes([item, item with { Capture = Guid.NewGuid() }, item with { At = Midnight.AddSeconds(1) }]);
        var result = TrafficRanking.Query(data, Midnight, Midnight.AddSeconds(2));
        Assert.Equal(1, result.CoveredSeconds);
        Assert.False(result.Complete);
        Assert.Empty(result.Upload);
    }
}
