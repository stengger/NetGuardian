namespace NetGuardian.Core.Diagnostics;

public enum ConfigDiffImpact
{
    Low,
    Medium,
    High
}

public sealed record AdapterConfigRecord(
    string AdapterName,
    string Status,
    string? Gateway,
    IReadOnlyList<string> DnsServers,
    bool? DhcpEnabled,
    int? Mtu,
    int? Ipv4Metric,
    string? DriverVersion,
    string? DriverDate);

public sealed record ProxyVpnSummaryRecord(
    bool SystemProxyEnabled,
    string? SystemProxyServer,
    string? AutoConfigUrl,
    IReadOnlyList<string> EnvProxyVariables,
    IReadOnlyList<string> ActiveVpnInterfaces,
    IReadOnlyDictionary<string, string>? EnvProxyFingerprints = null);

public sealed record HostsSnapshotRecord(
    bool ReadSucceeded,
    int CustomEntryCount,
    string? EffectiveSha256,
    IReadOnlyList<HostsMappingRecord> CustomMappings,
    bool Truncated = false);

public sealed record HostsMappingRecord(string Hostname, string IpAddress);

public sealed record ServiceStateRecord(string ServiceName, string State, string StartMode);

public sealed record PowerAndServicesRecord(
    int? AcSleepTimeoutSeconds,
    int? AcWifiPowerSavingMode,
    bool? WifiAllowPowerOffToSavePower,
    IReadOnlyList<ServiceStateRecord> Services);

public sealed record NetworkConfigSnapshot(
    int SchemaVersion,
    string SnapshotId,
    DateTimeOffset CapturedAtUtc,
    string Label,
    bool IsPinnedBaseline,
    string? DefaultRouteAdapterName,
    string? DefaultGateway,
    IReadOnlyList<AdapterConfigRecord> Adapters,
    ProxyVpnSummaryRecord ProxyAndVpn,
    IReadOnlyDictionary<string, string> WifiTuningProperties,
    HostsSnapshotRecord Hosts,
    PowerAndServicesRecord PowerAndServices);

public sealed class NetworkConfigSnapshotCollection
{
    public int SchemaVersion { get; set; } = 1;
    public NetworkConfigSnapshot? PinnedBaseline { get; set; }
    public List<NetworkConfigSnapshot> History { get; set; } = [];
}

public sealed record ConfigDiffItem(
    string CategoryKey,
    string Target,
    string FieldKey,
    string BaselineValue,
    string CurrentValue,
    ConfigDiffImpact Impact,
    string HintKey);

public sealed record NetworkConfigDiffReport(
    NetworkConfigSnapshot Baseline,
    NetworkConfigSnapshot Current,
    IReadOnlyList<ConfigDiffItem> Changes)
{
    public int HighImpactCount => Changes.Count(item => item.Impact == ConfigDiffImpact.High);
    public int MediumImpactCount => Changes.Count(item => item.Impact == ConfigDiffImpact.Medium);
    public int LowImpactCount => Changes.Count(item => item.Impact == ConfigDiffImpact.Low);
}
