using System.Text.Json;
using System.Text.Json.Serialization;

namespace NetGuardian.Core.PeerDiagnostics;

public sealed record TrafficHistory(TrafficMinute[] Minutes, bool Limited);

// 每次限定采集结束后由唯一写入方在后台提交一次。只接收已结束的匿名聚合，不保存进程号和原始事件。
public sealed class TrafficMinuteStore
{
    private const int Maximum = 16 * 1024 * 1024;
    private readonly int _capacity;
    private readonly DirectoryInfo _root;
    private readonly Func<DateTimeOffset> _now;
    private readonly object _gate = new();
    private static readonly JsonSerializerOptions Options = new()
    {
        MaxDepth = 8, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public TrafficMinuteStore(string directory) : this(directory, () => DateTimeOffset.UtcNow) { }
    internal TrafficMinuteStore(string directory, Func<DateTimeOffset> clock, int capacity = Maximum)
    {
        _root = new(Path.GetFullPath(directory));
        _now = clock;
        _capacity = capacity is >= 1024 and <= Maximum ? capacity : throw new ArgumentOutOfRangeException(nameof(capacity));
    }

    private FileInfo CheckedFile()
    {
        for (var dir = _root; dir != null; dir = dir.Parent)
        {
            dir.Refresh();
            if (dir.LinkTarget != null || dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException();
        }
        var file = new FileInfo(Path.Combine(_root.FullName, "minutes-v1.json"));
        if (file.LinkTarget != null || file.Exists && (file.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
            file.Length <= 0 || file.Length > _capacity)) throw new InvalidDataException();
        return file;
    }

    private static void Check(TrafficMinute? row, DateTimeOffset now)
    {
        if (row == null || row.Capture == Guid.Empty || row.First.Year is < 2000 or > 9900 ||
            row.First.UtcTicks % TimeSpan.TicksPerSecond != 0 || row.Through.UtcTicks % TimeSpan.TicksPerSecond != 0 ||
            row.First >= row.Through || row.Through > now || row.Seconds is < 1 or > 60 ||
            row.Seconds > (row.Through - row.First).TotalSeconds ||
            row.First.UtcTicks / TimeSpan.TicksPerMinute != (row.Through.UtcTicks-1) / TimeSpan.TicksPerMinute ||
            row.Apps is not { Length: <= 4097 } || row.Apps.Any(a => a == null || a.Capture != row.Capture ||
                a.App is < 0 or > 4096 || a.Sent is < 0 or > (1L << 43) || a.Received is < 0 or > (1L << 43)) ||
            row.Apps.DistinctBy(a => a.App).Count() != row.Apps.Length) throw new InvalidDataException();
    }

    public TrafficHistory Read()
    {
        lock (_gate)
        {
            var now = _now();
            var all = Load(CheckedFile(), now);
            var visible = all.Minutes.TakeWhile(row => row.Through <= now).ToArray();
            return new(visible, all.Limited || visible.Length != all.Minutes.Length);
        }
    }

    private TrafficHistory Load(FileInfo file, DateTimeOffset now)
    {
        if (!file.Exists) return new([], false);
        using var input = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length > _capacity) throw new InvalidDataException();
        TrafficHistory? history;
        try { history = JsonSerializer.Deserialize<TrafficHistory>(input, Options); }
        catch (JsonException ex) { throw new InvalidDataException("分钟记录损坏。", ex); }
        if (history?.Minutes == null) throw new InvalidDataException();
        DateTimeOffset? end = null;
        foreach (var row in history.Minutes)
        {
            // 回拨只影响可见性。保留原有分钟，时间追上后可再次核对，不接受新写入的未来记录。
            Check(row, DateTimeOffset.MaxValue);
            if (row.First < end) throw new InvalidDataException();
            end = row.Through;
        }
        var keep = history.Minutes.Where(row => row.First >= now.AddDays(-7)).ToArray();
        return new(keep, history.Limited && keep.Length > 0);
    }

    public void Save(IReadOnlyList<TrafficMinute> completed)
    {
        if (completed.Count > 61) throw new InvalidDataException();
        lock (_gate)
        {
            var now = _now();
            var file = CheckedFile();
            var old = Load(file, now);
            foreach (var row in completed)
            {
                Check(row, now);
                if (row.First < now.AddDays(-7)) throw new InvalidDataException();
            }
            var ordered = old.Minutes.Concat(completed).OrderByDescending(m => m.First);
            var kept = new List<byte[]>();
            int length = 32;
            bool limited = old.Limited;
            TrafficMinute? newer = null;
            foreach (var row in ordered)
            {
                if (newer != null && row.Through > newer.First)
                {
                    if (row with { Apps = newer.Apps } == newer && row.Apps.SequenceEqual(newer.Apps)) continue;
                    throw new InvalidDataException();
                }
                newer = row;
                var data = JsonSerializer.SerializeToUtf8Bytes(row, Options);
                if (length + data.Length + 1 > _capacity)
                {
                    if (kept.Count == 0) throw new InvalidDataException();
                    limited = true;
                    break;
                }
                kept.Add(data);
                length += data.Length + 1;
            }
            using var buffer = new MemoryStream(length);
            using (var json = new Utf8JsonWriter(buffer))
            {
                json.WriteStartObject();
                json.WriteBoolean("Limited", limited);
                json.WriteStartArray("Minutes");
                for (var i = kept.Count - 1; i >= 0; i--) json.WriteRawValue(kept[i]);
                json.WriteEndArray();
                json.WriteEndObject();
            }
            if (buffer.Length > _capacity) throw new InvalidDataException();
            _root.Create();
            var temp = Path.Combine(_root.FullName, $"{Guid.NewGuid():N}.tmp");
            bool created = false;
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    buffer.WriteTo(stream);
                    stream.Flush(true);
                }
                File.Move(temp, file.FullName, true);
                var saved = Load(CheckedFile(), now);
                if (saved.Limited != limited || saved.Minutes.Length != kept.Count ||
                    saved.Minutes.Where((r,i) => !JsonSerializer.SerializeToUtf8Bytes(r, Options).AsSpan()
                        .SequenceEqual(kept[kept.Count-1-i])).Any()) throw new IOException();
            }
            finally { if (created && File.Exists(temp)) File.Delete(temp); }
        }
    }
}
