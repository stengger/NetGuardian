using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Optimization;
using static NetGuardian.App.Presentation.OptimizationChartPresenter;

namespace NetGuardian.App.Views;

public partial class NetworkOptimizationView : UserControl
{
    private Localizer _localizer = new();
    private OptimizationAssessment? _assessment;
    private OptimizationSnapshots _snapshots = new();
    private OptimizationComparison? _comparison;
    private bool _running;
    private bool _networkAction;
    private bool _canRestoreDns;
    private string _band = "5 GHz";
    private string _statusKey = "OptimizationIdle";
    private object[] _statusArguments = [];

    public NetworkOptimizationView()
    {
        InitializeComponent();
        ApplyLanguage(_localizer);
    }

    internal event EventHandler? RunRequested;
    internal event EventHandler? CancelRequested;
    internal event EventHandler? BaselineRequested;
    internal event EventHandler? ClearRequested;
    internal event EventHandler? CopyRequested;
    internal event EventHandler? ExportRequested;
    internal event EventHandler? RestoreDnsRequested;
    internal event Action<OptimizationActionKind, OptimizationActionPayload>? ActionRequested;

    internal bool PreferAwdl => AwdlToggle.IsChecked == true;
    internal string SelectedBand => _band;

    internal void SetResults(OptimizationAssessment? assessment, OptimizationSnapshots snapshots)
    {
        var differentAssessment = !ReferenceEquals(_assessment, assessment);
        _assessment = assessment;
        _snapshots = snapshots;
        _comparison = snapshots is { Baseline: { } baseline, Current: { } current }
            ? OptimizationComparisonCalculator.Compare(baseline, current) : null;
        if (differentAssessment || assessment is null)
        {
            var band = assessment?.Spectrum?.CurrentBss?.Band ?? assessment?.Connection?.Band
                ?? snapshots.Current?.Band ?? snapshots.Baseline?.Band;
            if (band == "2.4 GHz") Band24Button.IsChecked = true;
            if (band == "5 GHz") Band5Button.IsChecked = true;
        }
        RenderResults();
    }

    internal void SetProgress(bool running, string statusKey, params object[] arguments)
    {
        var changed = _running != running;
        _running = running;
        _statusKey = statusKey;
        _statusArguments = arguments;
        UpdateStatus();
        if (changed)
        {
            RenderRecommendations();
            RenderDns();
        }
    }

    internal void SetNetworkActionState(bool running, bool canRestoreDns)
    {
        if (_networkAction == running && _canRestoreDns == canRestoreDns) return;
        _networkAction = running;
        _canRestoreDns = canRestoreDns;
        UpdateStatus();
        RenderRecommendations();
        RenderDns();
    }

    internal void ApplyLanguage(Localizer localizer)
    {
        _localizer = localizer;
        Language = System.Windows.Markup.XmlLanguage.GetLanguage(localizer.Language);
        BaselineMenuLabel.Text = localizer.T("OptimizationBaselineMenu");
        ExportMenuLabel.Text = localizer.T("OptimizationExportMenu");
        AutomationProperties.SetName(BaselineMenuButton, BaselineMenuLabel.Text);
        AutomationProperties.SetName(ExportMenuButton, ExportMenuLabel.Text);
        RunButton.Content = T("Run");
        CancelButton.Content = localizer.T("Cancel");
        BaselineMenuItem.Header = T("Baseline");
        RetestMenuItem.Header = T("Retest");
        ClearMenuItem.Header = T("Clear");
        CopyMenuItem.Header = T("Copy");
        ExportMenuItem.Header = T("Export");
        RestoreDnsButton.Content = T("RestoreDns");
        AwdlToggle.Content = T("Awdl");
        AutomationProperties.SetName(AwdlToggle, T("Awdl"));
        BandHeading.Text = T("Band");
        SignalHeading.Text = T("Signal");
        LinkHeading.Text = T("Link");
        LatencyHeading.Text = T("Latency");
        SpectrumHeading.Text = T("Spectrum");
        GatewayHeading.Text = T("GatewayChart");
        ComparisonHeading.Text = T("Comparison");
        RecommendationsHeading.Text = T("Recommendations");
        DnsHeading.Text = T("Dns");
        ApplyPhaseTwoLanguage();
        RenderTuning();
        RenderResults();
    }

    private string T(string key) => _localizer.T("Optimization" + key);
    private bool Busy => _running || _networkAction || _roamingRunning || _tuningReading;
    private bool HasReport => _assessment is not null || _comparison is not null || _snapshots.LatestRoaming is not null;

    private void RenderResults()
    {
        UpdateStatus();
        RenderSummary();
        RenderComparison();
        RenderRecommendations();
        RenderDns();
        RenderLegends();
        RenderRoaming();
        RedrawCharts();
    }

    private void UpdateStatus()
    {
        StatusText.Text = string.Format(_localizer.T(_statusKey), _statusArguments);
        BaselineText.Text = _snapshots.Baseline is { } baseline ? string.Format(T("BaselineTime"), baseline.SampledAt.ToLocalTime()) : "";
        BaselineText.Visibility = Shown(_snapshots.Baseline is not null);
        RunButton.IsEnabled = !Busy;
        CancelButton.Visibility = Shown(_running);
        CancelButton.IsEnabled = _running && _statusKey != "OptimizationCancelling";
        BaselineMenuItem.IsEnabled = !Busy && (_assessment is not null || _snapshots.Current is not null);
        RetestMenuItem.IsEnabled = !Busy && _snapshots.Baseline is not null;
        ClearMenuItem.IsEnabled = !Busy && _snapshots.Baseline is not null;
        AwdlToggle.IsEnabled = !Busy;
        CopyMenuItem.IsEnabled = !Busy && HasReport;
        ExportMenuItem.IsEnabled = !Busy && HasReport;
        RestoreDnsButton.IsEnabled = !Busy && _canRestoreDns;
        var measured = _assessment != null || _snapshots.Current != null;
        SummaryCards.Visibility = GatewaySection.Visibility = Shown(measured);
        SpectrumSection.Visibility = AdviceSection.Visibility = Shown(_assessment != null);
        DnsSection.Visibility = Shown(_assessment != null || _canRestoreDns);
        RequirementsText.Text = T(!measured ? "NeedsCheck" :
            _snapshots.Baseline == null ? "NeedsBaseline" : "NeedsReport");
        RequirementsText.Visibility = Shown(!Busy && (!measured || _snapshots.Baseline == null || !HasReport));
        UpdatePhaseTwoActions();
    }

    private void RenderSummary()
    {
        var snapshot = _assessment?.CreateSnapshot() ?? _snapshots.Current;
        var band = snapshot?.Band;
        BandValue.Text = Join(band, snapshot?.PrimaryChannel is int channel ? $"Ch {channel}" : null,
            snapshot?.ChannelWidthMhz is int width ? $"{width} MHz" : null);
        var health = _assessment?.Spectrum?.Health;
        BandDetail.Text = health is { } spectrumHealth ? T(spectrumHealth.ToString()) : "";
        BandDetail.SetResourceReference(TextBlock.ForegroundProperty, health switch
        {
            SpectrumHealth.Good => TargetBrush,
            SpectrumHealth.Moderate => "StatusWarningBrush",
            SpectrumHealth.Congested => BaselineBrush,
            _ => OtherBrush
        });
        SignalValue.Text = Join(snapshot?.RssiDbm is int rssi ? $"{rssi} dBm" : null,
            snapshot?.StrongInterfererCount is int count ? string.Format(T("StrongCount"), count) : null);
        SignalDetail.Text = health is SpectrumHealth.Congested or SpectrumHealth.Moderate ? T(health.Value.ToString()) : "";
        var radio = _assessment?.Connection?.RadioType ?? _assessment?.Spectrum?.CurrentBss?.PhyType;
        LinkValue.Text = DisplayWifiStandard(radio);
        LinkDetail.Text = snapshot is { ReceiveRateMbps: not null } or { TransmitRateMbps: not null }
            ? string.Format(T("Rates"), Value(snapshot.ReceiveRateMbps), Value(snapshot.TransmitRateMbps)) : "";
        LatencyValue.Text = snapshot is { GatewayAvgMs: not null } or { GatewayMaxMs: not null }
            ? string.Format(T("Timing"), Value(snapshot.GatewayAvgMs, " ms"), Value(snapshot.GatewayMaxMs, " ms"),
                Value(snapshot.GatewayStdDevMs, " ms"))
            : snapshot?.PacketLossPercent is double loss ? $"{T("PacketLossPercent")} {Value(loss, "%")}" : "—";
        foreach (var metric in new[] { BandValue, SignalValue, LinkValue, LatencyValue })
            if (metric.Text == "—") metric.Text = _localizer.T(snapshot is null ? "NotChecked" : "QualityNotMeasured");
        var average = _comparison?.Metrics.FirstOrDefault(item => item.Metric == OptimizationMetric.GatewayAvgMs);
        var change = average is null ? null : FormatChange(average, _localizer);
        LatencyDetail.Text = change?.Text ?? "";
        LatencyDetail.SetResourceReference(TextBlock.ForegroundProperty, change?.Brush ?? OtherBrush);
    }

    private static string DisplayWifiStandard(string? radio) => radio?.Trim().ToLowerInvariant() switch
    {
        "802.11be" or "eht" => "Wi-Fi 7",
        "802.11ax" or "he" => "Wi-Fi 6",
        "802.11ac" or "vht" => "Wi-Fi 5",
        "802.11n" or "ht" => "Wi-Fi 4",
        null or "" => "—",
        _ => radio!
    };

    private void RenderComparison()
    {
        ComparisonSection.Visibility = Shown(_comparison is not null);
        ComparisonRows.Children.Clear();
        if (_comparison is null) return;

        double[] columns = [1.5, 1, 1, 1.3];
        AddTableRow(ComparisonRows, columns, Header("Metric"), Header("Before"), Header("After"), Header("Change"));
        foreach (var metric in _comparison.Metrics)
        {
            var change = FormatChange(metric, _localizer);
            AddTableRow(ComparisonRows, columns, Cell(T(metric.Metric.ToString())), Cell(Value(metric.Before, Unit(metric.Metric))),
                Cell(Value(metric.After, Unit(metric.Metric))), Cell(change.Text, change.Brush));
        }
    }

    private void RenderRecommendations()
    {
        RecommendationRows.Children.Clear();
        RecommendationsEmpty.Text = T("RecommendationsEmpty");
        RecommendationsEmpty.Visibility = Shown(_assessment?.Recommendations.Count is not > 0);
        foreach (var recommendation in _assessment?.Recommendations ?? [])
        {
            var body = new StackPanel();
            var tags = new WrapPanel { Margin = new(0, 0, 0, 4) };
            var color = recommendation.Severity switch
            {
                OptimizationSeverity.Critical => BaselineBrush,
                OptimizationSeverity.Warning => "StatusWarningBrush",
                OptimizationSeverity.Good => TargetBrush,
                _ => CurrentBrush
            };
            tags.Children.Add(Badge(T(recommendation.Severity.ToString()), color));
            tags.Children.Add(Badge(T(recommendation.Category.ToString()), OtherBrush));
            body.Children.Add(tags);
            body.Children.Add(Cell(recommendation.Message.InLanguage(_localizer.Language == "en-US")));
            if (recommendation.ActionKind != OptimizationActionKind.None && recommendation.ActionPayload is { } payload)
                body.Children.Add(ActionButton(recommendation.ActionKind, payload));
            var card = new Border { Child = body, Padding = new(10, 8, 10, 8), Margin = new(0, 4, 0, 0), CornerRadius = new(6) };
            card.SetResourceReference(Border.BackgroundProperty, "SubtleFillColorSecondaryBrush");
            RecommendationRows.Children.Add(card);
        }
    }

    private void RenderDns()
    {
        DnsRows.Children.Clear();
        DnsEmpty.Text = T("DnsEmpty");
        var dns = _assessment?.Dns;
        DnsEmpty.Visibility = Shown(dns?.Servers.Count is not > 0);
        if (dns?.Servers.Count is not > 0) return;
        double[] columns = [2, 0.85, 1.3, 0.7, 1, 1.25];
        AddTableRow(DnsRows, columns, Header("DnsServer"), Header("GatewayAvgMs"), Header("DnsRange"),
            Header("PacketLossPercent"), Header("DnsStatus"), Header("ApplyDns"));
        foreach (var server in dns.Servers)
        {
            var nameParts = server.Name.Split(" / ", 2, StringSplitOptions.None);
            var name = nameParts[_localizer.Language == "en-US" && nameParts.Length == 2 ? 1 : 0];
            var healthy = server.Received > 0 && server.PacketLossPercent == 0;
            var status = server.IsCurrent ? T("DnsCurrent") : server == dns.RecommendedServer ? T("DnsRecommended") : null;
            var health = T(healthy ? "DnsHealthy" : server.Received > 0 ? "DnsUnstable" : "DnsUnavailable");
            var apply = healthy && !server.IsCurrent
                ? (FrameworkElement)ActionButton(OptimizationActionKind.ApplyDns, new(DnsAddress: server.Address))
                : Cell("—", OtherBrush);
            AutomationProperties.SetName(apply, $"{T("ApplyDns")} {server.Address}");
            AddTableRow(DnsRows, columns, Cell($"{name}\n{server.Address}"), Cell(Value(server.AvgMs, " ms")),
                Cell($"{Value(server.MinMs)} / {Value(server.MaxMs, " ms")}"), Cell(Value(server.PacketLossPercent, "%")),
                Cell(status is null ? health : $"{status}\n{health}", healthy ? TargetBrush : BaselineBrush), apply);
        }
    }

    private Button ActionButton(OptimizationActionKind action, OptimizationActionPayload payload)
    {
        var button = new Button { Content = T(action.ToString()), IsEnabled = !Busy,
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new(0, 4, 0, 0) };
        button.SetResourceReference(StyleProperty, "ToolbarButtonStyle");
        button.Click += (_, _) => ActionRequested?.Invoke(action, payload);
        return button;
    }

    private void RenderLegends()
    {
        SpectrumLegend.Children.Clear();
        AddLegend(SpectrumLegend, "SpectrumCurrent", CurrentBrush);
        AddLegend(SpectrumLegend, "SpectrumStrong", BaselineBrush);
        AddLegend(SpectrumLegend, "SpectrumOther", OtherBrush);
        AddLegend(SpectrumLegend, "SpectrumTarget", TargetBrush, "┄");
        GatewayLegend.Children.Clear();
        if (_comparison is not null) AddLegend(GatewayLegend, "Before", BaselineBrush, "┄");
        AddLegend(GatewayLegend, _comparison is null ? "Current" : "After", CurrentBrush);
        AddLegend(GatewayLegend, "GatewayLoss", OtherBrush, "●");
        AddLegend(GatewayLegend, "GatewayReference", OtherBrush, "┄");
    }

    private void AddLegend(Panel panel, string key, string brush, string symbol = "━")
    {
        var caption = Cell($"{symbol} {T(key)}", brush);
        caption.Margin = new(0, 0, 14, 2);
        panel.Children.Add(caption);
    }

    internal void RedrawCharts()
    {
        if (GatewayCanvas is null || SpectrumCanvas is null) return;
        var baseline = _comparison?.Baseline.GatewaySamples;
        var current = _assessment?.Gateway?.Samples ?? _snapshots.Current?.GatewaySamples;
        var latency = BuildLatency(baseline, current);
        GatewayEmpty.Text = T(latency.SampleCount == 0 ? "GatewayEmpty" : "GatewayLegacy");
        GatewayEmpty.Visibility = Shown(latency.SampleCount == 0 || _comparison is not null && baseline is not { Count: > 0 });
        DrawLatency(GatewayCanvas, latency, _comparison is not null, _localizer);
        RedrawSpectrum();
    }

    private void RedrawSpectrum()
    {
        if (SpectrumCanvas is null || SpectrumEmpty is null) return;
        SpectrumEmpty.Text = T("SpectrumEmpty");
        SpectrumEmpty.Visibility = Shown(_assessment?.Spectrum?.Entries.Any(entry => entry.Band == _band &&
            SpectrumIntervals(_band, entry.CoveredChannelStart, entry.CoveredChannelEnd).Count > 0) != true);
        DrawSpectrum(SpectrumCanvas, _assessment?.Spectrum, _band, _localizer);
    }

    private TextBlock Header(string key)
    {
        var header = Cell(T(key));
        header.FontWeight = FontWeights.SemiBold;
        return header;
    }

    private static TextBlock Cell(string text, string? brush = null)
    {
        var cell = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        if (brush is not null) cell.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return cell;
    }

    private static Border Badge(string text, string brush)
    {
        var label = Cell(text, brush);
        label.FontWeight = FontWeights.SemiBold;
        var badge = new Border { Child = label, Padding = new(6, 2, 6, 2), CornerRadius = new(4), Margin = new(0, 0, 6, 0) };
        badge.SetResourceReference(Border.BorderBrushProperty, brush);
        badge.BorderThickness = new(1);
        return badge;
    }

    private static void AddTableRow(Panel table, double[] widths, params FrameworkElement[] cells)
    {
        var row = new Grid { Margin = new(0, 3, 0, 3) };
        for (var index = 0; index < widths.Length; index++)
        {
            row.ColumnDefinitions.Add(new() { Width = new(widths[index], GridUnitType.Star) });
            cells[index].Margin = new(0, 0, 6, 0);
            Grid.SetColumn(cells[index], index);
            row.Children.Add(cells[index]);
        }
        var line = new Border { Child = row, BorderThickness = new(0, 0, 0, 1) };
        line.SetResourceReference(Border.BorderBrushProperty, GridBrush);
        table.Children.Add(line);
    }

    private static string Join(params string?[] values) => values.Any(value => !string.IsNullOrEmpty(value))
        ? string.Join(" · ", values.Where(value => !string.IsNullOrEmpty(value))) : "—";

    private static Visibility Shown(bool show) => show ? Visibility.Visible : Visibility.Collapsed;
    private void Chart_SizeChanged(object sender, SizeChangedEventArgs e) => RedrawCharts();
    private void Band_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string band }) _band = band;
        RedrawSpectrum();
    }
    private void ActionMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button) return;
        menu.PlacementTarget = button;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void Run_Click(object sender, RoutedEventArgs e) => RunRequested?.Invoke(this, EventArgs.Empty);
    private void Retest_Click(object sender, RoutedEventArgs e) => RunRequested?.Invoke(this, EventArgs.Empty);
    private void Cancel_Click(object sender, RoutedEventArgs e) => CancelRequested?.Invoke(this, EventArgs.Empty);
    private void Baseline_Click(object sender, RoutedEventArgs e) => BaselineRequested?.Invoke(this, EventArgs.Empty);
    private void Clear_Click(object sender, RoutedEventArgs e) => ClearRequested?.Invoke(this, EventArgs.Empty);
    private void Copy_Click(object sender, RoutedEventArgs e) => CopyRequested?.Invoke(this, EventArgs.Empty);
    private void Export_Click(object sender, RoutedEventArgs e) => ExportRequested?.Invoke(this, EventArgs.Empty);
    private void RestoreDns_Click(object sender, RoutedEventArgs e) => RestoreDnsRequested?.Invoke(this, EventArgs.Empty);
}
