using System;
using System.Collections.Generic;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Models;
using NetGuardian.Core.Monitoring;

namespace NetGuardian.App.Presentation;

/// <summary>在异常状态下构建简明的恢复等待原因与设备故障持续时长提示，避免把冷却等待误认为卡死。</summary>
internal static class RecoveryWaitPresentation
{
    public static string? BuildHint(
        NetworkState state,
        MonitorPolicy policy,
        int failedRounds,
        DateTimeOffset? deviceFaultSinceUtc,
        DateTimeOffset? recoveryCooldownUntilUtc,
        DateTimeOffset? highRiskCooldownUntilUtc,
        DateTimeOffset nowUtc,
        Localizer localizer)
    {
        if (state == NetworkState.Healthy) return null;

        var parts = new List<string>(2);
        if (state == NetworkState.AdapterFault && deviceFaultSinceUtc is { } since && nowUtc > since)
        {
            parts.Add(string.Format(
                localizer.T("RecoveryWaitDeviceFaultDuration"),
                FormatCompactDuration(nowUtc - since, localizer)));
        }

        if (policy.IsRecoverySuppressed(nowUtc.ToLocalTime(), out var suppressReason))
        {
            parts.Add(string.Format(localizer.T("RecoveryWaitSuppressed"), suppressReason));
        }
        else if (highRiskCooldownUntilUtc is { } hrUntil && hrUntil > nowUtc && RecoveryPlanner.IsDeviceLayerFailure(state))
        {
            parts.Add(string.Format(
                localizer.T("RecoveryWaitHighRiskCooldown"),
                FormatCompactDuration(hrUntil - nowUtc, localizer)));
        }
        else if (recoveryCooldownUntilUtc is { } rcUntil && rcUntil > nowUtc)
        {
            var remaining = FormatCompactDuration(rcUntil - nowUtc, localizer);
            if (policy.EnableHighRiskRecovery && RecoveryPlanner.IsDeviceLayerFailure(state))
            {
                var target = state == NetworkState.AdapterFault ? 1 : policy.HighRiskAfterFailedRounds;
                parts.Add(string.Format(localizer.T("RecoveryWaitCooldownRounds"), remaining, failedRounds, target));
            }
            else
            {
                parts.Add(string.Format(localizer.T("RecoveryWaitCooldownSimple"), remaining));
            }
        }
        else if (state == NetworkState.AdapterFault && !policy.EnableHighRiskRecovery)
        {
            parts.Add(localizer.T("RecoveryWaitHighRiskDisabled"));
        }

        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    internal static string FormatCompactDuration(TimeSpan duration, Localizer localizer)
    {
        var totalSeconds = Math.Max(1, (int)Math.Ceiling(duration.TotalSeconds));
        var isZh = localizer.Language.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        if (totalSeconds < 60)
            return isZh ? $"{totalSeconds} 秒" : $"{totalSeconds}s";
        var minutes = totalSeconds / 60;
        var seconds = totalSeconds % 60;
        if (minutes < 60)
            return seconds == 0
                ? (isZh ? $"{minutes} 分" : $"{minutes}m")
                : (isZh ? $"{minutes} 分 {seconds} 秒" : $"{minutes}m {seconds}s");
        var hours = minutes / 60;
        var remMinutes = minutes % 60;
        return remMinutes == 0
            ? (isZh ? $"{hours} 小时" : $"{hours}h")
            : (isZh ? $"{hours} 小时 {remMinutes} 分" : $"{hours}h {remMinutes}m");
    }
}
