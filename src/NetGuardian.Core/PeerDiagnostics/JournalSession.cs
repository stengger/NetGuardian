namespace NetGuardian.Core.PeerDiagnostics;

public sealed record JournalSession(Guid Id, DateTimeOffset Started, JournalEntry[] Rows, bool Closed)
{
    public JournalEntry First => Rows[0];
    public JournalEntry Last => Rows[^1];
    public int Gaps => Rows.Zip(Rows.Skip(1)).Count(pair =>
        pair.Second.Sequence - pair.First.Sequence != 1 ||
        (pair.Second.Frame.Local.At - pair.First.Frame.Local.At).TotalSeconds > 2.5);

    public static JournalSession[] From(JournalSnapshot snapshot) =>
        snapshot.Rows.GroupBy(r => r.Session).Select(group =>
        {
            var rows = group.OrderBy(r => r.Sequence).ToArray();
            var started = rows[0].Started ?? rows[0].Frame.Local.At;
            if (rows.Any(r => r.Started != null && r.Started != started) ||
                rows.Zip(rows.Skip(1)).Any(p => p.First.Frame.Local.At >= p.Second.Frame.Local.At))
                throw new InvalidDataException();
            return new JournalSession(group.Key, started, rows, snapshot.Closed.Contains(group.Key));
        }).OrderByDescending(s => s.Last.Frame.Local.At).ToArray();
}
