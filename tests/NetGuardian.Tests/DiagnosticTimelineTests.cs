using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.Tests;

public sealed class DiagnosticTimelineTests
{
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
}
