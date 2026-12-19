using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace NetGuardian.App;

internal sealed class CrashLogWriter
{
    internal const int MaxBytes = 5 * 1024 * 1024;
    private const int Copies = 3;
    private readonly Dictionary<int, DateTimeOffset> _recent = new();

    internal void Write(string directory, Exception exception, DateTimeOffset now)
    {
        try
        {
            var message = exception.ToString();
            var key = HashCode.Combine(directory, message);
            lock (_recent)
            {
                if (_recent.TryGetValue(key, out var last) && now >= last && now - last < TimeSpan.FromMinutes(1)) return;
                // 限制单条异常，避免新日志本身成为不可回收的超大旧文件。
                if (message.Length > 65536) message = message[..65536] + "…";
                var text = $"{now:yyyy-MM-dd HH:mm:ss zzz}{Environment.NewLine}{message}{Environment.NewLine}{Environment.NewLine}";
                Directory.CreateDirectory(directory);
                var file = new FileInfo(Path.Combine(directory, "crash.log"));
                if (file.Exists && file.Length + Encoding.UTF8.GetByteCount(text) > MaxBytes)
                    Rotate(directory, file, now);
                AppendShared(file.FullName, text);
                if (_recent.Count >= 64) _recent.Remove(_recent.MinBy(pair => pair.Value).Key);
                _recent[key] = now;
            }
        }
        catch
        {
            // 全局异常处理器不能因为日志写入失败再触发异常。
        }
    }

    private static void Rotate(string directory, FileInfo current, DateTimeOffset now)
    {
        string Backup(int index) => Path.Combine(directory, $"crash.{index}.log");
        void Preserve(FileInfo file) => File.Move(file.FullName,
            Path.Combine(directory, $"crash-legacy-{now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.log"));

        if (current.Length > MaxBytes)
        {
            Preserve(current);
            return;
        }

        for (var i = Copies; i >= 1; i--)
        {
            var previous = new FileInfo(Backup(i));
            if (!previous.Exists) continue;
            if (previous.Length > MaxBytes) Preserve(previous);
            else if (i == Copies) previous.Delete();
            else File.Move(previous.FullName, Backup(i + 1));
        }
        File.Move(current.FullName, Backup(1));
    }

    private static void AppendShared(string path, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var appendLock = File.Open(path + ".write.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 4096);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush();
                return;
            }
            catch (IOException) when (attempt < 2)
            {
                Thread.Sleep(25 * (attempt + 1));
            }
        }
    }
}
