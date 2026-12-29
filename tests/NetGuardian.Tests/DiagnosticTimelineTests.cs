using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.Tests;

public sealed class DiagnosticTimelineTests
{
    [Fact]
    public void 公网超时分母排除失败未发出和未知且降采样不改变总数()
    {
        var rows = Enumerable.Range(1, 5).Select(i => EvidenceAnalysisTests.Row(i, 1000, i == 5)).ToArray();
        rows[1] = rows[1] with { PublicA = TimedProbe.Unknown, PublicB = new(null, ProbeOutcome.NotSent, null) };
        rows[2] = rows[2] with { PublicA = new(new(3000, 3001), ProbeOutcome.Unreachable, null),
            PublicB = new(new(3000, 3001), ProbeOutcome.Failed, null) };
        rows[3] = rows[3] with { PublicA = new(new(4000, 4001), ProbeOutcome.OtherStatus, null) };
        foreach (var width in new[] { 1, 10 })
        {
            var line = DiagnosticTimeline.Build(rows, width, [], []);
            Assert.Equal(7, line.ValidProbes);
            Assert.Equal(3, line.MissingProbes);
            Assert.Equal(2, line.TotalTimeouts);
            if (width == 1) continue;
            var cells = Assert.Single(line.Segments);
            Assert.Equal(0, cells[0].TimeoutRange!.Max);
            Assert.Null(cells[1].TimeoutRange);
            Assert.Equal(1, cells[2].ValidProbes);
        }
    }

    [Fact]
    public void 降采样保留极值缺口与标记不伪造进程或硬件读数()
    {
        var rows = Enumerable.Range(1, 120).Where(i => i is < 30 or > 60)
            .Select(i => EvidenceAnalysisTests.Row(i, i == 12 ? 18_625_000 : 20, i == 8)).ToArray();
        var point = rows[10].Frame.Local.At;
        var line = DiagnosticTimeline.Build(rows, 20, [point], [point.AddSeconds(3)]);
        Assert.Equal(2, line.Segments.Length);
        var cells = line.Segments.SelectMany(s => s).ToArray();
        Assert.Equal(149, cells.Max(c => c.Upload?.Max));
        Assert.Contains(cells, c => c.Upload is { Max: 149, Min: < 1 });
        Assert.Equal(2, cells.Sum(c => c.Timeouts));
        Assert.Single(cells, c => c.Marked);
        Assert.Single(cells, c => c.SystemEvent);
        Assert.All(cells, c => { Assert.Null(c.Gpu); Assert.Null(c.ProcessUpload); });
        Assert.Equal(1, line.Summary.Gaps);
        Assert.Equal(rows[0].Frame.Local.At, line.Summary.First);
        Assert.Equal(rows[^1].Frame.Local.At, line.Summary.Last);
    }

    [Fact]
    public void 测速单列并在任何观测断点中断走势()
    {
        var rows = Enumerable.Range(1, 5).Select(i => EvidenceAnalysisTests.Row(i, 1000)).ToArray();
        rows[1] = rows[1] with { SpeedTest = new(rows[1].Frame.Local.At, null) };
        rows[3] = rows[3] with { Traffic = null, Performance = new(PerformanceState.Running,
            AppState.Responsive, 10, 100, 90, null, null, 300) };
        var line = DiagnosticTimeline.Build(rows, 100, [], []);
        Assert.Equal(1, line.Summary.Analysis.ActiveTests);
        var sampled = line.Segments.SelectMany(s => s).ToArray();
        Assert.Single(sampled, c => c.Load);
        Assert.Equal(90, sampled[3].Gpu!.Max);
        Assert.Null(sampled[3].Upload);
        Assert.Equal(10, sampled[3].AppCpu!.Max);
        Assert.Throws<InvalidDataException>(() => DiagnosticTimeline.Build([], 100, [], []));
    }

    [Fact]
    public void 进程流量按实测样本计算且合并列不能跨越缺测秒连线()
    {
        var rows = Enumerable.Range(1, 5).Select(i => EvidenceAnalysisTests.Row(i, 1000)).ToArray();
        var measured = new Dictionary<DateTimeOffset,long> {
            [rows[0].Frame.Local.At] = 0, [rows[2].Frame.Local.At] = 12_500_000,
            [rows[3].Frame.Local.At] = -1, [rows[4].Frame.Local.At] = 10 };
        var line = DiagnosticTimeline.Build(rows,1,[],[],measured);
        Assert.Equal(3,line.ProcessReadings);
        var cell = Assert.Single(Assert.Single(line.Segments));
        Assert.Equal(new MetricRange(0,100),cell.ProcessUpload);
        Assert.True(cell.ProcessGap);
    }
}
