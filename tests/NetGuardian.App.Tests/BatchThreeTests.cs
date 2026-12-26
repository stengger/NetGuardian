using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Automation;
using System.Text.RegularExpressions;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Connectivity;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Settings;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class BatchThreeTests
{
    [Fact]
    public void 默认首页保留标准布局且空故障条不占空间()
    {
        DesktopFixture.Run(window =>
        {
            Assert.NotNull(window.FindName("StatusStandardView"));
            Assert.Equal(Visibility.Collapsed, ((UIElement)window.FindName("StatusMinimalView")).Visibility);
            var incident = (Button)window.FindName("HomeIncidentButton");
            foreach (var text in new string?[] { null, "", "  ", "故障待处理", "" })
            {
                incident.Content = text;
                Assert.Equal(string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible, incident.Visibility);
            }
        });
    }

    [Theory]
    [InlineData(null, "standard")]
    [InlineData("", "standard")]
    [InlineData("unknown", "standard")]
    [InlineData("MINIMAL", "minimal")]
    public void 首页模式加载和保存均归一化(string? value, string expected)
    {
        var directory = Path.Combine(Path.GetTempPath(), "NetGuardian-batch3-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "settings.json");
            File.WriteAllText(path, "{\"homeViewMode\":" + System.Text.Json.JsonSerializer.Serialize(value) + "}");
            var store = new SettingsStore(path);
            var settings = store.Load();
            var property = typeof(AppSettings).GetProperty("HomeViewMode");
            Assert.NotNull(property);
            Assert.Equal(expected, property.GetValue(settings));
            property.SetValue(settings, "minimal");
            store.Save(settings);
            Assert.Equal("minimal", property.GetValue(store.Load()));
            File.WriteAllText(path, "{}");
            Assert.Equal("standard", property.GetValue(store.Load()));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void 视图按钮立即保存并支持快捷返回和重新加载()
    {
        DesktopFixture.Run(window =>
        {
            var settings = new AppSettings();
            var saves = 0;
            HomeViewPresentation.Initialize(window, settings, new Localizer(), edit => { saves++; edit(settings); return true; });
            foreach (var (name, mode) in new[] { ("HomeViewMinimalButton", "minimal"), ("MinimalStandardLink", "standard"), ("HomeViewMinimalButton", "minimal"), ("HomeViewStandardButton", "standard") })
            {
                ((Button)window.FindName(name)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(mode, settings.HomeViewMode);
                Assert.Equal(mode == "minimal" ? Visibility.Visible : Visibility.Collapsed, ((UIElement)window.FindName("StatusMinimalView")).Visibility);
                Assert.Equal(mode == "standard" ? Visibility.Visible : Visibility.Collapsed, ((UIElement)window.FindName("StatusStandardView")).Visibility);
            }
            Assert.Equal(4, saves);
            settings.HomeViewMode = "minimal";
            HomeViewPresentation.Apply(window, settings.HomeViewMode, new Localizer());
            Assert.Equal(Visibility.Visible, ((UIElement)window.FindName("StatusMinimalView")).Visibility);
        });
    }

    [Theory]
    [InlineData("Dark")]
    [InlineData("Light")]
    [InlineData("HighContrast")]
    public void 三段环随探针结果和主题同步且延迟带保留对应诊断入口(string theme)
    {
        DesktopFixture.Run(window =>
        {
            if (theme == "HighContrast")
            {
                window.Resources.MergedDictionaries[0] = new ResourceDictionary
                { Source = new Uri("pack://application:,,,/Wpf.Ui;component/Resources/Theme/HCBlack.xaml") };
                window.Resources.MergedDictionaries.Add(AppThemePolicy.CreatePalette(Wpf.Ui.Appearance.ApplicationTheme.HighContrast));
            }
            foreach (var (kind, timing, recovering, key) in new (string, ProbeTimingSummary?, bool, string)[]
            {
                ("Gateway", null, false, "CardStrokeColorDefaultBrush"),
                ("Gateway", new(1, 1, 1, 2), false, "StatusHealthyBrush"),
                ("Dns", new(2, 1, 1, 14), false, "StatusWarningBrush"),
                ("Https", new(2, 0, 0, null), false, "StatusDangerBrush"),
                ("Gateway", new(1, 1, 1, 2), true, "StatusWarningBrush")
            })
            {
                HomeViewPresentation.RenderRing(window, kind, timing, recovering);
                var arc = (System.Windows.Shapes.Path)window.FindName("Minimal" + kind + "Arc");
                Assert.Same(window.FindResource(key), arc.Stroke);
                Assert.Equal(PenLineCap.Round, arc.StrokeStartLineCap);
                Assert.Equal(PenLineCap.Round, arc.StrokeEndLineCap);
            }
            var replacement = new SolidColorBrush(Colors.Magenta);
            window.Resources["StatusWarningBrush"] = replacement;
            Assert.Same(replacement, ((System.Windows.Shapes.Path)window.FindName("MinimalGatewayArc")).Stroke);
            foreach (var kind in new[] { "Gateway", "Dns", "Https" })
            {
                var button = (Button)window.FindName("Minimal" + kind + "Link");
                Assert.Equal(kind, button.Tag);
            }
        }, theme == "Light" ? Wpf.Ui.Appearance.ApplicationTheme.Light : Wpf.Ui.Appearance.ApplicationTheme.Dark);
    }

    [Fact]
    public void 全局快捷键精确匹配且文本编辑不会误触导航()
    {
        DesktopFixture.Run(window =>
        {
            var localizer = new Localizer();
            var navigated = "";
            var checks = 0;
            void Navigate(string page) { navigated = page; PanelNavigationPresenter.Show(window, page, localizer); }
            bool Handle(Key key, ModifierKeys modifiers, object? input = null) => WindowShortcutRouter.Handle(window, key, modifiers, input, () => checks++, Navigate);
            var pages = new[] { "StatusPanel", "WifiPanel", "ToolsPanel", "OptimizationPanel", "ConfigurationWorkspace", "PolicyPanel", "ReportsWorkspace" };
            for (var i = 0; i < pages.Length; i++)
            {
                Assert.True(Handle(Key.D1 + i, ModifierKeys.Control, new TextBox())); Assert.Equal(pages[i], navigated);
                Assert.True(Handle(Key.NumPad1 + i, ModifierKeys.Control, new PasswordBox())); Assert.Equal(pages[i], navigated);
            }
            Assert.True(Handle(Key.OemComma, ModifierKeys.Control)); Assert.Equal("SettingsPanel", navigated);
            foreach (var input in new object[] { new TextBox(), new PasswordBox(), new RichTextBox(), new ComboBox { IsEditable = true } })
            foreach (var key in new[] { Key.A, Key.D1, Key.OemComma, Key.V })
                Assert.False(Handle(key, ModifierKeys.None, input));
            foreach (var input in new object[] { new TextBox(), new PasswordBox(), new RichTextBox(), new ComboBox { IsEditable = true } })
            foreach (var key in new[] { Key.V, Key.C, Key.X, Key.Z }) Assert.False(Handle(key, ModifierKeys.Control, input));
            foreach (var modifiers in new[] { ModifierKeys.Alt | ModifierKeys.Control, ModifierKeys.Shift | ModifierKeys.Control, ModifierKeys.Windows | ModifierKeys.Control })
            foreach (var key in new[] { Key.D1, Key.NumPad7, Key.F, Key.F5, Key.OemComma }) Assert.False(Handle(key, modifiers));
            Navigate("StatusPanel"); DesktopFixture.Layout(window, 1180, 760);
            var check = (Button)window.FindName("CheckNowButton"); check.IsEnabled = true;
            Assert.True(Handle(Key.F5, ModifierKeys.None, new TextBox())); Assert.Equal(1, checks);
            Assert.False(Handle(Key.F5, ModifierKeys.None, new TextBox { AcceptsReturn = true }));
            Assert.False(Handle(Key.F5, ModifierKeys.None, new RichTextBox()));
            check.IsEnabled = false; Assert.False(Handle(Key.F5, ModifierKeys.None));
            foreach (var page in new[] { "WifiPanel", "ToolsPanel", "OptimizationPanel", "ConfigurationWorkspace", "PolicyPanel", "ReportsWorkspace", "SettingsPanel" })
            {
                Navigate(page);
                check.IsEnabled = true;
                Assert.True(Handle(Key.F5, ModifierKeys.None));
                check.IsEnabled = false;
                Assert.False(Handle(Key.F5, ModifierKeys.None));
            }
            Assert.Equal(8, checks);
            Assert.False(Handle(Key.F, ModifierKeys.Control));
            Navigate("WifiPanel"); DesktopFixture.Layout(window, 1180, 760);
            var search = (TextBox)window.FindName("NearbySearchTextBox"); search.Text = "Lab";
            Assert.True(Handle(Key.F, ModifierKeys.Control)); Assert.Equal("Lab", search.SelectedText);
            Navigate("LogPanel"); DesktopFixture.Layout(window, 1180, 760);
            search = (TextBox)window.FindName("LogSearchTextBox"); search.Text = "error";
            Assert.True(Handle(Key.F, ModifierKeys.Control)); Assert.Equal("error", search.SelectedText);
            Navigate("IncidentPanel"); Assert.False(Handle(Key.F, ModifierKeys.Control));
        });
    }

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    public void 首次引导与实际导航和按钮一致(string language)
    {
        var localizer = new Localizer();
        localizer.SetLanguage(language);
        var guide = localizer.T("FirstRunGuide");
        foreach (var key in new[] { "Wifi", "RecoveryWorkspace", "StartMonitor" })
            Assert.Contains(localizer.T(key), guide);
    }

    [Theory]
    [InlineData("Dark", "zh-CN", 1180, 760)]
    [InlineData("Light", "zh-CN", 1180, 760)]
    [InlineData("Dark", "en-US", 960, 500)]
    [InlineData("Light", "en-US", 960, 500)]
    [InlineData("HighContrast", "en-US", 960, 500)]
    public void 简洁视图窄窗口与双语工作区审查(string theme, string language, double width, double height)
    {
        DesktopFixture.Run(window =>
        {
            if (theme == "HighContrast")
            {
                window.Resources.MergedDictionaries[0] = new ResourceDictionary
                { Source = new Uri("pack://application:,,,/Wpf.Ui;component/Resources/Theme/HCBlack.xaml") };
                window.Resources.MergedDictionaries.Add(AppThemePolicy.CreatePalette(Wpf.Ui.Appearance.ApplicationTheme.HighContrast));
            }
            window.MinWidth = 960; window.MinHeight = 500;
            var localizer = new Localizer(); localizer.SetLanguage(language);
            UiAuditCaptureTests.PopulateLabels(window, localizer);
            HomeViewPresentation.ApplyLanguage(window, localizer);
            ((NetGuardian.App.Views.NetworkOptimizationView)window.FindName("OptimizationPanel")).ApplyLanguage(localizer);
            var incident = new NetGuardian.App.Views.IncidentTimelineView(); incident.SetLanguage(language == "en-US");
            ((ContentControl)window.FindName("IncidentViewHost")).Content = incident;
            var settings = new AppSettings();
            HomeViewPresentation.Initialize(window, settings, localizer, edit => { edit(settings); return true; });
            void Text(string name, string value) => ((TextBlock)window.FindName(name)).Text = value;
            Text("HealthStateText", localizer.T("Healthy")); Text("SummaryText", localizer.T("NetworkHealthySummary")); Text("CurrentSsidText", "Lab Wi-Fi");
            Text("MonitorStateText", localizer.T("BackgroundMonitoring"));
            var monitor = MonitorStatusPresentation.Create(false, false, null, DateTimeOffset.UtcNow, localizer);
            Text("HeaderStateText", monitor.ActivityText);
            monitor.ApplyToggle((Button)window.FindName("MonitorToggleButton"), false, localizer);
            Text("WeeklyOutagesText", "2"); Text("WeeklyRateText", "100%");
            Text("WeeklySummaryText", localizer.T("UiLastSevenDays"));
            Text("RecentEventsEmptyText", localizer.T("NoRecentEvents"));
            ((TextBlock)window.FindName("RecentEventsEmptyText")).Visibility = Visibility.Collapsed;
            ((ListBox)window.FindName("RecentEventsList")).ItemsSource = new[] { new { TimeText = "09:41", Summary = localizer.T("NetworkHealthySummary") } };
            ((Wpf.Ui.Controls.SymbolIcon)window.FindName("HealthStateIcon")).Symbol = Wpf.Ui.Controls.SymbolRegular.Checkmark24;
            AppThemePolicy.BindBrush((Wpf.Ui.Controls.SymbolIcon)window.FindName("HealthStateIcon"), Wpf.Ui.Controls.SymbolIcon.ForegroundProperty, "StatusHealthyBrush");
            Text("SidebarUploadSpeedText", "12.4"); Text("SidebarDownloadSpeedText", "86.0");
            Text("SidebarUploadUnitText", "KiB/s"); Text("SidebarDownloadUnitText", "KiB/s");
            foreach (var (kind, latency) in new[] { ("Gateway", 2d), ("Dns", 14d), ("Https", 86d) })
            {
                DashboardPresentation.RenderTiming((TextBlock)window.FindName("Home" + kind + "Value"),
                    (TextBlock)window.FindName("Home" + kind + "Samples"), new(2, 2, 2, latency), kind, localizer);
                HomeViewPresentation.RenderRing(window, kind, new(2, 2, 2, latency), false);
            }
            var directory = Environment.GetEnvironmentVariable("NETGUARDIAN_UI_AUDIT_DIR");
            var previous = Environment.GetEnvironmentVariable("NETGUARDIAN_DESKTOP_PREVIEW_DIR");
            try
            {
                Environment.SetEnvironmentVariable("NETGUARDIAN_DESKTOP_PREVIEW_DIR", directory);
                foreach (var mode in new[] { "standard", "minimal" })
                {
                    HomeViewPresentation.Apply(window, mode, localizer);
                    PanelNavigationPresenter.Show(window, "StatusPanel", localizer);
                    DesktopFixture.Layout(window, width, height);
                    foreach (var name in new[] { "HomeViewStandardButton", "HomeViewMinimalButton", "CheckNowButton" })
                    {
                        var control = (FrameworkElement)window.FindName(name);
                        var bounds = control.TransformToAncestor(window).TransformBounds(new Rect(control.RenderSize));
                        Assert.True(bounds.Left >= 0 && bounds.Right <= width && bounds.Top >= 0 && bounds.Bottom <= height, $"{name}: {bounds}");
                    }
                    Assert.Equal(Visibility.Collapsed, ((Button)window.FindName("HomeIncidentButton")).Visibility);
                    DesktopFixture.Save(window, $"Batch3-Home-{mode}-{theme}-{language}-{width}x{height}.png");
                    if (language == "en-US") AssertNoChinese(window);
                    if (mode == "minimal" && height == 500)
                    {
                        var scroll = (ScrollViewer)window.FindName("StatusPanel"); scroll.ScrollToEnd();
                        DesktopFixture.Layout(window, width, height);
                        var link = (FrameworkElement)window.FindName("MinimalStandardLink");
                        var bounds = link.TransformToAncestor(window).TransformBounds(new Rect(link.RenderSize));
                        Assert.True(bounds.Top >= 0 && bounds.Bottom <= height, $"窄窗口的摘要卡不可达：{bounds}");
                        DesktopFixture.Save(window, $"Batch3-Home-minimal-{theme}-{language}-{width}x{height}-bottom.png");
                        scroll.ScrollToTop();
                    }
                }
                foreach (var page in new[] { "WifiPanel", "ToolsPanel", "OptimizationPanel", "ConfigurationWorkspace", "PolicyPanel", "ReportsWorkspace", "LogPanel", "SettingsPanel" })
                {
                    PanelNavigationPresenter.Show(window, page, localizer);
                    DesktopFixture.Layout(window, width, height);
                    Assert.False(((FrameworkElement)window.FindName("HomeViewSwitcher")).IsVisible);
                    if (language == "en-US") AssertNoChinese(window);
                    if (theme == "Dark" && language == "en-US") DesktopFixture.Save(window, $"Batch3-{page}-en-US.png");
                    var tabs = page switch
                    {
                        "ToolsPanel" => (TabControl)window.FindName("ToolsTabControl"),
                        "ConfigurationWorkspace" => (TabControl)window.FindName("ConfigurationTabs"),
                        "ReportsWorkspace" => (TabControl)window.FindName("ReportsTabs"),
                        _ => null
                    };
                    if (tabs is not null)
                    foreach (TabItem tab in tabs.Items)
                    {
                        tabs.SelectedItem = tab;
                        PanelNavigationPresenter.Show(window, page, localizer);
                        DesktopFixture.Layout(window, width, height);
                        if (language == "en-US") AssertNoChinese(window);
                        if (theme == "Dark" && language == "en-US") DesktopFixture.Save(window, $"Batch3-{tab.Name}-en-US.png");
                    }
                }
            }
            finally { Environment.SetEnvironmentVariable("NETGUARDIAN_DESKTOP_PREVIEW_DIR", previous); }
        }, theme == "Light" ? Wpf.Ui.Appearance.ApplicationTheme.Light : Wpf.Ui.Appearance.ApplicationTheme.Dark);
    }

    private static void AssertNoChinese(Window window)
    {
        var residual = DesktopFixture.Descendants(window).OfType<FrameworkElement>().Where(e => e.IsVisible)
            .SelectMany(e => new[]
            {
                (e is TextBlock text ? text.Text : null), (e as ContentControl)?.Content as string,
                e.ToolTip as string, AutomationProperties.GetName(e)
            }.Where(value => value is not null && Regex.IsMatch(value, "[\u4e00-\u9fff]")).Select(value => $"{e.Name}: {value}"));
        Assert.True(!residual.Any(), string.Join("\n", residual));
    }

    [Fact]
    public void 简洁视图跟随隐藏标准控件的数据且诊断按钮共用同一入口()
    {
        using var stream = typeof(BatchThreeTests).Assembly.GetManifestResourceStream("MainWindow.xaml")!;
        var document = System.Xml.Linq.XDocument.Load(stream);
        System.Xml.Linq.XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        foreach (var kind in new[] { "Gateway", "Dns", "Https" })
        {
            var target = document.Descendants().Single(e => (string?)e.Attribute(xaml + "Name") == "Minimal" + kind + "Link");
            var standard = document.Descendants().Single(e => (string?)e.Attribute(xaml + "Name") == "Home" + kind + "Link");
            Assert.Equal((string?)standard.Attribute("Click"), (string?)target.Attribute("Click"));
            Assert.Equal("OpenDiagnostics_Click", (string?)target.Attribute("Click"));
            Assert.Equal(kind, (string?)target.Attribute("Tag"));
        }
        DesktopFixture.Run(window =>
        {
            HomeViewPresentation.Apply(window, "minimal", new Localizer());
            var health = (TextBlock)window.FindName("HealthStateText"); health.Text = "Recovering";
            var recent = (ListBox)window.FindName("RecentEventsList");
            var events = new System.Collections.ObjectModel.ObservableCollection<object> { new { Summary = "Connection restored" } };
            recent.ItemsSource = events;
            DesktopFixture.Layout(window, 1180, 760);
            Assert.Equal("Recovering", ((TextBlock)window.FindName("MinimalHealthText")).Text);
            Assert.Equal("Connection restored", ((TextBlock)window.FindName("MinimalRecentEventText")).Text);
            events.Clear(); events.Add(new { Summary = "New check completed" });
            DesktopFixture.Layout(window, 1180, 760);
            Assert.Equal("New check completed", ((TextBlock)window.FindName("MinimalRecentEventText")).Text);
            foreach (var kind in new[] { "Gateway", "Dns", "Https" })
            {
                ((TextBlock)window.FindName("Home" + kind + "Value")).Text = "123 ms";
                DesktopFixture.Layout(window, 1180, 760);
                var button = (Button)window.FindName("Minimal" + kind + "Link");
                Assert.Contains(DesktopFixture.Descendants(button).OfType<TextBlock>(), text => text.Text == "123 ms");
            }
        });
    }

    [Fact]
    public void 子视图重复切换语言时静态和动态文本同步刷新()
    {
        DesktopFixture.Run(window =>
        {
            var incident = new NetGuardian.App.Views.IncidentTimelineView();
            var optimization = (NetGuardian.App.Views.NetworkOptimizationView)window.FindName("OptimizationPanel");
            var localizer = new Localizer();
            foreach (var language in new[] { "en-US", "zh-CN", "en-US" })
            {
                localizer.SetLanguage(language);
                incident.SetLanguage(language == "en-US");
                optimization.ApplyLanguage(localizer);
                HomeViewPresentation.ApplyLanguage(window, localizer);
                Assert.Equal(localizer.T("ObsRecoveryOutcomes").Replace("{0}", "0").Replace("{1}", "0").Replace("{2}", "0"), ((TextBlock)incident.FindName("ObsRecoveryOutcomesText")).Text);
                Assert.Equal(localizer.T("ObservabilityHeading"), ((TextBlock)incident.FindName("ObservabilityHeading")).Text);
                Assert.Equal(localizer.T("OptimizationBaselineMenu"), ((TextBlock)optimization.FindName("BaselineMenuLabel")).Text);
                Assert.Equal(localizer.T("HomeViewSwitchStandard"), ((Button)window.FindName("MinimalStandardLink")).Content);
                var command = Assert.IsType<RoutedUICommand>(Assert.IsType<KeyBinding>(incident.InputBindings[0]).Command);
                Assert.Equal(localizer.T("IncidentAllLogs"), command.Text);
            }
        });
    }
}
