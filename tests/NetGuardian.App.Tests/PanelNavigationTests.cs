using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Runtime.InteropServices;
using System.IO;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Localization;
using Wpf.Ui.Controls;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class PanelNavigationTests
{
    [Fact]
    public void 网络优化在诊断下方并使用独立页面标题()
    {
        DesktopFixture.Run(window =>
        {
            var navigation = (PanelNavigationView)window.FindName("RootNavigation");
            var index = navigation.MenuItems.IndexOf(window.FindName("ToolsNavButton"));
            var item = Assert.IsType<PanelNavigationItem>(navigation.MenuItems[index + 1]);
            Assert.Equal("OptimizationPanel", item.Tag);
            Assert.True(navigation.SelectPanel("OptimizationPanel"));

            var localizer = new Localizer();
            localizer.SetLanguage("en-US");
            PanelNavigationPresenter.Show(window, "OptimizationPanel", localizer);
            Assert.Equal(Visibility.Visible, ((FrameworkElement)window.FindName("OptimizationPanel")).Visibility);
            Assert.Equal(Visibility.Collapsed, ((FrameworkElement)window.FindName("ToolsPanel")).Visibility);
            Assert.Equal(Visibility.Collapsed, ((FrameworkElement)window.FindName("PageActionBar")).Visibility);
            Assert.Equal("Optimization", ((System.Windows.Controls.TextBlock)window.FindName("PageTitleText")).Text);
        });
    }

    [Theory]
    [InlineData(1180, 760, "zh-CN")]
    [InlineData(960, 500, "en-US")]
    public void 诊断导航和全部操作始终位于正文表面之外(double width, double height, string language)
    {
        DesktopFixture.Run(window =>
        {
            window.MinWidth = 960; window.MinHeight = 500;
            var localizer = new Localizer();
            localizer.SetLanguage(language);
            var tabs = (System.Windows.Controls.TabControl)window.FindName("ToolsTabControl");
            foreach (var (name, key) in new[] { ("ToolsCheckButton", "CheckNow"), ("ToolsScanButton", "Scan"), ("ToolsNetworkSettingsButton", "OpenNetworkSettings"), ("WebsiteRunButton", "Test"), ("IpInfoRefreshButton", "QueryPublicIpInfo"), ("ReportRunButton", "RunDiagnosticReport") })
                ((System.Windows.Controls.Button)window.FindName(name)).Content = localizer.T(key);
            foreach (var name in new[] { "Apple", "GitHub", "Google", "YouTube" })
                ((System.Windows.Controls.Button)window.FindName($"Website{name}Button")).Content = name;
            ((System.Windows.Controls.TextBlock)window.FindName("HighRiskText")).Text = localizer.T("HighRiskReserved");
            foreach (var (tab, key) in new[] { ("QuickToolsTab", "QuickTools"), ("SpeedToolsTab", "SpeedTools"), ("WebsiteToolsTab", "WebsiteTools"), ("IpInfoToolsTab", "IpInfoTools"), ("ReportToolsTab", "ReportTools") })
                ((System.Windows.Controls.TabItem)window.FindName(tab)).Header = localizer.T(key);
            foreach (var tabName in new[] { "QualityToolsTab", "QuickToolsTab", "SpeedToolsTab", "WebsiteToolsTab", "IpInfoToolsTab", "ReportToolsTab" })
            {
                tabs.SelectedItem = window.FindName(tabName);
                PanelNavigationPresenter.Show(window, "ToolsPanel", localizer);
                var speed = (NetGuardian.App.Views.SpeedTestView)window.FindName("SpeedView");
                var session = new NetGuardian.Core.Network.SpeedTestSession();
                session.Begin();
                speed.Update(session, localizer, TimeSpan.FromSeconds(1));
                DesktopFixture.Layout(window, width, height);
                var surface = DesktopFixture.Descendants(tabs).OfType<System.Windows.Controls.Border>()
                    .FirstOrDefault(element => element.Name == "ToolsContentSurface")
                    ?? (System.Windows.Controls.Border)window.FindName("ToolsPanel");
                var surfaceBounds = surface.TransformToAncestor(window).TransformBounds(new Rect(surface.RenderSize));
                foreach (var header in tabs.Items.Cast<System.Windows.Controls.TabItem>())
                {
                    var bounds = header.TransformToAncestor(window).TransformBounds(new Rect(header.RenderSize));
                    Assert.True(bounds.Height > 0 && bounds.Bottom <= surfaceBounds.Top,
                        $"{tabName} 标签仍在正文表面内：{bounds}，表面={surfaceBounds}");
                }
                var bar = (FrameworkElement)window.FindName("PageActionBar");
                Assert.True(bar.IsVisible && bar.ActualHeight > 0);
                if (tabName == "SpeedToolsTab")
                    foreach (var name in new[] { "RunButton", "CancelButton", "CopyButton" })
                        Assert.Contains((DependencyObject)speed.FindName(name), DesktopFixture.Descendants(bar));
                foreach (var button in DesktopFixture.Descendants(bar).OfType<System.Windows.Controls.Button>().Where(button => button.IsVisible))
                {
                    var bounds = button.TransformToAncestor(window).TransformBounds(new Rect(button.RenderSize));
                    Assert.True(bounds.Top >= 0 && bounds.Bottom <= surfaceBounds.Top && bounds.Right <= width,
                        $"{tabName} 操作不在表面外或被裁切：{button.Name} {bounds}");
                }
                Assert.DoesNotContain(DesktopFixture.Descendants(surface).OfType<System.Windows.Controls.Button>(),
                    button => button.IsVisible && button.Name is "RunButton" or "CancelButton" or "CopyButton");
                DesktopFixture.Save(window, $"tools-outside-{tabName}-{width}-{language}.png");
            }
        });
    }

    [Fact]
    public void 测速操作移出正文后保持状态与事件且可以恢复独立承载()
    {
        DesktopFixture.Run(window =>
        {
            var tabs = (System.Windows.Controls.TabControl)window.FindName("ToolsTabControl");
            tabs.SelectedItem = window.FindName("SpeedToolsTab");
            DesktopFixture.ShowPage(window, "ToolsPanel");
            DesktopFixture.Layout(window, 1180, 760);
            var view = (NetGuardian.App.Views.SpeedTestView)window.FindName("SpeedView");
            var session = new NetGuardian.Core.Network.SpeedTestSession();
            var localizer = new Localizer();
            var invoked = new List<string>();
            view.RunRequested += (_, _) => invoked.Add("开始");
            view.CancelRequested += (_, _) => invoked.Add("取消");
            view.CopyRequested += (_, _) => invoked.Add("复制");
            System.Windows.Controls.Button Action(string name) => (System.Windows.Controls.Button)view.FindName(name);
            void Click(string name)
            {
                Assert.True(Action(name).IsEnabled);
                Action(name).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            }
            view.Update(session, localizer, TimeSpan.Zero);
            Click("RunButton");
            var id = session.Begin();
            view.Update(session, localizer, TimeSpan.Zero);
            Assert.False(Action("RunButton").IsEnabled);
            Assert.Equal(Visibility.Visible, Action("CancelButton").Visibility);
            Click("CancelButton");
            session.Complete(id, new(100, 20, 30, 5_000_000, 1_000_000, DateTimeOffset.Now, 2));
            view.Update(session, localizer, TimeSpan.FromSeconds(8));
            Assert.Equal(Visibility.Collapsed, Action("CancelButton").Visibility);
            Click("CopyButton");
            Assert.Equal(new[] { "开始", "取消", "复制" }, invoked);
            var host = (System.Windows.Controls.ContentControl)window.FindName("SpeedPageActions");
            Assert.NotNull(host.Content);
            view.ActionsHost = null;
            window.UpdateLayout();
            Assert.Null(host.Content);
            Assert.Contains((DependencyObject)Action("RunButton"), DesktopFixture.Descendants(view));
            view.ActionsHost = host;
            window.UpdateLayout();
            Assert.Contains((DependencyObject)Action("CopyButton"), DesktopFixture.Descendants(host));
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 辅助技术选择现有面板不进入页面实例导航(bool expanded)
    {
        DesktopFixture.Run(window =>
        {
            var navigation = (NavigationView)window.FindName("RootNavigation");
            navigation.IsPaneOpen = expanded;
            var item = (NavigationViewItem)window.FindName("WifiNavButton");
            var peer = UIElementAutomationPeer.CreatePeerForElement(item)!;
            var selection = Assert.IsAssignableFrom<ISelectionItemProvider>(peer.GetPattern(PatternInterface.SelectionItem));
            selection.Select();
            Assert.Same(item, navigation.SelectedItem);
            Assert.True(selection.IsSelected);
            Assert.True(item.IsActive);
        });
    }

    [Theory]
    [InlineData(Key.Enter)]
    [InlineData(Key.Space)]
    public void 键盘激活现有面板更新导航选择(Key key)
    {
        DesktopFixture.Run(window =>
        {
            var navigation = (NavigationView)window.FindName("RootNavigation");
            var item = (NavigationViewItem)window.FindName("SettingsNavButton");
            Assert.True(ReferenceEquals(navigation, ((PanelNavigationItem)item).PanelOwner),
                $"导航尚未完成归属接线：窗口Loaded={window.IsLoaded}，导航Loaded={navigation.IsLoaded}，项目Loaded={item.IsLoaded}");
            item.Focus();
            Assert.True(item.IsFocused, "激活前须取得导航项的逻辑焦点。");
            var source = PresentationSource.FromVisual(item)!;
            item.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key) { RoutedEvent = Keyboard.KeyDownEvent });
            item.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key) { RoutedEvent = Keyboard.KeyUpEvent });
            Assert.Same(item, navigation.SelectedItem);
            Assert.True(item.IsActive);
            Assert.True(item.IsFocused, "激活后焦点应保留在导航项。");
        });
    }

    [Fact]
    public void 导航向辅助技术提供完整的单选容器()
    {
        DesktopFixture.Run(window =>
        {
            var navigation = (PanelNavigationView)window.FindName("RootNavigation");
            Assert.True(navigation.SelectPanel("StatusPanel"));
            // 仅向本测试创建的窗口请求 UIA 根，建立 provider 所需的 HWND 连接。
            var nativeResult = SendMessage(new WindowInteropHelper(window).Handle, 0x003D, IntPtr.Zero, new IntPtr(-25));
            var rootPeer = UIElementAutomationPeer.CreatePeerForElement(window)!;
            var tree = new System.Text.StringBuilder($"原生结果：{nativeResult}\n");
            void Visit(AutomationPeer node, int depth)
            {
                tree.AppendLine($"{new string(' ', depth)}{node.GetType().Name} / {node.GetName()}");
                if (depth > 8) return;
                foreach (var child in node.GetChildren() ?? []) Visit(child, depth + 1);
            }
            Visit(rootPeer, 0);
            File.WriteAllText(Path.Combine(Environment.GetEnvironmentVariable("TEMP")!, "navigation-uia-tree.txt"), tree.ToString());
            var peer = UIElementAutomationPeer.CreatePeerForElement(navigation);
            Assert.NotNull(peer);
            var container = Assert.IsAssignableFrom<ISelectionProvider>(peer.GetPattern(PatternInterface.Selection));
            Assert.True(container.IsSelectionRequired);
            Assert.False(container.CanSelectMultiple);
            var selectedProvider = Assert.Single(container.GetSelection());
            Assert.NotNull(selectedProvider);
            Assert.IsAssignableFrom<ISelectionItemProvider>(selectedProvider.GetPatternProvider(10010));
            var itemPeer = UIElementAutomationPeer.CreatePeerForElement((NavigationViewItem)window.FindName("StatusNavButton"))!;
            var selection = Assert.IsAssignableFrom<ISelectionItemProvider>(itemPeer.GetPattern(PatternInterface.SelectionItem));
            Assert.NotNull(selection.SelectionContainer);
            Assert.IsAssignableFrom<ISelectionProvider>(selection.SelectionContainer.GetPatternProvider(10001));
            Assert.Throws<InvalidOperationException>(selection.RemoveFromSelection);
            var actualItems = peer.GetChildren()!.Where(child => child.GetPattern(PatternInterface.SelectionItem) is ISelectionItemProvider).ToArray();
            Assert.Equal(7, actualItems.Length);
            Assert.Equal(7, actualItems.Select(child => child.GetName()).Distinct().Count());
        });
    }

    [Theory]
    [InlineData(true, "zh-CN")]
    [InlineData(false, "en-US")]
    public void 全部导航项保持唯一选择且拒绝未知或禁用目标(bool expanded, string language)
    {
        DesktopFixture.Run(window =>
        {
            var navigation = (PanelNavigationView)window.FindName("RootNavigation");
            navigation.IsPaneOpen = expanded;
            var localizer = new Localizer();
            localizer.SetLanguage(language);
            var items = navigation.MenuItems.Cast<object>().Concat(navigation.FooterMenuItems.Cast<object>()).OfType<PanelNavigationItem>().ToArray();
            Assert.Equal(7, items.Length);
            var changes = 0;
            navigation.SelectionChanged += (_, _) => changes++;
            navigation.SelectionChanged += (_, _) => PanelNavigationPresenter.Show(window, (navigation.SelectedItem as NavigationViewItem)?.Tag?.ToString(), localizer);
            foreach (var (name, key) in new[] { ("LanguageLabel", "Language"), ("ThemeLabel", "ThemeMode"), ("SettingsTitle", "SettingsAppearance"), ("TrayTitle", "SettingsStartup"), ("CloseBehaviorLabel", "CloseBehavior") })
                ((System.Windows.Controls.TextBlock)window.FindName(name)).Text = localizer.T(key);
            foreach (var (name, key) in new[] { ("StartOnUserLogonCheckBox", "StartOnUserLogon"), ("StartMonitoringOnLaunchCheckBox", "StartMonitoringOnLaunch"), ("StartMinimizedToTrayCheckBox", "StartMinimizedToTray"), ("ScheduledStartupCheckBox", "ScheduledStartup") })
                ((System.Windows.Controls.ContentControl)window.FindName(name)).Content = localizer.T(key);
            var actionMap = new[]
            {
                ("StatusPanel", (string?)null), ("IncidentPanel", (string?)null), ("WifiPanel", "WifiPageActions"),
                ("ToolsPanel", "QualityPageActions"), ("OptimizationPanel", (string?)null), ("ConfigurationWorkspace", "NetworkPageActions"),
                ("PolicyPanel", "PolicyPageActions"), ("LogPanel", "LogPageActions"),
                ("SettingsPanel", (string?)null)
            };
            foreach (var (name, key) in new[] { ("StatusNavButton", "Status"), ("WifiNavButton", "Wifi"), ("ToolsNavButton", "DiagnosticsWorkspace"), ("OptimizationNavButton", "OptimizationWorkspace"), ("AdapterNavButton", "ConfigurationWorkspace"), ("PolicyNavButton", "RecoveryWorkspace"), ("SettingsNavButton", "Settings") })
            {
                var item = (PanelNavigationItem)window.FindName(name);
                item.Content = localizer.T(key);
                Assert.NotNull(window.FindName((string)item.Tag));
                var peer = UIElementAutomationPeer.CreatePeerForElement(item)!;
                Assert.Equal(localizer.T(key), peer.GetName());
                ((ISelectionItemProvider)peer.GetPattern(PatternInterface.SelectionItem)).Select();
                Assert.Equal(1, items.Count(candidate => candidate.IsActive));
                Assert.Same(item, navigation.SelectedItem);
                var panel = (FrameworkElement)window.FindName((string)item.Tag);
                Assert.Equal(Visibility.Visible, panel.Visibility);
                Assert.Single(actionMap, action => ((FrameworkElement)window.FindName(action.Item1)).Visibility == Visibility.Visible);
                var expectedAction = actionMap.Single(action => action.Item1 == (string)item.Tag);
                Assert.Equal(expectedAction.Item2 is not null, ((FrameworkElement)window.FindName("PageActionBar")).Visibility == Visibility.Visible);
                foreach (var action in actionMap.Where(action => action.Item2 is not null))
                    Assert.Equal(action.Item2 == expectedAction.Item2, ((FrameworkElement)window.FindName(action.Item2!)).Visibility == Visibility.Visible);
                Assert.Equal(localizer.T(key), ((System.Windows.Controls.TextBlock)window.FindName("PageTitleText")).Text);
                Assert.True(navigation.SelectPanel((string)item.Tag));
            }
            Assert.Equal(7, changes);
            Assert.False(navigation.SelectPanel("Unknown"));
            var disabled = items[0];
            disabled.IsEnabled = false;
            Assert.False(navigation.SelectPanel((string)disabled.Tag));
            var disabledPeer = UIElementAutomationPeer.CreatePeerForElement(disabled)!;
            var disabledSelection = (ISelectionItemProvider)disabledPeer.GetPattern(PatternInterface.SelectionItem);
            Assert.Throws<System.Windows.Automation.ElementNotEnabledException>(disabledSelection.Select);
            Assert.Equal(7, changes);
            DesktopFixture.Layout(window, 1040, 660);
            navigation.IsPaneOpen = expanded;
            window.UpdateLayout();
            if (!expanded)
            {
                var frame = new System.Windows.Threading.DispatcherFrame();
                var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
                timer.Tick += (_, _) => frame.Continue = false;
                timer.Start();
                System.Windows.Threading.Dispatcher.PushFrame(frame);
                timer.Stop();
                window.UpdateLayout();
                Assert.True(navigation.ActualWidth < 80, $"收起后仍占用展开宽度：{navigation.ActualWidth}");
            }
            window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
            window.UpdateLayout();
            Assert.Equal(expanded, navigation.IsPaneOpen);
            Assert.All(items, item => Assert.Equal(expanded, item.IsPaneOpen));
            Assert.True(navigation.ActualWidth >= 48);
            Assert.NotNull(PresentationSource.FromVisual(items[^1]));
            Assert.DoesNotContain(DesktopFixture.Descendants(navigation).OfType<System.Windows.Controls.Frame>(), frame => frame.IsVisible);
            DesktopFixture.Save(window, $"navigation-{expanded}-{language}.png");
        });
    }

    [Fact]
    public void 按钮点击入口与语言重绘保持当前面板一致()
    {
        DesktopFixture.Run(window =>
        {
            var navigation = (PanelNavigationView)window.FindName("RootNavigation");
            var localizer = new Localizer();
            navigation.SelectionChanged += (_, _) => PanelNavigationPresenter.Show(window, (navigation.SelectedItem as NavigationViewItem)?.Tag?.ToString(), localizer);
            var item = (PanelNavigationItem)window.FindName("WifiNavButton");
            // 调用按钮的虚方法入口，不伪造硬件鼠标输入或操作其他窗口。
            typeof(PanelNavigationItem).GetMethod("OnClick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(item, null);
            Assert.Same(item, navigation.SelectedItem);
            Assert.Equal(Visibility.Visible, ((FrameworkElement)window.FindName("WifiPanel")).Visibility);
            localizer.SetLanguage("en-US");
            PanelNavigationPresenter.Show(window, (navigation.SelectedItem as NavigationViewItem)?.Tag?.ToString(), localizer);
            Assert.Equal(localizer.T("Wifi"), ((System.Windows.Controls.TextBlock)window.FindName("PageTitleText")).Text);
            Assert.Same(item, navigation.SelectedItem);
        });
    }

    [Fact]
    public void 诊断标签切换同步标题下操作组()
    {
        DesktopFixture.Run(window =>
        {
            var localizer = new Localizer();
            DesktopFixture.ShowPage(window, "ToolsPanel");
            var tabs = (System.Windows.Controls.TabControl)window.FindName("ToolsTabControl");
            Assert.Equal(Visibility.Visible, ((FrameworkElement)window.FindName("QualityPageActions")).Visibility);
            tabs.SelectedItem = window.FindName("WebsiteToolsTab");
            PanelNavigationPresenter.Show(window, "ToolsPanel", localizer);
            Assert.Equal(Visibility.Visible, ((FrameworkElement)window.FindName("WebsitePageActions")).Visibility);
            Assert.Equal(Visibility.Collapsed, ((FrameworkElement)window.FindName("ToolsPageActions")).Visibility);
            tabs.SelectedItem = window.FindName("IpInfoToolsTab");
            PanelNavigationPresenter.Show(window, "ToolsPanel", localizer);
            Assert.Equal(Visibility.Visible, ((FrameworkElement)window.FindName("IpInfoPageActions")).Visibility);
            tabs.SelectedItem = window.FindName("ReportToolsTab");
            PanelNavigationPresenter.Show(window, "ToolsPanel", localizer);
            Assert.Equal(Visibility.Visible, ((FrameworkElement)window.FindName("ReportPageActions")).Visibility);
            PanelNavigationPresenter.Show(window, "ToolsPanel", localizer);
            Assert.Equal(Visibility.Visible, ((FrameworkElement)window.FindName("ReportPageActions")).Visibility);
        });
    }

    [Theory]
    [InlineData("WebsiteToolsTab", "WebsitePageActions")]
    [InlineData("IpInfoToolsTab", "IpInfoPageActions")]
    [InlineData("ReportToolsTab", "ReportPageActions")]
    public void 离开诊断子标签后其他页面不残留诊断操作组(string tabName, string actionName)
    {
        DesktopFixture.Run(window =>
        {
            var localizer = new Localizer();
            var tabs = (System.Windows.Controls.TabControl)window.FindName("ToolsTabControl");
            var actionBar = (System.Windows.Controls.Panel)window.FindName("PageActionBar");
            foreach (var (page, expectedAction) in new[]
            {
                ("StatusPanel", (string?)null), ("IncidentPanel", (string?)null), ("WifiPanel", "WifiPageActions"),
                ("QualityPanel", "QualityPageActions"), ("DnsPanel", "DnsPageActions"),
                ("NetworkPanel", "NetworkPageActions"), ("PolicyPanel", "PolicyPageActions"),
                ("LogPanel", "LogPageActions"), ("SettingsPanel", (string?)null)
            })
            {
                PanelNavigationPresenter.Show(window, "ToolsPanel", localizer);
                tabs.SelectedItem = window.FindName(tabName);
                PanelNavigationPresenter.Show(window, "ToolsPanel", localizer);
                Assert.Equal(Visibility.Visible, ((UIElement)window.FindName(actionName)).Visibility);

                PanelNavigationPresenter.Show(window, page, localizer);
                foreach (FrameworkElement action in actionBar.Children)
                    Assert.Equal(action.Name == expectedAction ? Visibility.Visible : Visibility.Collapsed, action.Visibility);
                Assert.Equal(expectedAction is null ? Visibility.Collapsed : Visibility.Visible, actionBar.Visibility);
            }
            tabs.SelectedItem = window.FindName(tabName);
            PanelNavigationPresenter.Show(window, "ToolsPanel", localizer);
            Assert.Equal(Visibility.Visible, ((UIElement)window.FindName(actionName)).Visibility);
        });
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}
