using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using NetGuardian.Core.Network;
using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.Tests;

public sealed class LanDirectAndIpInfoTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("ng-lan-ip-");
    public void Dispose() { try { _dir.Delete(true); } catch { } }

    [Fact]
    public void 本地地址提取与同子网候选排序准确优先局域网与上次成功端点()
    {
        var choice = new LocalAddressChoice("192.168.3.222", "WLAN", "Wi-Fi", "Wi-Fi", 24, true, true, false);
        var zhLabel = choice.FormatLabel(false);
        var enLabel = choice.FormatLabel(true);
        Assert.Contains("当前出口", zhLabel);
        Assert.Contains("Active exit", enLabel);
        Assert.Equal("192.168.3.222", LocalAddressInspector.ExtractAddress(zhLabel));
        Assert.Equal("192.168.3.222", LocalAddressInspector.ExtractAddress(enLabel));
        Assert.Equal("100.64.0.9", LocalAddressInspector.ExtractAddress("  100.64.0.9  "));

        var localSubnets = new (IPAddress, int)[]
        {
            (IPAddress.Parse("192.168.3.222"), 24)
        };
        var wslEp = new IPEndPoint(IPAddress.Parse("172.22.192.1"), 48736);
        var lanEp = new IPEndPoint(IPAddress.Parse("192.168.3.237"), 48736);
        var otherPrivate = new IPEndPoint(IPAddress.Parse("10.0.0.5"), 48736);
        var sorted = LocalAddressInspector.SortCandidates([wslEp, otherPrivate, lanEp], lastSucceeded: otherPrivate, localSubnets: localSubnets);
        Assert.Equal(lanEp, sorted[0]);
        Assert.Equal(otherPrivate, sorted[1]);
        Assert.Equal(wslEp, sorted[2]);
    }

    [Fact]
    public async Task 直连失败细分阶段分类准确并写入不含IP与邀请串的脱敏日志()
    {
        Assert.Equal("port_in_use", DirectSession.ClassifyDirectFailure(DirectStage.Listening, new SocketException((int)SocketError.AddressAlreadyInUse), false));
        Assert.Equal("tcp_refused", DirectSession.ClassifyDirectFailure(DirectStage.TcpConnecting, new SocketException((int)SocketError.ConnectionRefused), false));
        Assert.Equal("tcp_timeout", DirectSession.ClassifyDirectFailure(DirectStage.TcpConnecting, new OperationCanceledException(), false));
        Assert.Equal("tcp_unreachable", DirectSession.ClassifyDirectFailure(DirectStage.TcpConnecting, new SocketException((int)SocketError.NetworkUnreachable), false));
        Assert.Equal("tls_failed", DirectSession.ClassifyDirectFailure(DirectStage.TlsHandshaking, new AuthenticationException(), false));
        Assert.Equal("invite_expired", DirectSession.ClassifyDirectFailure(DirectStage.TcpConnecting, new OperationCanceledException(), true));
        Assert.Equal("confirm_rejected", DirectSession.ClassifyDirectFailure(DirectStage.Confirming, new AuthenticationException(), false));

        if (!OperatingSystem.IsWindows()) return;
        // 找一个未监听端口触发 ConnectionRefused，确认阶段详情与脱敏日志均准确记录
        using var reserve = new TcpListener(IPAddress.Loopback, 0);
        reserve.Start();
        var unusedPort = ((IPEndPoint)reserve.LocalEndpoint).Port;
        reserve.Stop();

        var logs = new List<string>();
        var secret = new string('B', 64);
        var pin = new string('A', 64);
        var invite = $"NG1/127.0.0.1/{pin}/{secret}";
        var session = new DirectSession(new DeviceStore(_dir.FullName), () => null, unusedPort, line => { lock (logs) logs.Add(line); });
        await Assert.ThrowsAsync<AuthenticationException>(() => session.RunAsync(false, invite, null, CancellationToken.None));

        Assert.NotNull(session.LastDetail);
        Assert.Equal(DirectStage.Failed, session.LastDetail!.Stage);
        Assert.Equal("tcp_refused", session.LastDetail.FailureKind);
        Assert.Contains(logs, l => l.Contains("ng1_failed") && l.Contains("kind=tcp_refused"));
        Assert.All(logs, l =>
        {
            Assert.DoesNotContain("127.0.0.1", l);
            Assert.DoesNotContain("NG1/", l);
            Assert.DoesNotContain(secret, l);
            Assert.DoesNotContain(pin, l);
        });
    }

    [Fact]
    public async Task Ipv6公网探测内部超时不会中止公网IPv4查询且用户取消仍正常传播()
    {
        var localV6 = new[] { IPAddress.Parse("2001:db8::10") };
        // 模拟内部 2.5s 超时（抛 TaskCanceledException 但外层 token 未取消）-> 必须安全降级为 PublicIpv6Reachable=false
        var degraded = await NetworkEnvironmentInspector.ProbeIpv6StatusAsync(
            CancellationToken.None,
            localAddressesOverride: localV6,
            publicIpv6Lookup: _ => Task.FromException<string?>(new TaskCanceledException("ipv6 timeout")));
        Assert.True(degraded.HasLocalGlobalIpv6);
        Assert.False(degraded.PublicIpv6Reachable);
        Assert.Null(degraded.PublicIpv6);

        // 外层调用方主动取消 -> 必须正常抛出 OperationCanceledException
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            NetworkEnvironmentInspector.ProbeIpv6StatusAsync(
                cts.Token,
                localAddressesOverride: localV6,
                publicIpv6Lookup: ct => Task.FromCanceled<string?>(ct)));

        var localSnap = NetworkEnvironmentInspector.CaptureLocalNetworkSnapshot();
        Assert.True(localSnap.CapturedAt <= DateTimeOffset.Now.AddSeconds(1));
        Assert.NotNull(localSnap.ProxyAndVpn);
    }

    [Fact]
    public async Task 公网IP服务复用缓存并支持换网代次失效与防旧结果回填()
    {
        var calls = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inFlightEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new StubHttpHandler(async (req, ct) =>
        {
            var n = Interlocked.Increment(ref calls);
            if (n == 2)
            {
                inFlightEntered.TrySetResult();
                await gate.Task.WaitAsync(ct);
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"{{\"success\":true,\"ip\":\"198.51.100.{n}\",\"country\":\"Test\",\"country_code\":\"TS\",\"region\":\"R\",\"city\":\"C\",\"connection\":{{\"asn\":64500,\"isp\":\"ISP\",\"org\":\"Org\"}},\"timezone\":{{\"id\":\"UTC\"}}}}")
            };
        });
        using var http = new HttpClient(handler);
        var svc = new PublicIpInfoService(http);

        // 1. 首次查询在线获取，第二次命中 10 分钟缓存
        var first = await svc.GetWithCacheInfoAsync(CancellationToken.None, forceRefresh: false);
        Assert.False(first.FromCache);
        Assert.Equal("198.51.100.1", first.Info.Ip);
        Assert.Equal("198.51.100.1", svc.PeekCached()?.Ip);

        var second = await svc.GetWithCacheInfoAsync(CancellationToken.None, forceRefresh: false);
        Assert.True(second.FromCache);
        Assert.Equal(1, Volatile.Read(ref calls));

        // 2. 换网失效：清缓存并触发第二次请求；在途期间再次换网失效 -> 旧代次结果不得污染新代次缓存
        svc.InvalidateCache();
        Assert.Null(svc.PeekCached());
        var inflightTask = svc.GetWithCacheInfoAsync(CancellationToken.None, forceRefresh: false);
        await inFlightEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        svc.InvalidateCache();
        gate.SetResult();
        _ = await inflightTask;
        Assert.Null(svc.PeekCached());

        // 3. 新代次重新查询正常写入缓存
        var fresh = await svc.GetWithCacheInfoAsync(CancellationToken.None, forceRefresh: false);
        Assert.False(fresh.FromCache);
        Assert.Equal("198.51.100.3", fresh.Info.Ip);
        Assert.Equal("198.51.100.3", svc.PeekCached()?.Ip);
    }

    [Fact]
    public async Task WiFi缓存列表归一化与只读回退及多目标自动检测默认配置正确()
    {
        var raw = new[]
        {
            new NetGuardian.Core.Models.WifiNetwork("", 99, "Open", "None", false, true),
            new NetGuardian.Core.Models.WifiNetwork("Lab-5G", 55, "WPA2-PSK", "AES/CCMP", true, false),
            new NetGuardian.Core.Models.WifiNetwork("Lab-5G", 40, "WPA2-PSK", "AES/CCMP", true, true),
            new NetGuardian.Core.Models.WifiNetwork("Lab-5G", 82, "WPA2-PSK", "AES/CCMP", true, true),
            new NetGuardian.Core.Models.WifiNetwork("Alpha", 82, "WPA2-PSK", "AES/CCMP", true, true),
            new NetGuardian.Core.Models.WifiNetwork("Guest", 30, "Open", "None", false, true)
        };
        var normalized = NetGuardian.Core.Wifi.NativeWifiScanner.NormalizeNetworks(raw);
        Assert.Equal(3, normalized.Count);
        Assert.Equal("Alpha", normalized[0].Ssid);
        Assert.Equal("Lab-5G", normalized[1].Ssid);
        Assert.Equal(82, normalized[1].SignalPercent);
        Assert.True(normalized[1].IsConnectable);
        Assert.Equal("Guest", normalized[2].Ssid);

        // netsh 只读缓存回退在命令失败时安全返回空列表，不抛未处理异常
        var failingClient = new NetGuardian.Core.Wifi.NetshWifiClient(new FailingCommandRunner());
        var cached = await failingClient.GetCachedNetworksAsync();
        Assert.Empty(cached);

        // AppSettings 多目标自动检测与 Wi-Fi 进页自动扫描默认开启且支持快照往返
        var settings = new NetGuardian.Core.Settings.AppSettings();
        Assert.True(settings.AutoRunMultiTargetOnOpen);
        Assert.True(settings.AutoScanWifiOnOpen);
        settings.AutoRunMultiTargetOnOpen = false;
        settings.AutoScanWifiOnOpen = false;
        var snap = settings.CreateSnapshot();
        Assert.False(snap.AutoRunMultiTargetOnOpen);
        Assert.False(snap.AutoScanWifiOnOpen);
    }

    private sealed class FailingCommandRunner : NetGuardian.Core.SystemCommands.ISystemCommandRunner
    {
        public Task<NetGuardian.Core.SystemCommands.SystemCommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken cancellationToken = default)
            => Task.FromResult(new NetGuardian.Core.SystemCommands.SystemCommandResult(1, "WLAN service stopped"));
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => responder(request, cancellationToken);
    }
}
