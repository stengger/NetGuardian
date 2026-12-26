using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Win32;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Logging;
using NetGuardian.Core.Models;
using NetGuardian.Core.Monitoring;
using NetGuardian.Core.Network;
using NetGuardian.Core.Notifications;

namespace NetGuardian.App;

public partial class MainWindow
{
    private QualityBaselineStore? _baselineStore;
    private AlertNotificationService? _notificationService;
    private bool _offlineAlertSentInEpisode;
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

    private void RecordCheckObservability(ConnectivityReport report)
    {
        var signal = _currentWifiInfo is { ReadSucceeded: true, Connected: true }
            ? _currentWifiInfo.SignalPercent
            : null;
        _baselineStore?.TryRecord(report, signal);

        if (_notificationService is null || !_engine.IsMonitoring)
        {
            return;
        }

        var notifyCfg = _settings.Notifications;
        if (report.Ok)
        {
            _offlineAlertSentInEpisode = false;
            if (notifyCfg.IsConfigured()
                && _notificationService.GetPendingSnapshot().Count > 0
                && Interlocked.CompareExchange(ref _notifyFlushInFlight, 1, 0) == 0)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var flushed = await _notificationService.FlushPendingAsync(notifyCfg);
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
            return;
        }

        if (!_offlineAlertSentInEpisode
            && _engine.FailureStreak >= _settings.Policy.ConsecutiveFailuresBeforeRecovery
            && notifyCfg.ShouldNotify(AlertEventKind.OfflineDetected))
        {
            _offlineAlertSentInEpisode = true;
            var msg = new AlertNotificationMessage(
                Guid.NewGuid().ToString("N"),
                AlertEventKind.OfflineDetected,
                _localizer.T("AlertOfflineTitle"),
                string.Format(_localizer.T("AlertOfflineMessage"), _engine.FailureStreak, StateText(report.State), LocalizeSummary(report.Summary)),
                report.CurrentSsid,
                DateTimeOffset.UtcNow);
            _ = DispatchNotificationAsync(notifyCfg, msg);
        }
    }

    private async Task DispatchNotificationAsync(NotificationSettings cfg, AlertNotificationMessage msg)
    {
        if (_notificationService is null) return;
        await _notificationService.NotifyAsync(cfg, msg);
        if (!_resourcesCleaned)
        {
            _ = Dispatcher.BeginInvoke(UpdateOperationsSupportUi);
        }
    }

    private void HandleOperationsEngineEvent(EngineEventArgs e)
    {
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
                if (_settings.Notifications.ShouldNotify(AlertEventKind.PrimaryFailbackSucceeded))
                {
                    _ = DispatchNotificationAsync(_settings.Notifications, new AlertNotificationMessage(
                        Guid.NewGuid().ToString("N"),
                        AlertEventKind.PrimaryFailbackSucceeded,
                        _localizer.T("AlertFailbackTitle"),
                        string.Format(_localizer.T("AlertFailbackMessage"), ssid),
                        ssid,
                        DateTimeOffset.UtcNow));
                }
                break;
            }
            case EngineEventKind.PrimaryFailbackRollbackFailed:
                Log(string.Format(_localizer.T("PrimaryFailbackRollbackFailedLog"), args[0], args[1]), UiLogLevel.Warning, UiLogSource.Recovery);
                break;
            case EngineEventKind.PrimaryFailbackRolledBack:
                Log(string.Format(_localizer.T("PrimaryFailbackRolledBackLog"), args[0], args[1]), UiLogLevel.Warning, UiLogSource.Recovery);
                break;
            case EngineEventKind.RecoveryWifiConnected:
            {
                _offlineAlertSentInEpisode = false;
                var ssid = args[0]?.ToString();
                if (_engine.IsMonitoring && _settings.Notifications.ShouldNotify(AlertEventKind.RecoverySucceeded))
                {
                    _ = DispatchNotificationAsync(_settings.Notifications, new AlertNotificationMessage(
                        Guid.NewGuid().ToString("N"),
                        AlertEventKind.RecoverySucceeded,
                        _localizer.T("AlertRecoveredTitle"),
                        string.Format(_localizer.T("AlertRecoveredMessage"), ssid ?? "-"),
                        ssid,
                        DateTimeOffset.UtcNow));
                }
                break;
            }
            case EngineEventKind.RecoveryFailed:
            {
                if (_engine.IsMonitoring && _settings.Notifications.ShouldNotify(AlertEventKind.RecoveryFailed))
                {
                    var latest = _reportSelection.Report;
                    _ = DispatchNotificationAsync(_settings.Notifications, new AlertNotificationMessage(
                        Guid.NewGuid().ToString("N"),
                        AlertEventKind.RecoveryFailed,
                        _localizer.T("AlertRecoveryFailedTitle"),
                        string.Format(_localizer.T("AlertRecoveryFailedMessage"), latest is null ? "—" : StateText(latest.State)),
                        latest?.CurrentSsid,
                        DateTimeOffset.UtcNow));
                }
                break;
            }
            case EngineEventKind.HighRiskActionCompleted:
            {
                if (_engine.IsMonitoring && _settings.Notifications.ShouldNotify(AlertEventKind.HighRiskActionTriggered))
                {
                    var action = args[0]?.ToString() ?? "";
                    var commandOk = args[1] is true;
                    var networkOk = args[2] is true;
                    _ = DispatchNotificationAsync(_settings.Notifications, new AlertNotificationMessage(
                        Guid.NewGuid().ToString("N"),
                        AlertEventKind.HighRiskActionTriggered,
                        _localizer.T("AlertHighRiskTitle"),
                        string.Format(_localizer.T("AlertHighRiskMessage"), action, commandOk, networkOk),
                        _reportSelection.Report?.CurrentSsid,
                        DateTimeOffset.UtcNow));
                }
                break;
            }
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
        _latestProxySnapshot = snapshot;
        _latestDefaultRouteAdapter = defaultRouteAdapter;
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

    private void UpdatePauseRecoveryBannerUi()
    {
        var pausedUntil = _settings.Policy.PauseRecoveryUntilUtc;
        var active = pausedUntil is { } until && until > DateTimeOffset.UtcNow;
        PauseRecoveryStatusText.Text = active
            ? string.Format(_localizer.T("PauseRecoveryStatusActive"), pausedUntil!.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm"))
            : _localizer.T("PauseRecoveryStatusNone");
        PauseRecoveryButton.Content = _localizer.T(active ? "ResumeRecoveryNowButton" : "PauseRecoveryOneHourButton");
    }

    private void PauseRecovery_Click(object sender, RoutedEventArgs e)
    {
        var currentlyPaused = _settings.Policy.PauseRecoveryUntilUtc is { } u && u > DateTimeOffset.UtcNow;
        if (!TrySaveEdit(s => s.Policy.PauseRecoveryUntilUtc = currentlyPaused
                ? null : DateTimeOffset.UtcNow.AddHours(1))) return;
        UpdatePauseRecoveryBannerUi();
        ShowFeedback(_localizer.T("PolicyOpsTitle"), PauseRecoveryStatusText.Text, FeedbackSeverity.Info);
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
