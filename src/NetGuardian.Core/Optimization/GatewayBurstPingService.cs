using System.Diagnostics;
using System.Net.NetworkInformation;

namespace NetGuardian.Core.Optimization;

public sealed record BurstPingOptions(int Count = 40, int IntervalMs = 100, int TimeoutMs = 1000);

public sealed record BurstPingSample(int Sequence, TimeSpan Elapsed, double? RttMs);

public enum BurstPingRating { Excellent, Good, Degraded, Poor }

public sealed record BurstPingResult(string Target, DateTimeOffset SampledAt, int Sent, int Received, double PacketLossPercent,
    double? MinMs, double? AvgMs, double? P95Ms, double? MaxMs, double? StdDevMs, int SpikesOver20Ms, int SpikesOver50Ms,
    bool SuspectedPeriodicSpikes, double? EstimatedSpikePeriodSeconds, BurstPingRating Rating, IReadOnlyList<BurstPingSample> Samples);

public interface IGatewayBurstPingService
{
    Task<BurstPingResult> SampleAsync(string target, BurstPingOptions? options = null, IProgress<BurstPingSample>? progress = null,
        CancellationToken cancellationToken = default);
}

public sealed class GatewayBurstPingService : IGatewayBurstPingService
{
    private readonly Func<string, int, CancellationToken, Task<double?>> _probe;

    public GatewayBurstPingService(Func<string, int, CancellationToken, Task<double?>>? probe = null)
    {
        _probe = probe ?? PingOnceAsync;
    }

    public async Task<BurstPingResult> SampleAsync(string target, BurstPingOptions? options = null,
        IProgress<BurstPingSample>? progress = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        options ??= new();
        if (options.Count <= 0 || options.IntervalMs <= 0 || options.TimeoutMs <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "采样次数、采样间隔和超时必须为正数。");

        var sampledAt = DateTimeOffset.UtcNow;
        var clock = Stopwatch.StartNew();
        var pending = new List<Task<BurstPingSample>>(options.Count);
        try
        {
            for (var index = 0; index < options.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // 等待下一次发送，独立收集回复，个别包超时不会中断后续发送节奏。
                if (index > 0) await Task.Delay(options.IntervalMs, cancellationToken).ConfigureAwait(false);
                pending.Add(CollectAsync(target, index + 1, clock.Elapsed, options.TimeoutMs, progress, cancellationToken));
            }
        }
        catch (OperationCanceledException)
        {
            Task completion = Task.WhenAll(pending);
            await completion.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw;
        }

        var samples = await Task.WhenAll(pending).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return Summarize(target, sampledAt, samples);
    }

    private async Task<BurstPingSample> CollectAsync(string target, int sequence, TimeSpan sentAt, int timeoutMs,
        IProgress<BurstPingSample>? progress, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(timeoutMs);
        double? rtt = null;
        try
        {
            rtt = await _probe(target, timeoutMs, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested) { }
        catch (Exception exception) when (exception is PingException or TimeoutException) { }

        cancellationToken.ThrowIfCancellationRequested();
        var sample = new BurstPingSample(sequence, sentAt, rtt is >= 0 && double.IsFinite(rtt.Value) ? rtt : null);
        progress?.Report(sample);
        return sample;
    }

    private static async Task<double?> PingOnceAsync(string target, int timeoutMs, CancellationToken cancellationToken)
    {
        using var ping = new Ping();
        var reply = await ping.SendPingAsync(target, TimeSpan.FromMilliseconds(timeoutMs), cancellationToken: cancellationToken).ConfigureAwait(false);
        return reply.Status == IPStatus.Success ? reply.RoundtripTime : null;
    }

    internal static BurstPingResult Summarize(string target, DateTimeOffset sampledAt, IReadOnlyList<BurstPingSample> samples)
    {
        var values = samples.Where(sample => sample.RttMs.HasValue).Select(sample => sample.RttMs!.Value).Order().ToArray();
        var loss = samples.Count == 0 ? 0 : 100d * (samples.Count - values.Length) / samples.Count;
        if (values.Length == 0)
            return new(target, sampledAt, samples.Count, 0, loss, null, null, null, null, null, 0, 0, false, null, BurstPingRating.Poor, samples);

        var average = values.Average();
        var p95 = values[(int)Math.Ceiling(0.95 * values.Length) - 1];
        var deviation = StandardDeviation(values, average);
        var median = (values[(values.Length - 1) / 2] + values[values.Length / 2]) / 2;
        var threshold = Math.Max(25, median * 3);
        var period = FindSpikePeriod(samples.Where(sample => sample.RttMs >= threshold).Select(sample => sample.Elapsed));
        var rating = loss >= 10 || p95 >= 100 ? BurstPingRating.Poor
            : loss > 0 || p95 >= 25 || deviation >= 10 || period.HasValue ? BurstPingRating.Degraded
            : p95 <= 5 && deviation <= 2 ? BurstPingRating.Excellent : BurstPingRating.Good;
        return new(target, sampledAt, samples.Count, values.Length, loss, values[0], average, p95, values[^1], deviation,
            values.Count(value => value > 20), values.Count(value => value > 50), period.HasValue, period, rating, samples);
    }

    private static double? FindSpikePeriod(IEnumerable<TimeSpan> spikeTimes)
    {
        var times = spikeTimes.Order().ToArray();
        if (times.Length < 3) return null;
        var intervals = times.Skip(1).Zip(times, (next, previous) => (next - previous).TotalSeconds).ToArray();
        var period = intervals.Average();
        return intervals.All(interval => interval is >= 0.2 and <= 5) &&
            StandardDeviation(intervals, period) / period <= 0.35 ? period : null;
    }

    private static double StandardDeviation(IEnumerable<double> values, double mean) =>
        Math.Sqrt(values.Average(value => (value - mean) * (value - mean)));
}
