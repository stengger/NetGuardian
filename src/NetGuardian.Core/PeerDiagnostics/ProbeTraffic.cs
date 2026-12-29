using System.Text.Json.Serialization;

namespace NetGuardian.Core.PeerDiagnostics;

public sealed record ProbeTraffic(SampleWindow Window, long SentBytes)
{
    [JsonIgnore] public double Mbps => SentBytes * 8d / (Window.EndMs - Window.StartMs) / 1000d;
    public static ProbeTraffic? Between(int firstRoute,int lastRoute,SampleWindow window,long before,long after) =>
        firstRoute > 0 && firstRoute == lastRoute && window.StartMs >= 0 && window.EndMs > window.StartMs &&
        before >= 0 && after >= before ? new(window,after - before) : null;

    internal bool Valid(long? anchor,TimedProbe a,TimedProbe b,TimedProbe gateway)
    {
        if (anchor is not >= 0 || SentBytes < 0 || Window.StartMs < anchor || Window.EndMs <= Window.StartMs ||
            Window.EndMs - anchor > 5000) return false;
        bool measured = false;
        foreach (var probe in new[] { a,b,gateway })
        {
            if (probe?.Window is not { } window) continue;
            if (window.StartMs < Window.StartMs || window.EndMs > Window.EndMs) return false;
            measured = true;
        }
        return measured;
    }

    // 100 ms 以下或任一端偏出 25 ms 以上时，仍保留原始窗口，不用瞬时读数作比较。
    public bool Comparable(TimedProbe a, TimedProbe b, TimedProbe gateway)
    {
        if (!Valid(Window.StartMs,a,b,gateway) || Window.EndMs - Window.StartMs < 100) return false;
        var probes = new[] { a,b,gateway }.Where(p => p.Window.HasValue).Select(p => p.Window!.Value).ToArray();
        return probes.Min(p => p.StartMs) - Window.StartMs <= 25 && Window.EndMs - probes.Max(p => p.EndMs) <= 25;
    }
}
