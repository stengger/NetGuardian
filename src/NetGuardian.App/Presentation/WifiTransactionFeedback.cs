using System.Collections.Generic;
using System.Linq;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Monitoring;
using NetGuardian.Core.Wifi;

namespace NetGuardian.App.Presentation;

internal sealed record WifiTransactionFeedback(string Message, bool Warning, bool Cancelled, bool Participates)
{
    internal static WifiTransactionFeedback Create(WifiDirectConnectRequest request, WifiDirectConnectResult result, Localizer labels)
    {
        string T(string key) => labels.T(key);
        var parts = new List<string>();
        var cancelled = result.FailureKind == WifiDirectConnectFailureKind.CancelledByUser;
        var warning = result.FailureKind != WifiDirectConnectFailureKind.None && !cancelled;
        var snapshot = result.SavedSettingsSnapshot;
        var entry = snapshot?.Profiles.FirstOrDefault(p => RecoveryPlanner.SsidEquals(p.Ssid, request.Ssid));

        if (cancelled) parts.Add(T("WifiCancelled"));
        else if (result.FailureKind == WifiDirectConnectFailureKind.LocalSettingsSaveFailed)
            parts.Add(string.Format(T("WifiCredentialLocalSaveFailed"), request.Ssid));
        else if (result.Connected && snapshot is not null)
        {
            parts.Add(string.Format(T(result.TouchedWindowsProfile ? "WifiCredentialValidated" : "WifiWindowsReused"), request.Ssid));
            parts.Add(T(entry is null ? "WifiRecoveryExcluded" : entry.ParticipatesInRecovery ? "WifiRecoveryOn" : "WifiRecoveryOff"));
        }
        else
        {
            warning = true;
            parts.Add(string.Format(T(result.FailureKind == WifiDirectConnectFailureKind.SaveProfileFailed
                ? "WifiCredentialSaveFailed" : "WifiCredentialValidationFailed"), request.Ssid));
        }

        if (result.Connected || result.TargetReport is not null)
        {
            parts.Add(T(result.TargetReport?.Ok switch { true => "WifiTargetOk", false => "WifiTargetIssue", null => "WifiTargetUnknown" }));
            warning |= result.TargetReport?.Ok != true;
        }
        if (!string.IsNullOrWhiteSpace(result.Error)) parts.Add(result.Error);
        if (result.RestoredPreviousNetwork == true)
        {
            parts.Add(string.Format(T("WifiRestorePreviousCheckHint"), result.PreviousSsid));
            parts.Add(T(result.Report?.Ok switch { true => "WifiPreviousOk", false => "WifiPreviousIssue", null => "WifiPreviousUnknown" }));
            warning |= result.Report?.Ok != true;
        }
        else if (result.RestoredPreviousNetwork == false)
        {
            parts.Add(string.Format(T("WifiCredentialValidatedRestoreFailed"), result.PreviousSsid));
            warning = true;
        }
        else if (request.ReturnToPreviousNetwork && result.Connected)
            parts.Add(T(string.IsNullOrWhiteSpace(result.PreviousSsid) ? "WifiNoPrevious" : "WifiAlreadyCurrent"));

        if (result.CleanupWarnings?.Count > 0)
        {
            parts.Add(T("WifiWarnings"));
            warning = true;
        }
        return new(string.Join(" ", parts), warning, cancelled, entry?.ParticipatesInRecovery == true);
    }

    internal WifiTransactionFeedback WithGuidance(bool monitoring, bool autoSwitch, Localizer labels)
    {
        if (!Participates) return this;
        var message = Message;
        if (!autoSwitch) message += " " + labels.T("WifiSwitchGuide");
        if (!monitoring) message += " " + labels.T("WifiStartGuide");
        return this with { Message = message };
    }
}
