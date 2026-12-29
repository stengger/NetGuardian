using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.Tests;

public sealed class TrafficJournalTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("ng-traffic-");
    private readonly Guid _session = Guid.NewGuid(), _capture = Guid.NewGuid();
    private static readonly DateTimeOffset At = new(2026,12,29,16,0,0,TimeSpan.Zero);
    private DateTimeOffset _now = At.AddMinutes(1);
    private TrafficJournal Open() => new(_dir.FullName, () => _now);
    private AppTrafficSecond Row(int seconds) => new(_capture, At.AddSeconds(seconds), TrafficQuality.Measured,
        [new(1,0,50,100,200,300),new(0,0,1,2,3,4)]);
    public void Dispose() => _dir.Delete(true);

    [Fact]
    public void 已提交整秒能重开并按会话读取且区分零和缺测()
    {
        var store = Open();
        store.Append(_session, [Row(1),Row(2) with { Totals = [] }]);
        store.Append(_session, [Row(3)]);
        var copied = Open().Read(_session);
        Assert.False(copied.Damaged);
        Assert.Equal(3, copied.Rows.Length);
        Assert.Equal(254, copied.SentAt(At.AddSeconds(1.99)));
        Assert.Equal(0, copied.SentAt(At.AddSeconds(2.01)));
        Assert.Null(copied.SentAt(At.AddSeconds(4)));
        Assert.Empty(store.Read(Guid.NewGuid()).Rows);
        _now = At.AddSeconds(3);
        Assert.Equal(2, store.Read(_session).Rows.Length);
        _now = At.AddHours(1).AddSeconds(2);
        Assert.Equal(2, store.Read(_session).Rows.Length);
        _now = At.AddHours(2);
        Assert.Empty(store.Read(_session).Rows);
    }

    [Fact]
    public void 只恢复已写完的批次且拒绝越界或带出口的记录()
    {
        var store = Open();
        store.Append(_session,[Row(0), Row(1)]);
        store.Append(_session,[Row(2)]);
        var file = Assert.Single(_dir.GetFiles());
        using (var stream = file.OpenWrite()) stream.SetLength(file.Length - 1);
        var read = Open().Read(_session);
        Assert.True(read.Damaged);
        Assert.Equal(2, read.Rows.Length);
        Assert.Throws<InvalidDataException>(() => store.Append(Guid.Empty, [Row(3)]));
        Assert.Throws<InvalidDataException>(() => store.Append(_session, [Row(3) with { Totals = [new(1,1,1,1,1,1)] }]));
        Assert.Throws<InvalidDataException>(() => store.Append(_session, [Row(3) with { Totals = [new(-1,0,1,1,1,1)] }]));
        Assert.Throws<InvalidDataException>(() => store.Append(_session, [Row(3) with { At = At.AddTicks(1) }]));
        Assert.Throws<InvalidDataException>(() => store.Append(_session, [Row(100)]));
    }

    [Fact]
    public void 失效标志在重开后继续排除整次采集且不影响其他采集()
    {
        var store = Open();
        store.Append(_session, [Row(1)]);
        var other = Guid.NewGuid();
        store.Append(_session, [Row(2) with { Capture = other }]);
        store.Invalidate(_session,_capture,At.AddSeconds(3));
        var result = Open().Read(_session);
        Assert.True(result.Lost);
        Assert.Equal(other, Assert.Single(result.Rows).Capture);
    }

    [Fact]
    public void 作废写入失败时同一存储实例不再返回已知缺失数据()
    {
        var store = Open();
        store.Append(_session,[Row(1)]);
        var file = Assert.Single(_dir.GetFiles());
        using (file.Open(FileMode.Open,FileAccess.Read,FileShare.Read))
            Assert.Throws<IOException>(() => store.Invalidate(_session,_capture,At.AddSeconds(3)));
        var snapshot = store.Read(_session);
        Assert.True(snapshot.Lost);
        Assert.Empty(snapshot.Rows);
        Assert.False(store.Read(Guid.NewGuid()).Lost);
        store.Invalidate(_session,_capture,At.AddSeconds(3));
        Assert.Empty(Open().Read().Rows);
    }

    [Fact]
    public void 时间重叠不能重复计数且按UTC秒对齐()
    {
        var store = Open();
        store.Append(_session, [Row(1), Row(2)]);
        store.Append(_session, [Row(1) with { Capture = Guid.NewGuid() }]);
        var saved = store.Read(_session);
        Assert.True(saved.Damaged);
        Assert.Null(saved.SentAt(At.AddSeconds(1)));
        Assert.Equal(254, saved.SentAt(At.AddSeconds(2).ToOffset(TimeSpan.FromHours(8))));
    }

    [Fact]
    public void 最近的自选区间用明细还原边沿而旧分钟不能按比例估算()
    {
        var store = Open();
        var rows = Enumerable.Range(0, 60).Select(Row).ToArray();
        for (int i=0; i<60; i+=5) store.Append(_session, rows[i..(i+5)]);
        var history = TrafficRanking.Minutes(rows);
        var read = store.Read();
        var exact = read.Rank(history, At.AddSeconds(10), At.AddSeconds(40));
        Assert.True(exact.Complete);
        Assert.False(exact.BoundaryExcluded);
        Assert.Equal(30, exact.CoveredSeconds);
        Assert.Equal(7500, exact.Upload.First().Sent);
        Assert.Equal(12000, exact.Download.First().Received);
        Assert.Equal(60, read.Rank(history, At, At.AddMinutes(1)).CoveredSeconds);
        _now = At.AddHours(2);
        var old = store.Read().Rank(history, At.AddSeconds(10), At.AddSeconds(40));
        Assert.True(old.BoundaryExcluded);
        Assert.Equal(0,old.CoveredSeconds);
    }

    [Fact]
    public void 跨日和不同采集的同一分钟只补尚未汇总的有效秒()
    {
        var store = Open();
        var rows = new[] { Row(-2), Row(-1), Row(0), Row(1) };
        store.Append(_session, rows);
        var b = Guid.NewGuid();
        store.Append(Guid.NewGuid(), [Row(2) with { Capture = b }]);
        var minutes = TrafficRanking.Minutes(rows);
        var day = store.Read().Rank(minutes, At, At.AddDays(1));
        Assert.Equal(3, day.CoveredSeconds);
        Assert.Equal(2, day.Upload.Count(a => a.App == 1));
        Assert.Equal(750, day.Upload.Where(a => a.App == 1).Sum(a => a.Sent));
        Assert.Equal(4, store.Read(_session).Rows.Length);
    }

    [Fact]
    public void 仅清理所属的过期分段且拒读未知版本()
    {
        var store = Open();
        store.Append(_session,[Row(0)]);
        var file = Assert.Single(_dir.GetFiles());
        using (var stream = file.OpenWrite()) stream.WriteByte(0);
        Assert.True(Open().Read().Damaged);
        Assert.Empty(Open().Read().Rows);
        var unrelated = Path.Combine(_dir.FullName,"ngp1-test.ngp");
        File.WriteAllText(unrelated,"test");
        _now = At.AddHours(2);
        store.Append(_session,[Row(7199)]);
        Assert.False(File.Exists(file.FullName));
        Assert.Equal("test",File.ReadAllText(unrelated));
        Assert.Single(store.Read().Rows);
    }
}
