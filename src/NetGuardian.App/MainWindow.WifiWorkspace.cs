using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Models;
using NetGuardian.Core.Monitoring;

namespace NetGuardian.App;

public partial class MainWindow
{
    private DateTimeOffset? _lastSuccessfulWifiScan;

    private void WifiMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { ContextMenu: { } menu } button)
        {
            menu.PlacementTarget = button;
            menu.IsOpen = true;
        }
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
