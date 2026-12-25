using System.Text;

namespace NetGuardian.Core.Logging;

/// <summary>
/// 增量读取单个日志文件的完整 UTF-8 行。
/// 统一处理只读共享打开、截断/创建时间/修改时间/前 256 字节指纹变化检测、超长行限制以及跨写入的未完成行保护。
/// </summary>
public sealed class IncrementalLineFileCursor(int maxLineBytes = 1024 * 1024, bool throwOnOversizedLine = false)
{
    public const int DefaultMaxLineBytes = 1024 * 1024;
    private const int PrefixFingerprintLength = 256;

    private long _offset;
    private byte[] _prefix = [];
    private DateTime _createdUtc;
    private DateTime _lastWriteUtc;
    private long _lineNumber;

    public int Generation { get; private set; }
    public int InvalidLines { get; private set; }

    public void IncrementInvalidLines() => InvalidLines++;

    public bool Read(string path, Action onReset, Action<long, long, string> onLine)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var length = file.Length;
        var info = new FileInfo(path);
        var createdUtc = info.CreationTimeUtc;
        var lastWriteUtc = info.LastWriteTimeUtc;

        var prefix = new byte[(int)Math.Min(length, PrefixFingerprintLength)];
        if (prefix.Length > 0) file.ReadExactly(prefix);

        var reset = length < _offset
            || (_offset > 0 && _createdUtc != createdUtc)
            || (length == _offset && lastWriteUtc != _lastWriteUtc)
            || _prefix.Length > prefix.Length
            || !prefix.AsSpan(0, Math.Min(prefix.Length, _prefix.Length)).SequenceEqual(_prefix);

        _prefix = prefix;
        _createdUtc = createdUtc;
        _lastWriteUtc = lastWriteUtc;

        if (reset)
        {
            _offset = 0;
            _lineNumber = 0;
            InvalidLines = 0;
            Generation++;
            onReset();
        }

        if (length == _offset) return reset;

        var consumedAnyLine = false;
        file.Position = _offset;
        using var line = new MemoryStream();
        var buffer = new byte[16384];
        var oversized = false;
        var lineStartOffset = _offset;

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

                if (line.Length + count > maxLineBytes)
                {
                    if (throwOnOversizedLine)
                        throw new IOException("日志行过长，未继续加载；完整内容可导出查看。");
                    oversized = true;
                }

                if (!oversized && count > 0) line.Write(buffer, start, count);
                if (end < 0) break;

                _lineNumber++;
                var nextOffset = blockStart + end + 1;
                _offset = nextOffset;
                consumedAnyLine = true;

                if (oversized)
                {
                    InvalidLines++;
                }
                else
                {
                    var text = Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length).TrimEnd('\r').TrimStart('\uFEFF');
                    onLine(_lineNumber, lineStartOffset, text);
                }

                line.SetLength(0);
                oversized = false;
                lineStartOffset = nextOffset;
                start = end + 1;
            }
        }

        return reset || consumedAnyLine;
    }
}

/// <summary>
/// 统一扫描多个日志目录中的月日志文件（events-??????.jsonl），为每个文件维护增量游标与目录消失清理。
/// </summary>
internal sealed class MonthlyJournalDirectoryReader<TItem>(
    IEnumerable<string> directories,
    Func<string, long, string, TItem?> parseLine,
    Action<string>? onParseFormatError = null)
{
    private readonly string[] _directories = directories.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    private readonly Dictionary<string, Entry> _files = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<string> Errors { get; private set; } = [];

    public bool TryReadUpdated(out IEnumerable<TItem> allItems)
    {
        lock (_files)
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
                        if (!_files.TryGetValue(path, out var entry)) _files[path] = entry = new Entry();
                        try
                        {
                            var startCount = entry.Items.Count;
                            var wasReset = false;
                            entry.Cursor.Read(
                                path,
                                onReset: () => { wasReset = true; entry.Items.Clear(); },
                                onLine: (lineNumber, _, line) =>
                                {
                                    if (string.IsNullOrWhiteSpace(line)) return;
                                    try
                                    {
                                        var parsed = parseLine(path, lineNumber, line);
                                        if (parsed is not null) entry.Items.Add(parsed);
                                    }
                                    catch (System.Text.Json.JsonException)
                                    {
                                        entry.Cursor.IncrementInvalidLines();
                                        onParseFormatError?.Invoke(path);
                                    }
                                });
                            changed |= wasReset || entry.Items.Count != startCount;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            errors.Add($"{path}：{ex.Message}");
                        }
                        if (entry.Cursor.InvalidLines > 0)
                            errors.Add($"{Path.GetFileName(path)} 有 {entry.Cursor.InvalidLines} 条记录格式异常");
                    }

                    foreach (var removed in _files.Keys
                        .Where(p => string.Equals(Path.GetDirectoryName(p), directory, StringComparison.OrdinalIgnoreCase))
                        .Except(paths, StringComparer.OrdinalIgnoreCase)
                        .ToArray())
                    {
                        changed |= _files.Remove(removed);
                    }
                }
                catch (DirectoryNotFoundException)
                {
                    foreach (var removed in _files.Keys
                        .Where(p => string.Equals(Path.GetDirectoryName(p), directory, StringComparison.OrdinalIgnoreCase))
                        .ToArray())
                    {
                        changed |= _files.Remove(removed);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    errors.Add($"{directory}：{ex.Message}");
                }
            }

            Errors = errors;
            allItems = changed
                ? _files.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).SelectMany(kv => kv.Value.Items).ToArray()
                : [];
            return changed;
        }
    }

    private sealed class Entry
    {
        public IncrementalLineFileCursor Cursor { get; } = new();
        public List<TItem> Items { get; } = [];
    }
}
