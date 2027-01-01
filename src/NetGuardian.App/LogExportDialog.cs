using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Localization;
using Button = Wpf.Ui.Controls.Button;

namespace NetGuardian.App;

internal sealed class LogExportDialog : FluentDialogWindow
{
    private readonly RadioButton _all = new();
    private readonly CheckBox _crashes = new();
    private readonly CheckBox _legacy = new();

    internal LogExportOptions Options => new(_all.IsChecked == true, _crashes.IsChecked == true,
        _crashes.IsChecked == true && _legacy.IsChecked == true);

    internal LogExportDialog(Localizer localizer)
    {
        Title = localizer.T("ExportLogs");
        var panel = new StackPanel();
        var warning = new TextBlock { Text = localizer.T("LogExportWarning"), TextWrapping = TextWrapping.Wrap };
        warning.SetResourceReference(TextBlock.ForegroundProperty, "StatusWarningBrush");
        warning.SetResourceReference(MarginProperty, "SpacingFieldGap");
        panel.Children.Add(warning);
        var recent = new RadioButton { Content = localizer.T("UiLastSevenDays"), IsChecked = true };
        _all.Content = localizer.T("IncidentAllLogs");
        _crashes.Content = localizer.T("LogExportCrash");
        _legacy.Content = new TextBlock { Text = localizer.T("LogExportLegacy"), TextWrapping = TextWrapping.Wrap };
        _legacy.SetBinding(IsEnabledProperty, new Binding(nameof(CheckBox.IsChecked)) { Source = _crashes });
        foreach (var control in new Control[] { recent, _all, _crashes, _legacy })
        {
            control.SetResourceReference(ForegroundProperty, "TextFillColorPrimaryBrush");
            control.SetResourceReference(MarginProperty, "SpacingFieldGap");
            panel.Children.Add(control);
        }
        Body.Content = panel;

        var next = new Button { IsDefault = true };
        void UpdateScope(object? sender, RoutedEventArgs? args)
        {
            var range = localizer.T(_all.IsChecked == true ? "IncidentAllLogs" : "UiLastSevenDays");
            next.Content = string.Format(localizer.T("LogExportChoose"), range,
                _crashes.IsChecked == true ? localizer.T("LogExportWithCrashes") : "");
        }
        _all.Checked += UpdateScope;
        _all.Unchecked += UpdateScope;
        _crashes.Checked += UpdateScope;
        _crashes.Unchecked += UpdateScope;
        UpdateScope(null, null);
        next.SetResourceReference(StyleProperty, "PrimaryButtonStyle");
        next.SetResourceReference(MarginProperty, "SpacingInlineGap");
        next.Click += (_, _) => DialogResult = true;
        var cancel = new Button { Content = localizer.T("CancelButtonText"), IsCancel = true };
        cancel.Click += (_, _) => DialogResult = false;
        Actions.Children.Add(next);
        Actions.Children.Add(cancel);
        ContentRendered += (_, _) => recent.Focus();
    }
}
