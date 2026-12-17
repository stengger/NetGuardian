using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using NetGuardian.App.Presentation;
using NetGuardian.App.Views;
using NetGuardian.Core.Localization;
using Button = Wpf.Ui.Controls.Button;

namespace NetGuardian.App;

internal sealed class ReleaseNotesDialog : FluentDialogWindow
{
    public ReleaseNotesDialog(Localizer localizer, Version version, string? notes)
    {
        Language = XmlLanguage.GetLanguage(localizer.Language);
        Title = string.Format(localizer.T("UpdateReleaseNotesTitle"), version);
        Width = 600;
        MinWidth = 480;
        MaxWidth = 660;

        var viewer = new ReleaseNotesView
        {
            Markdown = string.IsNullOrWhiteSpace(notes) ? localizer.T("UpdateReleaseNotesFallback") : notes,
            IsInlineMode = false,
            MaxHeight = 420
        };
        var container = new Border
        {
            Child = viewer,
            Padding = new Thickness(12, 10, 8, 10)
        };
        container.SetResourceReference(Border.BackgroundProperty, "SurfaceCardBrush");
        container.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        container.SetResourceReference(Border.BorderThicknessProperty, "StrokeControlThickness");
        container.SetResourceReference(Border.CornerRadiusProperty, "CornerCard");
        Body.Content = container;

        var close = new Button { Content = localizer.T("UpdateReleaseNotesDismiss"), IsDefault = true, IsCancel = true };
        close.SetResourceReference(StyleProperty, "PrimaryButtonStyle");
        close.Click += (_, _) => Close();
        Actions.Children.Add(close);
    }
}
