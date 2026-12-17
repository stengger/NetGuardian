using NetGuardian.Core.Optimization;

namespace NetGuardian.Core.Diagnostics;

public enum DiagnosticTargetKind
{
    Gateway,
    DnsServer,
    PublicProbe,
    CustomHost,
    LabService
}

public enum FaultLayerConclusion
{
    Healthy,
    LocalLinkOrGateway,
    DnsResolution,
    UpstreamOrIsp,
    SpecificTargetOnly,
    MixedOrInconclusive
}

public sealed record DiagnosticTargetSpec(
    string Label,
    string RawTarget,
    string PingHost,
    DiagnosticTargetKind Kind,
    string? HttpUrl = null,
    bool IsPublicReference = false);

public sealed record MultiTargetNetworkContext(
    string? AdapterName,
    string? DefaultGateway,
    IReadOnlyList<string> DnsServers);

public sealed record MultiTargetHttpProbeResult(
    bool Reachable,
    int? StatusCode,
    string? Error = null);

public sealed record TargetDiagnosticOutcome(
    DiagnosticTargetSpec Spec,
    string? ResolvedAddress,
    double? DnsLatencyMs,
    BurstPingResult Ping,
    bool? HttpReachable,
    int? HttpStatusCode,
    string? HttpError)
{
    public bool IsDomainTarget => !System.Net.IPAddress.TryParse(Spec.PingHost, out _);
    public bool DnsFailed => IsDomainTarget && string.IsNullOrWhiteSpace(ResolvedAddress);
}

public sealed record MultiTargetDiagnosticReport(
    DateTimeOffset StartedAtUtc,
    DateTimeOffset CompletedAtUtc,
    string? AdapterName,
    string? DefaultGateway,
    IReadOnlyList<TargetDiagnosticOutcome> Outcomes,
    FaultLayerConclusion Conclusion,
    IReadOnlyList<string> HintKeys);
