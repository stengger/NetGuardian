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
            Assert.Equal("Wi-Fi Optimization", ((System.Windows.Controls.TextBlock)window.FindName("PageTitleText")).Text);
        });
    }

    [Theory]
    [InlineData(1180, 760, "zh-CN")]
    [InlineData(960, 500, "en-US")]
    public void 诊断专属操作与标签同排且不侵占正文(double width, double height, string language)
    {
        DesktopFixture.Run(window =>
        {
            window.MinWidth = 960; window.MinHeight = 500;
            var localizer = new Localizer();
            localizer.SetLanguage(language);
            UiAuditCaptureTests.PopulateLabels(window, localizer);
            var tabs = (System.Windows.Controls.TabControl)window.FindName("ToolsTabControl");
            foreach (var (tabName, actionName) in new[] { ("QualityToolsTab", "QualityPageActions"), ("SpeedToolsTab", "SpeedPageActions"),
                ("WebsiteToolsTab", "WebsitePageActions"), ("IpInfoToolsTab", "IpInfoPageActions") })
            {
                tabs.SelectedItem = window.FindName(tabName);
                PanelNavigationPresenter.Show(window, "ToolsPanel", localizer);
                var speed = (NetGuardian.App.Views.SpeedTestView)window.FindName("SpeedView");
                var session = new NetGuardian.Core.Network.SpeedTestSession();
                session.Begin();
                speed.Update(session, localizer, TimeSpan.FromSeconds(1));
                DesktopFixture.Layout(window, width, height);
                var surface = DesktopFixture.Descendants(tabs).OfType<System.Windows.Controls.Border>().Single(e => e.Name == "ToolsContentSurface");
                var surfaceBounds = surface.TransformToAncestor(window).TransformBounds(new Rect(surface.RenderSize));
                foreach (var header in tabs.Items.Cast<System.Windows.Controls.TabItem>())
                {
                    var bounds = header.TransformToAncestor(window).TransformBounds(new Rect(header.RenderSize));
                    Assert.True(bounds.Height > 0 && bounds.Bottom <= surfaceBounds.Top);
                }
                var bar = (FrameworkElement)window.FindName(actionName);
                Assert.True(bar.IsVisible && bar.ActualHeight > 0);
                Assert.DoesNotContain(bar, DesktopFixture.Descendants(surface));
                var last = (FrameworkElement)window.FindName("IpInfoToolsTab");
                var lastBounds = last.TransformToAncestor(window).TransformBounds(new Rect(last.RenderSize));
                Assert.Single(new[] { "QualityPageActions", "SpeedPageActions", "WebsitePageActions", "IpInfoPageActions" },
                    name => ((FrameworkElement)window.FindName(name)).IsVisible);
                Assert.False(((FrameworkElement)window.FindName("PageActionBar")).IsVisible);
                if (tabName == "SpeedToolsTab")
                    foreach (var name in new[] { "RunButton", "CancelButton", "CopyButton" })
                        Assert.Contains((DependencyObject)speed.FindName(name), DesktopFixture.Descendants(bar));
                foreach (var button in DesktopFixture.Descendants(bar).OfType<System.Windows.Controls.Button>().Where(button => button.IsVisible))
                {
                    var bounds = button.TransformToAncestor(window).TransformBounds(new Rect(button.RenderSize));
                    Assert.True(bounds.Left > lastBounds.Right && bounds.Right <= surfaceBounds.Right + 1
                        && bounds.Top < lastBounds.Bottom && bounds.Bottom > lastBounds.Top && bounds.Bottom <= surfaceBounds.Top,
                        $"{tabName}/{button.Name} 超出标签栏：{bounds}");
                }
                DesktopFixture.Save(window, $"tools-inline-{tabName}-{width}-{language}.png");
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
            var clicks = 0;
            var focusLosses = 0;
            item.Click += (_, _) => clicks++;
            item.LostKeyboardFocus += (_, _) => focusLosses++;
            string State() => $"窗口激活={window.IsActive}，逻辑焦点={item.IsFocused}，键盘焦点={item.IsKeyboardFocused}，" +
                $"失焦次数={focusLosses}，按下={item.IsPressed}，鼠标捕获={item.IsMouseCaptured}，点击次数={clicks}";

            item.Focus();
            Assert.True(item.IsFocused, $"激活前须取得导航项的逻辑焦点。{State()}");
            var before = State();
            var down = RaiseKey(item, key, Keyboard.KeyDownEvent);
            var afterDown = State();
            var downExpected = key == Key.Space ? item.IsPressed && clicks == 0 : clicks == 1;
            var up = RaiseKey(item, key, Keyboard.KeyUpEvent);
            Assert.True(down.Handled && downExpected && (key != Key.Space || up.Handled) && clicks == 1,
                $"{key} 激活异常。按键前：{before}；按下后（已处理={down.Handled}）：{afterDown}；" +
                $"释放后（已处理={up.Handled}）：{State()}");
            Assert.Same(item, navigation.SelectedItem);
            Assert.True(item.IsActive);
            Assert.True(item.IsFocused, "激活后焦点应保留在导航项。");
        });
    }

    [Fact]
    public void 空格激活隔离并恢复测试线程原有的按键状态()
    {
        DesktopFixture.Run(window =>
        {
            var navigation = (PanelNavigationView)window.FindName("RootNavigation");
            var item = (PanelNavigationItem)window.FindName("SettingsNavButton");
            item.Focus();
            Assert.True(item.IsFocused);
            var clicks = 0;
            item.Click += (_, _) =>
            {
                clicks++;
                Assert.Equal(0, ReadKeyboardState()[0x01] & 0x80);
                Assert.Equal(MouseButtonState.Released, Mouse.LeftButton);
            };
            var held = new byte[256];
            held[0x12] = held[0xA4] = 0x80; // Alt、左 Alt
            WithKeyboardState(held, () =>
            {
                Assert.True(Keyboard.Modifiers.HasFlag(ModifierKeys.Alt));
                Assert.True(RaiseKey(item, Key.Space, Keyboard.KeyDownEvent).Handled);
                Assert.True(item.IsPressed, "线程原有的 Alt 状态阻止了空格按下。");
                Assert.Equal(0, clicks);
                Assert.True(Keyboard.Modifiers.HasFlag(ModifierKeys.Alt));
            });
            Array.Clear(held);
            held[0x01] = 0x80; // 鼠标左键
            WithKeyboardState(held, () =>
            {
                // 无活动鼠标输入源时，WPF 可报告 Released。外层验证线程队列，点击时再验证 WPF。
                Assert.Equal(0x80, ReadKeyboardState()[0x01] & 0x80);
                Assert.True(RaiseKey(item, Key.Space, Keyboard.KeyUpEvent).Handled);
                Assert.Equal(0x80, ReadKeyboardState()[0x01] & 0x80);
            });
            Assert.Equal(1, clicks);
            Assert.Same(item, navigation.SelectedItem);
            Assert.True(item.IsActive);
            Assert.True(item.IsFocused);
            Assert.False(item.IsPressed);
            Assert.False(item.IsMouseCaptured);
        });
    }

    [Fact]
    public void 空格按下后失去键盘焦点会取消激活并保留原选择()
    {
        DesktopFixture.Run(window =>
        {
            var navigation = (PanelNavigationView)window.FindName("RootNavigation");
            var item = (PanelNavigationItem)window.FindName("SettingsNavButton");
            Assert.True(navigation.SelectPanel("StatusPanel"));
            var previous = navigation.SelectedItem;
            var clicks = 0;
            item.Click += (_, _) => clicks++;
            item.Focus();
            Assert.True(item.IsKeyboardFocused);
            RaiseKey(item, Key.Space, Keyboard.KeyDownEvent);
            Assert.True(item.IsPressed);
            Keyboard.ClearFocus();
            Assert.True(item.IsFocused);
            Assert.False(item.IsKeyboardFocused);
            Assert.False(item.IsPressed);
            Assert.False(item.IsMouseCaptured);
            RaiseKey(item, Key.Space, Keyboard.KeyUpEvent);
            Assert.Equal(0, clicks);
            Assert.Same(previous, navigation.SelectedItem);
            Assert.False(item.IsActive);
        });
    }

    private static KeyEventArgs RaiseKey(NavigationViewItem item, Key key, RoutedEvent routedEvent)
    {
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(item)!,
            Environment.TickCount, key) { RoutedEvent = routedEvent };
        // 合成路由事件仍会读取线程输入队列。鼠标捕获可能刷新状态，按下、释放须分别隔离。
        WithKeyboardState(new byte[256], () => item.RaiseEvent(args));
        return args;
    }

    private static byte[] ReadKeyboardState()
    {
        var state = new byte[256];
        if (!GetKeyboardState(state)) throw new System.ComponentModel.Win32Exception();
        return state;
    }

    // 只在 DesktopFixture 的独立 STA 上临时设置，不向系统发送按键或鼠标事件。
    private static void WithKeyboardState(byte[] state, Action action)
    {
        // STA 在同步等待时也可能泵送消息，不能让排队的输入在临时状态生效期间重入。
        using var guard = System.Windows.Threading.Dispatcher.CurrentDispatcher.DisableProcessing();
        var previous = ReadKeyboardState();
        if (!SetKeyboardState(state)) throw new System.ComponentModel.Win32Exception();
        try { action(); }
        finally
        {
            if (!SetKeyboardState(previous)) throw new System.ComponentModel.Win32Exception();
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetKeyboardState([Out] byte[] state);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetKeyboardState(byte[] state);

    [Fact]
    public void 导航向辅助技术提供完整的单选容器()
    {
        DesktopFixture.Run(window =>
        {
            var navigation = (PanelNavigationView)window.FindName("RootNavigation");
            Assert.True(navigation.SelectPanel("StatusPanel"));
            // 仅向本测试创建的窗口请求 UIA 根，建立 provider 所需的 HWND 连接。
            _ = SendMessage(new WindowInteropHelper(window).Handle, 0x003D, IntPtr.Zero, new IntPtr(-25));
            _ = UIElementAutomationPeer.CreatePeerForElement(window);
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
            Assert.Equal(8, actualItems.Length);
            Assert.Equal(8, actualItems.Select(child => child.GetName()).Distinct().Count());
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
            Assert.Equal(8, items.Length);
            var changes = 0;
            navigation.SelectionChanged += (_, _) => changes++;
            navigation.SelectionChanged += (_, _) => PanelNavigationPresenter.Show(window, (navigation.SelectedItem as NavigationViewItem)?.Tag?.ToString(), localizer);
            foreach (var (name, key) in new[] { ("LanguageLabel", "Language"), ("ThemeLabel", "ThemeMode"), ("SettingsTitle", "SettingsAppearance"), ("TrayTitle", "SettingsStartup"), ("CloseBehaviorLabel", "CloseBehavior") })
                ((System.Windows.Controls.TextBlock)window.FindName(name)).Text = localizer.T(key);
            foreach (var (name, key) in new[] { ("StartOnUserLogonCheckBox", "StartOnUserLogon"), ("StartMonitoringOnLaunchCheckBox", "StartMonitoringOnLaunch"), ("StartMinimizedToTrayCheckBox", "StartMinimizedToTray"), ("ScheduledStartupCheckBox", "ScheduledStartup") })
                ((System.Windows.Controls.ContentControl)window.FindName(name)).Content = localizer.T(key);
            var actionMap = new[]
            {
                ("StatusPanel", (string?)null), ("WifiPanel", "WifiPageActions"),
                ("ToolsPanel", (string?)null), ("OptimizationPanel", (string?)null), ("ConfigurationWorkspace", "NetworkPageActions"),
                ("PolicyPanel", (string?)null), ("ReportsWorkspace", (string?)null),
                ("SettingsPanel", (string?)null)
            };
            foreach (var (name, key) in new[] { ("StatusNavButton", "Status"), ("WifiNavButton", "Wifi"), ("ToolsNavButton", "DiagnosticsWorkspace"), ("OptimizationNavButton", "OptimizationWorkspace"), ("AdapterNavButton", "ConfigurationWorkspace"), ("PolicyNavButton", "RecoveryWorkspace"), ("ReportsNavButton", "ReportsWorkspace"), ("SettingsNavButton", "Settings") })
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
            Assert.Equal(8, changes);
            Assert.False(navigation.SelectPanel("Unknown"));
            var disabled = items[0];
            disabled.IsEnabled = false;
            Assert.False(navigation.SelectPanel((string)disabled.Tag));
            var disabledPeer = UIElementAutomationPeer.CreatePeerForElement(disabled)!;
            var disabledSelection = (ISelectionItemProvider)disabledPeer.GetPattern(PatternInterface.SelectionItem);
            Assert.Throws<System.Windows.Automation.ElementNotEnabledException>(disabledSelection.Select);
            Assert.Equal(8, changes);
            DesktopFixture.Layout(window, 1040, 660);
            navigation.IsPaneOpen = expanded;
            window.UpdateLayout();
            if (!expanded)
            {
                UiTransitionWait.Settle(window);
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
    public void 诊断和报告切换时仅当前标签显示专属操作()
    {
        DesktopFixture.Run(window =>
        {
            var localizer = new Localizer();
            var tabs = (System.Windows.Controls.TabControl)window.FindName("ToolsTabControl");
            foreach (var (tab, actions) in new[] { ("QualityToolsTab", "QualityPageActions"), ("WebsiteToolsTab", "WebsitePageActions"), ("IpInfoToolsTab", "IpInfoPageActions") })
            {
                tabs.SelectedItem = window.FindName(tab);
                PanelNavigationPresenter.Show(window, "ToolsPanel", localizer);
                window.UpdateLayout();
                Assert.True(((FrameworkElement)window.FindName(actions)).IsVisible);
                Assert.False(((FrameworkElement)window.FindName("ReportPageActions")).IsVisible);
                Assert.Null(window.FindName("ToolsPageActions"));
            }
            PanelNavigationPresenter.Show(window, "ReportToolsTab", localizer);
            window.UpdateLayout();
            Assert.True(((FrameworkElement)window.FindName("ReportPageActions")).IsVisible);
            Assert.False(((FrameworkElement)window.FindName("IpInfoPageActions")).IsVisible);
            PanelNavigationPresenter.Show(window, "ReportsWorkspace", localizer);
            window.UpdateLayout();
            Assert.True(((FrameworkElement)window.FindName("ReportPageActions")).IsVisible);
        });
    }

    [Theory]
    [InlineData("WebsiteToolsTab", "WebsitePageActions")]
    [InlineData("IpInfoToolsTab", "IpInfoPageActions")]
    [InlineData("DiagnosticReportTab", "ReportPageActions")]
    public void 离开诊断或报告后页首不残留子标签命令(string tabName, string actionName)
    {
        DesktopFixture.Run(window =>
        {
            var localizer = new Localizer();
            var report = tabName == "DiagnosticReportTab";
            var tabs = (System.Windows.Controls.TabControl)window.FindName(report ? "ReportsTabs" : "ToolsTabControl");
            var actionBar = (System.Windows.Controls.Panel)window.FindName("PageActionBar");
            foreach (var (page, expectedAction) in new[] { ("StatusPanel", (string?)null), ("IncidentPanel", (string?)null),
                ("WifiPanel", "WifiPageActions"), ("QualityPanel", (string?)null), ("DnsPanel", "DnsPageActions"),
                ("NetworkPanel", "NetworkPageActions"), ("PolicyPanel", (string?)null), ("LogPanel", (string?)null), ("SettingsPanel", (string?)null) })
            {
                PanelNavigationPresenter.Show(window, report ? "ReportsWorkspace" : "ToolsPanel", localizer);
                tabs.SelectedItem = window.FindName(tabName);
                window.UpdateLayout();
                Assert.True(((FrameworkElement)window.FindName(actionName)).IsVisible);
                PanelNavigationPresenter.Show(window, page, localizer);
                window.UpdateLayout();
                foreach (FrameworkElement action in actionBar.Children)
                    Assert.Equal(action.Name == expectedAction ? Visibility.Visible : Visibility.Collapsed, action.Visibility);
                Assert.Equal(expectedAction is null ? Visibility.Collapsed : Visibility.Visible, actionBar.Visibility);
                Assert.False(((FrameworkElement)window.FindName(actionName)).IsVisible);
            }
        });
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}
