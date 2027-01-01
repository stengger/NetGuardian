using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Network;

namespace NetGuardian.App.Views;

public sealed record HostsDisplayRow(
    int LineNumber,
    string LineText,
    string IpAddress,
    string Hostname,
    string StatusText,
    string Tone,
    string Comment,
    bool HasAnomaly,
    bool IsCommentedOut);

public partial class HostsInspectorView : UserControl
{
    public event EventHandler? RefreshRequested;
    public event EventHandler? CopyRequested;
    public event EventHandler? LocateFileRequested;

    private readonly ObservableCollection<HostsDisplayRow> _rows = new();
    private HostsInspectionReport? _report;
    private Localizer _localizer = new();

    public string RedactedSummary { get; private set; } = "";

    public HostsInspectorView()
    {
        InitializeComponent();
        EntriesGrid.ItemsSource = _rows;
    }

    public void ApplyLocalization(Localizer localizer)
    {
        _localizer = localizer;
        Language = System.Windows.Markup.XmlLanguage.GetLanguage(localizer.Language);
        IntroText.Text = localizer.T("HostsViewIntro");
        RefreshButton.Content = localizer.T("Refresh");
        CopyButton.Content = localizer.T("HostsCopyAll");
        ClearFilterButton.Content = localizer.T("HostsClearFilter");
        LocateFileButton.Content = localizer.T("HostsLocateFile");
        SearchTextBox.PlaceholderText = localizer.T("HostsSearchPlaceholder");
        AutomationProperties.SetName(SearchTextBox, localizer.T("HostsSearchPlaceholder"));
        AutomationProperties.SetName(FilterComboBox, localizer.T("HostsFilterLabel"));
        AutomationProperties.SetName(EntriesGrid, localizer.T("HostsTab"));
        FilterActiveItem.Content = localizer.T("HostsFilterActive");
        FilterAnomaliesItem.Content = localizer.T("HostsFilterAnomalies");
        FilterAllItem.Content = localizer.T("HostsFilterAll");
        LineColumn.Header = localizer.T("HostsColLine");
        IpColumn.Header = localizer.T("HostsColIp");
        HostColumn.Header = localizer.T("HostsColHost");
        StatusColumn.Header = localizer.T("HostsColStatus");
        CommentColumn.Header = localizer.T("HostsColComment");
        RenderCurrent();
    }

    public void SetReport(HostsInspectionReport report, Localizer localizer)
    {
        _report = report;
        _localizer = localizer;
        CopyFeedbackText.Text = "";
        RenderCurrent();
    }

    public void ShowCopyFeedback(string message) => CopyFeedbackText.Text = message;

    private void RenderCurrent()
    {
        if (!IsInitialized || EntriesGrid is null || EmptyState is null) return;
        _rows.Clear();
        ClearFilterButton.IsEnabled = false;
        if (_report is null)
        {
            SummaryText.Text = _localizer.T("HostsNotLoaded");
            AnomalyBanner.Visibility = Visibility.Collapsed;
            CopyButton.IsEnabled = false;
            EmptyText.Text = _localizer.T("HostsNotLoaded");
            EmptyState.Visibility = Visibility.Visible;
            EntriesGrid.Visibility = Visibility.Collapsed;
            RedactedSummary = "";
            return;
        }

        if (!_report.ReadSucceeded)
        {
            SummaryText.Text = string.Format(_localizer.T("HostsReadFailed"), _report.Error ?? "-");
            AnomalyBanner.Visibility = Visibility.Collapsed;
            CopyButton.IsEnabled = false;
            EmptyText.Text = SummaryText.Text;
            EmptyState.Visibility = Visibility.Visible;
            EntriesGrid.Visibility = Visibility.Collapsed;
            RedactedSummary = "";
            return;
        }

        CopyButton.IsEnabled = true;
        var hashShort = string.IsNullOrWhiteSpace(_report.EffectiveSha256) ? "-" : _report.EffectiveSha256[..Math.Min(12, _report.EffectiveSha256.Length)];
        var summary = string.Format(
            _localizer.T("HostsSummaryFormat"),
            _report.CustomActiveCount,
            _report.ActiveEntries.Count,
            _report.CommentedEntries.Count,
            _report.Anomalies.Count,
            hashShort);
        if (_report.Truncated)
        {
            summary += " · " + _localizer.T("HostsTruncatedHint");
        }

        if (_report.Anomalies.Count > 0)
        {
            AnomalyBanner.Visibility = Visibility.Visible;
            AnomalyBannerTitle.Text = string.Format(_localizer.T("HostsAnomalyBannerTitle"), _report.CriticalAnomalyCount, _report.WarningAnomalyCount);
            AnomalyBannerDetail.Text = string.Join("；", _report.Anomalies.Take(4).Select(FormatAnomaly));
        }
        else
        {
            AnomalyBanner.Visibility = Visibility.Collapsed;
        }

        var anomalyByLine = _report.Anomalies
            .GroupBy(item => item.LineNumber)
            .ToDictionary(group => group.Key, group => group.ToList());

        var mode = (FilterComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "active";
        var query = (SearchTextBox.Text ?? "").Trim();

        IEnumerable<HostsEntry> source = mode switch
        {
            "all" => _report.ActiveEntries.Concat(_report.CommentedEntries).OrderBy(entry => entry.LineNumber),
            _ => _report.ActiveEntries
        };

        foreach (var entry in source)
        {
            anomalyByLine.TryGetValue(entry.LineNumber, out var lineAnomalies);
            var matchedAnomalies = lineAnomalies?
                .Where(item => item.Hostname is null || item.Hostname.Equals(entry.Hostname, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var hasAnomaly = matchedAnomalies is { Count: > 0 };
            if (mode == "anomalies" && !hasAnomaly) continue;

            if (query.Length > 0
                && !entry.Hostname.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !entry.IpAddress.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !(entry.InlineComment?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false))
            {
                continue;
            }

            var statusText = hasAnomaly
                ? string.Join(" / ", matchedAnomalies!.Select(item => AnomalyKindLabel(item.Kind)).Distinct())
                : entry.IsCommentedOut
                    ? _localizer.T("HostsStatusCommented")
                    : entry.IsBuiltInDefault
                        ? _localizer.T("HostsStatusBuiltIn")
                        : _localizer.T("HostsStatusCustom");

            var tone = hasAnomaly
                ? (matchedAnomalies!.Any(a => a.Severity == HostsAnomalySeverity.Critical) ? "Danger" : "Warning")
                : entry.IsCommentedOut || entry.IsBuiltInDefault
                    ? "Muted"
                    : "Info";

            _rows.Add(new HostsDisplayRow(
                entry.LineNumber,
                $"L{entry.LineNumber}",
                entry.IpAddress,
                entry.Hostname,
                statusText,
                tone,
                entry.InlineComment ?? "—",
                hasAnomaly,
                entry.IsCommentedOut));
        }

        if (mode == "anomalies" || mode == "all")
        {
            foreach (var malformed in _report.Anomalies.Where(item => item.Kind == HostsAnomalyKind.MalformedLine))
            {
                if (query.Length > 0 && !malformed.Detail.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
                _rows.Add(new HostsDisplayRow(
                    malformed.LineNumber,
                    $"L{malformed.LineNumber}",
                    malformed.IpAddress ?? "—",
                    malformed.Detail,
                    AnomalyKindLabel(HostsAnomalyKind.MalformedLine),
                    "Warning",
                    "—",
                    true,
                    false));
            }
        }

        var hasRows = _rows.Count > 0;
        EntriesGrid.Visibility = hasRows ? Visibility.Visible : Visibility.Collapsed;
        EmptyState.Visibility = hasRows ? Visibility.Collapsed : Visibility.Visible;
        EmptyText.Text = query.Length > 0
            ? _localizer.T("HostsEmptySearch")
            : mode == "anomalies"
                ? _localizer.T("HostsEmptyNoAnomalies")
                : _localizer.T("HostsEmptyActive");

        var total = _report.ActiveEntries.Count + _report.CommentedEntries.Count +
            _report.Anomalies.Count(item => item.Kind == HostsAnomalyKind.MalformedLine);
        ClearFilterButton.IsEnabled = !string.IsNullOrEmpty(SearchTextBox.Text) || _rows.Count < total || mode == "anomalies";
        SummaryText.Text = string.Format(_localizer.T("HostsRowCounts"), total, _rows.Count) + "\n" + summary;
        RedactedSummary = BuildRedactedSummary(_report, summary);
    }

    private string BuildRedactedSummary(HostsInspectionReport report, string summary)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"NetGuardian · {_localizer.T("HostsTab")}");
        sb.AppendLine(summary);
        if (report.Anomalies.Count > 0)
        {
            sb.AppendLine(_localizer.T("HostsAnomalyListHeader"));
            var index = 1;
            foreach (var anomaly in report.Anomalies.Take(20))
            {
                var redactedHost = string.IsNullOrWhiteSpace(anomaly.Hostname) ? "-" : $"host-{index}";
                sb.AppendLine($"- L{anomaly.LineNumber} [{AnomalyKindLabel(anomaly.Kind)}] {redactedHost}");
                index++;
            }
        }
        return sb.ToString().TrimEnd();
    }

    private string FormatAnomaly(HostsAnomaly anomaly) =>
        $"L{anomaly.LineNumber} {AnomalyKindLabel(anomaly.Kind)}: {anomaly.Detail}";

    private string AnomalyKindLabel(HostsAnomalyKind kind) => kind switch
    {
        HostsAnomalyKind.CriticalDomainOverride => _localizer.T("HostsAnomalyCriticalOverride"),
        HostsAnomalyKind.DuplicateHostname => _localizer.T("HostsAnomalyDuplicate"),
        HostsAnomalyKind.LoopbackBlock => _localizer.T("HostsAnomalyLoopback"),
        HostsAnomalyKind.MalformedLine => _localizer.T("HostsAnomalyMalformed"),
        _ => kind.ToString()
    };

    private void ClearFilter_Click(object sender, RoutedEventArgs e)
    {
        FilterComboBox.SelectedItem = FilterAllItem;
        SearchTextBox.Clear();
        SearchTextBox.Focus();
    }

    private void Filter_Changed(object sender, EventArgs e) => RenderCurrent();
    private void Refresh_Click(object sender, RoutedEventArgs e) => RefreshRequested?.Invoke(this, EventArgs.Empty);
    private void Copy_Click(object sender, RoutedEventArgs e) => CopyRequested?.Invoke(this, EventArgs.Empty);
    private void LocateFile_Click(object sender, RoutedEventArgs e) => LocateFileRequested?.Invoke(this, EventArgs.Empty);
}
