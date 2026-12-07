using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Localization;
using Button = Wpf.Ui.Controls.Button;

namespace NetGuardian.App;

internal sealed class ReleaseNotesDialog : FluentDialogWindow
{
    public ReleaseNotesDialog(Localizer localizer, Version version, string? notes)
    {
        Language = XmlLanguage.GetLanguage(localizer.Language);
        Title = string.Format(localizer.T("UpdateReleaseNotesTitle"), version);
        var text = new TextBox
        {
            Text = string.IsNullOrWhiteSpace(notes) ? localizer.T("UpdateReleaseNotesFallback") : notes,
            TextWrapping = TextWrapping.Wrap,
            IsReadOnly = true,
            AcceptsReturn = true,
            MaxHeight = 400,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        text.SetResourceReference(StyleProperty, "DialogTextBoxStyle");
        Body.Content = text;

        var close = new Button { Content = localizer.T("UpdateReleaseNotesDismiss"), IsDefault = true, IsCancel = true };
        close.SetResourceReference(StyleProperty, "PrimaryButtonStyle");
        close.Click += (_, _) => Close();
        Actions.Children.Add(close);
    }
}
