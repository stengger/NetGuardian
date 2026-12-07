using NetGuardian.Core.Wifi;

namespace NetGuardian.Core.Optimization;

public sealed record RoamingMonitorOptions(int DurationSeconds = 120, int SampleIntervalMs = 2000);

public enum RoamingTransitionKind { BssidSwitch, BandSwitch, ChannelChange, Disconnected, Reconnected }

public sealed record RoamingSample(DateTimeOffset Timestamp, TimeSpan Elapsed, bool Connected, string? Ssid,
    string? Bssid, string? Band, int? Channel, int? RssiDbm, int? SignalPercent);

public sealed record RoamingTransitionEvent(DateTimeOffset Timestamp, TimeSpan Elapsed, RoamingTransitionKind Kind,
    string? FromBssid, string? ToBssid, string? FromBand, string? ToBand, int? FromChannel, int? ToChannel,
    int? FromRssiDbm, int? ToRssiDbm);

public sealed record RoamingMonitorProgress(int SamplesCollected, TimeSpan Elapsed, TimeSpan TargetDuration,
    int BssidSwitchCount, int BandSwitchCount, int DisconnectCount, RoamingSample LatestSample);

public enum RoamingStabilityRating { Stable, ModerateFluctuation, FrequentRoaming, UnstableConnection }

public sealed record RoamingStabilitySummary(DateTimeOffset StartedAt, DateTimeOffset CompletedAt, TimeSpan ObservedDuration,
    string? PrimarySsid, int SampleCount, int BssidSwitchCount, int BandSwitchCount, int ChannelChangeCount, int DisconnectCount,
    int? MinRssiDbm, int? MaxRssiDbm, double? AvgRssiDbm, int? RssiSwingDb, double SwitchesPerMinute, RoamingStabilityRating Rating,
    IReadOnlyList<RoamingTransitionEvent> Events, IReadOnlyList<RoamingSample> Samples,
    IReadOnlyList<OptimizationRecommendation> Recommendations);

public interface IRoamingStabilityMonitor
{
    Task<RoamingStabilitySummary> MonitorAsync(RoamingMonitorOptions? options = null,
        IProgress<RoamingMonitorProgress>? progress = null, CancellationToken stopEarlyToken = default,
        CancellationToken cancellationToken = default);
}

public sealed class RoamingStabilityMonitor : IRoamingStabilityMonitor
{
    private readonly Func<CancellationToken, Task<RoamingSample?>> _sample;
    private readonly TimeProvider _time;

    public RoamingStabilityMonitor(IWifiClient wifiClient, IWifiBssScanner bssScanner, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(wifiClient);
        ArgumentNullException.ThrowIfNull(bssScanner);
        _sample = token => SampleConnectionAsync(wifiClient, bssScanner, token);
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>委托返回 null 表示无法读取连接状态。监测器统一记录采样时刻。</summary>
    public RoamingStabilityMonitor(Func<CancellationToken, Task<RoamingSample?>> sample, TimeProvider? timeProvider = null)
    {
        _sample = sample ?? throw new ArgumentNullException(nameof(sample));
        _time = timeProvider ?? TimeProvider.System;
    }

    public async Task<RoamingStabilitySummary> MonitorAsync(RoamingMonitorOptions? options = null,
        IProgress<RoamingMonitorProgress>? progress = null, CancellationToken stopEarlyToken = default,
        CancellationToken cancellationToken = default)
    {
        options ??= new();
        if (options.DurationSeconds is < 10 or > 600)
            throw new ArgumentOutOfRangeException(nameof(options.DurationSeconds), "监测时长应为 10～600 秒。");
        if (options.SampleIntervalMs is < 500 or > 10000)
            throw new ArgumentOutOfRangeException(nameof(options.SampleIntervalMs), "采样间隔应为 500～10000 毫秒。");
        cancellationToken.ThrowIfCancellationRequested();

        var startedAt = _time.GetUtcNow();
        var start = _time.GetTimestamp();
        var duration = TimeSpan.FromSeconds(options.DurationSeconds);
        var interval = TimeSpan.FromMilliseconds(options.SampleIntervalMs);
        var samples = new List<RoamingSample>();
        var events = new List<RoamingTransitionEvent>();
        RoamingSample? previous = null;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(stopEarlyToken, cancellationToken);
        using var deadline = new CancellationTokenSource(duration, _time);
        using var sampling = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, deadline.Token);

        try
        {
            while (_time.GetElapsedTime(start) < duration)
            {
                stop.Token.ThrowIfCancellationRequested();
                var elapsed = _time.GetElapsedTime(start);
                var timestamp = _time.GetUtcNow();
                if (await _sample(sampling.Token).ConfigureAwait(false) is { } reading)
                {
                    var sample = reading with { Timestamp = timestamp, Elapsed = elapsed };
                    if (previous is not null)
                        RecordTransitions(previous, sample, events);
                    samples.Add(sample);
                    progress?.Report(new(samples.Count, elapsed, duration, Count(events, RoamingTransitionKind.BssidSwitch),
                        Count(events, RoamingTransitionKind.BandSwitch), Count(events, RoamingTransitionKind.Disconnected), sample));
                    previous = sample;
                }
                else
                {
                    // 读取失败时无法判断间隔内发生了什么。
                    previous = null;
                }

                var next = elapsed + interval < duration ? elapsed + interval : duration;
                var remaining = next - _time.GetElapsedTime(start);
                if (remaining > TimeSpan.Zero)
                    await Task.Delay(remaining, _time, stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stopEarlyToken.IsCancellationRequested || deadline.IsCancellationRequested)
        {
            // 保留提前停止或正常到期前已完成的样本。
        }

        cancellationToken.ThrowIfCancellationRequested();
        return Summarize(startedAt, _time.GetUtcNow(), _time.GetElapsedTime(start), samples, events);
    }

    private static async Task<RoamingSample?> SampleConnectionAsync(IWifiClient wifiClient, IWifiBssScanner bssScanner,
        CancellationToken cancellationToken)
    {
        var connection = await wifiClient.GetConnectionInfoAsync(cancellationToken).ConfigureAwait(false);
        if (!connection.ReadSucceeded) return null;
        if (!connection.Connected) return new(default, default, false, null, null, null, null, null, null);

        int? rssi = null;
        if (!string.IsNullOrWhiteSpace(connection.Bssid))
        {
            // 仅读取缓存，避免扫描扰动监测中的无线连接。
            var entries = await bssScanner.ScanBssListAsync(triggerFreshScan: false, cancellationToken).ConfigureAwait(false);
            var match = entries.Where(entry => SameBssid(entry.Bssid, connection.Bssid))
                .OrderByDescending(entry => entry.IsCurrentConnection)
                .ThenByDescending(entry => entry.PrimaryChannel == connection.Channel)
                .FirstOrDefault();
            rssi = match?.RssiDbm;
        }

        return new(default, default, true, connection.Ssid, connection.Bssid, connection.Band,
            connection.Channel, rssi, connection.SignalPercent);
    }

    private static void RecordTransitions(RoamingSample previous, RoamingSample current, List<RoamingTransitionEvent> events)
    {
        void Record(RoamingTransitionKind kind) => events.Add(new(current.Timestamp, current.Elapsed, kind,
            previous.Bssid, current.Bssid, previous.Band, current.Band, previous.Channel, current.Channel,
            previous.RssiDbm, current.RssiDbm));

        if (previous.Connected != current.Connected)
        {
            Record(current.Connected ? RoamingTransitionKind.Reconnected : RoamingTransitionKind.Disconnected);
            return;
        }
        if (!current.Connected) return;

        if (!string.IsNullOrWhiteSpace(previous.Band) && !string.IsNullOrWhiteSpace(current.Band) &&
            !string.Equals(previous.Band, current.Band, StringComparison.OrdinalIgnoreCase))
            Record(RoamingTransitionKind.BandSwitch);

        if (string.IsNullOrWhiteSpace(previous.Bssid) || string.IsNullOrWhiteSpace(current.Bssid)) return;
        if (!SameBssid(previous.Bssid, current.Bssid))
            Record(RoamingTransitionKind.BssidSwitch);
        else if (previous.Channel is > 0 && current.Channel is > 0 && previous.Channel != current.Channel)
            Record(RoamingTransitionKind.ChannelChange);
    }

    private static bool SameBssid(string left, string right) =>
        string.Equals(left.Replace('-', ':'), right.Replace('-', ':'), StringComparison.OrdinalIgnoreCase);

    private static int Count(List<RoamingTransitionEvent> events, RoamingTransitionKind kind) =>
        events.Count(item => item.Kind == kind);

    private static RoamingStabilitySummary Summarize(DateTimeOffset startedAt, DateTimeOffset completedAt, TimeSpan elapsed,
        List<RoamingSample> samples, List<RoamingTransitionEvent> events)
    {
        var connected = samples.Where(sample => sample.Connected).ToArray();
        var ssid = connected.Where(sample => !string.IsNullOrWhiteSpace(sample.Ssid))
            .GroupBy(sample => sample.Ssid).MaxBy(group => group.Count())?.Key;
        var rssi = connected.Select(sample => sample.RssiDbm).ToArray();
        var min = rssi.Min();
        var max = rssi.Max();
        var swing = max - min;
        var bssidSwitches = Count(events, RoamingTransitionKind.BssidSwitch);
        var bandSwitches = Count(events, RoamingTransitionKind.BandSwitch);
        var disconnects = Count(events, RoamingTransitionKind.Disconnected);
        // 同一次采样中的 BSSID 和频段切换只计一次速率。
        var switches = events.Where(item => item.Kind is RoamingTransitionKind.BssidSwitch or RoamingTransitionKind.BandSwitch)
            .Select(item => item.Elapsed).Distinct().Count();
        var switchesPerMinute = elapsed > TimeSpan.Zero ? switches / elapsed.TotalMinutes : 0;
        var rating = disconnects > 0 ? RoamingStabilityRating.UnstableConnection
            : bandSwitches > 0 || switchesPerMinute >= 1.5 || bssidSwitches >= 3 ? RoamingStabilityRating.FrequentRoaming
            : bssidSwitches > 0 || swing >= 15 ? RoamingStabilityRating.ModerateFluctuation
            : RoamingStabilityRating.Stable;

        return new(startedAt, completedAt, elapsed, ssid, samples.Count, bssidSwitches, bandSwitches,
            Count(events, RoamingTransitionKind.ChannelChange), disconnects, min, max, rssi.Average(), swing, switchesPerMinute,
            rating, events.AsReadOnly(), samples.AsReadOnly(), Recommend(rating, connected.Length));
    }

    private static IReadOnlyList<OptimizationRecommendation> Recommend(RoamingStabilityRating rating, int connectedSamples) =>
        rating switch
        {
            RoamingStabilityRating.UnstableConnection =>
            [
                new(OptimizationSeverity.Warning, OptimizationCategory.LocalAction,
                    new("监测期间出现断联。请检查无线信号覆盖、网卡驱动与节能设置。",
                        "Wi-Fi disconnected during monitoring. Check signal coverage, the adapter driver and power-saving settings."))
            ],
            RoamingStabilityRating.FrequentRoaming =>
            [
                new(OptimizationSeverity.Warning, OptimizationCategory.RouterGuidance,
                    new("若路由器启用了双频合一，可尝试拆分双频，为 2.4 GHz 和 5 GHz 分别设置网络名称。",
                        "If band steering is enabled, try using separate network names for 2.4 GHz and 5 GHz.")),
                new(OptimizationSeverity.Warning, OptimizationCategory.LocalAction,
                    new("可尝试调低网卡的漫游主动性，并在 5 GHz 覆盖良好时将其设为首选频段。",
                        "Try lowering adapter roaming aggressiveness and prefer 5 GHz where coverage is good."))
            ],
            RoamingStabilityRating.ModerateFluctuation =>
            [
                new(OptimizationSeverity.Info, OptimizationCategory.LocalAction,
                    new("监测到接入点切换或信号波动，可在常用位置复测无线信号。",
                        "Access-point changes or signal fluctuations were observed. Repeat monitoring at your usual location."))
            ],
            _ when connectedSamples == 0 =>
            [
                new(OptimizationSeverity.Info, OptimizationCategory.LocalAction,
                    new("没有采集到已连接样本，请连接 Wi-Fi 后重新监测。",
                        "No connected samples were collected. Connect to Wi-Fi and repeat the measurement."))
            ],
            _ =>
            [
                new(OptimizationSeverity.Good, OptimizationCategory.LocalAction,
                    new("监测期间无线连接稳定，健康状况良好。", "The Wi-Fi connection was stable during monitoring."))
            ]
        };
}
