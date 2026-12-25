using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Models;
using NetGuardian.Core.Wifi;

namespace NetGuardian.App;

public partial class MainWindow
{
    private readonly WifiScanSession _wifiScan = new();
    private CancellationTokenSource? _wifiCacheCts;
    private bool _wifiCacheLoading;
    private bool _wifiCachePendingReload;
    private bool _autoWifiScanInFlight;
    private bool _showingCachedWifiNetworks;
    private string? _lastWifiScanFailureReason;
    private long _wifiScanResultGeneration = -1;
    private long? _userCancelledAutoWifiScanGeneration;
    private Task? _wifiScanTask;
    private DateTimeOffset? _lastWifiSnapshotAt;
    private long _lastWifiSnapshotGeneration = -1;
    private DateTimeOffset? _lastActiveWifiScanAt;
    private long _lastActiveWifiScanGeneration = -1;
    private DateTimeOffset? _lastAutoWifiScanFailedAt;
    private long _lastAutoWifiScanFailedGeneration = -1;
    private IReadOnlyList<WifiNetwork>? _cachedWifiNetworks;

    private async Task LoadCachedWifiNetworksAsync()
    {
        if (_resourcesCleaned || _wifiScan.IsBusy) return;
        if (_wifiCacheLoading)
        {
            _wifiCachePendingReload = true;
            return;
        }
        var gen = Volatile.Read(ref _networkGeneration);
        var previousGen = _lastWifiSnapshotGeneration;
        if (WorkspaceAutoLoadPolicy.HasValidLiveWifiScan(_lastActiveWifiScanAt, _lastActiveWifiScanGeneration, gen, DateTimeOffset.Now))
        {
            return;
        }
        _wifiCachePendingReload = false;
        _wifiCacheCts?.Cancel();
        _wifiCacheCts?.Dispose();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_currentWifiLifetime.Token);
        cts.CancelAfter(TimeSpan.FromSeconds(4));
        _wifiCacheCts = cts;
        _wifiCacheLoading = true;
        try
        {
            var networks = await _wifi.GetCachedNetworksAsync(cts.Token);
            var now = DateTimeOffset.Now;
            var allowDuringAutoEmpty = _autoWifiScanInFlight && _nearbyNetworks.Count == 0;
            if (_resourcesCleaned || cts.IsCancellationRequested
                || Volatile.Read(ref _networkGeneration) != gen
                || WorkspaceAutoLoadPolicy.HasValidLiveWifiScan(_lastActiveWifiScanAt, _lastActiveWifiScanGeneration, gen, now)
                || (_wifiScan.IsBusy && !allowDuringAutoEmpty)
                || ResolveActiveWorkspacePage() != WorkspacePageKind.Wifi)
            {
                return;
            }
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
            var shouldReload = false;
            if (ReferenceEquals(_wifiCacheCts, cts))
            {
                _wifiCacheCts = null;
                _wifiCacheLoading = false;
                if (_resourcesCleaned || ResolveActiveWorkspacePage() != WorkspacePageKind.Wifi)
                {
                    _wifiCachePendingReload = false;
                }
                else if (_wifiCachePendingReload && !_wifiScan.IsBusy)
                {
                    shouldReload = true;
                    _wifiCachePendingReload = false;
                }
                // 若此时自动扫描已在运行，保留 _wifiCachePendingReload，待扫描失败且仍无缓存时再补读。
            }
            cts.Dispose();
            if (shouldReload)
            {
                _ = LoadCachedWifiNetworksAsync();
            }
        }
    }

    private void CancelWifiCacheLoad()
    {
        _wifiCachePendingReload = false;
        _wifiCacheCts?.Cancel();
    }

    private async Task ScanWifiAsync(bool isAuto = false)
    {
        if (_resourcesCleaned || _wifiScan.IsBusy) return;
        if (isAuto && _isNetworkActionRunning)
        {
            _autoWifiScanPendingAfterNetworkAction = true;
            return;
        }
        var gen = Volatile.Read(ref _networkGeneration);
        if (!isAuto)
        {
            _userCancelledAutoWifiScanGeneration = null;
        }
        else if (_userCancelledAutoWifiScanGeneration == gen)
        {
            return;
        }
        // 启动对应代次扫描时立即消费挂起标记，避免用户主动取消后又触发一次同代次补扫。
        if (_pendingAutoWifiScanGeneration == gen) _pendingAutoWifiScanGeneration = null;
        var hadCachedRows = _showingCachedWifiNetworks && _nearbyNetworks.Count > 0;
        if (!isAuto)
        {
            CancelWifiCacheLoad();
            _showingCachedWifiNetworks = false;
            _cachedWifiNetworks = null;
            _lastWifiScanFailureReason = null;
        }
        _autoWifiScanInFlight = isAuto;
        var runTask = _wifiScan.RunLiveAsync(async token =>
        {
            await ImportSavedWifiProfilesAsync(token);
            token.ThrowIfCancellationRequested();
            return await _wifi.ScanLiveAsync(token);
        }, () =>
        {
            if (_resourcesCleaned) return;
            // 若扫描期间已换网，拒绝把旧代次结果写回界面或顶部计数。
            if (_wifiScan.Phase is WifiScanPhase.Complete or WifiScanPhase.Failed
                && Volatile.Read(ref _networkGeneration) != gen)
            {
                RefreshWifiScanUi();
                return;
            }

            if (_wifiScan.Phase == WifiScanPhase.Complete
                && _wifiScan.LastSource == WifiLiveScanSource.Fresh
                && _wifiScan.Networks is { } freshNetworks)
            {
                CancelWifiCacheLoad();
                _showingCachedWifiNetworks = false;
                _cachedWifiNetworks = null;
                _lastWifiScanFailureReason = null;
                _wifiScanResultGeneration = gen;
                _nearbyNetworks.Clear();
                foreach (var network in freshNetworks) _nearbyNetworks.Add(CreateNearbyWifiRow(network));
                _nearbySavedWifi.Update(_nearbyNetworks.Select(network => network.Ssid));
            }
            else if (_wifiScan.Phase == WifiScanPhase.Failed)
            {
                _lastWifiScanFailureReason = _wifiScan.Error;
                if (_wifiScan.LastSource == WifiLiveScanSource.CachedFallback
                    && _wifiScan.Networks is { Count: > 0 } fallbackNetworks
                    && !WorkspaceAutoLoadPolicy.HasValidLiveWifiScan(_lastActiveWifiScanAt, _lastActiveWifiScanGeneration, gen, DateTimeOffset.Now))
                {
                    _showingCachedWifiNetworks = true;
                    _cachedWifiNetworks = fallbackNetworks;
                    _lastWifiSnapshotAt = DateTimeOffset.Now;
                    _lastWifiSnapshotGeneration = gen;
                    _nearbyNetworks.Clear();
                    foreach (var network in fallbackNetworks) _nearbyNetworks.Add(CreateNearbyWifiRow(network));
                    _nearbySavedWifi.Update(_nearbyNetworks.Select(network => network.Ssid));
                }
                else if (isAuto && hadCachedRows)
                {
                    _showingCachedWifiNetworks = true;
                }
                else if (!isAuto)
                {
                    _nearbyNetworks.Clear();
                    _nearbySavedWifi.Update(_nearbyNetworks.Select(network => network.Ssid));
                }
            }
            else if (!isAuto && _wifiScan.Phase != WifiScanPhase.Running && _wifiScan.Phase != WifiScanPhase.Cancelling)
            {
                _nearbyNetworks.Clear();
                _nearbySavedWifi.Update(_nearbyNetworks.Select(network => network.Ssid));
            }
            RefreshWifiScanUi();
            RefreshNearbyPriorityMarkers();
            UpdateWifiSelectionUi();
            UpdateEmptyStates();
        });
        _wifiScanTask = runTask;
        try
        {
            await runTask;
        }
        finally
        {
            if (ReferenceEquals(_wifiScanTask, runTask)) _wifiScanTask = null;
            _autoWifiScanInFlight = false;
        }

        if (_resourcesCleaned) return;

        var currentGen = Volatile.Read(ref _networkGeneration);
        if (currentGen == gen)
        {
            if (_wifiScan.Phase == WifiScanPhase.Complete && _wifiScan.LastSource == WifiLiveScanSource.Fresh)
            {
                var now = DateTimeOffset.Now;
                _showingCachedWifiNetworks = false;
                _cachedWifiNetworks = null;
                _lastWifiScanFailureReason = null;
                _wifiScanResultGeneration = gen;
                _lastSuccessfulWifiScan = now;
                _lastActiveWifiScanAt = now;
                _lastActiveWifiScanGeneration = gen;
                _lastWifiSnapshotAt = now;
                _lastWifiSnapshotGeneration = gen;
                _lastAutoWifiScanFailedAt = null;
            }
            else if (_wifiScan.Phase == WifiScanPhase.Failed)
            {
                _lastWifiScanFailureReason = _wifiScan.Error;
                if (isAuto)
                {
                    _lastAutoWifiScanFailedAt = DateTimeOffset.Now;
                    _lastAutoWifiScanFailedGeneration = gen;
                }
                var errorDetail = $"{_localizer.T("WifiScanFailed")} {_lastWifiScanFailureReason ?? _wifiScan.Error}";
                DiagnosticLog(errorDetail, UiLogLevel.Error);
            }
        }
        RefreshWifiScanUi();

        // 仅当扫描期间因在途扫描阻挡而挂起了更新代次请求且未被用户取消时补扫。
        if (_pendingAutoWifiScanGeneration is { } pendingGen)
        {
            _pendingAutoWifiScanGeneration = null;
            if (ResolveActiveWorkspacePage() == WorkspacePageKind.Wifi
                && pendingGen == Volatile.Read(ref _networkGeneration)
                && _userCancelledAutoWifiScanGeneration != pendingGen
                && !_isNetworkActionRunning
                && WorkspaceAutoLoadPolicy.ShouldAutoScanWifi(
                    _settings.AutoScanWifiOnOpen, PeerView.IsSamplingActive,
                    _lastActiveWifiScanAt, _lastActiveWifiScanGeneration,
                    _lastAutoWifiScanFailedAt, _lastAutoWifiScanFailedGeneration,
                    pendingGen, DateTimeOffset.Now))
            {
                _ = ScanWifiAsync(isAuto: true);
            }
        }
        else if (_wifiCachePendingReload && !_wifiScan.IsBusy
            && ResolveActiveWorkspacePage() == WorkspacePageKind.Wifi
            && _nearbyNetworks.Count == 0
            && !WorkspaceAutoLoadPolicy.HasValidLiveWifiScan(_lastActiveWifiScanAt, _lastActiveWifiScanGeneration, currentGen, DateTimeOffset.Now))
        {
            _wifiCachePendingReload = false;
            _ = LoadCachedWifiNetworksAsync();
        }
    }

    private void WifiScanCancel_Click(object sender, RoutedEventArgs e)
    {
        // 用户主动取消时同时停止当前 Wi-Fi 页待触发防抖并记录同代次取消标记，避免取消后立即重新自动扫描。
        var gen = Volatile.Read(ref _networkGeneration);
        _userCancelledAutoWifiScanGeneration = gen;
        _pendingAutoWifiScanGeneration = null;
        _autoWifiScanPendingAfterNetworkAction = false;
        if (ResolveActiveWorkspacePage() == WorkspacePageKind.Wifi)
        {
            _tabActivateDebounce.Stop();
        }
        _wifiScan.Cancel();
        RefreshWifiScanUi();
    }

    private string ResolveNearbyEmptyTextKey()
    {
        if (_showingCachedWifiNetworks) return "WifiCachedEmpty";
        if (_wifiScan.Phase == WifiScanPhase.Complete
            && _wifiScan.LastSource == WifiLiveScanSource.Fresh
            && _wifiScanResultGeneration == Volatile.Read(ref _networkGeneration))
            return "WifiScanNone";
        return "WifiScanNoCurrentResults";
    }

    private void RefreshWifiScanUi()
    {
        ScanButton.Content = _localizer.T(_wifiScan.IsBusy ? "Scanning" : "Scan");
        ScanButton.IsEnabled = !_wifiScan.IsBusy;
        WifiScanCancelButton.Content = _localizer.T("Cancel");
        WifiScanCancelButton.Visibility = _wifiScan.IsBusy ? Visibility.Visible : Visibility.Collapsed;
        WifiScanCancelButton.IsEnabled = _wifiScan.Phase == WifiScanPhase.Running;
        WifiScanActivity.Visibility = _wifiScan.IsBusy ? Visibility.Visible : Visibility.Collapsed;
        var currentGen = Volatile.Read(ref _networkGeneration);
        WifiScanStatusText.Text = !_wifiScan.IsBusy && _showingCachedWifiNetworks
            ? !string.IsNullOrWhiteSpace(_lastWifiScanFailureReason)
                ? string.Format(_localizer.T("WifiCachedAfterScanFailureSummary"), _nearbyNetworks.Count, _lastWifiScanFailureReason)
                : string.Format(_localizer.T(PeerView.IsSamplingActive ? "WifiCachedPeerActiveSummary" : "WifiCachedSummary"), _nearbyNetworks.Count)
            : _wifiScan.Phase switch
            {
                WifiScanPhase.Running => _localizer.T("Scanning"),
                WifiScanPhase.Cancelling => _localizer.T("WifiScanCancelling"),
                WifiScanPhase.Cancelled => _localizer.T("WifiScanCancelled"),
                WifiScanPhase.Failed => $"{_localizer.T("WifiScanFailed")} {_lastWifiScanFailureReason ?? _wifiScan.Error}",
                WifiScanPhase.Complete when _wifiScanResultGeneration == currentGen => string.Format(_localizer.T("ScanDone"), _wifiScan.Networks?.Count ?? 0),
                _ => _localizer.T("NoNearbyWifiRows")
            };
        NearbyEmptyText.Text = _localizer.T(ResolveNearbyEmptyTextKey());
        RefreshWifiWorkspaceSummary();
    }
}
