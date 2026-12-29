namespace NetGuardian.Core.PeerDiagnostics;

public enum DetailStatus { SummaryOnly, Available, Expired }
public enum Endpoint { Unknown, Desktop, Laptop, PhoneA, PhoneB, Tablet }
public enum ScreenCount { Unknown, Single, Dual }
public enum RemoteCategory { Unknown, Uu, Wujie, Other }
public enum LinkCategory { Unknown, Wired, Wireless, Cellular }
public enum Workload { Unknown, Game, Video, Desktop, GameAndVideo }
public enum Experience { Unknown, Smooth, Stutter, Mixed }

public sealed record ExperimentLabels(Endpoint Controller, Endpoint Host, ScreenCount Screens, int BitrateMbps,
    RemoteCategory Remote, LinkCategory Network, Workload Load, Experience Feeling)
{
    public static ExperimentLabels Empty { get; } = new(0, 0, 0, 0, 0, 0, 0, 0);
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TrialSettings? Settings { get; init; }
    internal bool Valid => Enum.IsDefined(Controller) && Enum.IsDefined(Host) && Enum.IsDefined(Screens) &&
        BitrateMbps is >= 0 and <= 1000 && Enum.IsDefined(Remote) && Enum.IsDefined(Network) &&
        Enum.IsDefined(Load) && Enum.IsDefined(Feeling) && Settings is not { Valid:false } &&
        (Settings != null || Load != Workload.GameAndVideo);
    public bool Specified => Valid && Controller != 0 && Host != 0 && Screens != 0 && BitrateMbps > 0 &&
        Remote != 0 && Network != 0 && Load != 0 && Feeling != 0 && Settings is { Complete:true };
}

public sealed record ExperimentSummary(Guid Id, Guid Session, DateTimeOffset First, DateTimeOffset Last,
    int FirstSequence, int LastSequence, int Count, int Gaps, int Routes, ExperimentLabels Labels,
    EvidenceAnalysis Analysis, int Replies, int? ProbeP50Ms, int? ProbeP95Ms, double? MeanUpMbps,
    double? MeanDownMbps, double? MeanCpu, double? MeanGpu, int CpuSamples, int GpuSamples)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public WirelessCoverage? Wireless { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public StreamLog? Stream { get; init; }
    public bool Pinned { get; init; }
    public bool Visible(DateTimeOffset now) => BaselinePolicy.Visible(Last,now,Pinned);
    public DetailStatus DetailState(IEnumerable<JournalEntry> rows, DateTimeOffset now) =>
        First <= now.AddHours(-1) ? DetailStatus.Expired :
        DetailsAvailable(rows,now) ? DetailStatus.Available : DetailStatus.SummaryOnly;
    public DateTimeOffset Expires => Last.AddDays(7);
    internal bool Valid => Id != Guid.Empty && Session != Guid.Empty && First.Year is >= 2000 and <= 9900 &&
        Last.Year <= 9900 && Last >= First && Last - First <= TimeSpan.FromHours(1) &&
        FirstSequence > 0 && LastSequence >= FirstSequence && Count is > 0 and <= 7200 &&
        LastSequence - FirstSequence + 1 >= Count && Labels is { Valid: true } &&
        (Wireless == null || Wireless.Valid(Count)) && (Stream == null || Stream.Fits(this)) &&
        Analysis is { HighWithIssue: >= 0, HighWithReplies: >= 0, OtherWithIssue: >= 0, OtherWithReplies: >= 0,
            Unmatched: >= 0, ActiveTests: >= 0 } &&
        (long)Analysis.HighWithIssue + Analysis.HighWithReplies + Analysis.OtherWithIssue + Analysis.OtherWithReplies +
            Analysis.Unmatched + Analysis.ActiveTests == Count &&
        Analysis.CalibratedSamples >= 0 && Analysis.CalibratedSamples <= Analysis.UniquePeerSamples &&
        Analysis.UniquePeerSamples <= Count - Analysis.ActiveTests &&
        Analysis.HighNearIssue >= 0 && Analysis.HighNearIssue <= Count - Analysis.ActiveTests &&
        Analysis.WorstOutgoing is not { Valid:false } && Analysis.WorstIncoming is not { Valid:false } &&
        Rate(Analysis.IssuePeakMbps) && Rate(Analysis.CounterexamplePeakMbps) &&
        Gaps >= 0 && Gaps < Count && Routes >= 0 && Routes <= Count &&
        CpuSamples >= 0 && CpuSamples <= Count && GpuSamples >= 0 && GpuSamples <= Count &&
        Replies >= 0 && Replies <= Count * 2 && (Replies == 0 ? ProbeP50Ms == null && ProbeP95Ms == null :
            ProbeP50Ms >= 0 && ProbeP95Ms >= ProbeP50Ms) &&
        Rate(MeanUpMbps) && Rate(MeanDownMbps) &&
        MeanCpu is null or >= 0 and <= 100 && MeanGpu is null or >= 0 and <= 100;

    private static bool Rate(double? value) => value == null || value >= 0 && double.IsFinite(value.Value);

    public static ExperimentSummary From(JournalEntry[] rows, ExperimentLabels labels)
    {
        if (rows.Length is 0 or > 7200 || !labels.Valid || rows.Any(row => row.Session != rows[0].Session) ||
            rows.Zip(rows.Skip(1)).Any(pair => pair.Second.Sequence <= pair.First.Sequence ||
                pair.Second.Frame.Local.At <= pair.First.Frame.Local.At)) throw new InvalidDataException();
        var active = rows.Where(r => r.SpeedTest == null).ToArray();
        var replies = active.SelectMany(row => new[] { row.PublicA, row.PublicB })
            .Where(p => p.Outcome == ProbeOutcome.Reply && p.RttMs >= 0)
            .Select(p => p.RttMs!.Value).Order().ToArray();
        int? Percentile(double fraction) => replies.Length > 0 ? replies[(int)Math.Ceiling(replies.Length * fraction) - 1] : null;
        var gpu = active.Where(r => r.Performance is { State: PerformanceState.Running, Peak: not null }).ToArray();
        var rates = active.Where(row => row.Traffic != null).ToArray();
        double? AverageRate(Func<Reading, long?> metric)
        {
            double bytes = 0, duration = 0;
            foreach (var row in rates)
            {
                if (metric(row.Frame.Local) is not { } rate || row.Traffic is not { } window) continue;
                var ms = window.EndMs - window.StartMs;
                if (ms <= 0) continue;
                duration += ms;
                bytes += rate * (double)ms;
            }
            return duration > 0 ? bytes / duration * 8 / 1_000_000 : null;
        }
        var session = new JournalSession(rows[0].Session, rows[0].Frame.Local.At, rows, false);
        return new(Guid.NewGuid(), session.Id, session.First.Frame.Local.At.ToUniversalTime(),
            session.Last.Frame.Local.At.ToUniversalTime(), session.First.Sequence, session.Last.Sequence, rows.Length,
            session.Gaps, active.Select(row => row.Frame.Local.Route).Distinct().Count(), labels,
            EvidenceAnalysis.Analyze(rows), replies.Length, Percentile(.5), Percentile(.95),
            AverageRate(r => r.Up), AverageRate(r => r.Down), active.Average(row => (double?)row.Frame.Local.Cpu),
            gpu.Average(row => row.Performance!.Peak), active.Count(r => r.Frame.Local.Cpu != null), gpu.Length)
            { Wireless = WirelessCoverage.From(active) };
    }

    public bool DetailsAvailable(IEnumerable<JournalEntry> rows, DateTimeOffset now) =>
        First > now.AddHours(-1) && rows.Count(row => row.Session == Session && row.Sequence >= FirstSequence &&
            row.Sequence <= LastSequence && row.Frame.Local.At >= First && row.Frame.Local.At <= Last) == Count;
}

public sealed record ExperimentComparison(bool Controlled, string[] Changed, bool SameCoverage, bool BothCalibrated)
{
    internal static bool Continuous(ExperimentSummary s) => s.Valid && s.Last > s.First &&
        s.LastSequence-s.FirstSequence+1 == s.Count && s.Gaps == 0 &&
        (s.Last-s.First).TotalSeconds <= 2.5*(s.Count-1);

    internal static bool Intersects(ExperimentSummary a,ExperimentSummary b) =>
        a.First <= b.Last && b.First <= a.Last ||
        a.Session == b.Session && a.FirstSequence <= b.LastSequence && b.FirstSequence <= a.LastSequence;

    internal static StreamMode? ObservedMode(ExperimentSummary s)
    {
        var mode = StreamMode.Unknown;
        if (s.Stream == null) return mode;
        foreach (var m in s.Stream.Marks)
        {
            if (m.Mode == StreamMode.Unknown) continue;
            if (mode != StreamMode.Unknown && mode != m.Mode) return null;
            mode = m.Mode;
        }
        return mode;
    }

    public static ExperimentComparison Compare(ExperimentSummary a, ExperimentSummary b)
    {
        var changed = new List<string>();
        var x = a.Labels;
        var y = b.Labels;
        if (x.Controller != y.Controller) changed.Add(nameof(x.Controller));
        if (x.Host != y.Host) changed.Add(nameof(x.Host));
        if (x.Screens != y.Screens) changed.Add(nameof(x.Screens));
        if (x.BitrateMbps != y.BitrateMbps) changed.Add(nameof(x.BitrateMbps));
        if (x.Remote != y.Remote) changed.Add(nameof(x.Remote));
        if (x.Network != y.Network) changed.Add(nameof(x.Network));
        if (x.Load != y.Load) changed.Add(nameof(x.Load));
        if (x.Settings is { } left && y.Settings is { } right)
        {
            if (left.TargetFps != right.TargetFps) changed.Add(nameof(left.TargetFps));
            if (left.Resolution != right.Resolution) changed.Add(nameof(left.Resolution));
            if (left.Proxy != right.Proxy) changed.Add(nameof(left.Proxy));
            if (left.HostNetwork != right.HostNetwork) changed.Add(nameof(left.HostNetwork));
            if (left.Background != right.Background) changed.Add(nameof(left.Background));
        }
        bool equal = Continuous(a) && Continuous(b) && a.Count == b.Count && a.Count >= 2 &&
            Math.Abs(((a.Last - a.First) - (b.Last - b.First)).TotalSeconds) <= 0.25 &&
            a.Analysis.Matched > 0 && a.Analysis.Matched == b.Analysis.Matched &&
            a.Analysis.Unmatched <= 1 && b.Analysis.Unmatched <= 1 &&
            a.Analysis.ActiveTests == 0 && b.Analysis.ActiveTests == 0 && a.Routes == 1 && b.Routes == 1 &&
            a.CpuSamples == b.CpuSamples && a.GpuSamples == b.GpuSamples;
        bool paired = a.Analysis.CalibratedSamples == a.Count && b.Analysis.CalibratedSamples == b.Count;
        bool distinct = a.Id != b.Id && !Intersects(a,b);
        bool sameLink = ObservedMode(a) is { } mode && mode == ObservedMode(b);
        return new(equal && paired && distinct && sameLink && x.Specified && y.Specified && changed.Count == 1,
            changed.ToArray(), equal, paired);
    }
}
