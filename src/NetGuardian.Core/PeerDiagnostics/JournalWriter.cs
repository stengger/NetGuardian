using System.Threading.Channels;

namespace NetGuardian.Core.PeerDiagnostics;

// UI 串行提交。唯一消费者在后台刷盘，退出时唤醒并排空，不在采样线程等待磁盘。
public sealed class JournalWriter
{
    private readonly Channel<JournalEntry> _queue = Channel.CreateBounded<JournalEntry>(
        new BoundedChannelOptions(64) { SingleReader = true, SingleWriter = true });
    private readonly Task _worker;
    private readonly CancellationTokenSource _stopping = new();
    private DateTimeOffset _started, _last;
    private (int Route, long Observed)? _lastWireless;
    private volatile JournalEntry? _saved;
    private volatile bool _failed;
    private int _dropped;
    public Guid Session { get; private set; } = Guid.NewGuid();
    public int Sequence { get; private set; }
    public JournalEntry? Saved => _saved;
    public int Dropped => Volatile.Read(ref _dropped);
    public bool Failed => _failed;

    public JournalWriter(DiagnosticJournal journal) : this(journal.AppendBatch, TimeSpan.FromSeconds(5)) { }

    internal JournalWriter(Action<IReadOnlyList<JournalEntry>, Guid?> append, TimeSpan interval)
    {
        _worker = Task.Run(async () =>
        {
            var batch = new List<JournalEntry>(64);
            while (await _queue.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                try
                {
                    await Task.Delay(_failed ? interval * 3 : interval, _stopping.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
                batch.Clear();
                while (batch.Count < 64 && _queue.Reader.TryRead(out var row)) batch.Add(row);
                Commit(batch, null);
            }
            if (Sequence > 0 && Dropped == 0) Commit([], Session);
        });

        void Commit(IReadOnlyList<JournalEntry> rows, Guid? closed)
        {
            try
            {
                append(rows, closed);
                if (rows.Count != 0) _saved = rows[^1];
                _failed = false;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException
                or System.Text.Json.JsonException or System.Security.SecurityException or ArgumentException)
            {
                Interlocked.Add(ref _dropped, rows.Count);
                _failed = true;
            }
        }
    }

    public JournalEntry Add(TimedSample sample, Link? link, PeerObservation? observation = null)
    {
        var at = sample.Reading.At;
        if (at <= _last || Sequence == int.MaxValue)
        {
            Session = Guid.NewGuid();
            Sequence = 0;
            sample = sample with { Traffic = null, Protocol = null, ProbeTraffic = null,
                Reading = sample.Reading with { Up = null, Down = null } };
        }
        if (Sequence == 0)
        {
            _started = at;
            _lastWireless = null;
        }
        var wireless = sample.Wifi;
        var route = sample.Reading.Route;
        if (wireless != null && sample.AnchorMs is { } anchor)
        {
            // 会话重开后的缓存不能继承上一会话的读数或接入点变化。
            if (wireless.ObservedMs < anchor && _lastWireless != (route, wireless.ObservedMs))
                wireless = null;
            else if (_lastWireless?.Route != route)
                wireless = wireless with { AccessPointChanged = null };
        }
        _lastWireless = wireless == null ? null : (route, wireless.ObservedMs);
        _last = at;
        var row = new JournalEntry(Session, ++Sequence, new(sample.Reading, link), sample.Traffic,
            sample.Gateway, sample.PublicA, sample.PublicB, sample.AnchorMs, _started)
            {
                Performance = sample.Performance, Protocol = sample.Protocol, SpeedTest = sample.SpeedTest,
                Wifi = wireless,
                ProbeTraffic = sample.ProbeTraffic, Observation = link?.EffectiveMode == LinkMode.Direct ? observation : null
            };
        if (!_queue.Writer.TryWrite(row)) Interlocked.Increment(ref _dropped);
        return row;
    }

    public async Task StopAsync()
    {
        if (_queue.Writer.TryComplete()) _stopping.Cancel();
        await _worker.ConfigureAwait(false);
        _stopping.Dispose();
    }
}
