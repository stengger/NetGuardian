namespace NetGuardian.Core.PeerDiagnostics;

[Flags]
public enum Anomaly
{
    None = 0, Gateway = 1, Public = 2, HighUpload = 4, Cpu = 8, SamplingDelay = 16, Application = 32,
    Rtt = 64, OutgoingLoss = 128, IncomingLoss = 256
}

public sealed record CaptureTrigger(Anomaly Local, Anomaly Peer, Anomaly Link)
{
    private const Anomaly Endpoint = Anomaly.Gateway | Anomaly.Public | Anomaly.HighUpload |
        Anomaly.Cpu | Anomaly.SamplingDelay | Anomaly.Application;
    private const Anomaly Transport = Anomaly.Rtt | Anomaly.OutgoingLoss | Anomaly.IncomingLoss;
    internal bool Valid => (Local | Peer | Link) != 0 && ((Local | Peer) & ~Endpoint) == 0 &&
        (Link & ~Transport) == 0 && ValidUpload(Local) && ValidUpload(Peer);

    private static bool ValidUpload(Anomaly value) => (value & Anomaly.HighUpload) == 0 ||
        (value & (Anomaly.Gateway | Anomaly.Public)) != 0;
}

// 只分析现有样本。触发时刻是本机看到证据的时刻，不推算用户卡顿时间或单向链路时延。
internal sealed class AutoCapture
{
    private readonly EndpointState _local = new(), _peer = new();
    private Link? _lastDirect;
    private DateTimeOffset? _coveredUntil;

    public CaptureTrigger? Observe(Frame frame)
    {
        var local = _local.Observe(frame.Local);
        var peer = frame.Direct?.Peer is { } sample ? _peer.Observe(sample) : Anomaly.None;
        var direct = frame.Direct is { EffectiveMode: LinkMode.Direct } link ? link : null;
        var path = Anomaly.None;
        if (direct?.Rtt >= 100 && _lastDirect?.Rtt is not >= 100) path |= Anomaly.Rtt;
        // 缺包计数是滚动窗口，同一损失会连续出现多次。
        if (Increased(direct?.Outgoing, _lastDirect?.Outgoing)) path |= Anomaly.OutgoingLoss;
        if (Increased(direct?.Incoming, _lastDirect?.Incoming)) path |= Anomaly.IncomingLoss;
        _lastDirect = direct;
        if ((local | peer | path) == 0 || frame.Local.At <= _coveredUntil) return null;
        _coveredUntil = frame.Local.At.AddSeconds(10);
        return new(local, peer, path);
    }

    private static bool Increased(Delivery? current, Delivery? last) =>
        current is { Missing: > 0 } && current.Missing > (last?.Missing ?? 0);

    private sealed class EndpointState
    {
        private Reading? _previous;
        private Anomaly _active;

        public Anomaly Observe(Reading r)
        {
            var last = _previous;
            if (last?.At == r.At) return Anomaly.None;
            if (last != null && ((r.At - last.At).TotalSeconds is < 0 or > 5 || last.Route != r.Route))
            {
                last = null;
                _active = Anomaly.None;
            }
            _previous = r;
            var current = Anomaly.None;
            if (r.Gateway is -1 or >= 30) current |= Anomaly.Gateway;
            if ((Slow(r.PublicA) && Slow(r.PublicB)) || (Slow(r.PublicA) && Slow(last?.PublicA)) ||
                (Slow(r.PublicB) && Slow(last?.PublicB)) || Spike(r.PublicA, last?.PublicA) || Spike(r.PublicB, last?.PublicB))
                current |= Anomaly.Public;
            if (r.Cpu >= 95) current |= Anomaly.Cpu;
            if (r.Delay >= 250) current |= Anomaly.SamplingDelay;
            if (r.App is AppState.Hung or AppState.AbnormalExit) current |= Anomaly.Application;
            // 10 Mbps 是关联流量的展示门槛，不能据此判断网卡带宽或拥塞。
            if ((current & (Anomaly.Gateway | Anomaly.Public)) != 0 && r.Up >= 1_250_000)
                current |= Anomaly.HighUpload;
            var onset = current & ~_active;
            _active = current;
            return onset == 0 ? Anomaly.None : current;
        }

        private static bool Slow(int? ms) => ms is -1 or >= 100;
        private static bool Spike(int? ms, int? previous) => ms >= 100 && previous >= 0 && ms - previous >= 80;
    }
}
