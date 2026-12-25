using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using NetGuardian.App.Presentation;
using NetGuardian.App.Views;
using NetGuardian.Core.Diagnostics;
using NetGuardian.Core.Optimization;

namespace NetGuardian.App;

public partial class MainWindow
{
    private readonly MultiTargetDiagnosticService _multiTargetService = new();
    private readonly DiagnosticSession<MultiTargetDiagnosticReport> _multiTargetSession = new();
    private bool _autoMultiTargetInFlight;
    private DateTimeOffset? _multiTargetCompletedAt;
    private long _multiTargetCompletedGeneration = -1;
    private DateTimeOffset? _multiTargetFailedAt;
    private long _multiTargetFailedGeneration = -1;

    private void InitializeMultiTargetDiagnostic()
    {
        MultiTargetView.SetCustomTargets(_settings.CustomDiagnosticTargets);
        MultiTargetView.SetAutoRun(_settings.AutoRunMultiTargetOnOpen);
        MultiTargetView.RunRequested += async (_, options) => await RunMultiTargetDiagnosticAsync(options, isAuto: false);
        MultiTargetView.AutoRunChanged += (_, enabled) => OnMultiTargetAutoRunChanged(enabled);
        MultiTargetView.CancelRequested += (_, _) =>
        {
            _multiTargetSession.Cancel();
            MultiTargetView.SetBusy(_multiTargetSession.IsBusy, cancelling: true, statusOverride: _localizer.T("DiagnosticCancelling"));
        };
        MultiTargetView.CopyRequested += (_, _) => CopyMultiTargetSummary();
        MultiTargetView.AddCustomTargetRequested += (_, raw) => AddCustomDiagnosticTarget(raw);
        MultiTargetView.RemoveCustomTargetRequested += (_, target) => RemoveCustomDiagnosticTarget(target);
    }

    private void OnMultiTargetAutoRunChanged(bool enabled)
    {
        if (_resourcesCleaned) return;
        var previous = _settings.AutoRunMultiTargetOnOpen;
        _settings.AutoRunMultiTargetOnOpen = enabled;
        if (!TrySaveSettingsWithFeedback())
        {
            _settings.AutoRunMultiTargetOnOpen = previous;
            MultiTargetView.SetAutoRun(previous);
            return;
        }
        if (enabled && ResolveActiveWorkspacePage() == WorkspacePageKind.MultiTarget && !_multiTargetSession.IsBusy)
        {
            var gen = Volatile.Read(ref _networkGeneration);
            if (WorkspaceAutoLoadPolicy.ShouldAutoRunMultiTarget(
                true, _multiTargetCompletedAt, _multiTargetCompletedGeneration,
                _multiTargetFailedAt, _multiTargetFailedGeneration, gen, DateTimeOffset.Now))
            {
                _ = RunMultiTargetDiagnosticAsync(MultiTargetDiagnosticView.QuickOptions, isAuto: true);
            }
        }
    }

    private async Task RunMultiTargetDiagnosticAsync(BurstPingOptions options, bool isAuto = false)
    {
        if (_resourcesCleaned || _multiTargetSession.IsBusy) return;
        MultiTargetView.ShowValidationMessage(null);
        var settingsSnapshot = _settings.CreateSnapshot();
        var gen = Volatile.Read(ref _networkGeneration);
        _autoMultiTargetInFlight = isAuto;
        try
        {
            await _multiTargetSession.RunAsync(
                token => _multiTargetService.RunAsync(settingsSnapshot, options, progress: null, token),
                RefreshMultiTargetUi);
        }
        finally
        {
            _autoMultiTargetInFlight = false;
        }
        if (_resourcesCleaned) return;
        if (_multiTargetSession.Phase == DiagnosticPhase.Complete)
        {
            _multiTargetCompletedAt = DateTimeOffset.Now;
            _multiTargetCompletedGeneration = gen;
            _multiTargetFailedAt = null;
        }
        else if (_multiTargetSession.Phase == DiagnosticPhase.Failed)
        {
            _multiTargetFailedAt = DateTimeOffset.Now;
            _multiTargetFailedGeneration = gen;
        }
        DiagnosticLog(
            _multiTargetSession.Result is { } r
                ? $"{_localizer.T("MultiTargetTab")}: {r.Conclusion} ({r.Outcomes.Count})"
                : DiagnosticStatus(_multiTargetSession, _localizer),
            _multiTargetSession.Phase == DiagnosticPhase.Failed ? UiLogLevel.Error : UiLogLevel.Information);
    }

    private void RefreshMultiTargetUi()
    {
        if (_resourcesCleaned) return;
        MultiTargetView.SetBusy(
            _multiTargetSession.IsBusy,
            _multiTargetSession.Phase == DiagnosticPhase.Cancelling,
            _multiTargetSession.IsBusy ? DiagnosticStatus(_multiTargetSession, _localizer) : null);
        if (!_multiTargetSession.IsBusy)
        {
            var status = _multiTargetSession.Phase is DiagnosticPhase.Cancelled or DiagnosticPhase.Failed
                ? DiagnosticStatus(_multiTargetSession, _localizer)
                : null;
            MultiTargetView.SetReport(_multiTargetSession.Result, _localizer, status);
        }
    }

    private void AddCustomDiagnosticTarget(string raw)
    {
        if (_settings.CustomDiagnosticTargets.Count >= MultiTargetDiagnosticService.MaxCustomTargets)
        {
            MultiTargetView.ShowValidationMessage(string.Format(_localizer.T("MultiTargetLimitReached"), MultiTargetDiagnosticService.MaxCustomTargets));
            return;
        }

        if (!MultiTargetDiagnosticService.TryParseCustomTarget(raw, out var spec, out var errorKey) || spec is null)
        {
            MultiTargetView.ShowValidationMessage(_localizer.T(errorKey ?? "MultiTargetInvalidFormat"));
            return;
        }

        if (_settings.CustomDiagnosticTargets.Contains(spec.RawTarget, StringComparer.OrdinalIgnoreCase))
        {
            MultiTargetView.ShowValidationMessage(_localizer.T("MultiTargetDuplicateTarget"));
            return;
        }

        _settings.CustomDiagnosticTargets.Add(spec.RawTarget);
        if (TrySaveSettingsWithFeedback())
        {
            _multiTargetCompletedAt = null;
            MultiTargetView.ShowValidationMessage(null);
            MultiTargetView.ClearCustomInput();
            MultiTargetView.SetCustomTargets(_settings.CustomDiagnosticTargets);
        }
        else
        {
            _settings.CustomDiagnosticTargets.Remove(spec.RawTarget);
        }
    }

    private void RemoveCustomDiagnosticTarget(string target)
    {
        var previous = _settings.CustomDiagnosticTargets.ToList();
        if (_settings.CustomDiagnosticTargets.RemoveAll(item => item.Equals(target, StringComparison.OrdinalIgnoreCase)) > 0)
        {
            if (TrySaveSettingsWithFeedback())
            {
                _multiTargetCompletedAt = null;
                MultiTargetView.SetCustomTargets(_settings.CustomDiagnosticTargets);
                MultiTargetView.ShowValidationMessage(null);
            }
            else
            {
                _settings.CustomDiagnosticTargets = previous;
            }
        }
    }

    private bool TrySaveSettingsWithFeedback()
    {
        try
        {
            SaveSettings();
            return true;
        }
        catch (Exception ex)
        {
            MultiTargetView.ShowValidationMessage(ex.Message);
            return false;
        }
    }

    private void CopyMultiTargetSummary()
    {
        if (string.IsNullOrWhiteSpace(MultiTargetView.RedactedSummary)) return;
        try
        {
            Clipboard.SetText(MultiTargetView.RedactedSummary);
            MultiTargetView.ShowFooterFeedback(_localizer.T("CopiedToClipboard"));
        }
        catch (Exception ex)
        {
            MultiTargetView.ShowFooterFeedback(string.Format(_localizer.T("CopyFailedFormat"), ex.Message));
        }
    }
}
