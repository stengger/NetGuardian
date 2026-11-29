using NetGuardian.Core.Logging;
using NetGuardian.Core.Models;
using Xunit;

namespace NetGuardian.Tests;

public sealed class ObservationCoverageTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
    private static NetworkObservation Point(string id, int seconds, ObservationState state = ObservationState.Healthy, string session = "one", int budget = 180)
        => new(id, session, Now.AddSeconds(seconds), state, budget);
    private static NetworkSlaSummary Summary(params NetworkObservation[] points) => NetworkObservabilityAnalyzer.ComputeSla([], 1, Now, points);

    [Fact]
    public void 没有观测或只有单点不能声称百分百可用()
    {
        var empty = NetworkObservabilityAnalyzer.ComputeSla([], 7, Now);
        Assert.Null(empty.AvailabilityPercent);
        Assert.Equal(0, empty.CoveragePercent);
        Assert.Equal(7 * 86400, empty.UnknownSeconds);
        Assert.Null(Summary(Point("one", -30)).AvailabilityPercent);
    }

    [Theory]
    [InlineData(ObservationState.Healthy, 100)]
    [InlineData(ObservationState.Offline, 0)]
    public void 同会话连续观测只计算两点之间的有效时段(ObservationState state, double availability)
    {
        var result = Summary(Point("a", -60, state), Point("b", -30, state));
        Assert.Equal(availability, result.AvailabilityPercent);
        Assert.Equal(30, result.ObservedSeconds);
        Assert.Equal(86400 - 30, result.UnknownSeconds);
        Assert.Equal(30.0 / 86400 * 100, result.CoveragePercent, 8);
    }

    [Fact]
    public void 状态转换跨会话边界超时及保守预算均不填补缺口()
    {
        Assert.Null(Summary(Point("a", -60), Point("b", -30, ObservationState.Offline)).AvailabilityPercent);
        Assert.Null(Summary(Point("a", -60), Point("b", -30, session: "two")).AvailabilityPercent);
        Assert.Null(Summary(Point("a", -60), Point("x", -45, ObservationState.Boundary), Point("b", -30)).AvailabilityPercent);
        Assert.Null(Summary(Point("a", -600), Point("b", -30)).AvailabilityPercent);
        Assert.Null(Summary(Point("a", -60, budget: 20), Point("b", -30)).AvailabilityPercent);
        Assert.Null(Summary(Point("a", -60, ObservationState.Unknown), Point("b", -30, ObservationState.Unknown)).AvailabilityPercent);
    }

    [Fact]
    public void 重叠同状态求并集而冲突部分算未知()
    {
        var points = new[] { Point("h1", -90), Point("h2", -30), Point("o1", -60, ObservationState.Offline, "two"), Point("o2", 0, ObservationState.Offline, "two") };
        var result = Summary(points.Reverse().Concat(points).ToArray());
        Assert.Equal(50, result.AvailabilityPercent);
        Assert.Equal(60, result.ObservedSeconds);
        Assert.Equal(0.5, result.LongestOutageMinutes);
        var healthy = Summary(Point("a", -90), Point("b", -30), Point("c", -60, session: "two"), Point("d", 0, session: "two"));
        Assert.Equal(90, healthy.ObservedSeconds);
    }

    [Fact]
    public void 窗口保留之前的相邻点并裁剪未来且不外推首尾()
    {
        var points = new[] { new NetworkObservation("a", "one", Now.AddDays(-2), ObservationState.Healthy, 300000), new NetworkObservation("b", "one", Now.AddDays(1), ObservationState.Healthy, 300000) };
        Assert.Equal(86400, Summary(points).ObservedSeconds);
        Assert.Equal(100, Summary(points).CoveragePercent);
        Assert.Equal(30, Summary(Point("a", -60), Point("b", -30)).ObservedSeconds);
    }

    [Fact]
    public void 断网缺口不合并且边界同一时刻不抹掉实际探测()
    {
        var offline = Summary(Point("a", -600, ObservationState.Offline), Point("b", -570, ObservationState.Offline),
            Point("c", -60, ObservationState.Offline), Point("d", -30, ObservationState.Offline));
        Assert.Equal(60, offline.ObservedSeconds);
        Assert.Equal(0.5, offline.LongestOutageMinutes);
        var bounded = Summary(Point("begin", -60, ObservationState.Boundary), Point("a", -60),
            Point("b", -30), Point("end", -30, ObservationState.Boundary));
        Assert.Equal(30, bounded.ObservedSeconds);
        Assert.Null(Summary(Point("a", -60), Point("b", -30), Point("b", -30, ObservationState.Offline)).AvailabilityPercent);
    }

    [Fact]
    public void 恢复结果未知不当作失败且缺口不计入平均恢复时长()
    {
        var incidents = new[] {
            new IncidentSummary("one", Now.AddHours(-2), Now.AddHours(-1), "wifi", IncidentOutcome.RecoveredAfterAction, TimeSpan.FromMinutes(5), true, false, []),
            new IncidentSummary("two", Now.AddHours(-1), Now, "wifi", IncidentOutcome.CauseUnknown, TimeSpan.Zero, true, false, []) };
        var summary = NetworkObservabilityAnalyzer.ComputeSla(incidents, 1, Now);
        Assert.Null(summary.AvailabilityPercent);
        Assert.Null(summary.MttrMinutes);
        Assert.Null(summary.LongestOutageMinutes);
        Assert.Equal(1, summary.UnknownRecoveryCount);
        Assert.Equal(100, summary.RecoveryRatePercent);
    }
}
