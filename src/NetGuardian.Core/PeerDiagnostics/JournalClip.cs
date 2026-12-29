namespace NetGuardian.Core.PeerDiagnostics;

public static class JournalClip
{
    public static Clip? Stutter(Guid session, DateTimeOffset at, IEnumerable<JournalEntry> rows)
    {
        if (session == Guid.Empty || at.Year is < 2000 or > 9900) throw new InvalidDataException();
        var window = rows.Where(r => r.Session == session && (r.Frame.Local.At - at).TotalSeconds is >= -20 and <= 10)
            .Take(65).OrderBy(r => r.Sequence).ToArray();
        if (window.Length == 0) return null;
        if (window.Length > 64 || window.Any(r => !r.Valid)) throw new InvalidDataException();
        var gap = false;
        foreach (var (left, right) in window.Zip(window.Skip(1)))
        {
            if (left.Sequence >= right.Sequence || left.Frame.Local.At >= right.Frame.Local.At)
                throw new InvalidDataException();
            gap |= right.Sequence - left.Sequence > 1;
        }
        return new(at, Marker.Stutter, window.Select(r => r.Frame).ToArray(), gap);
    }
}
