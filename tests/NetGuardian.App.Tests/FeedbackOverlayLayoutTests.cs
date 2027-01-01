using System.Windows;
using System.Windows.Controls;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Localization;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class FeedbackOverlayLayoutTests
{
    [Theory]
    [InlineData(1180, 760, "Dark", false)]
    [InlineData(1040, 660, "Light", true)]
    [InlineData(960, 500, "Dark", false)]
    [InlineData(960, 500, "Light", true)]
    [InlineData(960, 500, "HighContrast", false)]
    public void 多条普通提示无需滚动即可读完并操作(double width, double height, string theme, bool english)
    {
        DesktopFixture.Run(window =>
        {
            window.MinWidth = 960;
            window.MinHeight = 500;
            window.Resources.MergedDictionaries.Add(AppThemePolicy.CreatePalette(Enum.Parse<Wpf.Ui.Appearance.ApplicationTheme>(theme)));
            var text = new Localizer();
            text.SetLanguage(english ? "en-US" : "zh-CN");
            window.Language = System.Windows.Markup.XmlLanguage.GetLanguage(text.Language);
            UiAuditCaptureTests.PopulateLabels(window, text);
            HomeViewPresentation.Apply(window, "standard", text);
            PanelNavigationPresenter.Show(window, "StatusPanel", text);
            DesktopFixture.Layout(window, width, height);
            using var frames = new UiTransitionWait.FrameRequests(window);
            var host = (FeedbackPresenter)window.FindName("RootSnackbar");
            var scroll = (ScrollViewer)host.Parent;
            host.ShowMessage(english ? "Policy saved" : "策略已保存", english
                ? "Check every 90 seconds. Recover after 3 failures. Cooldown 5 minutes."
                : "策略已保存：检测间隔 1m 30s，连续失败 3 次后恢复，冷却 5m 0s。", "Success");
            host.ShowMessage(english ? "Software update" : "软件更新", english
                ? "NetGuardian v1.12.8 is ready to install in Settings → Software update."
                : "已自动下载并校验 NetGuardian v1.12.8，可在「设置 → 软件更新」中安装。", "Success");
            CheckCards(2);
            var clicked = false;
            host.ShowMessage(english ? "Removed" : "已移除", english ? "Network removed." : "已移除备用网络。", "Info",
                english ? "Undo" : "撤销", () => clicked = true);
            if (height < 600) UiTransitionWait.Settle(window, () =>
                DesktopFixture.Descendants(host).OfType<Button>().Any(b => b.Content is string));
            CheckCards(height < 600 ? 2 : 3);
            var undo = DesktopFixture.Descendants(host).OfType<Button>().Single(b => b.Content is string);
            undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(clicked);
            UiTransitionWait.Settle(window, () => host.Children.Count == 2);

            void CheckCards(int count)
            {
                UiTransitionWait.Settle(window, () => host.Children.Count == count &&
                    host.Children.OfType<Border>().All(c => c.Opacity == 1 && c.RenderTransform.Value.OffsetY == 0));
                DesktopFixture.Save(window, $"feedback-stack-{count}-{width}-{theme}.png");
                Assert.True(scroll.ScrollableHeight <= 1,
                    $"{count} 条普通提示被裁剪：需要 {scroll.ExtentHeight}，实际可见 {scroll.ViewportHeight}。");
                var actions = (FrameworkElement)window.FindName("HomeMonitorActions");
                Assert.True(actions.IsVisible);
                var bottom = actions.TranslatePoint(new Point(0, actions.ActualHeight), window).Y;
                foreach (var card in host.Children.OfType<Border>())
                {
                    var bounds = card.TransformToAncestor(window).TransformBounds(new Rect(card.RenderSize));
                    Assert.True(bounds.Top >= bottom && bounds.Bottom <= window.ActualHeight && bounds.Height > 0, bounds.ToString());
                }
            }
        }, theme == "Light" ? Wpf.Ui.Appearance.ApplicationTheme.Light : Wpf.Ui.Appearance.ApplicationTheme.Dark);
    }

    [Theory]
    [InlineData(1180, 758, "Dark")]
    [InlineData(1040, 660, "Dark")]
    [InlineData(800, 660, "Dark")]
    [InlineData(1180, 758, "Light")]
    [InlineData(1040, 660, "Light")]
    [InlineData(800, 660, "Light")]
    [InlineData(1180, 758, "HighContrast")]
    [InlineData(1040, 660, "HighContrast")]
    [InlineData(800, 660, "HighContrast")]
    public void 提示出现展开和关闭不改变无线列表或侧栏布局(double width, double height, string theme)
    {
        DesktopFixture.Run(window =>
        {
            window.MinWidth = Math.Min(width, 1040);
            window.Resources.MergedDictionaries.Add(AppThemePolicy.CreatePalette(Enum.Parse<Wpf.Ui.Appearance.ApplicationTheme>(theme)));
            WifiWorkspaceLayoutTests.Populate(window);
            DesktopFixture.Layout(window, width, height);
            using var framesRequested = new UiTransitionWait.FrameRequests(window);
            UiTransitionWait.Settle(window);
            var before = Snapshot(window);
            var columns = new[] { "NearbyGrid", "ProfileGrid" }.SelectMany(name => ((DataGrid)window.FindName(name)).Columns).Select(c => c.ActualWidth).ToArray();
            var host = (FeedbackPresenter)window.FindName("RootSnackbar");
            DesktopFixture.Save(window, $"overlay-{width}-{theme}-before.png");
            host.ShowMessage("后台监控中", "后台守护已接管网络监控，此界面不会重复切换网络。", "Warning");
            DesktopFixture.Layout(window, width, height);
            ExpansionInteractionTests.Settle(window);
            DesktopFixture.Save(window, $"overlay-{width}-{theme}-shown.png");
            AssertStable(window, before, columns);

            for (var i = 0; i < 2; i++)
                host.ShowMessage("审查提示" + i, "摘要\n" + new string('长', 500), "Danger");
            foreach (var expander in DesktopFixture.Descendants(host).OfType<Expander>()) expander.IsExpanded = true;
            DesktopFixture.Layout(window, width, height);
            UiTransitionWait.Settle(window);
            AssertStable(window, before, columns);
            DesktopFixture.Save(window, $"overlay-{width}-{theme}-expanded.png");
            var scroll = (ScrollViewer)host.Parent;
            Assert.True(scroll.ScrollableHeight > 0, "多条长提示仍需能滚动读取。");
            var bounds = scroll.TransformToAncestor(window).TransformBounds(new Rect(scroll.RenderSize));
            Assert.True(bounds.Left >= 0 && bounds.Right <= window.ActualWidth && bounds.Bottom <= window.ActualHeight);
            var actions = (FrameworkElement)window.FindName("PageActionBar");
            Assert.False(bounds.IntersectsWith(actions.TransformToAncestor(window).TransformBounds(new Rect(actions.RenderSize))));

            foreach (var close in DesktopFixture.Descendants(host).OfType<Button>().Where(b => b.Name == "FeedbackClose").ToArray())
                close.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            // 画面在两帧之间也可能暂时不变，等退出动画的回调移除所有卡片。
            UiTransitionWait.Settle(window, () => host.Visibility == Visibility.Collapsed && host.Children.Count == 0);
            DesktopFixture.Layout(window, width, height);
            Assert.Equal(Visibility.Collapsed, host.Visibility);
            Assert.Empty(host.Children);
            AssertStable(window, before, columns);
            if (width >= 960)
                foreach (var name in new[] { "NearbyGrid", "ProfileGrid" })
                    Assert.True(WifiWorkspaceLayoutTests.CompleteRows((DataGrid)window.FindName(name)) >=
                        (Grid.GetColumn((FrameworkElement)window.FindName("PriorityNetworksCard")) == 2 ? 6 : 2));
        }, theme == "Light" ? Wpf.Ui.Appearance.ApplicationTheme.Light : Wpf.Ui.Appearance.ApplicationTheme.Dark);
    }

    private static Dictionary<string, Rect> Snapshot(Window window) => new[]
    {
        "WifiPanel", "WifiListsGrid", "NearbyGrid", "ProfileGrid", "CurrentWifiCard", "PageActionBar",
        "RootNavigation", "SidebarSpeedCard", "SettingsNavButton"
    }.ToDictionary(name => name, name =>
    {
        var element = (FrameworkElement)window.FindName(name);
        return element.TransformToAncestor(window).TransformBounds(new Rect(element.RenderSize));
    });

    private static void AssertStable(Window window, Dictionary<string, Rect> before, double[] columns)
    {
        var after = Snapshot(window);
        foreach (var (name, bounds) in before)
            Assert.True(bounds == after[name], $"提示改变了 {name} 布局：出现前 {bounds}，出现后 {after[name]}。");
        Assert.Equal(columns, new[] { "NearbyGrid", "ProfileGrid" }.SelectMany(name => ((DataGrid)window.FindName(name)).Columns).Select(c => c.ActualWidth).ToArray());
    }
}
