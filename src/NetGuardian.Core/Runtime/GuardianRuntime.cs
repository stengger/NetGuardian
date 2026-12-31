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

// 缺少整项表示本轮没有来自主配置的读取凭据。UntilUtc 为 null 则表示明确读到未设置暂停。
public sealed record GuardianPauseRead(DateTimeOffset ReadStartedAt,
    [property: System.Text.Json.Serialization.JsonRequired] DateTimeOffset? UntilUtc);

public sealed record GuardianStatus(int ProcessId, DateTimeOffset ProcessStartedAt, DateTimeOffset HeartbeatAt, string State,
    bool IsChecking, NetGuardian.Core.Models.ConnectivityReport? Report = null, int FailureStreak = 0, DateTimeOffset? NextCheckAt = null,
    int ControlProtocolVersion = 0, string? RunAccountKind = null, int FailedRecoveryRounds = 0,
    DateTimeOffset? DeviceFaultSinceUtc = null, DateTimeOffset? RecoveryCooldownUntilUtc = null,
    DateTimeOffset? HighRiskCooldownUntilUtc = null, GuardianWifiInventory? WifiInventory = null,
    NetGuardian.Core.Recovery.ComputerRestartResult? ComputerRestart = null, GuardianPauseRead? PauseRead = null);

public static class GuardianStatusStore
{
    public static void Write(string directory, GuardianStatus status)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "guardian-status.json");
        AtomicStateFile.Write(path, JsonSerializer.Serialize(status));
    }

    /// <summary>
    /// 心跳写入偶发失败时短暂重试；仍失败则返回原因，由调用方记录后在下一轮继续。
    /// Windows 替换正被界面读取的文件会被拒绝，与读取端的共享模式无关，只能靠重试和下一轮补写。
    /// </summary>
    public static bool TryWrite(string directory, GuardianStatus status, out string? error)
    {
        try
        {
            Write(directory, status);
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }

    public static GuardianStatus? Read(string directory)
    {
        try { return StateJson.DeserializeObject<GuardianStatus>(AtomicStateFile.Read(Path.Combine(directory, "guardian-status.json"))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }
}

// 主循环和最终收尾由同一实例处理，普通取消不消费未观察到的停止请求。
public sealed class GuardianShutdown(string directory, Action<string> log)
{
    private readonly FileInfo _request = new(Path.Combine(directory, "stop.request"));
    private DateTime? _acceptedWriteUtc;

    public bool TryAcceptRequest()
    {
        _request.Refresh();
        if (!_request.Exists) return false;
        // 定时检测不使用主循环的取消令牌，停止引擎前必须保留磁盘上的禁止标记。
        _acceptedWriteUtc = _request.LastWriteTimeUtc;
        return true;
    }

    public async Task<bool> StopAndWaitAsync(Action stop, Func<bool> isChecking, TimeSpan timeout)
    {
        var completed = await MonitoringShutdown.StopAndWaitAsync(stop, isChecking, timeout).ConfigureAwait(false);
        if (_acceptedWriteUtc is not { } observed) return completed;
        _acceptedWriteUtc = null;
        try
        {
            // 收尾期间脚本重新写入的请求留给下一次启动。核对与删除期间不允许脚本写入。
            using var handle = File.OpenHandle(_request.FullName, FileMode.Open, FileAccess.Read, FileShare.Delete);
            if (File.GetLastWriteTimeUtc(handle) == observed) _request.Delete();
        }
        catch (FileNotFoundException) { }
        catch (Exception ex) when (AtomicStateFile.IsStorageError(ex))
        {
            log($"后台已停止，无法清理停止请求：{AtomicStateFile.Describe(_request.FullName, ex)}");
        }
        return completed;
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
