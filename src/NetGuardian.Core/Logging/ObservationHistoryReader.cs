using System.Text;
using System.Text.Json;
using NetGuardian.Core.Models;

namespace NetGuardian.Core.Logging;

/// <summary>增量读取各目录的月日志。仅消费完整行，按事件标识去重，旧日志原地只读。</summary>
public sealed class ObservationHistoryReader(IEnumerable<string> directories)
{
    private readonly string[] _directories = directories.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    private readonly Dictionary<string, Cursor> _files = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<NetworkObservation> _observations = [];
    public IReadOnlyList<string> Errors { get; private set; } = [];

    public IReadOnlyList<NetworkObservation> Read()
    {
        lock (_files) return ReadCore();
    }

    private IReadOnlyList<NetworkObservation> ReadCore()
    {
        var changed = false;
        var errors = new List<string>();
        foreach (var directory in _directories)
        {
            try
            {
                var paths = Directory.GetFiles(directory, "events-??????.jsonl");
                foreach (var path in paths)
                {
                    if (!_files.TryGetValue(path, out var cursor)) _files[path] = cursor = new();
                    try { changed |= cursor.Read(path); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { errors.Add($"{path}：{ex.Message}"); }
                    if (cursor.InvalidLines > 0) errors.Add($"{Path.GetFileName(path)} 有 {cursor.InvalidLines} 条记录格式异常");
                }
                foreach (var removed in _files.Keys.Where(p => string.Equals(Path.GetDirectoryName(p), directory,
                    StringComparison.OrdinalIgnoreCase)).Except(paths, StringComparer.OrdinalIgnoreCase).ToArray()) changed |= _files.Remove(removed);
            }
            catch (DirectoryNotFoundException)
            {
                foreach (var removed in _files.Keys.Where(p => string.Equals(Path.GetDirectoryName(p), directory, StringComparison.OrdinalIgnoreCase)).ToArray())
                    changed |= _files.Remove(removed);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { errors.Add($"{directory}：{ex.Message}"); }
        }
        Errors = errors;
        if (changed) _observations = _files.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .SelectMany(kv => kv.Value.Observations).GroupBy(o => o.Id, StringComparer.Ordinal)
            .SelectMany(g => g.Distinct().Count() == 1 ? g.Take(1)
                : g.Distinct().Select(o => o with { State = ObservationState.Unknown })).Distinct().OrderBy(o => o.At).ToArray();
        return _observations;
    }

    private sealed class Cursor
    {
        private long _offset;
        private byte[] _prefix = [];
        private DateTime _lastWrite;
        private long _lineNumber;
        public int InvalidLines { get; private set; }
        public List<NetworkObservation> Observations { get; } = [];

        public bool Read(string path)
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = file.Length;
            var write = File.GetLastWriteTimeUtc(path);
            var prefix = new byte[(int)Math.Min(length, 256)];
            file.ReadExactly(prefix);
            var reset = length < _offset || (length == _offset && write != _lastWrite)
                || _prefix.Length > prefix.Length || !prefix.AsSpan(0, Math.Min(prefix.Length, _prefix.Length)).SequenceEqual(_prefix);
            _prefix = prefix;
            if (reset) { _offset = _lineNumber = InvalidLines = 0; Observations.Clear(); }
            _lastWrite = write;
            if (length == _offset) return reset;
            var startCount = Observations.Count;
            file.Position = _offset;
            using var line = new MemoryStream();
            var buffer = new byte[16384];
            var oversized = false;
            while (file.Position < length)
            {
                var blockStart = file.Position;
                var read = file.Read(buffer, 0, (int)Math.Min(buffer.Length, length - file.Position));
                if (read == 0) break;
                var start = 0;
                while (start < read)
                {
                    var end = Array.IndexOf(buffer, (byte)'\n', start, read - start);
                    var count = (end < 0 ? read : end) - start;
                    if (line.Length + count > 1024 * 1024) oversized = true;
                    if (!oversized) line.Write(buffer, start, count);
                    if (end < 0) break;
                    _lineNumber++;
                    if (oversized) InvalidLines++;
                    else Parse(path, Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length).Trim('\uFEFF', '\r'));
                    _offset = blockStart + end + 1;
                    line.SetLength(0);
                    oversized = false;
                    start = end + 1;
                }
            }
            return reset || Observations.Count != startCount;
        }

        private void Parse(string path, string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            try
            {
                var r = JsonSerializer.Deserialize<JournalRecord>(line);
                if (r?.Timestamp is null || r.Timestamp == default) return;
                if (r.Schema == 2 && r.Type == "observation" && r.Observation is { } observation
                    && !string.IsNullOrWhiteSpace(observation.Id) && !string.IsNullOrWhiteSpace(observation.Session)
                    && observation.At == r.Timestamp && Enum.IsDefined(observation.State) && observation.MaxSilenceSeconds > 0)
                    Observations.Add(observation);
            }
            catch (JsonException) { InvalidLines++; }
        }
    }

}
