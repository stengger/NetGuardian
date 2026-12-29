namespace NetGuardian.Core.PeerDiagnostics;

// 计数单位是一组本机公网探测。网卡区间必须与两次探测都相交。
// 不跨轮次、出口、缺口、测速时段配准，也不将不可用读数当作正常。
public sealed record EvidenceAnalysis(int HighWithIssue, int HighWithReplies, int OtherWithIssue,
    int OtherWithReplies, int Unmatched, int ActiveTests, int HighNearIssue, double? IssuePeakMbps,
    double? CounterexamplePeakMbps, int UniquePeerSamples, int CalibratedSamples,
    Delivery? WorstOutgoing, Delivery? WorstIncoming)
{
    public const long HighBytesPerSecond = 1_250_000;
    public int Matched => HighWithIssue + HighWithReplies + OtherWithIssue + OtherWithReplies;
    public double? IssueRate => Matched == 0 ? null : (HighWithIssue + OtherWithIssue) / (double)Matched;

    public static EvidenceAnalysis Analyze(IReadOnlyList<JournalEntry> rows)
    {
        int highBad = 0, highOk = 0, otherBad = 0, otherOk = 0, unknown = 0, active = 0, nearby = 0;
        long? issuePeak = null, counterPeak = null;
        var peers = new HashSet<(Guid, DateTimeOffset)>();
        var calibrated = new HashSet<(Guid, DateTimeOffset)>();
        Delivery? outgoing = null, incoming = null;
        for (int i = 0; i < rows.Count; ++i)
        {
            var probe = rows[i];
            if (probe.SpeedTest != null) { active++; continue; }
            if (probe.Frame.Direct is { } link)
            {
                if (link.Peer != null)
                {
                    var peerKey = (probe.Session, link.Peer.At);
                    peers.Add(peerKey);
                    if (link is { EffectiveMode: LinkMode.Direct, ClockReliable: true } &&
                        probe.Observation?.Timing is { Valid: true }) calibrated.Add(peerKey);
                }
                if (link.EffectiveMode == LinkMode.Direct)
                {
                    outgoing = Worse(outgoing, link.Outgoing);
                    incoming = Worse(incoming, link.Incoming);
                }
            }

            if (Issue(probe.PublicA) is not bool a || Issue(probe.PublicB) is not bool b)
            { unknown++; continue; }
            var abnormal = a || b;
            var matched = Match(rows,i,out bool nearHigh)?.Frame.Local.Up;
            if (nearHigh && abnormal && matched is not >= HighBytesPerSecond) nearby++;
            if (matched == null) { unknown++; continue; }
            if (abnormal) issuePeak = Math.Max(issuePeak ?? 0, matched.Value);
            if (matched >= HighBytesPerSecond)
            {
                if (abnormal) highBad++;
                else { highOk++; counterPeak = Math.Max(counterPeak ?? 0, matched.Value); }
            }
            else if (abnormal) otherBad++;
            else otherOk++;
        }
        return new(highBad, highOk, otherBad, otherOk, unknown, active, nearby,
            issuePeak * 8d / 1_000_000, counterPeak * 8d / 1_000_000,
            peers.Count, calibrated.Count, outgoing, incoming);
    }

    internal static JournalEntry? Match(IReadOnlyList<JournalEntry> rows,int i,out bool nearHigh)
    {
        nearHigh = false;
        var probe = rows[i];
        if (probe.PublicA.Window is not { } wa || probe.PublicB.Window is not { } wb ||
            wa.EndMs <= wa.StartMs || wb.EndMs <= wb.StartMs) return null;
        JournalEntry? matched = null;
        for (int j = Math.Max(0, i - 1); j <= Math.Min(i + 2, rows.Count - 1); j++)
        {
            var candidate = rows[j];
            if (candidate.Frame.Local.Up is not { } up || candidate.Traffic is not { } interval ||
                !Continuous(rows, i, j)) continue;
            if (interval.Overlaps(wa) && interval.Overlaps(wb))
            {
                // 重叠多个不同的计数区间时无法唯一归属。
                if (matched != null) return null;
                matched = candidate;
            }
            else if (up >= HighBytesPerSecond && !interval.Overlaps(wa) && !interval.Overlaps(wb) &&
                (Near(interval, wa) || Near(interval, wb))) nearHigh = true;
        }
        return matched;
    }

    private static bool Continuous(IReadOnlyList<JournalEntry> rows, int i, int j)
    {
        var origin = rows[i];
        if (origin.Session == Guid.Empty || origin.Frame.Local.Route <= 0) return false;
        for (int k = Math.Min(i, j); k <= Math.Max(i, j); k++)
        {
            var row = rows[k];
            if (row.Session != origin.Session || row.SpeedTest != null ||
                row.Frame.Local.Route != origin.Frame.Local.Route || row.Frame.Local.Exit != origin.Frame.Local.Exit ||
                row.Sequence - origin.Sequence != k - i) return false;
            if (k > Math.Min(i, j) && (row.Frame.Local.At - rows[k - 1].Frame.Local.At).TotalSeconds is <= 0 or > 2.5)
                return false;
        }
        return true;
    }

    private static bool Near(SampleWindow a, SampleWindow b) =>
        a.EndMs <= b.StartMs ? b.StartMs - a.EndMs <= 1000 : a.StartMs >= b.EndMs && a.StartMs - b.EndMs <= 1000;

    internal static bool? Issue(TimedProbe probe)
    {
        if (probe.Window is not { } w || w.EndMs <= w.StartMs) return null;
        return probe.Outcome switch
        {
            ProbeOutcome.TimedOut or ProbeOutcome.Unreachable => true,
            ProbeOutcome.Reply when probe.RttMs is >= 0 => probe.RttMs >= 100,
            _ => null
        };
    }

    private static Delivery? Worse(Delivery? old, Delivery? current) =>
        current is { Valid: true } && (old == null || current.Missing / (double)current.Sent > old.Missing / (double)old.Sent)
            ? current : old;
}
