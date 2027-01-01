using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation.Peers;
using System.Windows.Media;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Models;
using NetGuardian.Core.Wifi;
using NetGuardian.App.Presentation;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class SmallWorkAreaTests
{
    [Theory]
    [InlineData(1180, 760, "zh-CN", false)]
    [InlineData(1180, 760, "en-US", true)]
    [InlineData(960, 500, "zh-CN", true)]
    [InlineData(960, 500, "en-US", false)]
    public void 无线操作反馈和列表归属于一致的页面内容表面(double width, double height, string language, bool light)
    {
        DesktopFixture.Run(window =>
        {
            window.MinWidth = 960; window.MinHeight = 500;
            DesktopFixture.ShowPage(window, "WifiPanel");
            ApplyWifiLabels(window, language);
            DesktopFixture.Layout(window, width, height);
            var page = (FrameworkElement)window.FindName("WifiPanel");
            var action = (FrameworkElement)window.FindName("ScanButton");
            var actionBar = (FrameworkElement)window.FindName("PageActionBar");
            Assert.Equal(Visibility.Visible, actionBar.Visibility);
            Assert.Same(actionBar, FindAncestor(action, actionBar));
            var surface = Assert.IsType<Border>(page);
            var reference = (Border)window.FindName("DnsPanel");
            Assert.Equal(Colors.Transparent, ((SolidColorBrush)surface.Background).Color);
            Assert.Equal(new Thickness(0), surface.Padding);
            foreach (var name in new[] { "NearbyNetworksCard", "PriorityNetworksCard" })
            {
                var card = (Border)window.FindName(name);
                Assert.Equal(((SolidColorBrush)reference.Background).Color, ((SolidColorBrush)card.Background).Color);
                Assert.Same(window.FindResource("SectionBorderStyle"), card.Style);
            }
            foreach (var name in new[] { "WifiSelectionBar", "NearbyNetworksCard", "PriorityNetworksCard" })
            {
                var child = (FrameworkElement)window.FindName(name);
                var content = (FrameworkElement)((ScrollViewer)window.FindName("WifiContentScrollViewer")).Content;
                var bounds = child.TransformToAncestor(content).TransformBounds(new Rect(child.RenderSize));
                Assert.True(bounds.Left >= 0 && bounds.Right <= content.ActualWidth + 1
                    && bounds.Top >= 0 && bounds.Bottom <= content.ActualHeight + 1,
                    $"{name} 没有完整归属内容表面：{bounds}；表面={surface.RenderSize}");
            }
            DesktopFixture.Save(window, $"wifi-page-surface-{width}-{language}-{light}.png");
        }, light ? Wpf.Ui.Appearance.ApplicationTheme.Light : Wpf.Ui.Appearance.ApplicationTheme.Dark);
    }

    private static DependencyObject? FindAncestor(DependencyObject child, DependencyObject ancestor)
    {
        for (var current = VisualTreeHelper.GetParent(child); current is not null; current = VisualTreeHelper.GetParent(current))
            if (ReferenceEquals(current, ancestor)) return current;
        return null;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 侧栏展开和收起时只显示对应流量样式(bool expanded)
    {
        DesktopFixture.Run(window =>
        {
            ((NetGuardian.App.Presentation.PanelNavigationView)window.FindName("RootNavigation")).IsPaneOpen = expanded;
            window.UpdateLayout();
            Assert.Equal(expanded ? Visibility.Visible : Visibility.Collapsed, ((FrameworkElement)window.FindName("SidebarSpeedCard")).Visibility);
            Assert.Equal(expanded ? Visibility.Collapsed : Visibility.Visible, ((FrameworkElement)window.FindName("SidebarSpeedCompact")).Visibility);
        });
    }

    [Theory]
    [InlineData(Wpf.Ui.Appearance.ApplicationTheme.Light, "en-US")]
    [InlineData(Wpf.Ui.Appearance.ApplicationTheme.Dark, "zh-CN")]
    public void 短窗全部入口和设置同时可见且恢复高度还原流量卡(Wpf.Ui.Appearance.ApplicationTheme theme, string language)
    {
        DesktopFixture.Run(window =>
        {
            window.MinWidth = 960;
            window.MinHeight = 500;
            var text = new Localizer();
            text.SetLanguage(language);
            UiAuditCaptureTests.PopulateLabels(window, text);
            PanelNavigationPresenter.Show(window, "PolicyPanel", text);
            var nav = (PanelNavigationView)window.FindName("RootNavigation");
            foreach (var direction in new[] { "Upload", "Download" })
            {
                ((TextBlock)window.FindName($"Sidebar{direction}SpeedText")).Text = "999.9";
                ((TextBlock)window.FindName($"Sidebar{direction}UnitText")).Text = "MiB/s";
            }
            ((TextBlock)window.FindName("SidebarCompactUploadText")).Text = "999Mi";
            ((TextBlock)window.FindName("SidebarCompactDownloadText")).Text = "999Mi";
            ((TextBlock)window.FindName("ShortUpload")).Text = "↑ 999.9 MiB/s";
            ((TextBlock)window.FindName("ShortDownload")).Text = "↓ 999.9 MiB/s";
            ((Button)window.FindName("PauseRecoveryButton")).Content = text.T("PauseRecoveryOneHourButton");
            ((TextBlock)window.FindName("PauseRecoveryStatusText")).Text = text.T("PauseRecoveryStatusNone");
            foreach (var expanded in new[] { true, false })
            {
                nav.IsPaneOpen = expanded;
                DesktopFixture.Layout(window, 960, 500);
                UiTransitionWait.Settle(window);
                DesktopFixture.Save(window, $"short-{theme}-{expanded}.png");
                var traffic = (FrameworkElement)window.FindName(expanded ? "ShortTraffic" : "SidebarSpeedCompact");
                Assert.True(traffic.IsVisible);
                var top = traffic.TranslatePoint(new Point(), window).Y;
                foreach (var item in nav.MenuItems.OfType<PanelNavigationItem>())
                {
                    var y = item.TranslatePoint(new Point(), window).Y;
                    Assert.InRange(y, 72, top - item.ActualHeight + 1);
                }
                Assert.True(((FrameworkElement)window.FindName("SettingsNavButton")).IsVisible);
            }
            nav.IsPaneOpen = true;
            DesktopFixture.Layout(window, 1180, 760);
            UiTransitionWait.Settle(window);
            Assert.True(((FrameworkElement)window.FindName("SidebarSpeedCard")).IsVisible);
            Assert.False(((FrameworkElement)window.FindName("ShortTraffic")).IsVisible);
        }, theme);
    }

    [Fact]
    public void 短窗口的流量区不覆盖滚动后的导航项()
    {
        DesktopFixture.Run(window =>
        {
            window.MinWidth = 960; window.MinHeight = 500;
            ((TextBlock)window.FindName("SidebarSpeedTitle")).Text = "本机接口流量合计";
            ((TextBlock)window.FindName("SidebarSpeedScopeText")).Text = "活动接口合计，非互联网测速";
            DesktopFixture.Layout(window, 960, 500);
            var item = (FrameworkElement)window.FindName("WifiNavButton");
            item.BringIntoView(); window.UpdateLayout();
            var card = (FrameworkElement)window.FindName("ShortTraffic");
            Assert.True(card.IsVisible);
            Assert.False(((FrameworkElement)window.FindName("SidebarSpeedCard")).IsVisible);
            var itemBounds = item.TransformToAncestor(window).TransformBounds(new Rect(item.RenderSize));
            var cardBounds = card.TransformToAncestor(window).TransformBounds(new Rect(card.RenderSize));
            Assert.False(itemBounds.IntersectsWith(cardBounds), $"导航 {itemBounds} 与流量 {cardBounds} 重叠");
            Assert.True(itemBounds.Top >= 32 && itemBounds.Bottom <= 500);
            var navigation = (FrameworkElement)window.FindName("RootNavigation");
            var peer = UIElementAutomationPeer.CreatePeerForElement(navigation)!;
            Assert.Single(peer.GetChildren()!, child => child.GetAutomationControlType() == AutomationControlType.Group
                && child.GetName() == "本机接口流量合计");
            var children = peer.GetChildren()!;
            Assert.True(children.FindIndex(child => child.GetName() == "本机接口流量合计")
                < children.FindIndex(child => child.GetName() == "设置"));
            DesktopFixture.Save(window, "small-workarea-sidebar.png");
        });
    }

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    public void 短窗口无线列表至少可以显示一个完整结果行(string language)
    {
        DesktopFixture.Run(window =>
        {
            window.MinWidth = 960; window.MinHeight = 500;
            DesktopFixture.ShowPage(window, "WifiPanel");
            ApplyWifiLabels(window, language);
            ((DataGrid)window.FindName("NearbyGrid")).ItemsSource = new[] { new WifiNetwork("完整的长网络名称-5GHz", 85, "WPA2-PSK", "AES", true, true) };
            ((DataGrid)window.FindName("ProfileGrid")).ItemsSource = new[] { new WifiProfile { Ssid = "完整的长网络名称-5GHz", Priority = 1, Enabled = true } };
            DesktopFixture.Layout(window, 960, 500);
            var layout = string.Join("；", new[] { "PageActionBar", "WifiPageActions", "WifiPanel", "CurrentWifiCard",
                "WifiSelectionBar", "WifiScanStatusPanel", "WifiListsGrid", "NearbyNetworksCard", "NearbyGrid", "ProfileGrid" }
                .Select(name =>
                {
                    var element = (FrameworkElement)window.FindName(name);
                    var bounds = element.TransformToAncestor(window).TransformBounds(new Rect(element.RenderSize));
                    return $"{name}={bounds}，期望尺寸={element.DesiredSize}";
                }));
            DesktopFixture.Save(window, $"small-workarea-wifi-with-data-{language}.png");
            foreach (var name in new[] { "NearbyGrid", "ProfileGrid" })
            {
                var row = (DataGridRow)((DataGrid)window.FindName(name)).ItemContainerGenerator.ContainerFromIndex(0);
                Assert.True(row.ActualHeight >= 38);
                var grid = (DataGrid)window.FindName(name);
                Assert.True(grid.ActualHeight >= grid.ColumnHeaderHeight + row.ActualHeight, $"{name} 未完整测量表头和首行：{layout}");
                var scroll = DesktopFixture.Descendants(grid).OfType<ScrollViewer>().Single(viewer => viewer.Name == "DG_ScrollViewer");
                var viewport = DesktopFixture.Descendants(scroll).OfType<ScrollContentPresenter>().First();
                var rowBounds = row.TransformToAncestor(viewport).TransformBounds(new Rect(row.RenderSize));
                Assert.True(rowBounds.Top >= 0 && rowBounds.Bottom <= viewport.ActualHeight,
                    $"{name} 第一行未完整处于结果视口：{rowBounds}；视口高={viewport.ActualHeight}");
                Assert.Equal(0, scroll.ScrollableWidth);
                foreach (var column in grid.Columns.Where(column => column.Visibility == Visibility.Visible))
                {
                    var cell = column.GetCellContent(row);
                    var cellBounds = cell.TransformToAncestor(grid).TransformBounds(new Rect(cell.RenderSize));
                    Assert.True(cellBounds.Left >= 0 && cellBounds.Right <= grid.ActualWidth,
                        $"{name} 可见列超出结果视口：{cellBounds}");
                }
                scroll.ScrollToLeftEnd(); window.UpdateLayout();
            }
            DesktopFixture.Save(window, $"small-workarea-wifi-with-data-{language}.png");
        });
    }

    private static void ApplyWifiLabels(Window window, string language)
    {
        var localizer = new Localizer(); localizer.SetLanguage(language);
        UiAuditCaptureTests.PopulateLabels(window, localizer);
        ((CredentialStatusConverter)window.Resources["CredentialStatusConverter"]).Localizer = localizer;
        ((TextBlock)window.FindName("WifiRecoverySummaryText")).Text = string.Format(localizer.T("WifiRecoverySummary"), 0, 1, "—");
        Assert.Equal(localizer.T("WifiMore"), ((Button)window.FindName("WifiMoreButton")).Content);
        foreach (var (name, key) in new[] { ("PageTitleText", "Wifi"), ("NearbyNetworksTitle", "NearbyNetworks"),
            ("PriorityListTitle", "PriorityList"), ("CurrentWifiSelectionText", "SelectWifiFirst"),
            ("DragHintText", "DoubleClickWifiHint"), ("WifiScanStatusText", "NoNearbyWifiRows") })
            ((TextBlock)window.FindName(name)).Text = localizer.T(key);
        foreach (var (name, key) in new[] { ("NearbySsidColumn", "Ssid"), ("NearbySignalColumn", "Signal"),
            ("NearbySecurityColumn", "Security"), ("NearbyPriorityColumn", "PriorityState"), ("ProfileSsidColumn", "Ssid"),
            ("ProfilePriorityColumn", "Priority"), ("ProfileCredentialColumn", "CredentialSaved"),
            ("ProfileEnabledColumn", "WifiRecoveryParticipation"), ("ProfileFailuresColumn", "Failures") })
            ((DataGridColumn)window.FindName(name)).Header = localizer.T(key);
        var current = CurrentWifiPresentation.Create(new WifiConnectionInfo(true, true, "Test-WiFi-5G",
            SignalPercent: 90, Authentication: "WPA2-Personal", Encryption: "CCMP", Ipv4: "192.0.2.89"), localizer);
        ((TextBlock)window.FindName("CurrentWifiTitle")).Text = localizer.T("WifiCurrentConnection");
        ((TextBlock)window.FindName("CurrentWifiNameText")).Text = current.Name;
        ((TextBlock)window.FindName("CurrentWifiDetailsText")).Text = current.Details;
    }

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    public void 短窗口无线操作完整可见且低频入口保留在更多菜单(string language)
    {
        DesktopFixture.Run(window =>
        {
            window.MinWidth = 960; window.MinHeight = 500;
            DesktopFixture.ShowPage(window, "WifiPanel");
            ApplyWifiLabels(window, language);
            DesktopFixture.Layout(window, 960, 500);
            var actions = Assert.IsType<ScrollViewer>(window.FindName("WifiPageActions"));
            Assert.Equal(0, actions.ScrollableWidth);
            var more = (Button)window.FindName("WifiMoreButton");
            Assert.True(more.IsVisible);
            Assert.Null(window.FindName("AddSelectedButton"));
            Assert.Equal(8, more.ContextMenu.Items.OfType<MenuItem>().Count());
            Assert.True(more.ContextMenu.Items.OfType<MenuItem>().Last().IsCheckable);
            actions.ScrollToRightEnd(); window.UpdateLayout();
            var connect = (FrameworkElement)window.FindName("ConnectButton");
            var bounds = connect.TransformToAncestor(actions).TransformBounds(new Rect(connect.RenderSize));
            Assert.True(bounds.Left >= 0 && bounds.Right <= actions.ViewportWidth && bounds.Height >= 28,
                $"连接按钮无法完整滚动到操作栏视口：{bounds}；视口宽={actions.ViewportWidth}");
            DesktopFixture.Layout(window, 1180, 760);
            Assert.Equal(ScrollBarVisibility.Disabled, actions.HorizontalScrollBarVisibility);
            Assert.Equal(0, actions.HorizontalOffset);
        });
    }

    [Fact]
    public void 导航滚动的异步状态在所属调度线程完成()
    {
        DesktopFixture.Run(window =>
        {
            window.MinWidth = 960; window.MinHeight = 320;
            ((TextBlock)window.FindName("SidebarSpeedTitle")).Text = "本机接口流量合计";
            ((TextBlock)window.FindName("SidebarSpeedScopeText")).Text = "活动接口合计，非互联网测速";
            DesktopFixture.Layout(window, 960, 320);
            var navigation = (FrameworkElement)window.FindName("RootNavigation");
            var scroll = DesktopFixture.Descendants(navigation).OfType<Wpf.Ui.Controls.DynamicScrollViewer>()
                .First(viewer => viewer.ScrollableHeight > 40);
            scroll.ScrollToEnd(); window.UpdateLayout();
            Assert.True(scroll.IsScrollingVertically);
            var frame = new System.Windows.Threading.DispatcherFrame();
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(scroll.Timeout + 200) };
            timer.Tick += (_, _) => frame.Continue = false;
            timer.Start();
            try { System.Windows.Threading.Dispatcher.PushFrame(frame); }
            finally { timer.Stop(); }
            Assert.False(scroll.IsScrollingVertically);
        });
    }

    [Theory]
    [InlineData("PolicyPanel", "SavePolicyButton")]
    [InlineData("WifiPanel", "ScanButton")]
    [InlineData("DnsPanel", "DnsApplyButton")]
    [InlineData("NetworkPanel", "AdapterRenewDhcpButton")]
    public void 小工作区内容诊断(string page, string actionName)
    {
        DesktopFixture.Run(window =>
        {
            // 仅隔离内容布局；生产窗口最小尺寸尚未适配此工作区。
            window.MinWidth = 960; window.MinHeight = 500;
            void 检查可达(string name)
            {
                var action = (FrameworkElement)window.FindName(name);
                Assert.True(action.IsVisible);
                action.BringIntoView(); window.UpdateLayout();
                var bounds = action.TransformToAncestor(window).TransformBounds(new Rect(action.RenderSize));
                Assert.True(bounds.Left >= 0 && bounds.Right <= 960 && bounds.Top >= 0 && bounds.Bottom <= 500,
                    $"{page}/{name} 超出工作区：{bounds}");
                Assert.True(action.ActualHeight >= 28);
            }
            DesktopFixture.ShowPage(window, "StatusPanel");
            DesktopFixture.Layout(window, 960, 500);
            foreach (var name in new[] { "CheckNowButton", "MonitorToggleButton" }) 检查可达(name);
            DesktopFixture.ShowPage(window, page);
            DesktopFixture.Layout(window, 960, 500);
            Assert.False(((FrameworkElement)window.FindName("HomeMonitorActions")).IsVisible);
            检查可达(actionName);
            DesktopFixture.Save(window, $"small-workarea-{page}.png");
        });
    }
}
