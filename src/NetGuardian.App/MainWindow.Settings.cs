using System;
using System.Linq;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Models;
using NetGuardian.Core.Settings;

namespace NetGuardian.App;

public partial class MainWindow
{
    private bool _syncingPreferences;
    private AppSettings? _policyFormSnapshot;

    private void SaveDraft(AppSettings draft)
    {
        _store.Save(draft);
        PublishSavedSettings(draft);
    }

    private void SaveWifiDraft(AppSettings draft)
    {
        try { _store.Save(draft); }
        catch (SettingsConflictException ex)
        {
            if (_store.TryLoadPrimary(out var latest)) PublishSavedSettings(latest);
            throw new System.IO.IOException(_localizer.T("SettingsConflict"), ex);
        }
    }

    private void PublishSavedSettings(AppSettings saved, bool acceptWifiModes = false, bool policyConflict = false)
    {
        var oldPolicy = _settings.Policy;
        var restartChanged = _settings.EnableComputerRestart != saved.EnableComputerRestart
            || _settings.DeviceFailureMinutesBeforeRestart != saved.DeviceFailureMinutesBeforeRestart;
        var oldAlerts = _settings.Notifications;
        var oldTheme = _settings.Theme;
        var oldLanguage = _settings.Language;
        var oldHome = _settings.HomeViewMode;
        var oldTargets = _settings.CustomDiagnosticTargets;
        var oldWatched = _settings.WatchedRemoteApps;
        _settings.Profiles = _profiles.ToList();
        _settings.AcceptSavedSnapshot(saved, acceptWifiModes);
        if (!_profiles.SequenceEqual(_settings.Profiles))
        {
            var selected = ProfileGrid.SelectedItem as WifiProfile;
            _profiles.Clear();
            foreach (var row in _settings.Profiles) _profiles.Add(row);
            if (selected is not null && _profiles.Contains(selected)) ProfileGrid.SelectedItem = selected;
        }
        var policyChanged = !ReferenceEquals(oldPolicy, _settings.Policy);
        _policyFeedback?.SyncPublishedPolicy(_policyFormSnapshot, policyChanged || restartChanged, policyConflict, ApplyPolicyToUi);
        if (policyChanged)
        {
            UpdatePauseRecoveryBannerUi();
            _engine.UpdateSchedule();
        }
        if (!ReferenceEquals(oldAlerts, _settings.Notifications)) UpdateOperationsSupportUi();
        if (!ReferenceEquals(oldTargets, _settings.CustomDiagnosticTargets))
            MultiTargetView.SetCustomTargets(_settings.CustomDiagnosticTargets);
        if (!ReferenceEquals(oldWatched, _settings.WatchedRemoteApps))
            UnattendedHealthView.SetWatchedRemoteApps(_settings.WatchedRemoteApps);
        if (oldTheme != _settings.Theme) App.ApplyConfiguredTheme(_settings.Theme);
        if (oldLanguage != _settings.Language)
        {
            _localizer.SetLanguage(_settings.Language);
            ApplyLanguage();
        }
        if (oldHome != _settings.HomeViewMode) HomeViewPresentation.Apply(this, _settings.HomeViewMode, _localizer);
        ApplyPreferencesToUi();
        _updateSettingsControls?.Sync(_settings);
        ProfileGrid.Items.Refresh();
        UpdateWifiSelectionUi();
    }

    // 控件先产生编辑意图，必须等磁盘提交后再向监控及其他页面发布。
    private bool TrySaveEdit(Action<AppSettings> edit) => TrySaveDraft(_settings.CreateSnapshot(_profiles), edit);

    private bool TrySaveDraft(AppSettings draft, Action<AppSettings> edit) =>
        SettingsEditTransaction.TryCommit(_store, draft, edit, saved => PublishSavedSettings(saved), ShowSettingsFailure);

    private void ReportSettingsFailure(Exception error, bool policyEdit = false)
    {
        var reloaded = false;
        if (_store.DesktopState is DesktopSettingsState.Local or DesktopSettingsState.Shared &&
            error is SettingsConflictException && _store.TryLoadPrimary(out var latest))
        {
            PublishSavedSettings(latest, policyConflict: policyEdit);
            reloaded = true;
        }
        ShowSettingsFailureMessage(policyEdit && reloaded ? "PolicyConflictReloaded" : SettingsFailureKey(error));
    }

    private string SettingsFailureKey(Exception error) => GuardianHandoff.SaveBlock(_store.DesktopState)
        ?? (error is SettingsConflictException ? "SettingsConflict" : "SettingsWriteFailed");

    private void ShowSettingsFailure(Exception error) => ShowSettingsFailureMessage(SettingsFailureKey(error));

    private void ShowSettingsFailureMessage(string key)
    {
        var message = _localizer.T(key);
        Log(message, UiLogLevel.Warning);
        ShowFeedback(_localizer.T("ActionFailedTitle"), message, FeedbackSeverity.Warning);
    }

    private void ApplyPreferencesToUi()
    {
        _syncingPreferences = true;
        try
        {
            StartMonitoringOnLaunchCheckBox.IsChecked = _settings.StartMonitoringOnLaunch;
            StartMinimizedToTrayCheckBox.IsChecked = _settings.StartMinimizedToTray;
            IpInfoAutoQueryCheckBox.IsChecked = _settings.AutoQueryPublicIpOnOpen;
            MultiTargetView.SetAutoRun(_settings.AutoRunMultiTargetOnOpen);
            AutoScanWifiMenuItem.IsChecked = _settings.AutoScanWifiOnOpen;
            SelectComboByTag(LanguageComboBox, _settings.Language);
            SelectComboByTag(ThemeComboBox, _settings.Theme);
            SelectComboByTag(CloseBehaviorComboBox, _settings.CloseBehavior);
        }
        finally { _syncingPreferences = false; }
    }

    private bool TryEditProfiles(Action<AppSettings> edit)
    {
        if (!TrySaveEdit(draft =>
        {
            edit(draft);
            for (var i = 0; i < draft.Profiles.Count; i++) draft.Profiles[i].Priority = i + 1;
        })) return false;
        _wifiEditVersion++;
        ProfileGrid.Items.Refresh();
        UpdateEmptyStates();
        RefreshNearbyPriorityMarkers();
        UpdateWifiSelectionUi();
        return true;
    }

    private void MoveProfile(WifiProfile profile, int destination)
    {
        var from = _profiles.IndexOf(profile);
        if (from < 0 || destination < 0 || destination >= _profiles.Count || from == destination) return;
        if (TryEditProfiles(draft =>
        {
            var moved = draft.Profiles[from];
            draft.Profiles.RemoveAt(from);
            draft.Profiles.Insert(destination, moved);
        })) ProfileGrid.SelectedItem = profile;
    }
}
