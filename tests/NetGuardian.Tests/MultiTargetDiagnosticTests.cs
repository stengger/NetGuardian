using NetGuardian.Core.Diagnostics;
using NetGuardian.Core.Optimization;
using NetGuardian.Core.Settings;
using Xunit;

namespace NetGuardian.Tests;

public sealed class MultiTargetDiagnosticTests
{
    [Theory]
    [InlineData("192.168.1.1", true, DiagnosticTargetKind.CustomHost, "192.168.1.1")]
    [InlineData("gpu.lab.edu", true, DiagnosticTargetKind.CustomHost, "gpu.lab.edu")]
    [InlineData("https://portal.lab.edu/status", true, DiagnosticTargetKind.LabService, "portal.lab.edu")]
    [InlineData("https://alice:secret@portal.lab.edu/status", false, DiagnosticTargetKind.CustomHost, "")]
    [InlineData("ftp://example.com", false, DiagnosticTargetKind.CustomHost, "")]
    [InlineData("not a host", false, DiagnosticTargetKind.CustomHost, "")]
    [InlineData("", false, DiagnosticTargetKind.CustomHost, "")]
    public void TryParseCustomTarget_ValidatesInputs(string raw, bool expectedOk, DiagnosticTargetKind expectedKind, string expectedPingHost)
    {
        var ok = MultiTargetDiagnosticService.TryParseCustomTarget(raw, out var spec, out var errorKey);
        Assert.Equal(expectedOk, ok);
        if (expectedOk)
        {
            Assert.NotNull(spec);
            Assert.Equal(expectedKind, spec!.Kind);
            Assert.Equal(expectedPingHost, spec.PingHost);
            Assert.Null(errorKey);
        }
        else
        {
            Assert.Null(spec);
            Assert.NotNull(errorKey);
        }
    }

    [Fact]
    public async Task RunAsync_GatewayPacketLoss_ClassifiesLocalLinkOrGateway()
    {
        var seq = 0;
        var service = CreateService(
            new MultiTargetNetworkContext("WLAN", "192.168.1.1", ["223.5.5.5"]),
            pingRttByTarget: target => target == "192.168.1.1"
                ? (Interlocked.Increment(ref seq) % 2 == 0 ? 120.0 : null)
                : 140.0);

        var report = await service.RunAsync(new AppSettings(), new BurstPingOptions(Count: 4, IntervalMs: 1, TimeoutMs: 50));

        Assert.Equal(FaultLayerConclusion.LocalLinkOrGateway, report.Conclusion);
        Assert.Contains("MultiTargetHintGatewayIssue", report.HintKeys);
    }

    [Fact]
    public async Task RunAsync_GatewayOkPublicDown_ClassifiesUpstreamOrIsp()
    {
        var service = CreateService(
            new MultiTargetNetworkContext("WLAN", "192.168.1.1", ["192.168.1.1"]),
            pingRttByTarget: target => target == "192.168.1.1" ? 3.0 : null);

        var report = await service.RunAsync(new AppSettings(), new BurstPingOptions(Count: 4, IntervalMs: 1, TimeoutMs: 50));

        Assert.Equal(FaultLayerConclusion.UpstreamOrIsp, report.Conclusion);
        Assert.Contains("MultiTargetHintUpstreamIssue", report.HintKeys);
    }

    [Fact]
    public async Task RunAsync_IpOkDomainDnsFail_ClassifiesDnsResolution()
    {
        var settings = new AppSettings { CustomDiagnosticTargets = ["lab.internal.edu"] };
        var service = CreateService(
            new MultiTargetNetworkContext("WLAN", "192.168.1.1", ["223.5.5.5"]),
            pingRttByTarget: _ => 12.0,
            dnsResolver: (_, _) => Task.FromResult<(string?, double?)>((null, null)));

        var report = await service.RunAsync(settings, new BurstPingOptions(Count: 4, IntervalMs: 1, TimeoutMs: 50));

        Assert.Equal(FaultLayerConclusion.DnsResolution, report.Conclusion);
        Assert.Contains("MultiTargetHintDnsIssue", report.HintKeys);
    }

    [Fact]
    public async Task RunAsync_CustomTargetIcmpBlockedButHttpReachable_AddsIcmpBlockedHint()
    {
        var settings = new AppSettings { CustomDiagnosticTargets = ["https://service.lab.edu/health"] };
        var service = CreateService(
            new MultiTargetNetworkContext("WLAN", "192.168.1.1", ["223.5.5.5"]),
            pingRttByTarget: target => target == "10.99.0.10" ? null : 10.0,
            dnsResolver: (host, _) => Task.FromResult<(string?, double?)>(("10.99.0.10", 8.5)),
            httpProber: (_, _) => Task.FromResult(new MultiTargetHttpProbeResult(true, 200)));

        var report = await service.RunAsync(settings, new BurstPingOptions(Count: 4, IntervalMs: 1, TimeoutMs: 50));

        Assert.Equal(FaultLayerConclusion.SpecificTargetOnly, report.Conclusion);
        Assert.Contains("MultiTargetHintSpecificTarget", report.HintKeys);
        Assert.Contains("MultiTargetHintIcmpBlocked", report.HintKeys);
        var custom = report.Outcomes.Single(item => item.Spec.Kind == DiagnosticTargetKind.LabService);
        Assert.True(custom.HttpReachable);
        Assert.Equal(200, custom.HttpStatusCode);
    }

    [Fact]
    public async Task RunAsync_AllHealthy_ClassifiesHealthy()
    {
        var settings = new AppSettings { CustomDiagnosticTargets = ["10.0.0.8"] };
        var service = CreateService(
            new MultiTargetNetworkContext("WLAN", "192.168.1.1", ["223.5.5.5"]),
            pingRttByTarget: _ => 4.2);

        var report = await service.RunAsync(settings, new BurstPingOptions(Count: 4, IntervalMs: 1, TimeoutMs: 50));

        Assert.Equal(FaultLayerConclusion.Healthy, report.Conclusion);
        Assert.Contains("MultiTargetHintHealthy", report.HintKeys);
    }

    [Fact]
    public async Task RunAsync_DefaultTargetsWithoutCustomDomain_StillDetectsDnsResolutionFailure()
    {
        var service = CreateService(
            new MultiTargetNetworkContext("WLAN", "192.168.1.1", ["223.5.5.5"]),
            pingRttByTarget: _ => 8.0,
            dnsResolver: (_, _) => Task.FromResult<(string?, double?)>((null, null)));

        var report = await service.RunAsync(new AppSettings(), new BurstPingOptions(Count: 4, IntervalMs: 1, TimeoutMs: 50));

        Assert.Equal(FaultLayerConclusion.DnsResolution, report.Conclusion);
        Assert.Contains("MultiTargetHintDnsIssue", report.HintKeys);
    }

    [Fact]
    public async Task RunAsync_GatewayBlocksIcmpWhilePublicReachable_DoesNotFalseReportGatewayFault()
    {
        var service = CreateService(
            new MultiTargetNetworkContext("WLAN", "192.168.1.1", ["223.5.5.5"]),
            pingRttByTarget: target => target == "192.168.1.1" ? null : 10.0);

        var report = await service.RunAsync(new AppSettings(), new BurstPingOptions(Count: 4, IntervalMs: 1, TimeoutMs: 50));

        Assert.Equal(FaultLayerConclusion.Healthy, report.Conclusion);
        Assert.Contains("MultiTargetHintGatewayIcmpBlocked", report.HintKeys);
    }

    [Fact]
    public async Task RunAsync_CustomHttpServiceReturns503WhilePingOk_DoesNotReportHealthy()
    {
        var settings = new AppSettings { CustomDiagnosticTargets = ["https://service.lab.edu/health"] };
        var service = CreateService(
            new MultiTargetNetworkContext("WLAN", "192.168.1.1", ["223.5.5.5"]),
            pingRttByTarget: _ => 6.0,
            httpProber: (_, _) => Task.FromResult(new MultiTargetHttpProbeResult(false, 503, "HTTP 503")));

        var report = await service.RunAsync(settings, new BurstPingOptions(Count: 4, IntervalMs: 1, TimeoutMs: 50));

        Assert.Equal(FaultLayerConclusion.SpecificTargetOnly, report.Conclusion);
        Assert.Contains("MultiTargetHintHttpFailed", report.HintKeys);
    }

    [Fact]
    public async Task RunAsync_LocalDnsIs223555AndOnly1111Drops_DoesNotFalseReportUpstreamOutage()
    {
        // 与真实截图场景一致：网关、223.5.5.5(同时作为本机DNS)、119.29.29.29 与域名参照均 0% 丢包，仅 1.1.1.1 100% 丢包。
        var service = CreateService(
            new MultiTargetNetworkContext("WLAN", "192.168.31.1", ["223.5.5.5"]),
            pingRttByTarget: target => target == "1.1.1.1" ? null : 11.0,
            dnsResolver: (_, _) => Task.FromResult<(string?, double?)>(("23.197.226.104", 17.0)));

        var report = await service.RunAsync(new AppSettings(), new BurstPingOptions(Count: 4, IntervalMs: 1, TimeoutMs: 50));

        Assert.NotEqual(FaultLayerConclusion.UpstreamOrIsp, report.Conclusion);
        Assert.Equal(FaultLayerConclusion.MixedOrInconclusive, report.Conclusion);
        Assert.Contains("MultiTargetHintPartialPublicIssue", report.HintKeys);
    }

    private static MultiTargetDiagnosticService CreateService(
        MultiTargetNetworkContext context,
        Func<string, double?> pingRttByTarget,
        Func<string, CancellationToken, Task<(string? Address, double? LatencyMs)>>? dnsResolver = null,
        Func<string, CancellationToken, Task<MultiTargetHttpProbeResult>>? httpProber = null)
    {
        var ping = new GatewayBurstPingService((target, _, _) => Task.FromResult(pingRttByTarget(target)));
        return new MultiTargetDiagnosticService(
            pingService: ping,
            networkContextReader: () => context,
            dnsResolver: dnsResolver ?? ((host, _) => Task.FromResult<(string?, double?)>(("10.0.0.1", 5.0))),
            httpProber: httpProber ?? ((_, _) => Task.FromResult(new MultiTargetHttpProbeResult(false, null, "n/a"))));
    }
}
