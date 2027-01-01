using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Connectivity;
using NetGuardian.Core.Models;
using NetGuardian.Core.Portal;
using NetGuardian.Core.Runtime;

namespace NetGuardian.App;

public partial class MainWindow
{
    private async void ConfigurePortalAuth_Click(object sender, RoutedEventArgs e)
    {
        var profile = ProfileGrid.SelectedItem as WifiProfile;
        if (profile is null && NearbyGrid.SelectedItem is NearbyWifiRow nearby)
            profile = _profiles.FirstOrDefault(item => SsidEquals(item.Ssid, nearby.Ssid));

        if (profile is null)
        {
            SetWifiSelectionMessage(_localizer.T("SelectProfileFirst"));
            return;
        }

        await RunUiActionAsync(() =>
        {
            ConfigureProfilePortalAuth(profile);
            return Task.CompletedTask;
        });
    }

    private void ConfigureProfilePortalAuth(WifiProfile profile)
    {
        var original = _settings.CreateSnapshot(_profiles);
        var existing = profile.PortalAuth;
        string? existingAccount = null;
        PortalCredential? loadedCred = null;
        var hasCredential = existing is { Mode: PortalAuthMode.CredentialsForm, CredentialId: { } credId }
            && _portalCredentials.TryLoad(credId, out loadedCred) && loadedCred is not null;
        if (hasCredential) existingAccount = loadedCred!.Username;

        var dialog = new PortalAuthDialog(
            _localizer,
            profile.Ssid,
            existing,
            existingAccount,
            hasCredential,
            ct => DetectPortalForProfileAsync(profile.Ssid, existing?.AllowInsecureHttp == true, ct),
            (draft, cred, discoveredEntry, ct) => TestPortalForProfileAsync(profile, draft, cred, discoveredEntry, ct),
            _portalCredentials.UsesMachineScope)
        {
            Owner = this
        };

        if (dialog.ShowDialog() != true) return;

        if (!dialog.ClearRequested && dialog.ResultConfig is null) return;
        var saved = PortalSettingsTransaction.Commit(_store, _portalCredentials, original, profile.Ssid,
            dialog.ResultConfig, dialog.ResultCredential);
        PublishSavedSettings(saved);
        _engine.ClearPortalAuthPause(profile.Ssid);
        ProfileGrid.Items.Refresh();
        UpdateWifiSelectionUi();
        var committed = saved.Profiles.Single(item => item.Ssid == profile.Ssid).PortalAuth;
        Log($"{DisplaySsid(profile.Ssid)}：{SelectedPortalPresentation.Configuration(committed, _localizer)}");
        var scope = _localizer.T(_portalCredentials.UsesMachineScope ? "PortalShared" : "PortalPersonal");
        var outcome = committed is null ? "PortalCleared" : committed.CanAutoAuthenticate ? "PortalVerifiedSaved" : "PortalPendingSaved";
        ShowFeedback($"{DisplaySsid(profile.Ssid)} · {scope}", _localizer.T(outcome), FeedbackSeverity.Success);
    }

    private async Task<PortalDetectionFeedback> DetectPortalForProfileAsync(string ssid, bool allowInsecureHttp, CancellationToken token)
    {
        var policySnapshot = _settings.CreateSnapshot().Policy;
        var diagnostics = await _wifi.GetAdapterDiagnosticsAsync(token);
        var connection = await _wifi.GetConnectionInfoAsync(token);
        if (!connection.ReadSucceeded || !connection.Connected || !SsidEquals(connection.Ssid, ssid))
            return new PortalDetectionFeedback(false, string.Format(_localizer.T("ManualWifiFailed"), DisplaySsid(ssid)));

        var report = await _connectivityTester.RunFullCheckAsync(policySnapshot, ssid, diagnostics, token);
        if (report.Ok || report.PortalEntryUri is null)
            return new PortalDetectionFeedback(false, _localizer.T("PortalDetectNotNeeded"));

        IPAddress.TryParse(report.Ipv4, out var wifiAddress);
        var allowHttp = allowInsecureHttp || report.PortalEntryUri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase);
        var inspection = await _portalAuthenticator.InspectEntryAsync(report.PortalEntryUri, wifiAddress, report.WifiInterfaceIndex, allowHttp, token);
        return new PortalDetectionFeedback(inspection.Success, inspection.Detail, report.PortalEntryUri, inspection);
    }

    private async Task<PortalTestFeedback> TestPortalForProfileAsync(
        WifiProfile profile,
        PortalAuthConfig draft,
        PortalCredential? newCredential,
        Uri? knownEntryUri,
        CancellationToken token)
    {
        var policySnapshot = _settings.CreateSnapshot().Policy;
        PortalTestFeedback? outcome = null;
        await RunExclusiveNetworkActionAsync(async opToken =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, opToken);
            var ct = linked.Token;

            var verification = await PortalAuthVerification.VerifyAsync(
                _wifi,
                _connectivityTester,
                _portalAuthenticator,
                _portalCredentials,
                policySnapshot,
                profile.Ssid,
                draft,
                newCredential,
                knownEntryUri,
                ct);

            outcome = verification.Status switch
            {
                PortalVerificationStatus.Verified => new PortalTestFeedback(true, _localizer.T("PortalTestPassed"), verification.VerifiedConfig),
                PortalVerificationStatus.CredentialMissing => new PortalTestFeedback(false, _localizer.T("PortalValidationFieldsRequired")),
                PortalVerificationStatus.WifiNotConnected => new PortalTestFeedback(false, string.Format(_localizer.T("ManualWifiFailed"), DisplaySsid(profile.Ssid))),
                PortalVerificationStatus.AlreadyOnlineNotVerified => new PortalTestFeedback(false, _localizer.T("PortalTestAlreadyOnlineNotVerified")),
                PortalVerificationStatus.EntryNotFound => new PortalTestFeedback(false, _localizer.T("PortalDetectNotNeeded")),
                PortalVerificationStatus.RouteChanged => new PortalTestFeedback(false, _localizer.T("PortalTestRouteChanged")),
                _ => new PortalTestFeedback(false, verification.Detail ?? _localizer.T("ActionCancelled"))
            };
            return verification.Verified;
        });

        return outcome ?? new PortalTestFeedback(false, _localizer.T("ActionCancelled"));
    }
}
