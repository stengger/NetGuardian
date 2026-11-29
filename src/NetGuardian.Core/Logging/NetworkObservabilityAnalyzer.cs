using NetGuardian.Core.Models;

namespace NetGuardian.Core.Logging;

/// <summary>单个 Wi-Fi SSID 的断网/恢复稳定性排行统计。</summary>
public sealed record SsidStabilityStat(
    string Ssid,
    int OutageCount,
    int RecoveredCount,
    double? AverageRecoveryMinutes);

/// <summary>指定时间窗口（7 天 / 30 天）的 SLA 与 MTTR 汇总指标。</summary>
public sealed record NetworkSlaSummary(
    int WindowDays,
    int IncidentCount,
    int RecoveredCount,
    double? AvailabilityPercent,
    double? MttrMinutes,
    double? LongestOutageMinutes,
    double? RecoveryRatePercent,
    IReadOnlyList<SsidStabilityStat> WifiStabilityRanking,
    double ObservedSeconds = 0,
    double UnknownSeconds = 0,
    double CoveragePercent = 0,
    int UnknownRecoveryCount = 0,
    int UnrecoveredCount = 0);

/// <summary>趋势图单点（已按时间序排列）。</summary>
public sealed record QualityTrendPoint(
    DateTimeOffset Timestamp,
    double? HttpsAvgMs,
    double? DnsAvgMs,
    double? GatewayAvgMs,
    int? SignalPercent,
    string? Ssid,
    bool Ok);

/// <summary>延迟分位数与趋势图聚合结果。</summary>
public sealed record QualityTrendSummary(
    int SampleCount,
    double? P50HttpsMs,
    double? P95HttpsMs,
    double? AverageSignalPercent,
    IReadOnlyList<QualityTrendPoint> RecentPoints);

/// <summary>根据断网事件历史与质量基线数据计算 SLA、MTTR 与时序趋势。</summary>
public static class NetworkObservabilityAnalyzer
{
    public static NetworkSlaSummary ComputeSla(
        IReadOnlyList<IncidentSummary> incidents,
        int windowDays,
        DateTimeOffset? nowOverride = null,
        IReadOnlyList<NetworkObservation>? observations = null)
    {
        var days = Math.Clamp(windowDays, 1, 90);
        var now = nowOverride ?? DateTimeOffset.Now;
        var start = now.AddDays(-days);
        var windowSeconds = (now - start).TotalSeconds;
        var coverage = BuildCoverage(observations ?? [], start, now);
        var healthySeconds = coverage.Where(i => i.State == ObservationState.Healthy).Sum(i => (i.End - i.Start).TotalSeconds);
        var offline = coverage.Where(i => i.State == ObservationState.Offline).ToArray();
        var observedSeconds = healthySeconds + offline.Sum(i => (i.End - i.Start).TotalSeconds);
        var inWindow = incidents.Where(i => i.StartedAt <= now && (i.EndedAt ?? now) >= start).ToArray();
        static bool Recovered(IncidentSummary i) => i.Outcome is IncidentOutcome.NaturalRecovery or IncidentOutcome.RecoveredAfterAction;
        static bool Unknown(IncidentSummary i) => i.IsLegacy || i.Outcome == IncidentOutcome.CauseUnknown
            || i.Outcome == IncidentOutcome.Open && i.HasObservationGap;
        static double? RecoveryMinutes(IncidentSummary i) => Recovered(i) && !i.HasObservationGap && !i.IsLegacy && i.EndedAt is { } end
            ? Math.Max(0, (end - i.StartedAt).TotalMinutes) : null;
        var recoveredCount = inWindow.Count(Recovered);
        var unknownCount = inWindow.Count(Unknown);
        var unresolved = inWindow.Count(i => !Recovered(i) && !Unknown(i));
        var durations = inWindow.Select(RecoveryMinutes).OfType<double>().ToArray();
        var ranking = inWindow.GroupBy(i => string.IsNullOrWhiteSpace(i.OriginalNetwork)
                ? i.Steps.LastOrDefault(s => s.Kind is IncidentStepKind.PublicVerified or IncidentStepKind.WifiAssociated)?.Target ?? "(Wired / Unknown)"
                : i.OriginalNetwork.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var times = g.Select(RecoveryMinutes).OfType<double>().ToArray();
                return new SsidStabilityStat(g.Key, g.Count(), g.Count(Recovered), times.Length > 0 ? Math.Round(times.Average(), 1) : null);
            }).OrderByDescending(s => s.OutageCount).ThenBy(s => s.Ssid, StringComparer.OrdinalIgnoreCase).ToArray();
        return new(days, inWindow.Length, recoveredCount,
            observedSeconds > 0 ? Math.Round(healthySeconds / observedSeconds * 100, 2) : null,
            durations.Length > 0 ? Math.Round(durations.Average(), 1) : null,
            offline.Length > 0 ? Math.Round(offline.Max(i => (i.End - i.Start).TotalMinutes), 1) : null,
            recoveredCount + unresolved > 0 ? Math.Round(recoveredCount * 100.0 / (recoveredCount + unresolved), 1) : null,
            ranking, observedSeconds, Math.Max(0, windowSeconds - observedSeconds),
            observedSeconds / windowSeconds * 100, unknownCount, unresolved);
    }

    private sealed record CoverageInterval(DateTimeOffset Start, DateTimeOffset End, ObservationState State);

    private static IReadOnlyList<CoverageInterval> BuildCoverage(IReadOnlyList<NetworkObservation> observations, DateTimeOffset start, DateTimeOffset end)
    {
        var changes = new List<(DateTimeOffset At, int Healthy, int Offline)>();
        var unique = observations.Where(o => !string.IsNullOrWhiteSpace(o.Id) && !string.IsNullOrWhiteSpace(o.Session))
            .GroupBy(o => o.Id, StringComparer.Ordinal).SelectMany(g => g.Distinct().Count() == 1
                ? g.Take(1) : g.Distinct().Select(o => o with { State = ObservationState.Unknown }));
        foreach (var session in unique.GroupBy(o => o.Session, StringComparer.Ordinal))
        {
            var firstAt = session.Min(o => o.At);
            var lastAt = session.Max(o => o.At);
            var points = session.GroupBy(o => o.At).OrderBy(g => g.Key).Select(g =>
            {
                var reports = g.Where(o => o.State != ObservationState.Boundary).ToArray();
                var states = reports.Select(o => o.State).Distinct().ToArray();
                var state = states.Length == 1 ? states[0] : ObservationState.Unknown;
                if (g.Any(o => o.State == ObservationState.Boundary) && g.Key != firstAt && g.Key != lastAt) state = ObservationState.Unknown;
                return new NetworkObservation(g.First().Id, session.Key, g.Key, state, g.Min(o => o.MaxSilenceSeconds));
            }).ToArray();
            for (var i = 1; i < points.Length; i++)
            {
                var previous = points[i - 1];
                var current = points[i];
                if (previous.State != current.State || current.State is not (ObservationState.Healthy or ObservationState.Offline)
                    || (current.At - previous.At).TotalSeconds > Math.Min(previous.MaxSilenceSeconds, current.MaxSilenceSeconds)) continue;
                var from = previous.At < start ? start : previous.At;
                var to = current.At > end ? end : current.At;
                if (to <= from) continue;
                var h = current.State == ObservationState.Healthy ? 1 : 0;
                var o = 1 - h;
                changes.Add((from, h, o));
                changes.Add((to, -h, -o));
            }
        }
        // 扫描区间端点，同状态重叠只计一次，健康与断网冲突的部分保持未知。
        var result = new List<CoverageInterval>();
        var at = start;
        var healthy = 0;
        var offline = 0;
        foreach (var change in changes.GroupBy(c => c.At).OrderBy(g => g.Key))
        {
            if (change.Key > at && (healthy > 0 ^ offline > 0))
            {
                var state = healthy > 0 ? ObservationState.Healthy : ObservationState.Offline;
                if (result.Count > 0 && result[^1].End == at && result[^1].State == state)
                    result[^1] = result[^1] with { End = change.Key };
                else result.Add(new(at, change.Key, state));
            }
            healthy += change.Sum(c => c.Healthy);
            offline += change.Sum(c => c.Offline);
            at = change.Key;
        }
        return result;
    }

    public static QualityTrendSummary SummarizeQualityTrend(
        IReadOnlyList<QualityBaselineSample> samples,
        int maxPoints = 60)
    {
        if (samples.Count == 0)
        {
            return new QualityTrendSummary(0, null, null, null, []);
        }

        var httpsLatencies = samples
            .Where(s => s.HttpsAvgMs is { } ms && double.IsFinite(ms) && ms >= 0)
            .Select(s => s.HttpsAvgMs!.Value)
            .OrderBy(v => v)
            .ToList();

        var signals = samples
            .Where(s => s.SignalPercent is { } sig and >= 0 and <= 100)
            .Select(s => (double)s.SignalPercent!.Value)
            .ToList();

        var p50 = Percentile(httpsLatencies, 0.50);
        var p95 = Percentile(httpsLatencies, 0.95);
        double? avgSignal = signals.Count > 0 ? Math.Round(signals.Average(), 0) : null;

        var cap = Math.Clamp(maxPoints, 10, 200);
        var recent = samples.Count <= cap
            ? samples.ToList()
            : samples.Skip(samples.Count - cap).ToList();

        var points = recent
            .Select(s => new QualityTrendPoint(s.Timestamp, s.HttpsAvgMs, s.DnsAvgMs, s.GatewayAvgMs, s.SignalPercent, s.Ssid, s.Ok))
            .ToList();

        return new QualityTrendSummary(
            samples.Count,
            p50 is { } p50Val ? Math.Round(p50Val, 1) : null,
            p95 is { } p95Val ? Math.Round(p95Val, 1) : null,
            avgSignal,
            points);
    }

    private static double? Percentile(List<double> sorted, double quantile)
    {
        if (sorted.Count == 0)
        {
            return null;
        }
        if (sorted.Count == 1)
        {
            return sorted[0];
        }

        var index = quantile * (sorted.Count - 1);
        var lower = (int)Math.Floor(index);
        var upper = (int)Math.Ceiling(index);
        if (lower == upper)
        {
            return sorted[lower];
        }
        var fraction = index - lower;
        return sorted[lower] + (sorted[upper] - sorted[lower]) * fraction;
    }
}
