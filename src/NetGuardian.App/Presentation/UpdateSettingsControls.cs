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

    public UpdateSettingsControls(ToggleSwitch autoDownload, ToggleSwitch showReleaseNotes, TextBlock description,
        AppSettings settings, Action save)
    {
        _autoDownload = autoDownload;
        _showReleaseNotes = showReleaseNotes;
        _description = description;
        _autoDownload.IsChecked = settings.AutoDownloadUpdates;
        _showReleaseNotes.IsChecked = settings.ShowReleaseNotesAfterUpdate;
        _autoDownload.Checked += (_, _) => SaveAutoDownload();
        _autoDownload.Unchecked += (_, _) => SaveAutoDownload();
        _showReleaseNotes.Checked += (_, _) => SaveShowReleaseNotes();
        _showReleaseNotes.Unchecked += (_, _) => SaveShowReleaseNotes();

        void SaveAutoDownload()
        {
            settings.AutoDownloadUpdates = _autoDownload.IsChecked == true;
            save();
        }

        void SaveShowReleaseNotes()
        {
            settings.ShowReleaseNotesAfterUpdate = _showReleaseNotes.IsChecked == true;
            save();
        }
    }

    public void ApplyLanguage(Localizer localizer)
    {
        _autoDownload.Content = localizer.T("UpdateAutoDownload");
        _showReleaseNotes.Content = localizer.T("UpdateShowReleaseNotes");
        _description.Text = localizer.T("UpdateAutoDownloadDescription");
    }
}
