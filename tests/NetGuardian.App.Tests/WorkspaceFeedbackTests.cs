using System.Windows;
using System.Windows.Controls;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Models;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class WorkspaceFeedbackTests
{
    [Theory]
    [InlineData(1178, 758, "zh-CN")]
    [InlineData(1500, 900, "en-US")]
    [InlineData(960, 500, "zh-CN")]
    public void 折叠只保留完整标题且另一列表占满宽度(int width, int height, string language)
    {
        DesktopFixture.Run(window =>
        {
            window.MinWidth = 960; window.MinHeight = 500;
            WifiWorkspaceLayoutTests.Populate(window);
            var labels = new Localizer();
            labels.SetLanguage(language);
            DesktopFixture.SetLabels(window, labels);
            ((TextBlock)window.FindName("PriorityListTitle")).Text = labels.T("NearbyPriorityList");
            ((Button)window.FindName("EditSelectedPortalButton")).Content = labels.T("SetPortalAuth");
            ((TextBlock)window.FindName("CurrentWifiSelectionText")).Text = labels.T("NoWifiSelected");
            ((TextBlock)window.FindName("WifiRecoverySummaryText")).Text = string.Format(labels.T("WifiRecoverySummary"), 54, 57, 8);
            var nearby = (Expander)window.FindName("NearbyNetworksExpander");
            var priority = (Expander)window.FindName("PriorityNetworksExpander");
            var region = (Grid)window.FindName("WifiListsGrid");
            DesktopFixture.Layout(window, width, height);
            foreach (var (a, b) in new[] { (false, false), (false, true), (true, false), (true, true) })
            {
                nearby.IsExpanded = a; priority.IsExpanded = b;
                window.UpdateLayout();
                DesktopFixture.Save(window, $"fold-{width}-{a}-{b}.png");
                Assert.Equal(b, ((Button)window.FindName("EditSelectedPortalButton")).IsVisible);
                foreach (var (prefix, open) in new[] { ("Nearby", a), ("Priority", b) })
                {
                    var card = (Border)window.FindName(prefix + "NetworksCard");
                    if (!a || !b) Assert.InRange(card.ActualWidth, region.ActualWidth - 1, region.ActualWidth + 1);
                    if (!open) Assert.InRange(card.ActualHeight, 32, 60);
                    var title = (TextBlock)window.FindName(prefix == "Nearby" ? "NearbyNetworksTitle" : "PriorityListTitle");
                    Assert.True(title.IsVisible && title.ActualWidth > 0 && title.ActualWidth >= title.DesiredSize.Width - 1);
                }
                if (!a && b)
                {
                    var text = (TextBlock)window.FindName("CurrentWifiSelectionText");
                    var probe = new TextBlock { Text = text.Text, FontSize = text.FontSize, FontFamily = text.FontFamily };
                    probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    Assert.True(text.ActualWidth + 1 >= probe.DesiredSize.Width);
                }
            }
        });
    }

    [Fact]
    public void 未选择已保存网络时不重复显示认证引导()
    {
        Assert.Empty(SelectedPortalPresentation.Status(null, new Localizer()));
    }

    [Fact]
    public void 侧栏流量在面板重新挂载期间也不会重叠()
    {
        DesktopFixture.Run(window =>
        {
            var host = (GroupBox)window.FindName("SidebarTrafficHost");
            var full = (Border)window.FindName("SidebarSpeedCard");
            var compact = (Border)window.FindName("SidebarSpeedCompact");
            ((TextBlock)window.FindName("SidebarCompactUploadText")).Text = "2.9Mi";
            compact.Style = new Style(typeof(Border));
            window.UpdateLayout();
            Assert.False(compact.IsVisible);
            var grid = host.Content;
            host.Content = null;
            window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
            Assert.False(full.Visibility == Visibility.Visible && compact.Visibility == Visibility.Visible);
            host.Content = grid;
            DesktopFixture.Layout(window, 1178, 758);
            Assert.True(full.IsVisible && !compact.IsVisible);
            ((PanelNavigationView)window.FindName("RootNavigation")).IsPaneOpen = false;
            window.UpdateLayout();
            Assert.True(!full.IsVisible && compact.IsVisible);
        });
    }

    [Fact]
    public void 未检查时居中引导与页首操作同步且没有空指标和表头()
    {
        DesktopFixture.Run(window =>
        {
            var labels = new Localizer();
            DesktopFixture.SetLabels(window, labels);
            DesktopFixture.ShowPage(window, "QualityPanel");
            var run = (Button)window.FindName("QualityRunButton");
            run.Content = labels.T("RunQualityCheck");
            ((TextBlock)window.FindName("QualityStateText")).Text = labels.T("NotChecked");
            var status = ApplyQuality(window, new QualityCheckSession(), labels);
            Assert.Equal(labels.T("QualityCheckStartHint"), status.Text);
            Assert.DoesNotContain(labels.T("NotChecked"), status.Text);
            DesktopFixture.Layout(window, 1178, 758);
            Assert.True(run.IsVisible && run.Focusable && run.ActualHeight >= 32);
            var guide = (Button)window.FindName("QualityEmptyAction");
            Assert.True(guide.IsVisible && guide.Focusable);
            Assert.Equal(run.Content, guide.Content);
            Assert.False(status.IsVisible);
            Assert.False(((TextBlock)window.FindName("QualityStateText")).IsVisible);
            var title = (TextBlock)window.FindName("QualityInitialTitle");
            Assert.Equal(labels.T("NotChecked"), title.Text);
            Assert.True(title.IsVisible);
            Assert.Equal(System.Windows.Automation.AutomationLiveSetting.Polite, System.Windows.Automation.AutomationProperties.GetLiveSetting(title));
            Assert.False(((Button)window.FindName("QualityCancelButton")).IsVisible);
            DesktopFixture.Save(window, "quality-idle.png");
            AssertNoQualityResults(window);
        });
    }

    private static TextBlock ApplyQuality(Window window, QualityCheckSession session, Localizer labels)
    {
        var status = (TextBlock)window.FindName("QualityStatusText");
        QualityCheckPresentation.Apply(session, labels, (FrameworkElement)window.FindName("QualityReportSummary"),
            (TextBlock)window.FindName("QualityEmptyText"), status);
        return status;
    }

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    public void 预览后取消或失败显示状态与结果区且不沿用空报告提示(string language)
    {
        DesktopFixture.Run(window =>
        {
            DesktopFixture.ShowPage(window, "QualityPanel");
            var labels = new Localizer();
            labels.SetLanguage(language);
            var session = new QualityCheckSession();
            session.Preview(new ConnectivityReport(), ConnectivityReportOrigin.Background);
            var status = ApplyQuality(window, session, labels);
            DesktopFixture.Layout(window, 1178, 758);
            Assert.True(((DataGrid)window.FindName("QualityProbeGrid")).IsVisible);
            Assert.True(((TextBlock)window.FindName("QualityEmptyText")).IsVisible);
            var id = session.Begin();
            session.RequestCancel();
            ApplyQuality(window, session, labels);
            window.UpdateLayout();
            Assert.Empty(status.Text);
            AssertQualityInProgressOrStopped(window);
            session.Cancel(id);
            ApplyQuality(window, session, labels);
            window.UpdateLayout();
            Assert.Equal(labels.T("QualityCheckCancelledHint"), status.Text);
            AssertQualityInProgressOrStopped(window);
            session.Fail(session.Begin(), "设备不可用");
            ApplyQuality(window, session, labels);
            window.UpdateLayout();
            Assert.Equal(labels.T("QualityCheckFailedHint") + " 设备不可用", status.Text);
            AssertQualityInProgressOrStopped(window);
            Assert.True(((Button)window.FindName("QualityRunButton")).IsVisible);
        });
    }

    private static void AssertQualityInProgressOrStopped(Window window)
    {
        foreach (var name in new[] { "QualityStateText", "QualityReportSummary", "QualityProbeGrid" })
            Assert.True(((FrameworkElement)window.FindName(name)).IsVisible, name);
        Assert.False(((TextBlock)window.FindName("QualityEmptyText")).IsVisible);
        Assert.False(((Border)window.FindName("QualityInitialState")).IsVisible);
    }

    private static void AssertNoQualityResults(Window window)
    {
        foreach (var name in new[] { "QualityPassedText", "QualityScopeText", "QualityProbeGrid", "QualityEmptyText",
                     "QualityGatewayValue", "QualityDnsValue", "QualityHttpsValue" })
            Assert.False(((FrameworkElement)window.FindName(name)).IsVisible, name);
    }

    [Fact]
    public void 检测时只显示一次进度说明并保留取消入口()
    {
        DesktopFixture.Run(window =>
        {
            DesktopFixture.ShowPage(window, "QualityPanel");
            var labels = new Localizer();
            ((TextBlock)window.FindName("QualityStateText")).Text = labels.T("Checking");
            var session = new QualityCheckSession();
            session.Begin();
            Assert.Equal(labels.T("QualityCheckRunning"), ApplyQuality(window, session, labels).Text);
            ((Button)window.FindName("QualityRunButton")).IsEnabled = false;
            ((Button)window.FindName("QualityCancelButton")).Content = labels.T("Cancel");
            ((Button)window.FindName("QualityCancelButton")).Visibility = Visibility.Visible;
            var progress = (ProgressBar)window.FindName("QualityActivityBar");
            progress.Visibility = Visibility.Visible;
            DesktopFixture.Layout(window, 1178, 758);
            DesktopFixture.Save(window, "checking.png");
            AssertQualityInProgressOrStopped(window);
            Assert.False(((Button)window.FindName("QualityRunButton")).IsVisible);
            foreach (var name in new[] { "QualityStateText", "QualityStatusText", "QualityCancelButton" })
                Assert.True(((FrameworkElement)window.FindName(name)).IsVisible, name);
            progress.Visibility = Visibility.Collapsed;
            window.UpdateLayout();
            AssertQualityInProgressOrStopped(window);
            DesktopFixture.ShowQualityReport(window);
            window.UpdateLayout();
            Assert.True(((Button)window.FindName("QualityRunButton")).IsVisible);
            Assert.True(((DataGrid)window.FindName("QualityProbeGrid")).IsVisible);
        });
    }
}
