using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.Tests;

public sealed class StreamObservationTests
{
    [Fact]
    public void 手记和峰值窗口用同一毫秒精度判断先后与缺口()
    {
        static JournalEntry Shift(JournalEntry row,long ticks) => row with
        {
            Frame=row.Frame with { Local=row.Frame.Local with { At=row.Frame.Local.At.AddTicks(ticks) } }
        };
        var rows=new[]
        {
            EvidenceAnalysisTests.Row(0,0),
            Shift(EvidenceAnalysisTests.Row(1,13_500_000),4500),
            Shift(EvidenceAnalysisTests.Row(2,50_000),4500)
        };
        var line=DiagnosticTimeline.Build(rows,3,[],[]);
        var signals=StreamSignals.From(line,rows);
        Assert.Equal(1000,signals.PeakUntilMs);
        var at=StreamUplink.At(line.Summary,rows,signals.PeakUntilMs!.Value);
        Assert.Equal(0,at.AtBand);
        Assert.Equal(3,at.EarlierPeakBand);
        Assert.False(at.EarlierGaps);
        var before=StreamUplink.At(line.Summary,rows,999);
        Assert.Equal(3,before.AtBand);
        Assert.Null(before.EarlierPeakBand);
        Assert.Null(StreamUplink.At(line.Summary,rows,2000).AtBand);
        // 真实缺失的一整毫秒不能当成抖动抹去。
        rows[2]=Shift(rows[2],TimeSpan.TicksPerMillisecond);
        var missing=StreamUplink.At(ExperimentSummary.From(rows,ExperimentLabels.Empty),rows,1001);
        Assert.True(missing.EarlierGaps);
    }

    [Fact]
    public void 变糊时上传低仍分开标记更早的峰值档和缺口并排除后来突发()
    {
        var rows = new[]
        {
            EvidenceAnalysisTests.Row(0,0), EvidenceAnalysisTests.Row(1,13_500_000),
            EvidenceAnalysisTests.Row(2,50_000), EvidenceAnalysisTests.Row(3,20_000_000)
        };
        var window = ExperimentSummary.From(rows,ExperimentLabels.Empty);
        StreamUplink At(int ms,JournalEntry[] data) => StreamUplink.At(window,data,ms);
        var at = At(1000,rows);
        Assert.Equal(0,at.AtBand);
        Assert.Equal(3,at.EarlierPeakBand);
        Assert.False(at.EarlierGaps);
        Assert.Equal(3,At(999,rows).AtBand);
        Assert.Null(At(999,rows).EarlierPeakBand);
        Assert.Null(At(3000,rows).AtBand);
        var normal = rows.ToArray();
        normal[1] = EvidenceAnalysisTests.Row(1,0);
        Assert.Equal(0,At(1200,normal).EarlierPeakBand);
        var partial = rows.ToArray();
        partial[1] = partial[1] with { Traffic=null };
        Assert.Null(At(1200,partial).EarlierPeakBand);
        Assert.True(At(1200,partial).EarlierGaps);
        partial[2] = partial[2] with { Traffic=null };
        Assert.Null(At(1200,partial).AtBand);
        var ambiguous = rows.ToArray();
        ambiguous[2] = ambiguous[2] with { Traffic=new(500,2000) };
        Assert.Null(At(999,ambiguous).AtBand);
        Assert.Throws<InvalidDataException>(() => At(3001,rows));
        partial[0] = partial[0] with { Session=Guid.NewGuid() };
        Assert.Throws<InvalidDataException>(() => At(1000,partial));
        Assert.True((Blur(1000) with { Uplink=at }).Fits(3000));
        Assert.False((Blur(1000) with { EndExclusiveMs=1500,Uplink=at }).Fits(3000));
        Assert.False((Blur(1000) with { Uplink=at with { AtBand=4 } }).Fits(3000));
    }

    [Fact]
    public void 匿名摘要保存前核对选区读回后保留实际值和未知而不延长明细()
    {
        var current = ExperimentComparisonTests.Create(ExperimentLabels.Empty with { BitrateMbps=30 });
        var now = current.Last.AddSeconds(1);
        var folder = Directory.CreateTempSubdirectory("ng-manual-");
        try
        {
            var store = new ExperimentStore(folder.FullName,()=>now);
            var withStream = current with { Stream = Observations(current) };
            store.Save(withStream);
            var saved = Assert.Single(store.Read());
            Assert.Equal(withStream,saved);
            Assert.Equal(30,saved.Labels.BitrateMbps);
            Assert.Equal(22.8,saved.Stream!.Marks[0].Actual!.ActualMbps);
            Assert.Null(saved.Stream.Marks[0].Actual!.FrameMs);
            Assert.Equal(0,saved.Stream.Marks[1].Actual!.LossPercent);
            Assert.Equal(4000,saved.Stream.Marks[1].EndExclusiveMs);
            var file = Assert.Single(folder.GetFiles()).FullName;
            var bytes = File.ReadAllBytes(file);
            Assert.Throws<InvalidDataException>(() => store.Save(withStream with { Id=Guid.NewGuid(),Session=Guid.NewGuid() }));
            Assert.Equal(bytes,File.ReadAllBytes(file));
            now = current.First.AddHours(1);
            Assert.Throws<InvalidDataException>(() => store.Save(withStream with { Id=Guid.NewGuid() }));
            Assert.Equal(bytes,File.ReadAllBytes(file));
            store.SetPinned(current.Id,true);
            now = now.AddDays(10);
            var old = Assert.Single(store.Read());
            Assert.Equal(DetailStatus.Expired,old.DetailState([],now));
            Assert.Equal(withStream.Stream,old.Stream);
            var changed = File.ReadAllText(file);
            Assert.Contains("\"Schema\":3",changed);
            foreach (var bad in new[]{changed.Replace("\"Schema\":3","\"Schema\":2"),
                         changed.Replace("\"Source\":1","\"Source\":9"),
                         changed.Replace("\"Source\":1","\"Source\":1,\"Untrusted\":\"sensitive-placeholder\""),
                         changed.Replace("\"LossPercent\":0","\"LossPercent\":101")})
            {
                Assert.NotEqual(changed,bad);
                File.WriteAllText(file,bad);
                Assert.Throws<InvalidDataException>(() => store.Read());
                Assert.Throws<InvalidDataException>(() => store.Delete(old.Id));
                Assert.Equal(bad,File.ReadAllText(file));
            }
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void 旧摘要保留原格式且混合升级可回滚满额拒绝新增观察()
    {
        var current = ExperimentComparisonTests.Create(ExperimentLabels.Empty);
        var folder = Directory.CreateTempSubdirectory("ng-stream-migration-");
        try
        {
            var store = new ExperimentStore(folder.FullName,()=>current.Last);
            store.Save(current);
            var file = Assert.Single(folder.GetFiles()).FullName;
            var bytes = File.ReadAllBytes(file);
            Assert.Contains("\"Schema\":2",File.ReadAllText(file));
            var next = current with { Id=Guid.NewGuid(),Stream=Observations(current) };
            var broken = new ExperimentStore(folder.FullName,()=>current.Last)
            {
                BeforeVerify = () => throw new IOException()
            };
            Assert.Throws<IOException>(() => broken.Save(next));
            Assert.Equal(bytes,File.ReadAllBytes(file));
            store.Save(next);
            Assert.Equal(new[] { next,current },store.Read());
            for (int i=2;i<BaselinePolicy.Capacity;i++)
                store.Save(current with { Id=Guid.NewGuid() });
            var full = File.ReadAllBytes(file);
            Assert.Throws<ExperimentLimitException>(() => store.Save(next with { Id=Guid.NewGuid() }));
            Assert.Equal(full,File.ReadAllBytes(file));
            store.Delete(next.Id);
            Assert.Contains("\"Schema\":2",File.ReadAllText(file));
            Assert.Equal(63,store.Read().Length);
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void 峰值窗完整落在选区内且未采集应用时不补零()
    {
        var rows = new[]
        {
            EvidenceAnalysisTests.Row(1,20_000_000), EvidenceAnalysisTests.Row(2,13_500_000),
            EvidenceAnalysisTests.Row(3,100), EvidenceAnalysisTests.Row(4,100)
        };
        var line = DiagnosticTimeline.Build(rows,5,[],[]);
        var signals = StreamSignals.From(line,rows);
        Assert.Equal(108,signals.AdapterPeakMbps);
        Assert.Equal(0,signals.PeakFromMs);
        Assert.Equal(1000,signals.PeakUntilMs);
        Assert.Null(signals.ProcessPeakMbps);
        Assert.Equal(8,signals.ValidProbes);
        Assert.Equal(0,signals.Timeouts);
        var measured = DiagnosticTimeline.Build(rows,3,[],[],new Dictionary<DateTimeOffset,long> { [rows[1].Frame.Local.At]=0 });
        Assert.Equal(0,StreamSignals.From(measured,rows).ProcessPeakMbps);
        var foreign = rows.ToArray();
        foreign[1] = foreign[1] with { Session=Guid.NewGuid() };
        Assert.Throws<InvalidDataException>(() => StreamSignals.From(line,foreign));
        var missing = rows.Select(s => s with { Traffic=null }).ToArray();
        Assert.Null(StreamSignals.From(DiagnosticTimeline.Build(missing,5,[],[]),missing).AdapterPeakMbps);
    }

    [Fact]
    public void 容量不足拒绝写入且保留先前的手动观察()
    {
        var current = ExperimentComparisonTests.Create(new ExperimentLabels(Endpoint.Desktop,Endpoint.Laptop,
            ScreenCount.Dual,1000,RemoteCategory.Uu,LinkCategory.Wireless,Workload.GameAndVideo,Experience.Stutter)
        {
            Settings=new(1000,ProxyCondition.Disabled,new(16384,16384),LinkCategory.Wired,BackgroundLoad.Uploading)
        },60);
        var folder = Directory.CreateTempSubdirectory("ng-stream-capacity-");
        try
        {
            var store = new ExperimentStore(folder.FullName,()=>current.Last);
            var full = Observations(current) with { Marks=[.. Enumerable.Range(0,StreamLog.Limit).Select(i =>
                Blur(20000+i) with { EndExclusiveMs=30000+i,Resolution=new(16384,16384),
                    Actual=new(999999.999,9999.999,99.999,3599999.999) })] };
            var item = current with { Stream=full };
            bool rejected = false;
            for (int i=0; i<=64; ++i)
            {
                var file = folder.GetFiles().SingleOrDefault()?.FullName;
                var before = file == null ? [] : File.ReadAllBytes(file);
                try { store.Save(item with { Id=Guid.NewGuid() }); }
                catch (ExperimentLimitException)
                {
                    Assert.NotNull(file);
                    Assert.Equal(before,File.ReadAllBytes(file!));
                    Assert.Equal(i,store.Read().Length);
                    Assert.All(store.Read(),row => Assert.Equal(full,row.Stream));
                    rejected=true;
                    break;
                }
                Assert.InRange(Assert.Single(folder.GetFiles()).Length,1,256*1024);
            }
            Assert.True(rejected);
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData("22.8",true)]
    [InlineData("0",true)]
    [InlineData("",true)]
    [InlineData("12.001",true)]
    [InlineData("1,234",false)]
    [InlineData("1.2345",false)]
    [InlineData("22 Mbps",false)]
    [InlineData("34%",false)]
    [InlineData("21fps",false)]
    [InlineData("12.0 ms",false)]
    [InlineData("NaN",false)]
    [InlineData("2e3",false)]
    [InlineData("1.2.3",false)]
    [InlineData("-1",false)]
    [InlineData("1.",false)]
    [InlineData("1\0",false)]
    public void 固定单位且不能把无效输入当作留空(string text,bool valid)
    {
        Assert.Equal(valid,StreamObservation.TryNumber(text,out var value));
        if (!valid || text.Length==0) Assert.Null(value);
        else Assert.NotNull(value);
        Assert.True(StreamObservation.TryOffset("12.001",out var ms));
        Assert.Equal(12001,ms);
        Assert.False(StreamObservation.TryOffset("",out _));
        Assert.False(StreamObservation.TryOffset("3600.001",out _));
    }

    internal static StreamMark Blur(int at=2000) => new(at,null,StreamSide.Controller,StreamSymptom.Blurry,
        StreamMode.Relay,StreamSource.Manual,new(22.8,21,43.4,null),new(1920,1080));

    [Fact]
    public void 先核对侧别来源时点与半开区间并允许仅记录症状()
    {
        var m = Blur();
        Assert.True(m.Fits(2000));
        Assert.False(m.Fits(1999));
        Assert.False((m with { StartMs=-1 }).Fits(3000));
        Assert.False((m with { EndExclusiveMs=2000 }).Fits(3000));
        Assert.True((m with { EndExclusiveMs=3000 }).Fits(3000));
        Assert.False((m with { EndExclusiveMs=3001 }).Fits(3000));
        Assert.False((m with { Source=(StreamSource)2 }).Fits(3000));
        Assert.False((m with { Side=StreamSide.Unknown }).Fits(3000));
        Assert.False((m with { Symptom=(StreamSymptom)100 }).Fits(3000));
        Assert.False((m with { Mode=(StreamMode)100 }).Fits(3000));
        Assert.False((m with { Resolution=new(0,720) }).Fits(3000));
        Assert.False((m with { Actual=new(null,null,null,null) }).Fits(3000));
        foreach (var symptom in Enum.GetValues<StreamSymptom>())
        {
            var only = m with { Symptom=symptom,Mode=StreamMode.Unknown,Actual=null,Resolution=null };
            Assert.Equal(symptom!=StreamSymptom.Unknown,only.Fits(3000));
        }
    }

    internal static StreamLog Observations(ExperimentSummary item) =>
        new(item.Session,item.First,item.Last,[Blur(),new(3000,4000,StreamSide.Host,StreamSymptom.Smooth,
            StreamMode.Direct,StreamSource.Manual,new(28.1,48,0,11),null)],
            new(0,null,false,item.Count*2,2,0,108,0,1000));

    [Fact]
    public void 只在原会话原选区一小时内录入且数量受限()
    {
        var current = ExperimentComparisonTests.Create(ExperimentLabels.Empty);
        var value = Observations(current);
        Assert.True(value.CanAttach(current,current.Last));
        Assert.False(value.CanAttach(current,current.Last.AddTicks(-1)));
        Assert.False(value.CanAttach(current,current.First.AddHours(1)));
        Assert.False(value.Fits(current with { Session=Guid.NewGuid() }));
        Assert.False(value.Fits(current with { First=current.First.AddSeconds(-1) }));
        Assert.False(value.Fits(current with { Last=current.Last.AddSeconds(-1) }));
        Assert.False((value with { Marks=[] }).Fits(current));
        Assert.False((value with { Marks=[Blur(),Blur()] }).Fits(current));
        Assert.True((value with { Marks=[Blur(),Blur() with { Side=StreamSide.Host }] }).Fits(current));
        Assert.True((value with { Marks=[.. Enumerable.Range(0,StreamLog.Limit).Select(Blur)] }).Fits(current));
        Assert.False((value with { Marks=[.. Enumerable.Range(0,StreamLog.Limit+1).Select(Blur)] }).Fits(current));
        Assert.False((value with { Signals=value.Signals with { PeakUntilMs=4001 } }).Fits(current));
        Assert.False((value with { Signals=value.Signals with { ProcessPeakMbps=1 } }).Fits(current));
        var point=Blur() with { Uplink=new(0,3,false) };
        var exact=value with { Marks=[point] };
        Assert.True(exact.Fits(current));
        Assert.False((exact with { Marks=[point,Blur()] }).Fits(current));
        Assert.False((exact with { Signals=value.Signals with { AdapterPeakMbps=1 } }).Fits(current));
        Assert.False((exact with { Signals=value.Signals with { AdapterPeakMbps=null,PeakFromMs=null,PeakUntilMs=null } }).Fits(current));
    }

    [Fact]
    public void 实际和目标不得混用零丢包不同于未知()
    {
        var first = new StreamObservation(22.8,21,43.4,null);
        var second = new StreamObservation(28.1,48,0,11);
        Assert.True(first.Valid);
        Assert.True(second.Valid);
        Assert.NotEqual(second,second with { LossPercent=null });
        Assert.True(new StreamObservation(0,0,0,0).Valid);
        Assert.False(new StreamObservation(null,null,null,null).Valid);
        Assert.False((second with { LossPercent=100.1 }).Valid);
        Assert.False((second with { ActualMbps=double.NaN }).Valid);
        Assert.False((first with { ActualFps=double.PositiveInfinity }).Valid);
        Assert.False((first with { FrameMs=-1 }).Valid);
        Assert.False((first with { ActualMbps=1.1234 }).Valid);
        Assert.False((second with { FrameMs=3_600_001 }).Valid);
    }
}
