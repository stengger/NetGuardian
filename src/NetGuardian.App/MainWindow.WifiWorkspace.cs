using System;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Models;
using NetGuardian.Core.Monitoring;
using NetGuardian.Core.Runtime;
using NetGuardian.Core.Wifi;

namespace NetGuardian.App;

public partial class MainWindow
{
    private DateTimeOffset? _lastSuccessfulWifiScan;
    private CancellationTokenSource? _wifiVerification;

    private void ShowWifiStage(WifiTransactionStage stage, string ssid, CancellationTokenSource cancel)
    {
        if (_resourcesCleaned || _isExiting) return;
        _wifiVerification = stage == WifiTransactionStage.Verifying ? cancel : null;
        var key = stage switch
        {
            WifiTransactionStage.Verifying => "WifiCredentialValidating",
            WifiTransactionStage.Saving => "WifiSaving",
            WifiTransactionStage.Cleaning => "WifiCleaning",
            WifiTransactionStage.Restoring => "WifiRestoring",
            WifiTransactionStage.Rechecking => "WifiRechecking",
            _ => throw new ArgumentOutOfRangeException(nameof(stage))
        };
        WifiWorkspacePresentation.ShowOperation(this, string.Format(_localizer.T(key), ssid),
            _wifiVerification is null ? null : _localizer.T("WifiCancelVerify"), "StatusInfoBrush");
    }

    private void WifiOperation_Click(object sender, RoutedEventArgs e)
    {
        if (_wifiVerification is { } cancel)
        {
            _wifiVerification = null;
            WifiWorkspacePresentation.ShowOperation(this, _localizer.T("WifiCancelling"), null, "StatusInfoBrush");
            cancel.Cancel();
        }
        else WifiOperationPanel.Visibility = Visibility.Collapsed;
    }

    private void ShowWifiFeedback(WifiTransactionFeedback feedback, string titleKey)
    {
        if (_resourcesCleaned || _isExiting) return;
        // 独占操作会临时暂停监控。仅在释放操作权、恢复监控后给出启动建议。
        if (feedback.Participates)
        {
            var monitor = MonitorStatusPresentation.Create(_engine.IsMonitoring, _engine.IsChecking,
                GuardianStatusStore.Read(GuardianPaths.MachineDirectory), DateTimeOffset.UtcNow, _localizer);
            feedback = feedback.WithGuidance(_engine.IsMonitoring || monitor.HasBackground, _settings.Policy.EnableAutoSwitch, _localizer);
        }
        SetWifiSelectionMessage(feedback.Message);
        NetworkLog(feedback.Message, feedback.Warning ? UiLogLevel.Warning : UiLogLevel.Information);
        WifiWorkspacePresentation.ShowOperation(this, feedback.Message, _localizer.T("Close"),
            feedback.Warning ? "StatusWarningBrush" : feedback.Cancelled ? "StatusInfoBrush" : "StatusHealthyBrush");
        if (!WifiPanel.IsVisible)
            ShowFeedback(_localizer.T(titleKey), feedback.Message,
                feedback.Warning ? FeedbackSeverity.Warning : feedback.Cancelled ? FeedbackSeverity.Info : FeedbackSeverity.Success);
    }

    private void WifiMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { ContextMenu: { } menu } button)
        {
            menu.PlacementTarget = button;
            menu.IsOpen = true;
        }
    }

    private void WifiScope_Click(object sender, RoutedEventArgs e)
    {
        ShowAllWifiProfilesMenuItem.IsChecked = !_nearbySavedWifi.ShowsAll;
        ShowAllWifiProfiles_Click(sender, e);
    }

    private void ShowAllWifiProfiles_Click(object sender, RoutedEventArgs e)
    {
        _nearbySavedWifi.SetShowAll(ShowAllWifiProfilesMenuItem.IsChecked);
        UpdateWifiSelectionUi();
        UpdateEmptyStates();
    }

    private void AutoScanWifi_Click(object sender, RoutedEventArgs e)
    {
        if (_resourcesCleaned) return;
        var previous = _settings.AutoScanWifiOnOpen;
        var desired = AutoScanWifiMenuItem.IsChecked;
        _settings.AutoScanWifiOnOpen = desired;
        try
        {
            SaveSettings();
        }
        catch (Exception ex)
        {
            // 写盘失败时回滚内存设置与勾选状态，防止界面与磁盘配置偏离。
            _settings.AutoScanWifiOnOpen = previous;
            AutoScanWifiMenuItem.IsChecked = previous;
            var msg = string.Format(_localizer.T("WifiAutoScanSaveFailed"), ex.Message);
            Log(msg, UiLogLevel.Warning);
            ShowFeedback(_localizer.T("ActionFailedTitle"), msg, FeedbackSeverity.Warning);
            return;
        }
        if (_settings.AutoScanWifiOnOpen && ResolveActiveWorkspacePage() == WorkspacePageKind.Wifi && !_wifiScan.IsBusy && !_isNetworkActionRunning)
        {
            var gen = System.Threading.Volatile.Read(ref _networkGeneration);
            if (WorkspaceAutoLoadPolicy.ShouldAutoScanWifi(
                true, PeerView.IsSamplingActive,
                _lastActiveWifiScanAt, _lastActiveWifiScanGeneration,
                _lastAutoWifiScanFailedAt, _lastAutoWifiScanFailedGeneration,
                gen, DateTimeOffset.Now))
            {
                _ = ScanWifiAsync(isAuto: true);
            }
        }
    }

    private void RefreshWifiWorkspaceSummary()
    {
        var enabled = _profiles.Count(profile => profile.ParticipatesInRecovery);
        // 仅在当前网络代次已完成确认的实时全信道扫描（Fresh）时统计“附近可用”备用数；过期、缓存回退或只读缓存均显示“—”。
        var currentGen = System.Threading.Volatile.Read(ref _networkGeneration);
        var nearby = !_showingCachedWifiNetworks
            && _wifiScanResultGeneration == currentGen
            && _wifiScan.Phase == WifiScanPhase.Complete
            && _wifiScan.LastSource == NetGuardian.Core.Wifi.WifiLiveScanSource.Fresh
            && _wifiScan.Networks is { } networks
            ? RecoveryPlanner.OrderSwitchCandidates(_profiles, _reportSelection.KnownSsid,
                networks.Where(network => network.IsConnectable).Select(network => network.Ssid).ToHashSet(StringComparer.Ordinal)).Count.ToString()
            : "—";
        WifiRecoverySummaryText.Text = string.Format(_localizer.T("WifiRecoverySummary"), enabled, _profiles.Count, nearby);
        WifiRecoverySummaryText.ToolTip = _localizer.T("WifiRecoverySummaryHint");
        PriorityListTitle.Text = _localizer.T(_nearbySavedWifi.ShowsAll ? "AllPriorityList" : "NearbyPriorityList");
        ShowAllWifiProfilesMenuItem.Header = _localizer.T("ShowAllWifiProfiles");
        WifiScopeButton.Content = _localizer.T(_nearbySavedWifi.ShowsAll ? "WifiViewNearby" : "WifiViewAll");
        AutoScanWifiMenuItem.Header = _localizer.T("AutoScanWifiOnOpen");
        AutoScanWifiMenuItem.IsChecked = _settings.AutoScanWifiOnOpen;
        ProfileEmptyText.Text = _localizer.T(_nearbySavedWifi.ShowsAll ? "NoConfiguredWifiRows" : "NoPriorityWifiRows");
        WifiMoreButton.Content = _localizer.T("WifiMore");
        var scanCaption = !_wifiScan.IsBusy && _showingCachedWifiNetworks
            ? string.Format(_localizer.T("WifiCachedAt"), _lastWifiSnapshotAt?.ToString("HH:mm:ss") ?? "—")
            : string.Format(_localizer.T("WifiLastScan"), _lastSuccessfulWifiScan?.ToString("HH:mm:ss") ?? "—");
        var hasScanFailure = !string.IsNullOrWhiteSpace(_lastWifiScanFailureReason)
            || (!_showingCachedWifiNetworks && _wifiScan.Phase == WifiScanPhase.Failed);
        WifiWorkspacePresentation.ApplyScanStatus(this,
            scanCaption,
            WifiScanStatusText.Text, hasScanFailure);
        WifiWorkspacePresentation.ApplyActions(this, _isNetworkActionRunning);
        ScanButton.ToolTip = _localizer.T(ScanButton.IsEnabled ? "ScanTip" : "Scanning");
        System.Windows.Automation.AutomationProperties.SetHelpText(ScanButton, ScanButton.ToolTip.ToString());
        WifiScanCancelButton.ToolTip = _localizer.T(WifiScanCancelButton.IsEnabled ? "Cancel" : "WifiScanCancelling");
    }
}
