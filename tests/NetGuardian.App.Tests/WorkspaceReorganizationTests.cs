using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Models;
using NetGuardian.Core.Runtime;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class WorkspaceReorganizationTests
{
    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    public void 新工作区文案均有当前语言资源且不显示裸键(string language)
    {
        var text = new Localizer(); text.SetLanguage(language);
        foreach (var key in new[] { "ReportsWorkspace", "IncidentsReportTab", "DiagnosticReportTab", "GuardStatusTitle",
            "RemoteAlertsTitle", "RevertPolicy", "StopMonitor", "SetPortalAuth", "EditPortalAuth" })
        {
            Assert.NotEqual(key, text.T(key));
            Assert.False(string.IsNullOrWhiteSpace(text.T(key)));
            if (language == "en-US") Assert.DoesNotMatch("[\\u4e00-\\u9fff]", text.T(key));
        }
    }

    [Theory]
    [InlineData("zh-CN", 1180, 760)]
    [InlineData("en-US", 960, 500)]
    public void 诊断七标签和报告三标签保留独立命令且设置仅含偏好(string language, double width, double height)
    {
        DesktopFixture.Run(window =>
        {
            window.MinWidth = 960; window.MinHeight = 500;
            var text = new Localizer(); text.SetLanguage(language);
            UiAuditCaptureTests.PopulateLabels(window, text);
            Assert.Equal(new[] { "QualityToolsTab", "SpeedToolsTab", "WebsiteToolsTab", "IpInfoToolsTab", "MultiTargetToolsTab", "UnattendedHealthToolsTab", "PeerToolsTab" },
                ((TabControl)window.FindName("ToolsTabControl")).Items.Cast<TabItem>().Select(t => t.Name));
            Assert.Equal(new[] { "IncidentsReportTab", "LogsReportTab", "DiagnosticReportTab" },
                ((TabControl)window.FindName("ReportsTabs")).Items.Cast<TabItem>().Select(t => t.Name));
            foreach (var removed in new[] { "QuickToolsTab", "ToolsPageActions", "QualityOpenSettingsButton", "ProbeGrid", "HeaderStatusPill", "StartMonitorButton", "StopButton", "IncidentBackButton", "LogBackButton" })
                Assert.Null(window.FindName(removed));
            foreach (var (route, action) in new[] { ("QualityPanel", "QualityRunButton"), ("LogPanel", "ExportLogsButton"), ("ReportToolsTab", "ExportDiagnosticBundleButton") })
            {
                PanelNavigationPresenter.Show(window, route, text);
                DesktopFixture.Layout(window, width, height);
                var control = (FrameworkElement)window.FindName(action);
                Assert.True(control.IsVisible && control.Focusable);
                var bounds = control.TransformToAncestor(window).TransformBounds(new Rect(control.RenderSize));
                Assert.True(bounds.Top > Bounds(window, "PageTitleText").Bottom && bounds.Bottom <= height && bounds.Right <= width, $"{action}: {bounds}");
                Assert.False(((FrameworkElement)window.FindName("PageActionBar")).IsVisible);
                DesktopFixture.Save(window, $"batch1-{route}-{language}-{width}.png");
            }
            PanelNavigationPresenter.Show(window, "SettingsPanel", text);
            DesktopFixture.Layout(window, width, height);
            foreach (var name in new[] { "AppearanceSettingsCard", "StartupSettingsCard", "UpdateCard" })
                Assert.True(((FrameworkElement)window.FindName(name)).IsVisible);
            foreach (var name in new[] { "ScheduledStartupCheckBox", "RemoteAlertsCard", "ExportDiagnosticBundleButton" })
                Assert.False(((FrameworkElement)window.FindName(name)).IsVisible);
            Assert.Single(DesktopFixture.Descendants(window).OfType<TextBlock>(), t => t.Name == "HeaderStateText");
            Assert.Contains((DependencyObject)window.FindName("HeaderStateText"), DesktopFixture.Descendants((FrameworkElement)window.FindName("RootNavigation")));
        });
    }

    [Theory]
    [InlineData("IncidentPanel", "IncidentsReportTab")]
    [InlineData("LogPanel", "LogsReportTab")]
    [InlineData("ReportToolsTab", "DiagnosticReportTab")]
    [InlineData("DiagnosticReportTab", "DiagnosticReportTab")]
    public void 兼容路由同步报告标签和侧栏且切换语言保留位置(string route, string expected)
    {
        DesktopFixture.Run(window =>
        {
            var text = new Localizer();
            var navigation = (PanelNavigationView)window.FindName("RootNavigation");
            navigation.SelectionChanged += (_, _) => PanelNavigationPresenter.Show(window, (navigation.SelectedItem as PanelNavigationItem)?.Tag as string, text);
            foreach (var language in new[] { "zh-CN", "en-US" })
            {
                text.SetLanguage(language);
                PanelNavigationPresenter.Show(window, route, text);
                window.UpdateLayout();
                Assert.Equal("ReportsWorkspace", Assert.IsType<PanelNavigationItem>(navigation.SelectedItem).Tag);
                Assert.Equal(expected, ((TabItem)((TabControl)window.FindName("ReportsTabs")).SelectedItem).Name);
                Assert.Equal(text.T("ReportsWorkspace"), ((TextBlock)window.FindName("PageTitleText")).Text);
                PanelNavigationPresenter.Show(window, "ReportsWorkspace", text);
                Assert.Equal(expected, ((TabItem)((TabControl)window.FindName("ReportsTabs")).SelectedItem).Name);
                Assert.False(((FrameworkElement)window.FindName("StatusPanel")).IsVisible);
                Assert.False(((FrameworkElement)window.FindName("ToolsPanel")).IsVisible);
            }
        });
    }

    [Theory]
    [InlineData("zh-CN", 1180, 760)]
    [InlineData("en-US", 960, 500)]
    public void 策略保存撤销和未保存提示固定在底部且滚动后仍可操作(string language, double width, double height)
    {
        DesktopFixture.Run(window =>
        {
            window.MinWidth = 960; window.MinHeight = 500;
            var text = new Localizer(); text.SetLanguage(language);
            UiAuditCaptureTests.PopulateLabels(window, text);
            PanelNavigationPresenter.Show(window, "PolicyPanel", text);
            DesktopFixture.Layout(window, width, height);
            var panel = (Border)window.FindName("PolicyPanel");
            var saveBar = (FrameworkElement)window.FindName("PolicySaveBar");
            var scroll = DesktopFixture.Descendants(panel).OfType<ScrollViewer>().First();
            Assert.DoesNotContain(saveBar, DesktopFixture.Descendants(scroll));
            Assert.True(((FrameworkElement)window.FindName("ScheduledStartupCheckBox")).IsVisible);
            Assert.Contains((DependencyObject)window.FindName("ScheduledStartupCheckBox"), DesktopFixture.Descendants((FrameworkElement)window.FindName("GuardStatusCard")));
            DesktopFixture.Save(window, $"batch1-policy-{language}-{width}.png");
            var top = Bounds(window, "PolicySaveBar");
            scroll.ScrollToEnd(); window.UpdateLayout();
            Assert.Equal(top, Bounds(window, "PolicySaveBar"));
            foreach (var name in new[] { "SavePolicyButton", "RevertPolicyButton", "PolicyStatusText" })
            {
                var bounds = Bounds(window, name);
                Assert.True(bounds.Top >= top.Top && bounds.Bottom <= height && bounds.Right <= width, $"{name}: {bounds}");
            }
            var field = (TextBox)window.FindName("DnsProbeHostsTextBox");
            var baseline = field.Text;
            var revert = (Button)window.FindName("RevertPolicyButton");
            var feedback = new PolicyEditFeedback(panel, (TextBlock)window.FindName("PolicyStatusText"), text, () => field.Text, revert);
            Assert.False(revert.IsEnabled);
            field.Text = "edited.example";
            Assert.True(feedback.IsDirty && revert.IsEnabled);
            Assert.Equal(text.T("PolicyUnsavedHint"), ((TextBlock)window.FindName("PolicyStatusText")).Text);
            revert.Click += (_, _) => feedback.Revert(() => field.Text = baseline);
            var peer = UIElementAutomationPeer.CreatePeerForElement(revert)!;
            ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
            window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
            Assert.Equal(baseline, field.Text);
            Assert.False(feedback.IsDirty || revert.IsEnabled);
            DesktopFixture.Save(window, $"batch1-policy-reverted-{language}-{width}.png");
            field.Text = "saved.example";
            feedback.MarkSaved("saved");
            Assert.False(feedback.IsDirty || revert.IsEnabled);
            field.Text = "edited-again.example";
            feedback.Revert(() => field.Text = "saved.example");
            Assert.Equal("saved.example", field.Text);
            Assert.False(feedback.IsDirty);
        });
    }

    [Theory]
    [InlineData(false, false, false, false, true)]
    [InlineData(true, false, false, false, true)]
    [InlineData(false, true, false, false, false)]
    [InlineData(true, true, false, false, true)]
    [InlineData(false, false, true, false, true)]
    [InlineData(false, false, false, true, false)]
    public void 单个监控按钮使用现有前后台监控可用性并支持辅助技术(bool monitoring, bool checking, bool background, bool manual, bool enabled)
    {
        DesktopFixture.Run(window =>
        {
            var now = DateTimeOffset.UtcNow;
            var state = background ? new GuardianStatus(1, now, now, "Monitoring", false, null, 0, null, 30) : null;
            var text = new Localizer();
            foreach (var language in new[] { "zh-CN", "en-US" })
            {
                text.SetLanguage(language);
                var view = MonitorStatusPresentation.Create(monitoring, checking, state, now, text, manual);
                var button = (Button)window.FindName("MonitorToggleButton");
                view.ApplyToggle(button, monitoring, text);
                Assert.Equal(enabled, button.IsEnabled);
                Assert.True(button.Focusable);
                Assert.Equal(text.T(background ? "ManageBackground" : monitoring ? "StopMonitor" : "StartMonitor"), button.Content);
                Assert.Equal(background, button.Tag);
                Assert.Equal(view.Hint, button.ToolTip);
                var peer = UIElementAutomationPeer.CreatePeerForElement(button)!;
                Assert.IsAssignableFrom<IInvokeProvider>(peer.GetPattern(PatternInterface.Invoke));
            }
        });
    }

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    public void 自动认证入口可见且配置状态使用当前语言(string language)
    {
        DesktopFixture.Run(window =>
        {
            var text = new Localizer(); text.SetLanguage(language);
            PanelNavigationPresenter.Show(window, "WifiPanel", text);
            DesktopFixture.Layout(window, 1180, 760);
            var button = (Button)window.FindName("EditSelectedPortalButton");
            button.BringIntoView(); window.UpdateLayout();
            Assert.True(button.IsVisible && button.Focusable);
            var original = (MenuItem)window.FindName("ConfigurePortalAuthMenuItem");
            original.IsEnabled = false; window.UpdateLayout();
            Assert.False(button.IsEnabled);
            var profile = new WifiProfile { Ssid = "Campus" };
            Assert.Contains(text.T("PortalStatusUnconfigured"), SelectedPortalPresentation.Status(profile, text));
            profile.PortalAuth = new() { Paused = true, PauseReason = "expired" };
            Assert.Contains("expired", SelectedPortalPresentation.Status(profile, text));
            Assert.Contains(text.T("PortalStatusLabel"), SelectedPortalPresentation.Status(profile, text));
        });
    }

    private static Rect Bounds(Window window, string name)
    {
        var element = (FrameworkElement)window.FindName(name);
        return element.TransformToAncestor(window).TransformBounds(new Rect(element.RenderSize));
    }
}
