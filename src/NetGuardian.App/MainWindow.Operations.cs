using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Win32;
using Forms = System.Windows.Forms;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Logging;
using NetGuardian.Core.Runtime;
using NetGuardian.Core.Settings;
using NetGuardian.Core.Models;
using NetGuardian.Core.Monitoring;
using NetGuardian.Core.Network;
using NetGuardian.Core.Notifications;

namespace NetGuardian.App;

public partial class MainWindow
{
    private QualityBaselineStore? _baselineStore;
    private AlertNotificationService? _notificationService;
    private readonly MonitoringNotifications _monitoringNotifications = new();
    private int _notifyFlushInFlight;
    private int _proxyBannerRefreshId;
    private int _proxyBannerRunning;
    private DateTimeOffset _nextProxyBannerRefresh;

    private void InitializeOperationsServices(string dataDirectory)
    {
        var logsDir = Path.Combine(dataDirectory, "logs");
        _baselineStore = new QualityBaselineStore(logsDir);
        _notificationService = new AlertNotificationService(dataDirectory, _fileLog);
    }

    private void RecordCheckObservability(CheckCompletedEventArgs check)
    {
        var report = check.Report;
        var signal = _currentWifiInfo is { ReadSucceeded: true, Connected: true }
            ? _currentWifiInfo.SignalPercent
            : null;
        _baselineStore?.TryRecord(report, signal);

        if (_notificationService is null || !_engine.IsMonitoring)
        {
            return;
        }

        var notifyCfg = _settings.Notifications;
        var message = _monitoringNotifications.Check(check, _settings.Policy.ConsecutiveFailuresBeforeRecovery,
            notifyCfg, _localizer, LocalizeSummary);
        if (message is not null) _ = DispatchNotificationAsync(notifyCfg, message);
        if (report.Ok)
        {
            if (notifyCfg.IsConfigured()
                && (_monitoringNotifications.HasPending || _notificationService.GetPendingSnapshot().Count > 0)
                && Interlocked.CompareExchange(ref _notifyFlushInFlight, 1, 0) == 0)
            {
                _ = _monitoringNotifications.InOrderAsync(async () =>
                {
                    try
                    {
                        var flushed = await _notificationService.FlushPendingAsync(_settings.Notifications);
                        if (flushed > 0 && !_resourcesCleaned)
                        {
                            _ = Dispatcher.BeginInvoke(UpdateOperationsSupportUi);
                        }
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _notifyFlushInFlight, 0);
                    }
                });
            }
        }
    }

    private void HandleRecoveryCompleted(RecoveryCompletedEventArgs result)
    {
        if (_resourcesCleaned) return;
        var cfg = _settings.Notifications;
        var message = MonitoringNotifications.Round(result, cfg, _localizer);
        if (_engine.IsMonitoring && message is not null) _ = DispatchNotificationAsync(cfg, message);

        if (result.ReportSuccess || result.ReportFailure)
        {
            var text = result.ReportFailure ? _localizer.T("RecoveryFailed")
                : result.WifiSuccess is { } ssid ? string.Format(_localizer.T("RecoveryWifiConnected"), ssid)
                : _localizer.T("LogConnectivityRestored");
            EngineLog(text, result.ReportSuccess ? UiLogLevel.Information : UiLogLevel.Warning);
            if (!IsVisible || WindowState == WindowState.Minimized)
                ShowTrayBalloon(text, result.ReportSuccess ? Forms.ToolTipIcon.Info : Forms.ToolTipIcon.Error);
        }
        UpdateWeeklySummary();
    }

    private async Task DispatchNotificationAsync(NotificationSettings cfg, AlertNotificationMessage msg)
    {
        if (_notificationService is null) return;
        await _monitoringNotifications.InOrderAsync(() =>
        {
            var current = _settings.Notifications;
            return current.ComputeTargetFingerprint() == cfg.ComputeTargetFingerprint()
                ? _notificationService.NotifyAsync(current, msg) : Task.CompletedTask;
        });
        if (!_resourcesCleaned)
        {
            _ = Dispatcher.BeginInvoke(UpdateOperationsSupportUi);
        }
    }

    private void HandleOperationsEngineEvent(EngineEventArgs e)
    {
        var cfg = _settings.Notifications;
        var message = MonitoringNotifications.Action(e, cfg, _localizer);
        if (message is not null) _ = DispatchNotificationAsync(cfg, message);
        var args = e.Args;
        switch (e.Kind)
        {
            case EngineEventKind.RecoverySuppressedByMaintenanceOrPause:
                EngineLog(string.Format(_localizer.T("RecoverySuppressedLog"), args[0]));
                break;
            case EngineEventKind.RecoverySuppressedByHealthyEthernet:
                EngineLog(string.Format(_localizer.T("RecoverySuppressedEthernetLog"), args[0]));
                break;
            case EngineEventKind.PrimaryFailbackStarted:
                Log(string.Format(_localizer.T("PrimaryFailbackStartedLog"), args[0]), source: UiLogSource.Recovery);
                break;
            case EngineEventKind.PrimaryFailbackSucceeded:
            {
                var ssid = args[0]?.ToString() ?? "";
                Log(string.Format(_localizer.T("PrimaryFailbackSucceededLog"), ssid), source: UiLogSource.Recovery);
                break;
            }
            case EngineEventKind.PrimaryFailbackRollbackFailed:
                Log(string.Format(_localizer.T("PrimaryFailbackRollbackFailedLog"), args[0], args[1]), UiLogLevel.Warning, UiLogSource.Recovery);
                break;
            case EngineEventKind.PrimaryFailbackRolledBack:
                Log(string.Format(_localizer.T("PrimaryFailbackRolledBackLog"), args[0], args[1]), UiLogLevel.Warning, UiLogSource.Recovery);
                break;
        }
    }

    private int _observabilityRevision;
    private void RefreshObservabilitySummary()
    {
        if (_incidentView is null || _resourcesCleaned) return;
        var baseline = _baselineStore;
        var history = IncidentHistory;
        var observations = _networkObservations;
        var now = DateTimeOffset.Now;
        var revision = Interlocked.Increment(ref _observabilityRevision);
        _ = Task.Run(() =>
        {
            var sla7 = NetworkObservabilityAnalyzer.ComputeSla(history, 7, now, observations);
            var sla30 = NetworkObservabilityAnalyzer.ComputeSla(history, 30, now, observations);
            var samples = baseline?.ReadWindow(7) ?? [];
            var trend = NetworkObservabilityAnalyzer.SummarizeQualityTrend(samples);
            return (sla7, sla30, trend);
        }).ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully && !_resourcesCleaned)
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (!_resourcesCleaned && revision == _observabilityRevision)
                    {
                        _incidentView?.ShowObservability(t.Result.sla7, t.Result.sla30, t.Result.trend);
                    }
                });
            }
        });
    }

    private void RefreshProxyAndVpnIfDue()
    {
        var active = ResolveActiveWorkspacePage();
        if (!_resourcesCleaned
            && Volatile.Read(ref _proxyBannerRunning) == 0
            && active is WorkspacePageKind.AdapterConfig or WorkspacePageKind.IpInfo
            && DateTimeOffset.UtcNow >= _nextProxyBannerRefresh)
        {
            if (active == WorkspacePageKind.IpInfo)
                _ = RefreshLocalNetworkSnapshotAsync(force: false);
            else
                RefreshProxyAndVpnBanners();
        }
    }

    private void RefreshProxyAndVpnBanners()
    {
        if (_resourcesCleaned) return;
        var seq = Interlocked.Increment(ref _proxyBannerRefreshId);
        Interlocked.Exchange(ref _proxyBannerRunning, 1);
        _nextProxyBannerRefresh = DateTimeOffset.UtcNow.AddSeconds(5);
        _ = Task.Run(() =>
        {
            var snap = ProxyAndVpnInspector.Inspect();
            var defaultIdx = NetworkEnvironmentInspector.GetDefaultIpv4RouteInterfaceIndex();
            var defaultAdapter = NetworkEnvironmentInspector.GetDefaultRouteAdapterName(defaultIdx);
            return (snap, defaultAdapter);
        }).ContinueWith(t =>
        {
            Interlocked.Exchange(ref _proxyBannerRunning, 0);
            _nextProxyBannerRefresh = DateTimeOffset.UtcNow.AddSeconds(5);
            if (t.IsCompletedSuccessfully && !_resourcesCleaned && seq == Volatile.Read(ref _proxyBannerRefreshId))
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (!_resourcesCleaned)
                    {
                        ApplyProxyAndVpnSnapshot(t.Result.snap, t.Result.defaultAdapter);
                    }
                });
            }
        });
    }

    internal void ApplyProxyAndVpnSnapshot(ProxyAndVpnSnapshot snapshot, string? defaultRouteAdapter, bool refreshIpTable = true)
    {
        var summary = FormatProxyAndVpnBannerText(snapshot, defaultRouteAdapter);
        if (AdapterProxyVpnText is not null) AdapterProxyVpnText.Text = summary;
        if (AdapterConfigTab.IsVisible)
        {
            RenderSelectedAdapterDetail(AdapterTargetComboBox.SelectedItem as NetworkAdapterCandidate);
        }
        if (refreshIpTable && _ipSession.Result is not null)
        {
            RefreshIpToolUi();
        }
    }

    internal string FormatProxyAndVpnBannerText(ProxyAndVpnSnapshot snapshot, string? defaultRouteAdapter)
        => ProxyVpnPresentation.FormatBanner(snapshot, defaultRouteAdapter, _localizer);

    private void RenderSelectedAdapterDetail(NetworkAdapterCandidate? target)
    {
        if (AdapterDetailText is null) return;
        if (target is null)
        {
            AdapterDetailText.Text = _localizer.T("AdapterDetailEmpty");
            return;
        }

        var nic = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(i => i.Id == target.Id);
        if (nic is null)
        {
            AdapterDetailText.Text = _localizer.T("AdapterDetailEmpty");
            return;
        }

        var detail = NetworkEnvironmentInspector.ReadAdapterDetail(nic);
        AdapterDetailText.Text = ProxyVpnPresentation.FormatAdapterDetail(detail, _localizer);
    }

    private void ApplyOperationsPolicyToUi()
    {
        EnableMaintenanceWindowCheckBox.IsChecked = _settings.Policy.EnableMaintenanceWindow;
        MaintenanceStartTextBox.Text = _settings.Policy.MaintenanceStartTime;
        MaintenanceEndTextBox.Text = _settings.Policy.MaintenanceEndTime;
        EnablePrimaryFailbackCheckBox.IsChecked = _settings.Policy.EnablePrimaryFailback;
        PrimaryFailbackIntervalBox.Value = _settings.Policy.PrimaryFailbackIntervalMinutes;
        PreferEthernetCheckBox.IsChecked = _settings.Policy.PreferEthernetWhenHealthy;
        UpdatePauseRecoveryBannerUi();
    }

    private void ReadOperationsPolicyFromUi(MonitorPolicy policy)
    {
        policy.EnableMaintenanceWindow = EnableMaintenanceWindowCheckBox.IsChecked == true;
        policy.MaintenanceStartTime = MaintenanceStartTextBox.Text?.Trim() ?? policy.MaintenanceStartTime;
        policy.MaintenanceEndTime = MaintenanceEndTextBox.Text?.Trim() ?? policy.MaintenanceEndTime;
        policy.EnablePrimaryFailback = EnablePrimaryFailbackCheckBox.IsChecked == true;
        if (PrimaryFailbackIntervalBox.Value is double interval && double.IsFinite(interval))
        {
            policy.PrimaryFailbackIntervalMinutes = (int)Math.Round(interval);
        }
        policy.PreferEthernetWhenHealthy = PreferEthernetCheckBox.IsChecked == true;
    }

    private DateTimeOffset _pauseSavedAt;
    private DesktopSettingsState _pauseSource;
    private DateTimeOffset? _displayedPause;
    private bool _resumeDisplayed;
    private bool _sharedPauseAvailable;
    private DateTimeOffset _nextPauseRead;

    private bool HasPauseRead(GuardianStatus? status, DateTimeOffset? until, DateTimeOffset now) =>
        GuardianHandoff.HasPauseRead(status, until, _pauseSavedAt, now, _guardianEnvironment.VerifyGuardianProcess);

    private void UpdatePauseRecoveryBannerUi(GuardianStatus? background = null)
    {
        var now = DateTimeOffset.UtcNow;
        var source = _store.DesktopState;
        var block = GuardianHandoff.SaveBlock(source);
        SavePolicyButton.IsEnabled = block is null;
        _policyFeedback?.SetSaveBlock(block);
        if (source == DesktopSettingsState.ReopenRequired)
        {
            if (_pauseSource != source)
            {
                if (ScheduledStartupCheckBox.IsEnabled) UpdateScheduledStartupText();
                _nextPauseRead = default;
            }
            if (now >= _nextPauseRead)
            {
                _sharedPauseAvailable = _store.TryReadSharedPause(out _displayedPause);
                _nextPauseRead = now.AddSeconds(5);
            }
        }
        else _displayedPause = _settings.Policy.PauseRecoveryUntilUtc;

        _pauseSource = source;
        _resumeDisplayed = _displayedPause > now;
        PauseRecoveryButton.Content = _localizer.T(_resumeDisplayed ? "ResumeRecoveryNowButton" : "PauseRecoveryOneHourButton");
        PauseRecoveryButton.IsEnabled = source != DesktopSettingsState.Registering &&
            (source != DesktopSettingsState.ReopenRequired || _sharedPauseAvailable && _monitorLease is null);
        if (!PauseRecoveryButton.IsEnabled)
        {
            PauseRecoveryStatusText.Text = _localizer.T(source == DesktopSettingsState.Registering
                ? "ScheduledStartupEnabling" : "SharedPauseUnavailable");
            return;
        }
        var shared = source != DesktopSettingsState.Local;
        PauseRecoveryStatusText.Text = GuardianHandoff.PauseText(_localizer, _displayedPause, now,
            shared, shared && HasPauseRead(background, _displayedPause, now));
    }

    private void PauseRecovery_Click(object sender, RoutedEventArgs e)
    {
        var now = DateTimeOffset.UtcNow;
        // 按用户看到的按钮执行。暂停刚过期或目标目录变化时，不把“恢复”意外解读为“暂停”。
        if (!PauseRecoveryButton.IsEnabled || _pauseSource != _store.DesktopState || _resumeDisplayed != (_displayedPause > now))
        {
            UpdatePauseRecoveryBannerUi();
            return;
        }
        DateTimeOffset? requested = _resumeDisplayed ? null : now.AddHours(1);
        if (_pauseSource == DesktopSettingsState.ReopenRequired)
        {
            _nextPauseRead = default;
            if (_monitorLease is not null || !_store.TryChangeSharedPause(_displayedPause, requested))
            {
                UpdatePauseRecoveryBannerUi();
                ShowSettingsFailureMessage("SettingsConflict");
                return;
            }
        }
        else if (!TrySaveEdit(s => s.Policy.PauseRecoveryUntilUtc = requested)) return;

        _pauseSavedAt = DateTimeOffset.UtcNow;
        UpdatePauseRecoveryBannerUi();
        ShowFeedback(_localizer.T("GuardStatusTitle"), PauseRecoveryStatusText.Text, FeedbackSeverity.Info);
    }

    private void UpdateOperationsSupportUi()
    {
        OperationsSupportTitle.Text = _localizer.T("RemoteAlertsTitle");
        ConfigureAlertsButton.Content = _localizer.T("ConfigureAlertsButton");
        ExportDiagnosticBundleButton.Content = _localizer.T("ExportDiagnosticBundleButton");

        var cfg = _settings.Notifications;
        var pending = _notificationService?.GetPendingSnapshot().Count ?? 0;
        if (cfg.WebhookSecretUnreadable)
        {
            RemoteAlertsSummaryText.Text = string.Format(_localizer.T("RemoteAlertsSecretUnreadable"), pending);
        }
        else if (cfg.Enabled)
        {
            var channelLabel = cfg.Channel switch
            {
                NotificationChannelType.WeCom => _localizer.T("ChannelWeCom"),
                NotificationChannelType.Feishu => _localizer.T("ChannelFeishu"),
                NotificationChannelType.DingTalk => _localizer.T("ChannelDingTalk"),
                _ => _localizer.T("ChannelGenericWebhook")
            };
            var masked = NotificationSettings.RedactWebhookUrl(cfg.WebhookUrl);
            RemoteAlertsSummaryText.Text = string.Format(_localizer.T("RemoteAlertsSummary"), channelLabel, string.IsNullOrWhiteSpace(masked) ? "-" : masked, pending);
        }
        else
        {
            RemoteAlertsSummaryText.Text = _localizer.T("RemoteAlertsDisabled");
        }
    }

    private void ApplyOperationsLanguage()
    {
        ProxyVpnBannerTitleAdapter.Text = _localizer.T("ProxyVpnBannerTitle");
        AdapterDetailTitleText.Text = _localizer.T("AdapterDetailTitle");
        PolicyOpsTitle.Text = _localizer.T("PolicyOpsTitle");
        EnableMaintenanceWindowCheckBox.Content = _localizer.T("EnableMaintenanceWindowLabel");
        MaintenanceStartLabel.Text = _localizer.T("MaintenanceStartLabel");
        MaintenanceEndLabel.Text = _localizer.T("MaintenanceEndLabel");
        EnablePrimaryFailbackCheckBox.Content = _localizer.T("EnablePrimaryFailbackLabel");
        PrimaryFailbackIntervalLabel.Text = _localizer.T("PrimaryFailbackIntervalLabel");
        PreferEthernetCheckBox.Content = _localizer.T("PreferEthernetWhenHealthyLabel");
        PolicyOpsTipText.Text = _localizer.T("PolicyOpsTip");
        UpdatePauseRecoveryBannerUi();
        UpdateOperationsSupportUi();
        RenderSelectedAdapterDetail(AdapterTargetComboBox.SelectedItem as NetworkAdapterCandidate);
        RefreshProxyAndVpnBanners();
    }

    private void ConfigureAlerts_Click(object sender, RoutedEventArgs e)
    {
        var svc = _notificationService ?? new AlertNotificationService(Path.GetDirectoryName(_store.Path), _fileLog);
        var original = _settings.CreateSnapshot(_profiles);
        var previousTarget = original.Notifications.ComputeTargetFingerprint();
        var dialog = new NotificationSettingsDialog(_settings.Notifications, _localizer, svc, _currentWifiInfo?.Ssid)
        {
            Owner = this
        };
        if (dialog.ShowDialog() == true)
        {
            if (!TrySaveDraft(original, s => s.Notifications = dialog.ResultSettings)) return;
            var nextTarget = _settings.Notifications.ComputeTargetFingerprint();
            if (!_settings.Notifications.Enabled
                || !string.Equals(previousTarget, nextTarget, StringComparison.OrdinalIgnoreCase))
            {
                svc.ClearPending(_settings.Notifications.Enabled ? nextTarget : null);
            }
            UpdateOperationsSupportUi();
            ShowFeedback(_localizer.T("NotificationDialogTitle"),
                _localizer.T(_settings.Notifications.Enabled ? "AlertSavedEnabled" :
                    _settings.Notifications.WebhookUrl.Length > 0 ? "AlertSavedDisabled" : "AlertSavedEmpty"), FeedbackSeverity.Success);
        }
    }

    private async void ExportDiagnosticBundle_Click(object sender, RoutedEventArgs e)
    {
        if (_resourcesCleaned || _isExiting || !ExportDiagnosticBundleButton.IsEnabled) return;
        ExportDiagnosticBundleButton.IsEnabled = false;
        var label = _localizer.T("DiagnosticPrivacy");

        try
        {
            var choice = new DiagnosticBundleExportDialog(_localizer) { Owner = this };
            if (choice.ShowDialog() != true || _resourcesCleaned || _isExiting) return;
            var mode = choice.SelectedMode;
            if (mode == DiagnosticExportMode.Detailed) label = _localizer.T("DiagnosticDetailed");
            var dlg = new SaveFileDialog
            {
                Filter = _localizer.T("DiagnosticZipFilter"),
                FileName = $"NetGuardian-Diagnostic-{mode}-{DateTimeOffset.Now:yyyyMMdd-HHmm}.zip",
                DefaultExt = ".zip"
            };
            if (dlg.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dlg.FileName)
                || _resourcesCleaned || _isExiting) return;

            // 在 UI 线程固定导出参数和完整设置副本，后台不访问对话框或绑定对象。
            var path = dlg.FileName;
            var dataDir = Path.GetDirectoryName(_store.Path);
            var snapshot = _settings.CreateSnapshot();
            var result = await Task.Run(() => DiagnosticBundleExporter.Export(path, snapshot, dataDir, mode: mode));
            if (_resourcesCleaned || _isExiting) return;
            var msg = string.Format(_localizer.T("DiagnosticBundleExportSuccess"), label, result.FileCount, result.OutputZipPath);
            OperationsBundleStatusText.Text = msg;
            ShowFeedback(_localizer.T("ExportDiagnosticBundleButton"), msg, FeedbackSeverity.Success);
        }
        catch (Exception ex)
        {
            if (_resourcesCleaned || _isExiting) return;
            var msg = string.Format(_localizer.T("DiagnosticBundleExportFailed"), label, ex.Message);
            OperationsBundleStatusText.Text = msg;
            ShowFeedback(_localizer.T("ExportDiagnosticBundleButton"), msg, FeedbackSeverity.Danger);
        }
        finally
        {
            if (!_resourcesCleaned) ExportDiagnosticBundleButton.IsEnabled = true;
        }
    }
}
