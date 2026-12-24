using System;

namespace NetGuardian.App.Presentation;

internal enum WorkspacePageKind
{
    Other,
    Quality,
    IpInfo,
    UnattendedHealth,
    AdapterConfig,
    DnsConfig,
    HostsConfig,
    ConfigDiff,
    DiagnosticReport
}

/// <summary>统一判定各只读子页在切页或换网时是否应自动加载，确保防抖、缓存有效、不无限重试且不误触主动测试。</summary>
internal static class WorkspaceAutoLoadPolicy
{
    public static readonly TimeSpan LocalSnapshotCache = TimeSpan.FromSeconds(4);
    public static readonly TimeSpan ConfigSnapshotCache = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan UnattendedHealthCache = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan AutoFailureCooldown = TimeSpan.FromSeconds(30);

    public static bool ShouldRefreshLocalSnapshot(DateTimeOffset? capturedAt, long capturedGen, long currentGen, DateTimeOffset now) =>
        capturedAt is null || capturedGen != currentGen || now - capturedAt.Value >= LocalSnapshotCache;

    public static bool ShouldRefreshConfigSnapshot(DateTimeOffset? capturedAt, long capturedGen, long currentGen, DateTimeOffset now) =>
        capturedAt is null || capturedGen != currentGen || now - capturedAt.Value >= ConfigSnapshotCache;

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

    public static bool ShouldAutoPreviewDiagnosticReport(bool hasFullReport, bool isBusy, bool hasMonitorReport) =>
        !hasFullReport && !isBusy && hasMonitorReport;
}
