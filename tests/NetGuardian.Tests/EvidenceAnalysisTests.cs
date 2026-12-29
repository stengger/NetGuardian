using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.Tests;

public sealed class EvidenceAnalysisTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Round = Guid.NewGuid();

    internal static JournalEntry Row(int index, long up, bool slow = false, int path = 1)
    {
        var tick = 1000L * index;
        TimedProbe Probe(int ms) => slow ? new(new(tick, tick + 750), ProbeOutcome.TimedOut, null)
            : new(new(tick, tick + ms), ProbeOutcome.Reply, ms);
        var a = Probe(12);
        var b = Probe(10);
        return new(Round, index + 1, new(new(At.AddSeconds(index), ExitKind.Ethernet, path, 2,
            a.Legacy, b.Legacy, Up: up, Down: 100)), index == 0 ? null : new(tick - 1000, tick),
            TimedProbe.Unknown, a, b, tick, At);
    }

    [Fact]
    public void 低上传结束后超时配到下一秒突发且更高上行正常被保留()
    {
        var stats = EvidenceAnalysis.Analyze([Row(0, 0, true), Row(1, 13_500_000), Row(2, 18_625_000)]);
        Assert.Equal(2, stats.Matched);
        Assert.Equal(1, stats.HighWithIssue);
        Assert.Equal(1, stats.HighWithReplies);
        Assert.Equal(1, stats.Unmatched);
        Assert.Equal(108, stats.IssuePeakMbps);
        Assert.Equal(149, stats.CounterexamplePeakMbps);
        Assert.Equal(0, stats.OtherWithIssue);
        Assert.Equal(0, stats.UniquePeerSamples);
        Assert.Equal(.5, stats.IssueRate);
    }

    [Fact]
    public void 高上传与随后超时仅相邻而未同时发生()
    {
        var stats = EvidenceAnalysis.Analyze([Row(1, 13_500_000, true), Row(2, 100)]);
        Assert.Equal(1, stats.HighNearIssue);
        Assert.Equal(0, stats.HighWithIssue);
        Assert.Equal(1, stats.OtherWithIssue);
        Assert.Equal(1, stats.Matched);
    }

    [Fact]
    public void 缺口不同出口换轮和零时长均不作精确对照()
    {
        var a = Row(1, 100, true);
        var b = Row(2, 18_625_000);
        foreach (var next in new[] { b with { Session = Guid.NewGuid() }, b with { Sequence = 4 },
            Row(2, 18_625_000, path: 2), b with { Traffic = null },
            b with { Frame = new(b.Frame.Local with { At = At.AddSeconds(8) }) } })
        {
            var result = EvidenceAnalysis.Analyze([a, next]);
            Assert.Equal(0, result.Matched);
            Assert.Null(result.IssueRate);
        }
        Assert.Equal(0, EvidenceAnalysis.Analyze([a with { PublicA = new(new(1000, 1000), ProbeOutcome.Reply, 0) }, b]).Matched);
    }

    [Fact]
    public void 主动负载无测量和调用失败不能冒充网络异常()
    {
        var b = Row(2, 18_625_000);
        var a = Row(1, 100, true);
        var data = EvidenceAnalysis.Analyze([a, b with { SpeedTest = new(At, At.AddSeconds(3)) }]);
        Assert.Equal(1, data.ActiveTests);
        Assert.Equal(0, data.Matched);
        foreach (var p in new[] { TimedProbe.Unknown, new(null, ProbeOutcome.NotSent, null),
            new(new(1000, 1001), ProbeOutcome.Failed, null) })
            Assert.Equal(0, EvidenceAnalysis.Analyze([a with { PublicA = p }, b]).Matched);
    }

    [Fact]
    public void 摘要重复样本单列且滚动丢包不累加()
    {
        var peer = new Reading(At.AddSeconds(-3), PublicA: -1);
        var direct = new Link(peer, 10, new(2, 50), null, false, LinkMode.Direct);
        var rows = Enumerable.Range(0, 4).Select(i => Row(i, 20)).Select(row =>
            row with { Frame = row.Frame with { Direct = direct } }).ToArray();
        var data = EvidenceAnalysis.Analyze(rows);
        Assert.Equal(1, data.UniquePeerSamples);
        Assert.Equal(0, data.CalibratedSamples);
        Assert.Equal(2, data.WorstOutgoing!.Missing);
        Assert.Equal(3, data.OtherWithReplies);
    }
}
