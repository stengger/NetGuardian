namespace NetGuardian.Core.PeerDiagnostics;

public enum WirelessBand { Unknown, Ghz24, Ghz5, Ghz6, Ghz60 }

// 与 AnchorMs 使用同一会话单调时钟。缓存沿用读数时刻，不能把同一变化记入后续四个样本。
public sealed record WifiObservation(long ObservedMs, double? ReceiveMbps, double? TransmitMbps,
    WirelessBand Band, int? Channel, bool? AccessPointChanged)
{
    public const int LifetimeMs = 5000;

    public long AgeMs(long anchorMs) => Math.Max(0, anchorMs - ObservedMs);
    public bool Valid(long? anchorMs) => anchorMs is >= 0 && ObservedMs >= 0 &&
        ObservedMs - anchorMs.Value is > -LifetimeMs and <= 1500 &&
        (ObservedMs >= anchorMs.Value || AccessPointChanged == null) &&
        Rate(ReceiveMbps) && Rate(TransmitMbps) && Enum.IsDefined(Band) && Channel is null or >= 1 and <= 253;

    private static bool Rate(double? value) => value == null || value is > 0 and <= 1_000_000;
}

// 只识别不能采用的固定增量。未命中绝不表示驱动计数已校准，未核实的来源也不参与诊断。
public sealed class RetryQuality
{
    private readonly Queue<(int Ms, long Sent, long Retry, long Multi)> _recent = new(4);
    private Guid _session;
    private int _route;

    public static bool FixedStep((int Ms, long Sent, long Retry, long Multi)[] rows) =>
        rows.Length >= 4 && rows.All(x => x.Ms > 0 && x.Sent >= 0 && x.Retry > 0 && x.Multi >= 0 &&
            x.Retry == rows[0].Retry && x.Multi == rows[0].Multi) &&
        rows.Any(x => x.Ms != rows[0].Ms) && rows.Any(x => x.Sent != rows[0].Sent);

    public bool Observe(Guid session, int route, int ms, long? sent, long? retry, long? multi)
    {
        if (session != _session || route != _route) _recent.Clear();
        (_session, _route) = (session, route);
        if (session == Guid.Empty || route <= 0 || ms <= 0 || sent is not >= 0 ||
            retry is not >= 0 || multi is not >= 0)
        {
            _recent.Clear();
            return false;
        }
        if (_recent.Count == 4) _recent.Dequeue();
        _recent.Enqueue((ms, sent.Value, retry.Value, multi.Value));
        return FixedStep(_recent.ToArray());
    }
}
