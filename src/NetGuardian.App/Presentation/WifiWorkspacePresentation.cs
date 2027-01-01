using System.Windows;
using System.Windows.Controls;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Monitoring;

namespace NetGuardian.App.Presentation;

// 复用原有按钮的可用性，只切换外观，不决定扫描或连接动作。
internal static class WifiWorkspacePresentation
{
    internal static FluentConfirmationDialog CreateConfirmation(Window owner, Localizer labels, string? currentSsid,
        string targetSsid, string? replacing)
    {
        var key = string.IsNullOrWhiteSpace(currentSsid) ? "WifiNoPreviousConfirm"
            : RecoveryPlanner.SsidEquals(currentSsid, targetSsid) ? "WifiReconnectConfirm" : "WifiCredentialRemoteConfirmMessage";
        var message = string.Format(labels.T(key), targetSsid, currentSsid);
        if (replacing is not null)
            message = string.Format(labels.T("WifiRenameConfirm"), replacing, targetSsid) + "\n\n" + message;
        return DialogPresentation.Create(owner, labels.T("WifiCredentialRemoteConfirmTitle"), message,
            labels.T(replacing is null ? "WifiVerifySave" : "WifiConfirmReplace"), labels.T("Cancel"), defaultCancel: true);
    }

    internal static FluentConfirmationDialog CreateHelp(Window owner, Localizer text, bool selection)
    {
        var target = (TextBlock)owner.FindName("WifiActionTarget");
        var unselected = selection && target.Visibility != Visibility.Visible;
        var title = unselected ? text.T("WifiSelectionTitle")
            : selection ? target.Text : ((TextBlock)owner.FindName("PriorityListTitle")).Text;
        var message = unselected ? text.T("SelectWifiFirst")
            : ((TextBlock)owner.FindName(selection ? "CurrentWifiSelectionText" : "DragHintText")).Text;
        return new(owner, title, message, text.T("Close"), null, null, false, false);
    }

    internal static void DisplayTarget(FrameworkElement root, Localizer labels, string? name, bool nearby)
    {
        var target = (TextBlock)root.FindName("WifiActionTarget");
        target.Text = name is null ? labels.T("NoWifiSelected")
            : string.Format(labels.T(nearby ? "WifiTargetNearby" : "WifiTargetSaved"), name);
        target.Visibility = name is null ? Visibility.Collapsed : Visibility.Visible;
        ((TextBlock)root.FindName("WifiMenuTarget")).Text = target.Text;
    }

    internal static void ShowOperation(FrameworkElement root, string message, string? action, string brush)
    {
        var panel = (DockPanel)root.FindName("WifiOperationPanel");
        var text = (TextBlock)root.FindName("WifiOperationText");
        var button = (Button)root.FindName("WifiOperationButton");
        text.Text = message;
        ((ScrollViewer)root.FindName("WifiOperationScroll")).ScrollToTop();
        text.SetResourceReference(TextBlock.ForegroundProperty, brush);
        button.Content = action;
        button.Visibility = action is null ? Visibility.Collapsed : Visibility.Visible;
        panel.Visibility = Visibility.Visible;
    }

    public static void ApplyActions(FrameworkElement root, bool isNetworkActionRunning)
    {
        var connect = (Button)root.FindName("ConnectButton");
        var scan = (Button)root.FindName("ScanButton");
        var scanning = ((Button)root.FindName("WifiScanCancelButton")).Visibility == Visibility.Visible;
        var connectPrimary = !scanning && (connect.IsEnabled || isNetworkActionRunning);
        scan.Style = (Style)root.FindResource(connectPrimary ? "ToolbarFixedButtonStyle" : "WifiToolbarPrimaryButtonStyle");
        connect.Style = (Style)root.FindResource(connectPrimary ? "WifiToolbarPrimaryButtonStyle" : "ToolbarFixedButtonStyle");
    }

    internal static void ApplyDisabledReasons(FrameworkElement root, Localizer localizer, bool busy, int profileIndex, string? nearbySsid)
    {
        Set("ScanButton", ((Button)root.FindName("ScanButton")).IsEnabled ? "ScanTip" : "Scanning");
        var add = (FrameworkElement)root.FindName("AddSelectedMenuItem");
        Set("AddSelectedMenuItem", busy ? "ManualNetworkRunning" : add.IsEnabled ? "AddSelectedTip" : "SelectNearbyWifiFirst");
        if (!busy && !add.IsEnabled && nearbySsid is not null)
            add.ToolTip = string.Format(localizer.T("WifiProfileExists"), nearbySsid);
        var setPassword = (FrameworkElement)root.FindName("SetPasswordMenuItem");
        Set("SetPasswordMenuItem", busy ? "ManualNetworkRunning" : setPassword.IsEnabled ? "SetPasswordTip" : "SelectProfileFirst");
        Set("RemoveButton", busy ? "ManualNetworkRunning" : profileIndex < 0 ? "SelectProfileFirst" : "RemoveWifiTip");
        Set("MoveUpButton", busy ? "ManualNetworkRunning" : profileIndex < 0 ? "SelectProfileFirst" : profileIndex == 0 ? "AlreadyFirstProfile" : "MoveUpTip");
        Set("MoveDownButton", busy ? "ManualNetworkRunning" : profileIndex < 0 ? "SelectProfileFirst"
            : !((Button)root.FindName("MoveDownButton")).IsEnabled ? "AlreadyLastProfile" : "MoveDownTip");
        void Set(string name, string key)
        {
            var control = (FrameworkElement)root.FindName(name);
            control.ToolTip = localizer.T(key);
            ToolTipService.SetShowOnDisabled(control, true);
            System.Windows.Automation.AutomationProperties.SetHelpText(control, control.ToolTip.ToString());
        }
    }

    public static void ApplyScanStatus(FrameworkElement root, string lastScan, string status, bool failed)
    {
        var caption = (TextBlock)root.FindName("WifiLastScanText");
        caption.Text = lastScan;
        caption.ToolTip = $"{lastScan}\n{status}";
        var state = (Button)root.FindName("WifiScanStateButton");
        state.Visibility = failed ? Visibility.Visible : Visibility.Collapsed;
        state.ToolTip = status;
        System.Windows.Automation.AutomationProperties.SetName(state, status);
    }
}
