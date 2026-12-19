using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Diagnostics;
using NetGuardian.Core.Optimization;

namespace NetGuardian.App;

public partial class MainWindow
{
    private readonly MultiTargetDiagnosticService _multiTargetService = new();
    private readonly DiagnosticSession<MultiTargetDiagnosticReport> _multiTargetSession = new();

    private void InitializeMultiTargetDiagnostic()
    {
        MultiTargetView.SetCustomTargets(_settings.CustomDiagnosticTargets);
        MultiTargetView.RunRequested += async (_, options) => await RunMultiTargetDiagnosticAsync(options);
        MultiTargetView.CancelRequested += (_, _) =>
        {
            _multiTargetSession.Cancel();
            MultiTargetView.SetBusy(_multiTargetSession.IsBusy, cancelling: true, statusOverride: _localizer.T("DiagnosticCancelling"));
        };
        MultiTargetView.CopyRequested += (_, _) => CopyMultiTargetSummary();
        MultiTargetView.AddCustomTargetRequested += (_, raw) => AddCustomDiagnosticTarget(raw);
        MultiTargetView.RemoveCustomTargetRequested += (_, target) => RemoveCustomDiagnosticTarget(target);
    }

    private async Task RunMultiTargetDiagnosticAsync(BurstPingOptions options)
    {
        if (_resourcesCleaned || _multiTargetSession.IsBusy) return;
        MultiTargetView.ShowValidationMessage(null);
        var settingsSnapshot = _settings.CreateSnapshot();
        await _multiTargetSession.RunAsync(
            token => _multiTargetService.RunAsync(settingsSnapshot, options, progress: null, token),
            RefreshMultiTargetUi);
        if (_resourcesCleaned) return;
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
