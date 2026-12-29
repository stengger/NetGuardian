using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.Tests;

public sealed class DiagnosticJournalTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("ng-journal-");
    private readonly Guid _id = Guid.NewGuid();
    private DateTimeOffset _now = new(2026, 12, 29, 5, 0, 0, TimeSpan.Zero);
    private DiagnosticJournal Open() => new(_dir.FullName, () => _now);
    private JournalEntry Row(int seq, DateTimeOffset at) =>
        new(_id, seq, new(new(at)), null, TimedProbe.Unknown, TimedProbe.Unknown, TimedProbe.Unknown);
    [Fact]
    public async Task 缓存保留读数时间与合并编解码探测字段并阻断跨会话沿用()
    {
        var journal = Open();
        var writer = new JournalWriter(journal);
        var reading = new Reading(_now.AddSeconds(-9),ExitKind.Wireless,1,PublicA:-1);
        var sample = new TimedSample(reading,null,TimedProbe.Unknown,
            new(new(1000,1400),ProbeOutcome.TimedOut,null),TimedProbe.Unknown,1000)
        {
            Performance = new AppPerformance(PerformanceState.Running,AppState.Responsive,1,1000,49,null,null,1) { Codec=30 },
            ProbeTraffic = new(new(1000,1400),5_900_000),
            Wifi = new(1200,866.7,520,WirelessBand.Ghz5,44,null)
        };
        var first = writer.Add(sample,null);
        var cached = sample with { Reading=reading with { At=reading.At.AddSeconds(1) },
            AnchorMs=2000,ProbeTraffic=null,PublicA=TimedProbe.Unknown };
        var second = writer.Add(cached,null);
        Assert.Equal(800,second.Wifi!.AgeMs(2000));
        Assert.Equal(first.Wifi,second.Wifi);
        var rewind = writer.Add(cached with { Reading=reading with { At=reading.At.AddSeconds(-1) } },null);
        Assert.NotEqual(first.Session,rewind.Session);
        Assert.Null(rewind.Wifi);
        var newReading = writer.Add(cached with { AnchorMs=6000,
            Wifi=sample.Wifi with { ObservedMs=6100,AccessPointChanged=true } },null);
        Assert.Null(newReading.Wifi!.AccessPointChanged);
        await writer.StopAsync();
        Assert.False(writer.Failed);
        Assert.Equal(0,writer.Dropped);
        Assert.Contains(first,Open().Snapshot().Rows);
        Assert.Contains(second,Open().Snapshot().Rows);
        Assert.DoesNotContain("Wifi",System.Text.Json.JsonSerializer.Serialize(first.Frame));
        var file = Assert.Single(_dir.GetFiles("*.ngj"),f => File.ReadAllText(f.FullName).Contains("\"Schema\":8"));
        var json = File.ReadAllText(file.FullName);
        Assert.Contains("\"Codec\":30",json);
        Assert.Contains("\"SentBytes\":5900000",json);
        foreach (var bad in new[] { sample.Wifi with { ObservedMs=-1 }, sample.Wifi with { ObservedMs=9999 },
            sample.Wifi with { ReceiveMbps=double.NaN },sample.Wifi with { TransmitMbps=-1 },
            sample.Wifi with { Band=(WirelessBand)55 },sample.Wifi with { Channel=254 } })
            Assert.Throws<InvalidDataException>(() => journal.AppendBatch([first with { Wifi=bad }]));
        Assert.Throws<InvalidDataException>(() => journal.AppendBatch([second with { AnchorMs=6200 }]));
        Assert.Throws<InvalidDataException>(() => journal.AppendBatch([second with { Wifi=sample.Wifi with { AccessPointChanged=true } }]));
        Assert.Throws<InvalidDataException>(() => journal.AppendBatch([first with { Frame=new(reading with { Exit=ExitKind.Ethernet }) }]));
        File.WriteAllText(file.FullName,json.Replace("\"Schema\":8","\"Schema\":7"));
        Assert.True(Open().Snapshot().Damaged);
    }

    [Fact]
    public void 等待期与合并编解码共同保存且不改变旧段和线上读数()
    {
        var journal = Open();
        var a = Row(1,_now.AddSeconds(-2));
        var b = new JournalEntry(_id,2,new(new(_now.AddSeconds(-1),ExitKind.Wireless,1,PublicA:-1)),
            null,TimedProbe.Unknown,new(new(1000,1400),ProbeOutcome.TimedOut,null),TimedProbe.Unknown,1000)
        {
            Performance = new AppPerformance(PerformanceState.Running,AppState.Responsive,1,1000,49,null,null,1) { Codec=30 },
            ProbeTraffic = new(new(1000,1400),5_900_000)
        };
        var c = Row(3,_now);
        journal.AppendBatch([a]);
        journal.AppendBatch([b]);
        journal.AppendBatch([c],_id);
        Assert.Equal(new[] { a,b,c },Open().Snapshot().Rows);
        var files = _dir.GetFiles("*.ngj");
        Assert.Equal(3,files.Length);
        var file = Assert.Single(files,f => File.ReadAllText(f.FullName).Contains("\"Schema\":7"));
        var json = File.ReadAllText(file.FullName);
        Assert.DoesNotContain("Mbps",json);
        Assert.DoesNotContain("ProbeTraffic",System.Text.Json.JsonSerializer.Serialize(b.Frame));
        foreach (var bad in new ProbeTraffic[] { new(new(0,1),1),new(new(1000,1000),1),
            new(new(1000,1300),1), new(new(1000,6100),1),new(new(1000,1400),-1) })
            Assert.Throws<InvalidDataException>(() => journal.AppendBatch([b with { ProbeTraffic=bad }]));
        foreach (var damaged in new[] { json.Replace("\"Schema\":7","\"Schema\":6"),
            json.Replace("\"SentBytes\":5900000","\"SentBytes\":-1") })
        {
            File.WriteAllText(file.FullName,damaged);
            var recovered = Open().Snapshot();
            Assert.True(recovered.Damaged);
            Assert.Equal(new[] { a,c },recovered.Rows);
        }
    }

    [Fact]
    public async Task 跨会话不继承等待期仍保留本轮测速标记()
    {
        var writer = new JournalWriter(Open());
        var reading = new Reading(_now.AddSeconds(-3),ExitKind.Ethernet,1,PublicA:-1,Up:1,Down:1);
        var sample = new TimedSample(reading,new(0,1000),TimedProbe.Unknown,
            new(new(1000,1400),ProbeOutcome.TimedOut,null),TimedProbe.Unknown,1000)
            { ProbeTraffic=new(new(1000,1400),5_900_000),SpeedTest=new(_now.AddSeconds(-4),null) };
        var first = writer.Add(sample,null);
        Assert.Equal(sample.ProbeTraffic,first.ProbeTraffic);
        var back = writer.Add(sample with { Reading=reading with { At=reading.At.AddSeconds(-1) } },null);
        Assert.NotEqual(first.Session,back.Session);
        Assert.Null(back.ProbeTraffic);
        Assert.NotNull(back.SpeedTest);
        typeof(JournalWriter).GetProperty(nameof(JournalWriter.Sequence))!.SetValue(writer,int.MaxValue);
        var wrapped = writer.Add(sample,null);
        Assert.Equal(1,wrapped.Sequence);
        Assert.NotEqual(back.Session,wrapped.Session);
        Assert.Null(wrapped.ProbeTraffic);
        await writer.StopAsync();
        Assert.Equal(0,writer.Dropped);
        Assert.Equal(3,Open().Snapshot().Rows.Length);
    }

    [Fact]
    public void 合并编解码只为有读数的批次升级且旧版可继续读取其他段()
    {
        var performance = new AppPerformance(PerformanceState.Running, AppState.Responsive, 19, 34000, 50, null, null, 250);
        var first = Row(1, _now.AddSeconds(-2)) with { Performance = performance };
        var middle = Row(2, _now.AddSeconds(-1)) with { Performance = performance with { Codec = 0 } };
        var last = Row(3, _now) with { Performance = performance };
        var journal = Open();
        journal.AppendBatch([first]);
        journal.AppendBatch([middle]);
        journal.AppendBatch([last], _id);
        var files = _dir.GetFiles("*.ngj");
        var modern = Assert.Single(files, f => File.ReadAllText(f.FullName).Contains("\"Schema\":6"));
        var old = files.Where(f => f != modern).Select(f => File.ReadAllText(f.FullName)).ToArray();
        Assert.Equal(2, old.Length);
        Assert.All(old, data =>
        {
            Assert.Contains("\"Schema\":5", data);
            Assert.DoesNotContain("Codec", data);
        });
        var restored = Open().Snapshot();
        Assert.False(restored.Damaged);
        Assert.Equal(new[] { first, middle, last }, restored.Rows);
        Assert.Contains(_id, restored.Closed);
        Assert.DoesNotContain("Codec", System.Text.Json.JsonSerializer.Serialize(middle.Frame));
        var serialized = File.ReadAllText(modern.FullName);
        File.WriteAllText(modern.FullName, serialized.Replace("\"Schema\":6", "\"Schema\":5"));
        var wrong = Open().Snapshot();
        Assert.True(wrong.Damaged);
        Assert.Equal(new[] { first, last }, wrong.Rows);
        File.WriteAllText(modern.FullName, serialized.Replace("\"Codec\":0", "\"Codec\":null"));
        Assert.True(Open().Snapshot().Damaged);
    }

    [Fact]
    public void 编解码合并数值不得越界超出峰值或出现在无效样本上()
    {
        var journal = Open();
        var perf = new AppPerformance(PerformanceState.Running, AppState.Unknown, null, null, 65, null, null, 1);
        foreach (var invalid in new[] {
            perf with { Codec = double.NaN }, perf with { Codec = -1 }, perf with { Codec = 101 },
            perf with { Codec = 66 }, perf with { Peak = null, Codec = 3 },
            AppPerformance.Missing(PerformanceState.Stale) with { Codec = 0 }
        })
            Assert.Throws<InvalidDataException>(() => journal.AppendBatch([Row(1, _now) with { Performance = invalid }]));
    }

    [Fact]
    public async Task 主动测速按单调时段标注且跨秒计数不算自然卡顿()
    {
        var trace = new SpeedTimeline();
        trace.Begin(1, 1500, _now);
        Assert.Null(trace.Match(1000, 1300));
        var pending = trace.Match(1000, 1600);
        Assert.NotNull(pending);
        Assert.Null(pending.EndUtc);
        trace.End(1, 1800, _now.AddMilliseconds(300));
        trace.End(1, 1900, _now.AddMilliseconds(400));
        Assert.Null(trace.Match(1801, 3000));
        var exposure = trace.Match(1000, 2000);
        Assert.Equal(_now.AddMilliseconds(300), exposure!.EndUtc);
        var sample = TimedSample.Untimed(new(_now)) with { SpeedTest = exposure };
        var writer = new JournalWriter(Open());
        writer.Add(sample, null);
        await writer.StopAsync();
        var row = Assert.Single(Open().Snapshot().Rows);
        Assert.Equal(exposure, row.SpeedTest);
        Assert.DoesNotContain("SpeedTest", System.Text.Json.JsonSerializer.Serialize(row.Frame));
        trace.Begin(2, 2000, _now.AddSeconds(1));
        trace.End(1, 2001, _now.AddSeconds(2));
        Assert.Null(trace.Match(2001, 3000)!.EndUtc);
    }

    public void Dispose() => _dir.Delete(true);

    [Fact]
    public void 直连时钟与进度只留在本机且拒绝非法精度和摘要混入()
    {
        var row = Row(1, _now) with
        {
            Frame = new(new(_now), new(null, 5, null, null, true, LinkMode.Direct)),
            Observation = new(new(12, 4, 3), new(true, 8, 5))
        };
        var journal = Open();
        journal.AppendBatch([row]);
        Assert.Equal(row, Assert.Single(Open().Snapshot().Rows));
        Assert.DoesNotContain("Observation", System.Text.Json.JsonSerializer.Serialize(row.Frame));
        Assert.Throws<InvalidDataException>(() => journal.AppendBatch([row with { Observation = new(new(0, -1, 1), null) }]));
        Assert.Throws<InvalidDataException>(() => journal.AppendBatch([row with
        {
            Frame = new(new(_now), new(null, null, null, null, false, LinkMode.SummaryOnly))
        }]));
    }

    [Fact]
    public async Task 快速重开与并发查询互不覆盖()
    {
        var journal = Open();
        var writers = Enumerable.Range(0, 3).Select(_ => new JournalWriter(journal)).ToArray();
        var work = writers.Select(writer =>
        {
            for (int i = 0; i < 30; ++i) writer.Add(TimedSample.Untimed(new(_now.AddSeconds(i))), null);
            return writer.StopAsync();
        }).ToArray();
        await Task.WhenAll(work.Append(Task.Run(() =>
        {
            for (int i = 0; i < 10; i++) Assert.False(journal.Snapshot().Damaged);
        })));
        var snapshot = Open().Snapshot();
        Assert.Equal(90, snapshot.Rows.Length);
        Assert.Equal(3, snapshot.Closed.Count);
        Assert.Equal(3, snapshot.Rows.Select(r => r.Session).Distinct().Count());
    }

    [Fact]
    public void 重开按会话查询左开右闭区间且重复不覆盖()
    {
        var row = Row(1, _now);
        Open().AppendBatch([row, row with { Session = Guid.NewGuid() }, row]);
        var reopened = Open();
        Assert.Equal(row, Assert.Single(reopened.Read(_id, _now.AddSeconds(-1), _now)));
        Assert.Empty(reopened.Read(_id, _now, _now.AddSeconds(1)));
        Assert.Equal(2, reopened.Snapshot().Rows.Length);
        Assert.Throws<InvalidDataException>(() => reopened.AppendBatch([row with { Sequence = 0 }]));
    }

    [Fact]
    public void 损坏尾批只恢复前缀且可继续写入()
    {
        var journal = Open();
        journal.AppendBatch([Row(1, _now)]);
        journal.AppendBatch([Row(2, _now.AddSeconds(1))]);
        var file = Assert.Single(_dir.GetFiles());
        using (var stream = file.OpenWrite()) stream.SetLength(file.Length - 4);
        var recovered = Open().Snapshot();
        Assert.True(recovered.Damaged);
        Assert.Equal(1, Assert.Single(recovered.Rows).Sequence);
        Open().AppendBatch([Row(3, _now.AddSeconds(2))]);
        Assert.Equal([1, 3], Open().Snapshot().Rows.Select(r => r.Sequence));
    }

    [Fact]
    public void 不读未知版本且不清理其他文件()
    {
        Open().AppendBatch([Row(1, _now)]);
        var file = Assert.Single(_dir.GetFiles());
        File.WriteAllText(file.FullName, File.ReadAllText(file.FullName).Replace("\"Schema\":1", "\"Schema\":9"));
        var foreign = Path.Combine(_dir.FullName, "private.ngj");
        File.WriteAllText(foreign, "keep");
        var result = Open().Snapshot();
        Assert.Empty(result.Rows);
        Assert.True(result.Damaged);
        _now = _now.AddMinutes(65);
        Open().AppendBatch([Row(2, _now)]);
        Assert.Equal("keep", File.ReadAllText(foreign));
    }

    [Fact]
    public void 逐分钟滚动按真实时间淘汰且起点稳定()
    {
        var start = _now;
        var journal = Open();
        for (int i = 0; i <= 61; i++)
        {
            _now = start.AddMinutes(i);
            journal.AppendBatch([Row(i + 1, _now) with { Started = start }]);
        }
        var rows = Open().Snapshot().Rows;
        Assert.Equal(60, rows.Length);
        Assert.Equal(3, rows[0].Sequence);
        Assert.All(rows, r => Assert.Equal(start, r.Started));
    }

    [Fact]
    public async Task 时钟回拨切换会话停止排空且只有最后会话正常结束()
    {
        var journal = Open();
        var writer = new JournalWriter(journal);
        writer.Add(TimedSample.Untimed(new(_now)), null);
        writer.Add(TimedSample.Untimed(new(_now.AddSeconds(-1))), null);
        await writer.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
        var result = Open().Snapshot();
        Assert.Equal(2, result.Rows.Select(r => r.Session).Distinct().Count());
        Assert.All(result.Rows, r => Assert.Equal(1, r.Sequence));
        Assert.Contains(writer.Session, result.Closed);
        Assert.Equal(1, writer.Saved?.Sequence);
        Assert.Equal(0, writer.Dropped);
    }

    [Fact]
    public async Task 慢写队满与磁盘失败不会堵塞采样或误报保存()
    {
        using var gate = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        var writer = new JournalWriter((_, _) =>
        {
            entered.Set();
            gate.Wait(TimeSpan.FromSeconds(4));
            throw new IOException();
        }, TimeSpan.FromMilliseconds(20));
        writer.Add(TimedSample.Untimed(new(_now)), null);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
        for (int i = 1; i <= 100; i++) writer.Add(TimedSample.Untimed(new(_now.AddSeconds(i))), null);
        Assert.True(writer.Dropped > 0);
        gate.Set();
        await writer.StopAsync().WaitAsync(TimeSpan.FromSeconds(4));
        Assert.True(writer.Failed);
        Assert.Null(writer.Saved);
        Assert.Equal(101, writer.Dropped);
    }
}
