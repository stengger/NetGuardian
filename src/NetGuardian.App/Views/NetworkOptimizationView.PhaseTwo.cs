using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using NetGuardian.Core.Optimization;
using static NetGuardian.App.Presentation.OptimizationChartPresenter;

namespace NetGuardian.App.Views;

public partial class NetworkOptimizationView
{
    private bool _roamingRunning;
    private string _roamingStatusKey = "RoamingIdle";
    private object[] _roamingStatusArguments = [];
    private RoamingChart _roamingChart = BuildRoaming(null);
    private WifiAdapterTuningSnapshot? _tuningSnapshot;
    private bool _tuningReading;
    private string _tuningStatusKey = "TuningIdle";

    internal event EventHandler? StartRoamingRequested;
    internal event EventHandler? StopRoamingRequested;
    internal event EventHandler? CancelRoamingRequested;
    internal event EventHandler? InspectTuningRequested;
    internal event Action<string, string>? ApplyTuningRequested;
    internal event Action<string>? RestoreTuningRequested;
    internal event EventHandler? RestoreAllTuningRequested;

    internal int RoamingDurationSeconds => RoamingDuration.SelectedIndex == 0 ? 60 : 120;

    internal void SetRoamingProgress(bool running, string statusKey, params object[] arguments)
    {
        var changed = _roamingRunning != running;
        _roamingRunning = running;
        _roamingStatusKey = statusKey;
        _roamingStatusArguments = arguments;
        RoamingStatus.Text = string.Format(T(statusKey), arguments);
        if (changed) RefreshPhaseTwoBusyState();
        else UpdatePhaseTwoActions();
    }

    internal void SetTuningSnapshot(WifiAdapterTuningSnapshot? snapshot)
    {
        _tuningSnapshot = snapshot;
        RenderTuning();
        UpdatePhaseTwoActions();
    }

    internal void SetTuningReadState(bool reading, string statusKey)
    {
        var changed = _tuningReading != reading;
        _tuningReading = reading;
        _tuningStatusKey = statusKey;
        TuningStatus.Text = T(statusKey);
        if (changed) RefreshPhaseTwoBusyState();
    }

    private void RefreshPhaseTwoBusyState()
    {
        UpdateStatus();
        RenderRecommendations();
        RenderDns();
    }

    private void ApplyPhaseTwoLanguage()
    {
        RoamingHeading.Text = T("RoamingHeading");
        RoamingDuration60.Content = string.Format(T("RoamingSeconds"), 60);
        RoamingDuration120.Content = string.Format(T("RoamingSeconds"), 120);
        AutomationProperties.SetName(RoamingDuration, T("RoamingDuration"));
        StartRoamingButton.Content = T("RoamingStart");
        StopRoamingButton.Content = T("RoamingStop");
        CancelRoamingButton.Content = _localizer.T("Cancel");
        RoamingStatus.Text = string.Format(T(_roamingStatusKey), _roamingStatusArguments);
        RoamingRatingLabel.Text = T("RoamingRating");
        RoamingSwitchesLabel.Text = T("RoamingSwitches");
        RoamingDisconnectsLabel.Text = T("RoamingDisconnects");
        RoamingRssiLabel.Text = T("RoamingRssi");
        RoamingChartHeading.Text = T("RoamingChart");
        RoamingEventHeading.Text = T("RoamingTimeline");
        RoamingEventsEmpty.Text = T("RoamingEventsEmpty");
        RoamingAdviceHeading.Text = T("RoamingAdvice");
        TuningHeading.Text = T("TuningHeading");
        InspectTuningButton.Content = T("TuningInspect");
        RestoreAllTuningButton.Content = T("TuningRestoreAll");
        TuningStatus.Text = T(_tuningStatusKey);
        TuningPropertiesEmpty.Text = T("TuningPropertiesEmpty");
    }

    private void UpdatePhaseTwoActions()
    {
        StartRoamingButton.IsEnabled = !Busy;
        RoamingDuration.IsEnabled = !Busy;
        StopRoamingButton.IsEnabled = _roamingRunning && _roamingStatusKey is not ("RoamingStopping" or "RoamingCancelling");
        CancelRoamingButton.IsEnabled = _roamingRunning && _roamingStatusKey != "RoamingCancelling";
        InspectTuningButton.IsEnabled = !Busy;
        var canTune = !Busy && _tuningSnapshot is { Succeeded: true, IsAdministrator: true, Error: null };
        TuningRows.IsEnabled = canTune;
        RestoreAllTuningButton.IsEnabled = canTune && _tuningSnapshot!.Backups.Count > 0;
    }

    private void RenderRoaming()
    {
        var result = _snapshots.LatestRoaming;
        RoamingResults.Visibility = Shown(result is not null);
        _roamingChart = BuildRoaming(result);
        RedrawRoamingChart();
        if (result is null) return;

        RoamingRatingValue.Text = Join(T("RoamingRating" + result.Rating),
            string.Format(T("RoamingSwitchRate"), result.SwitchesPerMinute));
        RoamingSwitchesValue.Text = $"{result.BssidSwitchCount} / {result.BandSwitchCount} / {result.ChannelChangeCount}";
        RoamingDisconnectsValue.Text = Value(result.DisconnectCount);
        RoamingRssiValue.Text = result.MinRssiDbm is int min && result.MaxRssiDbm is int max
            ? string.Format(T("RoamingRssiRange"), min, max, Value(result.RssiSwingDb, " dB")) : "—";

        RoamingLegend.Children.Clear();
        if (_roamingChart.Segments.Count > 0) AddLegend(RoamingLegend, "RoamingRssiLegend", CurrentBrush);
        if (_roamingChart.Markers.Count > 0)
        {
            AddLegend(RoamingLegend, "RoamingEventBssidSwitch", TargetBrush, "●");
            AddLegend(RoamingLegend, "RoamingEventBandSwitch", "StatusWarningBrush", "●");
            AddLegend(RoamingLegend, "RoamingEventDisconnected", BaselineBrush, "●");
        }
        RoamingEventRows.Children.Clear();
        RoamingEventsEmpty.Visibility = Shown(result.Events.Count == 0);
        double[] columns = [0.65, 1, 3.2, 1.45];
        if (result.Events.Count > 0)
            AddTableRow(RoamingEventRows, columns, Header("RoamingOffset"), Header("RoamingEventType"),
                Header("RoamingPath"), Header("RoamingSignalChange"));
        foreach (var item in result.Events.OrderBy(item => item.Elapsed))
        {
            var from = FormatAccessPoint(item.FromBssid, item.FromBand, item.FromChannel);
            var to = FormatAccessPoint(item.ToBssid, item.ToBand, item.ToChannel);
            var change = item.FromRssiDbm is int before && item.ToRssiDbm is int after
                ? $" ({after - before:+0;-0;0} dB)" : "";
            AddTableRow(RoamingEventRows, columns, Cell(string.Format(T("RoamingSeconds"), item.Elapsed.TotalSeconds)),
                Cell(T("RoamingEvent" + item.Kind)), Cell($"{from} → {to}"),
                Cell($"{Value(item.FromRssiDbm, " dBm")} → {Value(item.ToRssiDbm, " dBm")}{change}"));
        }

        RoamingAdviceRows.Children.Clear();
        foreach (var recommendation in result.Recommendations)
        {
            var color = recommendation.Severity == OptimizationSeverity.Warning ? "StatusWarningBrush" : OtherBrush;
            var text = Cell(recommendation.Message.InLanguage(_localizer.Language == "en-US"), color);
            text.Margin = new(0, 0, 0, 4);
            RoamingAdviceRows.Children.Add(text);
        }
        RoamingAdviceHeading.Visibility = Shown(result.Recommendations.Count > 0);
    }

    private string FormatAccessPoint(string? bssid, string? band, int? channel) =>
        Join(bssid, band, channel is int number ? string.Format(T("RoamingChannel"), number) : null);

    private void RedrawRoamingChart()
    {
        if (RoamingCanvas is null || RoamingChartEmpty is null) return;
        RoamingChartEmpty.Text = T(_snapshots.LatestRoaming?.Samples.Count is > 0 ? "RoamingNoRssi" : "RoamingNoSamples");
        RoamingChartEmpty.Visibility = Shown(_roamingChart.Segments.Count == 0);
        RoamingCanvas.Visibility = Shown(_roamingChart.Segments.Count > 0 || _roamingChart.Markers.Count > 0);
        DrawRoaming(RoamingCanvas, _roamingChart, _localizer);
    }

    private void RenderTuning()
    {
        var snapshot = _tuningSnapshot;
        TuningBanner.Visibility = Shown(snapshot is not null);
        TuningRows.Children.Clear();
        var properties = snapshot?.Properties.Where(property => property.Options.Count > 0).ToArray() ?? [];
        TuningPropertiesEmpty.Visibility = Shown(snapshot?.Succeeded == true && properties.Length == 0);
        if (snapshot is null) return;

        TuningAdapter.Text = string.Format(T("TuningAdapter"), snapshot.AdapterName);
        TuningAdminStatus.Text = T(snapshot.IsAdministrator ? "TuningAdmin" : "TuningReadOnly");
        TuningWiredStatus.Text = T(snapshot.HasHealthyWiredFallback ? "TuningWired" : "TuningNoWired");
        TuningWiredStatus.SetResourceReference(TextBlock.ForegroundProperty, snapshot.HasHealthyWiredFallback ? OtherBrush : "StatusWarningBrush");
        TuningBanner.SetResourceReference(Border.BorderBrushProperty, snapshot.HasHealthyWiredFallback ? GridBrush : "StatusWarningBrush");

        foreach (var property in properties)
        {
            var backup = snapshot.Backups.FirstOrDefault(entry =>
                string.Equals(entry.AdapterName, snapshot.AdapterName, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(entry.RegistryKeyword, property.RegistryKeyword, StringComparison.OrdinalIgnoreCase));
            var labels = new StackPanel();
            labels.Children.Add(Cell(property.DisplayName));
            labels.Children.Add(Cell(T("TuningKind" + property.Kind), OtherBrush));
            labels.Children.Add(Cell(string.Format(T("TuningCurrent"), property.DisplayValue ?? property.RegistryValue ?? "—"), OtherBrush));
            if (backup is not null)
                labels.Children.Add(Cell(string.Format(T("TuningOriginal"), backup.OriginalDisplayValue ?? backup.OriginalRegistryValue), TargetBrush));

            var selection = new ComboBox
            {
                ItemsSource = property.Options,
                DisplayMemberPath = nameof(AdapterTuningOption.DisplayValue),
                SelectedItem = property.Options.FirstOrDefault(option => option.RegistryValue == property.RegistryValue),
                VerticalAlignment = VerticalAlignment.Center
            };
            selection.SetResourceReference(StyleProperty, "CompactFilterComboBoxStyle");
            AutomationProperties.SetName(selection, string.Format(T("TuningSelect"), property.DisplayName));
            bool CanApply() => selection.SelectedItem is AdapterTuningOption option && option.RegistryValue != property.RegistryValue;
            var buttons = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
            var apply = CreateTuningButton("TuningApply", property.DisplayName);
            apply.IsEnabled = CanApply();
            selection.SelectionChanged += (_, _) => apply.IsEnabled = CanApply();
            apply.Click += (_, _) =>
            {
                if (selection.SelectedItem is AdapterTuningOption option)
                    ApplyTuningRequested?.Invoke(property.RegistryKeyword, option.RegistryValue);
            };
            buttons.Children.Add(apply);
            if (backup is not null)
            {
                var restore = CreateTuningButton("TuningRestore", property.DisplayName);
                restore.Click += (_, _) => RestoreTuningRequested?.Invoke(property.RegistryKeyword);
                buttons.Children.Add(restore);
            }
            AddTableRow(TuningRows, [1.65, 1.15, 1.25], labels, selection, buttons);
        }
    }

    private Button CreateTuningButton(string key, string propertyName)
    {
        var button = new Button { Content = T(key), Margin = new(0, 0, 4, 4) };
        button.SetResourceReference(StyleProperty, "ToolbarButtonStyle");
        AutomationProperties.SetName(button, $"{T(key)} {propertyName}");
        return button;
    }

    private void RoamingChart_SizeChanged(object sender, SizeChangedEventArgs e) => RedrawRoamingChart();
    private void StartRoaming_Click(object sender, RoutedEventArgs e) => StartRoamingRequested?.Invoke(this, EventArgs.Empty);
    private void StopRoaming_Click(object sender, RoutedEventArgs e) => StopRoamingRequested?.Invoke(this, EventArgs.Empty);
    private void CancelRoaming_Click(object sender, RoutedEventArgs e) => CancelRoamingRequested?.Invoke(this, EventArgs.Empty);
    private void InspectTuning_Click(object sender, RoutedEventArgs e) => InspectTuningRequested?.Invoke(this, EventArgs.Empty);
    private void RestoreAllTuning_Click(object sender, RoutedEventArgs e) => RestoreAllTuningRequested?.Invoke(this, EventArgs.Empty);
}
