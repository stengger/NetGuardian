using System;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using NetGuardian.App.Presentation;
using NetGuardian.App.Views;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Models;
using NetGuardian.Core.Optimization;
using NetGuardian.Core.Wifi;
using Wpf.Ui.Appearance;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class NetworkOptimizationViewTests
{
    [Fact]
    public void 实测更新可切换中英文和主题且小窗内容可滚动()
    {
        DesktopFixture.Run(window =>
        {
            Assert.Equal(ApartmentState.STA, Thread.CurrentThread.GetApartmentState());
            DesktopFixture.ShowPage(window, "OptimizationPanel");
            var view = Assert.IsType<NetworkOptimizationView>(window.FindName("OptimizationPanel"));
            T Element<T>(string name) => Assert.IsType<T>(view.FindName(name));
            var connection = new WifiConnectionInfo(true, true, "家庭", RadioType: "802.11ax", Band: "2.4 GHz", Channel: 6,
                ReceiveRateMbps: 720, TransmitRateMbps: 648, Bssid: "AA:BB:CC:DD:EE:FF");
            var entries = new WifiBssEntry[]
            {
                new("家庭", connection.Bssid!, "2.4 GHz", 2437, 6, 6, 20, 6, 6, -55, 95, "HE", true),
                new("邻居", "11:22:33:44:55:66", "2.4 GHz", 2442, 7, 7, 20, 7, 7, -54, 95, "HE", false)
            };
            var spectrum = new ChannelSpectrumAnalyzer().Analyze(entries, connection);
            BurstPingSample[] current = [new(1, TimeSpan.Zero, 2), new(2, TimeSpan.FromMilliseconds(100), 4)];
            BurstPingSample[] baseline = [new(1, TimeSpan.Zero, 5), new(2, TimeSpan.FromMilliseconds(100), 15)];
            var dns = new DnsBenchmarkResult(DateTimeOffset.UnixEpoch, "example.com",
                [new("1.1.1.1", "Cloudflare", false, 3, 3, 0, 12, 8, 16)], null);
            var assessment = new WifiOptimizationAdvisor().Assess(connection, spectrum, null, dns);
            var snapshot = assessment.CreateSnapshot() with { GatewaySamples = current, GatewayAvgMs = 3, GatewayMaxMs = 4 };
            view.SetResults(assessment, new(snapshot with { GatewaySamples = baseline, GatewayAvgMs = 10, GatewayMaxMs = 15 }, snapshot));
            DesktopFixture.Layout(window, 1040, 660);

            Assert.Equal("2.4 GHz", view.SelectedBand);
            Assert.Contains("2.4 GHz", Element<TextBlock>("BandValue").Text);
            Assert.Equal("Wi-Fi 6", Element<TextBlock>("LinkValue").Text);
            Assert.Contains("70.0%", Element<TextBlock>("LatencyDetail").Text);
            Assert.NotEmpty(Element<Canvas>("SpectrumCanvas").Children.OfType<Polygon>());
            Assert.Equal(9, Element<StackPanel>("ComparisonRows").Children.Count);
            var canvas = Element<Canvas>("GatewayCanvas");
            var before = canvas.Children.OfType<Polyline>().Single(line => line.Points.Count == 2 &&
                line.StrokeThickness == 2 && Equals(line.Stroke, view.FindResource(OptimizationChartPresenter.BaselineBrush)));
            var old = before.Stroke;
            window.Resources.MergedDictionaries.Add(AppThemePolicy.CreatePalette(ApplicationTheme.Light));
            window.UpdateLayout();
            Assert.NotSame(old, before.Stroke);
            Assert.Equal(view.FindResource(OptimizationChartPresenter.BaselineBrush), before.Stroke);
            window.Resources.MergedDictionaries.Add(AppThemePolicy.CreatePalette(ApplicationTheme.HighContrast));
            window.UpdateLayout();
            Assert.Equal(view.FindResource(OptimizationChartPresenter.BaselineBrush), before.Stroke);

            var localizer = new Localizer();
            localizer.SetLanguage("en-US");
            view.ApplyLanguage(localizer);
            view.SetProgress(true, "OptimizationSampling", 18, 40);
            Assert.Contains("18/40", Element<TextBlock>("StatusText").Text);
            Assert.False(Element<Button>("RunButton").IsEnabled);
            Assert.True(Element<Button>("CancelButton").IsVisible);
            Assert.Equal("Run health check", Element<Button>("RunButton").Content);
            Assert.Equal("Before and after measurements", Element<TextBlock>("ComparisonHeading").Text);
            view.SetProgress(false, "OptimizationCancelled");
            Assert.Equal("Health check canceled.", Element<TextBlock>("StatusText").Text);
            Assert.True(Element<Button>("RunButton").IsEnabled);
            localizer.SetLanguage("zh-CN");
            view.ApplyLanguage(localizer);
            Assert.Equal("体检已取消。", Element<TextBlock>("StatusText").Text);
            DesktopFixture.Layout(window, 1040, 660);
            var scroll = Element<ScrollViewer>("OptimizationScrollViewer");
            Assert.True(scroll.ScrollableHeight > 0);
            Assert.Equal(0, scroll.ScrollableWidth);
            var exportMenu = Element<Button>("ExportMenuButton");
            exportMenu.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            try
            {
                var exportItem = Assert.IsType<MenuItem>(exportMenu.ContextMenu.Items[1]);
                Assert.True(exportItem.IsVisible && exportItem.ActualWidth > 0);
                Assert.Same(Element<MenuItem>("ExportMenuItem"), exportItem);
                Assert.Equal(localizer.T("OptimizationExport"), exportItem.Header);
            }
            finally { exportMenu.ContextMenu.IsOpen = false; }
        });
    }

    [Fact]
    public void 漫游结果恢复且网卡参数遵循管理员和有线兜底状态()
    {
        DesktopFixture.Run(window =>
        {
            Assert.Equal(ApartmentState.STA, Thread.CurrentThread.GetApartmentState());
            DesktopFixture.ShowPage(window, "OptimizationPanel");
            var view = Assert.IsType<NetworkOptimizationView>(window.FindName("OptimizationPanel"));
            T Element<T>(string name) => Assert.IsType<T>(view.FindName(name));
            var summary = OptimizationChartTests.RoamingResult(
                [OptimizationChartTests.RoamingReading(0, -70), OptimizationChartTests.RoamingReading(3, -50)],
                [OptimizationChartTests.RoamingEvent(3, RoamingTransitionKind.BssidSwitch)]);
            view.SetResults(null, new(LatestRoaming: summary));
            var property = new WifiAdapterTuningProperty(WifiAdapterTuningPropertyKind.PreferredBand, "PreferredBand", "Preferred Band",
                "5 GHz", "2", [new("2.4 GHz", "1"), new("5 GHz", "2")]);
            var tuning = new WifiAdapterTuningSnapshot("Wi-Fi", true, false, false,
                [property, property with { Options = [] }], [new("Wi-Fi", "PreferredBand", "1", "2.4 GHz", "Preferred Band", DateTimeOffset.UnixEpoch)]);
            view.SetTuningSnapshot(tuning);
            DesktopFixture.Layout(window, 1040, 660);

            Assert.Equal(120, view.RoamingDurationSeconds);
            Assert.Contains("不稳定", Element<TextBlock>("RoamingRatingValue").Text);
            Assert.NotEmpty(Element<Canvas>("RoamingCanvas").Children.OfType<Polyline>());
            Assert.Equal(2, Element<StackPanel>("RoamingEventRows").Children.Count);
            Assert.True(Element<MenuItem>("CopyMenuItem").IsEnabled);
            Assert.Contains("未检测到", Element<TextBlock>("TuningWiredStatus").Text);
            Assert.Equal(view.FindResource("StatusWarningBrush"), Element<TextBlock>("TuningWiredStatus").Foreground);
            Assert.Contains("仅可查看", Element<TextBlock>("TuningAdminStatus").Text);
            var rows = Element<StackPanel>("TuningRows");
            Assert.Single(rows.Children);
            Assert.False(rows.IsEnabled);
            Assert.False(Element<Button>("RestoreAllTuningButton").IsEnabled);

            view.SetTuningSnapshot(tuning with { IsAdministrator = true, HasHealthyWiredFallback = true });
            var localizer = new Localizer();
            localizer.SetLanguage("en-US");
            view.ApplyLanguage(localizer);
            Assert.Equal("Roaming stability monitor", Element<TextBlock>("RoamingHeading").Text);
            Assert.Contains("Wired", Element<TextBlock>("TuningWiredStatus").Text);
            Assert.Equal(view.FindResource("TextFillColorSecondaryBrush"), Element<TextBlock>("TuningWiredStatus").Foreground);
            Assert.True(Element<Button>("RestoreAllTuningButton").IsEnabled);
            var row = Assert.IsType<Border>(Assert.Single(rows.Children));
            var grid = Assert.IsType<Grid>(row.Child);
            var combo = Assert.Single(grid.Children.OfType<ComboBox>());
            Assert.Equal(2, combo.Items.Count);
            var info = Assert.Single(grid.Children.OfType<StackPanel>());
            Assert.Contains(info.Children.OfType<TextBlock>(), item => item.Text == "Original value: 2.4 GHz");
            var buttons = Assert.Single(grid.Children.OfType<WrapPanel>());
            var apply = Assert.Single(buttons.Children.OfType<Button>(), button => Equals(button.Content, "Apply"));
            Assert.False(apply.IsEnabled);
            combo.SelectedIndex = 0;
            Assert.True(apply.IsEnabled);
            Assert.Contains(buttons.Children.OfType<Button>(), button => Equals(button.Content, "Restore") && button.IsEnabled);

            view.SetRoamingProgress(true, "RoamingProgress", 20, 120, 10, 2, 1, 0);
            Assert.Contains("20/120", Element<TextBlock>("RoamingStatus").Text);
            Assert.False(Element<Button>("RunButton").IsEnabled);
            Assert.False(Element<Button>("InspectTuningButton").IsEnabled);
            Assert.True(Element<Button>("StopRoamingButton").IsEnabled);
            Assert.True(Element<Button>("CancelRoamingButton").IsEnabled);
            DesktopFixture.Layout(window, 1040, 660);
            Assert.Equal(0, Element<ScrollViewer>("OptimizationScrollViewer").ScrollableWidth);
        });
    }

    [Theory]
    [InlineData("zh-CN", "2～5 秒", "远程会话可能短暂中断", "自动保存原值备份")]
    [InlineData("en-US", "2–5 seconds", "remote session may briefly disconnect", "original value is backed up automatically")]
    public void 网卡确认按有线兜底显示双语风险(string language, string downtime, string remoteWarning, string backup)
    {
        var localizer = new Localizer();
        localizer.SetLanguage(language);
        var safe = MainWindow.BuildTuningConfirmation(localizer, "Wi-Fi", "Preferred Band → 5 GHz", true);
        var warning = MainWindow.BuildTuningConfirmation(localizer, "Wi-Fi", "Preferred Band → 5 GHz", false);
        Assert.Contains("Wi-Fi", safe);
        Assert.Contains("Preferred Band → 5 GHz", safe);
        Assert.Contains(downtime, safe);
        Assert.DoesNotContain(remoteWarning, safe);
        Assert.Contains(downtime, warning);
        Assert.Contains(remoteWarning, warning);
        Assert.Contains(backup, warning);
    }

    [Fact]
    public void 网络优化文案键包含两套完整翻译()
    {
        var localizer = new Localizer();
        string[] Keys(string language) => localizer.KeysForLanguage(language)
            .Where(key => key.StartsWith("Optimization", StringComparison.Ordinal)).Order().ToArray();
        var keys = Keys("zh-CN");
        Assert.Equal(keys, Keys("en-US"));
        Assert.Contains("OptimizationWorkspace", keys);
        Assert.Contains("OptimizationSpectrumTarget", keys);
        Assert.Contains("OptimizationDnsRestoreFirst", keys);
        Assert.All(Enum.GetValues<OptimizationMetric>(), metric => Assert.Contains("Optimization" + metric, keys));
        Assert.All(Enum.GetValues<RoamingStabilityRating>(), rating => Assert.Contains("OptimizationRoamingRating" + rating, keys));
        Assert.All(Enum.GetValues<RoamingTransitionKind>(), kind => Assert.Contains("OptimizationRoamingEvent" + kind, keys));
        Assert.All(Enum.GetValues<WifiAdapterTuningPropertyKind>(), kind => Assert.Contains("OptimizationTuningKind" + kind, keys));
        foreach (var language in localizer.SupportedLanguages)
        {
            localizer.SetLanguage(language);
            Assert.All(keys, key =>
            {
                Assert.False(string.IsNullOrWhiteSpace(localizer.T(key)));
                Assert.NotEqual(key, localizer.T(key));
            });
        }
    }

    [Theory]
    [InlineData("10.1.2.3", true)]
    [InlineData("172.31.0.1", true)]
    [InlineData("192.168.1.1", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("192.168.1.1:8080", false)]
    [InlineData("192.168.1.1@www.example.com", false)]
    [InlineData("192.168.1.1/other", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("::ffff:192.168.1.1", false)]
    [InlineData("3232235777", false)]
    public void 路由器地址只接受标准格式的私有IPv4(string input, bool expected)
    {
        Assert.Equal(expected, MainWindow.TryCreateOptimizationGatewayUri(input, out var uri));
        Assert.Equal(expected ? $"http://{input}/" : null, uri?.AbsoluteUri);
    }
}
