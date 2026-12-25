using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NetGuardian.Core.Connectivity;
using NetGuardian.Core.Models;
using NetGuardian.Core.Monitoring;
using NetGuardian.Core.Settings;

namespace NetGuardian.Core.Wifi;

public sealed record WifiDirectConnectRequest(
    string Ssid,
    string Authentication,
    bool IsSecure,
    string? Password,
    bool AddToRecoveryList,
    bool ExistingInRecoveryList,
    string? ExistingProfileName,
    bool ExistingParticipatesInRecovery);

public enum WifiDirectConnectFailureKind
{
    None,
    UnsupportedSecurity,
    InvalidPassword,
    InventoryUnavailable,
    ExistingSecurityMismatch,
    CancelledByUser,
    SaveProfileFailed,
    ConnectionFailed,
    LocalSettingsSaveFailed
}

public sealed record WifiDirectConnectResult(
    bool Connected,
    WifiDirectConnectFailureKind FailureKind = WifiDirectConnectFailureKind.None,
    ConnectivityReport? Report = null,
    string? Error = null,
    string? CommittedProfileName = null,
    bool? CommittedWindowsAutoConnect = null,
    AppSettings? SavedSettingsSnapshot = null,
    IReadOnlyList<string>? CleanupWarnings = null,
    bool TouchedWindowsProfile = false);

/// <summary>
/// 事务化 Wi-Fi 直连服务：
/// 1. 核实既有 Windows 无线配置清点，禁止枚举失败时盲写、覆盖不兼容认证类型或同名不同 SSID 配置；
/// 2. 写入新凭据/新配置前一律通过唯一手动临时配置验证（同 SSID 须确认并实测断开成功后再复验）；
/// 3. finally 内精确清理未提交的新建配置，或按备份还原被覆盖的既有系统配置，所有清理告警即时回调不因异常/取消丢失；
/// 4. 持久化配置快照保留告警密文与其他条目的运行时模式；写盘失败时按原始系统状态执行模式补偿并上报真实最终模式。
/// </summary>
public sealed class WifiDirectConnectTransaction(
    IWifiClient wifi,
    IConnectivityTester connectivityTester,
    TimeSpan? connectionTimeout = null,
    TimeSpan? pollInterval = null,
    TimeSpan? disconnectPollDelay = null)
{
    private readonly ManualWifiConnector _connector = new(wifi, connectivityTester)
    {
        ConnectionTimeout = connectionTimeout ?? TimeSpan.FromSeconds(25),
        PollInterval = pollInterval ?? TimeSpan.FromMilliseconds(500)
    };
    private readonly TimeSpan _disconnectPollDelay = disconnectPollDelay ?? TimeSpan.FromMilliseconds(200);

    public async Task<WifiDirectConnectResult> ExecuteAsync(
        WifiDirectConnectRequest request,
        AppSettings currentSettings,
        IReadOnlyList<WifiProfile> currentProfiles,
        Action<AppSettings> saveSettings,
        Func<string?, string, Task<bool>> confirmSameSsidReconnectAsync,
        CancellationToken cancellationToken,
        Action<string>? onWarning = null)
    {
        var cleanupWarnings = new List<string>();
        void RecordWarning(string warning)
        {
            cleanupWarnings.Add(warning);
            onWarning?.Invoke(warning);
        }

        var targetSsid = request.Ssid;
        var authKind = WifiAuthenticationPolicy.Classify(request.Authentication, request.IsSecure);
        if (authKind == WifiAuthKind.Unsupported)
        {
            return new(false, WifiDirectConnectFailureKind.UnsupportedSecurity,
                Error: $"暂不支持直连“{request.Authentication}”认证类型，请先通过 Windows 系统 Wi-Fi 连接。");
        }

        if (!WifiAuthenticationPolicy.IsPasswordValid(authKind, request.Password))
        {
            return new(false, WifiDirectConnectFailureKind.InvalidPassword,
                Error: authKind == WifiAuthKind.Open ? "开放网络不需要密码。" : "请输入有效密码（不可全为空格）。");
        }

        var inventory = await wifi.GetSavedProfilesAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (!inventory.Success)
        {
            return new(false, WifiDirectConnectFailureKind.InventoryUnavailable,
                Error: string.IsNullOrWhiteSpace(inventory.Error)
                    ? "无法核实 Windows 既有无线配置，已中止直连写入以防覆盖原配置。"
                    : $"无法核实 Windows 既有无线配置（{inventory.Error}），已中止直连写入以防覆盖原配置。");
        }

        var existingWinBySsid = inventory.Profiles.FirstOrDefault(p =>
            RecoveryPlanner.SsidEquals(p.Ssid, targetSsid)
            && !string.IsNullOrWhiteSpace(request.ExistingProfileName)
            && string.Equals(p.ProfileName, request.ExistingProfileName, StringComparison.OrdinalIgnoreCase))
            ?? inventory.Profiles.FirstOrDefault(p => RecoveryPlanner.SsidEquals(p.Ssid, targetSsid));

        var policySnapshot = currentSettings.CreateSnapshot().Policy;

        // 开放热点且系统已有同 SSID 配置：仅当原配置也是开放网络时直接复用，绝不覆盖加密配置。
        if (authKind == WifiAuthKind.Open && existingWinBySsid is not null)
        {
            var existingWinAuth = WifiAuthenticationPolicy.Classify(existingWinBySsid.Authentication);
            if (existingWinAuth != WifiAuthKind.Open)
            {
                return new(false, WifiDirectConnectFailureKind.ExistingSecurityMismatch,
                    Error: $"系统已存在同名加密配置“{existingWinBySsid.ProfileName}”（{existingWinBySsid.Authentication}），为防止覆盖原配置，请先在 Windows 中处理。");
            }

            var reuseProfile = new WifiProfile
            {
                Ssid = targetSsid,
                WindowsProfileName = existingWinBySsid.ProfileName,
                Security = "Open",
                CredentialSaved = true
            };
            var reuseResult = await _connector.ConnectAsync(reuseProfile, policySnapshot, cancellationToken);
            if (!reuseResult.Connected)
            {
                return new(false, WifiDirectConnectFailureKind.ConnectionFailed, reuseResult.Report, reuseResult.Error);
            }

            return PersistPostConnectSettings(
                request,
                currentSettings,
                currentProfiles,
                saveSettings,
                existingWinBySsid.ProfileName,
                existingWinBySsid.AutoConnect,
                reuseResult.Report,
                cleanupWarnings,
                RecordWarning,
                touchedWindowsProfile: false);
        }

        // 若系统已有同 SSID 配置且即将覆盖其凭据，须先核实原配置认证类型允许被个人直连覆盖（禁止覆盖企业网/802.1X/OWE）。
        if (existingWinBySsid is not null)
        {
            var existingWinAuth = WifiAuthenticationPolicy.Classify(existingWinBySsid.Authentication);
            if (existingWinAuth == WifiAuthKind.Unsupported)
            {
                return new(false, WifiDirectConnectFailureKind.ExistingSecurityMismatch,
                    Error: $"系统既有配置“{existingWinBySsid.ProfileName}”（{existingWinBySsid.Authentication}）不受直连管理，为防止破坏原配置，请通过 Windows 系统连接。");
            }
        }

        string finalProfileName;
        bool allowOverwrite;
        if (existingWinBySsid is not null)
        {
            finalProfileName = existingWinBySsid.ProfileName;
            allowOverwrite = true;
        }
        else
        {
            var preferredName = !string.IsNullOrWhiteSpace(request.ExistingProfileName)
                ? request.ExistingProfileName!
                : targetSsid;
            var nameConflictWithOtherSsid = inventory.Profiles.Any(p =>
                string.Equals(p.ProfileName, preferredName, StringComparison.OrdinalIgnoreCase)
                && !RecoveryPlanner.SsidEquals(p.Ssid, targetSsid));
            var conflictsWithTempNamespace = preferredName.StartsWith("NetGuardian-Verify-", StringComparison.OrdinalIgnoreCase);
            finalProfileName = nameConflictWithOtherSsid || conflictsWithTempNamespace
                ? ChooseUniqueProfileName(targetSsid, inventory.Profiles)
                : preferredName;
            allowOverwrite = false;
        }

        var finalAutomatic = request.AddToRecoveryList
            || (request.ExistingInRecoveryList && request.ExistingParticipatesInRecovery);

        var currentConnInfo = await wifi.GetConnectionInfoAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (!currentConnInfo.ReadSucceeded)
        {
            return new(false, WifiDirectConnectFailureKind.ConnectionFailed,
                Error: string.IsNullOrWhiteSpace(currentConnInfo.Error)
                    ? "无法核实当前无线连接状态，已中止直连验证以防误判。"
                    : $"无法核实当前无线连接状态（{currentConnInfo.Error}），已中止直连验证以防误判。");
        }
        var previousSsid = currentConnInfo.Connected ? currentConnInfo.Ssid : null;
        var sameSsid = RecoveryPlanner.SsidEquals(previousSsid, targetSsid);
        if (sameSsid)
        {
            var confirmed = await confirmSameSsidReconnectAsync(previousSsid, targetSsid);
            if (!confirmed)
            {
                return new(false, WifiDirectConnectFailureKind.CancelledByUser);
            }
        }

        var tempProfileName = $"NetGuardian-Verify-{Guid.NewGuid():N}";
        WifiSavedProfileHandle? tempHandle = null;
        WifiSavedProfileHandle? finalHandle = null;
        var committedFinal = false;
        var disconnectedPrevious = false;
        var touchedWindows = false;

        try
        {
            tempHandle = await wifi.SaveTemporaryProfileAsync(
                tempProfileName, targetSsid, request.Password, request.Authentication,
                existingWinBySsid?.InterfaceGuid, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (tempHandle is null)
            {
                return new(false, WifiDirectConnectFailureKind.SaveProfileFailed,
                    Error: wifi.LastProfileError ?? wifi.LastConnectionFailure ?? "创建临时验证配置失败。");
            }
            touchedWindows = true;

            if (sameSsid)
            {
                var disconnectRequested = await wifi.DisconnectAsync(cancellationToken);
                if (disconnectRequested) disconnectedPrevious = true;
                var confirmedDisconnected = disconnectRequested && await WaitUntilDisconnectedAsync(targetSsid, cancellationToken);
                if (!confirmedDisconnected)
                {
                    return new(false, WifiDirectConnectFailureKind.ConnectionFailed,
                        Error: "未能确认断开当前同名连接，已中止新凭据验证以防误判旧连接为成功。",
                        CleanupWarnings: cleanupWarnings, TouchedWindowsProfile: touchedWindows);
                }
            }

            var tempConnectProfile = new WifiProfile
            {
                Ssid = targetSsid,
                WindowsProfileName = tempHandle.ProfileName,
                Security = request.Authentication,
                CredentialSaved = true
            };
            var verifyResult = await _connector.ConnectAsync(
                tempConnectProfile, policySnapshot, cancellationToken, forceReconnect: true);
            cancellationToken.ThrowIfCancellationRequested();
            if (!verifyResult.Connected)
            {
                return new(false, WifiDirectConnectFailureKind.ConnectionFailed,
                    verifyResult.Report, verifyResult.Error, CleanupWarnings: cleanupWarnings, TouchedWindowsProfile: touchedWindows);
            }

            // 临时配置实测连接成功后，再在原接口提交正式配置（覆盖时自动捕获原配置备份）。
            finalHandle = await wifi.SaveFinalProfileAsync(
                finalProfileName,
                targetSsid,
                request.Password,
                request.Authentication,
                automatic: finalAutomatic,
                allowOverwrite: allowOverwrite,
                preferredInterfaceGuid: tempHandle.InterfaceGuid,
                cancellationToken: cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (finalHandle is null)
            {
                return new(false, WifiDirectConnectFailureKind.SaveProfileFailed,
                    verifyResult.Report, Error: wifi.LastProfileError ?? "保存正式无线配置失败，未覆盖或保留无效配置。",
                    CleanupWarnings: cleanupWarnings, TouchedWindowsProfile: touchedWindows);
            }

            await DeleteHandleBestEffortAsync(tempHandle, RecordWarning, TimeSpan.FromSeconds(5));
            tempHandle = null;

            var finalConnectProfile = new WifiProfile
            {
                Ssid = targetSsid,
                WindowsProfileName = finalHandle.ProfileName,
                Security = request.Authentication,
                CredentialSaved = true
            };
            var finalResult = await _connector.ConnectAsync(
                finalConnectProfile, policySnapshot, cancellationToken, forceReconnect: true);
            cancellationToken.ThrowIfCancellationRequested();
            if (!finalResult.Connected)
            {
                return new(false, WifiDirectConnectFailureKind.ConnectionFailed,
                    finalResult.Report, finalResult.Error, CleanupWarnings: cleanupWarnings, TouchedWindowsProfile: touchedWindows);
            }

            committedFinal = true;

            var persistOutcome = PersistPostConnectSettings(
                request,
                currentSettings,
                currentProfiles,
                saveSettings,
                finalHandle.ProfileName,
                finalAutomatic,
                finalResult.Report,
                cleanupWarnings,
                RecordWarning,
                touchedWindowsProfile: true);

            if (persistOutcome.FailureKind == WifiDirectConnectFailureKind.LocalSettingsSaveFailed)
            {
                var verifiedAutoConnect = finalAutomatic;
                // 依据实际创建/覆盖前的原始模式进行补偿，并同步返回补偿后的真实模式。
                bool? desiredRevertAuto = null;
                if (finalHandle.CreatedNew && finalAutomatic)
                {
                    desiredRevertAuto = false;
                }
                else if (!finalHandle.CreatedNew)
                {
                    var originalAuto = finalHandle.Backup?.OriginalAutoConnect ?? existingWinBySsid?.AutoConnect;
                    if (originalAuto is bool original && original != finalAutomatic)
                    {
                        desiredRevertAuto = original;
                    }
                }

                if (desiredRevertAuto is bool revertTo)
                {
                    try
                    {
                        using var revertCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        var reverted = await wifi.SaveFinalProfileAsync(
                            finalHandle.ProfileName, targetSsid, request.Password, request.Authentication,
                            automatic: revertTo, allowOverwrite: true, preferredInterfaceGuid: finalHandle.InterfaceGuid,
                            cancellationToken: revertCts.Token);
                        if (reverted is not null)
                        {
                            verifiedAutoConnect = revertTo;
                        }
                        else
                        {
                            RecordWarning($"本地设置保存失败后，未能将“{finalHandle.ProfileName}”恢复为{(revertTo ? "自动" : "手动")}连接模式。");
                        }
                    }
                    catch (Exception ex)
                    {
                        RecordWarning($"本地设置保存失败后回退连接模式异常：{ex.Message}");
                    }
                }

                if (!request.ExistingInRecoveryList && !request.AddToRecoveryList)
                {
                    RecordWarning($"本地排除列表未能写入磁盘，网络“{targetSsid}”虽已连接，但下次扫描或后台恢复仍可能将其视为未排除网络。");
                }

                return persistOutcome with { CommittedWindowsAutoConnect = verifiedAutoConnect };
            }

            return persistOutcome;
        }
        finally
        {
            if (tempHandle is not null)
            {
                await DeleteHandleBestEffortAsync(tempHandle, RecordWarning, TimeSpan.FromSeconds(5));
            }
            if (!committedFinal && finalHandle is not null)
            {
                if (finalHandle.CreatedNew)
                {
                    await DeleteHandleBestEffortAsync(finalHandle, RecordWarning, TimeSpan.FromSeconds(5));
                }
                else if (finalHandle.Backup is { } backup)
                {
                    await RestoreBackupBestEffortAsync(backup, RecordWarning, TimeSpan.FromSeconds(5));
                }
            }
            if (!committedFinal && disconnectedPrevious && !string.IsNullOrWhiteSpace(previousSsid))
            {
                try
                {
                    using var restoreCts = new CancellationTokenSource(TimeSpan.FromSeconds(cancellationToken.IsCancellationRequested ? 2 : 5));
                    var restored = existingWinBySsid is not null
                        ? await wifi.ConnectProfileAsync(existingWinBySsid.ProfileName, previousSsid, restoreCts.Token)
                        : await wifi.ConnectAsync(previousSsid, restoreCts.Token);
                    if (!restored)
                    {
                        RecordWarning($"凭据验证未通过或被取消后，尝试恢复原网络“{previousSsid}”未获系统接受（{wifi.LastConnectionFailure ?? "无详情"}）。");
                    }
                }
                catch (Exception ex)
                {
                    RecordWarning($"凭据验证未通过或被取消后，尝试恢复原网络“{previousSsid}”失败：{ex.Message}");
                }
            }
        }
    }

    private WifiDirectConnectResult PersistPostConnectSettings(
        WifiDirectConnectRequest request,
        AppSettings currentSettings,
        IReadOnlyList<WifiProfile> currentProfiles,
        Action<AppSettings> saveSettings,
        string committedProfileName,
        bool? committedAutomatic,
        ConnectivityReport? report,
        List<string> cleanupWarnings,
        Action<string> recordWarning,
        bool touchedWindowsProfile)
    {
        // 复用保留非序列化告警密文与其他条目运行时模式的快照方法。
        var snapshot = currentSettings.CreateSnapshot(currentProfiles);

        var existingInSnapshot = snapshot.Profiles.FirstOrDefault(p => RecoveryPlanner.SsidEquals(p.Ssid, request.Ssid));
        if (existingInSnapshot is not null)
        {
            existingInSnapshot.CredentialSaved = true;
            existingInSnapshot.Security = request.Authentication;
            existingInSnapshot.WindowsProfileName = committedProfileName;
            existingInSnapshot.WindowsAutoConnect = committedAutomatic;
            if (request.AddToRecoveryList)
            {
                existingInSnapshot.Enabled = true;
                existingInSnapshot.AutoConnect = true;
                snapshot.ExcludedWifiSsids.RemoveAll(item => RecoveryPlanner.SsidEquals(item, request.Ssid));
            }
        }
        else if (request.AddToRecoveryList)
        {
            snapshot.Profiles.Add(new WifiProfile
            {
                Ssid = request.Ssid,
                WindowsProfileName = committedProfileName,
                Priority = snapshot.Profiles.Count + 1,
                CredentialSaved = true,
                Security = request.Authentication,
                Enabled = true,
                AutoConnect = true,
                WindowsAutoConnect = committedAutomatic
            });
            snapshot.ExcludedWifiSsids.RemoveAll(item => RecoveryPlanner.SsidEquals(item, request.Ssid));
            for (var i = 0; i < snapshot.Profiles.Count; i++) snapshot.Profiles[i].Priority = i + 1;
        }
        else
        {
            if (!snapshot.ExcludedWifiSsids.Any(item => RecoveryPlanner.SsidEquals(item, request.Ssid)))
            {
                snapshot.ExcludedWifiSsids.Add(request.Ssid);
            }
        }

        try
        {
            saveSettings(snapshot);
        }
        catch (Exception ex)
        {
            if (!touchedWindowsProfile && !request.ExistingInRecoveryList && !request.AddToRecoveryList)
            {
                recordWarning($"本地排除列表未能写入磁盘，网络“{request.Ssid}”虽已连接，但下次扫描或后台恢复仍可能将其视为未排除网络。");
            }
            return new(
                Connected: true,
                FailureKind: WifiDirectConnectFailureKind.LocalSettingsSaveFailed,
                Report: report,
                Error: ex.Message,
                CommittedProfileName: committedProfileName,
                CommittedWindowsAutoConnect: committedAutomatic,
                SavedSettingsSnapshot: null,
                CleanupWarnings: cleanupWarnings,
                TouchedWindowsProfile: touchedWindowsProfile);
        }

        return new(
            Connected: true,
            FailureKind: WifiDirectConnectFailureKind.None,
            Report: report,
            CommittedProfileName: committedProfileName,
            CommittedWindowsAutoConnect: committedAutomatic,
            SavedSettingsSnapshot: snapshot,
            CleanupWarnings: cleanupWarnings,
            TouchedWindowsProfile: touchedWindowsProfile);
    }

    private async Task<bool> WaitUntilDisconnectedAsync(string ssid, CancellationToken cancellationToken)
    {
        for (var i = 0; i < 10; i++)
        {
            var info = await wifi.GetConnectionInfoAsync(cancellationToken);
            if (info.ReadSucceeded && (!info.Connected || !RecoveryPlanner.SsidEquals(info.Ssid, ssid)))
                return true;
            await Task.Delay(_disconnectPollDelay, cancellationToken);
        }
        var finalInfo = await wifi.GetConnectionInfoAsync(cancellationToken);
        return finalInfo.ReadSucceeded && (!finalInfo.Connected || !RecoveryPlanner.SsidEquals(finalInfo.Ssid, ssid));
    }

    private async Task DeleteHandleBestEffortAsync(WifiSavedProfileHandle handle, Action<string> recordWarning, TimeSpan timeout)
    {
        try
        {
            using var cts = new CancellationTokenSource(timeout);
            var outcome = await wifi.DeleteExactProfileAsync(handle, cts.Token);
            if (!outcome.Deleted)
            {
                recordWarning($"未能清理临时或未提交配置“{handle.ProfileName}”：{outcome.Error ?? "未知错误"}");
            }
        }
        catch (Exception ex)
        {
            recordWarning($"清理临时或未提交配置“{handle.ProfileName}”时发生异常：{ex.Message}");
        }
    }

    private async Task RestoreBackupBestEffortAsync(WifiProfileBackup backup, Action<string> recordWarning, TimeSpan timeout)
    {
        try
        {
            using var cts = new CancellationTokenSource(timeout);
            var outcome = await wifi.RestoreProfileBackupAsync(backup, cts.Token);
            if (!outcome.Deleted)
            {
                recordWarning($"未能还原覆盖前的原无线配置“{backup.ProfileName}”：{outcome.Error ?? "未知错误"}");
            }
        }
        catch (Exception ex)
        {
            recordWarning($"还原覆盖前的原无线配置“{backup.ProfileName}”时发生异常：{ex.Message}");
        }
    }

    private static string ChooseUniqueProfileName(string ssid, IReadOnlyList<SavedWifiProfile> existing)
    {
        var names = existing.Select(p => p.ProfileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var baseName = ssid.StartsWith("NetGuardian-Verify-", StringComparison.OrdinalIgnoreCase)
            ? $"NG-{ssid}"
            : ssid;
        if (!names.Contains(baseName) && !baseName.StartsWith("NetGuardian-Verify-", StringComparison.OrdinalIgnoreCase))
            return baseName;
        for (var i = 1; i <= 100; i++)
        {
            var candidate = $"{baseName} ({i})";
            if (!names.Contains(candidate)) return candidate;
        }
        return $"{baseName}-{Guid.NewGuid().ToString("N")[..8]}";
    }
}
