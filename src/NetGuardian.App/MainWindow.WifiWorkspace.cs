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
        _settings.AutoScanWifiOnOpen = AutoScanWifiMenuItem.IsChecked;
        SaveSettings();
        if (_settings.AutoScanWifiOnOpen && ResolveActiveWorkspacePage() == WorkspacePageKind.Wifi && !_wifiScan.IsBusy)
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
        // 仅在已完成实时全信道扫描时统计“附近可用”备用数；系统缓存常只含当前连接，避免误报“附近可用 0”。
        var nearby = !_showingCachedWifiNetworks && _wifiScan.Phase == WifiScanPhase.Complete && _wifiScan.Networks is { } networks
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
        WifiWorkspacePresentation.ApplyScanStatus(this,
            scanCaption,
            WifiScanStatusText.Text, !_showingCachedWifiNetworks && _wifiScan.Phase == WifiScanPhase.Failed);
        WifiWorkspacePresentation.ApplyActions(this, _isNetworkActionRunning);
        ScanButton.ToolTip = _localizer.T(ScanButton.IsEnabled ? "ScanTip" : "Scanning");
        System.Windows.Automation.AutomationProperties.SetHelpText(ScanButton, ScanButton.ToolTip.ToString());
        WifiScanCancelButton.ToolTip = _localizer.T(WifiScanCancelButton.IsEnabled ? "Cancel" : "WifiScanCancelling");
    }
}
