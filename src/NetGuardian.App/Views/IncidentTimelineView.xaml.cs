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
    private bool? _showTrends;
    private readonly RoutedUICommand _allLogsCommand;
    public string? SelectedIncidentId => (HistoryList.SelectedItem as Row)?.Incident.Id;
    public event RoutedEventHandler? OpenAllLogsRequested;

    public IncidentTimelineView()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) => { if (!IsVisible) CloseReplay(); };
        SizeChanged += (_, _) => UpdateViewport();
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
        if (_english != english) CloseReplay();
        _english = english;
        OpenReplay.Content = english ? "Replay & drills" : "回放与演练";
        _localizer.SetLanguage(english ? "en-US" : "zh-CN");
        _allLogsCommand.Text = _localizer.T("IncidentAllLogs");
        Language = System.Windows.Markup.XmlLanguage.GetLanguage(_localizer.Language);
        EmptyText.Text = _localizer.T("IncidentEmpty");
        HistoryHeading.Text = _localizer.T("IncidentHistory");
        TimelineHeading.Text = _localizer.T("IncidentTimeline");
        RawDetails.Header = _localizer.T("IncidentRawDetails");
        UpdateTrendVisibility();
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
        if (selectId != null) CloseReplay();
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
            HistoryEmptyState.Visibility = incidents.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (selectId != null && HistoryList.SelectedItem != null) HistoryList.ScrollIntoView(HistoryList.SelectedItem);
        }
        finally { _refreshing = false; }
        Render(previous != SelectedIncidentId);
    }

    private void ShowAvailability(NetworkSlaSummary summary, TextBlock value, TextBlock coverage)
    {
        var seconds = summary.ObservedSeconds;
        var label = _localizer.T("ObsCoverage");
        if (seconds <= 0 || summary.AvailabilityPercent is not { } available)
        {
            value.Text = _localizer.T("ObsInsufficient");
            coverage.Text = $"{label} {0:F2}%";
            coverage.ToolTip = null;
            return;
        }

        var rate = $"{available:F2}%";
        var duration = seconds switch
        {
            >= 86400 => _english ? $"{seconds / 86400:0.##} d" : $"{seconds / 86400:0.##} 天",
            >= 3600 => _english ? $"{seconds / 3600:0.##} h" : $"{seconds / 3600:0.##} 小时",
            >= 60 => _english ? $"{seconds / 60:0.#} min" : $"{seconds / 60:0.#} 分钟",
            >= 1 => _english ? $"{seconds:0.#} s" : $"{seconds:0.#} 秒",
            _ => _english ? "<1 s" : "<1 秒"
        };
        var percent = summary.CoveragePercent < .01 ? "<0.01%" : $"{summary.CoveragePercent:F2}%";
        // 低覆盖标记只用于说明样本规模，不参与故障或恢复决策。
        var limited = summary.CoveragePercent < 5;
        var observed = _english ? $"Observed {duration}" : $"有效观测 {duration}";
        value.Text = limited ? (_english ? "Low coverage" : "观测不足") : rate;
        coverage.Text = observed + (limited ? (_english ? $" · Limited · {rate}" : $" · 样本有限 · {rate}") : "") +
            $"\n{label} {percent}";
        coverage.ToolTip = limited ? (_english ? "Observed less than 5% of this period." : "有效观测时间不足本周期的 5%。") : null;
    }

    private void RenderObservability()
    {
        var sla7 = _sla7 ?? NetworkObservabilityAnalyzer.ComputeSla(_history ?? [], 7);
        var sla30 = _sla30 ?? NetworkObservabilityAnalyzer.ComputeSla(_history ?? [], 30);
        ShowAvailability(sla7, Obs7dValue, Obs7dCoverageText);
        ShowAvailability(sla30, Obs30dValue, Obs30dCoverageText);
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

    private void UpdateViewport()
    {
        UpdateTrendVisibility();
        var stacked = ActualWidth < 720;
        if (stacked == (HistorySplitter.ResizeDirection == GridResizeDirection.Rows)) return;

        HistorySplitter.ResizeDirection = stacked ? GridResizeDirection.Rows : GridResizeDirection.Columns;
        Grid.SetColumn(HistorySplitter, stacked ? 0 : 1);
        Grid.SetRow(HistorySplitter, stacked ? 1 : 0);
        Grid.SetColumn(TimelineCard, stacked ? 0 : 2);
        Grid.SetRow(TimelineCard, stacked ? 2 : 0);
        HistoryColumn.MinWidth = stacked ? 0 : 240;
        TimelineColumn.MinWidth = stacked ? 0 : 280;
        HistoryColumn.Width = new GridLength(2, GridUnitType.Star);
        DividerColumn.Width = new GridLength(stacked ? 0 : 18);
        TimelineColumn.Width = stacked ? new GridLength(0) : new GridLength(3, GridUnitType.Star);
        HistoryRow.MinHeight = TimelineRow.MinHeight = stacked ? 72 : 0;
        HistoryRow.Height = new GridLength(1, GridUnitType.Star);
        DividerRow.Height = new GridLength(stacked ? 18 : 0);
        TimelineRow.Height = stacked ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
    }

    private void TrendToggle_Click(object sender, RoutedEventArgs e)
    {
        _showTrends = TrendDetails.Visibility != Visibility.Visible;
        UpdateTrendVisibility();
    }

    private void OverviewSummary_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateTrendVisibility();

    private void UpdateTrendVisibility()
    {
        var expanded = _showTrends ?? ActualHeight > 560;
        TrendToggle.Content = _localizer.T(expanded ? "ObsCollapseTrends" : "ObsExpandTrends");
        // 即使在小窗口手动展开，也给下方两个独立视口和分隔条留出空间。
        const double minimumHistoryHeight = 72 * 2 + 18;
        var padding = ObservabilityCard.Padding;
        var border = ObservabilityCard.BorderThickness;
        var inset = padding.Top + padding.Bottom + border.Top + border.Bottom + ObservabilityCard.Margin.Bottom;
        TrendDetails.MaxHeight = Math.Max(0, ActualHeight - OverviewSummary.ActualHeight - inset - minimumHistoryHeight);
        TrendDetails.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
    }

    private void HistorySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_refreshing) Render(true);
    }

    private void Render(bool resetRaw)
    {
        if (resetRaw)
        {
            RawDetails.IsExpanded = false;
            RawText.Clear();
            TimelineScroll.ScrollToTop();
        }
        var incident = (HistoryList.SelectedItem as Row)?.Incident;
        CountsText.Text = incident is null ? "" : IncidentPresentation.Counts(incident, _english);
        StepsList.ItemsSource = incident?.Steps.Select(s => IncidentPresentation.Describe(s, _english));
        if (RawDetails.IsExpanded) ShowRaw();
    }

    private void OpenReplay_Click(object sender, RoutedEventArgs e)
    {
        var replay = new IncidentReplayView();
        replay.Closed += (_, _) => { CloseReplay(); OpenReplay.Focus(); };
        ReplayHost.Content = replay;
        replay.Open((HistoryList.SelectedItem as Row)?.Incident, _english);
        Overview.Visibility = Visibility.Collapsed;
        ReplayHost.Visibility = Visibility.Visible;
        replay.SourcePicker.Focus();
    }

    private void CloseReplay()
    {
        ReplayHost.Visibility = Visibility.Collapsed;
        ReplayHost.Content = null;
        Overview.Visibility = Visibility.Visible;
    }

    private void RawExpanded(object sender, RoutedEventArgs e) => ShowRaw();
    private void ShowRaw()
    {
        var steps = (HistoryList.SelectedItem as Row)?.Incident.Steps;
        RawText.Text = steps is null ? "" : string.Join(Environment.NewLine, steps.Select(s => s.RawLog).Where(line => line != null));
    }
}
