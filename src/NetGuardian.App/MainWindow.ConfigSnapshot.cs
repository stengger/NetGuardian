using System;
using System.Threading.Tasks;
using System.Windows;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Diagnostics;

namespace NetGuardian.App;

public partial class MainWindow
{
    private readonly NetworkConfigSnapshotService _configSnapshotService = new();
    private readonly NetworkConfigSnapshotStore _configSnapshotStore = new();
    private readonly DiagnosticSession<NetworkConfigDiffReport> _configDiffSession = new();
    private bool _configSnapshotsLoaded;

    private void InitializeConfigSnapshots()
    {
        ConfigDiffView.SaveBaselineRequested += async (_, _) => await CaptureAndSaveConfigSnapshotAsync(isPinned: true);
        ConfigDiffView.SaveHistoryRequested += async (_, _) => await CaptureAndSaveConfigSnapshotAsync(isPinned: false);
        ConfigDiffView.CompareRequested += async (_, baseline) => await RunConfigDiffCompareAsync(baseline);
        ConfigDiffView.CancelRequested += (_, _) =>
        {
            _configDiffSession.Cancel();
            ConfigDiffView.SetBusy(_configDiffSession.IsBusy, cancelling: true, statusOverride: _localizer.T("DiagnosticCancelling"));
        };
        ConfigDiffView.CopyRequested += (_, _) => CopyConfigDiffSummary();
        ConfigDiffView.ClearHistoryRequested += (_, _) => ClearConfigSnapshotHistory();
    }

    private void LoadConfigSnapshotsIfNeeded()
    {
        if (_configSnapshotsLoaded) return;
        _configSnapshotsLoaded = true;
        var collection = _configSnapshotStore.Load();
        ConfigDiffView.SetSnapshots(collection, _localizer);
    }

    private async Task CaptureAndSaveConfigSnapshotAsync(bool isPinned)
    {
        if (_resourcesCleaned || _configDiffSession.IsBusy) return;
        ConfigDiffView.SetBusy(true, statusOverride: _localizer.T("ConfigDiffCapturing"));
        try
        {
            var label = _localizer.T(isPinned ? "ConfigDiffDefaultBaselineLabel" : "ConfigDiffDefaultHistoryLabel");
            var snapshot = await _configSnapshotService.CaptureAsync(_settings, label, isPinned);
            if (_resourcesCleaned) return;
            var updated = isPinned
                ? _configSnapshotStore.SavePinnedBaseline(snapshot)
                : _configSnapshotStore.AppendHistory(snapshot);
            _configSnapshotsLoaded = true;
            ConfigDiffView.SetSnapshots(updated, _localizer);
            ConfigDiffView.ShowFooterFeedback(_localizer.T(isPinned ? "ConfigDiffBaselineSaved" : "ConfigDiffHistorySaved"));
            DiagnosticLog(_localizer.T(isPinned ? "ConfigDiffBaselineSaved" : "ConfigDiffHistorySaved"), UiLogLevel.Information);
        }
        catch (Exception ex)
        {
            if (!_resourcesCleaned) ConfigDiffView.ShowFooterFeedback(ex.Message);
        }
        finally
        {
            if (!_resourcesCleaned) ConfigDiffView.SetBusy(false);
        }
    }

    private async Task RunConfigDiffCompareAsync(NetworkConfigSnapshot? baseline)
    {
        if (_resourcesCleaned || _configDiffSession.IsBusy || baseline is null) return;
        await _configDiffSession.RunAsync(async token =>
        {
            var current = await _configSnapshotService.CaptureAsync(_settings, _localizer.T("ConfigDiffCurrentLabel"), false, token);
            return NetworkConfigDiffCalculator.Compare(baseline, current);
        }, RefreshConfigDiffUi);
        if (_resourcesCleaned) return;
        if (_configDiffSession.Result is { } report)
        {
            DiagnosticLog(
                $"{_localizer.T("ConfigDiffTab")}: {report.Changes.Count} changes (High={report.HighImpactCount})",
                report.HighImpactCount > 0 ? UiLogLevel.Warning : UiLogLevel.Information);
        }
    }

    private void RefreshConfigDiffUi()
    {
        if (_resourcesCleaned) return;
        ConfigDiffView.SetBusy(
            _configDiffSession.IsBusy,
            _configDiffSession.Phase == DiagnosticPhase.Cancelling,
            _configDiffSession.IsBusy ? DiagnosticStatus(_configDiffSession, _localizer) : null);
        if (!_configDiffSession.IsBusy)
        {
            var status = _configDiffSession.Phase is DiagnosticPhase.Cancelled or DiagnosticPhase.Failed
                ? DiagnosticStatus(_configDiffSession, _localizer)
                : null;
            ConfigDiffView.SetDiffReport(_configDiffSession.Result, _localizer, status);
        }
    }

    private void ClearConfigSnapshotHistory()
    {
        try
        {
            var updated = _configSnapshotStore.ClearHistoryKeepPinned();
            ConfigDiffView.SetSnapshots(updated, _localizer);
            ConfigDiffView.ShowFooterFeedback(_localizer.T("ConfigDiffHistoryCleared"));
        }
        catch (Exception ex)
        {
            ConfigDiffView.ShowFooterFeedback(ex.Message);
        }
    }

    private void CopyConfigDiffSummary()
    {
        if (string.IsNullOrWhiteSpace(ConfigDiffView.RedactedSummary)) return;
        try
        {
            Clipboard.SetText(ConfigDiffView.RedactedSummary);
            ConfigDiffView.ShowFooterFeedback(_localizer.T("CopiedToClipboard"));
        }
        catch (Exception ex)
        {
            ConfigDiffView.ShowFooterFeedback(string.Format(_localizer.T("CopyFailedFormat"), ex.Message));
        }
    }
}
