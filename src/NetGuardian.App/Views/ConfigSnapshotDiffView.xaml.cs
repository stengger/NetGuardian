using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using NetGuardian.Core.Diagnostics;
using NetGuardian.Core.Localization;
using Wpf.Ui.Controls;

namespace NetGuardian.App.Views;

public sealed record SnapshotOptionItem(NetworkConfigSnapshot Snapshot, string DisplayTitle);

public sealed record ConfigDiffDisplayRow(
    string ImpactText,
    string Tone,
    string CategoryText,
    string HeadingText,
    string BaselineHeader,
    string BaselineValue,
    string CurrentHeader,
    string CurrentValue,
    string HintText);

public partial class ConfigSnapshotDiffView : UserControl
{
    public event EventHandler? SaveBaselineRequested;
    public event EventHandler? SaveHistoryRequested;
    public event EventHandler<NetworkConfigSnapshot?>? CompareRequested;
    public event EventHandler? CancelRequested;
    public event EventHandler? CopyRequested;
    public event EventHandler? ClearHistoryRequested;

    private readonly ObservableCollection<SnapshotOptionItem> _options = new();
    private readonly ObservableCollection<ConfigDiffDisplayRow> _rows = new();
    private Localizer _localizer = new();
    private NetworkConfigSnapshotCollection _collection = new();
    private NetworkConfigDiffReport? _report;
    private bool _isBusy;
    private bool _isCancelling;

    internal NetworkConfigSnapshotCollection Snapshots => _collection;
    public string RedactedSummary { get; private set; } = "";

    public ConfigSnapshotDiffView()
    {
        InitializeComponent();
        BaselineComboBox.ItemsSource = _options;
        DiffList.ItemsSource = _rows;
    }

    public void ApplyLocalization(Localizer localizer)
    {
        _localizer = localizer;
        Language = System.Windows.Markup.XmlLanguage.GetLanguage(localizer.Language);
        IntroText.Text = localizer.T("ConfigDiffIntro");
        SaveBaselineButton.Content = localizer.T("ConfigDiffSaveBaseline");
        ReplaceBaselineButton.Content = localizer.T("ConfigDiffReplace");
        SaveHistoryButton.Content = localizer.T("ConfigDiffSaveHistory");
        ClearHistoryButton.Content = localizer.T("ConfigDiffClearHistory");
        CopyButton.Content = localizer.T("CopyRedactedSummary");
        CancelButton.Content = localizer.T(_isCancelling ? "DiagnosticCancelling" : "Cancel");
        CompareButton.Content = localizer.T("ConfigDiffCompareNow");
        BaselineSelectLabel.Text = localizer.T("ConfigDiffBaselineLabel");
        AutomationProperties.SetName(BaselineComboBox, localizer.T("ConfigDiffBaselineLabel"));
        AutomationProperties.SetName(DiffList, localizer.T("ConfigDiffTab"));
        RefreshOptions();
        RenderCurrent();
    }

    public void SetSnapshots(NetworkConfigSnapshotCollection collection, Localizer localizer, bool clearDiff = false)
    {
        _collection = collection;
        _localizer = localizer;
        if (clearDiff) _report = null;
        RefreshOptions();
        var selectedId = (BaselineComboBox.SelectedItem as SnapshotOptionItem)?.Snapshot.SnapshotId;
        if (_report is not null && !string.Equals(_report.Baseline.SnapshotId, selectedId, StringComparison.Ordinal))
        {
            _report = null;
        }
        RenderCurrent();
    }

    public void SetBusy(bool busy, bool cancelling = false, string? statusOverride = null)
    {
        _isBusy = busy;
        _isCancelling = cancelling;
        SaveBaselineButton.IsEnabled = !busy;
        ReplaceBaselineButton.IsEnabled = !busy;
        SaveHistoryButton.IsEnabled = !busy;
        CopyButton.IsEnabled = !busy && _report is not null;
        ClearHistoryButton.IsEnabled = !busy && _collection.History.Count > 0;
        CompareButton.IsEnabled = !busy && _options.Count > 0;
        BaselineComboBox.IsEnabled = !busy && _options.Count > 0;
        CancelButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        CancelButton.IsEnabled = busy && !cancelling;
        CancelButton.Content = _localizer.T(cancelling ? "DiagnosticCancelling" : "Cancel");
        ActivityBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (!string.IsNullOrWhiteSpace(statusOverride)) StatusText.Text = statusOverride;
    }

    public void SetDiffReport(NetworkConfigDiffReport? report, Localizer localizer, string? statusOverride = null)
    {
        _report = report;
        _localizer = localizer;
        RenderCurrent(statusOverride);
    }

    public void ShowFooterFeedback(string message) => FooterFeedbackText.Text = message;

    private void RefreshOptions()
    {
        if (!IsInitialized || BaselineComboBox is null) return;
        var selectedId = (BaselineComboBox.SelectedItem as SnapshotOptionItem)?.Snapshot.SnapshotId;
        ManageSnapshots.Header = string.Format(_localizer.T("ConfigDiffManage"), _collection.History.Count, NetworkConfigSnapshotStore.MaxHistoryCount);
        SaveBaselineButton.SetResourceReference(StyleProperty,
            _collection.History.Count == 0 ? "PrimaryButtonStyle" : "SecondaryButtonStyle");
        SaveBaselineButton.Visibility = _collection.PinnedBaseline is null ? Visibility.Visible : Visibility.Collapsed;
        ReplaceBaselineButton.Visibility = _collection.PinnedBaseline is null ? Visibility.Collapsed : Visibility.Visible;
        _options.Clear();
        if (_collection.PinnedBaseline is { } pinned)
        {
            _options.Add(new SnapshotOptionItem(
                pinned,
                $"[{_localizer.T("ConfigDiffPinnedTag")}] {pinned.CapturedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {pinned.Label}"));
        }
        foreach (var item in _collection.History)
        {
            _options.Add(new SnapshotOptionItem(
                item,
                $"{item.CapturedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {item.Label}"));
        }
        BaselineComboBox.SelectedItem = _options.FirstOrDefault(o => o.Snapshot.SnapshotId == selectedId) ?? _options.FirstOrDefault();
        SelectorRow.Visibility = _options.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        CompareButton.Visibility = _options.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        CopyButton.Visibility = _options.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        CompareButton.IsEnabled = !_isBusy && _options.Count > 0;
        BaselineComboBox.IsEnabled = !_isBusy && _options.Count > 0;
        ClearHistoryButton.IsEnabled = !_isBusy && _collection.History.Count > 0;
    }

    private void RenderCurrent(string? statusOverride = null)
    {
        if (!IsInitialized || DiffScrollViewer is null || EmptyState is null) return;
        _rows.Clear();
        if (_options.Count == 0)
        {
            StatusText.Text = statusOverride ?? _localizer.T("ConfigDiffNoBaselineStatus");
            SummaryBanner.Visibility = Visibility.Collapsed;
            CopyButton.IsEnabled = false;
            DiffScrollViewer.Visibility = Visibility.Collapsed;
            EmptyState.Visibility = Visibility.Visible;
            EmptyText.Text = _localizer.T("ConfigDiffEmptyNoBaseline");
            RedactedSummary = "";
            return;
        }

        if (_report is null)
        {
            StatusText.Text = statusOverride ?? string.Format(_localizer.T("ConfigDiffReadyStatus"), _options.Count);
            SummaryBanner.Visibility = Visibility.Collapsed;
            CopyButton.IsEnabled = false;
            DiffScrollViewer.Visibility = Visibility.Collapsed;
            EmptyState.Visibility = Visibility.Visible;
            EmptyText.Text = _localizer.T("ConfigDiffEmptyClickCompare");
            RedactedSummary = "";
            return;
        }

        CopyButton.IsEnabled = !_isBusy;
        StatusText.Text = statusOverride ?? string.Format(
            _localizer.T("ConfigDiffComparedStatus"),
            _report.Baseline.CapturedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
            _report.Current.CapturedAtUtc.ToLocalTime().ToString("HH:mm:ss"));

        SummaryBanner.Visibility = Visibility.Visible;
        if (_report.Changes.Count == 0)
        {
            SummaryBannerTitle.Text = _localizer.T("ConfigDiffNoChangesTitle");
            SummaryBannerSubtitle.Text = _localizer.T("ConfigDiffNoChangesSubtitle");
            SummaryIcon.Symbol = SymbolRegular.CheckmarkCircle24;
            SummaryIcon.SetResourceReference(SymbolIcon.ForegroundProperty, "StatusHealthyBrush");
            SummaryBanner.SetResourceReference(Border.BorderBrushProperty, "StatusHealthyBrush");
        }
        else
        {
            SummaryBannerTitle.Text = string.Format(
                _localizer.T("ConfigDiffChangesSummaryTitle"),
                _report.Changes.Count,
                _report.HighImpactCount,
                _report.MediumImpactCount);
            SummaryBannerSubtitle.Text = _localizer.T("ConfigDiffChangesSubtitle");
            var high = _report.HighImpactCount > 0;
            SummaryIcon.Symbol = high ? SymbolRegular.ErrorCircle24 : SymbolRegular.Warning24;
            SummaryIcon.SetResourceReference(SymbolIcon.ForegroundProperty, high ? "StatusDangerBrush" : "StatusWarningBrush");
            SummaryBanner.SetResourceReference(Border.BorderBrushProperty, high ? "StatusDangerBrush" : "StatusWarningBrush");
        }

        var baselineHeader = _localizer.T("ConfigDiffColBaseline");
        var currentHeader = _localizer.T("ConfigDiffColCurrent");
        foreach (var diff in _report.Changes)
        {
            _rows.Add(new ConfigDiffDisplayRow(
                ImpactLabel(diff.Impact),
                ImpactTone(diff.Impact),
                _localizer.T(diff.CategoryKey),
                $"{diff.Target} · {_localizer.T(diff.FieldKey)}",
                baselineHeader,
                diff.BaselineValue,
                currentHeader,
                diff.CurrentValue,
                _localizer.T(diff.HintKey)));
        }

        DiffScrollViewer.Visibility = _rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyState.Visibility = _rows.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        EmptyText.Text = _localizer.T("ConfigDiffNoChangesSubtitle");
        RedactedSummary = BuildRedactedSummary(_report);
    }

    private string BuildRedactedSummary(NetworkConfigDiffReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"NetGuardian · {_localizer.T("ConfigDiffTab")}");
        sb.AppendLine(SummaryBannerTitle.Text);
        foreach (var item in report.Changes)
        {
            sb.AppendLine($"- [{ImpactLabel(item.Impact)}][{_localizer.T(item.CategoryKey)}] {_localizer.T(item.FieldKey)}: {_localizer.T(item.HintKey)}");
        }
        return sb.ToString().TrimEnd();
    }

    private string ImpactLabel(ConfigDiffImpact impact) => impact switch
    {
        ConfigDiffImpact.High => _localizer.T("ConfigDiffImpactHigh"),
        ConfigDiffImpact.Medium => _localizer.T("ConfigDiffImpactMedium"),
        _ => _localizer.T("ConfigDiffImpactLow")
    };

    private static string ImpactTone(ConfigDiffImpact impact) => impact switch
    {
        ConfigDiffImpact.High => "Danger",
        ConfigDiffImpact.Medium => "Warning",
        _ => "Info"
    };

    private void BaselineComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized || BaselineComboBox is null) return;
        var selectedId = (BaselineComboBox.SelectedItem as SnapshotOptionItem)?.Snapshot.SnapshotId;
        if (_report is not null && !string.Equals(_report.Baseline.SnapshotId, selectedId, StringComparison.Ordinal))
        {
            _report = null;
            RenderCurrent();
        }
    }

    private void SaveBaseline_Click(object sender, RoutedEventArgs e) => SaveBaselineRequested?.Invoke(this, EventArgs.Empty);
    private void SaveHistory_Click(object sender, RoutedEventArgs e) => SaveHistoryRequested?.Invoke(this, EventArgs.Empty);
    private void ClearHistory_Click(object sender, RoutedEventArgs e) => ClearHistoryRequested?.Invoke(this, EventArgs.Empty);
    private void Cancel_Click(object sender, RoutedEventArgs e) => CancelRequested?.Invoke(this, EventArgs.Empty);
    private void Copy_Click(object sender, RoutedEventArgs e) => CopyRequested?.Invoke(this, EventArgs.Empty);

    private void Compare_Click(object sender, RoutedEventArgs e)
    {
        var selected = (BaselineComboBox.SelectedItem as SnapshotOptionItem)?.Snapshot;
        CompareRequested?.Invoke(this, selected);
    }
}
