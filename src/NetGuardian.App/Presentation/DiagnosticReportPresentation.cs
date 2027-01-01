using System;
using System.Collections.Generic;
using System.Linq;
using NetGuardian.Core.Connectivity;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Models;
using NetGuardian.Core.Network;

namespace NetGuardian.App.Presentation;

internal sealed record DiagnosticReportRow(string Item, string Result, string Advice);

// 只在本轮检测完成时一起发布，重绘不读取其他工具页的实时数据。
internal sealed record DiagnosticReportSnapshot(ConnectivityReport Report, HostsFileSummary Hosts,
    ProxyAndVpnSnapshot Proxy, string? Route);

internal static class DiagnosticReportPresentation
{
    internal static string Conclusion(ConnectivityReport report, Localizer text)
    {
        var summary = ConnectivityQualitySummary.From(report);
        var failed = summary.TotalChecks - summary.PassedChecks;
        var checks = summary.TotalChecks == 0 ? text.T("ReportUntested")
            : failed > 0 ? string.Format(text.T("ReportFailedProbes"), failed, summary.TotalChecks)
            : string.Format(text.T("ReportPassedProbes"), summary.TotalChecks);
        var missing = new List<string>();
        if (summary.Dns.Attempted == 0) missing.Add("DNS");
        if (summary.Https.Attempted == 0) missing.Add("HTTPS");
        if (summary.TotalChecks > 0 && missing.Count > 0)
            checks += " · " + string.Join(" / ", missing) + " " + text.T("ReportUntested");
        return text.T(report.State.ToString()) + " · " + checks;
    }

    internal static IReadOnlyList<DiagnosticReportRow> Rows(DiagnosticReportSnapshot snapshot, Localizer text) =>
        Build(snapshot.Report, text, snapshot);

    internal static IReadOnlyList<DiagnosticReportRow> Rows(ConnectivityReport report, Localizer text) =>
        Build(report, text, null);

    private static IReadOnlyList<DiagnosticReportRow> Build(ConnectivityReport report, Localizer text, DiagnosticReportSnapshot? snapshot)
    {
        var rows = new List<DiagnosticReportRow>();
        void AddReportRow(string key, string result, string advice) => rows.Add(new(text.T(key), result, advice));
        var summary = ConnectivityQualitySummary.From(report);
        var none = text.T("NoActionNeeded");
        var retry = text.T("ReportNeedsCheck");
        var noData = text.T("ReportNoData");
        var missing = text.T("ReportMissing");
        var untested = text.T("ReportUntested");
        var skipped = report.IsLightweight ? text.T("ReportLight")
            : report.State is NetworkState.WifiDisabled or NetworkState.WifiDisconnected or NetworkState.Disconnected
                or NetworkState.AdapterFault or NetworkState.DnsIssue ? text.T("ReportSkipped") : text.T("ReportFull");

        bool? Observed(string name) => report.Probes.FirstOrDefault(p => p.Name == name)?.Ok;
        void Targets(string key, ProbeTimingSummary probes, int required, string failure)
        {
            if (probes.Attempted == 0)
            {
                AddReportRow(key, untested, report.IsLightweight && key == "Internet" ? retry : skipped);
                return;
            }
            var advice = probes.Succeeded < required ? text.T(failure)
                : probes.Succeeded < probes.Attempted ? text.T("ReportPartial") : none;
            AddReportRow(key, $"{probes.Succeeded}/{probes.Attempted}", advice);
        }

        var checks = summary.TotalChecks == 0 ? noData
            : string.Format(text.T("QualityChecksPassed"), summary.PassedChecks, summary.TotalChecks);
        var overall = report.Ok && summary.Https.Attempted == 0 ? text.T("ReportFull") : AdviceForState(report.State, text);
        AddReportRow("HealthState", $"{text.T(report.State.ToString())} · {checks}", overall);
        var disconnected = Observed("Wi-Fi connection") == false || report.State == NetworkState.WifiDisconnected;
        if (report.WifiQueryFailed) AddReportRow("CurrentNetwork", noData, retry);
        else if (disconnected) AddReportRow("CurrentNetwork", text.T("WifiDisconnected"), text.T("ConnectWifi"));
        else if (string.IsNullOrWhiteSpace(report.CurrentSsid)) AddReportRow("CurrentNetwork", noData, skipped);
        else AddReportRow("CurrentNetwork", report.CurrentSsid, text.T("CheckWifiPriority"));

        if (Observed("IPv4") == false) AddReportRow("IPv4", missing, text.T("CheckAdapter"));
        else if (string.IsNullOrWhiteSpace(report.Ipv4)) AddReportRow("IPv4", noData, skipped);
        else AddReportRow("IPv4", report.Ipv4, none);

        var address = string.IsNullOrWhiteSpace(report.Gateway) ? noData : report.Gateway;
        if (summary.Gateway.Attempted > 0)
            AddReportRow("Gateway", address, summary.Gateway.Succeeded > 0 ? none : text.T("ReportPingSilent"));
        else if (Observed("Default gateway") == false || report.State == NetworkState.GatewayIssue)
            AddReportRow("Gateway", report.Gateway ?? missing, text.T("CheckRouter"));
        else AddReportRow("Gateway", address, $"Ping · {untested}");
        Targets("DnsTools", summary.Dns, 1, "TryDnsSettings");
        Targets("Internet", summary.Https, Math.Min(2, summary.Https.Attempted), "CheckProxyOrIsp");

        if (snapshot is not null)
        {
            var hosts = snapshot.Hosts;
            var hostsText = !hosts.ReadSucceeded
                ? string.Format(text.T("HostsReadFailed"), hosts.Error ?? "-")
                : hosts.CustomEntryCount == 0
                    ? text.T("HostsNoCustomEntries")
                    : string.Format(text.T("HostsCustomEntriesFound"), hosts.CustomEntryCount, string.Join(", ", hosts.SampleHosts));
            var advice = !hosts.ReadSucceeded ? retry : hosts.CustomEntryCount > 0 ? text.T("HostsCheckAdvice") : none;
            AddReportRow("HostsCheckLabel", hostsText, advice);
            AddReportRow("ProxyVpnCheckLabel", ProxyVpnPresentation.FormatBanner(snapshot.Proxy, snapshot.Route, text),
                snapshot.Proxy.LocalProxyReachable == false ? text.T("CheckProxyOrIsp") : text.T("ReportContext"));
        }
        return rows;
    }

    private static string AdviceForState(NetworkState state, Localizer text)
    {
        return state switch
        {
            NetworkState.Healthy => text.T("NoActionNeeded"),
            NetworkState.WifiDisabled => text.T("CheckWifiSwitch"),
            NetworkState.WifiDisconnected => text.T("ConnectWifi"),
            NetworkState.AdapterFault or NetworkState.Disconnected => text.T("CheckAdapter"),
            NetworkState.GatewayIssue => text.T("CheckRouter"),
            NetworkState.DnsIssue => text.T("TryDnsSettings"),
            NetworkState.InternetIssue => text.T("CheckProxyOrIsp"),
            _ => text.T("RunAgainLater")
        };
    }
}
