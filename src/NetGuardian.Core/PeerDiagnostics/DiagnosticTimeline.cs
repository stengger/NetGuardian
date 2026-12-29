namespace NetGuardian.Core.PeerDiagnostics;

public sealed record MetricRange(double Min, double Max);
public sealed record TimelineCell(int Column, MetricRange? Upload, MetricRange? Download, MetricRange? ProcessUpload,
    MetricRange? Response, MetricRange? Cpu, MetricRange? AppCpu, MetricRange? Gpu, int Timeouts, bool Load,
    bool Marked, bool SystemEvent, int ValidProbes, int MissingProbes)
{
    public int MeasuredProcesses { get; init; }
    public bool ProcessGap { get; init; }
    public MetricRange? TimeoutRange => ValidProbes > 0 ? new(0, Timeouts) : null;
}

public sealed record DiagnosticTimeline(ExperimentSummary Summary, int Columns, TimelineCell[][] Segments,
    int[] Markers, int[] Events)
{
    private IEnumerable<TimelineCell> Cells => Segments.SelectMany(s => s);
    public int ProcessReadings => Cells.Sum(c => c.MeasuredProcesses);
    public double? ProcessPeak => Cells.Max(c => c.ProcessUpload?.Max);
    public bool TrafficLimited { get; init; }
    public UplinkBreakdown? Uplink { get; init; }
    public ProcessProtocol? ProcessProtocol { get; init; }
    public int ValidProbes => Cells.Sum(c => c.ValidProbes);
    public int MissingProbes => Cells.Sum(c => c.MissingProbes);
    public int TotalTimeouts => Cells.Sum(c => c.Timeouts);

    public static DiagnosticTimeline Build(JournalEntry[] rows, int columns, DateTimeOffset[] marks,
        DateTimeOffset[] events, IReadOnlyDictionary<DateTimeOffset, long>? measuredProcessBytes = null)
    {
        var summary = ExperimentSummary.From(rows, ExperimentLabels.Empty);
        columns = Math.Clamp(columns, 1, 2048);
        long duration = Math.Max(1, (summary.Last - summary.First).Ticks);
        int Column(DateTimeOffset at) => (int)Math.Clamp((at - summary.First).Ticks * (double)(columns - 1) / duration,
            0, columns - 1);
        int[] Positions(DateTimeOffset[] points) => points.Where(t => t >= summary.First && t <= summary.Last)
            .Select(Column).Distinct().Order().ToArray();
        var markers = Positions(marks);
        var system = Positions(events);
        static MetricRange? Span(IEnumerable<double?> source)
        {
            var values = source.OfType<double>().ToArray();
            return values.Length == 0 ? null : new(values.Min(), values.Max());
        }
        TimelineCell Cell(IGrouping<int, JournalEntry> group)
        {
            var measured = group.Select(r => measuredProcessBytes != null &&
                measuredProcessBytes.TryGetValue(r.Frame.Local.At, out var bytes) && bytes >= 0
                ? bytes * 8d / 1_000_000 : (double?)null).ToArray();
            var probes = group.SelectMany(row => new[] { row.PublicA, row.PublicB }).ToArray();
            var valid = probes.Count(p => p.Outcome is ProbeOutcome.Reply or ProbeOutcome.TimedOut
                or ProbeOutcome.Unreachable or ProbeOutcome.OtherStatus);
            return new(group.Key,
                Span(group.Select(r => r.Traffic.HasValue ? r.Frame.Local.Up * 8d / 1_000_000 : null)),
                Span(group.Select(r => r.Traffic.HasValue ? r.Frame.Local.Down * 8d / 1_000_000 : null)),
                Span(measured),
                Span(probes.Where(p => p.Outcome == ProbeOutcome.Reply).Select(p => (double?)p.RttMs)),
                Span(group.Select(r => (double?)r.Frame.Local.Cpu)),
                Span(group.Select(r => r.Performance?.Cpu)), Span(group.Select(r => r.Performance?.Peak)),
                probes.Count(p => p.Outcome == ProbeOutcome.TimedOut), group.First().SpeedTest != null,
                markers.Contains(group.Key), system.Contains(group.Key), valid, probes.Length - valid)
                { MeasuredProcesses = measured.Count(n => n.HasValue), ProcessGap = measured.Any(n => !n.HasValue) };
        }
        var segments = new List<TimelineCell[]>();
        int first = 0;
        for (int i = 1; i <= rows.Length; i++)
        {
            if (i < rows.Length && rows[i].Sequence - rows[i - 1].Sequence == 1 &&
                (rows[i].Frame.Local.At - rows[i - 1].Frame.Local.At).TotalSeconds <= 2.5 &&
                rows[i].Frame.Local.Route == rows[i - 1].Frame.Local.Route &&
                (rows[i].SpeedTest == null) == (rows[i - 1].SpeedTest == null)) continue;
            segments.Add(rows[first..i].GroupBy(row => Column(row.Frame.Local.At)).Select(Cell).ToArray());
            first = i;
        }
        return new(summary, columns, segments.ToArray(), markers, system) { Uplink = UplinkBreakdown.Analyze(rows) };
    }
}
