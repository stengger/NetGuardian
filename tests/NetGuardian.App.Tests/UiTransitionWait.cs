using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using Xunit;

namespace NetGuardian.App.Tests;

// 保留真实动画，先派发启动工作，再等待渲染值稳定；超时仍由测试报告失败。
internal static class UiTransitionWait
{
    internal static void Settle(Window window)
    {
        Drain(window);
        var duration = new[] { "ExpansionAnimationDuration", "WifiDetailsTransitionDuration", "FeedbackEnterDuration", "FeedbackExitDuration" }
            .Select(key => (Duration)window.FindResource(key)).Max(value => value.TimeSpan);
        var minimum = duration + TimeSpan.FromMilliseconds(300);
        var elapsed = Stopwatch.StartNew();
        var stableSince = elapsed.Elapsed;
        string? previous = null;
        var settled = false;
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.ContextIdle) { Interval = TimeSpan.FromMilliseconds(25) };
        timer.Tick += (_, _) =>
        {
            window.UpdateLayout();
            var snapshot = string.Join(';', DesktopFixture.Descendants(window).OfType<FrameworkElement>().Select(element =>
                $"{element.ActualWidth:R},{element.ActualHeight:R},{element.Visibility},{element.Opacity:R},{element.RenderTransform.Value}"));
            if (snapshot != previous) { previous = snapshot; stableSince = elapsed.Elapsed; }
            settled = elapsed.Elapsed >= minimum && elapsed.Elapsed - stableSince >= TimeSpan.FromMilliseconds(100);
            if (settled || elapsed.Elapsed >= TimeSpan.FromSeconds(3)) frame.Continue = false;
        };
        timer.Start();
        try { Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
        Drain(window);
        Assert.True(settled, "UI 动画与渲染布局未在 3 秒内稳定。");
    }

    private static void Drain(Window window)
    {
        window.UpdateLayout();
        window.Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
        window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
        window.UpdateLayout();
    }
}
