using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using NetGuardian.Core.PeerDiagnostics;

namespace NetGuardian.App.Presentation;

internal enum TrafficState { Starting, Recording, Stopping, Stopped, Expired, Denied, Unavailable, Lost, ClockChanged, NotReleased }
internal sealed record LiveTraffic(AppTrafficSecond Latest, IReadOnlyDictionary<int,string> Names);

// 每次手动开启对应一个实例。不共享采样循环、退出令牌或写入任务。
internal sealed class TrafficRun(TrafficJournal journal, TrafficMinuteStore history)
{
    internal Func<Action<NetworkSendReceive>, ITrafficTrace> Open { get; set; } = receiver => new NetworkEventTrace(receiver);
    internal Func<int, TrafficOwner?> Find { get; init; } = TrafficOwner.Find;
    internal Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.UtcNow;
    internal Func<long> Tick { get; init; } = () => Environment.TickCount64;
    internal Func<CancellationToken, Task> Delay { get; init; } = token => Task.Delay(1000,token);
    internal Action<Guid,AppTrafficSecond[]> Write { get; set; } = journal.Append;
    private readonly Channel<AppTrafficSecond[]> _writes = Channel.CreateBounded<AppTrafficSecond[]>(
        new BoundedChannelOptions(8) { SingleReader = true, SingleWriter = true });
    private readonly List<AppTrafficSecond> _batch = new(5);
    private volatile LiveTraffic? _live;
    private volatile TrafficState _state;
    private volatile bool _saveFailed;
    private int _saved, _started, _maxQueued;
    internal int MaxQueued => _maxQueued;
    private long _deadline;

    public LiveTraffic? Live => _live;
    public TrafficState State => _state;
    public int Saved => Volatile.Read(ref _saved);
    public bool SaveFailed => _saveFailed;
    public bool MinutesSaved { get; private set; }
    public int Remaining => (int)Math.Clamp((Volatile.Read(ref _deadline) - Tick() + 999) / 1000, 0, 3600);

    private static bool StorageError(Exception e) => e is IOException or UnauthorizedAccessException
        or InvalidDataException or ArgumentException or System.Security.SecurityException or OverflowException;

    public async Task RunAsync(Guid session, int seconds, CancellationToken stop)
    {
        if (session == Guid.Empty || seconds is < 1 or > 3600) throw new ArgumentOutOfRangeException();
        if (Interlocked.Exchange(ref _started, 1) != 0) throw new InvalidOperationException();
        if (stop.IsCancellationRequested) { _state = TrafficState.Stopped; return; }

        TrafficBuffer? buffer = null;
        ITrafficTrace trace;
        try { trace = Open(item => Volatile.Read(ref buffer)?.Receive(item)); }
        catch (Exception e) when (e is Win32Exception or UnauthorizedAccessException or NotSupportedException
            or DllNotFoundException or EntryPointNotFoundException or InvalidOperationException or System.Security.SecurityException)
        {
            _state = e is UnauthorizedAccessException or Win32Exception { NativeErrorCode: 5 }
                ? TrafficState.Denied : TrafficState.Unavailable;
            return;
        }

        var consumer = Task.Run(() => StoreAsync(session));
        var outcome = TrafficState.Unavailable;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        // 即使正在解析进程或写入很慢，截止时间与用户停止也能直接开始释放跟踪。
        var close = new Lazy<Task>(() => trace.DisposeAsync().AsTask());
        var start = Clock();
        var tick = Tick();
        var end = start;
        Volatile.Write(ref _deadline, tick + seconds * 1000L);
        limit.CancelAfter(TimeSpan.FromSeconds(seconds));
        long cutAt = 0;
        using var registration = limit.Token.Register(() =>
        {
            Interlocked.Exchange(ref cutAt, Clock().UtcTicks);
            _ = close.Value;
        });
        try
        {
            var current = new TrafficBuffer(start,seconds,Find);
            Volatile.Write(ref buffer, current);
            _state = TrafficState.Recording;
            bool ClockChanged() => Math.Abs((end - start).TotalMilliseconds - (Tick() - tick)) > 500;
            try
            {
                while (Remaining > 0)
                {
                    await Delay(limit.Token).ConfigureAwait(false);
                    limit.Token.ThrowIfCancellationRequested();
                    end = Clock();
                    if (ClockChanged()) { outcome = TrafficState.ClockChanged; break; }
                    bool healthy = trace.Healthy();
                    // 复核被用户停止的查询，已关闭的读取句柄会正常返回不可用。
                    limit.Token.ThrowIfCancellationRequested();
                    if (!healthy || current.Lost) { outcome = TrafficState.Lost; break; }
                    Publish(current, current.Advance(end));
                    if (current.Lost) { outcome = TrafficState.Lost; break; }
                }
            }
            catch (OperationCanceledException) when (limit.IsCancellationRequested) { }
            _state = TrafficState.Stopping;
            end = Clock();
            if (ClockChanged()) outcome = TrafficState.ClockChanged;
            var stopTicks = Interlocked.Read(ref cutAt);
            if (stopTicks > 0 && stopTicks < end.UtcTicks) end = new(stopTicks, TimeSpan.Zero);
            if (outcome == TrafficState.Unavailable)
                outcome = stop.IsCancellationRequested ? TrafficState.Stopped : TrafficState.Expired;

            await close.Value.ConfigureAwait(false);
            if (!trace.StoppedCleanly) outcome = TrafficState.NotReleased;
            else if (trace.Lost || current.Lost) outcome = TrafficState.Lost;
            if (outcome is TrafficState.Expired or TrafficState.Stopped)
            {
                Publish(current, current.Advance(end, final: true));
                if (current.Lost) outcome = TrafficState.Lost;
                else Flush();
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ArgumentException or
            IOException or UnauthorizedAccessException or OverflowException or NotSupportedException)
        { outcome = TrafficState.Unavailable; }
        finally
        {
            try { await close.Value.ConfigureAwait(false); }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            { outcome = TrafficState.NotReleased; }
            Volatile.Write(ref buffer, null);
            if (!trace.StoppedCleanly) outcome = TrafficState.NotReleased;
            _state = outcome;
            _writes.Writer.TryComplete();
            await consumer.ConfigureAwait(false);
        }
    }

    private void Publish(TrafficBuffer buffer, AppTrafficSecond[] rows)
    {
        foreach (var row in rows)
        {
            var names = row.Totals.Where(t => buffer.Names.ContainsKey(t.App))
                .ToDictionary(t => t.App, t => buffer.Names[t.App]);
            _live = new(row, names);
            _batch.Add(row);
            if (_batch.Count == 5) Flush();
        }
    }

    private void Flush()
    {
        if (_batch.Count > 0 && !_writes.Writer.TryWrite(_batch.ToArray())) _saveFailed = true;
        _maxQueued = Math.Max(_maxQueued, _writes.Reader.Count);
        _batch.Clear();
    }

    private async Task StoreAsync(Guid session)
    {
        var minutes = new List<TrafficMinute>(61);
        var pending = new List<AppTrafficSecond>(60);
        await foreach (var batch in _writes.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                Write(session,batch);
                Interlocked.Add(ref _saved,batch.Length);
                foreach (var row in batch)
                {
                    if (pending.Count > 0 && pending[0].At.UtcTicks / TimeSpan.TicksPerMinute !=
                        row.At.UtcTicks / TimeSpan.TicksPerMinute)
                    {
                        minutes.AddRange(TrafficRanking.Minutes(pending));
                        pending.Clear();
                    }
                    pending.Add(row);
                }
            }
            catch (Exception e) when (StorageError(e)) { _saveFailed = true; }
        }
        try
        {
            if (_state is not (TrafficState.Expired or TrafficState.Stopped))
            {
                var last = _live;
                _live = null;
                if (last != null && Saved > 0) journal.Invalidate(session,last.Latest.Capture,Clock());
                Interlocked.Exchange(ref _saved,0);
                return;
            }
            minutes.AddRange(TrafficRanking.Minutes(pending));
            if (minutes.Count == 0) return;
            history.Save(minutes);
            MinutesSaved = true;
        }
        catch (Exception e) when (StorageError(e)) { _saveFailed = true; }
    }
}
