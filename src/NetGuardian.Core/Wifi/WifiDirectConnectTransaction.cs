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
    bool ExistingParticipatesInRecovery,
    bool ReturnToPreviousNetwork = false,
    bool ConfirmBeforeTouch = false,
    string? ReplaceProfileSsid = null)
{
    // 预登记遇到已导入的同名网络时按编辑处理，只有直连对话框可以显式勾选启用已有网络。
    public static WifiDirectConnectRequest ForValidation(string ssid, string authentication, bool isSecure,
        string? password, WifiProfile? existing, string? replaceProfileSsid = null) =>
        new(ssid, authentication, isSecure, password,
            AddToRecoveryList: existing is null,
            ExistingInRecoveryList: existing is not null,
            ExistingProfileName: replaceProfileSsid is null ? existing?.ConnectionProfileName : null,
            ExistingParticipatesInRecovery: existing?.ParticipatesInRecovery ?? false,
            ReturnToPreviousNetwork: true, ConfirmBeforeTouch: true, ReplaceProfileSsid: replaceProfileSsid);
}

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

public enum WifiTransactionStage { Verifying, Saving, Cleaning, Restoring, Rechecking }

public sealed record WifiDirectConnectResult(
    bool Connected,
    WifiDirectConnectFailureKind FailureKind = WifiDirectConnectFailureKind.None,
    ConnectivityReport? Report = null,
    string? Error = null,
    string? CommittedProfileName = null,
    bool? CommittedWindowsAutoConnect = null,
    AppSettings? SavedSettingsSnapshot = null,
    IReadOnlyList<string>? CleanupWarnings = null,
    bool TouchedWindowsProfile = false,
    bool? RestoredPreviousNetwork = null,
    ConnectivityReport? TargetReport = null,
    string? PreviousSsid = null);

/// <summary>
/// 事务化 Wi-Fi 直连与凭据验证服务：
/// 1. 核实既有 Windows 无线配置清点，禁止枚举失败时盲写、覆盖不兼容认证类型或同名不同 SSID 配置；
/// 2. 写入新凭据/新配置前一律通过唯一手动临时配置验证（同 SSID 须确认并实测断开成功后再复验）；
/// 3. finally 内精确清理未提交的新建配置，或按备份还原被覆盖的既有系统配置，并在必要时尽力恢复验证前网络；
/// 4. 持久化配置快照保留告警密文与其他条目的运行时模式；写盘失败时按原始系统状态执行模式补偿并上报真实最终模式。
/// </summary>
public sealed class WifiDirectConnectTransaction(
    IWifiClient wifi,
    IConnectivityTester connectivityTester,
    TimeSpan? connectionTimeout = null,
    TimeSpan? pollInterval = null,
    TimeSpan? disconnectPollDelay = null,
    TimeSpan? restoreTimeout = null)
{
    private readonly ManualWifiConnector _connector = new(wifi, connectivityTester)
    {
        ConnectionTimeout = connectionTimeout ?? TimeSpan.FromSeconds(25),
        PollInterval = pollInterval ?? TimeSpan.FromMilliseconds(500)
    };
    private readonly TimeSpan _disconnectPollDelay = disconnectPollDelay ?? TimeSpan.FromMilliseconds(200);
    private readonly TimeSpan _restoreTimeout = restoreTimeout ?? TimeSpan.FromSeconds(10);

    public async Task<WifiDirectConnectResult> ExecuteAsync(
        WifiDirectConnectRequest request,
        AppSettings currentSettings,
        IReadOnlyList<WifiProfile> currentProfiles,
        Action<AppSettings> saveSettings,
        Func<string?, string, Task<bool>> confirmSameSsidReconnectAsync,
        CancellationToken cancellationToken,
        Action<string>? onWarning = null,
        Action<WifiTransactionStage>? onStage = null,
        CancellationToken cancelVerification = default)
    {
        var cleanupWarnings = new List<string>();
        void RecordWarning(string warning)
        {
            cleanupWarnings.Add(warning);
            try { onWarning?.Invoke(warning); }
            catch (Exception ex) { cleanupWarnings.Add($"无法展示操作警告（{ex.GetType().Name}）。"); }
        }

        // 窗口退出或进度控件不可用时，仍须完成临时配置清理、回滚与回切。
        void ReportStage(WifiTransactionStage stage)
        {
            try { onStage?.Invoke(stage); }
            catch (Exception ex)
            {
                onStage = null;
                RecordWarning($"无法更新 Wi-Fi 操作进度（{ex.GetType().Name}）。");
            }
        }

        var targetSsid = request.Ssid;
        var authKind = WifiAuthenticationPolicy.Classify(request.Authentication, request.IsSecure);
        if (authKind == WifiAuthKind.Unsupported)
        {
            var error = string.IsNullOrWhiteSpace(request.Authentication)
                ? "请填写支持的无线认证类型（如 Open、WPA2-Personal、WPA3-Personal）。"
                : $"暂不支持直连“{request.Authentication}”认证类型，请先通过 Windows 系统 Wi-Fi 连接。";
            return new(false, WifiDirectConnectFailureKind.UnsupportedSecurity, Error: error);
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
        var finalAutomatic = request.AddToRecoveryList
            || (request.ExistingInRecoveryList && request.ExistingParticipatesInRecovery);
        var reuseOpen = authKind == WifiAuthKind.Open && existingWinBySsid is not null;

        // 若系统已有同 SSID 配置且即将覆盖其凭据，须先核实原配置认证类型允许被个人直连覆盖（禁止覆盖企业网/802.1X/OWE）。
        if (existingWinBySsid is not null)
        {
            var existingWinAuth = WifiAuthenticationPolicy.Classify(existingWinBySsid.Authentication);
            if (existingWinAuth == WifiAuthKind.Unsupported || (reuseOpen && existingWinAuth != WifiAuthKind.Open))
            {
                return new(false, WifiDirectConnectFailureKind.ExistingSecurityMismatch,
                    Error: $"系统既有配置“{existingWinBySsid.ProfileName}”（{existingWinBySsid.Authentication}）与当前操作不兼容，为防止破坏原配置，请通过 Windows 系统连接。");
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
        var previousProfileName = ResolvePreviousProfileName(previousSsid, inventory.Profiles, currentProfiles);
        var sameSsid = RecoveryPlanner.SsidEquals(previousSsid, targetSsid);
        if ((sameSsid && !reuseOpen) || request.ConfirmBeforeTouch)
        {
            var confirmed = await confirmSameSsidReconnectAsync(previousSsid, targetSsid);
            cancellationToken.ThrowIfCancellationRequested();
            if (!confirmed)
            {
                return new(false, WifiDirectConnectFailureKind.CancelledByUser);
            }
        }

        var tempProfileName = $"NetGuardian-Verify-{Guid.NewGuid():N}";
        WifiSavedProfileHandle? tempHandle = null;
        WifiSavedProfileHandle? finalHandle = null;
        var committedFinal = false;
        var touchedConnection = false;
        var touchedWindows = false;

        var shouldReturnToOtherPrevious = request.ReturnToPreviousNetwork && !sameSsid
            && !string.IsNullOrWhiteSpace(previousSsid);
        bool? restored = null;
        WifiDirectConnectResult result;
        // 用户只能取消临时验证。正式写入、补偿及回切仍服从程序退出令牌和原有超时。
        using var verification = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, cancelVerification);
        var verificationToken = verification.Token;
        var saving = false;
        void BeginSave()
        {
            verificationToken.ThrowIfCancellationRequested();
            saving = true;
            ReportStage(WifiTransactionStage.Saving);
        }

        try
        {
            ReportStage(WifiTransactionStage.Verifying);
            verificationToken.ThrowIfCancellationRequested();
            result = reuseOpen
                ? await ReuseOpenAsync(existingWinBySsid!)
                : await VerifyAndSaveAsync();
            if (!saving) verificationToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (!saving && cancelVerification.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            result = new(false, WifiDirectConnectFailureKind.CancelledByUser, TouchedWindowsProfile: touchedWindows);
        }
        finally
        {
            ReportStage(WifiTransactionStage.Cleaning);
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
            if (touchedConnection && (!committedFinal || shouldReturnToOtherPrevious)
                && !string.IsNullOrWhiteSpace(previousSsid))
            {
                ReportStage(WifiTransactionStage.Restoring);
                restored = await RestorePreviousNetworkAsync(previousSsid, previousProfileName, RecordWarning, cancellationToken);
            }
        }

        // 回切只证明已重新关联。复测出口，期间若又发生切换，不发布任何过期报告。
        var targetReport = result.Report is { } target && RecoveryPlanner.SsidEquals(target.CurrentSsid, targetSsid)
            ? target : null;
        var report = result.Connected && restored is null ? targetReport : null;
        if (restored == true && !cancellationToken.IsCancellationRequested)
        {
            ReportStage(WifiTransactionStage.Rechecking);
            using var check = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            check.CancelAfter(_restoreTimeout);
            try
            {
                var adapter = await wifi.GetAdapterDiagnosticsAsync(check.Token);
                var fresh = await connectivityTester.RunFullCheckAsync(policySnapshot, previousSsid, adapter, check.Token);
                var current = await wifi.GetConnectionInfoAsync(check.Token);
                check.Token.ThrowIfCancellationRequested();
                if (!current.ReadSucceeded || !current.Connected || !RecoveryPlanner.SsidEquals(current.Ssid, previousSsid))
                {
                    restored = false;
                    RecordWarning("回切后的无线连接状态已变化或无法确认，请检查当前连接。");
                }
                else if (RecoveryPlanner.SsidEquals(fresh.CurrentSsid, previousSsid)) report = fresh;
            }
            catch (OperationCanceledException) { RecordWarning("已重新关联原 Wi-Fi，联网复测超时或已取消。"); }
            catch (Exception ex) { RecordWarning($"已重新关联原 Wi-Fi，联网复测失败：{ex.Message}"); }
        }
        return result with
        {
            PreviousSsid = previousSsid, RestoredPreviousNetwork = restored, Report = report,
            TargetReport = targetReport, CleanupWarnings = cleanupWarnings
        };

        async Task<WifiDirectConnectResult> ReuseOpenAsync(SavedWifiProfile existing)
        {
            touchedConnection = !sameSsid;
            var connection = await _connector.ConnectAsync(new WifiProfile
            {
                Ssid = targetSsid, WindowsProfileName = existing.ProfileName, Security = "Open", CredentialSaved = true
            }, policySnapshot, verificationToken);
            verificationToken.ThrowIfCancellationRequested();
            if (!connection.Connected)
                return new(false, WifiDirectConnectFailureKind.ConnectionFailed, Error: connection.Error, CleanupWarnings: cleanupWarnings);
            BeginSave();

            var mode = existing.AutoConnect;
            if ((request.AddToRecoveryList || request.ExistingInRecoveryList) && mode != finalAutomatic)
            {
                finalHandle = await wifi.SaveFinalProfileAsync(existing.ProfileName, targetSsid, null, "Open",
                    finalAutomatic, true, existing.InterfaceGuid, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (finalHandle?.Backup is null)
                    return new(false, WifiDirectConnectFailureKind.SaveProfileFailed,
                        Error: wifi.LastProfileError ?? "无法安全更新既有开放网络的自动连接模式。", CleanupWarnings: cleanupWarnings);
                mode = finalAutomatic;
            }

            var outcome = PersistPostConnectSettings(request, currentSettings, currentProfiles, saveSettings,
                existing.ProfileName, mode, connection.Report, cleanupWarnings, RecordWarning, finalHandle is not null);
            committedFinal = true;
            if (outcome.FailureKind == WifiDirectConnectFailureKind.LocalSettingsSaveFailed && finalHandle?.Backup is { } backup)
            {
                var reverted = await RestoreBackupBestEffortAsync(backup, RecordWarning, TimeSpan.FromSeconds(5));
                outcome = outcome with { CommittedWindowsAutoConnect = reverted ? backup.OriginalAutoConnect : null };
            }
            return outcome;
        }

        async Task<WifiDirectConnectResult> VerifyAndSaveAsync()
        {
            tempHandle = await wifi.SaveTemporaryProfileAsync(
                tempProfileName, targetSsid, request.Password, request.Authentication,
                existingWinBySsid?.InterfaceGuid, verificationToken);
            verificationToken.ThrowIfCancellationRequested();
            if (tempHandle is null)
            {
                return new(false, WifiDirectConnectFailureKind.SaveProfileFailed,
                    Error: wifi.LastProfileError ?? wifi.LastConnectionFailure ?? "创建临时验证配置失败。");
            }
            touchedWindows = true;

            if (sameSsid)
            {
                touchedConnection = true;
                var disconnectRequested = await wifi.DisconnectAsync(verificationToken);
                var confirmedDisconnected = disconnectRequested && await WaitUntilDisconnectedAsync(targetSsid, verificationToken);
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
            touchedConnection = true;
            var verifyResult = await _connector.ConnectAsync(
                tempConnectProfile, policySnapshot, verificationToken, forceReconnect: true);
            verificationToken.ThrowIfCancellationRequested();
            if (!verifyResult.Connected)
            {
                return new(false, WifiDirectConnectFailureKind.ConnectionFailed,
                    verifyResult.Report, verifyResult.Error, CleanupWarnings: cleanupWarnings, TouchedWindowsProfile: touchedWindows);
            }
            BeginSave();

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

            cancellationToken.ThrowIfCancellationRequested();
            ConnectivityReport? finalReport;
            if (shouldReturnToOtherPrevious)
            {
                // 预登记备用网络并切回原网络：凭据已由临时配置实测通过且正式配置已写入同一接口，直接进入持久化与回切原网络。
                finalReport = verifyResult.Report;
            }
            else
            {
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
                finalReport = finalResult.Report;
            }

            var persistOutcome = PersistPostConnectSettings(
                request,
                currentSettings,
                currentProfiles,
                saveSettings,
                finalHandle.ProfileName,
                finalAutomatic,
                finalReport,
                cleanupWarnings,
                RecordWarning,
                touchedWindowsProfile: true);

            committedFinal = true;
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

                persistOutcome = persistOutcome with { CommittedWindowsAutoConnect = verifiedAutoConnect };
            }

            return persistOutcome;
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

        var existingInSnapshot = snapshot.Profiles.FirstOrDefault(p => RecoveryPlanner.SsidEquals(p.Ssid, request.Ssid))
            ?? (!string.IsNullOrWhiteSpace(request.ReplaceProfileSsid)
                ? snapshot.Profiles.FirstOrDefault(p => RecoveryPlanner.SsidEquals(p.Ssid, request.ReplaceProfileSsid))
                : null);
        if (existingInSnapshot is not null)
        {
            if (!RecoveryPlanner.SsidEquals(existingInSnapshot.Ssid, request.Ssid))
            {
                // 原 Windows 配置仍可手动使用，但不应被下一轮导入重新加入恢复列表。
                if (!snapshot.ExcludedWifiSsids.Any(s => RecoveryPlanner.SsidEquals(s, existingInSnapshot.Ssid)))
                    snapshot.ExcludedWifiSsids.Add(existingInSnapshot.Ssid);
                // 门户验证只对原网络有效，保留设置供用户重新验证。
                if (existingInSnapshot.PortalAuth is { } portal) portal.Ready = false;
                existingInSnapshot.Ssid = request.Ssid;
            }
            existingInSnapshot.CredentialSaved = true;
            existingInSnapshot.Security = request.Authentication;
            existingInSnapshot.WindowsProfileName = committedProfileName;
            existingInSnapshot.WindowsAutoConnect = committedAutomatic;
            snapshot.ExcludedWifiSsids.RemoveAll(item => RecoveryPlanner.SsidEquals(item, request.Ssid));
            if (request.AddToRecoveryList)
            {
                existingInSnapshot.Enabled = true;
                existingInSnapshot.AutoConnect = true;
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

    private static string? ResolvePreviousProfileName(
        string? previousSsid,
        IReadOnlyList<SavedWifiProfile> inventoryProfiles,
        IReadOnlyList<WifiProfile> currentProfiles)
    {
        if (string.IsNullOrWhiteSpace(previousSsid)) return null;
        var winMatch = inventoryProfiles.FirstOrDefault(p => RecoveryPlanner.SsidEquals(p.Ssid, previousSsid));
        if (winMatch is not null) return winMatch.ProfileName;
        var localMatch = currentProfiles.FirstOrDefault(p => RecoveryPlanner.SsidEquals(p.Ssid, previousSsid));
        return localMatch?.ConnectionProfileName ?? previousSsid;
    }

    private async Task<bool> RestorePreviousNetworkAsync(
        string previousSsid,
        string? previousProfileName,
        Action<string> recordWarning,
        CancellationToken outerToken)
    {
        var timeout = outerToken.IsCancellationRequested
            ? TimeSpan.FromMilliseconds(Math.Min(2000, _restoreTimeout.TotalMilliseconds))
            : _restoreTimeout;
        try
        {
            using var restoreCts = new CancellationTokenSource(timeout);
            var currentInfo = await wifi.GetConnectionInfoAsync(restoreCts.Token);
            if (currentInfo.ReadSucceeded && currentInfo.Connected && RecoveryPlanner.SsidEquals(currentInfo.Ssid, previousSsid))
            {
                return true;
            }

            var accepted = !string.IsNullOrWhiteSpace(previousProfileName)
                && !RecoveryPlanner.SsidEquals(previousProfileName, previousSsid)
                ? await wifi.ConnectProfileAsync(previousProfileName, previousSsid, restoreCts.Token)
                : await wifi.ConnectAsync(previousSsid, restoreCts.Token);
            if (!accepted)
            {
                recordWarning($"未能恢复验证前的 Wi-Fi“{previousSsid}”（{wifi.LastConnectionFailure ?? "无详情"}）。");
                return false;
            }

            while (true)
            {
                restoreCts.Token.ThrowIfCancellationRequested();
                var info = await wifi.GetConnectionInfoAsync(restoreCts.Token);
                if (info.ReadSucceeded && info.Connected && RecoveryPlanner.SsidEquals(info.Ssid, previousSsid))
                    return true;
                await Task.Delay(_disconnectPollDelay, restoreCts.Token);
            }
        }
        catch (OperationCanceledException)
        {
            recordWarning($"未能在超时内确认恢复到验证前的 Wi-Fi“{previousSsid}”。");
            return false;
        }
        catch (Exception ex)
        {
            recordWarning($"恢复验证前的 Wi-Fi“{previousSsid}”失败：{ex.Message}");
            return false;
        }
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

    private async Task<bool> RestoreBackupBestEffortAsync(WifiProfileBackup backup, Action<string> recordWarning, TimeSpan timeout)
    {
        try
        {
            using var cts = new CancellationTokenSource(timeout);
            var outcome = await wifi.RestoreProfileBackupAsync(backup, cts.Token);
            if (outcome.Deleted) return true;
            recordWarning($"未能还原覆盖前的原无线配置“{backup.ProfileName}”：{outcome.Error ?? "未知错误"}");
        }
        catch (Exception ex)
        {
            recordWarning($"还原覆盖前的原无线配置“{backup.ProfileName}”时发生异常：{ex.Message}");
        }
        return false;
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
