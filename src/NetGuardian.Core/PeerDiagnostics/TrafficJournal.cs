using System.Globalization;

namespace NetGuardian.Core.PeerDiagnostics;

// 秒记录按 UTC 自然秒标注。只用于对照同会话的时间轴，不能替代出口网卡本身的测量窗口。
public sealed class TrafficSnapshot(AppTrafficSecond[] rows, bool damaged, bool limited, bool lost)
{
    public AppTrafficSecond[] Rows { get; } = rows;
    public bool Damaged { get; } = damaged;
    public bool Limited { get; } = limited;
    public bool Lost { get; } = lost;
    private readonly Dictionary<long, long> _sent = rows.ToDictionary(
        r => r.At.UtcTicks / TimeSpan.TicksPerSecond, r => r.Totals.Sum(t => t.TcpUp + t.UdpUp));

    public long? SentAt(DateTimeOffset at) => _sent.TryGetValue(at.UtcTicks / TimeSpan.TicksPerSecond,
        out var bytes) ? bytes : null;

    public Dictionary<DateTimeOffset, long> Align(IEnumerable<JournalEntry> samples) =>
        samples.Select(s => s.Frame.Local.At).Distinct().Where(at => SentAt(at) != null)
            .ToDictionary(at => at, at => SentAt(at)!.Value);

    public TrafficRanking Rank(TrafficMinute[] history, DateTimeOffset from, DateTimeOffset until)
    {
        // 整分钟已有合计就直接使用。拆边界时只采用仍在保留期内的完整秒，不能按比例拆分钟。
        var included = new List<TrafficMinute>();
        var byMinute = Rows.Where(r => r.At >= from && r.At.AddSeconds(1) <= until)
            .ToLookup(r => r.At.UtcTicks / TimeSpan.TicksPerMinute);
        var covered = new HashSet<long>();
        var verified = new List<AppTrafficSecond>();
        var boundary = false;
        foreach (var minute in history.Where(m => m.First < until && m.Through > from))
        {
            long key = minute.First.UtcTicks / TimeSpan.TicksPerMinute;
            if (minute.First >= from && minute.Through <= until)
            {
                included.Add(minute);
                var subset = byMinute[key].Where(r => r.At >= minute.First && r.At < minute.Through).ToArray();
                foreach (var row in subset) covered.Add(row.At.UtcTicks);
                // 分钟与逐秒来自同一次写入。保留期边缘只取能与原合计核对的部分。
                var apps = minute.Apps.ToDictionary(a => a.App);
                if (subset.Length <= minute.Seconds && subset.All(r => r.Capture == minute.Capture) &&
                    subset.SelectMany(r => r.Totals).GroupBy(a => a.App).All(g =>
                        apps.TryGetValue(g.Key,out var a) && g.Sum(t => t.TcpUp + t.UdpUp) <= a.Sent &&
                        g.Sum(t => t.TcpDown + t.UdpDown) <= a.Received)) verified.AddRange(subset);
                else boundary = true;
            }
            else
            {
                var observed = byMinute[key].Count(r => r.Capture == minute.Capture &&
                    r.At >= minute.First && r.At < minute.Through);
                var start = minute.First > from ? minute.First : from;
                var end = minute.Through < until ? minute.Through : until;
                if ((end - start).TotalSeconds != observed) boundary = true;
            }
        }
        var remaining = byMinute.SelectMany(g => g).Where(r => !covered.Contains(r.At.UtcTicks)).ToArray();
        verified.AddRange(remaining);
        included.AddRange(TrafficRanking.Minutes(remaining));
        var rank = TrafficRanking.Query(included, from, until);
        return rank.WithDetails(verified.ToArray()) with { BoundaryExcluded = boundary, Complete = rank.Complete && !boundary };
    }
}

// 独立于网卡日志的匿名明细。单写者每批至多 10 秒，长度和尾标都完整才算提交。
// v2 增加匿名分类和独立网卡窗口。分段隔离旧版，文件没有名称、PID 或地址。
public sealed class TrafficJournal
{
    private const int SegmentBytes = 1024 * 1024, BatchBytes = 96 * 1024, Capacity = 48 * 1024 * 1024;
    private const uint Version = 0x0150474E, ScopedVersion = 0x0250474E;
    private const int ScopedBatchBytes = 512 * 1024;
    private uint _version;
    private readonly DirectoryInfo _folder;
    private readonly Func<DateTimeOffset> _now;
    private readonly object _gate = new();
    private string? _current;
    private long _minute, _length;
    private bool _limited;
    // 标记未能落盘时，当前实例的所有查询仍应排除这次采集。重试成功后移除。
    private readonly Dictionary<Guid,Guid> _pendingInvalid = [];
    private bool _blocked;

    public TrafficJournal(string directory, Func<DateTimeOffset>? clock = null)
    {
        _folder = new(Path.GetFullPath(directory));
        _now = clock ?? (() => DateTimeOffset.UtcNow);
    }

    private void CheckFolder()
    {
        for (var dir = _folder; dir != null; dir = dir.Parent)
        {
            dir.Refresh();
            if (dir.LinkTarget != null || dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException();
        }
    }

    private IEnumerable<(long Minute, FileInfo File)> Files()
    {
        var list = new List<(long Minute, FileInfo File)>();
        foreach (var file in _folder.EnumerateFiles("ngp1-*.ngp"))
        {
            var name = file.Name;
            if (name.Length != 54 || name[17] != '-' ||
                !long.TryParse(name.AsSpan(5,12), NumberStyles.None, CultureInfo.InvariantCulture, out long minute) ||
                !Guid.TryParseExact(name.AsSpan(18,32), "N", out _) || file.LinkTarget != null ||
                file.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            if (list.Count >= 4096) throw new InvalidDataException();
            list.Add((minute, file));
        }
        return list.OrderByDescending(f => f.Minute).ThenByDescending(f => f.File.LastWriteTimeUtc);
    }

    private static void Validate(AppTrafficSecond row)
    {
        const long max = 1L << 37;
        if (row == null || row.Capture == Guid.Empty || row.At.Year is < 2000 or > 9900 ||
            row.At.UtcTicks % TimeSpan.TicksPerSecond != 0 || row.Quality != TrafficQuality.Measured ||
            row.Totals is not { Length: <= 256 } || row.Totals.Any(a => a == null || a.Route != 0 ||
                a.App is < 0 or > 4096 || a.TcpUp is < 0 or > max || a.TcpDown is < 0 or > max ||
                a.UdpUp is < 0 or > max || a.UdpDown is < 0 or > max) ||
            row.Totals.DistinctBy(a => a.App).Count() != row.Totals.Length ||
            !TrafficScopeRules.Valid(row)) throw new InvalidDataException();
    }

    public void Append(Guid session, AppTrafficSecond[] rows)
    {
        if (session == Guid.Empty || rows.Length is < 1 or > 10) throw new InvalidDataException();
        var now = _now();
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        bool scoped = rows.Any(row => row?.Parts != null || row?.Physical != null);
        for (int i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            Validate(row);
            if (row.Capture != rows[0].Capture || row.At != rows[0].At.AddSeconds(i) ||
                row.At < now.AddHours(-1) || row.At.AddSeconds(1) > now) throw new InvalidDataException();
            writer.Write((ushort)row.Totals.Length);
            foreach (var a in row.Totals)
            {
                writer.Write((ushort)a.App);
                writer.Write(a.TcpUp);
                writer.Write(a.TcpDown);
                writer.Write(a.UdpUp);
                writer.Write(a.UdpDown);
            }
            if (!scoped) continue;
            writer.Write((short)(row.Parts?.Length ?? -1));
            foreach (var part in row.Parts ?? [])
            {
                writer.Write((byte)part.Path.Scope);
                writer.Write((byte)part.Path.Interface);
                writer.Write(part.Path.Proxy);
                writer.Write((ushort)part.Bytes.App);
                writer.Write(part.Bytes.TcpUp);
                writer.Write(part.Bytes.TcpDown);
                writer.Write(part.Bytes.UdpUp);
                writer.Write(part.Bytes.UdpDown);
            }
            writer.Write((byte)(row.Physical?.Adapters ?? 0));
            if (row.Physical is { } p)
            {
                writer.Write(p.From.UtcTicks);
                writer.Write(p.Until.UtcTicks);
                writer.Write(p.Sent);
                writer.Write(p.Received);
            }
        }
        Commit(session, rows[0].Capture, rows[0].At, rows.Length, data.ToArray(), scoped ? ScopedVersion : Version);
    }

    public void Invalidate(Guid session, Guid capture, DateTimeOffset at)
    {
        if (session == Guid.Empty || capture == Guid.Empty) throw new InvalidDataException();
        lock (_gate)
        {
            try
            {
                Commit(session,capture,at,0,[]);
                _pendingInvalid.Remove(capture);
            }
            catch
            {
                if (_pendingInvalid.Count < 4096) _pendingInvalid[capture] = session;
                else _blocked = true;
                throw;
            }
        }
    }

    private void Commit(Guid session, Guid capture, DateTimeOffset at, int count, byte[] data, uint version = Version)
    {
        if (session == Guid.Empty || capture == Guid.Empty) throw new InvalidDataException();
        using var batch = new MemoryStream();
        using var writer = new BinaryWriter(batch);
        if (data.Length > (version == Version ? BatchBytes : ScopedBatchBytes)) throw new InvalidDataException();
        writer.Write(version);
        writer.Write(data.Length);
        writer.Write(session.ToByteArray());
        writer.Write(capture.ToByteArray());
        writer.Write(at.UtcTicks);
        writer.Write((byte)count);
        writer.Write(data);
        writer.Write(~data.Length);
        byte[] bytes = batch.ToArray();
        lock (_gate)
        {
            CheckFolder();
            _folder.Create();
            long minute = _now().UtcTicks / TimeSpan.TicksPerMinute;
            long remaining = Capacity - bytes.Length;
            foreach (var (stamp, file) in Files())
            {
                if (stamp < minute - 60 || file.Length > remaining)
                {
                    if (stamp >= minute - 60) _limited = true;
                    if (file.FullName == _current) _current = null;
                    file.Delete();
                }
                else remaining -= file.Length;
            }
            var create = _current == null || minute != _minute || _version != version || _length + bytes.Length > SegmentBytes;
            if (create)
            {
                _current = Path.Combine(_folder.FullName, FormattableString.Invariant($"ngp1-{minute:D12}-{Guid.NewGuid():N}.ngp"));
                _version = version;
                _minute = minute;
                _length = 0;
            }
            try
            {
                if (!create && File.GetAttributes(_current!).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
                using var file = new FileStream(_current!, create ? FileMode.CreateNew : FileMode.Open,
                    FileAccess.ReadWrite, FileShare.Read);
                if (file.Length != _length) throw new InvalidDataException();
                file.Position = _length;
                file.Write(bytes);
                file.Flush(true);
                file.Position = _length;
                var check = new byte[bytes.Length];
                file.ReadExactly(check);
                if (!check.AsSpan().SequenceEqual(bytes)) throw new IOException();
                _length = file.Length;
            }
            catch { _current = null; throw; }
        }
    }

    public TrafficSnapshot Read(Guid? session = null)
    {
        lock (_gate)
        {
            CheckFolder();
            if (!_folder.Exists) return new([],false,false,false);
            var now = _now();
            var cutoff = now.AddHours(-1);
            if (_blocked) return new([],true,true,true);
            var lost = _pendingInvalid.Where(x => session == null || x.Value == session)
                .Select(x => x.Key).ToHashSet();
            var rows = new List<AppTrafficSecond>();
            bool damaged = false, limited = _limited;
            int batches = 0;
            long remaining = Capacity;
            foreach (var (minute,file) in Files())
            {
                if (minute < cutoff.UtcTicks / TimeSpan.TicksPerMinute) continue;
                if (file.Length > remaining) { limited = true; break; }
                remaining -= file.Length;
                if (file.Length is <= 0 or > SegmentBytes) { damaged = true; continue; }
                using var input = file.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new BinaryReader(input);
                try
                {
                    while (input.Position < file.Length)
                    {
                        if (++batches > 8192 || rows.Count > 7200)
                            return new([], true, true, lost.Count != 0);
                        var version = reader.ReadUInt32();
                        if (version is not (Version or ScopedVersion)) throw new InvalidDataException();
                        int length = reader.ReadInt32();
                        if (length < 0 || length > (version == Version ? BatchBytes : ScopedBatchBytes))
                            throw new InvalidDataException();
                        var id = new Guid(reader.ReadBytes(16));
                        var capture = new Guid(reader.ReadBytes(16));
                        var at = new DateTimeOffset(reader.ReadInt64(),TimeSpan.Zero);
                        int count = reader.ReadByte();
                        var end = input.Position + length;
                        if (id == Guid.Empty || capture == Guid.Empty || count > 10 || end + 4 > file.Length)
                            throw new InvalidDataException();
                        var batch = new AppTrafficSecond[count];
                        for (int i = 0; i < count; i++)
                        {
                            int n = reader.ReadUInt16();
                            if (n > 256 || input.Position + n * 34 > end) throw new InvalidDataException();
                            var totals = new AppBytes[n];
                            for (int j = 0; j < n; j++)
                                totals[j] = new(reader.ReadUInt16(), 0, reader.ReadInt64(), reader.ReadInt64(),
                                    reader.ReadInt64(), reader.ReadInt64());
                            batch[i] = new(capture, at.AddSeconds(i), TrafficQuality.Measured, totals);
                            if (version == ScopedVersion)
                            {
                                int size = reader.ReadInt16();
                                if (size is < -1 or > TrafficScopeRules.MaxParts || input.Position + size * 37 > end)
                                    throw new InvalidDataException();
                                var parts = size < 0 ? null : new TrafficPart[size];
                                for (int j = 0; j < size; j++)
                                {
                                    var scope = (TrafficScope)reader.ReadByte();
                                    var medium = (TrafficInterface)reader.ReadByte();
                                    byte proxy = reader.ReadByte();
                                    if (proxy > 1) throw new InvalidDataException();
                                    parts![j] = new(new(scope, medium, proxy == 1),
                                        new(reader.ReadUInt16(),0,reader.ReadInt64(),reader.ReadInt64(),
                                            reader.ReadInt64(),reader.ReadInt64()));
                                }
                                int adapters = reader.ReadByte();
                                PhysicalTraffic? physical = adapters == 0 ? null :
                                    new(new(reader.ReadInt64(),TimeSpan.Zero), new(reader.ReadInt64(),TimeSpan.Zero),
                                        reader.ReadInt64(),reader.ReadInt64(),adapters);
                                batch[i] = batch[i] with { Parts = parts, Physical = physical };
                            }
                            Validate(batch[i]);
                        }
                        if (input.Position != end || reader.ReadInt32() != ~length) throw new InvalidDataException();
                        if (session != null && id != session) continue;
                        if (count == 0) lost.Add(capture);
                        foreach (var row in batch)
                            if (row.At >= cutoff && row.At.AddSeconds(1) <= now) rows.Add(row);
                    }
                }
                catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or ArgumentException)
                { damaged = true; }
            }

            var unique = rows.Where(row => !lost.Contains(row.Capture)).GroupBy(r => r.At)
                .Where(g => { if (g.Count() == 1) return true; damaged = true; return false; })
                .Select(g => g.First()).OrderBy(r => r.At).ToArray();
            return new(unique,damaged,limited,lost.Count != 0);
        }
    }
}
