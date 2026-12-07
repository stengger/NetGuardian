using System;
using System.Linq;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Optimization;
using Xunit;

namespace NetGuardian.App.Tests;

public sealed class OptimizationChartTests
{
    [Fact]
    public void 延迟图容纳空数据和全丢包()
    {
        var empty = OptimizationChartPresenter.BuildLatency(null, []);
        Assert.Equal(10, empty.MaximumMs);
        Assert.Empty(empty.Current.Segments);
        var loss = OptimizationChartPresenter.BuildLatency(null, [Sample(1, null), Sample(2, null)]);
        Assert.Equal(2, loss.Current.Losses.Count);
        Assert.Empty(loss.Current.Segments);
        Assert.Null(loss.Current.Peak);
    }

    [Fact]
    public void 前后曲线使用同一坐标且丢包打断折线()
    {
        var chart = OptimizationChartPresenter.BuildLatency(
            [Sample(1, 3), Sample(2, 75), Sample(3, 2)],
            [Sample(1, 2), Sample(2, null), Sample(3, 4)]);
        Assert.Equal(100, chart.MaximumMs);
        Assert.Equal(3, chart.SampleCount);
        Assert.Equal(75, chart.Baseline.Peak!.RttMs);
        Assert.Equal(4, chart.Current.Peak!.RttMs);
        Assert.Equal(2, chart.Current.Segments.Count);
    }

    [Fact]
    public void 频谱限制在频段边界且保留断点()
    {
        var low = Assert.Single(OptimizationChartPresenter.SpectrumIntervals("2.4 GHz", 1, 1));
        var high = Assert.Single(OptimizationChartPresenter.SpectrumIntervals("2.4 GHz", 13, 13));
        Assert.Equal(0, low.Left);
        Assert.Equal(1, high.Right, 9);
        var split = OptimizationChartPresenter.SpectrumIntervals("5 GHz", 60, 153);
        Assert.Equal(2, split.Count);
        Assert.True(split[0].Right < split[1].Left);
        Assert.Empty(OptimizationChartPresenter.SpectrumIntervals("5 GHz", 100, 112));
    }

    [Fact]
    public void 比较显示方向并区分退化和零基线()
    {
        var localizer = new Localizer();
        var better = OptimizationChartPresenter.FormatChange(new(OptimizationMetric.GatewayAvgMs, 22.62, 2.77, -19.85, -87.8), localizer);
        Assert.Contains("↓ 87.8%", better.Text);
        Assert.Equal("StatusHealthyBrush", better.Brush);
        var worse = OptimizationChartPresenter.FormatChange(new(OptimizationMetric.PacketLossPercent, 0, 4, 4, null), localizer);
        Assert.Contains("百分点", worse.Text);
        Assert.Equal("StatusDangerBrush", worse.Brush);
    }

    [Fact]
    public void 漫游图没有真实信号时不绘制信号百分比()
    {
        var empty = OptimizationChartPresenter.BuildRoaming(null);
        Assert.Empty(empty.Segments);
        Assert.Empty(empty.Markers);
        var summary = RoamingResult([RoamingReading(0, null)], []);
        Assert.Empty(OptimizationChartPresenter.BuildRoaming(summary).Segments);
    }

    [Fact]
    public void 漫游图按实际秒数标记切换与断联并保留断点()
    {
        var summary = RoamingResult(
            [RoamingReading(0, -70), RoamingReading(3, -50), RoamingReading(5, null), RoamingReading(7, -65)],
            [RoamingEvent(3, RoamingTransitionKind.BssidSwitch), RoamingEvent(3, RoamingTransitionKind.BandSwitch),
                RoamingEvent(5, RoamingTransitionKind.Disconnected), RoamingEvent(7, RoamingTransitionKind.Reconnected)]);
        var chart = OptimizationChartPresenter.BuildRoaming(summary);
        Assert.Equal(2, chart.Segments.Count);
        Assert.Equal(0.3, chart.Segments[0][1].X, 9);
        Assert.True(chart.Segments[0][1].Y < chart.Segments[0][0].Y);
        Assert.Equal(0.7, Assert.Single(chart.Segments[1]).X, 9);
        Assert.Equal(new[] { RoamingTransitionKind.BssidSwitch, RoamingTransitionKind.BandSwitch, RoamingTransitionKind.Disconnected },
            chart.Markers.Select(marker => marker.Kind));
        Assert.Equal(0.5, chart.Markers[2].X, 9);
    }

    internal static RoamingStabilitySummary RoamingResult(RoamingSample[] samples, RoamingTransitionEvent[] events) =>
        new(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddSeconds(10), TimeSpan.FromSeconds(10), "家庭", samples.Length,
            1, 1, 0, 1, -70, -50, -60, 20, 6, RoamingStabilityRating.UnstableConnection, events, samples,
            [new(OptimizationSeverity.Warning, OptimizationCategory.LocalAction, new("检查覆盖。", "Check coverage."))]);

    internal static RoamingSample RoamingReading(int seconds, int? dbm) => new(DateTimeOffset.UnixEpoch.AddSeconds(seconds),
        TimeSpan.FromSeconds(seconds), true, "家庭", "00:11:22:33:44:55", "5 GHz", 36, dbm, 80);

    internal static RoamingTransitionEvent RoamingEvent(int seconds, RoamingTransitionKind kind) =>
        new(DateTimeOffset.UnixEpoch.AddSeconds(seconds), TimeSpan.FromSeconds(seconds), kind,
            "00:11:22:33:44:55", "00:11:22:33:44:66", "2.4 GHz", "5 GHz", 6, 36, -70, -50);

    private static BurstPingSample Sample(int sequence, double? value) => new(sequence, TimeSpan.FromMilliseconds(sequence * 100), value);
}
