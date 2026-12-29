using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.Tests;

public sealed class TrafficMinuteStoreTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("ng-minutes-");
    private readonly Guid _capture = Guid.NewGuid();
    private static readonly DateTimeOffset Noon = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
    private TrafficMinute Minute(int offset, int app = 1) =>
        new(_capture, Noon.AddMinutes(offset), Noon.AddMinutes(offset+1), 60, [new(_capture, app, 15000, 265)]);
    public void Dispose() => _dir.Delete(true);

    [Fact]
    public void 重开不重复计数且过期后查询为空()
    {
        var now = Noon;
        var store = new TrafficMinuteStore(_dir.FullName, () => now);
        store.Save([Minute(-2), Minute(-1)]);
        store.Save([Minute(-1)]);
        var reopened = new TrafficMinuteStore(_dir.FullName, () => now);
        var history = reopened.Read();
        Assert.False(history.Limited);
        var ranking = TrafficRanking.Query(history.Minutes, now.AddMinutes(-2), now);
        Assert.True(ranking.Complete);
        Assert.Equal(120, ranking.CoveredSeconds);
        Assert.Equal(30000, Assert.Single(ranking.Upload).Sent);
        Assert.Throws<InvalidDataException>(() => store.Save([Minute(-1, 2)]));
        Assert.Throws<InvalidDataException>(() => store.Save([Minute(-1) with { Capture = Guid.NewGuid() }]));
        Assert.Equal(2, store.Read().Minutes.Length);
        now = now.AddDays(7);
        Assert.Empty(reopened.Read().Minutes);
    }

    [Fact]
    public void 逐秒明细只留下匿名分钟且拒绝交叠和异常字节()
    {
        var store = new TrafficMinuteStore(_dir.FullName, () => Noon);
        var data = new AppTrafficCapture(Noon.AddMinutes(-1), 3);
        var rows = Enumerable.Range(0,3).Select(i =>
        {
            data.Add(10, 0, new(9123456, 8765432), 1, 320);
            return data.FinishSecond(Noon.AddSeconds(i-60));
        });
        store.Save(TrafficRanking.Minutes(rows));
        var item = Assert.Single(store.Read().Minutes);
        Assert.Equal(3,item.Seconds);
        Assert.Equal(960, Assert.Single(item.Apps).Sent);
        var file = Assert.Single(_dir.GetFiles());
        Assert.DoesNotContain("9123456", File.ReadAllText(file.FullName));
        Assert.Throws<InvalidDataException>(() => store.Save([Minute(-1)]));
        Assert.Throws<InvalidDataException>(() => store.Save([Minute(-2) with { Seconds = 61 }]));
        Assert.Throws<InvalidDataException>(() => store.Save([Minute(-2) with { Apps = [new(_capture, 1, -1, 0)] }]));
        Assert.Throws<InvalidDataException>(() => store.Save([Minute(0)]));
        Assert.Equal(item.First, Assert.Single(store.Read().Minutes).First);
        File.AppendAllText(file.FullName,"x");
        Assert.Throws<InvalidDataException>(() => store.Read());
        Assert.Throws<InvalidDataException>(() => store.Save([Minute(-2)]));
        Assert.EndsWith("x", File.ReadAllText(file.FullName));
    }

    [Fact]
    public void 容量不足时只保留最新整分钟并显式标明()
    {
        var store = new TrafficMinuteStore(_dir.FullName, () => Noon, 1024);
        store.Save(Enumerable.Range(-20,20).Select(i => Minute(i)).ToArray());
        var data = store.Read();
        Assert.True(data.Limited);
        Assert.InRange(data.Minutes.Length,1,19);
        Assert.Equal(Noon,data.Minutes[^1].Through);
        Assert.InRange(Assert.Single(_dir.GetFiles()).Length,1,1024);
        Assert.False(TrafficRanking.Query(data.Minutes,Noon.AddMinutes(-20),Noon).Complete);
    }

    [Fact]
    public void 时钟回拨期间隔离未来分钟且可继续写其他时段()
    {
        var now = Noon;
        var store = new TrafficMinuteStore(_dir.FullName, () => now);
        store.Save([Minute(-4), Minute(-1)]);
        now = now.AddSeconds(-2);
        Assert.Equal(Minute(-4).First, Assert.Single(store.Read().Minutes).First);
        Assert.True(store.Read().Limited);
        store.Save([Minute(-3)]);
        Assert.Equal(2, store.Read().Minutes.Length);
        Assert.Throws<InvalidDataException>(() => store.Save([Minute(0)]));
        now = Noon;
        Assert.Equal(3, store.Read().Minutes.Length);
        Assert.False(store.Read().Limited);
    }

    [Fact]
    public void 同一编号跨采集分开对账且边界不把未来片段混进当前排行()
    {
        var store = new TrafficMinuteStore(_dir.FullName, () => Noon);
        var other = Guid.NewGuid();
        store.Save([Minute(-2), Minute(-1) with { Capture = other, Apps = [new(other, 1, 321, 50)] }]);
        var rank = TrafficRanking.Query(store.Read().Minutes, Noon.AddMinutes(-2), Noon);
        Assert.True(rank.Complete);
        Assert.Equal(2, rank.Upload.Length);
        Assert.NotEqual(rank.Upload[0].Capture, rank.Upload[1].Capture);
    }
}
