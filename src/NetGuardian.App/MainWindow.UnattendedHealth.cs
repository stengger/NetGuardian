using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Diagnostics;
using NetGuardian.Core.Settings;

namespace NetGuardian.App;

public partial class MainWindow
{
    private readonly UnattendedHealthCheckService _unattendedHealthService = new();
    private readonly DiagnosticSession<UnattendedHealthReport> _unattendedHealthSession = new();
    private DateTimeOffset? _unattendedHealthCompletedAt;
    private DateTimeOffset? _unattendedHealthFailedAt;

    private void InitializeUnattendedHealth()
    {
        UnattendedHealthView.SetWatchedRemoteApps(_settings.WatchedRemoteApps);
        UnattendedHealthView.RunRequested += async (_, _) => await RunUnattendedHealthCheckAsync(isAuto: false);
        UnattendedHealthView.CancelRequested += (_, _) =>
        {
            _unattendedHealthSession.Cancel();
            UnattendedHealthView.SetBusy(_unattendedHealthSession.IsBusy, cancelling: true, statusOverride: _localizer.T("DiagnosticCancelling"));
        };
        UnattendedHealthView.CopyRequested += (_, _) => CopyUnattendedHealthSummary();
        UnattendedHealthView.RemoteAppsChanged += (_, apps) => SaveWatchedRemoteApps(apps);
    }

    private async Task RunUnattendedHealthCheckAsync(bool isAuto = false)
    {
        if (_resourcesCleaned || _unattendedHealthSession.IsBusy) return;
        _autoUnattendedHealthInFlight = isAuto;
        var settingsSnapshot = _settings.CreateSnapshot();
        try
        {
            await _unattendedHealthSession.RunAsync(
                token => _unattendedHealthService.RunAsync(settingsSnapshot, _localizer, token),
                RefreshUnattendedHealthUi);
        }
        finally
        {
            _autoUnattendedHealthInFlight = false;
        }
        if (_resourcesCleaned) return;
        if (_unattendedHealthSession.Phase == DiagnosticPhase.Complete && _unattendedHealthSession.Result is { } report)
        {
            _unattendedHealthCompletedAt = DateTimeOffset.Now;
            _unattendedHealthFailedAt = null;
            DiagnosticLog(
                $"{_localizer.T("HealthTab")}: OK={report.HealthyCount}, Warn={report.WarningCount}, Err={report.ErrorCount}, Unknown={report.UnknownCount}",
                report.ErrorCount > 0 ? UiLogLevel.Warning : UiLogLevel.Information);
        }
        else if (_unattendedHealthSession.Phase == DiagnosticPhase.Failed)
        {
            _unattendedHealthFailedAt = DateTimeOffset.Now;
        }
    }

    private void RefreshUnattendedHealthUi()
    {
        if (_resourcesCleaned) return;
        UnattendedHealthView.SetBusy(
            _unattendedHealthSession.IsBusy,
            _unattendedHealthSession.Phase == DiagnosticPhase.Cancelling,
            _unattendedHealthSession.IsBusy ? DiagnosticStatus(_unattendedHealthSession, _localizer) : null);
        if (!_unattendedHealthSession.IsBusy)
        {
            var status = _unattendedHealthSession.Phase is DiagnosticPhase.Cancelled or DiagnosticPhase.Failed
                ? DiagnosticStatus(_unattendedHealthSession, _localizer)
                : null;
            UnattendedHealthView.SetReport(_unattendedHealthSession.Result, _localizer, status);
        }
    }

    private void SaveWatchedRemoteApps(IReadOnlyList<WatchedRemoteAppConfig> apps)
    {
        var previous = _settings.WatchedRemoteApps.ToList();
        _settings.WatchedRemoteApps = apps.ToList();
        try
        {
            SaveSettings();
            UnattendedHealthView.ShowFooterFeedback(_localizer.T("HealthRemoteAppsSaved"));
        }
        catch (Exception ex)
        {
            _settings.WatchedRemoteApps = previous;
            UnattendedHealthView.SetWatchedRemoteApps(previous);
            UnattendedHealthView.ShowFooterFeedback(ex.Message);
        }
    }

    private void CopyUnattendedHealthSummary()
    {
        if (string.IsNullOrWhiteSpace(UnattendedHealthView.RedactedSummary)) return;
        try
        {
            Clipboard.SetText(UnattendedHealthView.RedactedSummary);
            UnattendedHealthView.ShowFooterFeedback(_localizer.T("CopiedToClipboard"));
        }
        catch (Exception ex)
        {
            UnattendedHealthView.ShowFooterFeedback(string.Format(_localizer.T("CopyFailedFormat"), ex.Message));
        }
    }

    private async void OpenUnattendedHealth_Click(object sender, RoutedEventArgs e)
    {
        ShowPanelByTag("UnattendedHealthToolsTab");
        if (_unattendedHealthSession.Result is null && !_unattendedHealthSession.IsBusy)
        {
            await RunUnattendedHealthCheckAsync(isAuto: false);
        }
    }
}
