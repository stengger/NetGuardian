using NetGuardian.Core.Models;
using NetGuardian.Core.Optimization;
using NetGuardian.Core.Wifi;
using Xunit;

namespace NetGuardian.Tests.Optimization;

public sealed class RoamingStabilityMonitorTests
{
    private const string FirstBssid = "AA:BB:CC:DD:EE:01";
    private const string SecondBssid = "AA:BB:CC:DD:EE:02";

    [Fact]
    public async Task 稳定连接统计真实信号()
    {
        var monitor = CreateMonitor(index => Sample(rssi: index % 2 == 0 ? -64 : -56));

        var summary = await monitor.MonitorAsync();

        Assert.Equal(RoamingStabilityRating.Stable, summary.Rating);
        Assert.Equal(60, summary.SampleCount);
        Assert.Equal("主网", summary.PrimarySsid);
        Assert.Empty(summary.Events);
        Assert.Equal(-64, summary.MinRssiDbm);
        Assert.Equal(-56, summary.MaxRssiDbm);
        Assert.Equal(-60, summary.AvgRssiDbm);
        Assert.Equal(8, summary.RssiSwingDb);
    }

    [Fact]
    public async Task 两分钟内同时发生十二次BSSID和频段变化()
    {
        var monitor = CreateMonitor(index => Math.Min(index, 12) % 2 == 0
            ? Sample()
            : Sample(bssid: SecondBssid, band: "2.4 GHz", channel: 6));

        var summary = await monitor.MonitorAsync();

        Assert.Equal(TimeSpan.FromMinutes(2), summary.ObservedDuration);
        Assert.Equal(12, summary.BssidSwitchCount);
        Assert.Equal(12, summary.BandSwitchCount);
        Assert.Equal(0, summary.ChannelChangeCount);
        Assert.Equal(6, summary.SwitchesPerMinute);
        Assert.Equal(RoamingStabilityRating.FrequentRoaming, summary.Rating);
        Assert.Equal(12, summary.Events.Count(item => item.Kind == RoamingTransitionKind.BandSwitch));
        Assert.Equal(12, summary.Events.Count(item => item.Kind == RoamingTransitionKind.BssidSwitch));
        Assert.Contains(summary.Recommendations, item => item.Message.Zh.Contains("拆分双频") &&
            item.Message.En.Contains("2.4 GHz"));
        Assert.Contains(summary.Recommendations, item => item.Message.Zh.Contains("漫游主动性") &&
            item.Message.En.Contains("5 GHz"));
    }

    [Fact]
    public async Task 断开和重连不会误报成漫游()
    {
        var monitor = CreateMonitor(index => index switch
        {
            0 => Sample(),
            1 or 2 => new(default, default, false, null, null, null, null, null, null),
            3 => Sample(bssid: SecondBssid, channel: 36),
            _ => Sample(bssid: SecondBssid, channel: 44)
        });

        var summary = await monitor.MonitorAsync(new(10, 500));

        Assert.Equal(RoamingStabilityRating.UnstableConnection, summary.Rating);
        Assert.Equal(1, summary.DisconnectCount);
        Assert.Equal(0, summary.BssidSwitchCount);
        Assert.Equal(1, summary.ChannelChangeCount);
        Assert.Equal(new[] { RoamingTransitionKind.Disconnected, RoamingTransitionKind.Reconnected,
            RoamingTransitionKind.ChannelChange }, summary.Events.Select(item => item.Kind));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 提前停止返回样本而取消抛出异常(bool cancel)
    {
        using var source = new CancellationTokenSource();
        var monitor = CreateMonitor(_ => Sample());
        var progress = new InlineProgress(update =>
        {
            if (update.SamplesCollected == 3) source.Cancel();
        });

        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                monitor.MonitorAsync(progress: progress, cancellationToken: source.Token));
        else
            Assert.Equal(3, (await monitor.MonitorAsync(progress: progress, stopEarlyToken: source.Token)).SampleCount);
    }

    [Fact]
    public async Task 开始即停止时返回空摘要()
    {
        var monitor = CreateMonitor(_ => throw new InvalidOperationException("停止后无需采样。"));

        var summary = await monitor.MonitorAsync(stopEarlyToken: new CancellationToken(canceled: true));

        Assert.Equal(0, summary.SampleCount);
        Assert.Null(summary.MinRssiDbm);
        Assert.Null(summary.MaxRssiDbm);
        Assert.Null(summary.AvgRssiDbm);
        Assert.Empty(summary.Events);
        Assert.DoesNotContain(summary.Recommendations, item => item.Severity == OptimizationSeverity.Good);
    }

    [Theory]
    [InlineData(9, 2000, "DurationSeconds")]
    [InlineData(601, 2000, "DurationSeconds")]
    [InlineData(120, 499, "SampleIntervalMs")]
    [InlineData(120, 10001, "SampleIntervalMs")]
    public async Task 无效监测参数在采样前拒绝(int duration, int interval, string parameter)
    {
        var monitor = CreateMonitor(_ => throw new InvalidOperationException("无效参数无需采样。"));

        var exception = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => monitor.MonitorAsync(new(duration, interval)));
        Assert.Equal(parameter, exception.ParamName);
    }

    [Fact]
    public async Task 默认采样只查询缓存且没有匹配时保留未知RSSI()
    {
        var wifi = new StubWifi();
        var monitor = new RoamingStabilityMonitor(wifi, wifi, new SamplingClock());

        var summary = await monitor.MonitorAsync(new(10, 500));

        Assert.Equal(-61, summary.Samples[0].RssiDbm);
        Assert.Null(summary.Samples[1].RssiDbm);
        Assert.Equal(80, summary.Samples[1].SignalPercent);
        Assert.False(summary.Samples[2].Connected);
        Assert.DoesNotContain(true, wifi.ScanFlags);
        Assert.Equal(2, wifi.ScanFlags.Count);
    }

    [Fact]
    public async Task 漫游快照兼容旧JSON且支持双语脱敏报告()
    {
        using var directory = new TemporaryDirectory();
        var store = new OptimizationComparisonStore(Path.Combine(directory.Path, "optimization-snapshots.json"));
        File.WriteAllText(store.Path, """{"baseline":{"sampledAt":"1970-01-01T00:00:00Z"}}""");
        var oldSnapshot = store.Load();
        Assert.NotNull(oldSnapshot.Baseline);
        Assert.Null(oldSnapshot.LatestRoaming);
        var summary = await CreateMonitor(index => index == 0 ? Sample() : Sample(bssid: SecondBssid))
            .MonitorAsync(new(10, 500));
        store.Save(oldSnapshot with { LatestRoaming = summary });
        var loaded = store.Load().LatestRoaming!;
        Assert.Equal(summary.Samples, loaded.Samples);
        Assert.Equal(summary.Events, loaded.Events);

        var chinese = OptimizationReportFormatter.FormatRoamingSummary(loaded);
        Assert.Contains("漫游", chinese);
        Assert.Contains("AA:BB:CC:XX:XX:XX", chinese);
        Assert.DoesNotContain(FirstBssid, chinese);
        Assert.DoesNotContain(SecondBssid, chinese);
        var english = OptimizationReportFormatter.FormatRoamingSummary(loaded, new(English: true, HideBssidSuffix: false));
        Assert.Contains("Roaming", english);
        Assert.Contains(FirstBssid, english);
    }

    private static RoamingStabilityMonitor CreateMonitor(Func<int, RoamingSample> sampleAt)
    {
        var index = 0;
        return new(_ => Task.FromResult<RoamingSample?>(sampleAt(index++)), new SamplingClock());
    }

    private static RoamingSample Sample(string bssid = FirstBssid, string band = "5 GHz", int channel = 36, int rssi = -60) =>
        new(default, default, true, "主网", bssid, band, channel, rssi, 80);

    private sealed class InlineProgress(Action<RoamingMonitorProgress> report) : IProgress<RoamingMonitorProgress>
    {
        public void Report(RoamingMonitorProgress value) => report(value);
    }

    private sealed class SamplingClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(GetTimestamp());

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            // 采样间隔主动推进虚拟时钟，监测总期限不会单独跳过所有采样。
            if (dueTime >= TimeSpan.FromSeconds(10))
                return new Timer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            return new Timer(_ =>
            {
                Interlocked.Add(ref _ticks, dueTime.Ticks);
                callback(state);
            }, null, TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }

    private sealed class StubWifi : IWifiClient, IWifiBssScanner
    {
        private int _samples;
        public List<bool> ScanFlags { get; } = [];
        public Task<WifiConnectionInfo> GetConnectionInfoAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(_samples++ < 2
                ? new WifiConnectionInfo(true, true, "主网", SignalPercent: 80, Bssid: FirstBssid)
                : new WifiConnectionInfo(true, false));

        public Task<IReadOnlyList<WifiBssEntry>> ScanBssListAsync(bool triggerFreshScan = true, CancellationToken cancellationToken = default)
        {
            ScanFlags.Add(triggerFreshScan);
            return Task.FromResult<IReadOnlyList<WifiBssEntry>>(
                [ChannelSpectrumAnalyzerTests.Entry("主网", ScanFlags.Count == 1 ? FirstBssid.ToLowerInvariant() : SecondBssid,
                    "5 GHz", 36, -61, 36, 48, 80)]);
        }

        public Task<IReadOnlyList<WifiNetwork>> ScanAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string?> GetCurrentSsidAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<WifiAdapterDiagnostics> GetAdapterDiagnosticsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> GetProfileNamesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> TryEnableWifiAdapterAsync(string? adapterName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string?> GetSavedPasswordAsync(string ssid, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<WifiSavedProfileHandle?> SaveTemporaryProfileAsync(string profileName, string ssid, string? password, string authentication, Guid? preferredInterfaceGuid = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<WifiSavedProfileHandle?> SaveFinalProfileAsync(string profileName, string ssid, string? password, string authentication, bool automatic, bool allowOverwrite, Guid? preferredInterfaceGuid = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> ConnectAsync(string ssid, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> ConnectProfileAsync(string profileName, string ssid, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<WifiProfileDeleteResult> DeleteExactProfileAsync(WifiSavedProfileHandle handle, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> DisconnectAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("NetGuardian-roaming-").FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
