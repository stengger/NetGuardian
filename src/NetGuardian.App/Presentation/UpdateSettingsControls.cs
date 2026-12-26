using System;
using System.Windows.Controls;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Settings;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;

namespace NetGuardian.App.Presentation;

internal sealed class UpdateSettingsControls
{
    private readonly ToggleSwitch _autoDownload;
    private readonly ToggleSwitch _showReleaseNotes;
    private readonly TextBlock _description;
    private bool _syncing;

    public UpdateSettingsControls(ToggleSwitch autoDownload, ToggleSwitch showReleaseNotes, TextBlock description,
        AppSettings settings, Func<Action<AppSettings>, bool> trySave)
    {
        _autoDownload = autoDownload;
        _showReleaseNotes = showReleaseNotes;
        _description = description;
        Sync(settings);
        _autoDownload.Checked += Save;
        _autoDownload.Unchecked += Save;
        _showReleaseNotes.Checked += Save;
        _showReleaseNotes.Unchecked += Save;

        void Save(object sender, System.Windows.RoutedEventArgs args)
        {
            if (_syncing) return;
            if (!trySave(draft =>
            {
                if (sender == _autoDownload) draft.AutoDownloadUpdates = _autoDownload.IsChecked == true;
                else draft.ShowReleaseNotesAfterUpdate = _showReleaseNotes.IsChecked == true;
            })) Sync(settings);
        }
    }

    public void Sync(AppSettings settings)
    {
        _syncing = true;
        try
        {
            _autoDownload.IsChecked = settings.AutoDownloadUpdates;
            _showReleaseNotes.IsChecked = settings.ShowReleaseNotesAfterUpdate;
        }
        finally { _syncing = false; }
    }

    public void ApplyLanguage(Localizer localizer)
    {
        _autoDownload.Content = localizer.T("UpdateAutoDownload");
        _showReleaseNotes.Content = localizer.T("UpdateShowReleaseNotes");
        _description.Text = localizer.T("UpdateAutoDownloadDescription");
    }
}
