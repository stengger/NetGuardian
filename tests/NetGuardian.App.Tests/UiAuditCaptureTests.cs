using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Models;
using Xunit;

namespace NetGuardian.App.Tests;

// 显式设置输出目录才生成审查矩阵；不加载主窗口业务代码、不访问网络或用户配置。
[Collection("WPF 桌面")]
public sealed class UiAuditCaptureTests
{
    [Theory]
    [InlineData(Wpf.Ui.Appearance.ApplicationTheme.Dark)]
    [InlineData(Wpf.Ui.Appearance.ApplicationTheme.Light)]
    public void 首页指标与诊断入口在明暗主题下均完整可见(Wpf.Ui.Appearance.ApplicationTheme theme)
    {
        DesktopFixture.Run(window =>
        {
            PopulateLabels(window);
            var localizer = new Localizer();
            void Text(string name, string value) => ((TextBlock)window.FindName(name)).Text = value;
            var nav = (PanelNavigationView)window.FindName("RootNavigation");
            nav.SelectionChanged += (_, _) => PanelNavigationPresenter.Show(window, (nav.SelectedItem as PanelNavigationItem)?.Tag as string, localizer);
            nav.SelectPanel("StatusPanel");
            // 示例数据仅用于离屏渲染，固定组数便于发现点击区域或文字裁切。
            Text("HealthStateText", localizer.T("Healthy"));
            var healthIcon = (Wpf.Ui.Controls.SymbolIcon)window.FindName("HealthStateIcon");
            healthIcon.Symbol = Wpf.Ui.Controls.SymbolRegular.Checkmark24;
            Text("HeaderStateText", localizer.T("BackgroundMonitoring")); Text("MonitorStateText", localizer.T("BackgroundMonitoring"));
            Text("SummaryText", "网关、DNS 和 HTTPS 检查均已通过。"); Text("CurrentSsidText", "Lab Wi-Fi");
            Text("NextCheckText", "45 s"); Text("FailureStreakText", "0");
            Text("WeeklySummaryText", "近 7 天共记录 2 次断网，两次均已恢复。"); Text("WeeklyOutagesText", "2"); Text("WeeklyRateText", "100%");
            Text("SidebarUploadSpeedText", "12.4"); Text("SidebarDownloadSpeedText", "86.0");
            Text("SidebarUploadUnitText", "KiB/s"); Text("SidebarDownloadUnitText", "KiB/s");
            foreach (var (name, value) in new[] { ("Gateway", "2 ms"), ("Dns", "14 ms"), ("Https", "86 ms") })
            {
                Text($"Home{name}Value", value); Text($"Home{name}Samples", "2 / 2 个样本成功");
            }
            AppThemePolicy.BindBrush((TextBlock)window.FindName("HealthStateText"), TextBlock.ForegroundProperty, "StatusHealthyBrush");
            AppThemePolicy.BindBrush(healthIcon, Wpf.Ui.Controls.SymbolIcon.ForegroundProperty, "StatusHealthyBrush");
            ((System.Windows.Shapes.Ellipse)window.FindName("StatusDot")).SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "StatusHealthyBrush");
            ((ListBox)window.FindName("RecentEventsList")).ItemsSource = new[] { new { TimeText = "09:41", Summary = "连接正常，后台守护继续监控。" } };
            ((TextBlock)window.FindName("RecentEventsEmptyText")).Visibility = Visibility.Collapsed;
            DesktopFixture.Layout(window, 1180, 760);
            var metrics = new[] { "Gateway", "Dns", "Https" }.Select(name => (Button)window.FindName($"Home{name}Link")).ToArray();
            foreach (var metric in metrics)
            {
                var bounds = metric.TransformToAncestor(window).TransformBounds(new Rect(metric.RenderSize));
                Assert.InRange(bounds.Right, 1, window.ActualWidth); Assert.InRange(bounds.Bottom, 1, window.ActualHeight);
                Assert.Equal(metrics[0].ActualHeight, metric.ActualHeight);
            }
            HomeViewPresentation.Apply(window, "standard", localizer);
            var now = DateTimeOffset.Now;
            MonitorStatusPresentation.Create(false, false, new(1, now, now, "Monitoring", false), now, localizer)
                .ApplyToggle((Button)window.FindName("MonitorToggleButton"), false, localizer);
            Text("HealthStateText", localizer.T("ConnectedHighLatency"));
            healthIcon.Symbol = Wpf.Ui.Controls.SymbolRegular.Warning24;
            AppThemePolicy.BindBrush(healthIcon, Wpf.Ui.Controls.SymbolIcon.ForegroundProperty, "StatusWarningBrush");
            AppThemePolicy.BindBrush((TextBlock)window.FindName("HealthStateText"), TextBlock.ForegroundProperty, "StatusWarningBrush");
            Text("HomeHttpsValue", "736 ms");
            AppThemePolicy.BindBrush((TextBlock)window.FindName("HomeHttpsValue"), TextBlock.ForegroundProperty, "StatusWarningBrush");
            Text("HomeDnsSamples", "历史数据（已过期） · 12 分钟前");
            AppThemePolicy.BindBrush((TextBlock)window.FindName("HomeDnsValue"), TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
            Text("SidebarCompactUploadText", "1023Mi"); Text("SidebarCompactDownloadText", "65Ki");
            Text("SummaryText", "轻量公网检测正常，本轮未执行网关和独立 DNS 诊断。");
            Text("ReportContextText", "后台守护检查 · 轻量检测 · 2026-12-12 19:55:10");
            ((TextBlock)window.FindName("ReportContextText")).Visibility = Visibility.Visible;
            ((Button)window.FindName("HomeIncidentButton")).Content = "2026-12-11 21:42:55 · Lab Wi-Fi · 恢复动作后公网验证通过 · 观测 48 秒";
            var events = (ListBox)window.FindName("RecentEventsList");
            events.ItemsSource = Enumerable.Range(1, 6).Select(i => new
            {
                TimeText = $"2026-12-11 21:4{7-i}:55", Summary = $"示例事件 {i} · 连接正常，后台守护继续监控。"
            }).ToArray();
            foreach (var expanded in new[] { false, true })
            {
                nav.IsPaneOpen = expanded;
                DesktopFixture.Layout(window, 1178, 758);
                UiTransitionWait.Settle(window);
                Assert.True(expanded ? nav.ActualWidth >= 200 : nav.ActualWidth <= 56, $"侧栏宽度 {nav.ActualWidth}");
                DesktopFixture.Save(window, $"首页-{theme}-{expanded}.png");
                var scroll = (ScrollViewer)window.FindName("StatusPanel");
                Assert.True(scroll.ScrollableHeight == 0, $"概览内容高度 {scroll.ExtentHeight}，可用高度 {scroll.ViewportHeight}");
                Assert.Equal(Visibility.Collapsed, scroll.ComputedVerticalScrollBarVisibility);
                var last = (ListBoxItem)events.ItemContainerGenerator.ContainerFromIndex(5);
                Assert.InRange(last.TransformToAncestor(scroll).TransformBounds(new Rect(last.RenderSize)).Bottom, 1, scroll.ActualHeight);
                Assert.True(((Button)window.FindName("WeeklyIncidentsButton")).IsVisible);
                Assert.True(((Button)window.FindName("HomeLogsButton")).IsVisible);
                if (expanded) continue;
                var rate = (TextBlock)window.FindName("SidebarCompactUploadText");
                Assert.InRange(rate.TransformToAncestor(nav).TransformBounds(new Rect(rate.RenderSize)).Right, 1, nav.ActualWidth);
                var dot = (System.Windows.Shapes.Ellipse)window.FindName("StatusDot");
                Assert.Same(window.FindResource("StatusHealthyBrush"), dot.Fill);
                foreach (var element in new FrameworkElement[] { dot, (Image)window.FindName("SidebarBrandIcon") })
                {
                    var bounds = element.TransformToAncestor(nav).TransformBounds(new Rect(element.RenderSize));
                    Assert.True(element.IsVisible && Math.Abs(bounds.Left + bounds.Width / 2 - nav.ActualWidth / 2) <= 1,
                        $"{element.Name} 未居中，位置 {bounds}，侧栏宽 {nav.ActualWidth}");
                }
            }
            DesktopFixture.Save(window, $"首页-{theme}.png");
            var failures = (TextBlock)window.FindName("FailureStreakText");
            Assert.Same(window.FindResource("TextFillColorSecondaryBrush"), failures.Foreground);
            failures.Text = "1";
            UiTransitionWait.Settle(window);
            Assert.Same(window.FindResource("StatusWarningBrush"), failures.Foreground);
            Assert.True(nav.SelectPanel("ToolsPanel"));
            Assert.Equal("ToolsPanel", Assert.IsType<PanelNavigationItem>(nav.SelectedItem).Tag);
            Text("QualityStateText", localizer.T("Healthy")); Text("QualityPassedText", "6 / 6 项检查通过 · Lab Wi-Fi");
            foreach (var (name, value) in new[] { ("Gateway", "2 ms"), ("Dns", "14 ms"), ("Https", "86 ms") })
            {
                Text($"Quality{name}Value", value); Text($"Quality{name}Samples", "2 / 2 个样本成功");
            }
            ((DataGrid)window.FindName("QualityProbeGrid")).ItemsSource = new[]
            {
                new { Name = "网关 Ping", ResultText = "通过", LatencyText = "2 ms", Detail = "网关可达" },
                new { Name = "DNS 查询", ResultText = "通过", LatencyText = "14 ms", Detail = "域名解析成功" },
                new { Name = "HTTPS 响应", ResultText = "通过", LatencyText = "86 ms", Detail = "收到响应" }
            };
            DesktopFixture.ShowQualityReport(window);
            DesktopFixture.Layout(window, 1180, 760);
            Assert.True(((Button)window.FindName("QualityRunButton")).IsVisible);
            Assert.False(((Button)window.FindName("CheckNowButton")).IsVisible);
            DesktopFixture.Save(window, $"网络诊断-{theme}.png");
        }, theme);
    }

    [Theory]
    [InlineData("Dark")]
    [InlineData("Light")]
    [InlineData("HighContrast")]
    public void 生成弹窗提示和交互状态审查图(string theme)
    {
        var directory = Environment.GetEnvironmentVariable("NETGUARDIAN_UI_AUDIT_DIR");
        if (string.IsNullOrWhiteSpace(directory)) return;
        DesktopFixture.Run(window =>
        {
            if (theme == "HighContrast")
                window.Resources.MergedDictionaries[0] = new ResourceDictionary
                { Source = new Uri("pack://application:,,,/Wpf.Ui;component/Resources/Theme/HCBlack.xaml") };
            window.Resources.MergedDictionaries.Add(AppThemePolicy.CreatePalette(Enum.Parse<Wpf.Ui.Appearance.ApplicationTheme>(theme)));
            PopulateLabels(window);
            Populate(window, 36, "zh-CN");
            DesktopFixture.ShowPage(window, "WifiPanel");
            DesktopFixture.Layout(window, 1180, 758);
            var host = (FrameworkElement)window.FindName("RootSnackbar");
            foreach (var severity in new[] { "Success", "Info", "Warning", "Danger" })
            {
                host.GetType().GetMethod("ShowMessage")!.Invoke(host, new object?[]
                    { "审查提示", "审查摘要\n" + string.Join("\n", Enumerable.Repeat("完整详情用于检查多行滚动和键盘可达性。", 10)), severity, null, null, null });
                DesktopFixture.Layout(window, 1180, 758);
                var card = DesktopFixture.Descendants(host).OfType<Border>().Single(b => b.Name == "FeedbackCard");
                // 截取稳定终态，避免把入场动画第一帧误报为文字对比度缺陷。
                card.BeginAnimation(UIElement.OpacityProperty, null);
                card.Opacity = 1;
                card.RenderTransform = Transform.Identity;
                foreach (var expanded in new[] { false, true })
                {
                    DesktopFixture.Descendants(card).OfType<Expander>().Single().IsExpanded = expanded;
                    DesktopFixture.Layout(window, 1180, 758);
                    Save(window, directory, $"Feedback-{theme}-{severity}-{expanded}.png", 1);
                }
                DesktopFixture.Descendants(card).OfType<Button>().Single(b => b.Name == "FeedbackClose")
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                UiTransitionWait.Settle(window);
            }
            var localizer = new Localizer();
            foreach (var kind in new[] { "Form", "Confirm", "Danger", "ThreeActions" })
            {
                var dialog = kind == "Form" ? (FluentDialogWindow)new AddWifiDialog(localizer,
                    new WifiNetwork("审查网络-ABCDEFGHIJKLMNOPQRSTUVWXYZ", 80, "WPA2-Personal", "CCMP", true, true)) { Owner = window }
                    : DialogPresentation.Create(window, "审查确认", string.Join("\n", Enumerable.Repeat("这是隔离审查内容，不执行网络操作。", 8)),
                        localizer.T("Save"), localizer.T("Cancel"), kind == "ThreeActions" ? localizer.T("Close") : null,
                        dangerous: kind == "Danger", defaultCancel: kind == "Danger");
                foreach (var dictionary in window.Resources.MergedDictionaries) dialog.Resources.MergedDictionaries.Add(dictionary);
                dialog.WindowStartupLocation = WindowStartupLocation.Manual;
                dialog.Left = -20000;
                dialog.ShowActivated = false;
                try
                {
                    TestDesktopWindow.Show(dialog); dialog.UpdateLayout();
                    foreach (var scale in new[] { 1d, 1.25d, 1.5d }) Save(dialog, directory, $"Dialog-{kind}-{theme}-{scale * 100:0}.png", scale);
                }
                finally { dialog.Close(); }
            }
        }, theme == "Light" ? Wpf.Ui.Appearance.ApplicationTheme.Light : Wpf.Ui.Appearance.ApplicationTheme.Dark);
    }

    public static IEnumerable<object[]> Cases =>
        from theme in new[] { "Dark", "Light", "HighContrast" }
        from language in new[] { "zh-CN", "en-US" }
        from size in new[] { (960d, 500d), (1040d, 660d), (1180d, 758d), (1600d, 1000d) }
        from count in new[] { 0, 3, 36 }
        select new object[] { theme, language, size.Item1, size.Item2, count };

    [Theory]
    [MemberData(nameof(Cases))]
    public void 生成隔离审查矩阵(string theme, string language, double width, double height, int count)
    {
        var directory = Environment.GetEnvironmentVariable("NETGUARDIAN_UI_AUDIT_DIR");
        if (string.IsNullOrWhiteSpace(directory)) return;
        DesktopFixture.Run(window =>
        {
            if (theme == "HighContrast")
                window.Resources.MergedDictionaries[0] = new ResourceDictionary
                { Source = new Uri("pack://application:,,,/Wpf.Ui;component/Resources/Theme/HCBlack.xaml") };
            window.Resources.MergedDictionaries.Add(AppThemePolicy.CreatePalette(Enum.Parse<Wpf.Ui.Appearance.ApplicationTheme>(theme)));
            ((Panel)window.Content).Background = (Brush)window.FindResource("ApplicationBackgroundBrush");
            var localizer = new Localizer();
            localizer.SetLanguage(language);
            PopulateLabels(window, localizer);
            Populate(window, count, language);
            foreach (var page in new[] { "StatusPanel", "WifiPanel", "QualityPanel", "ToolsPanel", "OptimizationPanel", "DnsPanel", "NetworkPanel", "PolicyPanel", "ReportsWorkspace", "LogPanel", "DiagnosticReportTab", "HostsConfigTab", "ConfigDiffTab", "MultiTargetToolsTab", "UnattendedHealthToolsTab", "SettingsPanel" })
            {
                DesktopFixture.ShowPage(window, page);
                DesktopFixture.Layout(window, width, height);
                foreach (var scale in new[] { 1d, 1.25d, 1.5d })
                    Save(window, directory, $"{page}-{theme}-{language}-{width}x{height}-n{count}-{scale * 100:0}.png", scale);
                if (page is "ToolsPanel" or "ReportsWorkspace" && count == 3)
                {
                    var tabs = (TabControl)window.FindName(page == "ReportsWorkspace" ? "ReportsTabs" : "ToolsTabControl");
                    for (var i = 1; i < tabs.Items.Count; i++)
                    {
                        tabs.SelectedIndex = i;
                        DesktopFixture.ShowPage(window, page);
                        DesktopFixture.Layout(window, width, height);
                        Save(window, directory, $"{page}-Tab{i}-{theme}-{width}x{height}.png", 1);
                    }
                    tabs.SelectedIndex = 0;
                }
            }
        }, theme == "Light" ? Wpf.Ui.Appearance.ApplicationTheme.Light : Wpf.Ui.Appearance.ApplicationTheme.Dark);
    }

    internal static void PopulateLabels(Window window, Localizer? language = null)
    {
        var localizer = language ?? new Localizer();
        DesktopFixture.SetLabels(window, localizer);
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/NetGuardian.App"));
        // 只读取现有本地化赋值，不执行窗口构造器、事件或业务刷新。
        foreach (var source in Directory.EnumerateFiles(root, "MainWindow*.cs"))
        foreach (Match match in Regex.Matches(File.ReadAllText(source), "(\\w+)\\.(Text|Content|Header|ToolTip) = _localizer\\.T\\(\"([^\"]+)\"\\);"))
        {
            var target = window.FindName(match.Groups[1].Value);
            var value = localizer.T(match.Groups[3].Value);
            if (target is FrameworkElement element && match.Groups[2].Value == "ToolTip") element.ToolTip = value;
            else if (target is HeaderedItemsControl items && match.Groups[2].Value == "Header") items.Header = value;
            else if (target is TextBlock text && match.Groups[2].Value == "Text") text.Text = value;
            else if (target is HeaderedContentControl header && match.Groups[2].Value == "Header") header.Header = value;
            else if (target is ContentControl content && match.Groups[2].Value == "Content") content.Content = value;
            else if (target is DataGridColumn column && match.Groups[2].Value == "Header") column.Header = value;
        }
        var sources = string.Join("\n", Directory.EnumerateFiles(root, "MainWindow*.cs").Select(File.ReadAllText));
        foreach (Match match in Regex.Matches(sources, @"SetTooltip\((\w+), ""([^""]+)""\)"))
            if (window.FindName(match.Groups[1].Value) is FrameworkElement target) target.ToolTip = localizer.T(match.Groups[2].Value);
        foreach (Match match in Regex.Matches(sources, @"AutomationProperties.SetName\((\w+), _localizer.T\(""([^""]+)""\)\)"))
            if (window.FindName(match.Groups[1].Value) is DependencyObject target) System.Windows.Automation.AutomationProperties.SetName(target, localizer.T(match.Groups[2].Value));
        foreach (Match match in Regex.Matches(sources, @"Resources\[""([^""]+)""\] = _localizer.T\(""([^""]+)""\)"))
            window.Resources[match.Groups[1].Value] = localizer.T(match.Groups[2].Value);
        foreach (Match match in Regex.Matches(sources, @"\(\(ComboBoxItem\)(\w+).Items\[(\d+)\]\).Content = _localizer.T\(""([^""]+)""\)"))
            ((ComboBoxItem)((ComboBox)window.FindName(match.Groups[1].Value)).Items[int.Parse(match.Groups[2].Value)]).Content = localizer.T(match.Groups[3].Value);
        ((TextBlock)window.FindName("WifiRecoverySummaryText")).Text = string.Format(localizer.T("WifiRecoverySummary"), 0, 0, "—");
        WifiWorkspacePresentation.ApplyScanStatus(window, string.Format(localizer.T("WifiLastScan"), "—"), "", false);
        HomeViewPresentation.ApplyLanguage(window, localizer);
        ((NetGuardian.App.Views.PeerDiagnosticsView)window.FindName("PeerView")).SetLanguage(localizer.Language == "en-US");
        ((NetGuardian.App.Views.SpeedTestView)window.FindName("SpeedView")).Update(new NetGuardian.Core.Network.SpeedTestSession(), localizer, TimeSpan.Zero);
        ((TextBlock)window.FindName("HealthStateText")).Text = localizer.T("NotChecked");
        ((TextBlock)window.FindName("CurrentWifiNameText")).Text = localizer.T("NotChecked");
        ((TextBlock)window.FindName("CurrentWifiSelectionText")).Text = localizer.T("SelectWifiFirst");
    }

    private static void Populate(Window window, int count, string language)
    {
        var english = language.Equals("en-US", StringComparison.OrdinalIgnoreCase);
        var networkPrefix = english ? "Audit network" : "审查网络";
        var adapterPrefix = english ? "Audit adapter" : "审查适配器";
        var connected = english ? "Connected" : "已连接";
        var wifi = "Wi-Fi";
        var logPrefix = english ? "Audit event" : "审查记录";
        ((DataGrid)window.FindName("NearbyGrid")).ItemsSource = Enumerable.Range(1, count).Select(i => new
        {
            Ssid = $"{networkPrefix}-{i:D2}-Long-Name-ABCDEFGHIJKLMNOPQRSTUVWXYZ", SignalPercent = 85 - i,
            Authentication = "WPA2-Personal", PriorityBadge = ""
        }).ToArray();
        ((DataGrid)window.FindName("ProfileGrid")).ItemsSource = Enumerable.Range(1, count).Select(i => new WifiProfile
        { Ssid = $"{networkPrefix}-{i:D2}-Long-Name-ABCDEFGHIJKLMNOPQRSTUVWXYZ", Enabled = i % 3 != 0, Priority = i }).ToArray();
        foreach (var name in new[] { "NearbyEmptyText", "ProfileEmptyText" })
            if (window.FindName(name) is UIElement empty) empty.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var logs = new EventLogStore(new Localizer());
        for (var i = 0; i < count * 10; i++) logs.Add($"{logPrefix} {i}: 2001:0db8:abcd:1234:5678:90ab:cdef:1234\nFull diagnostic details retained.", UiLogLevel.Error, UiLogSource.Network);
        ((DataGrid)window.FindName("LogGrid")).ItemsSource = logs.Entries;
        EventLogPresentation.UpdateEmptyActions(window, count * 10, count * 10);
        foreach (var name in new[] { "DnsGrid", "AdapterGrid", "IpInfoGrid" })
            if (window.FindName(name) is DataGrid grid)
                grid.ItemsSource = Enumerable.Range(1, count).Select(i => new
                {
                    Name = $"{adapterPrefix} {i}", Adapter = $"{adapterPrefix} {i}", Type = wifi, Status = connected, LinkState = "Up",
                    Ipv4 = "192.0.2.100", Gateway = "192.0.2.1", Servers = "2001:0db8:abcd:1234:5678:90ab:cdef:1234", DnsServers = "2001:0db8:abcd:1234:5678:90ab:cdef:1234", Source = "DHCP",
                    Value = "2001:0db8:abcd:1234:5678:90ab:cdef:1234"
                }).ToArray();
        foreach (var name in new[] { "DnsEmptyText", "AdapterEmptyText" })
            ((UIElement)window.FindName(name)).Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    internal static void Save(Window window, string directory, string name, double scale)
    {
        Directory.CreateDirectory(directory);
        // 输出像素密度模拟，不宣称改变系统 DPI 或验证跨屏 WM_DPICHANGED。
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth * scale),
            (int)Math.Ceiling(window.ActualHeight * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(directory, name));
        encoder.Save(file);
        Assert.True(file.Length > 0);
    }
}
