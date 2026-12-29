using System.Text.Json;
using System.Text.Json.Serialization;

namespace NetGuardian.Core.PeerDiagnostics;

// 导出和线上摘要只允许固定字段，不接收名称、地址、进程参数等自由文本。
public enum ExitKind { Unknown, Ethernet, Wireless, Tunnel, Other }
public enum AppState { Unknown, Responsive, Hung, Exited, AbnormalExit }
public enum Marker { Stutter, SessionLost, Hang, Crash, Rolling, AiStutter, Automatic, PeerStutter }
public sealed record Reading(DateTimeOffset At, ExitKind Exit = ExitKind.Unknown, int Route = 0,
    int? Gateway = null, int? PublicA = null, int? PublicB = null, int? Signal = null,
    long? Down = null, long? Up = null, int? Cpu = null, int? Delay = null, AppState App = AppState.Unknown)
{
    internal bool Valid => At != default && Enum.IsDefined(Exit) && Enum.IsDefined(App) && Route >= 0 &&
        Gateway is null or >= -1 and <= 60000 && PublicA is null or >= -1 and <= 60000 &&
        PublicB is null or >= -1 and <= 60000 && Signal is null or >= 0 and <= 100 &&
        Cpu is null or >= 0 and <= 100 && Down is null or >= 0 && Up is null or >= 0 && Delay is null or >= 0;
}

public sealed record Delivery(long Missing, long Sent)
{
    internal bool Valid => Sent > 0 && Missing >= 0 && Missing <= Sent;
}

public enum LinkMode { Unknown, SummaryOnly, Direct }
public sealed record Link(Reading? Peer, int? Rtt, Delivery? Outgoing, Delivery? Incoming, bool ClockReliable, LinkMode? Mode = null)
{
    public LinkMode EffectiveMode => Mode ?? (Rtt != null || Outgoing != null || Incoming != null ? LinkMode.Direct : LinkMode.Unknown);
}
public sealed record Frame(Reading Local, Link? Direct = null);
public sealed record Clip(DateTimeOffset At, Marker Kind, Frame[] Frames, bool Interrupted = false, int Schema = 1)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CaptureTrigger? Trigger { get; init; }

    // 窗口严格截取 [-20, 10] 秒。边沿允许一个采样周期及 250 ms 调度偏差，不补造样本。
    private const double EdgeAllowanceSeconds = 1.25;
    public bool Complete => !Interrupted && Frames.Length > 0 && Frames[0].Local.At <= At.AddSeconds(-20 + EdgeAllowanceSeconds)
        && Frames[^1].Local.At >= At.AddSeconds(10 - EdgeAllowanceSeconds)
        && !Frames.Zip(Frames.Skip(1)).Any(p => (p.Second.Local.At - p.First.Local.At).TotalSeconds > 2.5);

    // 离线文件不具备同步时钟证据，只按双方手动标记的相对时间对照。
    public Clip Compare(Clip other)
    {
        if (Kind == Marker.Rolling || other.Kind == Marker.Rolling) throw new InvalidDataException();
        return this with { Frames = Frames.Select(f =>
        {
            var offset = f.Local.At - At;
            var nearest = other.Frames.MinBy(g => (g.Local.At - other.At - offset).Duration());
            var peer = nearest != null && (nearest.Local.At - other.At - offset).Duration().TotalSeconds <= 0.75
                ? nearest.Local : null;
            return f with { Direct = new(peer, null, null, null, false) };
        }).ToArray() };
    }
}

public sealed class Recorder
{
    private readonly Queue<Frame> _rolling = new();
    private readonly HashSet<DateTimeOffset> _speedSamples = new();

    // 只供本机统计使用，快照离开 UI 线程后独立读取，不修改旧片段和跨端消息。
    public IReadOnlySet<DateTimeOffset> SpeedSamples() => new HashSet<DateTimeOffset>(_speedSamples);
    private readonly List<(DateTimeOffset At, Marker Kind, CaptureTrigger? Trigger)> _pending = [];
    private AutoCapture? _auto;
    public int Pending => _pending.Count;
    public Frame? Latest { get; private set; }

    public void Mark(DateTimeOffset at, Marker kind)
    {
        if (kind is Marker.Rolling or Marker.Automatic || _pending.Count >= 12) throw new InvalidOperationException();
        Enqueue(at, kind, null);
    }

    private void Enqueue(DateTimeOffset at, Marker kind, CaptureTrigger? trigger)
    {
        var index = _pending.FindIndex(p => p.At > at);
        _pending.Insert(index < 0 ? _pending.Count : index, (at, kind, trigger));
    }

    public Clip Snapshot() => new(Latest?.Local.At ?? default, Marker.Rolling, _rolling.ToArray());

    public Clip[] Add(Frame sample, bool autoCapture = false, bool speedTest = false, bool queuedWrites = false)
    {
        var now = sample.Local.At;
        var clips = new List<Clip>();
        if (Latest != null && now <= Latest.Local.At)
        {
            clips.AddRange(Finish());
            _rolling.Clear();
            _speedSamples.Clear();
        }
        Latest = sample;
        _rolling.Enqueue(sample);
        if (speedTest) _speedSamples.Add(now);
        while (_rolling.Count > 1801 || (now - _rolling.Peek().Local.At).TotalMinutes > 30)
            _speedSamples.Remove(_rolling.Dequeue().Local.At);
        while (Pending > 0 && now >= _pending[0].At.AddSeconds(10)) clips.Add(Take(false));
        if (!autoCapture || speedTest) _auto = null;
        // 异步写入在本次返回后仍占用队列，给手动标记预留一格。同步调用者立即取走完成的片段。
        else if (Pending + (queuedWrites ? clips.Count : 0) < 11 && (_auto ??= new()).Observe(sample) is { } trigger)
            Enqueue(now, Marker.Automatic, trigger);
        return clips.ToArray();
    }

    public IEnumerable<Clip> Finish()
    {
        _auto = null;
        while (Pending > 0) yield return Take(true);
    }

    private Clip Take(bool interrupted)
    {
        var (at, kind, trigger) = _pending[0];
        _pending.RemoveAt(0);
        return new(at, kind, _rolling.Where(f => (f.Local.At - at).TotalSeconds is >= -20 and <= 10).ToArray(), interrupted)
            { Trigger = trigger };
    }
}

public sealed class ClipStore(string directory)
{
    private const int MaxClip = 256 * 1024;
    private readonly object _writer = new();
    private volatile bool _cleanupPending;
    public bool CleanupPending => _cleanupPending;
    private static readonly JsonSerializerOptions Options = new()
    {
        MaxDepth = 8, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static Clip Read(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > MaxClip) throw new InvalidDataException();
        var data = new byte[(int)stream.Length];
        stream.ReadExactly(data);
        return Validate(JsonSerializer.Deserialize<Clip>(data, Options));
    }

    internal static Clip Validate(Clip? clip)
    {
        if (clip is not { Schema: 1, Frames.Length: > 0 and <= 64 } || !Enum.IsDefined(clip.Kind)
            || (clip.Kind == Marker.Automatic ? clip.Trigger is not { Valid: true } : clip.Trigger != null)
            || clip.Kind == Marker.Rolling || clip.At.Year is < 2000 or > 9900) throw new InvalidDataException();
        DateTimeOffset previous = default;
        foreach (var frame in clip.Frames)
        {
            if (frame?.Local is not { Valid: true } || frame.Local.At <= previous ||
                (frame.Local.At - clip.At).TotalSeconds is < -20 or > 10 ||
                frame.Direct is { Peer.Valid: false } or { Outgoing.Valid: false } or { Incoming.Valid: false }
                    or { Rtt: < 0 or > 60000 } ||
                (frame.Direct?.Mode is { } mode && (!Enum.IsDefined(mode) ||
                    (mode == LinkMode.SummaryOnly && (frame.Direct.Rtt != null || frame.Direct.Outgoing != null || frame.Direct.Incoming != null))))) throw new InvalidDataException();
            previous = frame.Local.At;
        }
        return clip;
    }

    public static void Export(string path, Clip clip)
    {
        if (clip.Kind == Marker.Rolling || clip.Frames.Length == 0) throw new InvalidDataException();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(clip, Options);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    public void Save(Clip clip) => SaveFile(clip);

    public string SaveFile(Clip clip)
    {
        lock (_writer)
        {
            Directory.CreateDirectory(directory);
            // 清理一直失败时限制增长。不能把原子替换后的维护错误当成写入失败而重复创建片段。
            if (_cleanupPending) History();
            var suffix = clip.Kind == Marker.Automatic ? "-auto" : "";
            var path = Path.Combine(directory, $"mark-{clip.At.UtcTicks}-{Guid.NewGuid():N}{suffix}.ngclip");
            Export(path, clip);
            try { History(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                _cleanupPending = true;
            }
            return path;
        }
    }

    public FileInfo[] History()
    {
        lock (_writer)
        {
            var files = EnumerateHistory(prune: true);
            _cleanupPending = false;
            return files;
        }
    }

    public FileInfo[] ReadOnlyHistory() => EnumerateHistory(prune: false);

    public static bool IsAutomatic(FileInfo file) => file.Name.EndsWith("-auto.ngclip", StringComparison.OrdinalIgnoreCase);

    private FileInfo[] EnumerateHistory(bool prune)
    {
        if (!Directory.Exists(directory)) return [];
        long total = 0;
        int automatic = 0;
        var kept = new List<FileInfo>();
        var cutoff = DateTime.UtcNow.AddDays(-7);
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles("mark-*.ngclip")
                     .OrderBy(IsAutomatic).ThenByDescending(f => f.LastWriteTimeUtc))
        {
            if (file.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            // 优先保留用户和 AI 标记，限制自动片段数量，避免持续波动拖慢历史查询。
            if (file.LastWriteTimeUtc < cutoff || (IsAutomatic(file) && ++automatic > 240) ||
                (total += file.Length) > 100L * 1024 * 1024)
            {
                if (prune) file.Delete();
            }
            else kept.Add(file);
        }
        return kept.OrderByDescending(f => f.LastWriteTimeUtc).ToArray();
    }
}
