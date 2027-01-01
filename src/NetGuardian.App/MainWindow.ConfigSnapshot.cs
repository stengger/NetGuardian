using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Diagnostics;

namespace NetGuardian.App;

public partial class MainWindow
{
    private readonly NetworkConfigSnapshotService _configSnapshotService = new();
    private readonly NetworkConfigSnapshotStore _configSnapshotStore = new();
    private CancellationTokenSource? _configSnapshotCts;
    private int _configSnapshotOpVersion;
    private bool _isConfigSnapshotBusy;
    private bool _configSnapshotsLoaded;

    private void InitializeConfigSnapshots()
    {
        ConfigDiffView.SaveBaselineRequested += async (_, _) => await CaptureAndSaveConfigSnapshotAsync(isPinned: true);
        ConfigDiffView.SaveHistoryRequested += async (_, _) => await CaptureAndSaveConfigSnapshotAsync(isPinned: false);
        ConfigDiffView.CompareRequested += async (_, baseline) => await RunConfigDiffCompareAsync(baseline);
        ConfigDiffView.CancelRequested += (_, _) => CancelConfigSnapshotOperation();
        ConfigDiffView.CopyRequested += (_, _) => CopyConfigDiffSummary();
        ConfigDiffView.ClearHistoryRequested += (_, _) => ClearConfigSnapshotHistory();
    }

    private void CancelConfigSnapshotOperation()
    {
        if (!_isConfigSnapshotBusy || _configSnapshotCts is null) return;
        try { _configSnapshotCts.Cancel(); } catch (ObjectDisposedException) { }
        ConfigDiffView.SetBusy(true, cancelling: true, statusOverride: _localizer.T("DiagnosticCancelling"));
    }

    private void LoadConfigSnapshotsIfNeeded()
    {
        if (_configSnapshotsLoaded) return;
        _configSnapshotsLoaded = true;
        var loaded = _configSnapshotStore.LoadDetailed();
        ConfigDiffView.SetSnapshots(loaded.Collection, _localizer);
        if (loaded.FileExists && !loaded.Succeeded)
        {
            ConfigDiffView.ShowFooterFeedback(string.Format(_localizer.T("ConfigDiffStoreCorrupted"), loaded.Error ?? "-"));
        }
    }

    private bool ConfirmSnapshotChange(string actionKey, string promptKey, object scope)
    {
        var action = _localizer.T(actionKey);
        return DialogPresentation.Show(this, action, string.Format(_localizer.T(promptKey), scope),
            action, _localizer.T("Cancel"), dangerous: true, defaultCancel: true)
            == Wpf.Ui.Controls.MessageBoxResult.Primary && !_resourcesCleaned && !_isConfigSnapshotBusy;
    }

    private void RefreshAfterConflict(SnapshotChangedException conflict)
    {
        ConfigDiffView.SetSnapshots(conflict.Current, _localizer, clearDiff: true);
        ConfigDiffView.ShowFooterFeedback(_localizer.T("ConfigDiffStale"));
    }

    private async Task CaptureAndSaveConfigSnapshotAsync(bool isPinned)
    {
        if (_resourcesCleaned || _isConfigSnapshotBusy) return;
        var expected = ConfigDiffView.Snapshots;
        if (isPinned && expected.PinnedBaseline is { } pinned &&
            !ConfirmSnapshotChange("ConfigDiffReplace", "ConfigDiffReplacePrompt",
                pinned.CapturedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"))) return;
        if (!isPinned && expected.History.Count >= NetworkConfigSnapshotStore.MaxHistoryCount &&
            !ConfirmSnapshotChange("ConfigDiffSaveHistory", "ConfigDiffRollPrompt",
                expected.History[^1].CapturedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"))) return;
        var version = Interlocked.Increment(ref _configSnapshotOpVersion);
        _isConfigSnapshotBusy = true;
        _configSnapshotCts = new CancellationTokenSource();
        var token = _configSnapshotCts.Token;
        ConfigDiffView.SetBusy(true, statusOverride: _localizer.T("ConfigDiffCapturing"));
        try
        {
            var label = _localizer.T(isPinned ? "ConfigDiffDefaultBaselineLabel" : "ConfigDiffDefaultHistoryLabel");
            var settingsSnapshot = _settings.CreateSnapshot();
            var snapshot = await _configSnapshotService.CaptureAsync(settingsSnapshot, label, isPinned, token);
            token.ThrowIfCancellationRequested();
            if (_resourcesCleaned || version != _configSnapshotOpVersion) return;

            var updated = isPinned
                ? _configSnapshotStore.SavePinnedBaseline(snapshot, expected)
                : _configSnapshotStore.AppendHistory(snapshot, expected);
            if (_resourcesCleaned || version != _configSnapshotOpVersion) return;

            _configSnapshotsLoaded = true;
            ConfigDiffView.SetSnapshots(updated, _localizer, clearDiff: isPinned);
            var msg = _localizer.T(isPinned ? "ConfigDiffBaselineSaved" : "ConfigDiffHistorySaved");
            ConfigDiffView.ShowFooterFeedback(msg);
            DiagnosticLog(msg, UiLogLevel.Information);
        }
        catch (SnapshotChangedException conflict)
        {
            RefreshAfterConflict(conflict);
        }
        catch (OperationCanceledException)
        {
            if (!_resourcesCleaned && version == _configSnapshotOpVersion)
            {
                ConfigDiffView.SetSnapshots(expected, _localizer);
                ConfigDiffView.ShowFooterFeedback(_localizer.T("DiagnosticCancelled"));
            }
        }
        catch (Exception ex)
        {
            if (!_resourcesCleaned && version == _configSnapshotOpVersion)
            {
                ConfigDiffView.SetSnapshots(expected, _localizer);
                ConfigDiffView.ShowFooterFeedback(ex.Message);
            }
        }
        finally
        {
            if (version == _configSnapshotOpVersion)
            {
                _configSnapshotCts?.Dispose();
                _configSnapshotCts = null;
                _isConfigSnapshotBusy = false;
                if (!_resourcesCleaned) ConfigDiffView.SetBusy(false);
            }
        }
    }

    private async Task RunConfigDiffCompareAsync(NetworkConfigSnapshot? baseline)
    {
        if (_resourcesCleaned || _isConfigSnapshotBusy || baseline is null) return;
        var version = Interlocked.Increment(ref _configSnapshotOpVersion);
        _isConfigSnapshotBusy = true;
        _configSnapshotCts = new CancellationTokenSource();
        var token = _configSnapshotCts.Token;
        ConfigDiffView.SetBusy(true, statusOverride: _localizer.T("Checking"));
        try
        {
            var settingsSnapshot = _settings.CreateSnapshot();
            var current = await _configSnapshotService.CaptureAsync(settingsSnapshot, _localizer.T("ConfigDiffCurrentLabel"), false, token);
            token.ThrowIfCancellationRequested();
            if (_resourcesCleaned || version != _configSnapshotOpVersion) return;

            var report = NetworkConfigDiffCalculator.Compare(baseline, current);
            ConfigDiffView.SetDiffReport(report, _localizer);
            DiagnosticLog(
                $"{_localizer.T("ConfigDiffTab")}: {report.Changes.Count} changes (High={report.HighImpactCount})",
                report.HighImpactCount > 0 ? UiLogLevel.Warning : UiLogLevel.Information);
        }
        catch (OperationCanceledException)
        {
            if (!_resourcesCleaned && version == _configSnapshotOpVersion)
            {
                ConfigDiffView.SetDiffReport(null, _localizer, _localizer.T("DiagnosticCancelled"));
            }
        }
        catch (Exception ex)
        {
            if (!_resourcesCleaned && version == _configSnapshotOpVersion)
            {
                ConfigDiffView.SetDiffReport(null, _localizer, $"{_localizer.T("DiagnosticFailed")} {ex.Message}");
            }
        }
        finally
        {
            if (version == _configSnapshotOpVersion)
            {
                _configSnapshotCts?.Dispose();
                _configSnapshotCts = null;
                _isConfigSnapshotBusy = false;
                if (!_resourcesCleaned) ConfigDiffView.SetBusy(false);
            }
        }
    }

    private void ClearConfigSnapshotHistory()
    {
        var expected = ConfigDiffView.Snapshots;
        if (_resourcesCleaned || _isConfigSnapshotBusy || expected.History.Count == 0 ||
            !ConfirmSnapshotChange("ConfigDiffClearHistory", "ConfigDiffClearPrompt", expected.History.Count)) return;
        try
        {
            var updated = _configSnapshotStore.ClearHistoryKeepPinned(expected);
            ConfigDiffView.SetSnapshots(updated, _localizer, clearDiff: true);
            ConfigDiffView.ShowFooterFeedback(string.Format(_localizer.T("ConfigDiffHistoryCleared"), expected.History.Count));
        }
        catch (SnapshotChangedException conflict)
        {
            RefreshAfterConflict(conflict);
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
