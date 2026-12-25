using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Connectivity;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Models;
using NetGuardian.Core.Network;

namespace NetGuardian.App;

public partial class MainWindow
{
    private readonly DiagnosticSession<WebsiteTestResult> _websiteSession = new();
    private readonly DiagnosticSession<PublicIpInfo> _ipSession = new();
    private readonly DiagnosticSession<ConnectivityReport> _diagnosticSession = new();
    private readonly List<(WebsiteTestResult Result, DateTimeOffset At)> _websiteHistory = new();
    private Ipv6DualStackStatus? _latestIpv6Status;
    private string? _latestDefaultRouteAdapter;
    private HostsFileSummary? _latestHostsSummary;
    private ProxyAndVpnSnapshot? _latestProxySnapshot;
    private LocalNetworkSnapshot? _latestLocalNetworkSnapshot;
    private DateTimeOffset? _localNetworkSnapshotAt;
    private long _localNetworkSnapshotGeneration = -1;
    private int _localNetworkSnapshotRevision;
    private PublicIpInfo? _publicIpDisplayInfo;
    private bool _publicIpLastFromCache;
    private DateTimeOffset? _publicIpLastFailedAt;
    private long _publicIpFailedGeneration = -1;

    private async Task RunWebsiteTestAsync(string name, string url)
    {
        if (_resourcesCleaned || _websiteSession.IsBusy) return;
        if (string.IsNullOrWhiteSpace(url)) { WebsiteStatusText.Text = _localizer.T("EnterWebsiteUrl"); return; }
        await _websiteSession.RunAsync(token => _websiteTester.TestAsync(name, url, token), RefreshWebsiteUi);
        if (_resourcesCleaned) return;
        if (_websiteSession.Result is { } result)
        {
            _websiteHistory.Insert(0, (result, DateTimeOffset.Now));
            while (_websiteHistory.Count > 20) _websiteHistory.RemoveAt(_websiteHistory.Count - 1);
            RefreshWebsiteUi();
        }
        DiagnosticLog(WebsiteStatusText.Text, _websiteSession.Phase == DiagnosticPhase.Failed ? UiLogLevel.Error
            : _websiteSession.Result is { Success: false } ? UiLogLevel.Warning : UiLogLevel.Information);
        UpdateEmptyStates();
    }

    private async Task RefreshLocalNetworkSnapshotAsync(bool force)
    {
        if (_resourcesCleaned) return;
        var generation = Volatile.Read(ref _networkGeneration);
        if (!force && !WorkspaceAutoLoadPolicy.ShouldRefreshLocalSnapshot(_localNetworkSnapshotAt, _localNetworkSnapshotGeneration, generation, DateTimeOffset.Now))
        {
            RenderLocalIpSection();
            return;
        }

        var revision = Interlocked.Increment(ref _localNetworkSnapshotRevision);
        LocalNetworkSnapshot snapshot;
        try
        {
            snapshot = await Task.Run(() => NetworkEnvironmentInspector.CaptureLocalNetworkSnapshot());
        }
        catch
        {
            return;
        }

        if (_resourcesCleaned || revision != Volatile.Read(ref _localNetworkSnapshotRevision)) return;
        if (generation != Volatile.Read(ref _networkGeneration)) return;

        _latestLocalNetworkSnapshot = snapshot;
        _localNetworkSnapshotAt = snapshot.CapturedAt;
        _localNetworkSnapshotGeneration = generation;
        _latestProxySnapshot = snapshot.ProxyAndVpn;
        _latestDefaultRouteAdapter = snapshot.PrimaryAdapter?.Name;
        ApplyProxyAndVpnSnapshot(snapshot.ProxyAndVpn, _latestDefaultRouteAdapter, refreshIpTable: false);
        RenderLocalIpSection();
    }

    private void ApplyCachedPublicIpIfAvailable()
    {
        if (_ipSession.IsBusy) return;
        if (_publicIpInfo.PeekCached() is { } cached)
        {
            _publicIpDisplayInfo = cached;
            _publicIpLastFromCache = true;
            RefreshIpToolUi();
        }
    }

    private async Task RefreshPublicIpInfoAsync(bool forceRefresh = true, bool isAuto = false)
    {
        if (_resourcesCleaned || _ipSession.IsBusy) return;
        _ = RefreshLocalNetworkSnapshotAsync(force: forceRefresh);
        _autoPublicIpInFlight = isAuto;
        var requestGeneration = Volatile.Read(ref _networkGeneration);
        var sw = Stopwatch.StartNew();
        var fromCache = false;
        Ipv6DualStackStatus? ipv6Result = null;
        try
        {
            await _ipSession.RunAsync(async token =>
            {
                var ipv6Task = NetworkEnvironmentInspector.ProbeIpv6StatusAsync(token);
                var (info, cached) = await _publicIpInfo.GetWithCacheInfoAsync(token, forceRefresh: forceRefresh);
                fromCache = cached;
                ipv6Result = await ipv6Task;
                return info;
            }, RefreshIpToolUi);
        }
        finally
        {
            _autoPublicIpInFlight = false;
            sw.Stop();
        }

        if (_resourcesCleaned) return;

        // 若查询期间发生换网，放弃过时公网结果，避免将旧出口混入新网络。
        if (requestGeneration != Volatile.Read(ref _networkGeneration))
        {
            _publicIpDisplayInfo = null;
            _latestIpv6Status = null;
            RefreshIpToolUi();
            return;
        }

        if (_ipSession.Phase == DiagnosticPhase.Complete && _ipSession.Result is { } result)
        {
            _publicIpDisplayInfo = result;
            _publicIpLastFromCache = fromCache;
            _publicIpLastFailedAt = null;
            _latestIpv6Status = ipv6Result;
            RefreshIpToolUi();
            var modeTag = _localizer.T(fromCache ? "IpInfoQueryCacheTag" : "IpInfoQueryLiveTag");
            DiagnosticLog(string.Format(_localizer.T("IpInfoLogSuccess"), modeTag, sw.ElapsedMilliseconds), UiLogLevel.Information);
        }
        else if (_ipSession.Phase == DiagnosticPhase.Failed)
        {
            _publicIpLastFailedAt = DateTimeOffset.Now;
            _publicIpFailedGeneration = requestGeneration;
            DiagnosticLog(_localizer.T("IpInfoLogFailed"), UiLogLevel.Warning);
        }
        else if (_ipSession.Phase == DiagnosticPhase.Cancelled && !isAuto)
        {
            DiagnosticLog(_localizer.T("IpInfoLogCancelled"), UiLogLevel.Information);
        }
    }

    private async Task RunDiagnosticReportAsync()
    {
        if (_resourcesCleaned || _diagnosticSession.IsBusy) return;
        var policySnapshot = _settings.CreateSnapshot().Policy;
        await _diagnosticSession.RunAsync(async token =>
        {
            var currentSsid = await _wifi.GetCurrentSsidAsync(token);
            var diagnostics = await _wifi.GetAdapterDiagnosticsAsync(token);
            _latestHostsSummary = await Task.Run(() => NetworkEnvironmentInspector.InspectHostsFile(), token);
            _latestProxySnapshot = await Task.Run(() => ProxyAndVpnInspector.Inspect(), token);
            return await _connectivityTester.RunFullCheckAsync(policySnapshot, currentSsid, diagnostics, token);
        }, RefreshDiagnosticReportUi);
        if (!_resourcesCleaned) DiagnosticLog(ReportStatusText.Text, _diagnosticSession.Phase == DiagnosticPhase.Failed ? UiLogLevel.Error
            : _diagnosticSession.Result is { Ok: false } ? UiLogLevel.Warning : UiLogLevel.Information);
    }

    internal static string DiagnosticStatus<T>(DiagnosticSession<T> session, Localizer labels) where T : class => session.Phase switch
    {
        DiagnosticPhase.Running => labels.T("Checking"),
        DiagnosticPhase.Cancelling => labels.T("DiagnosticCancelling"),
        DiagnosticPhase.Cancelled => labels.T("DiagnosticCancelled"),
        DiagnosticPhase.Failed => $"{labels.T("DiagnosticFailed")} {session.Error}",
        _ => string.Empty
    };

    private void RefreshWebsiteUi()
    {
        if (_resourcesCleaned) return;
        foreach (var button in new[] { WebsiteRunButton, WebsiteAppleButton, WebsiteGitHubButton, WebsiteGoogleButton, WebsiteYouTubeButton })
            button.IsEnabled = !_websiteSession.IsBusy;
        WebsiteUrlTextBox.IsEnabled = !_websiteSession.IsBusy;
        WebsiteTimeColumn.Header = _localizer.T("LogTime");
        WebsiteHistoryHintText.Text = _localizer.T("WebsiteHistoryHint");
        _websiteRows.Clear();
        foreach (var (entry, at) in _websiteHistory)
            _websiteRows.Add(new WebsiteTestRow(string.IsNullOrWhiteSpace(entry.Name) ? entry.Host : entry.Name,
                _localizer.T(entry.Success ? "Pass" : "Fail"), entry.StatusCode?.ToString() ?? "-",
                FormatLatency(entry.DnsLatencyMs), FormatLatency(entry.HttpLatencyMs),
                string.IsNullOrWhiteSpace(entry.Address) ? "-" : entry.Address,
                string.IsNullOrWhiteSpace(entry.Detail) ? entry.Url : entry.Detail, at.ToString("yyyy-MM-dd HH:mm:ss")));
        WebsiteEmptyText.Text = _localizer.T("NoWebsiteRows");
        WebsiteGrid.ToolTip = new TextBlock { Text = _localizer.T("WebsiteHistoryHint"), TextWrapping = TextWrapping.Wrap, MaxWidth = 320 };
        SetDiagnosticActivity(WebsiteCancelButton, WebsiteActivity, _websiteSession.IsBusy, _websiteSession.Phase == DiagnosticPhase.Running);
        WebsiteStatusText.Text = _websiteSession.Result is { } result
            ? string.Format(_localizer.T("WebsiteTestDone"), result.Name, _localizer.T(result.Success ? "Pass" : "Fail"), FormatLatency(result.HttpLatencyMs))
            : DiagnosticStatus(_websiteSession, _localizer);
    }

    private void RenderLocalIpSection()
    {
        if (_resourcesCleaned) return;
        _localIpInfoRows.Clear();
        if (_latestLocalNetworkSnapshot is not { } snap)
        {
            LocalIpUpdatedText.Text = "";
            OtherAdaptersExpander.Visibility = Visibility.Collapsed;
            return;
        }

        LocalIpUpdatedText.Text = string.Format(_localizer.T("LocalIpUpdatedFormat"), snap.CapturedAt.ToLocalTime().ToString("HH:mm:ss"));
        var primary = snap.PrimaryAdapter;
        var adapterLabel = primary is null
            ? _localizer.T("DefaultRouteNone")
            : $"{primary.Name} ({NetworkAdapterPresentation.Type(primary.InterfaceType, _localizer)})";
        AddLocalIpInfoRow("LocalIpAdapterLabel", adapterLabel);
        AddLocalIpInfoRow("LocalIpIpv4Label", primary is { Ipv4Addresses.Count: > 0 } ? string.Join(", ", primary.Ipv4Addresses) : "—");

        string gatewayText;
        if (primary is { Gateways.Count: > 0 })
        {
            gatewayText = string.Join(", ", primary.Gateways);
        }
        else if (snap.PhysicalGatewayAdapter is { Gateways.Count: > 0 } phys)
        {
            gatewayText = string.Format(_localizer.T("LocalIpGatewayViaPhysical"), phys.Name, string.Join(", ", phys.Gateways));
        }
        else
        {
            gatewayText = _localizer.T("LocalIpGatewayNone");
        }
        AddLocalIpInfoRow("LocalIpGatewayLabel", gatewayText);
        AddLocalIpInfoRow("LocalIpDnsLabel", primary is { DnsServers.Count: > 0 } ? string.Join(", ", primary.DnsServers) : "—");
        AddLocalIpInfoRow("LocalIpIpv6Label", primary is { GlobalIpv6Addresses.Count: > 0 }
            ? string.Join(", ", primary.GlobalIpv6Addresses)
            : _localizer.T("Ipv6NotAssigned"));
        AddLocalIpInfoRow("SystemProxyRowLabel", ProxyVpnPresentation.FormatSystemProxyValue(snap.ProxyAndVpn, _localizer));
        AddLocalIpInfoRow("ActiveVpnRowLabel", ProxyVpnPresentation.FormatVpnValue(snap.ProxyAndVpn, _localizer));

        if (snap.OtherAdapters.Count > 0)
        {
            OtherAdaptersExpander.Header = string.Format(_localizer.T("LocalIpOtherAdaptersHeader"), snap.OtherAdapters.Count);
            OtherAdaptersText.Text = string.Join("\n", snap.OtherAdapters.Select(a =>
            {
                var v4 = a.Ipv4Addresses.Count > 0 ? string.Join(", ", a.Ipv4Addresses) : "—";
                var gw = a.Gateways.Count > 0 ? string.Join(", ", a.Gateways) : _localizer.T("LocalIpGatewayNone");
                return $"{a.Name} ({NetworkAdapterPresentation.Type(a.InterfaceType, _localizer)})  ·  IPv4: {v4}  ·  {_localizer.T("Gateway")}: {gw}";
            }));
            OtherAdaptersExpander.Visibility = Visibility.Visible;
        }
        else
        {
            OtherAdaptersExpander.Visibility = Visibility.Collapsed;
            OtherAdaptersText.Text = "";
        }
    }

    private void RefreshIpToolUi()
    {
        if (_resourcesCleaned) return;
        IpInfoRefreshButton.IsEnabled = !_ipSession.IsBusy;
        SetDiagnosticActivity(IpInfoCancelButton, IpInfoActivity, _ipSession.IsBusy, _ipSession.Phase == DiagnosticPhase.Running);
        RenderLocalIpSection();

        _ipInfoRows.Clear();
        IpInfoStatusText.Text = DiagnosticStatus(_ipSession, _localizer);
        var info = _ipSession.Result ?? _publicIpDisplayInfo;
        if (info is not null && (!_ipSession.IsBusy || _ipSession.Result is not null))
        {
            AddIpInfoRow("PublicIp", info.Ip);
            AddIpInfoRow("CountryRegion", $"{info.Country} ({info.CountryCode})");
            AddIpInfoRow("City", string.Join(", ", new[] { info.Region, info.City }.Where(item => !string.IsNullOrWhiteSpace(item) && item != "-")));
            AddIpInfoRow("Isp", info.Isp);
            AddIpInfoRow("Organization", info.Organization);
            AddIpInfoRow("AutonomousSystem", info.AutonomousSystem);
            AddIpInfoRow("Timezone", info.Timezone);
            AddIpInfoRow("IpCoordinates", PublicIpPresentation.Coordinates(info.Latitude, info.Longitude, _localizer.T("UnknownData")));
            if (_latestIpv6Status is { } v6)
            {
                var v6Text = !v6.HasLocalGlobalIpv6
                    ? _localizer.T("Ipv6NotAssigned")
                    : v6.PublicIpv6Reachable
                        ? string.Format(_localizer.T("Ipv6DualStackReachable"), v6.LocalGlobalIpv6, v6.PublicIpv6)
                        : string.Format(_localizer.T("Ipv6LocalOnlyUnreachable"), v6.LocalGlobalIpv6);
                AddIpInfoRow("Ipv6DualStackLabel", v6Text);
            }
            AddIpInfoRow("LastRefresh", info.RefreshedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"));
            if (_ipSession.Phase is not (DiagnosticPhase.Running or DiagnosticPhase.Cancelling or DiagnosticPhase.Failed or DiagnosticPhase.Cancelled))
            {
                var modeTag = _localizer.T(_publicIpLastFromCache ? "IpInfoQueryCacheTag" : "IpInfoQueryLiveTag");
                IpInfoStatusText.Text = string.Format(_localizer.T("IpInfoQueryResultDetail"), info.Ip, info.RefreshedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"), modeTag);
            }
        }
        UpdateEmptyStates();
    }

    private void RefreshDiagnosticReportUi()
    {
        if (_resourcesCleaned) return;
        ReportRunButton.IsEnabled = !_diagnosticSession.IsBusy;
        SetDiagnosticActivity(ReportCancelButton, ReportActivity, _diagnosticSession.IsBusy, _diagnosticSession.Phase == DiagnosticPhase.Running);
        _reportRows.Clear();
        ReportStatusText.Text = DiagnosticStatus(_diagnosticSession, _localizer);
        var fullReport = _diagnosticSession.Result;
        var previewReport = WorkspaceAutoLoadPolicy.ShouldAutoPreviewDiagnosticReport(
            fullReport is not null,
            _diagnosticSession.IsBusy,
            _diagnosticSession.Phase,
            _reportSelection.Report is not null)
            ? _reportSelection.Report
            : null;
        var report = fullReport ?? previewReport;
        if (report is not null)
        {
            var summary = ConnectivityQualitySummary.From(report);
            AddReportRow("HealthState", $"{StateText(report.State)} · {string.Format(_localizer.T("QualityChecksPassed"), summary.PassedChecks, summary.TotalChecks)}", AdviceForState(report.State));
            AddReportRow("CurrentNetwork", string.IsNullOrWhiteSpace(report.CurrentSsid) ? "-" : report.CurrentSsid, _localizer.T("CheckWifiPriority"));
            AddReportRow("IPv4", string.IsNullOrWhiteSpace(report.Ipv4) ? "-" : report.Ipv4, string.IsNullOrWhiteSpace(report.Ipv4) ? _localizer.T("CheckAdapter") : _localizer.T("NoActionNeeded"));
            AddReportRow("Gateway", string.IsNullOrWhiteSpace(report.Gateway) ? "-" : report.Gateway, report.State == NetworkState.GatewayIssue ? _localizer.T("CheckRouter") : _localizer.T("NoActionNeeded"));
            AddReportRow("DnsTools", ProbeSummary(report, "DNS"), report.State == NetworkState.DnsIssue ? _localizer.T("TryDnsSettings") : _localizer.T("NoActionNeeded"));
            AddReportRow("Internet", ProbeSummary(report, "HTTPS"), report.State == NetworkState.InternetIssue ? _localizer.T("CheckProxyOrIsp") : _localizer.T("NoActionNeeded"));
            if (fullReport is not null && _latestHostsSummary is { } hosts)
            {
                var hostsText = !hosts.ReadSucceeded
                    ? string.Format(_localizer.T("HostsReadFailed"), hosts.Error ?? "-")
                    : hosts.CustomEntryCount == 0
                        ? _localizer.T("HostsNoCustomEntries")
                        : string.Format(_localizer.T("HostsCustomEntriesFound"), hosts.CustomEntryCount, string.Join(", ", hosts.SampleHosts));
                var hostsAdvice = hosts.CustomEntryCount > 0 ? _localizer.T("HostsCheckAdvice") : _localizer.T("NoActionNeeded");
                AddReportRow("HostsCheckLabel", hostsText, hostsAdvice);
            }
            if (fullReport is not null && _latestProxySnapshot is { } proxySnap)
            {
                AddReportRow("ProxyVpnCheckLabel", FormatProxyAndVpnBannerText(proxySnap, NetworkEnvironmentInspector.GetDefaultRouteAdapterName()), _localizer.T("NoActionNeeded"));
            }
            ReportStatusText.Text = fullReport is not null
                ? $"{report.CheckedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {StateText(report.State)} - {LocalizeSummary(report.Summary)}"
                : string.Format(_localizer.T("ReportPreviewNotice"), report.CheckedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"));
        }
        UpdateEmptyStates();
    }

    private void SetDiagnosticActivity(Button cancel, ProgressBar activity, bool busy, bool canCancel)
    {
        cancel.Content = _localizer.T("Cancel");
        cancel.Visibility = activity.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        cancel.IsEnabled = canCancel;
    }

    private void WebsiteCancel_Click(object sender, RoutedEventArgs e) { _websiteSession.Cancel(); RefreshWebsiteUi(); }
    private void IpInfoCancel_Click(object sender, RoutedEventArgs e) { _ipSession.Cancel(); RefreshIpToolUi(); }
    private void ReportCancel_Click(object sender, RoutedEventArgs e) { _diagnosticSession.Cancel(); RefreshDiagnosticReportUi(); }
}
