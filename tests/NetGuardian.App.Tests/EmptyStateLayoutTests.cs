using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Localization;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class EmptyStateLayoutTests
{
    [Theory]
    [InlineData(960, 500, "Dark")]
    [InlineData(1040, 660, "Dark")]
    [InlineData(1180, 760, "Dark")]
    [InlineData(960, 500, "Light")]
    [InlineData(1040, 660, "Light")]
    [InlineData(1180, 760, "Light")]
    [InlineData(960, 500, "HighContrast")]
    [InlineData(1040, 660, "HighContrast")]
    [InlineData(1180, 760, "HighContrast")]
    public void 网络质量空态完整位于表头下方且没有内部滚动(double width, double height, string theme)
    {
        DesktopFixture.Run(window =>
        {
            window.MinWidth = 960;
            window.MinHeight = 500;
            window.Resources.MergedDictionaries.Add(AppThemePolicy.CreatePalette(
                Enum.Parse<Wpf.Ui.Appearance.ApplicationTheme>(theme)));
            var grid = PrepareQualityEmptyState(window);
            DesktopFixture.Layout(window, width, height);
            var guide = (Button)window.FindName("QualityRunButton");
            guide.BringIntoView();
            window.UpdateLayout();
            DesktopFixture.Save(window, $"quality-empty-{theme}-{width}-100.png");
            SaveScaled(window, $"quality-empty-{theme}-{width}", 1.25);
            SaveScaled(window, $"quality-empty-{theme}-{width}", 1.5);
            AssertQualityEmptyStateBounds(window, grid);
            var buttonBounds = guide.TransformToAncestor(window).TransformBounds(new Rect(guide.RenderSize));
            Assert.True(buttonBounds.Top >= -1 && buttonBounds.Bottom <= window.ActualHeight + 1,
                $"空态操作不可达：{buttonBounds}，页面视口高度={window.ActualHeight}");
            var inner = DesktopFixture.Descendants(grid).OfType<ScrollViewer>().Single(viewer => viewer.Name == "DG_ScrollViewer");
            Assert.Equal(0, inner.ScrollableHeight);
            Assert.Equal(0, inner.ScrollableWidth);
        }, theme == "Light" ? Wpf.Ui.Appearance.ApplicationTheme.Light : Wpf.Ui.Appearance.ApplicationTheme.Dark);
    }

    [Theory]
    [InlineData(40)]
    [InlineData(64)]
    public void 网络质量空态随表头高度和长文案自适应(double headerHeight)
    {
        DesktopFixture.Run(window =>
        {
            var grid = PrepareQualityEmptyState(window);
            grid.ColumnHeaderHeight = headerHeight;
            var message = (TextBlock)window.FindName("QualityEmptyText");
            message.Text = "尚未检测。";
            DesktopFixture.Layout(window, 1040, 660);
            var shortHeight = grid.ActualHeight;
            message.Text = string.Join("\n", Enumerable.Repeat(new Localizer().T("NoQualityRows"), 3));
            DesktopFixture.Layout(window, 1040, 660);
            DesktopFixture.Save(window, $"quality-empty-long-header-{headerHeight}.png");
            Assert.True(grid.ActualHeight > shortHeight, "长文案必须撑开空数据区。");
            AssertQualityEmptyStateBounds(window, grid);
        });
    }

    [Fact]
    public void 网络质量检测结果出现后空态退出布局且没有多余留白()
    {
        DesktopFixture.Run(window =>
        {
            var grid = PrepareQualityEmptyState(window);
            DesktopFixture.Layout(window, 1040, 660);
            DesktopFixture.ShowQualityReport(window);
            grid.ItemsSource = Enumerable.Range(1, 3).Select(i => new
            {
                Name = $"HTTPS 检查-{i}", ResultText = "通过", LatencyText = "10 ms", Detail = "HTTP 200"
            }).ToArray();
            DesktopFixture.Layout(window, 1040, 660);
            Assert.False(((TextBlock)window.FindName("QualityEmptyText")).IsVisible);
            var header = DesktopFixture.Descendants(grid).OfType<DataGridColumnHeadersPresenter>().First();
            var rows = DesktopFixture.Descendants(grid).OfType<DataGridRow>().ToArray();
            Assert.Equal(3, rows.Length);
            Assert.InRange(grid.ActualHeight, header.ActualHeight + rows.Sum(row => row.ActualHeight),
                header.ActualHeight + rows.Sum(row => row.ActualHeight) + 2);
            DesktopFixture.Save(window, "quality-results-after-empty.png");
        });
    }

    [Theory]
    [InlineData("Quality", "QualityPanel", "", "RunQualityCheck")]
    [InlineData("Website", "ToolsPanel", "WebsiteToolsTab", "Test")]
    [InlineData("IpInfo", "ToolsPanel", "IpInfoToolsTab", "QueryPublicIpInfo")]
    [InlineData("Report", "ReportsWorkspace", "DiagnosticReportTab", "RunDiagnosticReport")]
    public void 空结果有可聚焦引导且跟随原操作禁用状态(string prefix, string page, string tab, string actionKey)
    {
        DesktopFixture.Run(window =>
        {
            var labels = new Localizer();
            var session = new DiagnosticSession<string>();
            var status = (TextBlock)window.FindName(prefix + "StatusText");
            var retry = prefix is "Website" or "IpInfo" ? Assert.IsType<Button>(window.FindName(prefix + "RetryButton")) : null;
            var original = (Button)window.FindName(prefix == "IpInfo" ? "IpInfoRefreshButton" : prefix + "RunButton");
            var guide = (Button)window.FindName(prefix + "EmptyAction");
            window.MinWidth = 960;
            window.MinHeight = 500;
            foreach (var language in new[] { "zh-CN", "en-US" })
            {
                labels.SetLanguage(language);
                UiAuditCaptureTests.PopulateLabels(window, labels);
                PanelNavigationPresenter.Show(window, page, labels);
                if (tab.Length > 0) ((TabControl)window.FindName(page == "ReportsWorkspace" ? "ReportsTabs" : "ToolsTabControl")).SelectedItem = window.FindName(tab);
                original.Content = labels.T(actionKey);
                if (prefix == "Quality")
                {
                    ((TextBlock)window.FindName("QualityStateText")).Text = labels.T("NotChecked");
                    QualityCheckPresentation.Apply(new(), labels, (FrameworkElement)window.FindName("QualityReportSummary"),
                        (TextBlock)window.FindName("QualityEmptyText"), status);
                }
                else
                {
                    ((Button)window.FindName(prefix + "CancelButton")).Visibility = Visibility.Collapsed;
                    if (prefix == "Website")
                        foreach (var site in new[] { "Apple", "GitHub", "Google", "YouTube" })
                            ((Button)window.FindName("Website" + site + "Button")).Content = site;
                    status.Text = MainWindow.DiagnosticStatus(session, labels);
                    ((TextBlock)window.FindName(prefix + "EmptyText")).Text = labels.T("No" + prefix + "Rows");
                    Assert.Empty(status.Text);
                }
                DesktopFixture.Layout(window, 960, 500);
                Assert.False(status.IsVisible);
                if (prefix != "Quality")
                {
                    var host = Assert.IsType<ScrollViewer>(window.FindName(prefix + "StatusHost"));
                    Assert.Equal(Visibility.Collapsed, host.Visibility);
                    if (retry != null) Assert.Equal(Visibility.Collapsed, retry.Visibility);
                }
                Assert.True(guide.IsVisible && guide.Focusable && guide.ActualHeight >= 32);
                Assert.Equal(original.Content, guide.Content);
                Assert.InRange(guide.TranslatePoint(new(), window).Y + guide.ActualHeight, 0, window.ActualHeight);
                var state = (Border)((StackPanel)guide.Parent).Parent;
                Assert.Equal(VerticalAlignment.Center, state.VerticalAlignment);
                Assert.Equal(HorizontalAlignment.Center, state.HorizontalAlignment);
                DesktopFixture.Save(window, $"empty-{prefix}-{language}.png");
                original.IsEnabled = false;
                window.UpdateLayout();
                Assert.False(guide.IsEnabled);
                original.IsEnabled = true;
            }
            if (prefix == "Quality") return;
            var grid = (DataGrid)window.FindName(prefix + "Grid");
            var activity = (ProgressBar)window.FindName(prefix + "Activity");
            Assert.False(grid.IsVisible);
            void Refresh()
            {
                status.Text = session.Result ?? MainWindow.DiagnosticStatus(session, labels);
                if (retry != null)
                    MainWindow.ApplyDiagnosticRetry(retry, labels.T(prefix == "Website" ? "RetryWebsite" : "RetryIp"), session.Phase);
                activity.Visibility = session.IsBusy ? Visibility.Visible : Visibility.Collapsed;
                if (session.Result != null) grid.ItemsSource = new[] { new { Name = "DNS" } };
                DesktopFixture.Layout(window, 960, 500);
                Assert.True(status.IsVisible && status.ActualHeight > 0);
                var host = Assert.IsType<ScrollViewer>(window.FindName(prefix + "StatusHost"));
                Assert.True(host.IsVisible && host.IsAncestorOf(status));
                if (retry != null)
                {
                    Assert.Equal(session.Phase == DiagnosticPhase.Failed, retry.IsVisible);
                    if (retry.IsVisible) Assert.True(retry.Focusable && retry.IsEnabled && host.IsAncestorOf(retry));
                }
                Assert.Equal(session.IsBusy, activity.IsVisible);
                Assert.Equal(session.Result != null, grid.IsVisible);
                Assert.False(guide.IsVisible);
            }
            session.RunAsync(_ =>
            {
                session.Cancel();
                Refresh();
                return Task.FromResult("取消");
            }, Refresh).GetAwaiter().GetResult();
            Assert.Equal(labels.T("DiagnosticCancelled"), status.Text);
            session.RunAsync(_ => Task.FromException<string>(new Exception("离线")), Refresh).GetAwaiter().GetResult();
            Assert.Contains("离线", status.Text);
            session.RunAsync(_ => Task.FromResult("完成"), Refresh).GetAwaiter().GetResult();
            Assert.Equal("完成", status.Text);
            Assert.True(grid.ActualHeight > grid.ColumnHeaderHeight);
        });
    }

    private static DataGrid PrepareQualityEmptyState(Window window)
    {
        DesktopFixture.ShowPage(window, "QualityPanel");
        var localizer = new Localizer();
        var grid = (DataGrid)window.FindName("QualityProbeGrid");
        foreach (var (name, key) in new[] { ("QualityProbeColumn", "Probe"), ("QualityResultColumn", "Result"),
                     ("QualityLatencyColumn", "ProbeElapsed"), ("QualityDetailColumn", "Detail") })
            ((DataGridColumn)window.FindName(name)).Header = localizer.T(key);
        DesktopFixture.ShowQualityReport(window, empty: true);
        ((Button)window.FindName("QualityRunButton")).Content = localizer.T("RunQualityCheck");
        return grid;
    }

    private static void AssertQualityEmptyStateBounds(Window window, DataGrid grid)
    {
        var message = (TextBlock)window.FindName("QualityEmptyText");
        var icon = ((StackPanel)message.Parent).Children.OfType<Wpf.Ui.Controls.SymbolIcon>().Single();
        var guide = (Button)window.FindName("QualityRunButton");
        var header = DesktopFixture.Descendants(grid).OfType<DataGridColumnHeadersPresenter>().First();
        var headerBounds = header.TransformToAncestor(grid).TransformBounds(new Rect(header.RenderSize));
        var host = (FrameworkElement)grid.Parent;
        foreach (var element in new FrameworkElement[] { icon, message })
        {
            var bounds = element.TransformToAncestor(host).TransformBounds(new Rect(element.RenderSize));
            var gridBounds = grid.TransformToAncestor(host).TransformBounds(new Rect(grid.RenderSize));
            Assert.True(bounds.Top >= gridBounds.Top + headerBounds.Bottom - 1,
                $"{element.GetType().Name}覆盖表头：空态={bounds}，表头底部={gridBounds.Top + headerBounds.Bottom}");
            Assert.True(bounds.Left >= gridBounds.Left - 1 && bounds.Right <= gridBounds.Right + 1 && bounds.Bottom <= gridBounds.Bottom + 1,
                $"空态内容超出数据区：空态={bounds}，表格={gridBounds}");
            Assert.True(element.ActualWidth > 0 && element.ActualHeight > 0);
        }
        Assert.True(message.ActualHeight >= message.DesiredSize.Height - message.Margin.Top - message.Margin.Bottom - 1,
            "空态说明被截高。");
        Assert.True(guide.IsVisible && guide.Focusable && guide.ActualHeight >= 32);
    }

    private static void SaveScaled(Window window, string name, double scale)
    {
        var directory = Environment.GetEnvironmentVariable("NETGUARDIAN_DESKTOP_PREVIEW_DIR");
        if (string.IsNullOrWhiteSpace(directory)) return;
        var bitmap = new RenderTargetBitmap((int)(window.ActualWidth * scale), (int)(window.ActualHeight * scale),
            96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        Directory.CreateDirectory(directory);
        using var file = File.Create(Path.Combine(directory, $"{name}-{scale * 100:0}.png"));
        encoder.Save(file);
    }
}
