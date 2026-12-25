using System;
using System.Collections.Generic;
using NetGuardian.Core.Models;

namespace NetGuardian.Core.Wifi;

public enum WifiScanStatus { Completed, Failed, TimedOut }

public sealed record WifiRecoveryScan(WifiScanStatus Status, IReadOnlyList<WifiNetwork> Networks);

public enum WifiLiveScanSource { Fresh, CachedFallback, Failed, TimedOut }

public sealed record WifiLiveScanResult(WifiLiveScanSource Source, IReadOnlyList<WifiNetwork> Networks, string? Error = null);

public sealed record WifiProfileBackup(
    Guid InterfaceGuid,
    string ProfileName,
    string Ssid,
    string OriginalXml,
    uint OriginalFlags,
    bool OriginalAutoConnect);

public sealed record WifiSavedProfileHandle(
    Guid InterfaceGuid,
    string ProfileName,
    string Ssid,
    bool CreatedNew,
    WifiProfileBackup? Backup = null);

public sealed record WifiProfileDeleteResult(bool Deleted, string? Error = null);
