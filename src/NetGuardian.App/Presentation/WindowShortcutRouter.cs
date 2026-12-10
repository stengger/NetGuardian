using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace NetGuardian.App.Presentation;

internal static class WindowShortcutRouter
{
    private static readonly string[] Pages =
    ["StatusPanel", "WifiPanel", "ToolsPanel", "OptimizationPanel", "ConfigurationWorkspace", "PolicyPanel", "ReportsWorkspace"];

    internal static bool Handle(Window window, Key key, ModifierKeys modifiers, object? input,
        Action refresh, Action<string> navigate)
    {
        // 精确匹配修饰键，保留 AltGr、粘贴和控件自身的编辑组合键。
        if (modifiers == ModifierKeys.None && key == Key.F5)
        {
            if (input is TextBox { AcceptsReturn: true } or RichTextBox) return false;
            var check = (Button)window.FindName("CheckNowButton");
            if (!check.IsVisible || !check.IsEnabled) return false;
            refresh();
            return true;
        }
        if (modifiers != ModifierKeys.Control) return false;
        var index = key >= Key.D1 && key <= Key.D7 ? key - Key.D1
            : key >= Key.NumPad1 && key <= Key.NumPad7 ? key - Key.NumPad1 : -1;
        if (index >= 0) { navigate(Pages[index]); return true; }
        if (key == Key.OemComma) { navigate("SettingsPanel"); return true; }
        if (key != Key.F) return false;
        var search = ((FrameworkElement)window.FindName("WifiPanel")).IsVisible
            ? (TextBox)window.FindName("NearbySearchTextBox")
            : ((FrameworkElement)window.FindName("LogsReportTab")).IsVisible
                ? (TextBox)window.FindName("LogSearchTextBox") : null;
        if (search is null || !search.IsVisible || !search.IsEnabled) return false;
        search.Focus();
        search.SelectAll();
        return true;
    }
}
