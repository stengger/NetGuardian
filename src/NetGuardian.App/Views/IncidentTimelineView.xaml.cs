using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Logging;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Models;

namespace NetGuardian.App.Views;

public partial class IncidentTimelineView : UserControl
{
    private sealed record Row(IncidentSummary Incident, string Title);
    private IReadOnlyList<IncidentSummary>? _history;
    private QualityTrendSummary? _trend;
    private NetworkSlaSummary? _sla7;
    private NetworkSlaSummary? _sla30;
    private bool _refreshing;
    private readonly RoutedUICommand _allLogsCommand;
    public string? SelectedIncidentId => (HistoryList.SelectedItem as Row)?.Incident.Id;
    public event RoutedEventHandler? OpenAllLogsRequested;

    public IncidentTimelineView()
    {
        InitializeComponent();
        // 与页外的“全部日志”按钮共享操作；保留键盘直接打开日志的入口。
        _allLogsCommand = new RoutedUICommand(_localizer.T("IncidentAllLogs"), "AllLogs", typeof(IncidentTimelineView));
        InputBindings.Add(new KeyBinding(_allLogsCommand, Key.L, ModifierKeys.Control));
        CommandBindings.Add(new CommandBinding(_allLogsCommand, (_, e) => OpenAllLogsRequested?.Invoke(this, e)));
        SetLanguage(false);
    }

    private bool _english;
    private readonly Localizer _localizer = new();
    public void SetLanguage(bool english)
    {
        _english = english;
        _localizer.SetLanguage(english ? "en-US" : "zh-CN");
        _allLogsCommand.Text = _localizer.T("IncidentAllLogs");
        Language = System.Windows.Markup.XmlLanguage.GetLanguage(_localizer.Language);
        EmptyText.Text = _localizer.T("IncidentEmpty");
        HistoryHeading.Text = _localizer.T("IncidentHistory");
        TimelineHeading.Text = _localizer.T("IncidentTimeline");
        RawDetails.Header = _localizer.T("IncidentRawDetails");
        ObservabilityHeading.Text = _localizer.T("ObservabilityHeading");
        Obs7dLabel.Text = _localizer.T("Obs7dLabel");
        Obs30dLabel.Text = _localizer.T("Obs30dLabel");
        ObsMttrLabel.Text = _localizer.T("ObsMttrLabel");
        ObsLongestLabel.Text = _localizer.T("ObsLongestLabel");
        ObsTrendHeading.Text = _localizer.T("ObsTrendHeading");
        ObsWifiRankingHeading.Text = _localizer.T("ObsWifiRankingHeading");
        AutomationProperties.SetName(HistoryList, _localizer.T("IncidentListAccessible"));
        AutomationProperties.SetName(StepsList, _localizer.T("IncidentStepsAccessible"));
        AutomationProperties.SetName(RawText, _localizer.T("IncidentRawAccessible"));
        var history = _history;
        _history = null;
        if (history != null) ShowIncidents(history);
        RenderObservability();
    }

    public void ShowObservability(NetworkSlaSummary sla7, NetworkSlaSummary sla30, QualityTrendSummary trend)
    {
        _sla7 = sla7;
        _sla30 = sla30;
        _trend = trend;
        RenderObservability();
    }

    public void ShowIncidents(IReadOnlyList<IncidentSummary> incidents, string? selectId = null)
    {
        if (ReferenceEquals(incidents, _history) && (selectId is null || selectId == SelectedIncidentId)) return;
        var previous = SelectedIncidentId;
        var wanted = selectId ?? previous;
        _refreshing = true;
        try
        {
            if (!ReferenceEquals(incidents, _history))
            {
                _history = incidents;
                HistoryList.ItemsSource = incidents.Select(i => new Row(i, IncidentPresentation.HomeText(i, _english))).ToArray();
            }
            var rows = HistoryList.Items.Cast<Row>();
            HistoryList.SelectedItem = rows.FirstOrDefault(r => r.Incident.Id == wanted) ?? rows.FirstOrDefault();
            HistoryDetails.Visibility = incidents.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            EmptyText.Visibility = incidents.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (selectId != null && HistoryList.SelectedItem != null) HistoryList.ScrollIntoView(HistoryList.SelectedItem);
        }
        finally { _refreshing = false; }
        Render(previous != SelectedIncidentId);
    }

    private void RenderObservability()
    {
        var sla7 = _sla7 ?? NetworkObservabilityAnalyzer.ComputeSla(_history ?? [], 7);
        var sla30 = _sla30 ?? NetworkObservabilityAnalyzer.ComputeSla(_history ?? [], 30);
        var insufficient = _localizer.T("ObsInsufficient");
        Obs7dValue.Text = sla7.AvailabilityPercent is { } a7 ? $"{a7:F2}%" : insufficient;
        Obs30dValue.Text = sla30.AvailabilityPercent is { } a30 ? $"{a30:F2}%" : insufficient;
        var coverageLabel = _localizer.T("ObsCoverage");
        Obs7dCoverageText.Text = $"{coverageLabel} {sla7.CoveragePercent:F2}%";
        Obs30dCoverageText.Text = $"{coverageLabel} {sla30.CoveragePercent:F2}%";
        ObsRecoveryOutcomesText.Text = string.Format(_localizer.T("ObsRecoveryOutcomes"), sla7.RecoveredCount, sla7.UnrecoveredCount, sla7.UnknownRecoveryCount);
        ObsMttrValue.Text = sla7.MttrMinutes is { } mttr ? $"{mttr:F1} min" : "—";
        var longest = sla7.LongestOutageMinutes is { } lo ? $"{lo:F1} min" : "—";
        var recoveryRate = sla7.RecoveryRatePercent is { } rate ? $"{rate:F0}%" : "—";
        ObsLongestValue.Text = $"{longest} / {recoveryRate}";

        if (sla7.WifiStabilityRanking.Count == 0)
        {
            ObsWifiRankingText.Text = _localizer.T("ObsNoWifiRecords");
        }
        else
        {
            ObsWifiRankingText.Text = string.Join(Environment.NewLine, sla7.WifiStabilityRanking.Take(3).Select((stat, idx) =>
            {
                var unit = _localizer.T("ObsOutageUnit");
                var avgText = stat.AverageRecoveryMinutes is { } m ? $" · MTTR {m:F1}m" : "";
                return $"{idx + 1}. {stat.Ssid}: {stat.OutageCount} {unit} ({stat.RecoveredCount}/{stat.OutageCount}){avgText}";
            }));
        }

        if (_trend is null || _trend.SampleCount == 0)
        {
            ObsTrendMetricsText.Text = _localizer.T("ObsNoBaseline");
            LatencyTrendLine.Points = new PointCollection();
        }
        else
        {
            var p50 = _trend.P50HttpsMs is { } p50v ? $"{p50v:F0} ms" : "—";
            var p95 = _trend.P95HttpsMs is { } p95v ? $"{p95v:F0} ms" : "—";
            var sig = _trend.AverageSignalPercent is { } sv ? $"{sv:F0}%" : "—";
            ObsTrendMetricsText.Text = string.Format(_localizer.T("ObsTrendMetrics"), p50, p95, sig, _trend.SampleCount);
            PlotLatencyPolyline();
        }
    }

    private void LatencyTrendCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => PlotLatencyPolyline();

    private void PlotLatencyPolyline()
    {
        if (_trend is null || _trend.RecentPoints.Count == 0)
        {
            LatencyTrendLine.Points = new PointCollection();
            return;
        }

        var valid = _trend.RecentPoints.Where(p => p.HttpsAvgMs is { } ms && double.IsFinite(ms) && ms >= 0).ToList();
        if (valid.Count == 0)
        {
            LatencyTrendLine.Points = new PointCollection();
            return;
        }

        var width = LatencyTrendCanvas.ActualWidth > 20 ? LatencyTrendCanvas.ActualWidth : 280;
        var height = LatencyTrendCanvas.ActualHeight > 20 ? LatencyTrendCanvas.ActualHeight : 56;
        var maxMs = Math.Max(20.0, valid.Max(p => p.HttpsAvgMs!.Value));
        var pts = new PointCollection(valid.Count);
        for (var i = 0; i < valid.Count; i++)
        {
            var x = valid.Count == 1 ? width / 2.0 : (width - 8) * i / (valid.Count - 1) + 4;
            var ratio = valid[i].HttpsAvgMs!.Value / maxMs;
            var y = height - 4 - ratio * (height - 10);
            pts.Add(new Point(x, y));
        }
        LatencyTrendLine.Points = pts;
    }

    private void HistoryPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || e.Delta == 0 || Keyboard.Modifiers != ModifierKeys.None) return;
        var page = IncidentPageScrollViewer;
        if (e.Delta > 0 ? page.VerticalOffset <= 0 : page.VerticalOffset >= page.ScrollableHeight) return;
        // 整页优先滚动，让故障经过可直接到达；页面到边界后仍可浏览历史列表。
        e.Handled = true;
        page.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = Mouse.MouseWheelEvent
        });
    }

    private void HistorySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_refreshing) Render(true);
    }

    private void Render(bool resetRaw)
    {
        if (resetRaw) { RawDetails.IsExpanded = false; RawText.Clear(); }
        var incident = (HistoryList.SelectedItem as Row)?.Incident;
        CountsText.Text = incident is null ? "" : IncidentPresentation.Counts(incident, _english);
        StepsList.ItemsSource = incident?.Steps.Select(s => IncidentPresentation.Describe(s, _english));
        if (RawDetails.IsExpanded) ShowRaw();
    }

    private void RawExpanded(object sender, RoutedEventArgs e) => ShowRaw();
    private void ShowRaw()
    {
        var steps = (HistoryList.SelectedItem as Row)?.Incident.Steps;
        RawText.Text = steps is null ? "" : string.Join(Environment.NewLine, steps.Select(s => s.RawLog).Where(line => line != null));
    }
}
