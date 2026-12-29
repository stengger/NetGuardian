namespace NetGuardian.Core.PeerDiagnostics;

public sealed record PeerProgress(bool Sampling, int Sequence, int? Saved)
{
    internal bool Valid => Sequence >= 0 && (Saved == null || Saved >= 0 && Saved <= Sequence);
}

// 仅作历史提示。连接中断本身不产生停止报告，新直连心跳到达后以最新报告为准。
public sealed record PeerStopReport(DateTimeOffset ReceivedUtc, PeerProgress Progress)
{
    internal static PeerStopReport? From(PeerObservation? observation) =>
        observation?.Progress is { Sampling: false, Valid: true } progress
            ? new(DateTimeOffset.UtcNow, progress) : null;
}

public sealed record PeerTiming(double OffsetMs, double RadiusMs, int Samples)
{
    internal bool Valid => double.IsFinite(OffsetMs) && Math.Abs(OffsetMs) <= 86_400_000 &&
        RadiusMs is >= 0 and <= 100 && Samples is >= 1 and <= 8;
}

public sealed record PeerObservation(PeerTiming? Timing, PeerProgress? Progress)
{
    internal bool Valid => Timing is not { Valid: false } && Progress is not { Valid: false };
}

internal sealed record PeerClockEcho(long Request, long ReceivedMs, long SentMs, long HeldMs);

// 对端时钟减本机时钟。仅用于展示，不调整时钟或推断单向时延。
public sealed class PeerClockEstimate
{
    private readonly Queue<(double Offset, double Radius, long At)> _recent = new();
    private long _lastRequest;

    public static (double OffsetMs, double RadiusMs)? FromExchange(double t1, double t2, double t3, double t4)
    {
        var roundTrip = (t4 - t1) - (t3 - t2);
        var offset = ((t2 - t1) + (t3 - t4)) / 2;
        if (!double.IsFinite(roundTrip) || !double.IsFinite(offset) || t4 < t1 || t3 < t2 || roundTrip < 0) return null;
        return (offset, roundTrip / 2);
    }

    internal PeerTiming? Observe(long request, long sentUtc, long sentTick, long receivedUtc, long receivedTick,
        PeerClockEcho? echo)
    {
        if (echo == null || request <= _lastRequest || echo.Request != request) return null;
        var elapsed = (double)receivedTick - sentTick;
        if (elapsed is < 0 or > 3000 || echo.HeldMs is < 0 or > 3000 ||
            Math.Abs(receivedUtc - (double)sentUtc - elapsed) > 25 ||
            Math.Abs(echo.SentMs - (double)echo.ReceivedMs - echo.HeldMs) > 25 ||
            FromExchange(sentUtc, echo.ReceivedMs, echo.SentMs, receivedUtc) is not { } sample ||
            sample.RadiusMs > 90 || Math.Abs(sample.OffsetMs) > 86_400_000)
        {
            _recent.Clear();
            return null;
        }
        _lastRequest = request;
        while (_recent.Count >= 8 || _recent.TryPeek(out var old) && receivedTick - old.At > 10000)
            _recent.Dequeue();
        _recent.Enqueue((sample.OffsetMs, sample.RadiusMs, receivedTick));
        var best = _recent.MinBy(p => p.Radius);
        var spread = _recent.Max(p => Math.Abs(p.Offset - best.Offset));
        // 两端毫秒舍入、墙钟与单调时长的偏差、离散程度及陈旧度均增加误差。
        double radius = best.Radius + 2 + spread + (receivedTick - best.At) / 1000d +
            Math.Abs(receivedUtc - (double)sentUtc - elapsed) +
            Math.Abs(echo.SentMs - (double)echo.ReceivedMs - echo.HeldMs);
        return radius <= 100 ? new(best.Offset, radius, _recent.Count) : null;
    }
}
