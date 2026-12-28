using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using NetGuardian.App.Presentation;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class UiModernizationTests
{
    [Theory]
    [InlineData(1040, 660)]
    [InlineData(1180, 758)]
    [InlineData(1600, 1000)]
    public void 多条展开提示保留正文和两个无线列表入口(double width, double height)
    {
        DesktopFixture.Run(window =>
        {
            DesktopFixture.ShowPage(window, "WifiPanel");
            DesktopFixture.Layout(window, width, height);
            // 等待初次导航的侧栏动画结束，再比较通知出现前后的正文边界。
            using var frames = new UiTransitionWait.FrameRequests(window);
            UiTransitionWait.Settle(window);
            var panel = (FrameworkElement)window.FindName("WifiPanel");
            var before = panel.TransformToAncestor(window).TransformBounds(new Rect(panel.RenderSize));
            var host = (FeedbackPresenter)window.FindName("RootSnackbar");
            for (var i = 0; i < 3; i++)
                host.ShowMessage("审查错误" + i, "摘要\n" + new string('长', 500), "Danger");
            foreach (var expander in DesktopFixture.Descendants(host).OfType<Expander>()) expander.IsExpanded = true;
            DesktopFixture.Layout(window, width, height);
            UiTransitionWait.Settle(window);
            var scroller = (ScrollViewer)host.Parent;
            // 浮层与页面共用同一行，直接验证正文没有被挤压、浮层没有越过正文边界。
            Assert.Equal(before, panel.TransformToAncestor(window).TransformBounds(new Rect(panel.RenderSize)));
            Assert.True(before.Contains(scroller.TransformToAncestor(window).TransformBounds(new Rect(scroller.RenderSize))));
            foreach (var name in new[] { "NearbyNetworksExpander", "PriorityNetworksExpander" })
            {
                var expander = (FrameworkElement)window.FindName(name);
                var bounds = expander.TransformToAncestor(panel).TransformBounds(new Rect(expander.RenderSize));
                Assert.True(bounds.Top >= 0 && bounds.Bottom <= panel.ActualHeight + 1, $"{name} 越出正文：{bounds} / {panel.ActualHeight}");
            }
            Assert.True(scroller.ScrollableHeight > 0);
            DesktopFixture.Save(window, $"modern-feedback-{width}-{height}.png");
            scroller.ScrollToEnd();
            UiTransitionWait.Settle(window, () => scroller.VerticalOffset >= scroller.ScrollableHeight - 1);
            var last = (FrameworkElement)host.Children[host.Children.Count - 1];
            Assert.InRange(last.TranslatePoint(new Point(0, last.ActualHeight), scroller).Y, 1, scroller.ViewportHeight + 1);
        });
    }

}
