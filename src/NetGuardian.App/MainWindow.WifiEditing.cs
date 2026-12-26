using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Models;
using NetGuardian.Core.Portal;
using NetGuardian.Core.Wifi;
using WifiDialogResult = Wpf.Ui.Controls.MessageBoxResult;

namespace NetGuardian.App;

public partial class MainWindow
{
    private readonly ISavedWifiEditor _savedWifiEditor = new NativeWifiScanner();
    private int _wifiEditVersion;

    private async void ProfileEnabledToggle_Changed(object sender, DataTransferEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: WifiProfile profile }) return;
        var requested = profile.TakeRequestedMode();
        if (!IsLoaded) return;
        await ChangeWifiModeAsync(profile, requested);
    }

    private async void ResolveWifiMode_Click(object sender, RoutedEventArgs e)
    {
        if (_isNetworkActionRunning || sender is not FrameworkElement { DataContext: WifiProfile profile }) return;
        var result = DialogPresentation.Show(this, _localizer.T("WifiRecoveryParticipation"),
            string.Format(_localizer.T("ResolveWifiMode"), DisplaySsid(profile.Ssid),
                _localizer.T(profile.ParticipatesInRecovery ? "Enabled" : "Disabled"),
                _localizer.T(profile.WindowsAutoConnect == true ? "Enabled" : "Disabled")),
            _localizer.T("WifiManualOnly"), _localizer.T("Cancel"), _localizer.T("WifiAllowAuto"), defaultCancel: true);
        if (result is WifiDialogResult.Primary or WifiDialogResult.Secondary)
            await ChangeWifiModeAsync(profile, result == WifiDialogResult.Secondary);
    }

    private async Task ChangeWifiModeAsync(WifiProfile profile, bool automatic)
    {
        await RunUiActionAsync(() => RunExclusiveNetworkActionAsync(async token =>
        {
            if (!_profiles.Contains(profile)) return false;
            _wifiEditVersion++;
            await WifiProfileEditTransaction.SetModeAsync(_savedWifiEditor, profile, automatic,
                () => SaveDraft(_settings.CreateSnapshot(_profiles)), token);
            ShowFeedback(_localizer.T(automatic ? "WifiAllowAuto" : "WifiManualOnly"), DisplaySsid(profile.Ssid), FeedbackSeverity.Success);
            return true;
        }));
        if (_resourcesCleaned) return;
        ProfileGrid.Items.Refresh();
        UpdateWifiSelectionUi();
        RefreshWifiWorkspaceSummary();
    }

    private async void ForgetWifi_Click(object sender, RoutedEventArgs e)
    {
        if (_isNetworkActionRunning || ProfileGrid.SelectedItem is not WifiProfile { CredentialSaved: true } profile) return;
        var name = profile.ConnectionProfileName;
        var ssid = profile.Ssid;
        var result = DialogPresentation.Show(this, _localizer.T("ForgetWifi"),
            string.Format(_localizer.T("ForgetWifiConfirm"), DisplaySsid(ssid), name),
            _localizer.T("ForgetWifi"), _localizer.T("Cancel"), dangerous: true, defaultCancel: true);
        if (result != WifiDialogResult.Primary) return;
        await RunUiActionAsync(() => RunExclusiveNetworkActionAsync(async token =>
        {
            if (profile.ConnectionProfileName != name || profile.Ssid != ssid) return false;
            _wifiEditVersion++;
            await WifiProfileEditTransaction.ForgetAsync(_savedWifiEditor, _profiles, profile, () =>
            {
                var draft = _settings.CreateSnapshot(_profiles);
                for (var i = 0; i < draft.Profiles.Count; i++) draft.Profiles[i].Priority = i + 1;
                SaveDraft(draft);
            }, token);
            if (profile.PortalAuth?.CredentialId is { Length: > 0 } id)
                PortalSettingsTransaction.DeleteIfUnreferenced(_store.Path, _portalCredentials, id);
            ShowFeedback(_localizer.T("WifiForgotten"), DisplaySsid(ssid), FeedbackSeverity.Success);
            return true;
        }));
        if (_resourcesCleaned) return;
        RefreshNearbyPriorityMarkers();
        UpdateEmptyStates();
        UpdateWifiSelectionUi();
        RefreshWifiWorkspaceSummary();
    }
}
