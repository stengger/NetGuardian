using System;
using System.Collections.Generic;
using NetGuardian.Core.Connectivity;
using NetGuardian.Core.Models;

namespace NetGuardian.App.Presentation;

internal enum ConnectivityReportOrigin { Manual, Foreground, Background }
internal enum MeasurementFreshness { Current, Skipped, Expired }

internal sealed record DashboardMeasurement(ConnectivityReport Report, ConnectivityReportOrigin Origin,
    ProbeTimingSummary Timing, double? LastValidMs, DateTimeOffset? LastValidAt)
{
    public bool Expired(DateTimeOffset now, int intervalSeconds) => now - Report.CheckedAt >=
        TimeSpan.FromSeconds(Math.Clamp(3d * intervalSeconds, 300, 1800));
}

internal sealed class ConnectivityReportSelection
{
    private readonly Dictionary<string, DashboardMeasurement> _measurements = new();
    private DateTimeOffset _networkChangedAt;
    public ConnectivityReport? Report { get; private set; }
    public ConnectivityReportOrigin Origin { get; private set; }
    public string? KnownSsid { get; private set; }
    public bool WaitingForRecheck => Report is null && _networkChangedAt != default;
    public DashboardMeasurement? Measurement(string kind) => _measurements.GetValueOrDefault(kind);

    public MeasurementFreshness Freshness(DashboardMeasurement? sample, DateTimeOffset now, int intervalSeconds)
        => sample is null || sample.Expired(now, intervalSeconds) ? MeasurementFreshness.Expired
            : sample.Report == Report ? MeasurementFreshness.Current : MeasurementFreshness.Skipped;

    public (ConnectivityReport Report, ConnectivityReportOrigin Origin, int Index)? Diagnostics(string? group)
    {
        var sample = group is null ? null : Measurement(group);
        var report = sample?.Report ?? Report;
        if (report is null) return null;
        // 未进入延迟探测就断网时，定位整份报告中的首个失败项。
        bool Matches(ConnectivityProbe item) => sample is null || (group switch
        {
            "Gateway" => item.Name is "Gateway ping" or "Default gateway",
            "Dns" => item.Name.StartsWith("DNS ", StringComparison.OrdinalIgnoreCase),
            "Https" => item.Name.StartsWith("HTTPS ", StringComparison.OrdinalIgnoreCase),
            _ => true
        });
        var index = report.Probes.FindIndex(item => !item.Ok && Matches(item));
        if (index < 0) index = report.Probes.FindIndex(Matches);
        return (report, sample?.Origin ?? Origin, index);
    }

    public void NetworkChanged(DateTimeOffset changedAt)
    {
        if (changedAt <= _networkChangedAt) return;
        _networkChangedAt = changedAt;
        // 通知经 Dispatcher 排队时，新网络的报告可能已经先到。
        if (Report is not null && (Report.SampleStartedAt ?? Report.CheckedAt) < changedAt) Report = null;
        KnownSsid = Report?.CurrentSsid;
        foreach (var (kind, sample) in _measurements)
        {
            if (Report is null || (sample.Report.SampleStartedAt ?? sample.Report.CheckedAt) < changedAt)
                _measurements.Remove(kind);
            else if (sample.LastValidAt < changedAt)
                _measurements[kind] = sample with { LastValidAt = null, LastValidMs = null };
        }
    }

    public bool TryAccept(ConnectivityReport report, ConnectivityReportOrigin origin)
    {
        if ((report.SampleStartedAt ?? report.CheckedAt) < _networkChangedAt || Report is not null && (report.CheckedAt < Report.CheckedAt ||
            report.CheckedAt == Report.CheckedAt && origin == ConnectivityReportOrigin.Background && Origin != origin)) return false;
        if (string.IsNullOrEmpty(report.NetworkContext) || report.NetworkContext != Report?.NetworkContext ||
            KnownSsid is not null && report.CurrentSsid is not null && KnownSsid != report.CurrentSsid)
        {
            _measurements.Clear();
            KnownSsid = null;
        }
        KnownSsid = report.CurrentSsid ?? KnownSsid;
        Report = report;
        Origin = origin;
        var summary = ConnectivityQualitySummary.From(report);
        Record("Gateway", summary.Gateway);
        Record("Dns", summary.Dns);
        Record("Https", summary.Https);
        return true;

        void Record(string kind, ProbeTimingSummary timing)
        {
            if (timing.Attempted == 0) return;
            var previous = Measurement(kind);
            _measurements[kind] = new(report, origin, timing, timing.AverageMs ?? previous?.LastValidMs,
                timing.AverageMs.HasValue ? report.CheckedAt : previous?.LastValidAt);
        }
    }
}
