using NetGuardian.Core.Connectivity;
using NetGuardian.Core.Models;
using NetGuardian.Core.Wifi;
using System.Net;
using System.Net.Sockets;
using Xunit;

namespace NetGuardian.Tests;

public sealed class ConnectivityTests
{
    [Theory]
    [InlineData(1, 1, NetworkState.Healthy)]
    [InlineData(2, 1, NetworkState.InternetIssue)]
    [InlineData(3, 2, NetworkState.Healthy)]
    public async Task 轻量检查只执行公网探针且保留成功门槛(int count, int successes, NetworkState expected)
    {
        var hosts = new[] { "first.example", "second.example", "third.example" };
        var probes = new FakeProbes
        {
            HttpsStatuses = hosts.Take(count).Select((host, i) => (host, status: i < successes ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable))
                .ToDictionary(item => item.host, item => item.status),
            RejectDiagnosticProbes = true
        };
        var report = await Create(probes, new MonitorPolicy { HttpsProbeHosts = hosts.Take(count).ToList() }).RunLightweightCheckAsync();
        Assert.Equal(expected, report.State);
        Assert.True(report.IsLightweight);
        Assert.Equal(count, report.Probes.Count);
        Assert.All(report.Probes, probe => Assert.StartsWith("HTTPS ", probe.Name));
        Assert.Null(report.CurrentSsid);
    }

    [Fact]
    public async Task 轻量检查预先取消时不得返回健康()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Create(new FakeProbes()).RunLightweightCheckAsync(cancellation.Token));
    }

    [Fact]
    public async Task 轻量检查接口无地址时不得仅凭公网成功报告健康()
    {
        var tester = new ConnectivityTester(new MonitorPolicy(), new MissingAddressEnvironment(), new FakeProbes());
        var report = await tester.RunLightweightCheckAsync();
        Assert.False(report.Ok);
        Assert.True(report.IsLightweight);
        Assert.Empty(report.Probes);
    }

    [Fact]
    public async Task 完整和轻量检查共享明确的接口配置身份()
    {
        var snapshot = new NetworkSnapshot("Wi-Fi", true, true, "192.0.2.2", "192.0.2.1", 3, "接口A", "192.0.2.53");
        var tester = new ConnectivityTester(new MonitorPolicy(), new FixedEnvironment(snapshot), new FakeProbes());
        var full = await tester.RunFullCheckAsync("主网");
        var light = await tester.RunLightweightCheckAsync();
        Assert.NotNull(full.NetworkContext);
        Assert.Equal(full.NetworkContext, light.NetworkContext);
        Assert.NotEqual(full.NetworkContext, (snapshot with { DnsConfiguration = "192.0.2.54" }).Context);
        Assert.NotEqual(full.NetworkContext, (snapshot with { Gateway = "192.0.2.3" }).Context);
        Assert.Null((snapshot with { InterfaceId = null }).Context);
    }

    private sealed class FixedEnvironment(NetworkSnapshot snapshot) : IConnectivityEnvironment
    {
        public NetworkSnapshot Capture() => snapshot;
    }

    private sealed class MissingAddressEnvironment : IConnectivityEnvironment
    {
        public NetworkSnapshot Capture() => new("测试无线网卡", true, true, null, null);
    }

    [Fact]
    public async Task 网关不响应但公网正常时应健康()
    {
        var report = await Create(new FakeProbes { GatewayOk = false }).RunFullCheckAsync("校园网");
        Assert.Equal(NetworkState.Healthy, report.State);
        Assert.Contains(report.Probes, probe => probe.Name == "Gateway ping" && !probe.Ok);
        Assert.Contains(report.Probes, probe => probe.Name.StartsWith("HTTPS ") && probe.Ok);
    }

    [Theory]
    [InlineData(1, 1, NetworkState.Healthy)]
    [InlineData(2, 1, NetworkState.InternetIssue)]
    [InlineData(3, 2, NetworkState.Healthy)]
    [InlineData(3, 1, NetworkState.InternetIssue)]
    public async Task 根据目标数计算公网成功门槛(int count, int successes, NetworkState expected)
    {
        var hosts = new[] { "first.example", "second.example", "third.example" };
        var probes = new FakeProbes { HttpsStatuses = hosts.Take(count).Select((host, index) => (host, index < successes ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable)).ToDictionary(item => item.host, item => item.Item2) };
        var policy = new MonitorPolicy { HttpsProbeHosts = hosts.Take(count).ToList() };
        Assert.Equal(expected, (await Create(probes, policy).RunFullCheckAsync("校园网")).State);
    }

    [Theory]
    [InlineData(HttpStatusCode.MovedPermanently)]
    [InlineData(HttpStatusCode.Found)]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    [InlineData(HttpStatusCode.PermanentRedirect)]
    public async Task 认证重定向不能算作公网成功(HttpStatusCode status)
    {
        var report = await Create(new FakeProbes { Status = status }).RunFullCheckAsync("校园网");
        Assert.Equal(NetworkState.InternetIssue, report.State);
        Assert.DoesNotContain(report.Probes, probe => probe.Name.StartsWith("HTTPS ") && probe.Ok);
    }

    [Theory]
    [InlineData("网关")]
    [InlineData("DNS")]
    [InlineData("HTTPS")]
    public async Task 探测期间调用方取消必须向上传播(string stage)
    {
        using var cancellation = new CancellationTokenSource();
        var tester = Create(new FakeProbes { CancelStage = stage, Cancellation = cancellation });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tester.RunFullCheckAsync("校园网", cancellationToken: cancellation.Token));
    }

    [Fact]
    public async Task 探针自身超时应报告失败而不冒充调用方取消()
    {
        var report = await Create(new FakeProbes { TimeoutStage = "DNS" }).RunFullCheckAsync("校园网");
        Assert.Equal(NetworkState.DnsIssue, report.State);
    }

    [Fact]
    public async Task 所有DNS解析失败时应报告DNS故障()
    {
        Assert.Equal(NetworkState.DnsIssue, (await Create(new FakeProbes { DnsFails = true }).RunFullCheckAsync("校园网")).State);
    }

    [Theory]
    [InlineData("https://example.com")]
    [InlineData("example.com:443")]
    [InlineData("example.com/path")]
    [InlineData("bad host")]
    [InlineData("example.com?query")]
    public void 无效主机配置回退安全默认值(string invalid)
    {
        var policy = new MonitorPolicy { DnsProbeHosts = [invalid], HttpsProbeHosts = [invalid] };
        policy.Normalize();
        Assert.Equal(new[] { "www.microsoft.com", "www.baidu.com" }, policy.DnsProbeHosts);
        Assert.Equal(new[] { "www.microsoft.com", "www.baidu.com", "www.cloudflare.com" }, policy.HttpsProbeHosts);
    }

    [Fact]
    public async Task 重复目标不得绕过两个独立目标的门槛()
    {
        var policy = new MonitorPolicy { HttpsProbeHosts = ["first.example", "FIRST.example", "second.example"] };
        var probes = new FakeProbes { HttpsStatuses = new(StringComparer.OrdinalIgnoreCase) { ["first.example"] = HttpStatusCode.OK, ["second.example"] = HttpStatusCode.ServiceUnavailable } };
        Assert.Equal(NetworkState.InternetIssue, (await Create(probes, policy).RunFullCheckAsync("校园网")).State);
    }

    [Fact]
    public async Task 系统出口可用但无法确定无线接口时不能判为健康()
    {
        var tester = new ConnectivityTester(new MonitorPolicy(), new FakeEnvironment(), new FakeProbes(), requireWifiRoute: true);

        Assert.False((await tester.RunLightweightCheckAsync()).Ok);
        Assert.False((await tester.RunFullCheckAsync("校园网")).Ok);
    }

    [Fact]
    public async Task 无线HTTPS失败时不会回退到可用的系统出口()
    {
        var probes = new FakeProbes { ScopedStatus = HttpStatusCode.ServiceUnavailable };
        var tester = new ConnectivityTester(new MonitorPolicy(), new FakeEnvironment(42), probes, requireWifiRoute: true);

        Assert.Equal(NetworkState.InternetIssue, (await tester.RunFullCheckAsync("校园网")).State);
        Assert.False((await tester.RunLightweightCheckAsync()).Ok);
        Assert.Equal(0, probes.UnscopedRequests);
        Assert.Equal(6, probes.WifiRoutes.Count);
        Assert.All(probes.WifiRoutes, route => Assert.Equal((IPAddress.Parse("192.0.2.2"), 42), route));
    }

    [Theory]
    [InlineData(false, HttpStatusCode.OK, null, null, PortalEvidence.None, 0)]
    [InlineData(false, HttpStatusCode.ServiceUnavailable, "重定向", null, PortalEvidence.Redirect, 1)]
    [InlineData(true, HttpStatusCode.ServiceUnavailable, "HTML", null, PortalEvidence.Html, 1)]
    [InlineData(false, HttpStatusCode.ServiceUnavailable, null, "认证", PortalEvidence.None, 1)]
    public async Task 仅完整诊断在已连接而公网检测失败后探测认证入口(bool dnsFails, HttpStatusCode https,
        string? portal, string? timeoutStage, PortalEvidence expected, int portalRequests)
    {
        var probes = new FakeProbes
        {
            ScopedStatus = https, DnsFails = dnsFails, TimeoutStage = timeoutStage,
            Portal = portal switch { "重定向" => PortalEvidence.Redirect, "HTML" => PortalEvidence.Html, _ => PortalEvidence.None }
        };
        var tester = new ConnectivityTester(new MonitorPolicy(), new FakeEnvironment(42), probes, requireWifiRoute: true);
        var report = await tester.RunFullCheckAsync("校园网");
        Assert.Equal(expected, report.PortalEvidence);
        Assert.Equal(portalRequests, probes.PortalRoutes.Count);
        Assert.All(probes.PortalRoutes, route => Assert.Equal((IPAddress.Parse("192.0.2.2"), 42), route));
        Assert.Equal(dnsFails ? NetworkState.DnsIssue : https == HttpStatusCode.OK ? NetworkState.Healthy : NetworkState.InternetIssue, report.State);
        Assert.Equal(PortalEvidence.None, (await tester.RunLightweightCheckAsync()).PortalEvidence);
        Assert.Equal(portalRequests, probes.PortalRoutes.Count);
    }

    [Fact]
    public async Task 认证探测保留调用方取消()
    {
        using var cancellation = new CancellationTokenSource();
        var probes = new FakeProbes { ScopedStatus = HttpStatusCode.ServiceUnavailable, CancelStage = "认证", Cancellation = cancellation };
        var tester = new ConnectivityTester(new MonitorPolicy(), new FakeEnvironment(42), probes, requireWifiRoute: true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tester.RunFullCheckAsync("校园网", cancellationToken: cancellation.Token));
    }

    private static ConnectivityTester Create(FakeProbes probes, MonitorPolicy? policy = null) =>
        new(policy ?? new MonitorPolicy(), new FakeEnvironment(), probes);

    private sealed class FakeEnvironment(int? index = null) : IConnectivityEnvironment
    {
        public NetworkSnapshot Capture() => new("测试无线网卡", true, true, "192.0.2.2", "192.0.2.1", index);
    }

    private sealed class FakeProbes : IConnectivityProbes
    {
        public HttpStatusCode ScopedStatus { get; init; } = HttpStatusCode.OK;
        public int UnscopedRequests { get; private set; }
        public System.Collections.Concurrent.ConcurrentBag<(IPAddress Address, int Index)> WifiRoutes { get; } = [];
        public PortalEvidence Portal { get; init; }
        public List<(IPAddress Address, int Index)> PortalRoutes { get; } = [];
        public bool RejectDiagnosticProbes { get; init; }
        public bool GatewayOk { get; init; } = true;
        public bool DnsFails { get; init; }
        public HttpStatusCode Status { get; init; } = HttpStatusCode.OK;
        public Dictionary<string, HttpStatusCode>? HttpsStatuses { get; init; }
        public string? CancelStage { get; init; }
        public string? TimeoutStage { get; init; }
        public CancellationTokenSource? Cancellation { get; init; }

        private void Check(string stage, CancellationToken token)
        {
            if (CancelStage == stage) { Cancellation!.Cancel(); token.ThrowIfCancellationRequested(); }
            if (TimeoutStage == stage) throw new OperationCanceledException("模拟探针超时");
        }

        public Task<bool> PingAsync(string host, TimeSpan timeout, CancellationToken cancellationToken)
        {
            if (RejectDiagnosticProbes) throw new InvalidOperationException("轻量检测不应主动 Ping 网关");
            Check("网关", cancellationToken);
            return Task.FromResult(GatewayOk);
        }

        public Task ResolveAsync(string host, CancellationToken cancellationToken)
        {
            if (RejectDiagnosticProbes) throw new InvalidOperationException("轻量检测不应执行独立 DNS 探针");
            Check("DNS", cancellationToken);
            if (DnsFails) throw new SocketException((int)SocketError.HostNotFound);
            return Task.CompletedTask;
        }

        public Task<HttpStatusCode> HttpsHeadAsync(string host, CancellationToken cancellationToken)
        {
            UnscopedRequests++;
            Check("HTTPS", cancellationToken);
            return Task.FromResult(HttpsStatuses is null ? Status : HttpsStatuses[host]);
        }

        public Task<PortalEvidence> WifiPortalAsync(IPAddress address, int interfaceIndex, CancellationToken cancellationToken)
        {
            PortalRoutes.Add((address, interfaceIndex));
            Check("认证", cancellationToken);
            return Task.FromResult(Portal);
        }

        public Task<HttpStatusCode> WifiHttpsHeadAsync(string host, IPAddress address, int interfaceIndex, CancellationToken cancellationToken)
        {
            WifiRoutes.Add((address, interfaceIndex));
            return Task.FromResult(ScopedStatus);
        }
    }

    [Theory]
    [InlineData(true, true, true, null, NetworkState.WifiDisconnected)]
    [InlineData(null, null, null, null, NetworkState.WifiDisconnected)]
    [InlineData(false, true, true, null, NetworkState.WifiDisabled)]
    [InlineData(true, true, false, null, NetworkState.WifiDisabled)]
    [InlineData(true, false, true, null, NetworkState.WifiDisabled)]
    [InlineData(null, null, null, 22, NetworkState.WifiDisabled)]
    [InlineData(false, null, null, 10, NetworkState.AdapterFault)]
    public async Task 未连接时保留接口和无线电证据并区分禁用与故障(bool? enabled, bool? hardware, bool? software,
        int? code, NetworkState expected)
    {
        var diagnostics = new WifiAdapterDiagnostics("WLAN", true, false, hardware, software, null, "诊断详情",
            ProblemCode: code, AdapterEnabled: enabled);
        var report = await Create(new FakeProbes()).RunFullCheckAsync(null, diagnostics);
        Assert.Equal(expected, report.State);
        var detail = Assert.Single(report.Probes, p => p.Name == "Wi-Fi status").Detail;
        Assert.Contains("管理状态：" + (code == 22 || enabled == false ? "已禁用" : enabled == true ? "已启用" : "未知"), detail);
        Assert.Contains("链路：未连接", detail);
        Assert.Contains("硬件无线电：" + (hardware is null ? "未知" : hardware.Value ? "开启" : "关闭"), detail);
        Assert.Contains("软件无线电：" + (software is null ? "未知" : software.Value ? "开启" : "关闭"), detail);
        Assert.Contains("诊断详情", detail);
        if (code.HasValue) Assert.Contains(report.Probes, p => p.Detail.Contains($"PnP 代码 {code}"));
    }

    [Fact]
    public async Task 断开的链路不能证明管理禁用()
    {
        var tester = new ConnectivityTester(new MonitorPolicy(),
            new FixedEnvironment(new("WLAN", true, false, null, null)), new FakeProbes());
        var report = await tester.RunFullCheckAsync(null);
        Assert.Equal(NetworkState.WifiDisconnected, report.State);
    }

    [Fact]
    public async Task 驱动故障导致接口消失时仍报告设备异常()
    {
        var diagnostics = new WifiAdapterDiagnostics("无线网卡", false, false, null, null, "设备异常", "无线设备代码 10", ProblemCode: 10);
        var report = await new ConnectivityTester(new MonitorPolicy()).RunFullCheckAsync("校园网", diagnostics);
        Assert.Equal(NetworkState.AdapterFault, report.State);
        Assert.Contains("无线设备代码 10", report.Summary);
    }

    [Fact]
    public async Task 调用方预先取消时不得返回网络故障()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var diagnostics = new WifiAdapterDiagnostics("无线网卡", false, false, null, null, "禁用", "");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new ConnectivityTester(new MonitorPolicy()).RunFullCheckAsync("校园网", diagnostics, cancellation.Token));
    }
}
