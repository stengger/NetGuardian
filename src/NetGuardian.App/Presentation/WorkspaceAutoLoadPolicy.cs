using System;

namespace NetGuardian.App.Presentation;

internal enum WorkspacePageKind
{
    Other,
    Wifi,
    Quality,
    IpInfo,
    MultiTarget,
    UnattendedHealth,
    AdapterConfig,
    DnsConfig,
    HostsConfig,
    ConfigDiff,
    DiagnosticReport
}

/// <summary>统一判定各子页在切页或换网时是否应自动加载，确保防抖、缓存有效、不无限重试且不误触高开销操作。</summary>
internal static class WorkspaceAutoLoadPolicy
{
    public static readonly TimeSpan LocalSnapshotCache = TimeSpan.FromSeconds(4);
    public static readonly TimeSpan ConfigSnapshotCache = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan WifiCacheRefreshInterval = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan WifiAutoScanCache = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan MultiTargetAutoCache = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan UnattendedHealthCache = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan AutoFailureCooldown = TimeSpan.FromSeconds(30);

    public static bool ShouldRefreshLocalSnapshot(DateTimeOffset? capturedAt, long capturedGen, long currentGen, DateTimeOffset now) =>
        capturedAt is null || capturedGen != currentGen || now - capturedAt.Value >= LocalSnapshotCache;

    public static bool ShouldRefreshConfigSnapshot(DateTimeOffset? capturedAt, long capturedGen, long currentGen, DateTimeOffset now) =>
        capturedAt is null || capturedGen != currentGen || now - capturedAt.Value >= ConfigSnapshotCache;

    public static bool HasValidLiveWifiScan(DateTimeOffset? lastActiveScanAt, long lastActiveScanGen, long currentGen, DateTimeOffset now) =>
        lastActiveScanAt is { } completed && lastActiveScanGen == currentGen && now - completed < WifiAutoScanCache;

    public static bool ShouldLoadCachedWifi(DateTimeOffset? loadedAt, long loadedGen, long currentGen, DateTimeOffset now) =>
        loadedAt is null || loadedGen != currentGen || now - loadedAt.Value >= WifiCacheRefreshInterval;

    public static bool ShouldLoadCachedWifi(
        DateTimeOffset? loadedAt,
        long loadedGen,
        DateTimeOffset? lastActiveScanAt,
        long lastActiveScanGen,
        long currentGen,
        DateTimeOffset now)
    {
        // 同网络代次内仍在 60 秒实时扫描有效期时，禁止 15 秒缓存刷新覆盖完整实时列表。
        if (HasValidLiveWifiScan(lastActiveScanAt, lastActiveScanGen, currentGen, now)) return false;
        return ShouldLoadCachedWifi(loadedAt, loadedGen, currentGen, now);
    }

    public static bool ShouldAutoScanWifi(
        bool autoEnabled,
        bool peerSamplingActive,
        DateTimeOffset? lastActiveScanAt,
        long lastActiveScanGen,
        DateTimeOffset? failedAt,
        long failedGen,
        long currentGen,
        DateTimeOffset now)
    {
        if (!autoEnabled || peerSamplingActive) return false;
        if (HasValidLiveWifiScan(lastActiveScanAt, lastActiveScanGen, currentGen, now))
            return false;
        if (failedAt is { } failed && failedGen == currentGen && now - failed < AutoFailureCooldown)
            return false;
        return true;
    }

    public static bool ShouldAutoRunMultiTarget(
        bool autoEnabled,
        DateTimeOffset? completedAt,
        long completedGen,
        DateTimeOffset? failedAt,
        long failedGen,
        long currentGen,
        DateTimeOffset now)
    {
        if (!autoEnabled) return false;
        if (completedAt is { } completed && completedGen == currentGen && now - completed < MultiTargetAutoCache)
            return false;
        if (failedAt is { } failed && failedGen == currentGen && now - failed < AutoFailureCooldown)
            return false;
        return true;
    }

    public static bool ShouldAutoRunUnattendedHealth(DateTimeOffset? completedAt, DateTimeOffset? failedAt, DateTimeOffset now)
    {
        if (failedAt is { } failed && now - failed < AutoFailureCooldown) return false;
        return completedAt is null || now - completedAt.Value >= UnattendedHealthCache;
    }

    public static bool ShouldAutoQueryPublicIp(
        bool autoEnabled,
        bool hasValidCache,
        DateTimeOffset? failedAt,
        long failedGen,
        long currentGen,
        DateTimeOffset now)
    {
        if (!autoEnabled || hasValidCache) return false;
        if (failedAt is { } failed && failedGen == currentGen && now - failed < AutoFailureCooldown) return false;
        return true;
    }

    public static bool ShouldAutoPreviewQuality(QualityCheckPhase phase, bool hasMonitorReport) =>
        phase == QualityCheckPhase.Idle && hasMonitorReport;

    public static bool ShouldAutoPreviewDiagnosticReport(bool hasFullReport, bool isBusy, DiagnosticPhase phase, bool hasMonitorReport) =>
        !hasFullReport && !isBusy && phase == DiagnosticPhase.Idle && hasMonitorReport;
}
