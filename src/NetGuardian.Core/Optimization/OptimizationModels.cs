using NetGuardian.Core.Wifi;

namespace NetGuardian.Core.Optimization;

public sealed record LocalizedOptimizationText(string Zh, string En)
{
    public string InLanguage(bool english) => english ? En : Zh;
}

public enum OptimizationSeverity { Critical, Warning, Info, Good }

public enum OptimizationCategory { LocalAction, RouterGuidance }

public enum OptimizationActionKind { None, ApplyDns, SwitchWifi, OpenGateway }

public sealed record OptimizationActionPayload(string? DnsAddress = null, string? WifiProfileName = null,
    string? GatewayAddress = null, string? AdapterName = null);

public sealed record OptimizationRecommendation(OptimizationSeverity Severity, OptimizationCategory Category,
    LocalizedOptimizationText Message, OptimizationActionKind ActionKind = OptimizationActionKind.None,
    OptimizationActionPayload? ActionPayload = null);

public sealed record SavedVisibleWifi(string Ssid, string ProfileName);

public sealed record OptimizationAssessment(WifiConnectionInfo? Connection, SpectrumAnalysisResult? Spectrum,
    BurstPingResult? Gateway, DnsBenchmarkResult? Dns, IReadOnlyList<OptimizationRecommendation> Recommendations)
{
    public OptimizationSnapshot CreateSnapshot(DateTimeOffset? sampledAt = null) => new(
        sampledAt ?? DateTimeOffset.UtcNow, Connection?.Ssid ?? Spectrum?.CurrentBss?.Ssid,
        Spectrum?.CurrentBss?.Bssid ?? Connection?.Bssid, Spectrum?.CurrentBss?.Band ?? Connection?.Band,
        Spectrum?.CurrentBss?.PrimaryChannel ?? Connection?.Channel, Spectrum?.CurrentBss?.ChannelWidthMhz,
        Gateway?.AvgMs, Gateway?.MaxMs, Gateway?.StdDevMs, Gateway?.PacketLossPercent, Spectrum?.CurrentBss?.RssiDbm,
        Connection?.ReceiveRateMbps, Connection?.TransmitRateMbps,
        Spectrum?.CurrentBss is null ? null : Spectrum.StrongInterferers.Count, Gateway?.Samples);
}

public sealed record OptimizationSnapshot(DateTimeOffset SampledAt, string? Ssid = null, string? Bssid = null,
    string? Band = null, int? PrimaryChannel = null, int? ChannelWidthMhz = null, double? GatewayAvgMs = null,
    double? GatewayMaxMs = null, double? GatewayStdDevMs = null, double? PacketLossPercent = null, int? RssiDbm = null,
    double? ReceiveRateMbps = null, double? TransmitRateMbps = null, int? StrongInterfererCount = null,
    IReadOnlyList<BurstPingSample>? GatewaySamples = null);

public sealed record OptimizationSnapshots(OptimizationSnapshot? Baseline = null, OptimizationSnapshot? Current = null,
    RoamingStabilitySummary? LatestRoaming = null);

public enum OptimizationMetric
{
    GatewayAvgMs, GatewayMaxMs, GatewayStdDevMs, PacketLossPercent, RssiDbm, ReceiveRateMbps, TransmitRateMbps, StrongInterfererCount
}

public sealed record MetricDelta(OptimizationMetric Metric, double? Before, double? After, double? Change, double? PercentChange);

public sealed record OptimizationComparison(OptimizationSnapshot Baseline, OptimizationSnapshot Current, IReadOnlyList<MetricDelta> Metrics);
