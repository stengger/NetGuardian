using System.Text.Json;

namespace NetGuardian.Core.Runtime;

public sealed record ManualControlRequest(Guid Id, DateTimeOffset ExpiresAt);

public static class ManualControlRequestStore
{
    public const int ProtocolVersion = 1;
    private static string PathFor(string directory) => Path.Combine(directory, "manual-control.json");

    public static ManualControlRequest? Read(string directory, DateTimeOffset now)
    {
        try
        {
            var request = StateJson.DeserializeObject<ManualControlRequest>(AtomicStateFile.Read(PathFor(directory)));
            return request is not null && request.Id != Guid.Empty && request.ExpiresAt > now
                && request.ExpiresAt <= now.AddMinutes(1) ? request : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    // 动作边界必须区分“没有接管请求”和“无法读取接管请求”。守护轮询仍按既有协议交接。
    public static bool BlocksRecovery(string directory, DateTimeOffset now)
    {
        try
        {
            try { _ = File.GetAttributes(Path.Combine(directory, "stop.request")); return true; }
            catch (FileNotFoundException) { }
            var request = StateJson.DeserializeObject<ManualControlRequest>(AtomicStateFile.Read(PathFor(directory)));
            // 缺失到期字段会被反序列化为默认时间，不能把不完整的请求当作已经过期。
            return request is null || request.Id == Guid.Empty || request.ExpiresAt == default || request.ExpiresAt > now;
        }
        catch (FileNotFoundException) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return true; }
    }

    public static void Write(string directory, ManualControlRequest request)
    {
        var path = PathFor(directory);
        try
        {
            using var lease = AtomicStateFile.Acquire(path);
            AtomicStateFile.Write(path, JsonSerializer.Serialize(request));
        }
        catch (Exception ex) when (AtomicStateFile.IsStorageError(ex))
        {
            throw AtomicStateFile.WriteError(path, ex);
        }
    }

    public static void Remove(string directory, Guid id)
    {
        try
        {
            var path = PathFor(directory);
            if (!File.Exists(path)) return;
            using var lease = AtomicStateFile.Acquire(path);
            var request = StateJson.DeserializeObject<ManualControlRequest>(AtomicStateFile.Read(path));
            if (request?.Id == id) AtomicStateFile.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
    }
}

public enum ManualControlFailure { Busy, UpgradeRequired, Unavailable, TimedOut }

public sealed class ManualControlException(ManualControlFailure reason, string? detail = null)
    : InvalidOperationException(detail is null ? reason.ToString() : $"{reason} {detail}")
{
    public ManualControlFailure Reason { get; } = reason;
}

/// <summary>手动操作先取得请求锁，再等待后台交出监控锁；整个操作期间保持独占。</summary>
public sealed class ManualNetworkAccess : IDisposable
{
    private readonly string _directory;
    private readonly FileStream _requestLease;
    private readonly Guid _id = Guid.NewGuid();
    private readonly object _sync = new();
    private MonitoringLease? _networkLease;
    private Timer? _renewal;
    private bool _disposed;
    private bool _requested;

    private ManualNetworkAccess(string directory, FileStream requestLease)
        => (_directory, _requestLease) = (directory, requestLease);

    public static async Task<ManualNetworkAccess> AcquireAsync(string directory, CancellationToken cancellationToken = default,
        TimeSpan? timeout = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        FileStream requestLease;
        try
        {
            Directory.CreateDirectory(directory);
            requestLease = new FileStream(Path.Combine(directory, "manual-control.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex) when (AtomicStateFile.IsBusy(ex)) { throw new ManualControlException(ManualControlFailure.Busy); }
        catch (Exception ex) when (AtomicStateFile.IsStorageError(ex))
        {
            throw new ManualControlException(ManualControlFailure.Unavailable, AtomicStateFile.Describe("manual-control.lock", ex));
        }
        var access = new ManualNetworkAccess(directory, requestLease);
        try
        {
            access._networkLease = MonitoringLease.TryAcquire(directory);
            if (access._networkLease is not null) return access;
            var status = GuardianStatusStore.Read(directory);
            var age = status is null ? TimeSpan.MaxValue : DateTimeOffset.UtcNow - status.HeartbeatAt;
            if (status is null || status.State == "Stopped" || age < TimeSpan.Zero || age > TimeSpan.FromSeconds(30))
                throw new ManualControlException(ManualControlFailure.Unavailable);
            if (status.ControlProtocolVersion < ManualControlRequestStore.ProtocolVersion)
                throw new ManualControlException(ManualControlFailure.UpgradeRequired);
            try { ManualControlRequestStore.Write(directory, new(access._id, DateTimeOffset.UtcNow.AddSeconds(20))); }
            catch (Exception ex) when (AtomicStateFile.IsStorageError(ex))
            {
                throw new ManualControlException(ManualControlFailure.Unavailable, AtomicStateFile.Describe("manual-control.json", ex));
            }
            access._requested = true;
            access._renewal = new Timer(_ => access.RenewRequest(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(40));
            try
            {
                while (true)
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    access._networkLease = MonitoringLease.TryAcquire(directory);
                    if (access._networkLease is not null) return access;
                    await Task.Delay(100, deadline.Token);
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            { throw new ManualControlException(ManualControlFailure.TimedOut); }
        }
        catch { access.Dispose(); throw; }
    }

    private void RenewRequest()
    {
        lock (_sync)
        {
            if (_disposed) return;
            try { ManualControlRequestStore.Write(_directory, new(_id, DateTimeOffset.UtcNow.AddSeconds(20))); }
            // 续期失败时监控锁仍保持独占，后台不能与尚未完成的手动操作并发修改网络。
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _renewal?.Dispose();
            _networkLease?.Dispose();
            if (_requested) ManualControlRequestStore.Remove(_directory, _id);
            _requestLease.Dispose();
        }
    }
}

/// <summary>后台保持心跳，等待恢复收尾后暂时交权；请求结束或过期后自动恢复。</summary>
public sealed class GuardianControlSession(string directory, MonitoringLease initialLease,
    Action stop, Func<bool> isChecking, Action resume) : IDisposable
{
    private MonitoringLease? _lease = initialLease;
    public bool IsManualControl { get; private set; }

    public void Poll(DateTimeOffset now)
    {
        if (ManualControlRequestStore.Read(directory, now) is not null)
        {
            if (!IsManualControl) { IsManualControl = true; stop(); }
            if (!isChecking()) { _lease?.Dispose(); _lease = null; }
            return;
        }
        if (!IsManualControl || isChecking()) return;
        _lease ??= MonitoringLease.TryAcquire(directory);
        if (_lease is null) return;
        IsManualControl = false;
        resume();
    }

    public void Dispose() => _lease?.Dispose();
}
