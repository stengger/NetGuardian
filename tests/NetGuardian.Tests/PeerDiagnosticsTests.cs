using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.Tests;

public sealed class PeerDiagnosticsTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("ng-peer-");
    public void Dispose() => _dir.Delete(true);

    [Fact]
    public void 保存前二十秒后十秒且滚动保留半小时()
    {
        var now = DateTimeOffset.UtcNow;
        var recorder = new Recorder();
        for (var i = -2000; i <= 0; i++) Assert.Empty(recorder.Add(new(new(now.AddSeconds(i)))));
        Assert.Equal(1801, recorder.Snapshot().Frames.Length);
        recorder.Mark(now, Marker.Stutter);
        for (var i = 1; i < 10; i++) Assert.Empty(recorder.Add(new(new(now.AddSeconds(i)))));
        var clip = Assert.Single(recorder.Add(new(new(now.AddSeconds(10)))));
        Assert.True(clip.Complete);
        Assert.Equal(31, clip.Frames.Length);
        var store = new ClipStore(_dir.FullName);
        store.Save(clip);
        var file = Assert.Single(store.History());
        Assert.Equal(clip.Frames, ClipStore.Read(file.FullName).Frames);
        file.LastWriteTimeUtc = DateTime.UtcNow.AddDays(-8);
        Assert.Empty(store.History());
        recorder.Mark(now.AddSeconds(10), Marker.SessionLost);
        Assert.True(Assert.Single(recorder.Finish()).Interrupted);
    }

    [Fact]
    public void 比对按标记对齐不生成直连指标且拒绝任意文本与大文件()
    {
        var at = DateTimeOffset.UtcNow;
        var clip = new Clip(at, Marker.Crash, [new(new(at)), new(new(at.AddSeconds(2)))]);
        var other = new Clip(at.AddHours(1), Marker.Hang, [new(new(at.AddHours(1), Cpu: 98))]);
        var frames = clip.Compare(other).Frames;
        Assert.Equal(98, frames[0].Direct?.Peer?.Cpu);
        Assert.False(frames[0].Direct?.ClockReliable);
        Assert.Null(frames[1].Direct?.Peer);
        Assert.Null(frames[0].Direct?.Rtt);
        var path = Path.Combine(_dir.FullName, "test.ngclip");
        ClipStore.Export(path, clip);
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"Cpu\"", "\"SSID\":\"secret\",\"Cpu\""));
        Assert.Throws<System.Text.Json.JsonException>(() => ClipStore.Read(path));
        File.WriteAllBytes(path, new byte[262145]);
        Assert.Throws<InvalidDataException>(() => ClipStore.Read(path));
    }

    [Fact]
    public void 每个方向只计算对端确认发出并过乱序宽限的序号()
    {
        var receipts = new Receipts();
        Assert.True(receipts.Accept(2));
        Assert.False(receipts.Accept(2));
        receipts.Announce(3, 0);
        Assert.True(receipts.Accept(1));
        receipts.Announce(3, 2999);
        Assert.Null(receipts.Result);
        receipts.Announce(3, 3000);
        Assert.Equal(new Delivery(1, 3), receipts.Result);
        Assert.False(receipts.Accept(3));
        Assert.Throws<InvalidDataException>(() => receipts.Announce(1, 3001));
        Assert.Throws<InvalidDataException>(() => receipts.Announce(long.MaxValue, 3001));
        receipts.Announce(40, 4000);
        receipts.Announce(40, 7000);
        Assert.Equal(new Delivery(30, 30), receipts.Result);
    }

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("255.255.255.255")]
    [InlineData("224.0.0.1")]
    [InlineData("http://example.org")]
    [InlineData("127.1")]
    public void 拒绝非单播或含糊地址(string address) =>
        Assert.Throws<FormatException>(() => DirectSession.ParseAddress(address));

    [Fact]
    public void 非十六进制令牌校验返回失败且不抛FormatException()
    {
        var valid = new string('A', 64);
        Assert.False(DirectSession.Match(valid, new string('Z', 64)));
        Assert.False(DirectSession.Match(valid, "not-hex"));
        Assert.True(DirectSession.Match(valid, valid));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task 证书指纹或临时授权不符不进入确认也不保存信任(int field)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var reserve = new TcpListener(IPAddress.Loopback, 0);
        reserve.Start();
        var port = ((IPEndPoint)reserve.LocalEndpoint).Port;
        reserve.Stop();
        var devices = new DeviceStore(_dir.FullName);
        var host = new DirectSession(devices, () => null, port);
        var client = new DirectSession(devices, () => null, port);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var listening = host.RunAsync(true, "127.0.0.1", null, deadline.Token);
        try
        {
            var parts = host.Invitation!.Split('/');
            parts[field] = new string('0', 64);
            await Assert.ThrowsAsync<AuthenticationException>(() =>
                client.RunAsync(false, string.Join("/", parts), null, deadline.Token));
            Assert.NotNull(host.Invitation);
            Assert.Null(host.Status.Code);
            Assert.Empty(devices.List());
        }
        finally
        {
            deadline.Cancel();
            try { await listening; }
            catch (Exception e) when (e is OperationCanceledException or IOException or SocketException or AuthenticationException) { }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 回环验证双方确认取消持久重连和撤权(bool accept)
    {
        if (!OperatingSystem.IsWindows()) return;
        var port = DirectTestPort.Find();
        var a = new DeviceStore(Path.Combine(_dir.FullName, "A"));
        var b = new DeviceStore(Path.Combine(_dir.FullName, "B"));
        var host = new DirectSession(a, () => new(DateTimeOffset.UtcNow, Cpu: 23), port);
        var sampling = true;
        var client = new DirectSession(b, () => new(DateTimeOffset.UtcNow, Cpu: 47), port)
            { Progress = () => new(Volatile.Read(ref sampling), 35, 30) };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(22));
        var first = host.RunAsync(true, "127.0.0.1", null, timeout.Token);
        if (first.IsCompleted) await first;
        var invite = host.Invitation!;
        var second = client.RunAsync(false, invite, null, timeout.Token);
        async Task Until(Func<bool> done)
        {
            while (!done())
            {
                if (first.IsCompleted) await first;
                if (second.IsCompleted) await second;
                await Task.Delay(40, timeout.Token);
            }
        }
        async Task Stop()
        {
            timeout.Cancel();
            try { await Task.WhenAll(first, second); }
            catch (Exception e) when (e is OperationCanceledException or IOException or AuthenticationException or SocketException) { }
            Assert.True(first.IsCompleted && second.IsCompleted);
        }

        try
        {
            await Until(() => host.Status.Code != null && client.Status.Code != null);
            Assert.Null(host.Invitation);
            Assert.Equal(host.Status.Code, client.Status.Code);
            Assert.False(host.Confirm("wrong", true));
            Assert.True(host.Confirm(host.Status.Code!, true));
            await Until(() => host.Status.Phase == PeerPhase.Waiting);
            Assert.Empty(a.List());
            Assert.True(client.Confirm(client.Status.Code!, accept));
            if (!accept)
            {
                await Assert.ThrowsAsync<AuthenticationException>(() => first);
                await Assert.ThrowsAsync<AuthenticationException>(() => second);
                Assert.Empty(a.List());
                Assert.Empty(b.List());
                return;
            }
            await Until(() => host.Status.Link?.Outgoing != null && client.Status.Link?.Incoming != null);
            Assert.NotNull(host.Status.Link!.Rtt);
            Assert.Equal(47, host.Status.Link.Peer!.Cpu);
            Assert.Equal(23, client.Status.Link!.Peer!.Cpu);
            Assert.Equal(0, client.Status.Link.Incoming!.Missing);
            await Until(() => host.Status.Observation?.Timing != null);
            Assert.Equal(new PeerProgress(true, 35, 30), host.Status.Observation!.Progress);
            Assert.InRange(host.Status.Observation.Timing!.RadiusMs, 1, 100);
            Assert.Null(client.Status.Observation?.Progress);
            Assert.Null(host.LastStop);
            await Until(() => host.Marks.Available && client.Marks.Available);
            host.Marks.Consent = client.Marks.Consent = true;
            await Until(() => host.Marks.Ready && client.Marks.Ready);
            Assert.True(host.Marks.TrySend(DateTimeOffset.UtcNow));
            PeerMark? delivered = null;
            await Until(() => (delivered = client.Marks.Take(DateTimeOffset.UtcNow)) != null);
            await Until(() => host.Marks.Progress == MarkProgress.Received);
            client.Marks.Confirm(delivered!.Id, true);
            await Until(() => host.Marks.Progress == MarkProgress.Saved);
            Volatile.Write(ref sampling, false);
            await Until(() => host.LastStop != null);
            Assert.Equal(new PeerProgress(false, 35, 30), host.LastStop!.Progress);
            Volatile.Write(ref sampling, true);
            await Until(() => host.LastStop == null && host.Status.Observation?.Progress?.Sampling == true);
        }
        finally { await Stop(); }

        var id = Assert.Single(a.List()).Id;
        Assert.Equal(id, Assert.Single(b.List()).Id);
        b.Update(id, "书房", "127.0.0.1");
        Assert.DoesNotContain("书房", File.ReadAllText(Path.Combine(_dir.FullName, "B", "devices.bin")));
        using var again = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        host = new(a, () => null, port);
        client = new(b, () => null, port) { EnableTiming = false };
        first = host.RunAsync(true, "", id, again.Token);
        second = client.RunAsync(false, "", id, again.Token);
        try
        {
            while (client.Status.Link == null || host.Status.Link == null)
                await Task.Delay(50, again.Token);
            Assert.Null(client.Status.Observation);
            Assert.Null(host.Status.Observation);
            Assert.False(host.Marks.Available);
            Assert.False(client.Marks.Available);
        }
        finally
        {
            again.Cancel();
            await Stop();
        }
        a.Revoke(id);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            new DirectSession(a, () => null, port).RunAsync(true, "", id, CancellationToken.None));
        Assert.Empty(a.List());
    }
}
