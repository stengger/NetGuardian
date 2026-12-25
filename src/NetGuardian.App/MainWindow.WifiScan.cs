using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Models;

namespace NetGuardian.App;

public partial class MainWindow
{
    private readonly WifiScanSession _wifiScan = new();
    private CancellationTokenSource? _wifiCacheCts;
    private bool _wifiCacheLoading;
    private bool _autoWifiScanInFlight;
    private bool _showingCachedWifiNetworks;
    private DateTimeOffset? _lastWifiSnapshotAt;
    private long _lastWifiSnapshotGeneration = -1;
    private DateTimeOffset? _lastActiveWifiScanAt;
    private long _lastActiveWifiScanGeneration = -1;
    private DateTimeOffset? _lastAutoWifiScanFailedAt;
    private long _lastAutoWifiScanFailedGeneration = -1;
    private IReadOnlyList<WifiNetwork>? _cachedWifiNetworks;

    private async Task LoadCachedWifiNetworksAsync()
    {
        if (_resourcesCleaned || _wifiScan.IsBusy || _wifiCacheLoading) return;
        var gen = Volatile.Read(ref _networkGeneration);
        var previousGen = _lastWifiSnapshotGeneration;
        _wifiCacheCts?.Cancel();
        _wifiCacheCts?.Dispose();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_currentWifiLifetime.Token);
        cts.CancelAfter(TimeSpan.FromSeconds(4));
        _wifiCacheCts = cts;
        _wifiCacheLoading = true;
        try
        {
            var networks = await _wifi.GetCachedNetworksAsync(cts.Token);
            if (_resourcesCleaned || _wifiScan.IsBusy || cts.IsCancellationRequested
                || ResolveActiveWorkspacePage() != WorkspacePageKind.Wifi)
            {
                return;
            }
            var now = DateTimeOffset.Now;
            _lastWifiSnapshotAt = now;
            _lastWifiSnapshotGeneration = gen;
            if (networks.Count > 0 || _nearbyNetworks.Count == 0 || previousGen != gen)
            {
                _cachedWifiNetworks = networks;
                _showingCachedWifiNetworks = true;
                _nearbyNetworks.Clear();
                foreach (var network in networks) _nearbyNetworks.Add(CreateNearbyWifiRow(network));
                _nearbySavedWifi.Update(_nearbyNetworks.Select(network => network.Ssid));
                RefreshWifiScanUi();
                RefreshNearbyPriorityMarkers();
                UpdateWifiSelectionUi();
                UpdateEmptyStates();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            // 缓存只读加载失败时不打扰用户，保留现有列表并允许手动点击扫描。
        }
        finally
        {
            if (ReferenceEquals(_wifiCacheCts, cts))
            {
                _wifiCacheCts = null;
                _wifiCacheLoading = false;
            }
            cts.Dispose();
        }
    }

    private void CancelWifiCacheLoad()
    {
        _wifiCacheCts?.Cancel();
    }

    private async Task ScanWifiAsync(bool isAuto = false)
    {
        if (_resourcesCleaned || _wifiScan.IsBusy) return;
        CancelWifiCacheLoad();
        var gen = Volatile.Read(ref _networkGeneration);
        var hadCachedRows = _showingCachedWifiNetworks && _nearbyNetworks.Count > 0;
        if (!isAuto)
        {
            _showingCachedWifiNetworks = false;
            _cachedWifiNetworks = null;
        }
        _autoWifiScanInFlight = isAuto;
        try
        {
            await _wifiScan.RunAsync(async token =>
            {
                await ImportSavedWifiProfilesAsync(token);
                token.ThrowIfCancellationRequested();
                return await _wifi.ScanAsync(token);
            }, () =>
            {
                if (_resourcesCleaned) return;
                // 自动扫描进行中或取消时保留已有缓存列表，避免页面闪空；扫描完成后再用实时结果完整替换。
                if (_wifiScan.Networks is { } networks)
                {
                    _showingCachedWifiNetworks = false;
                    _cachedWifiNetworks = null;
                    _nearbyNetworks.Clear();
                    foreach (var network in networks) _nearbyNetworks.Add(CreateNearbyWifiRow(network));
                    _nearbySavedWifi.Update(_nearbyNetworks.Select(network => network.Ssid));
                }
                else if (!isAuto || (!hadCachedRows && _wifiScan.Phase != WifiScanPhase.Running))
                {
                    _nearbyNetworks.Clear();
                    _nearbySavedWifi.Update(_nearbyNetworks.Select(network => network.Ssid));
                }
                RefreshWifiScanUi();
                RefreshNearbyPriorityMarkers();
                UpdateWifiSelectionUi();
                UpdateEmptyStates();
            });
        }
        finally
        {
            _autoWifiScanInFlight = false;
        }
        if (_resourcesCleaned) return;
        if (_wifiScan.Phase == WifiScanPhase.Complete)
        {
            var now = DateTimeOffset.Now;
            _showingCachedWifiNetworks = false;
            _cachedWifiNetworks = null;
            _lastSuccessfulWifiScan = now;
            _lastActiveWifiScanAt = now;
            _lastActiveWifiScanGeneration = gen;
            _lastWifiSnapshotAt = now;
            _lastWifiSnapshotGeneration = gen;
            _lastAutoWifiScanFailedAt = null;
        }
        else if (isAuto && _wifiScan.Phase == WifiScanPhase.Failed)
        {
            _lastAutoWifiScanFailedAt = DateTimeOffset.Now;
            _lastAutoWifiScanFailedGeneration = gen;
        }
        RefreshWifiScanUi();
        if (_wifiScan.Phase == WifiScanPhase.Failed) DiagnosticLog(WifiScanStatusText.Text, UiLogLevel.Error);
    }

    private void WifiScanCancel_Click(object sender, RoutedEventArgs e)
    {
        _wifiScan.Cancel();
        RefreshWifiScanUi();
    }

    private void RefreshWifiScanUi()
    {
        ScanButton.Content = _localizer.T(_wifiScan.IsBusy ? "Scanning" : "Scan");
        ScanButton.IsEnabled = !_wifiScan.IsBusy;
        WifiScanCancelButton.Content = _localizer.T("Cancel");
        WifiScanCancelButton.Visibility = _wifiScan.IsBusy ? Visibility.Visible : Visibility.Collapsed;
        WifiScanCancelButton.IsEnabled = _wifiScan.Phase == WifiScanPhase.Running;
        WifiScanActivity.Visibility = _wifiScan.IsBusy ? Visibility.Visible : Visibility.Collapsed;
        WifiScanStatusText.Text = !_wifiScan.IsBusy && _showingCachedWifiNetworks
            ? string.Format(_localizer.T(PeerView.IsSamplingActive ? "WifiCachedPeerActiveSummary" : "WifiCachedSummary"), _nearbyNetworks.Count)
            : _wifiScan.Phase switch
            {
                WifiScanPhase.Running => _localizer.T("Scanning"),
                WifiScanPhase.Cancelling => _localizer.T("WifiScanCancelling"),
                WifiScanPhase.Cancelled => _localizer.T("WifiScanCancelled"),
                WifiScanPhase.Failed => $"{_localizer.T("WifiScanFailed")} {_wifiScan.Error}",
                WifiScanPhase.Complete => string.Format(_localizer.T("ScanDone"), _wifiScan.Networks?.Count ?? 0),
                _ => _localizer.T("NoNearbyWifiRows")
            };
        NearbyEmptyText.Text = _localizer.T(
            _wifiScan.Phase == WifiScanPhase.Complete ? "WifiScanNone"
            : _showingCachedWifiNetworks ? "WifiCachedEmpty"
            : "WifiScanNoCurrentResults");
        RefreshWifiWorkspaceSummary();
    }
}
