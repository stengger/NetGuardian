using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NetGuardian.Core.PeerDiagnostics;

public sealed record JournalEntry(Guid Session, int Sequence, Frame Frame, SampleWindow? Traffic,
    TimedProbe Gateway, TimedProbe PublicA, TimedProbe PublicB,
    long? AnchorMs = null, DateTimeOffset? Started = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PeerObservation? Observation { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SpeedExposure? SpeedTest { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProtocolInterval? Protocol { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AppPerformance? Performance { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProbeTraffic? ProbeTraffic { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WifiObservation? Wifi { get; init; }

    internal bool Valid => Performance is not { Valid: false } && Protocol is not { Valid: false } && SpeedTest is not { Valid: false } && (Observation == null || Observation.Valid && Frame?.Direct?.EffectiveMode == LinkMode.Direct) &&
        Session != Guid.Empty && Sequence > 0 && Frame?.Local is { Valid: true } local &&
        local.At.Year is >= 2000 and <= 9900 && (Started == null || Started.Value.Year >= 2000 && Started <= local.At) &&
        AnchorMs is null or >= 0 && (Traffic == null || Traffic is { StartMs: >= 0 } t && t.EndMs > t.StartMs &&
            local.Up != null && local.Down != null && local.Route > 0) &&
        ValidProbe(Gateway, local.Gateway) && ValidProbe(PublicA, local.PublicA) && ValidProbe(PublicB, local.PublicB) &&
        (Wifi == null || local.Route > 0 && local.Exit == ExitKind.Wireless && Wifi.Valid(AnchorMs)) &&
        (ProbeTraffic == null || local.Route > 0 && local.Exit != ExitKind.Unknown &&
            ProbeTraffic.Valid(AnchorMs,PublicA,PublicB,Gateway)) &&
        Frame.Direct is not ({ Peer.Valid: false } or { Outgoing.Valid: false } or { Incoming.Valid: false }
            or { Rtt: < 0 or > 60000 }) && (Frame.Direct?.Mode is not { } mode || Enum.IsDefined(mode) &&
            (mode != LinkMode.SummaryOnly || Frame.Direct is { Rtt: null, Incoming: null, Outgoing: null }));

    private static bool ValidProbe(TimedProbe? probe, int? legacy)
    {
        if (probe == null || !Enum.IsDefined(probe.Outcome)) return false;
        if (probe.Outcome == ProbeOutcome.Unknown) return probe == TimedProbe.Unknown;
        if (probe.Legacy != legacy || (probe.Outcome == ProbeOutcome.Reply ? probe.RttMs == null : probe.RttMs != null))
            return false;
        return probe.Outcome == ProbeOutcome.NotSent ? probe.Window == null :
            probe.Window is { StartMs: >= 0 } w && w.EndMs >= w.StartMs;
    }
}

public sealed record JournalSnapshot(JournalEntry[] Rows, IReadOnlySet<Guid> Closed, bool Damaged, bool Limited);

// 每行是独立提交的一批，换行符也必须完整。只向本实例创建的分段追加，重开后另建分段。
public sealed class DiagnosticJournal(string directory, Func<DateTimeOffset>? clock = null)
{
    private sealed record Batch(int Schema, JournalEntry[] Rows, Guid? Closed);
    private const int MaxLine = 256 * 1024, MaxSegment = 1024 * 1024;
    private const long Capacity = 64L * 1024 * 1024;
    private readonly DirectoryInfo _folder = new(Path.GetFullPath(directory));
    private readonly object _gate = new();
    private static readonly JsonSerializerOptions Options = new()
    {
        MaxDepth = 12, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private string? _current;
    private long _length, _minute;
    private bool _limited;
    private int _segmentSchema;
    private static int Schema(IReadOnlyList<JournalEntry> rows) =>
        rows.Any(r => r.Wifi != null) ? 8 :
        rows.Any(r => r.ProbeTraffic != null) ? 7 : rows.Any(r => r.Performance?.Codec != null) ? 6 :
        rows.Any(r => r.Performance != null) ? 5 : rows.Any(r => r.Protocol != null) ? 4 :
        rows.Any(r => r.SpeedTest != null) ? 3 : rows.Any(r => r.Observation != null) ? 2 : 1;
    private DateTimeOffset Now => clock?.Invoke() ?? DateTimeOffset.UtcNow;

    private void CheckFolder()
    {
        for (var dir = _folder; dir != null; dir = dir.Parent)
        {
            dir.Refresh();
            if (dir.LinkTarget != null || dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException();
        }
    }

    private (FileInfo File, long Minute)[] Segments()
    {
        var segments = new List<(FileInfo File, long Minute)>();
        foreach (var file in _folder.EnumerateFiles("ng1-*.ngj"))
        {
            var name = file.Name;
            if (name.Length != 53 || name[16] != '-' ||
                !long.TryParse(name.AsSpan(4, 12), NumberStyles.None, CultureInfo.InvariantCulture, out var minute) ||
                !Guid.TryParseExact(name.AsSpan(17, 32), "N", out _)) continue;
            if (file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.LinkTarget != null) continue;
            if (segments.Count >= 4096) throw new InvalidDataException();
            segments.Add((file, minute));
        }
        return segments.OrderByDescending(s => s.Minute).ThenByDescending(s => s.File.LastWriteTimeUtc).ToArray();
    }

    public void AppendBatch(IReadOnlyList<JournalEntry> entries, Guid? closed = null)
    {
        if (entries.Count > 64 || entries.Any(r => r is not { Valid: true }) || closed == Guid.Empty)
            throw new InvalidDataException();
        if (entries.Count == 0 && closed == null) return;
        var schema = Schema(entries);
        var data = JsonSerializer.SerializeToUtf8Bytes(new Batch(schema, entries.ToArray(), closed), Options);
        if (data.Length > MaxLine) throw new InvalidDataException();
        lock (_gate)
        {
            CheckFolder();
            _folder.Create();
            var now = Now;
            long minute = now.UtcTicks / TimeSpan.TicksPerMinute;
            long remaining = Capacity - data.Length - 1;
            foreach (var (file, stamp) in Segments())
            {
                if (stamp < minute - 60 || file.Length > remaining)
                {
                    if (stamp >= minute - 60) _limited = true;
                    if (file.FullName == _current) _current = null;
                    file.Delete();
                }
                else remaining -= file.Length;
            }
            // 旧版在未知批次处停止读取该段。隔离新字段，避免连带丢失后续可读记录。
            var create = _current == null || minute != _minute || _segmentSchema != Math.Max(5,schema) ||
                _length + data.Length + 1 > MaxSegment;
            if (create)
            {
                _current = Path.Combine(_folder.FullName, FormattableString.Invariant($"ng1-{minute:D12}-{Guid.NewGuid():N}.ngj"));
                _minute = minute;
                _segmentSchema = Math.Max(5,schema);
                _length = 0;
            }
            try
            {
                if (!create && File.GetAttributes(_current!).HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException();
                using var stream = new FileStream(_current!, create ? FileMode.CreateNew : FileMode.Open,
                    FileAccess.ReadWrite, FileShare.Read);
                if (stream.Length != _length) throw new InvalidDataException();
                stream.Position = _length;
                stream.Write(data);
                stream.WriteByte((byte)'\n');
                stream.Flush(true);
                stream.Position = _length;
                var check = new byte[data.Length];
                stream.ReadExactly(check);
                if (!data.AsSpan().SequenceEqual(check) || stream.ReadByte() != '\n') throw new IOException();
                _length = stream.Length;
            }
            catch
            {
                _current = null;
                throw;
            }
        }
    }

    public JournalEntry[] Read(Guid session, DateTimeOffset after, DateTimeOffset through) =>
        Snapshot().Rows.Where(r => r.Session == session && r.Frame.Local.At > after && r.Frame.Local.At <= through)
            .OrderBy(r => r.Sequence).ToArray();

    public JournalSnapshot Snapshot()
    {
        lock (_gate)
        {
            CheckFolder();
            if (!_folder.Exists) return new([], new HashSet<Guid>(), false, false);
            var rows = new Dictionary<(Guid, int), JournalEntry>();
            var closed = new HashSet<Guid>();
            var cutoff = Now.AddHours(-1);
            bool damaged = false, limited = _limited;
            long remaining = Capacity;
            foreach (var (file, minute) in Segments())
            {
                if (minute < cutoff.UtcTicks / TimeSpan.TicksPerMinute) continue;
                if (file.Length > remaining) { limited = true; break; }
                remaining -= file.Length;
                if (file.Length is <= 0 or > MaxSegment) { damaged = true; continue; }
                using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var bytes = new byte[(int)file.Length];
                stream.ReadExactly(bytes);
                var line = bytes.AsSpan();
                while (!line.IsEmpty)
                {
                    var end = line.IndexOf((byte)'\n');
                    if (end is <= 0 or > MaxLine) { damaged = true; break; }
                    Batch? batch;
                    try { batch = JsonSerializer.Deserialize<Batch>(line[..end], Options); }
                    catch (JsonException) { damaged = true; break; }
                    if (batch is not { Schema: >= 1 and <= 8, Rows.Length: <= 64 } ||
                        batch.Rows.Any(r => r is not { Valid: true }) || batch.Schema != Schema(batch.Rows))
                    {
                        damaged = true;
                        break;
                    }
                    foreach (var row in batch.Rows.Where(r => r.Frame.Local.At > cutoff))
                    {
                        var key = (row.Session, row.Sequence);
                        if (!rows.TryAdd(key, row) && rows[key] != row) damaged = true;
                    }
                    if (batch.Closed is { } id) closed.Add(id);
                    line = line[(end + 1)..];
                }
            }
            var ordered = rows.Values.OrderBy(r => r.Frame.Local.At).ThenBy(r => r.Sequence).ToArray();
            return new(ordered, closed, damaged, limited);
        }
    }
}
