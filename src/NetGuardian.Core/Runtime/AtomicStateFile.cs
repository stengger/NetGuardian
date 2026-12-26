using System.Text;

namespace NetGuardian.Core.Runtime;

internal static class AtomicStateFile
{
    // 锁文件名固定，所有权只由打开的句柄决定。删除锁文件会让后来的写入者锁住不同文件。
    public static FileStream Acquire(string path) => Retry(() =>
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        return File.Open(path + ".write.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    });

    public static string Read(string path) => Retry(() =>
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    });

    public static void Write(string path, string text, string? backup = null, bool createOnly = false)
    {
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        var owned = false;
        try
        {
            using (var stream = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                owned = true;
                stream.Write(Encoding.UTF8.GetBytes(text));
                stream.Flush(flushToDisk: true);
            }
            Retry(() =>
            {
                if (backup is null)
                {
                    if (!createOnly && File.Exists(path)) File.Replace(temporary, path, null);
                    else File.Move(temporary, path);
                }
                else File.Replace(temporary, path, backup);
                return true;
            }, replacing: true);
            owned = false;
        }
        finally
        {
            if (owned)
            {
                try { File.Delete(temporary); }
                catch (Exception ex) when (IsStorageError(ex)) { /* 保留原始写入异常。 */ }
            }
        }
    }

    public static void Delete(string path) => Retry(() => { File.Delete(path); return true; }, replacing: true);

    public static bool IsStorageError(Exception ex) => ex is IOException or UnauthorizedAccessException;

    public static bool IsBusy(IOException ex) => (ex.HResult & 0xffff) is 32 or 33
        || (!OperatingSystem.IsWindows() && ex.HResult == 11);

    // Windows 上有读句柄未共享删除权时，替换也可能返回拒绝访问。只对替换和删除短暂重试该错误。
    private static T Retry<T>(Func<T> action, bool replacing = false)
    {
        for (var retry = 0; ; retry++)
        {
            try { return action(); }
            catch (Exception ex) when (retry < 10 && (ex is IOException io && IsBusy(io)
                || replacing && retry < 4 && ex is UnauthorizedAccessException))
            {
                Thread.Sleep(Random.Shared.Next(5, 15) + retry * 3);
            }
        }
    }

    public static string Describe(string path, Exception ex) =>
        $"{Path.GetFileName(path)} ({ex.GetType().Name}, 0x{ex.HResult:X8})";

    public static Exception WriteError(string path, Exception ex)
    {
        var message = $"写入失败 {Describe(path, ex)}";
        return ex is UnauthorizedAccessException ? new UnauthorizedAccessException(message) : new IOException(message, ex.HResult);
    }
}
