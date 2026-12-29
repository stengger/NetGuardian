namespace NetGuardian.Core.PeerDiagnostics;

public enum TrafficQuality { Unknown, Measured, Lost, Denied, Stopped, Failed }

// 应用编号只在本次采集内有效。编号 0 表示无法可靠归属，不据此推断网卡或应用。
public sealed record AppBytes(int App, int Route, long TcpUp, long TcpDown, long UdpUp, long UdpDown);
public sealed record AppTrafficSecond(Guid Capture, DateTimeOffset At, TrafficQuality Quality, AppBytes[] Totals)
{
    public TrafficPart[]? Parts { get; init; }
    public PhysicalTraffic? Physical { get; init; }
}

// 只接收 Microsoft-Windows-Kernel-Network 的收发计数。事件源按测量时间串行交付，
// 跨秒晚到、漏记或不支持的版本都不能作为精确排行的输入。
public sealed class AppTrafficCapture
{
    private readonly Guid _id = Guid.NewGuid();
    private readonly Dictionary<AppInstance, int> _instances = [];
    private readonly Dictionary<(int, int), AppBytes> _totals = [];
    private readonly DateTimeOffset _until;
    private DateTimeOffset _next;
    private bool _lost, _stopped;

    public AppTrafficCapture(DateTimeOffset start, int seconds)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(seconds, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(seconds, 3600);
        _next = start.ToUniversalTime();
        _until = _next.AddSeconds(seconds);
    }

    public void LostEvents() => _lost = true;

    public int Number(AppInstance instance) => _instances.GetValueOrDefault(instance);

    public void Add(int eventId, int version, AppInstance? instance, int? route, long bytes)
    {
        if (_lost || _stopped || eventId is not (10 or 26 or 11 or 27 or 42 or 58 or 43 or 59)) return;
        if (version != 0 || bytes < 0) { LostEvents(); return; }
        var app = 0;
        if (instance is { Pid: > 0, CreatedUtcTicks: > 0 } key && !_instances.TryGetValue(key, out app))
        {
            if (_instances.Count >= 4096) { LostEvents(); return; }
            app = _instances.Count + 1;
            _instances.Add(key, app);
        }
        var path = route is > 0 ? route.Value : 0;
        if (!_totals.TryGetValue((app, path), out var entry))
        {
            if (_totals.Count >= 256) { LostEvents(); return; }
            entry = new(app, path, 0, 0, 0, 0);
        }
        try
        {
            checked
            {
                _totals[(app, path)] = eventId switch
                {
                    10 or 26 => entry with { TcpUp = entry.TcpUp + bytes },
                    11 or 27 => entry with { TcpDown = entry.TcpDown + bytes },
                    42 or 58 => entry with { UdpUp = entry.UdpUp + bytes },
                    _ => entry with { UdpDown = entry.UdpDown + bytes }
                };
            }
        }
        catch (OverflowException) { LostEvents(); }
    }

    public AppTrafficSecond FinishSecond(DateTimeOffset start)
    {
        start = start.ToUniversalTime();
        if (start < _next || start.AddSeconds(1) > _until) _stopped = true;
        var state = _stopped ? TrafficQuality.Stopped : _lost || start != _next ? TrafficQuality.Lost : TrafficQuality.Measured;
        var result = new AppTrafficSecond(_id, start, state, state == TrafficQuality.Measured ? [.. _totals.Values] : []);
        _totals.Clear();
        _lost = false;
        _next = start.AddSeconds(1);
        if (_next >= _until) _stopped = true;
        if (_stopped) _instances.Clear();
        return result;
    }

    public static async Task<TrafficQuality> RunAsync(int seconds, Func<IDisposable> openOwned,
        Func<IDisposable, CancellationToken, Task> consume, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(seconds, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(seconds, 3600);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            using var source = openOwned();
            await consume(source, deadline.Token).ConfigureAwait(false);
            return TrafficQuality.Stopped;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { return TrafficQuality.Stopped; }
        catch (UnauthorizedAccessException) { return TrafficQuality.Denied; }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 5) { return TrafficQuality.Denied; }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or NotSupportedException or
            System.ComponentModel.Win32Exception) { return TrafficQuality.Failed; }
    }
}
