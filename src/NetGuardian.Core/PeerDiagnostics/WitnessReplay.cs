namespace NetGuardian.Core.PeerDiagnostics;

public enum MachineRole { Unknown, Controller, Host, SameNetwork }

// 只用于本机回放，不写回 Clip，也不将第三端带入网络消息。
public sealed record WitnessRow(Frame? Original, Reading? Witness)
{
    public static WitnessRow Combine(Frame original, Frame? witness) => new(original, witness?.Local);
}

public sealed record WitnessStats(int Samples, int PublicPairs, int BothUnanswered, int GatewayRepliedDuringIssue,
    int Wireless, int ObservedUpload, int HighUpload)
{
    internal static WitnessStats From(IEnumerable<Reading> readings)
    {
        var rows = readings.DistinctBy(r => r.At).ToArray();
        var missed = rows.Where(r => r is { PublicA: -1, PublicB: -1 }).ToArray();
        return new(rows.Length, rows.Count(r => r.PublicA.HasValue && r.PublicB.HasValue), missed.Length,
            missed.Count(r => r.Gateway >= 0), rows.Count(r => r.Exit == ExitKind.Wireless),
            rows.Count(r => r.Up.HasValue), rows.Count(r => r.Up >= EvidenceAnalysis.HighBytesPerSecond));
    }
}

public sealed class WitnessReplay
{
    private readonly Frame[] _primary;
    private readonly Reading[] _reference;
    public DateTimeOffset MainMark { get; }
    public DateTimeOffset WitnessMark { get; }
    public MachineRole LocalRole { get; }
    public MachineRole OtherRole => LocalRole == MachineRole.Host ? MachineRole.Controller : MachineRole.Host;
    public bool MainPartial { get; }
    public bool WitnessPartial { get; }
    public WitnessStats Local { get; }
    public WitnessStats Peer { get; }
    public WitnessStats Reference { get; }

    private WitnessReplay(Clip main, Clip witness, MachineRole localRole)
    {
        LocalRole = localRole;
        MainMark = main.At;
        WitnessMark = witness.At;
        MainPartial = !main.Complete;
        WitnessPartial = !witness.Complete;
        _primary = main.Frames.ToArray();
        _reference = witness.Frames.Select(f => f.Local).ToArray();
        // 文件不含机器身份。只能拒绝已经出现的观测，不能用路径或名称推定来自另一台机器。
        var local = _primary.Select(f => f.Local).ToHashSet();
        var peer = _primary.Select(f => f.Direct?.Peer).OfType<Reading>().ToHashSet();
        if (_reference.All(local.Contains) || _reference.All(peer.Contains)) throw new InvalidDataException();
        Local = WitnessStats.From(local);
        Peer = WitnessStats.From(peer);
        Reference = WitnessStats.From(_reference);
    }

    public static WitnessReplay Create(Clip main, Clip witness, MachineRole localRole)
    {
        if (localRole is not (MachineRole.Controller or MachineRole.Host))
            throw new ArgumentOutOfRangeException(nameof(localRole));
        return new(ClipStore.Validate(main), ClipStore.Validate(witness), localRole);
    }

    public static WitnessReplay Load(Clip main, string path, MachineRole localRole, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(path) || !string.Equals(Path.GetExtension(path), ".ngclip", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(@"\\") || path.StartsWith("//")) throw new InvalidDataException();
        var file = new FileInfo(path);
        if (OperatingSystem.IsWindows() && (file.FullName.AsSpan(2).Contains(':') ||
            new DriveInfo(file.FullName[..2]).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram)))
            throw new InvalidDataException();
        for (var parent = file.Directory; parent != null; parent = parent.Parent)
            if (parent.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
        if ((file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Directory)) != 0)
            throw new InvalidDataException();
        token.ThrowIfCancellationRequested();
        var clip = ClipStore.Read(file.FullName);
        token.ThrowIfCancellationRequested();
        return Create(main, clip, localRole);
    }

    // 仅将互为最近、没有并列的观测放在同一显示行。750 ms 沿用两机回放的显示容差，不代表探测时长。
    public WitnessRow[] Rows(int offsetMs = 0)
    {
        if (offsetMs is < -86_400_000 or > 86_400_000) throw new ArgumentOutOfRangeException(nameof(offsetMs));
        var main = _primary.Select(f => (f.Local.At - MainMark).Ticks).ToArray();
        var other = _reference.Select(r => (r.At - WitnessMark).Ticks - offsetMs * TimeSpan.TicksPerMillisecond).ToArray();
        static int Closest(long[] times, long target)
        {
            long best = 750 * TimeSpan.TicksPerMillisecond + 1;
            int index = -1;
            for (int i = 0; i < times.Length; i++)
            {
                long distance = Math.Abs(times[i] - target);
                if (distance < best) { index = i; best = distance; }
                else if (distance == best) index = -1;
            }
            return index;
        }
        var result = new List<(long At, WitnessRow Row)>();
        var shown = new bool[other.Length];
        for (int i = 0; i < main.Length; i++)
        {
            int j = Closest(other, main[i]);
            if (j < 0 || Closest(main, other[j]) != i) result.Add((main[i], new(_primary[i], null)));
            else
            {
                result.Add((main[i], new(_primary[i], _reference[j])));
                shown[j] = true;
            }
        }
        for (int j = 0; j < other.Length; j++)
            if (!shown[j]) result.Add((other[j], new(null, _reference[j])));
        return result.OrderBy(x => x.At).Select(x => x.Row).ToArray();
    }
}
