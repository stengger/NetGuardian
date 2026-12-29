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

internal enum TrafficState { Starting, Recording, Stopping, Stopped, Expired, Denied, Unavailable, Lost, ClockChanged, Interrupted, NotReleased }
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

    internal bool InvalidationFailed { get; private set; }

    private static bool TraceError(Exception e) => StorageError(e) || e is Win32Exception or InvalidOperationException
        or NotSupportedException or DllNotFoundException or EntryPointNotFoundException or TimeoutException;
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
        catch (Exception e) when (TraceError(e))
        {
            _state = e is UnauthorizedAccessException or Win32Exception { NativeErrorCode: 5 }
                ? TrafficState.Denied : TrafficState.Unavailable;
            return;
        }

        var consumer = Task.Run(() => StoreAsync(session));
        var outcome = TrafficState.Unavailable;
        // 同步释放异常也必须归入同一个任务。令牌回调不能将异常抛回界面或定时器线程。
        async Task<bool> TryClose()
        {
            try
            {
                await trace.DisposeAsync().ConfigureAwait(false);
                return trace.StoppedCleanly;
            }
            catch (Exception e) when (TraceError(e)) { return false; }
        }
        var close = new Lazy<Task<bool>>(TryClose);
        using var snapshots = CancellationTokenSource.CreateLinkedTokenSource(stop);
        Task observing = Task.CompletedTask;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
            var start = Clock();
            var tick = Tick();
            var end = start;
            Volatile.Write(ref _deadline, tick + seconds * 1000L);
            limit.CancelAfter(TimeSpan.FromSeconds(seconds));
            long cutAt = 0;
            using var registration = limit.Token.Register(() =>
            {
                try { Interlocked.Exchange(ref cutAt, Clock().UtcTicks); }
                catch (Exception e) when (TraceError(e)) { Interlocked.Exchange(ref cutAt, -1); }
                _ = close.Value;
            });
            var current = new TrafficBuffer(start,seconds,Find);
            Volatile.Write(ref buffer, current);
            // 测试替身及被拒绝的跟踪都不访问系统连接表。
            if (trace is NetworkEventTrace source)
            {
                snapshots.CancelAfter(TimeSpan.FromSeconds(seconds));
                observing = Task.Run(() => TrafficSnapshots.ObserveAsync(source,current,snapshots.Token));
            }
            _state = TrafficState.Recording;
            bool Continued()
            {
                var previous = end;
                end = Clock();
                if (Math.Abs((end - start).TotalMilliseconds - (Tick() - tick)) > 500 || end < previous)
                    outcome = TrafficState.ClockChanged;
                // 休眠或阻塞超过缓冲区时，无法证明这段时间持续在采集。
                else if (end - previous >= TimeSpan.FromSeconds(TrafficBuffer.CapacitySeconds))
                    outcome = TrafficState.Interrupted;
                else return true;
                return false;
            }
            try
            {
                while (Remaining > 0)
                {
                    await Delay(limit.Token).ConfigureAwait(false);
                    limit.Token.ThrowIfCancellationRequested();
                    if (!Continued()) break;
                    bool healthy = trace.Healthy();
                    // 复核被用户停止的查询，已关闭的读取句柄会正常返回不可用。
                    limit.Token.ThrowIfCancellationRequested();
                    if (!healthy || current.Lost) { outcome = TrafficState.Lost; break; }
                    Publish(current, current.Advance(end));
                    if (current.Lost) { outcome = TrafficState.Lost; break; }
                }
            }
            catch (OperationCanceledException) when (limit.IsCancellationRequested) { }
            snapshots.Cancel();
            _state = TrafficState.Stopping;
            if (outcome == TrafficState.Unavailable) Continued();
            var stopTicks = Interlocked.Read(ref cutAt);
            if (stopTicks == -1) outcome = TrafficState.ClockChanged;
            if (stopTicks > 0 && stopTicks < end.UtcTicks) end = new(stopTicks, TimeSpan.Zero);
            if (outcome == TrafficState.Unavailable)
                outcome = stop.IsCancellationRequested ? TrafficState.Stopped : TrafficState.Expired;

            if (!await close.Value.ConfigureAwait(false)) outcome = TrafficState.NotReleased;
            else if (trace.Lost || current.Lost) outcome = TrafficState.Lost;
            if (outcome is TrafficState.Expired or TrafficState.Stopped)
            {
                Publish(current, current.Advance(end, final: true));
                if (current.Lost) outcome = TrafficState.Lost;
                else Flush();
            }
        }
        catch (Exception ex) when (TraceError(ex))
        { outcome = TrafficState.Unavailable; }
        finally
        {
            if (!await close.Value.ConfigureAwait(false)) outcome = TrafficState.NotReleased;
            snapshots.Cancel();
            try { await observing.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
            catch (TimeoutException) { outcome = TrafficState.NotReleased; }
            Volatile.Write(ref buffer, null);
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
                if (Interlocked.Exchange(ref _saved,0) > 0 && last != null)
                {
                    try { journal.Invalidate(session,last.Latest.Capture,last.Latest.At); }
                    catch (Exception e) when (StorageError(e)) { InvalidationFailed = _saveFailed = true; }
                }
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
