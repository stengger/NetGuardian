using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using NetGuardian.App.Presentation;
using NetGuardian.App.Views;
using NetGuardian.Core.Localization;
using Wpf.Ui.Appearance;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class FluentNativeVisualTests
{
    [Theory]
    [InlineData(ApplicationTheme.Dark)]
    [InlineData(ApplicationTheme.Light)]
    public void 英文品牌副标题完整显示在展开侧栏内(ApplicationTheme theme)
    {
        DesktopFixture.Run(window =>
        {
            window.MinWidth = 960; window.MinHeight = 500;
            var localizer = new Localizer(); localizer.SetLanguage("en-US");
            UiAuditCaptureTests.PopulateLabels(window, localizer);
            DesktopFixture.Layout(window, 960, 500);
            var subtitle = (TextBlock)window.FindName("SidebarBrandSubtitle");
            var navigation = (PanelNavigationView)window.FindName("RootNavigation");
            Assert.True(navigation.IsPaneOpen);
            Assert.False(subtitle.IsVisible);
            DesktopFixture.Layout(window, 960, 660);
            UiTransitionWait.Settle(window);
            Assert.Equal("Network guardian", subtitle.Text);
            Assert.Equal(TextTrimming.CharacterEllipsis, subtitle.TextTrimming);
            Assert.Equal(subtitle.Text, subtitle.ToolTip);
            var bounds = subtitle.TransformToAncestor(navigation).TransformBounds(new Rect(subtitle.RenderSize));
            Assert.True(subtitle.IsVisible && bounds.Left >= 0 && bounds.Right <= navigation.ActualWidth,
                $"英文副标题超出侧栏：{bounds} / {navigation.ActualWidth}");
            var text = new FormattedText(subtitle.Text, System.Globalization.CultureInfo.GetCultureInfo(localizer.Language), subtitle.FlowDirection,
                new Typeface(subtitle.FontFamily, subtitle.FontStyle, subtitle.FontWeight, subtitle.FontStretch),
                subtitle.FontSize, subtitle.Foreground, null, TextOptions.GetTextFormattingMode(subtitle),
                VisualTreeHelper.GetDpi(subtitle).PixelsPerDip);
            // 与开启 UseLayoutRounding 的 TextBlock 一样，将理想字宽换算为实际设备像素。
            var scale = VisualTreeHelper.GetDpi(subtitle).DpiScaleX;
            var renderedWidth = Math.Round(text.WidthIncludingTrailingWhitespace * scale) / scale;
            Assert.True(renderedWidth <= subtitle.ActualWidth,
                $"英文副标题显示为省略号：{text.WidthIncludingTrailingWhitespace} / {subtitle.ActualWidth}");
        }, theme);
    }

    [Fact]
    public void 指标空态区分等待首次测量与检测失败()
    {
        DesktopFixture.Run(window =>
        {
            var value = (TextBlock)window.FindName("HomeDnsValue");
            var caption = (TextBlock)window.FindName("HomeDnsSamples");
            var text = new Localizer();
            foreach (var language in new[] { "zh-CN", "en-US" })
            {
                text.SetLanguage(language);
                DashboardPresentation.RenderTiming(value, caption, null, "Dns", text);
                Assert.Equal(text.T("NotChecked"), value.Text);
                DashboardPresentation.RenderTiming(value, caption, new(2, 0, 0, null), "Dns", text);
                Assert.Equal(text.T("MetricFailed"), value.Text);
                Assert.Contains("0", caption.Text);
                var optimization = (NetworkOptimizationView)window.FindName("OptimizationPanel");
                optimization.ApplyLanguage(text);
                foreach (var name in new[] { "BandValue", "SignalValue", "LinkValue", "LatencyValue" })
                    Assert.Equal(text.T("NotChecked"), ((TextBlock)optimization.FindName(name)).Text);
            }
        });
    }

    [Theory]
    [InlineData(ApplicationTheme.Dark, "#2B6CE6")]
    [InlineData(ApplicationTheme.Light, "#0067C0")]
    public void 主按钮白字和强调文本满足普通字号AA(ApplicationTheme theme, string accent)
    {
        DesktopFixture.Run(window =>
        {
            Color ColorOf(string key) => Assert.IsType<SolidColorBrush>(window.FindResource(key)).Color;
            Assert.Equal((Color)ColorConverter.ConvertFromString(accent), ColorOf("PrimaryButtonBrush"));
            Assert.Equal(Colors.White, ColorOf("PrimaryButtonTextBrush"));
            Assert.True(Contrast(ColorOf("PrimaryButtonTextBrush"), ColorOf("PrimaryButtonBrush")) >= 4.5);
            foreach (var surface in new[] { "SurfaceLayerBrush", "SurfaceCardBrush", "SurfaceCardHoverBrush" })
                foreach (var text in new[] { "AccentTextBrush", "AccentTextFillColorPrimaryBrush", "StatusInfoBrush", "SpeedDownloadBrush" })
                    Assert.True(Contrast(ColorOf(text), ColorOf(surface)) >= 4.5, $"{text} / {surface}");
        }, theme);
    }

    [Theory]
    [InlineData(null, Visibility.Collapsed)]
    [InlineData("", Visibility.Collapsed)]
    [InlineData("#2", Visibility.Visible)]
    public void 优先级徽标只在有编号时占用空间(string? text, Visibility expected)
    {
        DesktopFixture.Run(window =>
        {
            var badge = new Border { Style = (Style)window.FindResource("WifiPriorityBadgeStyle"),
                DataContext = new { PriorityBadge = text, IsInPriorityList = text is not null } };
            ((Panel)window.Content).Children.Add(badge);
            window.UpdateLayout();
            Assert.Equal(expected, badge.Visibility);
        });
    }

    [Fact]
    public void 通用表格移除全选角落并保留行头展开和虚拟化()
    {
        DesktopFixture.Run(window =>
        {
            DesktopFixture.ShowPage(window, "ToolsPanel");
            DesktopFixture.ShowQualityReport(window);
            var grid = (DataGrid)window.FindName("QualityProbeGrid");
            grid.ItemsSource = Enumerable.Range(0, 100).Select(i => new { Name = "探针" + i }).ToArray();
            grid.RowHeaderWidth = 44;
            grid.Height = 180;
            DesktopFixture.Layout(window, 1180, 758);
            Assert.DoesNotContain(DesktopFixture.Descendants(grid).OfType<Button>(),
                button => button.Command == DataGrid.SelectAllCommand && button.IsVisible);
            var row = (DataGridRow)grid.ItemContainerGenerator.ContainerFromIndex(0);
            var header = DesktopFixture.Descendants(row).OfType<DataGridRowHeader>().Single();
            Assert.Equal(44, header.ActualWidth, 1);
            var toggle = DesktopFixture.Descendants(header).OfType<ToggleButton>().Single();
            toggle.IsChecked = true;
            window.UpdateLayout();
            Assert.Equal(Visibility.Visible, row.DetailsVisibility);
            Assert.True(grid.EnableRowVirtualization);
            Assert.True(VirtualizingPanel.GetIsVirtualizing(grid));
            Assert.Null(grid.ItemContainerGenerator.ContainerFromIndex(99));
        });
    }

    [Fact]
    public void 优化工具栏保留四入口且所有菜单操作可点击执行()
    {
        DesktopFixture.Run(window =>
        {
            DesktopFixture.ShowPage(window, "OptimizationPanel");
            var view = (NetworkOptimizationView)window.FindName("OptimizationPanel");
            var toolbar = Assert.IsType<WrapPanel>(view.FindName("OptimizationToolbar"));
            Assert.Equal(4, toolbar.Children.OfType<Button>().Count());
            var calls = new List<string>();
            view.BaselineRequested += (_, _) => calls.Add("BaselineMenuItem");
            view.RunRequested += (_, _) => calls.Add("RetestMenuItem");
            view.ClearRequested += (_, _) => calls.Add("ClearMenuItem");
            view.CopyRequested += (_, _) => calls.Add("CopyMenuItem");
            view.ExportRequested += (_, _) => calls.Add("ExportMenuItem");
            var language = new Localizer();
            foreach (var code in new[] { "zh-CN", "en-US" })
            {
                language.SetLanguage(code); view.ApplyLanguage(language);
                foreach (var (menuName, itemNames) in new[] {
                    ("BaselineMenuButton", new[] { "BaselineMenuItem", "RetestMenuItem", "ClearMenuItem" }),
                    ("ExportMenuButton", new[] { "CopyMenuItem", "ExportMenuItem" }) })
                {
                    var button = Assert.IsType<Button>(view.FindName(menuName));
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var menu = button.ContextMenu!;
                    try
                    {
                        Assert.True(menu.IsOpen);
                        Assert.Equal(itemNames.Length, menu.Items.Count);
                        for (var index = 0; index < itemNames.Length; index++)
                        {
                            var namedItem = Assert.IsType<MenuItem>(view.FindName(itemNames[index]));
                            var item = Assert.IsType<MenuItem>(menu.Items[index]);
                            Assert.Same(namedItem, item);
                            item.IsEnabled = false; window.UpdateLayout();
                            Assert.False(item.IsEnabled);
                            item.IsEnabled = true; window.UpdateLayout();
                            Assert.False(string.IsNullOrWhiteSpace(item.Header?.ToString()));
                            Assert.False(string.IsNullOrWhiteSpace(UIElementAutomationPeer.CreatePeerForElement(item)!.GetName()));
                            Assert.True(item.IsEnabled);
                            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                            Assert.Equal(itemNames[index], calls[^1]);
                        }
                    }
                    finally { menu.IsOpen = false; }
                }
            }
            Assert.Equal(10, calls.Count);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 品牌区展开显示文字收起保留图标且指标使用等宽数字(bool expanded)
    {
        DesktopFixture.Run(window =>
        {
            var navigation = (PanelNavigationView)window.FindName("RootNavigation");
            navigation.IsPaneOpen = expanded;
            DesktopFixture.Layout(window, 1040, 660);
            var brand = Assert.IsType<StackPanel>(window.FindName("SidebarBrandText"));
            Assert.Equal(expanded ? Visibility.Visible : Visibility.Collapsed, brand.Visibility);
            var logo = Assert.IsType<Image>(window.FindName("SidebarBrandIcon"));
            Assert.Contains("app-icon-256.png", logo.Source.ToString());
            Assert.True(logo.Source.Width > 0);
            Assert.True(logo.IsVisible);
            Assert.InRange(logo.TransformToAncestor(navigation).TransformBounds(new Rect(logo.RenderSize)).Right, 1, navigation.ActualWidth);
            if (expanded)
            {
                var legend = (TextBlock)window.FindName("SidebarUploadLegend");
                var value = (TextBlock)window.FindName("SidebarUploadSpeedText");
                var unit = (TextBlock)window.FindName("SidebarUploadUnitText");
                legend.Text = "上传速度"; value.Text = "999.9"; unit.Text = "MiB/s";
                window.UpdateLayout();
                Rect Bounds(FrameworkElement element) => element.TransformToAncestor(window).TransformBounds(new Rect(element.RenderSize));
                Assert.True(Bounds(value).Left - Bounds(legend).Right >= 8);
                Assert.True(Bounds(unit).Left - Bounds(value).Right >= 8);
            }
            foreach (var name in new[] { "HomeGatewayValue", "HomeDnsValue", "HomeHttpsValue", "WeeklyRateText", "SidebarUploadSpeedText" })
            {
                var text = (TextBlock)window.FindName(name);
                Assert.Equal(FontNumeralAlignment.Tabular, Typography.GetNumeralAlignment(text));
                Assert.Equal(FontNumeralStyle.Lining, Typography.GetNumeralStyle(text));
            }
        });
    }

    private static double Contrast(Color first, Color second)
    {
        static double Linear(byte channel) => channel / 255d <= 0.04045 ? channel / 255d / 12.92 : Math.Pow((channel / 255d + 0.055) / 1.055, 2.4);
        static double Luminance(Color color) => 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
        var a = Luminance(first); var b = Luminance(second);
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }
}
