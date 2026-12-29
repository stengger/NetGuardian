namespace NetGuardian.Core.PeerDiagnostics;

public enum MarkProgress { None, Queued, Sent, Received, Saved, Expired }
public sealed record PeerMark(Guid Id, DateTimeOffset At);
internal sealed record PeerMarkPacket(int Version, bool Consent, PeerMark? Mark, Guid? Received, Guid? Saved);

// 只从认证后的直连心跳进入。每次重连清空同意和待发事件，旧连接的回调无权改动新状态。
public sealed class PeerMarkChannel
{
    private readonly object _gate = new();
    private Connection? _current;
    private PeerMarkExchange _guard = new();
    private bool _available, _local, _remote, _timed;
    private PeerMark? _send, _incoming;
    private PeerMark? _received;
    private Guid? _saved;
    private const int SendSeconds = 5, ConfirmationSeconds = 20;
    private MarkProgress _progress;
    private DateTimeOffset? _lastSent;
    private MarkConsent Permission => new(_current != null, _available && _timed, _local, _remote, LinkMode.Direct);

    public bool Available { get { lock (_gate) return _available; } }
    public bool Ready { get { lock (_gate) return Permission.Allowed; } }
    public MarkProgress Progress { get { lock (_gate) return _progress; } }
    public (MarkProgress State, DateTimeOffset? At) LastRequest
    {
        get { lock (_gate) return (_progress, _lastSent); }
    }
    public bool Consent
    {
        get { lock (_gate) return _local; }
        set
        {
            lock (_gate)
            {
                _local = value && _available;
                if (!_local) Clear();
            }
        }
    }

    private void Clear()
    {
        _send = _incoming = null;
        _received = null;
        _saved = null;
        _progress = MarkProgress.None;
    }

    private void Expire(DateTimeOffset now)
    {
        // 未写出的请求只有短暂发送期。已写出后再留出录完后十秒和回读文件的时间。
        if (_send is { } sent && _progress != MarkProgress.Saved)
        {
            var limit = _progress == MarkProgress.Queued ? SendSeconds : ConfirmationSeconds;
            if (!_timed || now < sent.At || (now - sent.At).TotalSeconds >= limit)
            {
                _send = null;
                _progress = MarkProgress.Expired;
            }
        }
        if (!_timed || _incoming is { } item && (now - item.At).Duration().TotalSeconds > SendSeconds)
            _incoming = null;
        if (!_timed || _received is { } receipt &&
            (now - receipt.At).TotalSeconds is < 0 or >= ConfirmationSeconds)
        {
            _received = null;
            _saved = null;
        }
    }

    private void Reset()
    {
        _local = _available = _remote = _timed = false;
        _lastSent = null;
        _guard = new();
        Clear();
    }

    internal Connection Open()
    {
        lock (_gate)
        {
            Reset();
            return _current = new(this);
        }
    }

    public bool TrySend(DateTimeOffset now)
    {
        lock (_gate)
        {
            Expire(now);
            if (!Permission.Allowed || _lastSent is { } last && (now - last).TotalSeconds < 10 ||
                _send != null && _progress != MarkProgress.Saved) return false;
            _lastSent = now;
            _send = new(Guid.NewGuid(), now);
            _progress = MarkProgress.Queued;
            return true;
        }
    }

    public PeerMark? Take(DateTimeOffset now)
    {
        lock (_gate)
        {
            Expire(now);
            var item = _incoming;
            _incoming = null;
            if (item == null || !Permission.Allowed) return null;
            _received = new(item.Id, now);
            _saved = null;
            return item;
        }
    }

    public void Confirm(Guid id, bool readBack)
    {
        lock (_gate)
            if (_received?.Id == id && _guard.Saved(id, readBack, Permission)) _saved = id;
    }

    internal sealed class Connection(PeerMarkChannel owner) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._gate)
            {
                if (owner._current != this) return;
                owner._current = null;
                owner.Reset();
            }
        }

        internal PeerMarkPacket? Send(DateTimeOffset now)
        {
            lock (owner._gate)
            {
                if (owner._current != this) return null;
                owner.Expire(now);
                var send = owner._send;
                var mark = owner.Permission.Allowed && owner._progress is MarkProgress.Queued or MarkProgress.Sent &&
                    send != null && (now - send.At).TotalSeconds is >= 0 and < SendSeconds ? send : null;
                return new(1, owner._local, mark, owner._received?.Id, owner._saved);
            }
        }

        internal void Written(PeerMarkPacket? packet)
        {
            lock (owner._gate)
                if (owner._current == this && owner._progress == MarkProgress.Queued &&
                    packet?.Mark is { } mark && mark == owner._send) owner._progress = MarkProgress.Sent;
        }

        internal void Receive(PeerMarkPacket? packet, DateTimeOffset now, PeerTiming? timing)
        {
            lock (owner._gate)
            {
                if (owner._current != this) return;
                owner._available = packet?.Version == 1;
                owner._timed = timing is { Valid: true };
                owner._remote = owner._available && packet!.Consent;
                if (!owner._available) owner._local = false;
                if (!owner._remote || !owner._local) { owner.Clear(); return; }
                owner.Expire(now);
                if (!owner._timed) return;
                if (owner._send is { } sent && owner._progress != MarkProgress.Queued && packet!.Received == sent.Id)
                {
                    if (packet.Saved == sent.Id) owner._progress = MarkProgress.Saved;
                    else if (owner._progress == MarkProgress.Sent) owner._progress = MarkProgress.Received;
                }
                if (packet!.Mark is not { At.Year: >= 2000 and <= 9900 } mark) return;
                var at = mark.At.ToUniversalTime().AddMilliseconds(-timing!.OffsetMs);
                if (owner._guard.Receive(mark.Id, at, now, owner.Permission))
                    owner._incoming = mark with { At = at };
            }
        }
    }
}

internal sealed record MarkConsent(bool Trusted, bool Capable, bool Local, bool Remote, LinkMode Mode)
{
    public bool Allowed => Trusted && Capable && Local && Remote && Mode == LinkMode.Direct;
}

// 每条已认证直连各自持有状态。仅在实际保存并回读后可以确认，断线时随连接释放。
internal sealed class PeerMarkExchange
{
    private readonly HashSet<Guid> _seen = [];
    private readonly Queue<Guid> _order = new();
    private DateTimeOffset? _last;
    private Guid? _pending;

    public bool Receive(Guid id, DateTimeOffset at, DateTimeOffset now, MarkConsent consent)
    {
        if (!consent.Allowed || id == Guid.Empty || _seen.Contains(id) || (now - at).Duration().TotalSeconds > 5 ||
            _last != null && (now - _last.Value).TotalSeconds < 10) return false;
        _last = now;
        _pending = id;
        _seen.Add(id);
        _order.Enqueue(id);
        if (_order.Count > 64) _seen.Remove(_order.Dequeue());
        return true;
    }

    public bool Saved(Guid id, bool readBack, MarkConsent current)
    {
        if (!readBack || !current.Allowed || id != _pending) return false;
        _pending = null;
        return true;
    }
}
