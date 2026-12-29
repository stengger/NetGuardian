namespace NetGuardian.Core.Wifi;

public sealed record WifiConnectionInfo(bool ReadSucceeded, bool Connected, string? Ssid = null,
    string? AdapterName = null, int? SignalPercent = null, string? Authentication = null,
    string? Encryption = null, string? Ipv4 = null, string? Error = null,
    string? Bssid = null, string? RadioType = null, string? Band = null,
    int? Channel = null, double? ReceiveRateMbps = null, double? TransmitRateMbps = null)
{
    // 仅供恢复原关联使用。未加入本地恢复列表的网络，其 Windows 配置名也可能与 SSID 不同。
    [System.Text.Json.Serialization.JsonIgnore]
    public string? WindowsProfileName { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool BandInferred { get; init; }
}
