using System.Windows;
using System.Windows.Controls;
using NetGuardian.App.Presentation;
using NetGuardian.App.Views;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Models;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class WorkspaceHierarchyTests
{
    [Theory]
    [InlineData(1178, 758, "zh-CN")]
    [InlineData(960, 500, "zh-CN")]
    [InlineData(960, 500, "en-US")]
    public void 综合报告操作与标签同排且生成时可取消(double width, double height, string language)
    {
        DesktopFixture.Run(window =>
        {
            window.MinWidth = 960; window.MinHeight = 500;
            var text = new Localizer();
            text.SetLanguage(language);
            UiAuditCaptureTests.PopulateLabels(window, text);
            PanelNavigationPresenter.Show(window, "ReportToolsTab", text);
            var tabs = (TabControl)window.FindName("ReportsTabs");
            var run = (Button)window.FindName("ReportRunButton");
            var cancel = (Button)window.FindName("ReportCancelButton");
            var export = (Button)window.FindName("ExportDiagnosticBundleButton");
            run.Content = text.T("RunDiagnosticReport");
            cancel.Content = text.T("Cancel");
            export.Content = text.T("ExportDiagnosticBundleButton");
            foreach (var (name, key) in new[] { ("IncidentsReportTab", "IncidentsReportTab"), ("LogsReportTab", "Log"), ("DiagnosticReportTab", "DiagnosticReportTab") })
                ((TabItem)window.FindName(name)).Header = text.T(key);
            foreach (var key in new[] { "Item", "Result", "Advice" })
                ((DataGridColumn)window.FindName($"Report{key}Column")).Header = text.T(key);
            var status = (TextBlock)window.FindName("ReportStatusText");
            var empty = (TextBlock)window.FindName("ReportEmptyText");
            empty.Text = text.T("NoReportRows");
            foreach (var busy in new[] { false, true })
            {
                status.Text = busy ? text.T("Checking") : string.Empty;
                run.IsEnabled = !busy;
                cancel.Visibility = ((ProgressBar)window.FindName("ReportActivity")).Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
                foreach (var index in new[] { 2, 0, 1, 2 })
                {
                    tabs.SelectedIndex = index;
                    DesktopFixture.Layout(window, width, height);
                    Assert.Equal(index == 2, export.IsVisible);
                    Assert.Equal(index == 2 && busy, cancel.IsVisible);
                    Assert.Equal(index == 2 && !busy, run.IsVisible);
                    if (index != 2) continue;
                    var tab = Bounds(window, "DiagnosticReportTab");
                    var action = Bounds(window, busy ? cancel.Name : run.Name);
                    var bundle = Bounds(window, export.Name);
                    DesktopFixture.Save(window, $"综合报告-{language}-{width}-{busy}.png");
                    Assert.InRange(Math.Abs(tab.Top - Bounds(window, "IncidentsReportTab").Top), 0, 1);
                    Assert.InRange(Math.Abs(action.Top + action.Height / 2 - tab.Top - tab.Height / 2), 0, 1);
                    Assert.InRange(Math.Abs(action.Top - bundle.Top) + Math.Abs(action.Height - bundle.Height), 0, 1);
                    Assert.True(tab.Right < action.Left && action.Right < bundle.Left);
                    Assert.InRange(Math.Abs(bundle.Right - Bounds(window, "ReportsTabs").Right), 0, 1);
                    Assert.Equal(busy, status.IsVisible);
                    Assert.Equal(!busy, empty.IsVisible);
                    Assert.False(((DataGrid)window.FindName("ReportGrid")).IsVisible);
                    if (busy) Assert.InRange(Bounds(window, "ReportStatusText").Top - tab.Bottom, 0, 16);
                }
            }
        });
    }

    [Theory]
    [InlineData(1178, 758, "zh-CN")]
    [InlineData(960, 500, "zh-CN")]
    [InlineData(960, 500, "en-US")]
    public void 全部日志与报告标签同排且仅故障页可见(double width, double height, string language)
    {
        DesktopFixture.Run(window =>
        {
            window.MinWidth = 960; window.MinHeight = 500;
            var text = new Localizer();
            text.SetLanguage(language);
            UiAuditCaptureTests.PopulateLabels(window, text);
            PanelNavigationPresenter.Show(window, "IncidentPanel", text);
            var view = new IncidentTimelineView();
            view.SetLanguage(language == "en-US");
            view.ShowIncidents([]);
            view.ShowObservability(new(7, 0, 0, 100, 0, 0, 0, []), new(30, 0, 0, 100, 0, 0, 0, []), new(0, null, null, null, []));
            ((ContentControl)window.FindName("IncidentViewHost")).Content = view;
            var tabs = (TabControl)window.FindName("ReportsTabs");
            var logs = (Button)window.FindName("IncidentRawLogButton");
            logs.Content = text.T("RawEventLog");
            foreach (var (name, key) in new[] { ("IncidentsReportTab", "IncidentsReportTab"), ("LogsReportTab", "Log"), ("DiagnosticReportTab", "DiagnosticReportTab") })
                ((TabItem)window.FindName(name)).Header = text.T(key);
            foreach (var index in new[] { 0, 1, 2, 0 })
            {
                tabs.SelectedIndex = index;
                DesktopFixture.Layout(window, width, height);
                Assert.Equal(index == 0, logs.IsVisible);
                if (index != 0) continue;
                var first = Bounds(window, "IncidentsReportTab");
                var last = Bounds(window, "DiagnosticReportTab");
                var button = Bounds(window, "IncidentRawLogButton");
                Assert.InRange(Math.Abs(first.Top - last.Top), 0, 1);
                Assert.InRange(Math.Abs(button.Top + button.Height / 2 - first.Top - first.Height / 2), 0, 1);
                Assert.True(button.Left > last.Right && button.Width > 0);
                Assert.InRange(Math.Abs(button.Right - Bounds(window, "ReportsTabs").Right), 0, 1);
                Assert.True(view.IsVisible && view.ActualHeight > 0);
                var guide = (Border)view.FindName("HistoryEmptyState");
                Assert.True(guide.IsVisible && guide.ActualHeight > 0);
                Assert.False(((Grid)view.FindName("HistoryDetails")).IsVisible);
                Assert.Equal(VerticalAlignment.Center, guide.VerticalAlignment);
                Assert.InRange(guide.TranslatePoint(new(), view).Y + guide.ActualHeight, 0, view.ActualHeight + 1);
                Assert.InRange(view.TranslatePoint(new Point(), window).Y - Math.Max(button.Bottom, first.Bottom), 0, 12);
                DesktopFixture.Save(window, $"故障与可用率-{language}-{width}.png");
            }
        });
    }

    [Theory]
    [InlineData(1180, 760, "zh-CN")]
    [InlineData(1040, 660, "en-US")]
    [InlineData(960, 500, "en-US")]
    public void 配置页页签与选网卡同排且常用命令在页首(double width, double height, string language)
    {
        DesktopFixture.Run(window =>
        {
            window.MinWidth = 960; window.MinHeight = 500;
            var text = new Localizer();
            text.SetLanguage(language);
            UiAuditCaptureTests.PopulateLabels(window, text);
            var picker = (ComboBox)window.FindName("AdapterTargetComboBox");
            picker.Items.Add("Ethernet 2");
            picker.SelectedIndex = 0;
            foreach (var (name, key) in new[] { ("AdapterConfigTab", "AdapterOverview"), ("DnsConfigTab", "DnsTools") })
                ((TabItem)window.FindName(name)).Header = text.T(key);
            foreach (var (page, command) in new[] { ("NetworkPanel", "AdapterRefreshButton"), ("DnsPanel", "DnsApplyButton") })
            {
                PanelNavigationPresenter.Show(window, page, text);
                DesktopFixture.Layout(window, width, height);
                var title = Bounds(window, "PageTitleText");
                var action = Bounds(window, command);
                Assert.True(action.Top < title.Bottom && action.Left >= title.Right, $"{page} 标题 {title}，命令 {action}");
                Assert.True(action.Right <= width && action.Left >= 0);
                if (page is "NetworkPanel" or "DnsPanel")
                {
                    var tab = Bounds(window, "DnsConfigTab");
                    var target = Bounds(window, "AdapterTargetComboBox");
                    Assert.True(target.Top < tab.Bottom && tab.Top < target.Bottom && target.Left > tab.Right);
                    Assert.Equal("Ethernet 2", picker.SelectedItem);
                }
            }
        });
    }

    [Theory]
    [InlineData(1180, 760, "zh-CN")]
    [InlineData(1178, 758, "zh-CN")]
    [InlineData(960, 500, "zh-CN")]
    [InlineData(960, 500, "en-US")]
    public void 诊断四页切换时主操作固定在标签栏右端(double width, double height, string language)
    {
        DesktopFixture.Run(window =>
        {
            window.MinWidth = 960; window.MinHeight = 500;
            var text = new Localizer();
            text.SetLanguage(language);
            UiAuditCaptureTests.PopulateLabels(window, text);
            var tabs = (TabControl)window.FindName("ToolsTabControl");
            var speed = (NetGuardian.App.Views.SpeedTestView)window.FindName("SpeedView");
            var quality = (Button)window.FindName("QualityRunButton");
            quality.Content = text.T("QualityCheckAgain");
            DesktopFixture.ShowQualityReport(window);
            foreach (var site in new[] { "Apple", "GitHub", "Google", "YouTube" })
                ((Button)window.FindName("Website" + site + "Button")).Content = site;
            double? tabTop = null;
            foreach (var (tab, primary, cancel) in new[] {
                ("QualityToolsTab", quality, (Button)window.FindName("QualityCancelButton")),
                ("SpeedToolsTab", (Button)speed.FindName("RunButton"), (Button)speed.FindName("CancelButton")),
                ("WebsiteToolsTab", (Button)window.FindName("WebsiteRunButton"), (Button)window.FindName("WebsiteCancelButton")),
                ("IpInfoToolsTab", (Button)window.FindName("IpInfoRefreshButton"), (Button)window.FindName("IpInfoCancelButton")) })
            {
                tabs.SelectedItem = window.FindName(tab);
                PanelNavigationPresenter.Show(window, "ToolsPanel", text);
                foreach (var busy in new[] { false, true })
                {
                    cancel.Content = text.T("Cancel");
                    cancel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
                    if (primary == quality)
                    {
                        ((ProgressBar)window.FindName("QualityActivityBar")).Visibility = cancel.Visibility;
                        ((TextBlock)window.FindName("QualityStateText")).Text = text.T(busy ? "Checking" : "Healthy");
                    }
                    if (tab == "SpeedToolsTab" && busy)
                    {
                        var session = new NetGuardian.Core.Network.SpeedTestSession();
                        session.Begin();
                        speed.Update(session, text, TimeSpan.Zero, cancelling: true);
                    }
                    DesktopFixture.Layout(window, width, height);
                    DesktopFixture.Save(window, $"诊断-{tab}-{language}-{width}-{busy}.png");
                    var action = busy && primary == quality ? cancel : primary;
                    Assert.True(action.IsVisible && action.ActualHeight > 0);
                    Assert.Equal(busy, cancel.IsVisible);
                    Assert.Equal(primary == quality && !busy, quality.IsVisible);
                    var first = Bounds(window, "QualityToolsTab");
                    var last = Bounds(window, "PeerToolsTab");
                    var button = action.TransformToAncestor(window).TransformBounds(new Rect(action.RenderSize));
                    tabTop ??= first.Top;
                    Assert.InRange(Math.Abs(first.Top - tabTop.Value), 0, 1);
                    Assert.InRange(Math.Abs(last.Top - first.Top), 0, 1);
                    Assert.InRange(Math.Abs(button.Top + button.Height / 2 - first.Top - first.Height / 2), 0, 1);
                    Assert.InRange(Math.Abs(button.Right - Bounds(window, "ToolsTabControl").Right), 0, 1);
                    Assert.True(button.Bottom < height && button.Left > last.Right);
                    if (tab == "WebsiteToolsTab")
                    {
                        var url = Bounds(window, "WebsiteUrlTextBox");
                        Assert.True(url.Width >= 200 && url.Right < Bounds(window, "WebsiteAppleButton").Left);
                        Assert.True(Bounds(window, "WebsiteYouTubeButton").Right <= button.Right + 1);
                    }
                    if (tab == "SpeedToolsTab")
                    {
                        var copy = (Button)speed.FindName("CopyButton");
                        var copyBounds = copy.TransformToAncestor(window).TransformBounds(new Rect(copy.RenderSize));
                        var next = busy ? cancel : primary;
                        Assert.True(copy.IsVisible && copyBounds.Left > last.Right && copyBounds.Right < next.TranslatePoint(new Point(), window).X);
                    }
                    if (busy && cancel != action)
                    {
                        var secondary = cancel.TransformToAncestor(window).TransformBounds(new Rect(cancel.RenderSize));
                        Assert.True(secondary.Left > last.Right && secondary.Right < button.Left);
                    }
                }
            }
        });
    }

    [Fact]
    public void 首页状态和诊断结论优先且无线优先级操作对齐列表右侧()
    {
        DesktopFixture.Run(window =>
        {
            DesktopFixture.ShowPage(window, "StatusPanel");
            DesktopFixture.Layout(window, 1180, 760);
            var monitor = Bounds(window, "MonitorStateLabel");
            var network = Bounds(window, "CurrentNetworkLabel");
            Assert.True(Math.Abs(network.Top - monitor.Top) <= 2 && network.Left > monitor.Left);
            DesktopFixture.ShowPage(window, "QualityPanel");
            DesktopFixture.Layout(window, 1180, 760);
            var scope = (TextBlock)window.FindName("QualityScopeText");
            Assert.False(scope.IsVisible);
            DesktopFixture.ShowQualityReport(window);
            scope.Text = new Localizer().T("QualityCheckScope");
            ((TextBlock)window.FindName("QualityStateText")).Text = new Localizer().T("Healthy");
            DesktopFixture.Layout(window, 1180, 760);
            Assert.True(scope.IsVisible);
            Assert.True(Bounds(window, "QualityStateText").Top < Bounds(window, "QualityScopeText").Top);
            UiAuditCaptureTests.PopulateLabels(window);
            ((PanelNavigationView)window.FindName("RootNavigation")).SelectPanel("WifiPanel");
            DesktopFixture.ShowPage(window, "WifiPanel");
            var networks = new[] { "Studio-5G", "Office Wi-Fi", "Studio Guest" };
            ((DataGrid)window.FindName("NearbyGrid")).ItemsSource = networks.Select((ssid, index) =>
                new WifiNetwork(ssid, 92 - index * 12, "WPA2-Personal", "CCMP", index == 0, true)).ToArray();
            ((DataGrid)window.FindName("ProfileGrid")).ItemsSource = networks.Take(2).Select((ssid, index) =>
                new WifiProfile { Ssid = ssid, Enabled = true, Priority = index + 1 }).ToArray();
            foreach (var (name, value) in new[] { ("CurrentWifiTitle", "当前连接"), ("CurrentWifiNameText", networks[0]),
                ("CurrentWifiDetailsText", "信号 92% · WPA2-Personal · IPv4 192.0.2.18"),
                ("CurrentWifiSelectionText", "已选择 Studio-5G"), ("WifiRecoverySummaryText", "恢复已启用 2/2 · 附近可用 1") })
                ((TextBlock)window.FindName(name)).Text = value;
            ((DataGrid)window.FindName("ProfileGrid")).SelectedIndex = 0;
            DesktopFixture.Layout(window, 1180, 760);
            DesktopFixture.Save(window, "无线管理-示例.png");
            Assert.InRange(Math.Abs(Bounds(window, "RemoveButton").Right - Bounds(window, "WifiPageActions").Right), 0, 2);
            Assert.True(Bounds(window, "ScanButton").Right < Bounds(window, "MoveUpButton").Left);
        });
    }

    [Theory]
    [InlineData(1180, 760, "zh-CN")]
    [InlineData(1040, 660, "en-US")]
    public void 恢复条件在首行且风险说明先于历史记录(double width, double height, string language)
    {
        DesktopFixture.Run(window =>
        {
            var text = new Localizer();
            text.SetLanguage(language);
            UiAuditCaptureTests.PopulateLabels(window, text);
            ((PanelNavigationView)window.FindName("RootNavigation")).SelectPanel("PolicyPanel");
            PanelNavigationPresenter.Show(window, "PolicyPanel", text);
            ((TextBlock)window.FindName("PolicyStatusText")).Text = text.T("PolicySaveHint");
            DesktopFixture.Layout(window, width, height);
            DesktopFixture.Save(window, $"自动恢复-{language}.png");
            var interval = Bounds(window, "IntervalTextBox");
            var failures = Bounds(window, "FailuresTextBox");
            var cooldown = Bounds(window, "CooldownTextBox");
            Assert.InRange(Math.Abs(interval.Top - failures.Top), 0, 1);
            Assert.InRange(Math.Abs(interval.Top - cooldown.Top), 0, 1);
            Assert.True(interval.Right < failures.Left && failures.Right < cooldown.Left);
            var risk = Bounds(window, "HighRiskTipText");
            Assert.True(risk.Bottom < Bounds(window, "RecentRecoveryTitle").Top);
            var riskText = (FrameworkElement)window.FindName("HighRiskTipText");
            riskText.BringIntoView(); window.UpdateLayout();
            Assert.True(Bounds(window, "HighRiskTipText").Bottom <= Bounds(window, "PolicySaveBar").Top);
            Assert.True(Bounds(window, "DnsProbeHostsTextBox").Left < Bounds(window, "HttpsProbeHostsTextBox").Left);
        });
    }

    private static Rect Bounds(Window window, string name)
    {
        var element = (FrameworkElement)window.FindName(name);
        return element.TransformToAncestor(window).TransformBounds(new Rect(element.RenderSize));
    }
}
