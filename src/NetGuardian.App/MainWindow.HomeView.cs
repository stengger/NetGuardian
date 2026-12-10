using System.Windows;
using System.Windows.Input;
using NetGuardian.App.Presentation;

namespace NetGuardian.App;

public partial class MainWindow
{
    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Handled) return;
        e.Handled = WindowShortcutRouter.Handle(this, e.Key, Keyboard.Modifiers, Keyboard.FocusedElement,
            () => CheckNow_Click(CheckNowButton, new RoutedEventArgs()), ShowPanelByTag);
    }

    private void ApplyHomeViewLanguage()
    {
        HomeViewPresentation.ApplyLanguage(this, _localizer);
        HomeViewPresentation.Apply(this, _settings.HomeViewMode, _localizer);
        RenderDashboardMetrics(_reportSelection.Report);
        foreach (var (button, number) in new[] { (StatusNavButton, 1), (WifiNavButton, 2), (ToolsNavButton, 3),
            (OptimizationNavButton, 4), (AdapterNavButton, 5), (PolicyNavButton, 6), (ReportsNavButton, 7) })
            System.Windows.Automation.AutomationProperties.SetAcceleratorKey(button, "Ctrl+" + number);
        System.Windows.Automation.AutomationProperties.SetAcceleratorKey(SettingsNavButton, "Ctrl+,");
        System.Windows.Automation.AutomationProperties.SetAcceleratorKey(CheckNowButton, "F5");
        System.Windows.Automation.AutomationProperties.SetAcceleratorKey(NearbySearchTextBox, "Ctrl+F");
        System.Windows.Automation.AutomationProperties.SetAcceleratorKey(LogSearchTextBox, "Ctrl+F");
        HomeViewSwitcher.ToolTip = _localizer.T("ShortcutHelp");
    }
}
