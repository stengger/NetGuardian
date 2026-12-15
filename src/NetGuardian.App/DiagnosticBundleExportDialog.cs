using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Logging;
using Button = Wpf.Ui.Controls.Button;

namespace NetGuardian.App;

public sealed class DiagnosticBundleExportDialog : FluentDialogWindow
{
    private readonly RadioButton _detailed;

    public DiagnosticExportMode SelectedMode =>
        _detailed.IsChecked == true ? DiagnosticExportMode.Detailed : DiagnosticExportMode.Privacy;

    public DiagnosticBundleExportDialog(Localizer localizer)
    {
        Title = localizer.T("DiagnosticModeTitle");
        var panel = new StackPanel();
        var privacy = new RadioButton { Content = localizer.T("DiagnosticPrivacyRecommended"), IsChecked = true };
        _detailed = new RadioButton { Content = localizer.T("DiagnosticDetailed") };
        privacy.SetResourceReference(ForegroundProperty, "TextFillColorPrimaryBrush");
        _detailed.SetResourceReference(ForegroundProperty, "TextFillColorPrimaryBrush");
        panel.Children.Add(privacy);
        panel.Children.Add(Hint("DiagnosticPrivacyHint"));
        panel.Children.Add(_detailed);
        panel.Children.Add(Hint("DiagnosticDetailedHint"));
        var warning = Hint("DiagnosticDetailedWarning");
        warning.Name = "DetailedWarning";
        warning.SetResourceReference(TextBlock.ForegroundProperty, "StatusWarningBrush");
        warning.SetBinding(VisibilityProperty, new Binding(nameof(RadioButton.IsChecked))
        {
            Source = _detailed, Converter = new BooleanToVisibilityConverter()
        });
        panel.Children.Add(warning);
        var common = Hint("DiagnosticCommonHint");
        common.Margin = new Thickness(0);
        common.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        panel.Children.Add(common);
        Body.Content = panel;

        var next = new Button { Content = localizer.T("Continue"), IsDefault = true };
        next.SetResourceReference(StyleProperty, "PrimaryButtonStyle");
        next.SetResourceReference(MarginProperty, "SpacingInlineGap");
        next.Click += (_, _) => DialogResult = true;
        var cancel = new Button { Content = localizer.T("CancelButtonText"), IsCancel = true };
        cancel.Click += (_, _) => DialogResult = false;
        Actions.Children.Add(next);
        Actions.Children.Add(cancel);
        ContentRendered += (_, _) => privacy.Focus();

        TextBlock Hint(string key)
        {
            var text = new TextBlock { Text = localizer.T(key), TextWrapping = TextWrapping.Wrap };
            text.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
            text.SetResourceReference(MarginProperty, "SpacingFieldGap");
            return text;
        }
    }
}
