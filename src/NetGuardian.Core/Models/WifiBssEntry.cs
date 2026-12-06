namespace NetGuardian.Core.Models;

public sealed record WifiBssEntry(
    string Ssid,
    string Bssid,
    string Band,
    int FrequencyMhz,
    int PrimaryChannel,
    int CenterChannel,
    int ChannelWidthMhz,
    int CoveredChannelStart,
    int CoveredChannelEnd,
    int RssiDbm,
    int LinkQualityPercent,
    string PhyType,
    bool IsCurrentConnection,
    int? SecondaryCenterChannel = null);
