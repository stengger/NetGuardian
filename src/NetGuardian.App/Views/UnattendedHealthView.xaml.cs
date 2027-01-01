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
using NetGuardian.Core.Settings;

namespace NetGuardian.App.Views;

public sealed record HealthDisplayRow(
    string SeverityText,
    string Tone,
    string TitleText,
    string ScopeText,
    string Summary,
    string RecommendationLine,
    string Detail);

public sealed record CustomRemoteAppChip(string Id, string DisplayLabel);

public partial class UnattendedHealthView : UserControl
{
    public event EventHandler? RunRequested;
    public event EventHandler? CancelRequested;
    public event EventHandler? CopyRequested;
    public event EventHandler<IReadOnlyList<WatchedRemoteAppConfig>>? RemoteAppsChanged;

    private readonly ObservableCollection<HealthDisplayRow> _rows = new();
    private readonly ObservableCollection<CustomRemoteAppChip> _customChips = new();
    private readonly Dictionary<string, CheckBox> _presetChecks = new(StringComparer.OrdinalIgnoreCase);
    private List<WatchedRemoteAppConfig> _currentApps = [];
    private Localizer _localizer = new();
    private UnattendedHealthReport? _report;
    private bool _isSyncingPresets;
    private bool _isBusy;
    private bool _isCancelling;

    public string RedactedSummary { get; private set; } = "";

    public UnattendedHealthView()
    {
        InitializeComponent();
        ResultsList.ItemsSource = _rows;
        CustomAppsChips.ItemsSource = _customChips;
        BuildPresetCheckboxes();
    }

    private void BuildPresetCheckboxes()
    {
        RemotePresetsPanel.Children.Clear();
        _presetChecks.Clear();
        foreach (var preset in RemoteAppPresets.All)
        {
            var cb = new CheckBox
            {
                Content = preset.DisplayName,
                Tag = preset.Id,
                Margin = new Thickness(0, 0, 14, 6)
            };
            cb.Checked += PresetCheck_Changed;
            cb.Unchecked += PresetCheck_Changed;
            _presetChecks[preset.Id] = cb;
            RemotePresetsPanel.Children.Add(cb);
        }
    }

    public void SetWatchedRemoteApps(IEnumerable<WatchedRemoteAppConfig> apps)
    {
        _isSyncingPresets = true;
        try
        {
            _currentApps = apps.Select(a => new WatchedRemoteAppConfig
            {
                Id = a.Id,
                DisplayName = a.DisplayName,
                ServiceName = a.ServiceName,
                ProcessName = a.ProcessName,
                Enabled = a.Enabled
            }).ToList();

            var presetIds = new HashSet<string>(RemoteAppPresets.All.Select(p => p.Id), StringComparer.OrdinalIgnoreCase);
            foreach (var (id, cb) in _presetChecks)
            {
                cb.IsChecked = _currentApps.Any(a => a.Enabled && a.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            }

            _customChips.Clear();
            foreach (var app in _currentApps.Where(a => a.Enabled && !presetIds.Contains(a.Id)))
            {
                var target = string.Join(" / ", new[] { app.ServiceName, app.ProcessName }.Where(x => !string.IsNullOrWhiteSpace(x)));
                _customChips.Add(new CustomRemoteAppChip(app.Id, $"{app.DisplayName} ({target})"));
            }
            CustomAppsChips.Visibility = _customChips.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        finally
        {
            _isSyncingPresets = false;
        }
    }

    public void ApplyLocalization(Localizer localizer)
    {
        _localizer = localizer;
        Language = System.Windows.Markup.XmlLanguage.GetLanguage(localizer.Language);
        IntroText.Text = localizer.T("HealthViewIntro");
        CopyButton.Content = localizer.T("CopyRedactedSummary");
        CancelButton.Content = localizer.T(_isCancelling ? "DiagnosticCancelling" : "Cancel");
        RunButton.Content = localizer.T("HealthRunButton");
        RemoteAppsExpander.Header = localizer.T("HealthRemoteAppsConfigHeader");
        RemoteAppsHintText.Text = localizer.T("HealthRemoteAppsConfigHint");
        CustomAppNameTextBox.PlaceholderText = localizer.T("HealthCustomAppNamePlaceholder");
        CustomAppServiceTextBox.PlaceholderText = localizer.T("HealthCustomAppServicePlaceholder");
        CustomAppProcessTextBox.PlaceholderText = localizer.T("HealthCustomAppProcessPlaceholder");
        AutomationProperties.SetName(CustomAppNameTextBox, localizer.T("HealthCustomAppNamePlaceholder"));
        AutomationProperties.SetName(CustomAppServiceTextBox, localizer.T("HealthCustomAppServicePlaceholder"));
        AutomationProperties.SetName(CustomAppProcessTextBox, localizer.T("HealthCustomAppProcessPlaceholder"));
        AddCustomAppButton.Content = localizer.T("HealthAddCustomApp");
        AutomationProperties.SetName(ResultsList, localizer.T("HealthTab"));
        SummaryHealthyLabel.Text = localizer.T("HealthSeverityHealthy");
        SummaryWarningLabel.Text = localizer.T("HealthSeverityWarning");
        SummaryErrorLabel.Text = localizer.T("HealthSeverityError");
        SummaryUnknownLabel.Text = localizer.T("HealthSeverityUnknown");
        RenderCurrent();
    }

    public void SetBusy(bool busy, bool cancelling = false, string? statusOverride = null)
    {
        _isBusy = busy;
        _isCancelling = cancelling;
        RunButton.IsEnabled = !busy;
        CancelButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        CancelButton.IsEnabled = busy && !cancelling;
        CancelButton.Content = _localizer.T(cancelling ? "DiagnosticCancelling" : "Cancel");
        ActivityBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (!string.IsNullOrWhiteSpace(statusOverride)) StatusText.Text = statusOverride;
    }

    public void SetReport(UnattendedHealthReport? report, Localizer localizer, string? statusOverride = null)
    {
        if (!ReferenceEquals(_report, report)) ResultsScrollViewer.ScrollToTop();
        _report = report;
        _localizer = localizer;
        RenderCurrent(statusOverride);
    }

    public void ShowFooterFeedback(string message) => FooterFeedbackText.Text = message;

    private void RenderCurrent(string? statusOverride = null)
    {
        if (!IsInitialized || ResultsScrollViewer is null || EmptyState is null) return;
        _rows.Clear();
        if (_report is null)
        {
            StatusText.Text = statusOverride ?? _localizer.T("HealthIdleStatus");
            SummaryStrip.Visibility = Visibility.Collapsed;
            CopyButton.IsEnabled = false;
            ResultsList.Visibility = Visibility.Collapsed;
            EmptyState.Visibility = Visibility.Visible;
            EmptyText.Text = _localizer.T("HealthEmpty");
            RedactedSummary = "";
            return;
        }

        CopyButton.IsEnabled = true;
        StatusText.Text = statusOverride ?? string.Format(
            _localizer.T("HealthDoneStatus"),
            _report.CheckedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"));

        SummaryStrip.Visibility = Visibility.Visible;
        SummaryHealthyCount.Text = _report.HealthyCount.ToString();
        SummaryWarningCount.Text = _report.WarningCount.ToString();
        SummaryErrorCount.Text = _report.ErrorCount.ToString();
        SummaryUnknownCount.Text = _report.UnknownCount.ToString();
        IdentityContextText.Text = string.Format(
            _localizer.T("HealthIdentityContext"),
            _localizer.T(_report.IsCurrentProcessAdmin ? "HealthRoleAdmin" : "HealthRoleStandard"),
            _localizer.T(_report.IsMachineMode ? "HealthModeMachine" : "HealthModeUser"));

        var recPrefix = _localizer.T("HealthColRecommendation");
        var ordered = _report.Items.OrderBy(check => check.Severity switch
        {
            HealthCheckSeverity.Error => 0,
            HealthCheckSeverity.Warning => 1,
            HealthCheckSeverity.Healthy => 3,
            _ => 2
        }).ToArray();
        foreach (var item in ordered)
        {
            _rows.Add(new HealthDisplayRow(
                SeverityLabel(item.Severity),
                SeverityTone(item.Severity),
                _localizer.T(item.TitleKey),
                ScopeLabel(item.IdentityScope),
                item.FormatSummary(_localizer),
                $"{recPrefix}：{item.FormatRecommendation(_localizer)}",
                item.Detail));
        }

        ResultsList.Visibility = _rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyState.Visibility = _rows.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        EmptyText.Text = _localizer.T("HealthEmpty");
        RedactedSummary = BuildRedactedSummary(ordered);
    }

    private string BuildRedactedSummary(IEnumerable<UnattendedHealthItem> ordered)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"NetGuardian · {_localizer.T("HealthTab")}");
        sb.AppendLine($"{StatusText.Text} | {IdentityContextText.Text}");
        foreach (var item in ordered)
        {
            sb.AppendLine($"- [{SeverityLabel(item.Severity)}][{ScopeLabel(item.IdentityScope)}] {_localizer.T(item.TitleKey)}: {item.FormatRedactedSummary(_localizer)}");
        }
        return sb.ToString().TrimEnd();
    }

    private string SeverityLabel(HealthCheckSeverity severity) => severity switch
    {
        HealthCheckSeverity.Healthy => _localizer.T("HealthSeverityHealthy"),
        HealthCheckSeverity.Warning => _localizer.T("HealthSeverityWarning"),
        HealthCheckSeverity.Error => _localizer.T("HealthSeverityError"),
        _ => _localizer.T("HealthSeverityUnknown")
    };

    private static string SeverityTone(HealthCheckSeverity severity) => severity switch
    {
        HealthCheckSeverity.Healthy => "Healthy",
        HealthCheckSeverity.Warning => "Warning",
        HealthCheckSeverity.Error => "Danger",
        _ => "Muted"
    };

    private string ScopeLabel(HealthCheckIdentityScope scope) => scope switch
    {
        HealthCheckIdentityScope.MachineOrSystem => _localizer.T("HealthScopeMachine"),
        HealthCheckIdentityScope.GuardianRuntimeStatus => _localizer.T("HealthScopeGuardian"),
        _ => _localizer.T("HealthScopeUser")
    };

    private void PresetCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_isSyncingPresets) return;
        EmitCurrentApps();
    }

    private void AddCustomApp_Click(object sender, RoutedEventArgs e)
    {
        var display = CustomAppNameTextBox.Text?.Trim() ?? "";
        var svcName = CustomAppServiceTextBox.Text?.Trim() ?? "";
        var procName = CustomAppProcessTextBox.Text?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(display) || (string.IsNullOrWhiteSpace(svcName) && string.IsNullOrWhiteSpace(procName)))
        {
            ShowFooterFeedback(_localizer.T("HealthCustomAppInvalid"));
            return;
        }
        if ((!string.IsNullOrWhiteSpace(svcName) && !WindowsUnattendedHealthEnvironment.IsValidIdentifier(svcName))
            || (!string.IsNullOrWhiteSpace(procName) && !WindowsUnattendedHealthEnvironment.IsValidIdentifier(procName)))
        {
            ShowFooterFeedback(_localizer.T("HealthCustomAppIdentifierInvalid"));
            return;
        }

        var id = "custom-" + display.ToLowerInvariant().Replace(' ', '-');
        _currentApps.RemoveAll(a => a.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        _currentApps.Add(new WatchedRemoteAppConfig
        {
            Id = id,
            DisplayName = display,
            ServiceName = string.IsNullOrWhiteSpace(svcName) ? null : svcName,
            ProcessName = string.IsNullOrWhiteSpace(procName) ? null : procName,
            Enabled = true
        });
        CustomAppNameTextBox.Text = "";
        CustomAppServiceTextBox.Text = "";
        CustomAppProcessTextBox.Text = "";
        ShowFooterFeedback("");
        EmitCurrentApps();
    }

    private void RemoveCustomApp_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is string id)
        {
            _currentApps.RemoveAll(a => a.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            EmitCurrentApps();
        }
    }

    private void EmitCurrentApps()
    {
        var result = new List<WatchedRemoteAppConfig>();
        var presetIds = new HashSet<string>(RemoteAppPresets.All.Select(p => p.Id), StringComparer.OrdinalIgnoreCase);
        foreach (var preset in RemoteAppPresets.All)
        {
            if (_presetChecks.TryGetValue(preset.Id, out var cb) && cb.IsChecked == true)
            {
                result.Add(new WatchedRemoteAppConfig
                {
                    Id = preset.Id,
                    DisplayName = preset.DisplayName,
                    ServiceName = preset.ServiceName,
                    ProcessName = preset.ProcessName,
                    Enabled = true
                });
            }
        }
        result.AddRange(_currentApps.Where(a => !presetIds.Contains(a.Id) && a.Enabled));
        SetWatchedRemoteApps(result);
        RemoteAppsChanged?.Invoke(this, result);
    }

    private void Run_Click(object sender, RoutedEventArgs e) => RunRequested?.Invoke(this, EventArgs.Empty);
    private void Cancel_Click(object sender, RoutedEventArgs e) => CancelRequested?.Invoke(this, EventArgs.Empty);
    private void Copy_Click(object sender, RoutedEventArgs e) => CopyRequested?.Invoke(this, EventArgs.Empty);
}
