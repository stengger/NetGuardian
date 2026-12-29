using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.Tests;

public sealed class AutoCaptureTests
{
    [Fact]
    public void 秒级采样的边界抖动不误判中断但实际缺口仍不完整()
    {
        var recorder = new Recorder();
        for (var i = -20; i <= 9; i++)
        {
            var jitter = i switch { -20 => -5, -19 => 6, 9 => -1, _ => 0 };
            recorder.Add(new(Sample(i) with { At = Start.AddSeconds(i).AddMilliseconds(jitter), Cpu = i == 0 ? 98 : 40 }), true);
        }
        var clip = Assert.Single(recorder.Add(new(new(Start.AddMilliseconds(10003))), true));
        Assert.Equal(29, clip.Frames.Length);
        Assert.True(clip.Complete);
        Assert.False((clip with { Interrupted = true }).Complete);
        Assert.False((clip with { Frames = clip.Frames[1..] }).Complete);
        Assert.False((clip with { Frames = clip.Frames[..^1] }).Complete);
        Assert.False((clip with { Frames = clip.Frames.Where((_, i) => i is not (6 or 7)).ToArray() }).Complete);
    }

    [Fact]
    public void 自动片段限制数量且优先保留手动记录并拒绝非法原因()
    {
        var folder = Directory.CreateTempSubdirectory("ng-capture-");
        try
        {
            var store = new ClipStore(folder.FullName);
            var manual = new Clip(Start, Marker.Stutter, [new(Sample(0))]);
            store.Save(manual);
            var path = Assert.Single(store.History()).FullName;
            var automatic = manual with { Kind = Marker.Automatic, Trigger = new(Anomaly.Cpu, 0, 0) };
            for (int i = 0; i < 241; i++)
                ClipStore.Export(Path.Combine(folder.FullName, $"mark-{Start.UtcTicks}-{Guid.NewGuid():N}-auto.ngclip"), automatic);
            Assert.Equal(241, store.History().Length);
            Assert.Equal(241, folder.GetFiles().Length);
            Assert.Null(ClipStore.Read(path).Trigger);
            ClipStore.Export(path, automatic with { Trigger = new(Anomaly.Rtt, 0, 0) });
            Assert.Throws<InvalidDataException>(() => ClipStore.Read(path));
            ClipStore.Export(path, manual with { Trigger = automatic.Trigger });
            Assert.Throws<InvalidDataException>(() => ClipStore.Read(path));
        }
        finally { folder.Delete(true); }
    }

    private static readonly DateTimeOffset Start = new(2026, 12, 28, 0, 0, 0, TimeSpan.Zero);
    private static Reading Sample(int second) => new(Start.AddSeconds(second), Gateway: 2, PublicA: 20, PublicB: 30);

    [Fact]
    public void 自动保留双端异常前后实测数据并允许同一时刻手动标记()
    {
        var recorder = new Recorder();
        for (int i = -20; i < 0; i++) recorder.Add(new(Sample(i)), true);
        var peer = Sample(0) with { Cpu = 95 };
        recorder.Add(new(Sample(0) with { PublicA = -1, PublicB = -1, Up = 13_000_000 },
            new(peer, 150, new(1, 30), new(0, 30), true)), true);
        recorder.Mark(Start, Marker.Stutter);
        for (int i = 1; i < 10; i++) Assert.Empty(recorder.Add(new(Sample(i)), true));
        var clips = recorder.Add(new(Sample(10)), true);
        Assert.Equal(2, clips.Length);
        var clip = Assert.Single(clips, c => c.Kind == Marker.Automatic);
        Assert.True(clip.Complete);
        Assert.Equal(31, clip.Frames.Length);
        Assert.Equal(Start, clip.At);
        Assert.Equal(Anomaly.Public | Anomaly.HighUpload, clip.Trigger!.Local);
        Assert.Equal(Anomaly.Cpu, clip.Trigger.Peer);
        Assert.Equal(Anomaly.Rtt | Anomaly.OutgoingLoss, clip.Trigger.Link);
        Assert.Null(Assert.Single(clips, c => c.Kind == Marker.Stutter).Trigger);
    }

    [Fact]
    public void 关停未知单目标孤立超时和单独高上传不触发()
    {
        var recorder = new Recorder();
        recorder.Add(new(Sample(0) with { Cpu = 100 }), false);
        recorder.Add(new(new(Start.AddSeconds(1))), true);
        recorder.Add(new(Sample(2) with { Up = 50_000_000, PublicA = -1 }), true);
        recorder.Add(new(Sample(3), new(null, 200, new(1, 2), null, false, LinkMode.SummaryOnly)), true);
        Assert.Empty(recorder.Finish());
    }

    [Fact]
    public void 持续异常重复对端和滚动缺包只记一次恢复后可再次捕获()
    {
        var recorder = new Recorder();
        var clips = new List<Clip>();
        var peer = Sample(0) with { App = AppState.Hung };
        for (int i = 0; i < 3600; i++)
            clips.AddRange(recorder.Add(new(Sample(i) with { Cpu = 98 }, new(peer, 30, null, new(1, 30), true)), true));
        Assert.Single(clips);
        Assert.Equal(Anomaly.IncomingLoss, clips[0].Trigger!.Link);
        recorder.Add(new(Sample(3600)), true);
        recorder.Add(new(Sample(3601) with { Cpu = 99 }), true);
        var last = Assert.Single(recorder.Finish());
        Assert.True(last.Interrupted);
        Assert.Equal(Anomaly.Cpu, last.Trigger!.Local);
        Assert.Equal(1801, recorder.Snapshot().Frames.Length);
    }

    [Fact]
    public void 摘要模式按对端新样本确认同一目标连续超时()
    {
        var recorder = new Recorder();
        void Remote(int i, int peerTime) => recorder.Add(new(Sample(i),
            new(Sample(peerTime) with { PublicB = -1 }, null, null, null, false, LinkMode.SummaryOnly)), true);
        Remote(0, 0);
        Remote(1, 0);
        Assert.Equal(0, recorder.Pending);
        Remote(2, 2);
        var clip = Assert.Single(recorder.Finish());
        Assert.Equal(Anomaly.Public, clip.Trigger!.Peer);
        Assert.Equal(Anomaly.None, clip.Trigger.Link);
    }

    [Fact]
    public void 时间倒退另起一段且手动队列满时不打断采样()
    {
        var recorder = new Recorder();
        for (int i = 0; i < 12; i++) recorder.Mark(Start, Marker.Hang);
        recorder.Add(new(Sample(0) with { Gateway = 90 }), true);
        Assert.Equal(12, recorder.Pending);
        Assert.Equal(12, recorder.Add(new(Sample(-5) with { Gateway = 90 }), true).Length);
        Assert.Equal(Anomaly.Gateway, Assert.Single(recorder.Finish()).Trigger!.Local);
    }

    [Fact]
    public void 同一帧移交十二条待写片段时不能再追加自动保存()
    {
        var recorder = new Recorder();
        recorder.Add(new(Sample(0)));
        for (int i = 0; i < 12; i++) recorder.Mark(Start, Marker.Stutter);
        var writing = recorder.Add(new(Sample(10) with { Cpu = 99 }), true, queuedWrites: true);
        Assert.Equal(12, writing.Length);
        Assert.Equal(0, recorder.Pending);
    }
}
