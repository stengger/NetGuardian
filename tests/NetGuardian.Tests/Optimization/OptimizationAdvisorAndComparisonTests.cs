using NetGuardian.Core.Models;
using NetGuardian.Core.Optimization;
using NetGuardian.Core.Wifi;
using Xunit;

namespace NetGuardian.Tests.Optimization;

public sealed class OptimizationAdvisorAndComparisonTests
{
    [Fact]
    public void 网关采样随快照往返且兼容旧快照()
    {
        var path = Path.Combine(Path.GetTempPath(), $"optimization-{Guid.NewGuid():N}.json");
        var store = new OptimizationComparisonStore(path);
        try
        {
            File.WriteAllText(path, """{"baseline":{"sampledAt":"1970-01-01T00:00:00Z"}}""");
            Assert.Null(store.Load().Baseline!.GatewaySamples);
            BurstPingSample[] samples = [new(1, TimeSpan.Zero, 2.5), new(2, TimeSpan.FromMilliseconds(100), null)];
            var gateway = GatewayBurstPingService.Summarize("192.168.1.1", DateTimeOffset.UnixEpoch, samples);
            var snapshot = new OptimizationAssessment(null, null, gateway, null, []).CreateSnapshot(DateTimeOffset.UnixEpoch);
            store.Save(new(snapshot, snapshot));
            var loaded = store.Load();
            Assert.Equal(samples, loaded.Baseline!.GatewaySamples);
            Assert.Equal(samples, loaded.Current!.GatewaySamples);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void 前后对比保留未舍入百分比及缺失值()
    {
        var baseline = new OptimizationSnapshot(DateTimeOffset.UnixEpoch, GatewayAvgMs: 22.62, PacketLossPercent: 0, RssiDbm: -67);
        var current = baseline with { GatewayAvgMs = 2.77, PacketLossPercent = 2, RssiDbm = -57 };
        var comparison = OptimizationComparisonCalculator.Compare(baseline, current);
        var latency = comparison.Metrics.Single(item => item.Metric == OptimizationMetric.GatewayAvgMs);
        Assert.Equal(-87.8, latency.PercentChange!.Value, 1);
        Assert.Null(comparison.Metrics.Single(item => item.Metric == OptimizationMetric.PacketLossPercent).PercentChange);
        Assert.Equal(10, comparison.Metrics.Single(item => item.Metric == OptimizationMetric.RssiDbm).Change);
    }

    [Fact]
    public void 综合建议提供分类双语和结构化动作()
    {
        var connection = new WifiConnectionInfo(true, true, "主网", Bssid: "AA:BB:CC:00:00:01");
        var spectrum = new ChannelSpectrumAnalyzer().Analyze(
            [ChannelSpectrumAnalyzerTests.Entry("主网", connection.Bssid!, "5 GHz", 48, -57, 36, 48, 80),
             ChannelSpectrumAnalyzerTests.Entry("邻网", "DD:EE:FF:00:00:01", "5 GHz", 36, -52, 36, 64, 160)], connection);
        var dns = new DnsBenchmarkResult(DateTimeOffset.UnixEpoch, "example.com", [],
            new("223.5.5.5", "阿里 DNS", false, 3, 3, 0, 5, 5, 5));
        var assessment = new WifiOptimizationAdvisor().Assess(connection, spectrum, null, dns, gatewayAddress: "192.168.1.1");

        Assert.Contains(assessment.Recommendations, item => item.Category == OptimizationCategory.RouterGuidance &&
            item.ActionKind == OptimizationActionKind.OpenGateway);
        Assert.Contains(assessment.Recommendations, item => item.Category == OptimizationCategory.LocalAction &&
            item.ActionKind == OptimizationActionKind.ApplyDns && item.ActionPayload?.DnsAddress == "223.5.5.5");
        Assert.All(assessment.Recommendations, item => Assert.NotEqual(item.Message.Zh, item.Message.En));
    }

    [Fact]
    public void 快照可以原子替换并读取()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var store = new OptimizationComparisonStore(Path.Combine(directory, "optimization-snapshots.json"));
        try
        {
            Assert.Equal(new OptimizationSnapshots(), store.Load());
            var snapshot = new OptimizationSnapshot(DateTimeOffset.UnixEpoch, Ssid: "测试网络", GatewayAvgMs: 22.62);
            store.Save(new(snapshot));
            store.Save(new(snapshot, snapshot with { GatewayAvgMs = 2.77 }));
            var loaded = new OptimizationComparisonStore(store.Path).Load();
            Assert.Equal(snapshot, loaded.Baseline);
            Assert.Equal(2.77, loaded.Current!.GatewayAvgMs);
            Assert.Single(Directory.GetFiles(directory));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Markdown脱敏支持隐藏BSSID后缀并清洗已知秘密()
    {
        var baseline = new OptimizationSnapshot(DateTimeOffset.UnixEpoch, Ssid: "token=secret42", Bssid: "AA:BB:CC:DD:EE:FF", GatewayAvgMs: 22.62);
        var current = baseline with { GatewayAvgMs = 2.77 };
        var comparison = OptimizationComparisonCalculator.Compare(baseline, current);
        var report = OptimizationReportFormatter.FormatComparison(comparison, new(HideBssidSuffix: true, KnownSecrets: ["secret42"]));

        Assert.Contains("-87.8%", report);
        Assert.Contains("AA:BB:CC:XX:XX:XX", report);
        Assert.DoesNotContain("DD:EE:FF", report);
        Assert.DoesNotContain("secret42", report);
        Assert.Contains(baseline.Bssid!, OptimizationReportFormatter.FormatComparison(comparison, new(HideBssidSuffix: false)));
    }
}
