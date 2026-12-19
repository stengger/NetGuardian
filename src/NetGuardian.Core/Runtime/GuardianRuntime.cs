using System.Text.Json;

namespace NetGuardian.Core.Runtime;

public static class GuardianPaths
{
    public static string MachineDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NetGuardian");
    public static string MachineSettingsPath => Path.Combine(MachineDirectory, "settings.json");
    public static string UserDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NetGuardian");
    public static string DefaultDirectory => File.Exists(MachineSettingsPath) ? MachineDirectory : UserDirectory;

    public static string GetDirectoryForSettingsPath(string settingsPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(settingsPath);
        return Path.GetDirectoryName(Path.GetFullPath(settingsPath))
            ?? throw new ArgumentException("配置路径必须包含有效目录。", nameof(settingsPath));
    }
}

/// <summary>文件句柄跨会话独占，进程退出后由操作系统释放，不依赖线程亲和性。</summary>
public sealed class MonitoringLease : IDisposable
{
    private readonly FileStream _handle;
    private MonitoringLease(FileStream handle) => _handle = handle;

    public static MonitoringLease? TryAcquire(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            return new MonitoringLease(new FileStream(Path.Combine(directory, "monitor.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public void Dispose() => _handle.Dispose();
}

public sealed record GuardianStatus(int ProcessId, DateTimeOffset ProcessStartedAt, DateTimeOffset HeartbeatAt, string State,
    bool IsChecking, NetGuardian.Core.Models.ConnectivityReport? Report = null, int FailureStreak = 0, DateTimeOffset? NextCheckAt = null,
    int ControlProtocolVersion = 0);

public static class GuardianStatusStore
{
    private const int WriteAttempts = 3;
    private static readonly TimeSpan WriteRetryDelay = TimeSpan.FromMilliseconds(50);

    public static void Write(string directory, GuardianStatus status)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "guardian-status.json");
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(status));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>
    /// 心跳写入偶发失败时短暂重试；仍失败则返回原因，由调用方记录后在下一轮继续。
    /// Windows 替换正被界面读取的文件会被拒绝，与读取端的共享模式无关，只能靠重试和下一轮补写。
    /// </summary>
    public static bool TryWrite(string directory, GuardianStatus status, out string? error)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Write(directory, status);
                error = null;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= WriteAttempts)
                {
                    error = ex.Message;
                    return false;
                }
                Thread.Sleep(WriteRetryDelay);
            }
        }
    }

    public static GuardianStatus? Read(string directory)
    {
        try { return JsonSerializer.Deserialize<GuardianStatus>(File.ReadAllText(Path.Combine(directory, "guardian-status.json"))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }
}

public static class MonitoringShutdown
{
    public static async Task<bool> StopAndWaitAsync(
        Action stop,
        Func<bool> isChecking,
        TimeSpan timeout,
        TimeSpan? pollInterval = null)
    {
        ArgumentNullException.ThrowIfNull(stop);
        ArgumentNullException.ThrowIfNull(isChecking);
        if (timeout < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));

        var interval = pollInterval ?? TimeSpan.FromMilliseconds(100);
        if (interval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(pollInterval));

        stop();
        if (!isChecking()) return true;
        if (timeout == TimeSpan.Zero) return false;

        using var deadline = new CancellationTokenSource(timeout);
        try
        {
            while (isChecking())
            {
                await Task.Delay(interval, deadline.Token).ConfigureAwait(false);
            }
            return true;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            return !isChecking();
        }
    }
}
