using System.Text.Json;
using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.Tests;

public sealed class PeerMarkChannelTests
{
    [Fact]
    public void 联动要求双方同意和直连且收到事件不代表成功保存()
    {
        var guard = new PeerMarkExchange();
        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid();
        var allowed = new MarkConsent(true, true, true, true, LinkMode.Direct);
        foreach (var refused in new[] { allowed with { Trusted = false }, allowed with { Capable = false },
            allowed with { Local = false }, allowed with { Remote = false }, allowed with { Mode = LinkMode.SummaryOnly } })
            Assert.False(guard.Receive(id, now, now, refused));
        Assert.False(guard.Receive(Guid.Empty, now, now, allowed));
        Assert.False(guard.Receive(id, now.AddMinutes(-1), now, allowed));
        Assert.True(guard.Receive(id, now, now, allowed));
        Assert.False(guard.Receive(id, now, now, allowed));
        Assert.False(guard.Receive(Guid.NewGuid(), now, now, allowed));
        Assert.False(guard.Saved(id, false, allowed));
        Assert.False(guard.Saved(Guid.NewGuid(), true, allowed));
        Assert.True(guard.Saved(id, true, allowed));
        Assert.False(guard.Saved(id, true, allowed));
        var later = now.AddSeconds(12);
        Assert.True(guard.Receive(Guid.NewGuid(), later, later, allowed));
    }

    [Fact]
    public void 只确认经同意并已写入的同一事件且断开后必须重新同意()
    {
        var a = new PeerMarkChannel();
        var b = new PeerMarkChannel();
        var now = DateTimeOffset.UtcNow;
        using var one = a.Open();
        using var two = b.Open();
        void Pulse()
        {
            var x = one.Send(now);
            var y = two.Send(now);
            one.Written(x);
            two.Written(y);
            one.Receive(y, now, new(0, 5, 1));
            two.Receive(x, now, new(0, 5, 1));
        }
        Pulse();
        Assert.True(a.Available);
        a.Consent = true;
        Pulse();
        Assert.False(a.TrySend(now));
        b.Consent = true;
        Pulse();
        Assert.True(a.TrySend(now));
        Assert.False(a.TrySend(now));
        var packet = one.Send(now);
        Assert.NotNull(packet?.Mark);
        Assert.Equal(MarkProgress.Queued, a.Progress);
        Pulse();
        var incoming = Assert.IsType<PeerMark>(b.Take(now));
        Assert.Equal(now, incoming.At);
        Assert.Equal(MarkProgress.Sent, a.Progress);
        Assert.Null(b.Take(now));
        Pulse();
        Assert.Equal(MarkProgress.Received, a.Progress);
        Assert.False(a.TrySend(now.AddSeconds(11)));
        Assert.Equal((MarkProgress.Received, (DateTimeOffset?)now), a.LastRequest);
        b.Confirm(Guid.NewGuid(), true);
        b.Confirm(incoming.Id, false);
        Pulse();
        Assert.Equal(MarkProgress.Received, a.Progress);
        b.Confirm(incoming.Id, true);
        Pulse();
        Assert.Equal(MarkProgress.Saved, a.Progress);
        two.Receive(packet, now, new(0, 5, 1));
        Assert.Null(b.Take(now));
        two.Dispose();
        Assert.False(b.Consent);
        Assert.False(b.Available);
        Assert.Null(two.Send(now));
        using var next = b.Open();
        two.Receive(packet, now, new(0, 5, 1));
        Assert.Null(b.Take(now));
        Assert.False(b.Consent);
    }

    [Theory]
    [InlineData(20)]
    [InlineData(45)]
    [InlineData(-1)]
    public void 超过等待期或本机回拨时不接收迟到的保存确认(int seconds)
    {
        var now = DateTimeOffset.UtcNow;
        var state = new PeerMarkChannel();
        using var live = state.Open();
        var peer = new PeerMarkPacket(1, true, null, null, null);
        var timing = new PeerTiming(0, 5, 1);
        live.Receive(peer, now, timing);
        state.Consent = true;
        Assert.True(state.TrySend(now));
        var packet = live.Send(now);
        var sent = Assert.IsType<PeerMark>(packet?.Mark);
        live.Written(packet);
        live.Receive(peer with { Received = sent.Id }, now, timing);
        Assert.Equal(MarkProgress.Received, state.Progress);
        live.Receive(peer with { Received = sent.Id, Saved = sent.Id }, now.AddSeconds(seconds), timing);
        Assert.Equal(MarkProgress.Expired, state.Progress);
        Assert.False(state.TrySend(now.AddSeconds(1)));
    }

    [Fact]
    public void 对时失效期间禁止继续携带回执且旧回执不能在恢复后复活()
    {
        var now = DateTimeOffset.UtcNow;
        var state = new PeerMarkChannel();
        using var live = state.Open();
        var peer = new PeerMarkPacket(1, true, null, null, null);
        var timing = new PeerTiming(0, 5, 1);
        live.Receive(peer, now, timing);
        state.Consent = true;
        var id = Guid.NewGuid();
        live.Receive(peer with { Mark = new(id, now) }, now, timing);
        Assert.Equal(id, state.Take(now)?.Id);
        Assert.Equal(id, live.Send(now)?.Received);
        live.Receive(peer, now.AddSeconds(1), null);
        Assert.Null(live.Send(now.AddSeconds(2))?.Received);
        live.Receive(peer, now.AddSeconds(3), timing);
        state.Confirm(id, true);
        var response = live.Send(now.AddSeconds(4));
        Assert.Null(response?.Received);
        Assert.Null(response?.Saved);
    }

    [Fact]
    public void 尚未写出的请求到期后不能在回拨时发出()
    {
        var now = DateTimeOffset.UtcNow;
        var state = new PeerMarkChannel();
        using var live = state.Open();
        live.Receive(new(1, true, null, null, null), now, new(0, 5, 1));
        state.Consent = true;
        Assert.True(state.TrySend(now));
        Assert.Null(live.Send(now.AddSeconds(5))?.Mark);
        Assert.Null(live.Send(now)?.Mark);
    }

    [Fact]
    public void 过期未对时撤回授权或旧端均不能触发()
    {
        var state = new PeerMarkChannel();
        var now = DateTimeOffset.UtcNow;
        using var live = state.Open();
        live.Receive(null, now, null);
        state.Consent = true;
        Assert.False(state.Consent);
        PeerMarkPacket packet = new(1, true, new(Guid.NewGuid(), now), null, null);
        live.Receive(packet, now, new(0, 5, 1));
        Assert.Null(state.Take(now));
        state.Consent = true;
        live.Receive(packet, now, null);
        Assert.Null(state.Take(now));
        live.Receive(packet, now.AddSeconds(6), new(0, 5, 1));
        Assert.Null(state.Take(now));
        live.Receive(packet, now, new(0, 5, 1));
        state.Consent = false;
        Assert.Null(state.Take(now));
        Assert.False(state.TrySend(now));
        Assert.Null(live.Send(now)?.Mark);
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(packet).Length < 512);
    }
}
