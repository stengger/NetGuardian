using NetGuardian.App.Presentation;
using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.App.Tests;

public sealed class PeerSystemEventTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 29, 1, 0, 0, TimeSpan.Zero);

    [Fact]
    public void 仅有意外重启和采样空白时不推断蓝屏()
    {
        var source = new PeerSystemEvents((log, from, to) => log == "System" ?
            [new(Start.AddSeconds(15), "Microsoft-Windows-Kernel-Power", 41),
             new(Start.AddSeconds(15), "Microsoft-Windows-Kernel-Power", 41),
             new(Start.AddSeconds(20), "Other", 1001)] : []);
        var result = source.Query(Start, Start.AddMinutes(1));
        Assert.Equal(PeerEventKind.UnexpectedRestart, Assert.Single(result.Events).Kind);
        Assert.Empty(result.Unavailable);
    }

    [Fact]
    public void 经核对的来源和事件编号才生成固定类别()
    {
        var source = new PeerSystemEvents((log, from, to) => log == "System" ?
            [new(Start.AddSeconds(2), "Microsoft-Windows-WER-SystemErrorReporting", 1001),
             new(Start.AddSeconds(5), "Microsoft-Windows-Kernel-Power", 42),
             new(Start.AddSeconds(8), "Microsoft-Windows-Power-Troubleshooter", 1),
             new(Start.AddSeconds(9), "Microsoft-Windows-NDIS", 10400),
             new(Start.AddHours(2), "Microsoft-Windows-Kernel-Power", 41)] :
            [new(Start.AddSeconds(1), "Microsoft-Windows-WLAN-AutoConfig", 8003),
             new(Start.AddSeconds(12), "Microsoft-Windows-WER-SystemErrorReporting", 1001)]);
        var result = source.Query(Start, Start.AddMinutes(1));
        Assert.Equal([PeerEventKind.WifiDisconnect, PeerEventKind.BugCheck, PeerEventKind.Sleep,
            PeerEventKind.Wake, PeerEventKind.AdapterReset], result.Events.Select(e => e.Kind));
    }

    [Fact]
    public void 权限不足单列且有效通道保留并限制数量()
    {
        var source = new PeerSystemEvents((log, from, to) => log == "System" ?
            throw new UnauthorizedAccessException("不应输出的日志文本") :
            Enumerable.Range(0, 200).Select(i => new PeerEventHeader(Start.AddSeconds(i),
                "Microsoft-Windows-WLAN-AutoConfig", 8003)));
        var result = source.Query(Start, Start.AddMinutes(5));
        Assert.Equal("System", Assert.Single(result.Unavailable));
        Assert.True(result.Truncated);
        Assert.Equal(128, result.Events.Length);
        Assert.DoesNotContain("日志文本", System.Text.Json.JsonSerializer.Serialize(result));
        Assert.Throws<ArgumentOutOfRangeException>(() => source.Query(Start, Start.AddHours(2)));
    }

    [Fact]
    public void 记录内的缺口仅能标为未知中断()
    {
        var session = Guid.NewGuid();
        var p = TimedProbe.Unknown;
        JournalEntry Row(int i) => new(session, i, new(new(Start.AddSeconds(i))), null, p, p, p);
        var events = PeerSystemEvents.Gaps([Row(1), Row(2), Row(20)]);
        var gap = Assert.Single(events);
        Assert.Equal(PeerEventKind.UnknownGap, gap.Kind);
        Assert.Equal(Start.AddSeconds(2), gap.At);
        Assert.Equal(Start.AddSeconds(20), gap.Until);
        Assert.Empty(PeerSystemEvents.Gaps([Row(2), Row(20) with { Session = Guid.NewGuid() }]));
    }
}
