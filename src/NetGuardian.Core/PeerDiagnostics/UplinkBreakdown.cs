namespace NetGuardian.Core.PeerDiagnostics;

public sealed record TargetProfile(int Replies,double? P50Ms,int? P95Ms,int Timeouts,int Unreachable,
    int OtherStatus,int Failed,int NotSent,int Unknown)
{
    internal static TargetProfile From(IEnumerable<TimedProbe> probes)
    {
        var byResult = probes.ToLookup(p => p.Outcome);
        var ok = byResult[ProbeOutcome.Reply].Select(p => p.RttMs).OfType<int>().Where(r => r >= 0).Order().ToArray();
        int? Percentile(double p) => ok.Length == 0 ? null : ok[(int)Math.Ceiling(p * ok.Length) - 1];
        double? median = ok.Length == 0 ? null : ((double)ok[(ok.Length-1)/2] + ok[ok.Length/2]) / 2;
        return new(ok.Length,median,Percentile(.95),byResult[ProbeOutcome.TimedOut].Count(),
            byResult[ProbeOutcome.Unreachable].Count(),byResult[ProbeOutcome.OtherStatus].Count(),
            byResult[ProbeOutcome.Failed].Count(),byResult[ProbeOutcome.NotSent].Count(),byResult[ProbeOutcome.Unknown].Count());
    }
}

public sealed record ProtocolActivity(int Windows,decimal DurationMs,decimal? TcpSegments,decimal? UdpDatagrams,
    int TcpWindows,int UdpWindows)
{
    internal static ProtocolActivity From(JournalEntry[] rows)
    {
        var data = rows.Where(r => r.Protocol is { Valid:true }).DistinctBy(r =>
            (r.Session,r.Protocol!.Window)).Select(r => r.Protocol!).ToArray();
        decimal? Sum(Func<ProtocolCounters,long?> field)
        {
            var values = data.SelectMany(p => new[] { field(p.IPv4),field(p.IPv6) }).OfType<long>().ToArray();
            return values.Length == 0 ? null : values.Sum(v => (decimal)v);
        }
        return new(data.Length,data.Sum(p => (decimal)p.Window.EndMs - p.Window.StartMs),
            Sum(p => p.TcpSent),Sum(p => p.UdpSent),
            data.Count(p => p.IPv4.TcpSent != null || p.IPv6.TcpSent != null),
            data.Count(p => p.IPv4.UdpSent != null || p.IPv6.UdpSent != null));
    }
}

// 只在同一会话已测的完整进程秒内计算字节份额。系统协议段数不参与。
public sealed record ProcessProtocol(int Seconds,long TcpSent,long UdpSent)
{
    public double? TcpPercent => TcpSent + UdpSent > 0 ? TcpSent * 100d / (TcpSent + UdpSent) : null;

    public static ProcessProtocol? From(JournalEntry[] samples,TrafficSnapshot detail)
    {
        var seconds = samples.GroupBy(r => r.Frame.Local.At.ToUnixTimeSeconds())
            .Where(g => g.All(r => r.SpeedTest == null)).Select(g => g.Key).ToHashSet();
        var rows = detail.Rows.Where(r => seconds.Contains(r.At.ToUnixTimeSeconds())).ToArray();
        if (rows.Length == 0) return null;
        return new(rows.Length,rows.Sum(r => r.Totals.Sum(a => a.TcpUp)),rows.Sum(r => r.Totals.Sum(a => a.UdpUp)));
    }
}

public sealed class UploadBand
{
    private readonly HashSet<(Guid,int,SampleWindow)> _windows = [];
    public int Groups { get; private set; }
    public int BothTimeout { get; private set; }
    public int SingleIssue { get; private set; }
    public int Normal { get; private set; }
    public int OtherIssues { get; private set; }
    public int Failed { get; private set; }
    public int GatewayReply { get; private set; }
    public int GatewaySlow { get; private set; }
    public int GatewayNoReply { get; private set; }
    public int GatewayUnknown { get; private set; }
    public decimal DurationMs { get; private set; }

    internal void Add(JournalEntry row,SampleWindow window)
    {
        if (EvidenceAnalysis.Issue(row.PublicA) is not bool a || EvidenceAnalysis.Issue(row.PublicB) is not bool b)
        { Failed++; return; }
        Groups++;
        if (_windows.Add((row.Session,row.Frame.Local.Route,window)))
            DurationMs += (decimal)window.EndMs - window.StartMs;
        if (!a && !b) Normal++;
        else if (a != b) SingleIssue++;
        else if (row.PublicA.Outcome == ProbeOutcome.TimedOut && row.PublicB.Outcome == ProbeOutcome.TimedOut)
            BothTimeout++;
        else OtherIssues++;

        if (row.Gateway.Window is not { } g || !window.Overlaps(g)) { GatewayUnknown++; return; }
        switch (row.Gateway.Outcome)
        {
            case ProbeOutcome.Reply when row.Gateway.RttMs is >= 100: GatewaySlow++; break;
            case ProbeOutcome.Reply when row.Gateway.RttMs is >= 0: GatewayReply++; break;
            case ProbeOutcome.TimedOut or ProbeOutcome.Unreachable: GatewayNoReply++; break;
            default: GatewayUnknown++; break;
        }
    }
}

public sealed record UplinkBreakdown(UploadBand[] Regular,UploadBand[] Waiting,int NoRegularWindow,
    int WaitMissing,int WaitTooShort,int WaitMisaligned,int ExcludedTests,
    TargetProfile PublicA,TargetProfile PublicB,TargetProfile Gateway,ProtocolActivity Protocol)
{
    public static int? Band(double? mbps) =>
        mbps is not double rate || !double.IsFinite(rate) || rate < 0
            ? null : rate switch { < 15 => 0, < 40 => 1, < 75 => 2, _ => 3 };

    public static UplinkBreakdown Analyze(IReadOnlyList<JournalEntry> rows)
    {
        static UploadBand[] Bands() => [new(),new(),new(),new()];
        var regular = Bands();
        var waiting = Bands();
        int missing = 0, noWait = 0, tooShort = 0, offset = 0;
        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.SpeedTest != null) continue;
            var match = EvidenceAnalysis.Match(rows,i,out _);
            if (match?.Traffic is { } span && Band(match.Frame.Local.Up * 8d / 1_000_000) is int band)
                regular[band].Add(row,span);
            else missing++;
            if (row.ProbeTraffic is not { } wait || row.Frame.Local.Route <= 0 ||
                !wait.Valid(row.AnchorMs,row.PublicA,row.PublicB,row.Gateway)) noWait++;
            else if (wait.Window.EndMs - wait.Window.StartMs < 100) tooShort++;
            else if (!wait.Comparable(row.PublicA,row.PublicB,row.Gateway)) offset++;
            else if (Band(wait.Mbps) is int bucket) waiting[bucket].Add(row,wait.Window);
        }
        var active = rows.Where(r => r.SpeedTest == null).ToArray();
        return new(regular,waiting,missing,noWait,tooShort,offset,rows.Count - active.Length,
            TargetProfile.From(active.Select(r => r.PublicA)),TargetProfile.From(active.Select(r => r.PublicB)),
            TargetProfile.From(active.Select(r => r.Gateway)),ProtocolActivity.From(active));
    }
}
