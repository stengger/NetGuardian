using System;
using System.Collections.Generic;
using System.Linq;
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

    private async Task RefreshPublicIpInfoAsync()
    {
        if (_resourcesCleaned || _ipSession.IsBusy) return;
        await _ipSession.RunAsync(async token =>
        {
            var ipv6Task = NetworkEnvironmentInspector.ProbeIpv6StatusAsync(token);
            var routeTask = Task.Run(() => NetworkEnvironmentInspector.GetDefaultRouteAdapterName(), token);
            var proxyTask = Task.Run(() => ProxyAndVpnInspector.Inspect(), token);
            var info = await _publicIpInfo.GetAsync(token, forceRefresh: true);
            _latestIpv6Status = await ipv6Task;
            _latestDefaultRouteAdapter = await routeTask;
            _latestProxySnapshot = await proxyTask;
            return info;
        }, RefreshIpToolUi);
        if (!_resourcesCleaned)
        {
            if (_latestProxySnapshot is { } snap) ApplyProxyAndVpnSnapshot(snap, _latestDefaultRouteAdapter, refreshIpTable: false);
            DiagnosticLog(IpInfoStatusText.Text, _ipSession.Phase == DiagnosticPhase.Failed ? UiLogLevel.Error : UiLogLevel.Information);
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

    private void RefreshIpToolUi()
    {
        if (_resourcesCleaned) return;
        IpInfoRefreshButton.IsEnabled = !_ipSession.IsBusy;
        SetDiagnosticActivity(IpInfoCancelButton, IpInfoActivity, _ipSession.IsBusy, _ipSession.Phase == DiagnosticPhase.Running);
        _ipInfoRows.Clear();
        IpInfoStatusText.Text = DiagnosticStatus(_ipSession, _localizer);
        if (_ipSession.Result is { } info)
        {
            AddIpInfoRow("PublicIp", info.Ip);
            AddIpInfoRow("CountryRegion", $"{info.Country} ({info.CountryCode})");
            AddIpInfoRow("City", string.Join(", ", new[] { info.Region, info.City }.Where(item => !string.IsNullOrWhiteSpace(item) && item != "-")));
            AddIpInfoRow("Isp", info.Isp);
            AddIpInfoRow("Organization", info.Organization);
            AddIpInfoRow("AutonomousSystem", info.AutonomousSystem);
            AddIpInfoRow("Timezone", info.Timezone);
            AddIpInfoRow("IpCoordinates", PublicIpPresentation.Coordinates(info.Latitude, info.Longitude, _localizer.T("UnknownData")));
            if (_latestProxySnapshot is { } proxySnap)
            {
                AddIpInfoRow("SystemProxyRowLabel", ProxyVpnPresentation.FormatSystemProxyValue(proxySnap, _localizer));
                AddIpInfoRow("ActiveVpnRowLabel", ProxyVpnPresentation.FormatVpnValue(proxySnap, _localizer));
            }
            if (_latestIpv6Status is { } v6)
            {
                var v6Text = !v6.HasLocalGlobalIpv6
                    ? _localizer.T("Ipv6NotAssigned")
                    : v6.PublicIpv6Reachable
                        ? string.Format(_localizer.T("Ipv6DualStackReachable"), v6.LocalGlobalIpv6, v6.PublicIpv6)
                        : string.Format(_localizer.T("Ipv6LocalOnlyUnreachable"), v6.LocalGlobalIpv6);
                AddIpInfoRow("Ipv6DualStackLabel", v6Text);
            }
            AddIpInfoRow("DefaultOutboundLabel", string.IsNullOrWhiteSpace(_latestDefaultRouteAdapter) ? _localizer.T("DefaultRouteNone") : _latestDefaultRouteAdapter);
            AddIpInfoRow("LastRefresh", info.RefreshedAt.ToString("yyyy-MM-dd HH:mm:ss"));
            IpInfoStatusText.Text = string.Format(_localizer.T("IpInfoQueryResult"), info.Ip, info.RefreshedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"));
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
        if (_diagnosticSession.Result is { } report)
        {
            var summary = ConnectivityQualitySummary.From(report);
            AddReportRow("HealthState", $"{StateText(report.State)} · {string.Format(_localizer.T("QualityChecksPassed"), summary.PassedChecks, summary.TotalChecks)}", AdviceForState(report.State));
            AddReportRow("CurrentNetwork", string.IsNullOrWhiteSpace(report.CurrentSsid) ? "-" : report.CurrentSsid, _localizer.T("CheckWifiPriority"));
            AddReportRow("IPv4", string.IsNullOrWhiteSpace(report.Ipv4) ? "-" : report.Ipv4, string.IsNullOrWhiteSpace(report.Ipv4) ? _localizer.T("CheckAdapter") : _localizer.T("NoActionNeeded"));
            AddReportRow("Gateway", string.IsNullOrWhiteSpace(report.Gateway) ? "-" : report.Gateway, report.State == NetworkState.GatewayIssue ? _localizer.T("CheckRouter") : _localizer.T("NoActionNeeded"));
            AddReportRow("DnsTools", ProbeSummary(report, "DNS"), report.State == NetworkState.DnsIssue ? _localizer.T("TryDnsSettings") : _localizer.T("NoActionNeeded"));
            AddReportRow("Internet", ProbeSummary(report, "HTTPS"), report.State == NetworkState.InternetIssue ? _localizer.T("CheckProxyOrIsp") : _localizer.T("NoActionNeeded"));
            if (_latestHostsSummary is { } hosts)
            {
                var hostsText = !hosts.ReadSucceeded
                    ? string.Format(_localizer.T("HostsReadFailed"), hosts.Error ?? "-")
                    : hosts.CustomEntryCount == 0
                        ? _localizer.T("HostsNoCustomEntries")
                        : string.Format(_localizer.T("HostsCustomEntriesFound"), hosts.CustomEntryCount, string.Join(", ", hosts.SampleHosts));
                var hostsAdvice = hosts.CustomEntryCount > 0 ? _localizer.T("HostsCheckAdvice") : _localizer.T("NoActionNeeded");
                AddReportRow("HostsCheckLabel", hostsText, hostsAdvice);
            }
            if (_latestProxySnapshot is { } proxySnap)
            {
                AddReportRow("ProxyVpnCheckLabel", FormatProxyAndVpnBannerText(proxySnap, NetworkEnvironmentInspector.GetDefaultRouteAdapterName()), _localizer.T("NoActionNeeded"));
            }
            ReportStatusText.Text = $"{report.CheckedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {StateText(report.State)} - {LocalizeSummary(report.Summary)}";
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
