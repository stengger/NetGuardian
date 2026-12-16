using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using NetGuardian.Core.Diagnostics;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Optimization;

namespace NetGuardian.App.Views;

public sealed record MultiTargetDisplayRow(
    string LayerText,
    string TargetText,
    string AddressText,
    string LossText,
    string LatencyText,
    string JitterText,
    string RatingText,
    string HttpText);

public partial class MultiTargetDiagnosticView : UserControl
{
    public event EventHandler<BurstPingOptions>? RunRequested;
    public event EventHandler? CancelRequested;
    public event EventHandler? CopyRequested;
    public event EventHandler<string>? AddCustomTargetRequested;
    public event EventHandler<string>? RemoveCustomTargetRequested;

    private readonly ObservableCollection<MultiTargetDisplayRow> _rows = new();
    private readonly ObservableCollection<string> _customTargets = new();
    private Localizer _localizer = new();
    private MultiTargetDiagnosticReport? _report;
    private bool _isBusy;
    private bool _isCancelling;

    public string RedactedSummary { get; private set; } = "";

    public MultiTargetDiagnosticView()
    {
        InitializeComponent();
        ResultsGrid.ItemsSource = _rows;
        CustomTargetsList.ItemsSource = _customTargets;
    }

    public void ApplyLocalization(Localizer localizer)
    {
        _localizer = localizer;
        Language = System.Windows.Markup.XmlLanguage.GetLanguage(localizer.Language);
        IntroText.Text = localizer.T("MultiTargetIntro");
        PresetQuickItem.Content = localizer.T("MultiTargetPresetQuick");
        PresetStandardItem.Content = localizer.T("MultiTargetPresetStandard");
        CopyButton.Content = localizer.T("CopyRedactedSummary");
        CancelButton.Content = localizer.T(_isCancelling ? "DiagnosticCancelling" : "Cancel");
        RunButton.Content = localizer.T("MultiTargetRun");
        AddTargetButton.Content = localizer.T("MultiTargetAddTarget");
        CustomTargetTextBox.PlaceholderText = localizer.T("MultiTargetInputPlaceholder");
        AutomationProperties.SetName(CustomTargetTextBox, localizer.T("MultiTargetInputPlaceholder"));
        AutomationProperties.SetName(SamplePresetComboBox, localizer.T("MultiTargetPresetLabel"));
        AutomationProperties.SetName(ResultsGrid, localizer.T("MultiTargetTab"));
        LayerColumn.Header = localizer.T("MultiTargetColLayer");
        TargetColumn.Header = localizer.T("MultiTargetColTarget");
        AddressColumn.Header = localizer.T("MultiTargetColAddress");
        LossColumn.Header = localizer.T("MultiTargetColLoss");
        AvgP95Column.Header = localizer.T("MultiTargetColLatency");
        JitterColumn.Header = localizer.T("MultiTargetColJitter");
        RatingColumn.Header = localizer.T("MultiTargetColRating");
        HttpColumn.Header = localizer.T("MultiTargetColHttp");
        FooterHintText.Text = localizer.T("MultiTargetNonRecoveryDisclaimer");
        RenderState();
    }

    public void SetCustomTargets(IEnumerable<string> targets)
    {
        _customTargets.Clear();
        foreach (var item in targets) _customTargets.Add(item);
        CustomTargetsList.Visibility = _customTargets.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    public void ShowValidationMessage(string? message)
    {
        CustomTargetValidationText.Text = message ?? "";
        CustomTargetValidationText.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    public void SetBusy(bool busy, bool cancelling = false, string? statusOverride = null)
    {
        _isBusy = busy;
        _isCancelling = cancelling;
        RunButton.IsEnabled = !busy;
        AddTargetButton.IsEnabled = !busy;
        CustomTargetTextBox.IsEnabled = !busy;
        SamplePresetComboBox.IsEnabled = !busy;
        CancelButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        CancelButton.IsEnabled = busy && !cancelling;
        CancelButton.Content = _localizer.T(cancelling ? "DiagnosticCancelling" : "Cancel");
        ActivityBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (!string.IsNullOrWhiteSpace(statusOverride))
        {
            StatusText.Text = statusOverride;
        }
    }

    public void SetReport(MultiTargetDiagnosticReport? report, Localizer localizer, string? statusOverride = null)
    {
        _report = report;
        _localizer = localizer;
        RenderState(statusOverride);
    }

    public void ShowFooterFeedback(string message) => FooterHintText.Text = message;

    private void RenderState(string? statusOverride = null)
    {
        _rows.Clear();
        if (_report is null)
        {
            StatusText.Text = statusOverride ?? _localizer.T("MultiTargetIdleStatus");
            ConclusionBanner.Visibility = Visibility.Collapsed;
            CopyButton.IsEnabled = false;
            ResultsGrid.Visibility = Visibility.Collapsed;
            EmptyState.Visibility = Visibility.Visible;
            EmptyText.Text = _localizer.T("MultiTargetEmpty");
            RedactedSummary = "";
            return;
        }

        CopyButton.IsEnabled = true;
        StatusText.Text = statusOverride ?? string.Format(
            _localizer.T("MultiTargetDoneStatus"),
            _report.CompletedAtUtc.ToLocalTime().ToString("HH:mm:ss"),
            _report.Outcomes.Count,
            string.IsNullOrWhiteSpace(_report.AdapterName) ? "-" : _report.AdapterName);

        ConclusionBanner.Visibility = Visibility.Visible;
        ConclusionTitleText.Text = ConclusionTitle(_report.Conclusion);
        ConclusionHintText.Text = string.Join(" ", _report.HintKeys.Select(key => _localizer.T(key)));

        foreach (var item in _report.Outcomes)
        {
            var latency = item.Ping.AvgMs is { } avg && item.Ping.P95Ms is { } p95
                ? $"{avg:F1} / {p95:F1} ms"
                : "—";
            var jitter = item.Ping.StdDevMs is { } sd
                ? (item.Ping.SuspectedPeriodicSpikes ? $"{sd:F1} ms *" : $"{sd:F1} ms")
                : "—";
            var address = item.DnsFailed
                ? _localizer.T("MultiTargetDnsFailed")
                : item.DnsLatencyMs is { } dnsMs
                    ? $"{item.ResolvedAddress} ({dnsMs:F0} ms)"
                    : item.ResolvedAddress ?? "—";
            var httpText = item.HttpReachable switch
            {
                true => $"HTTP {item.HttpStatusCode?.ToString() ?? "OK"}",
                false => _localizer.T("Fail"),
                null => "—"
            };

            _rows.Add(new MultiTargetDisplayRow(
                LayerLabel(item.Spec.Kind),
                item.Spec.Label,
                address,
                $"{item.Ping.PacketLossPercent:F0}%",
                latency,
                jitter,
                RatingLabel(item.Ping.Rating),
                httpText));
        }

        var hasRows = _rows.Count > 0;
        ResultsGrid.Visibility = hasRows ? Visibility.Visible : Visibility.Collapsed;
        EmptyState.Visibility = hasRows ? Visibility.Collapsed : Visibility.Visible;
        EmptyText.Text = _localizer.T("MultiTargetEmpty");
        RedactedSummary = BuildRedactedSummary(_report);
    }

    private string BuildRedactedSummary(MultiTargetDiagnosticReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"NetGuardian · {_localizer.T("MultiTargetTab")}");
        sb.AppendLine($"{ConclusionTitle(report.Conclusion)} — {ConclusionHintText.Text}");
        var idx = 1;
        foreach (var item in report.Outcomes)
        {
            var label = item.Spec.Kind is DiagnosticTargetKind.CustomHost or DiagnosticTargetKind.LabService
                ? $"Target-{idx++}"
                : LayerLabel(item.Spec.Kind);
            var avg = item.Ping.AvgMs is { } a ? $"{a:F1}ms" : "-";
            var p95 = item.Ping.P95Ms is { } p ? $"{p:F1}ms" : "-";
            sb.AppendLine($"- [{label}] loss={item.Ping.PacketLossPercent:F0}%, avg={avg}, p95={p95}, rating={item.Ping.Rating}");
        }
        return sb.ToString().TrimEnd();
    }

    private string LayerLabel(DiagnosticTargetKind kind) => kind switch
    {
        DiagnosticTargetKind.Gateway => _localizer.T("MultiTargetLayerGateway"),
        DiagnosticTargetKind.DnsServer => _localizer.T("MultiTargetLayerDns"),
        DiagnosticTargetKind.PublicProbe => _localizer.T("MultiTargetLayerPublic"),
        DiagnosticTargetKind.LabService => _localizer.T("MultiTargetLayerService"),
        _ => _localizer.T("MultiTargetLayerCustom")
    };

    private string RatingLabel(BurstPingRating rating) => rating switch
    {
        BurstPingRating.Excellent => _localizer.T("MultiTargetRatingExcellent"),
        BurstPingRating.Good => _localizer.T("MultiTargetRatingGood"),
        BurstPingRating.Degraded => _localizer.T("MultiTargetRatingDegraded"),
        _ => _localizer.T("MultiTargetRatingPoor")
    };

    private string ConclusionTitle(FaultLayerConclusion conclusion) => conclusion switch
    {
        FaultLayerConclusion.Healthy => _localizer.T("MultiTargetConclusionHealthy"),
        FaultLayerConclusion.LocalLinkOrGateway => _localizer.T("MultiTargetConclusionGateway"),
        FaultLayerConclusion.DnsResolution => _localizer.T("MultiTargetConclusionDns"),
        FaultLayerConclusion.UpstreamOrIsp => _localizer.T("MultiTargetConclusionUpstream"),
        FaultLayerConclusion.SpecificTargetOnly => _localizer.T("MultiTargetConclusionSpecific"),
        _ => _localizer.T("MultiTargetConclusionMixed")
    };

    private BurstPingOptions SelectedOptions()
    {
        var tag = (SamplePresetComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
        return tag == "standard"
            ? new BurstPingOptions(Count: 20, IntervalMs: 200, TimeoutMs: 1000)
            : new BurstPingOptions(Count: 10, IntervalMs: 200, TimeoutMs: 1000);
    }

    private void Run_Click(object sender, RoutedEventArgs e) => RunRequested?.Invoke(this, SelectedOptions());
    private void Cancel_Click(object sender, RoutedEventArgs e) => CancelRequested?.Invoke(this, EventArgs.Empty);
    private void Copy_Click(object sender, RoutedEventArgs e) => CopyRequested?.Invoke(this, EventArgs.Empty);

    private void AddTarget_Click(object sender, RoutedEventArgs e)
    {
        var raw = CustomTargetTextBox.Text?.Trim() ?? "";
        AddCustomTargetRequested?.Invoke(this, raw);
    }

    public void ClearCustomInput() => CustomTargetTextBox.Text = "";

    private void CustomTargetTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && AddTargetButton.IsEnabled)
        {
            AddTarget_Click(sender, e);
            e.Handled = true;
        }
    }

    private void RemoveTarget_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is string target)
        {
            RemoveCustomTargetRequested?.Invoke(this, target);
        }
    }
}
