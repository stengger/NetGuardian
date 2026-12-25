using System;
using System.Threading;
using System.Windows.Threading;
using NetGuardian.App.Presentation;

namespace NetGuardian.App;

public partial class MainWindow
{
    private long _networkGeneration;
    private readonly DispatcherTimer _tabActivateDebounce = new() { Interval = TimeSpan.FromMilliseconds(220) };
    private WorkspacePageKind _activeWorkspacePage = WorkspacePageKind.Other;
    private bool _autoPublicIpInFlight;
    private bool _autoUnattendedHealthInFlight;
    private long? _pendingAutoWifiScanGeneration;
    private bool _autoWifiScanPendingAfterNetworkAction;

    private void InitializeWorkspaceAutoLoad()
    {
        _tabActivateDebounce.Tick += (_, _) =>
        {
            _tabActivateDebounce.Stop();
            if (_resourcesCleaned) return;
            ExecuteDebouncedWorkspaceAutoLoad(ResolveActiveWorkspacePage());
        };
    }

    private WorkspacePageKind ResolveActiveWorkspacePage()
    {
        if (WifiPanel.IsVisible)
            return WorkspacePageKind.Wifi;

        if (ToolsPanel.IsVisible)
        {
            return ToolsTabControl.SelectedItem switch
            {
                var tab when ReferenceEquals(tab, QualityToolsTab) => WorkspacePageKind.Quality,
                var tab when ReferenceEquals(tab, IpInfoToolsTab) => WorkspacePageKind.IpInfo,
                var tab when ReferenceEquals(tab, MultiTargetToolsTab) => WorkspacePageKind.MultiTarget,
                var tab when ReferenceEquals(tab, UnattendedHealthToolsTab) => WorkspacePageKind.UnattendedHealth,
                _ => WorkspacePageKind.Other
            };
        }

        if (ConfigurationWorkspace.IsVisible)
        {
            return ConfigurationTabs.SelectedItem switch
            {
                var tab when ReferenceEquals(tab, AdapterConfigTab) => WorkspacePageKind.AdapterConfig,
                var tab when ReferenceEquals(tab, DnsConfigTab) => WorkspacePageKind.DnsConfig,
                var tab when ReferenceEquals(tab, HostsConfigTab) => WorkspacePageKind.HostsConfig,
                var tab when ReferenceEquals(tab, ConfigDiffTab) => WorkspacePageKind.ConfigDiff,
                _ => WorkspacePageKind.Other
            };
        }

        if (ReportsWorkspace.IsVisible && ReferenceEquals(ReportsTabs.SelectedItem, DiagnosticReportTab))
            return WorkspacePageKind.DiagnosticReport;

        return WorkspacePageKind.Other;
    }

    private void NotifyWorkspaceNavigation()
    {
        if (_resourcesCleaned) return;
        var next = ResolveActiveWorkspacePage();
        var previous = _activeWorkspacePage;
        _activeWorkspacePage = next;

        // 离开当前子页时仅取消自动触发的后台查询，不影响用户手动启动的诊断任务。
        if (previous == WorkspacePageKind.Wifi && next != WorkspacePageKind.Wifi)
        {
            CancelWifiCacheLoad();
            if (_autoWifiScanInFlight && _wifiScan.IsBusy) _wifiScan.Cancel();
        }
        if (previous == WorkspacePageKind.IpInfo && next != WorkspacePageKind.IpInfo
            && _autoPublicIpInFlight && _ipSession.IsBusy)
        {
            _ipSession.Cancel();
        }
        if (previous == WorkspacePageKind.MultiTarget && next != WorkspacePageKind.MultiTarget
            && _autoMultiTargetInFlight && _multiTargetSession.IsBusy)
        {
            _multiTargetSession.Cancel();
        }
        if (previous == WorkspacePageKind.UnattendedHealth && next != WorkspacePageKind.UnattendedHealth
            && _autoUnattendedHealthInFlight && _unattendedHealthSession.IsBusy)
        {
            _unattendedHealthSession.Cancel();
        }

        // 零成本即时展示：已有监测结果的预览与已保存快照列表立即渲染，避免闪烁空白。
        switch (next)
        {
            case WorkspacePageKind.Wifi:
                if (!_wifiScan.IsBusy)
                {
                    var genNow = Volatile.Read(ref _networkGeneration);
                    if (WorkspaceAutoLoadPolicy.ShouldLoadCachedWifi(
                        _lastWifiSnapshotAt, _lastWifiSnapshotGeneration,
                        _lastActiveWifiScanAt, _lastActiveWifiScanGeneration,
                        genNow, DateTimeOffset.Now))
                    {
                        if (_wifiCacheLoading) _wifiCachePendingReload = true;
                        else _ = LoadCachedWifiNetworksAsync();
                    }
                }
                break;
            case WorkspacePageKind.Quality:
                TryAutoPreviewQualityFromMonitor();
                break;
            case WorkspacePageKind.DiagnosticReport:
                RefreshDiagnosticReportUi();
                break;
            case WorkspacePageKind.ConfigDiff:
                LoadConfigSnapshotsIfNeeded();
                break;
            case WorkspacePageKind.IpInfo:
                ApplyCachedPublicIpIfAvailable();
                if (_latestLocalNetworkSnapshot is not null) RenderLocalIpSection();
                break;
        }

        if (next is WorkspacePageKind.Wifi or WorkspacePageKind.IpInfo or WorkspacePageKind.MultiTarget
            or WorkspacePageKind.UnattendedHealth or WorkspacePageKind.AdapterConfig
            or WorkspacePageKind.DnsConfig or WorkspacePageKind.HostsConfig)
        {
            _tabActivateDebounce.Stop();
            _tabActivateDebounce.Start();
        }
        else
        {
            _tabActivateDebounce.Stop();
        }
    }

    private void ExecuteDebouncedWorkspaceAutoLoad(WorkspacePageKind page)
    {
        if (_resourcesCleaned) return;
        var now = DateTimeOffset.Now;
        var gen = Volatile.Read(ref _networkGeneration);

        switch (page)
        {
            case WorkspacePageKind.Wifi:
                if (_userCancelledAutoWifiScanGeneration != gen && WorkspaceAutoLoadPolicy.ShouldAutoScanWifi(
                    _settings.AutoScanWifiOnOpen, PeerView.IsSamplingActive,
                    _lastActiveWifiScanAt, _lastActiveWifiScanGeneration,
                    _lastAutoWifiScanFailedAt, _lastAutoWifiScanFailedGeneration,
                    gen, now))
                {
                    if (_isNetworkActionRunning)
                    {
                        _autoWifiScanPendingAfterNetworkAction = true;
                    }
                    else if (_wifiScan.IsBusy)
                    {
                        _pendingAutoWifiScanGeneration = gen;
                    }
                    else
                    {
                        _ = ScanWifiAsync(isAuto: true);
                    }
                }
                else if (!_wifiScan.IsBusy
                    && WorkspaceAutoLoadPolicy.ShouldLoadCachedWifi(
                        _lastWifiSnapshotAt, _lastWifiSnapshotGeneration,
                        _lastActiveWifiScanAt, _lastActiveWifiScanGeneration,
                        gen, now))
                {
                    if (_wifiCacheLoading) _wifiCachePendingReload = true;
                    else _ = LoadCachedWifiNetworksAsync();
                }
                break;

            case WorkspacePageKind.IpInfo:
                if (WorkspaceAutoLoadPolicy.ShouldRefreshLocalSnapshot(_localNetworkSnapshotAt, _localNetworkSnapshotGeneration, gen, now))
                {
                    _ = RefreshLocalNetworkSnapshotAsync(force: false);
                }
                ApplyCachedPublicIpIfAvailable();
                var hasValidPublicCache = _publicIpInfo.PeekCached() is not null;
                if (!_ipSession.IsBusy && WorkspaceAutoLoadPolicy.ShouldAutoQueryPublicIp(
                    _settings.AutoQueryPublicIpOnOpen, hasValidPublicCache, _publicIpLastFailedAt, _publicIpFailedGeneration, gen, now))
                {
                    _ = RefreshPublicIpInfoAsync(forceRefresh: false, isAuto: true);
                }
                break;

            case WorkspacePageKind.MultiTarget:
                if (!_multiTargetSession.IsBusy && WorkspaceAutoLoadPolicy.ShouldAutoRunMultiTarget(
                    _settings.AutoRunMultiTargetOnOpen, _multiTargetCompletedAt, _multiTargetCompletedGeneration,
                    _multiTargetFailedAt, _multiTargetFailedGeneration, gen, now))
                {
                    _ = RunMultiTargetDiagnosticAsync(Views.MultiTargetDiagnosticView.QuickOptions, isAuto: true);
                }
                break;

            case WorkspacePageKind.UnattendedHealth:
                if (!_unattendedHealthSession.IsBusy
                    && WorkspaceAutoLoadPolicy.ShouldAutoRunUnattendedHealth(_unattendedHealthCompletedAt, _unattendedHealthFailedAt, now))
                {
                    _ = RunUnattendedHealthCheckAsync(isAuto: true);
                }
                break;

            case WorkspacePageKind.AdapterConfig:
            case WorkspacePageKind.DnsConfig:
                if (WorkspaceAutoLoadPolicy.ShouldRefreshConfigSnapshot(_configurationCapturedAt, _configurationCapturedGeneration, gen, now))
                {
                    RefreshConfiguration(preserveUserEdits: true);
                }
                RefreshProxyAndVpnBanners();
                break;

            case WorkspacePageKind.HostsConfig:
                _ = RefreshHostsIfNeededAsync();
                break;
        }
    }

    private void TryAutoPreviewQualityFromMonitor()
    {
        if (_reportSelection.Report is { } report
            && WorkspaceAutoLoadPolicy.ShouldAutoPreviewQuality(_qualitySession.Phase, true)
            && _qualitySession.Preview(report, _reportSelection.Origin))
        {
            RefreshQualityUi();
        }
    }

    private void HandleWorkspaceNetworkChanged()
    {
        var newGen = Interlocked.Increment(ref _networkGeneration);
        _publicIpInfo.InvalidateCache();
        _publicIpDisplayInfo = null;
        _latestIpv6Status = null;
        _localNetworkSnapshotAt = null;
        _configurationCapturedAt = null;
        _lastWifiSnapshotAt = null;
        _lastActiveWifiScanAt = null;
        _lastWifiScanFailureReason = null;
        _wifiScanResultGeneration = -1;
        _userCancelledAutoWifiScanGeneration = null;
        _multiTargetCompletedAt = null;

        // 换网时取消在途旧代次 Wi-Fi 缓存读取与自动扫描，避免旧结果覆盖新网络状态。
        CancelWifiCacheLoad();
        if (_autoWifiScanInFlight && _wifiScan.IsBusy) _wifiScan.Cancel();

        var active = ResolveActiveWorkspacePage();
        if (active == WorkspacePageKind.Wifi)
        {
            // 仅当当前确有在途扫描阻塞新代次时挂起，避免无扫描或用户取消时重复触发。
            if (_wifiScan.IsBusy) _pendingAutoWifiScanGeneration = newGen;
            RefreshWifiWorkspaceSummary();
        }
        if (active is WorkspacePageKind.Wifi or WorkspacePageKind.IpInfo
            or WorkspacePageKind.AdapterConfig or WorkspacePageKind.DnsConfig)
        {
            _tabActivateDebounce.Stop();
            _tabActivateDebounce.Start();
        }
    }

    private void TriggerPendingAutoWifiScanAfterNetworkAction()
    {
        if (!_autoWifiScanPendingAfterNetworkAction || _resourcesCleaned || _isExiting || _isNetworkActionRunning) return;
        _autoWifiScanPendingAfterNetworkAction = false;
        if (ResolveActiveWorkspacePage() == WorkspacePageKind.Wifi)
        {
            _tabActivateDebounce.Stop();
            _tabActivateDebounce.Start();
        }
    }
}
