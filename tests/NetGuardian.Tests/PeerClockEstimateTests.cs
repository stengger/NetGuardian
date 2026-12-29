using System.Text.Json;
using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.Tests;

public sealed class PeerClockEstimateTests
{
    [Fact]
    public void 扩展心跳保留旧端固定字段且最长值仍在直连上限内()
    {
        var at = DateTimeOffset.MaxValue;
        var reading = new Reading(at, ExitKind.Ethernet, int.MaxValue, 60000, 60000, 60000,
            100, long.MaxValue, long.MaxValue, 100, int.MaxValue, AppState.AbnormalExit);
        var pulse = new DirectSession.Pulse(long.MaxValue, new(30,30), reading, at, 1, long.MaxValue,
            new(long.MaxValue, long.MaxValue, long.MaxValue, long.MaxValue),
            new(true, int.MaxValue, int.MaxValue));
        var encoded = JsonSerializer.SerializeToUtf8Bytes(pulse);
        Assert.InRange(encoded.Length, 1, 4096);
        var old = JsonSerializer.Deserialize<DirectSession.LegacyPulse>(encoded)!;
        Assert.Equal(reading, old.Reading);
        var mixed = JsonSerializer.Deserialize<DirectSession.Pulse>(JsonSerializer.SerializeToUtf8Bytes(old))!;
        Assert.Equal(0, mixed.TimingVersion);
        Assert.Null(mixed.Progress);
        Assert.Null(mixed.Echo);
    }

    [Fact]
    public void 四时间戳扣除对端处理耗时()
    {
        Assert.Equal((100d,10d), PeerClockEstimate.FromExchange(0,110,115,25));
        Assert.Null(PeerClockEstimate.FromExchange(0,110,140,25));
        Assert.Null(PeerClockEstimate.FromExchange(0,110,100,25));
        Assert.Null(PeerClockEstimate.FromExchange(50,110,115,25));
        Assert.Null(PeerClockEstimate.FromExchange(double.NaN,110,115,25));
    }

    [Fact]
    public void 仅接纳当前连接匹配回显且回拨和过期不产生精度()
    {
        var clock = new PeerClockEstimate();
        Assert.Null(clock.Observe(1, 0, 0, 1020, 1020, null));
        var echo = new PeerClockEcho(1, 110, 1110, 1000);
        Assert.Null(clock.Observe(2, 0, 0, 1020, 1020, echo));
        Assert.Null(clock.Observe(1, 0, 0, 1020, 1020, echo with { HeldMs = 1400 }));
        Assert.Null(clock.Observe(1, 0, 0, 1300, 1020, echo));
        var valid = clock.Observe(1, 0, 0, 1020, 1020, echo)!;
        Assert.Equal(100, valid.OffsetMs);
        Assert.True(valid.RadiusMs > 10);
        Assert.Null(clock.Observe(1, 0, 0, 1020, 1020, echo));
        Assert.Null(clock.Observe(2, 1000, 1000, 900, 2020, echo with { Request = 2 }));
        Assert.Null(clock.Observe(3, 2000, 2000, 6020, 6020, echo with { Request = 3 }));
    }

    [Fact]
    public void 时钟样本离散过大时降级且重新连接清除旧估计()
    {
        var clock = new PeerClockEstimate();
        Assert.NotNull(clock.Observe(1, 0, 0, 1020, 1020, new(1, 110, 1110, 1000)));
        Assert.Null(clock.Observe(2, 1000, 1000, 2020, 2020, new(2, 1710, 2710, 1000)));
        var second = new PeerClockEstimate();
        Assert.NotNull(second.Observe(1, 0, 0, 1020, 1020, new(1, 410, 1410, 1000)));
    }

    [Fact]
    public void 进度与会话匹配且不能声称保存了未来序号()
    {
        Assert.True(new PeerProgress(true, 10, 7).Valid);
        Assert.True(new PeerProgress(false, 10, 10).Valid);
        Assert.False(new PeerProgress(true, 9, 10).Valid);
        Assert.False(new PeerProgress(false, -1, 0).Valid);
    }
}
