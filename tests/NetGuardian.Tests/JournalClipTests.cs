using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.Tests;

public sealed class JournalClipTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 29, 4, 0, 0, TimeSpan.Zero);
    private readonly Guid _id = Guid.NewGuid();

    private JournalEntry Row(int seconds) => new(_id, seconds + 21, new(new(At.AddSeconds(seconds))),
        null, TimedProbe.Unknown, TimedProbe.Unknown, TimedProbe.Unknown, Started: At.AddSeconds(-20));

    [Fact]
    public void 首尾均含且跨会话不能补齐缺帧()
    {
        var rows = Enumerable.Range(-20, 31).Select(Row).ToArray();
        var full = JournalClip.Stutter(_id, At, rows)!;
        Assert.True(full.Complete);
        Assert.Equal(31, full.Frames.Length);
        Assert.False(JournalClip.Stutter(_id, At, rows[3..])!.Complete);
        Assert.False(JournalClip.Stutter(_id, At, rows[..^3])!.Complete);
        Assert.False(JournalClip.Stutter(_id, At, rows.Select(r => r.Sequence is 9 or 10 or 11 ?
            r with { Session = Guid.NewGuid() } : r))!.Complete);
        Assert.Null(JournalClip.Stutter(Guid.NewGuid(), At, rows));
        Assert.Throws<InvalidDataException>(() => JournalClip.Stutter(_id, At, rows.Append(rows[1])));
        Assert.Throws<InvalidDataException>(() => JournalClip.Stutter(_id, At, rows.Append(rows[1] with { Sequence = 32 })));
        Assert.False(JournalClip.Stutter(_id, At, rows.Where(r => r.Sequence != 5))!.Complete);
    }

    [Fact]
    public void 旧补标不等待更新的标记且停止保留不完整()
    {
        var recorder = new Recorder();
        recorder.Add(Row(-1).Frame);
        recorder.Mark(At.AddSeconds(7), Marker.Hang);
        recorder.Mark(At, Marker.Stutter);
        var ready = Assert.Single(recorder.Add(Row(10).Frame));
        Assert.Equal(Marker.Stutter, ready.Kind);
        Assert.True(Assert.Single(recorder.Finish()).Interrupted);
    }
}
