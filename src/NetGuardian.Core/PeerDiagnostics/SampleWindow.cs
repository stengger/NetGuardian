namespace NetGuardian.Core.PeerDiagnostics;

// 本轮单调时钟上的半开区间。共享端点不能证明观察时段重叠。
public readonly record struct SampleWindow(long StartMs, long EndMs)
{
    public bool Overlaps(SampleWindow other) =>
        Math.Max(StartMs, other.StartMs) < Math.Min(EndMs, other.EndMs);

    public static bool? Matches(Guid session, int route, SampleWindow? traffic,
        Guid otherSession, int otherRoute, SampleWindow? probe)
    {
        if (session == Guid.Empty || session != otherSession || route <= 0 || route != otherRoute ||
            traffic is not { } a || probe is not { } b || a.StartMs >= a.EndMs || b.StartMs >= b.EndMs)
            return null;
        return a.Overlaps(b);
    }
}
