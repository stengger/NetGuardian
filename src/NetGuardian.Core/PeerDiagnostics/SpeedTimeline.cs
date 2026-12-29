namespace NetGuardian.Core.PeerDiagnostics;

public sealed record SpeedExposure(DateTimeOffset StartUtc, DateTimeOffset? EndUtc)
{
    internal bool Valid => StartUtc.Year is >= 2000 and <= 9900 &&
        (EndUtc == null || EndUtc.Value.Year <= 9900 && EndUtc >= StartUtc);
}

// 单调毫秒判定交集，UTC 仅用于展示。若一条记录跨过多次测试，以最近一次作为提示。
public sealed class SpeedTimeline
{
    private sealed record Run(int Id, long Begin, long? End, SpeedExposure Exposure);
    private readonly List<Run> _runs = new();

    public void Begin(int runId, long tick, DateTimeOffset now)
    {
        lock (_runs)
        {
            if (_runs.Count >= 64) _runs.RemoveAt(0);
            _runs.Add(new(runId, tick, null, new(now.ToUniversalTime(), null)));
        }
    }

    public void End(int runId, long tick, DateTimeOffset now)
    {
        lock (_runs)
        {
            if (_runs.LastOrDefault() is not { End: null } run || run.Id != runId) return;
            _runs[^1] = run with { End = tick, Exposure = run.Exposure with
                { EndUtc = now >= run.Exposure.StartUtc ? now.ToUniversalTime() : null } };
        }
    }

    public SpeedExposure? Match(long start, long end)
    {
        lock (_runs)
            return _runs.LastOrDefault(r => start <= end && r.Begin <= end && (r.End == null || r.End >= start))?.Exposure;
    }
}
