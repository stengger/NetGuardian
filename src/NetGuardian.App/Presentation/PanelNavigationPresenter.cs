using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using NetGuardian.Core.Localization;

namespace NetGuardian.App.Presentation;

internal static class PanelNavigationPresenter
{
    private static readonly (string Name, string Title, string? Subtitle)[] Pages =
    [
        ("StatusPanel", "Status", "HomeWorkspaceHint"), ("WifiPanel", "Wifi", null),
        ("ToolsPanel", "DiagnosticsWorkspace", "DiagnosticsWorkspaceHint"),
        ("OptimizationPanel", "OptimizationWorkspace", "OptimizationWorkspaceHint"),
        ("ConfigurationWorkspace", "ConfigurationWorkspace", "ConfigurationWorkspaceHint"),
        ("PolicyPanel", "RecoveryWorkspace", "RecoveryWorkspaceHint"),
        ("ReportsWorkspace", "ReportsWorkspace", null), ("SettingsPanel", "Settings", null)
    ];

    private static readonly IReadOnlyDictionary<string, string> Actions = new Dictionary<string, string>
    {
        ["WifiPanel"] = "WifiPageActions",
        ["AdapterConfigTab"] = "NetworkPageActions", ["DnsConfigTab"] = "DnsPageActions"
    };

    public static void Show(Window window, string? tag, Localizer localizer)
    {
        var tools = (TabControl)window.FindName("ToolsTabControl");
        var config = (TabControl)window.FindName("ConfigurationTabs");
        var reports = (TabControl)window.FindName("ReportsTabs");
        string? reportTab = null;
        switch (tag)
        {
            case "IncidentPanel": case "IncidentsReportTab":
                reportTab = "IncidentsReportTab";
                tag = "ReportsWorkspace";
                break;
            case "LogPanel": case "LogsReportTab":
                reportTab = "LogsReportTab";
                tag = "ReportsWorkspace";
                break;
            case "ReportToolsTab": case "DiagnosticReportTab":
                reportTab = "DiagnosticReportTab";
                tag = "ReportsWorkspace";
                break;
            case "QualityPanel": case "QualityToolsTab": case "SpeedToolsTab": case "WebsiteToolsTab": case "IpInfoToolsTab":
            case "MultiTargetToolsTab": case "UnattendedHealthToolsTab": case "PeerToolsTab":
                tools.SelectedItem = window.FindName(tag == "QualityPanel" ? "QualityToolsTab" : tag);
                tag = "ToolsPanel";
                break;
            case "NetworkPanel": case "DnsPanel": case "HostsConfigTab": case "ConfigDiffTab":
                config.SelectedItem = window.FindName(tag switch
                {
                    "NetworkPanel" => "AdapterConfigTab",
                    "DnsPanel" => "DnsConfigTab",
                    "HostsConfigTab" => "HostsConfigTab",
                    _ => "ConfigDiffTab"
                });
                tag = "ConfigurationWorkspace";
                break;
        }
        var target = Pages.FirstOrDefault(page => page.Name == tag);
        if (target.Name is null) target = Pages[0];
        // 先同步一级导航，再定位旧入口对应的标签，避免导航事件覆盖深层链接。
        ((PanelNavigationView)window.FindName("RootNavigation")).SelectPanel(target.Name);
        if (reportTab is not null) reports.SelectedItem = window.FindName(reportTab);
        foreach (var page in Pages)
            ((UIElement)window.FindName(page.Name)).Visibility = page.Name == target.Name ? Visibility.Visible : Visibility.Collapsed;

        var context = target.Name switch
        {
            "ToolsPanel" => (tools.SelectedItem as TabItem)?.Name ?? "QualityToolsTab",
            "ConfigurationWorkspace" => (config.SelectedItem as TabItem)?.Name ?? "AdapterConfigTab",
            _ => target.Name
        };
        Actions.TryGetValue(context, out var selectedAction);
        foreach (var action in Actions.Values)
            ((UIElement)window.FindName(action)).Visibility = action == selectedAction ? Visibility.Visible : Visibility.Collapsed;
        var bar = (FrameworkElement)window.FindName("PageActionBar");
        var inline = selectedAction is "NetworkPageActions" or "DnsPageActions";
        Grid.SetRow(bar, inline ? 0 : 1);
        Grid.SetColumn(bar, inline ? 1 : 0);
        Grid.SetColumnSpan(bar, inline ? 1 : 2);
        bar.Visibility = selectedAction is null ? Visibility.Collapsed : Visibility.Visible;
        if (window.FindName("AdapterTargetSelectorHost") is UIElement adapterSelector)
        {
            adapterSelector.Visibility = target.Name == "ConfigurationWorkspace"
                && context is "AdapterConfigTab" or "DnsConfigTab"
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
        ((UIElement)window.FindName("HomeMonitorActions")).Visibility = target.Name == "StatusPanel" ? Visibility.Visible : Visibility.Collapsed;
        ((TextBlock)window.FindName("PageTitleText")).Text = localizer.T(target.Title);
        var subtitle = (TextBlock)window.FindName("PageSubtitleText");
        var hint = context switch
        {
            "SpeedToolsTab" => "SpeedToolsHint",
            "WebsiteToolsTab" => "WebsiteToolsHint",
            "IpInfoToolsTab" => "IpInfoToolsHint",
            "MultiTargetToolsTab" => "MultiTargetToolsHint",
            "UnattendedHealthToolsTab" => "UnattendedHealthToolsHint",
            "PeerToolsTab" => "PeerToolsHint",
            _ => target.Subtitle
        };
        subtitle.Text = hint is null ? "" : localizer.T(hint);
        subtitle.Visibility = hint is null ? Visibility.Collapsed : Visibility.Visible;
        if (target.Name == "WifiPanel") WifiWorkspaceLayout.SetLabels(window, localizer);
        ResponsiveLayout.ApplyWifi(window);
    }
}
