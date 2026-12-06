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

    private static BurstPingSample Sample(int sequence, double? value) => new(sequence, TimeSpan.FromMilliseconds(sequence * 100), value);
}
