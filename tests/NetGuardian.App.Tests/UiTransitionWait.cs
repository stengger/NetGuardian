using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Xunit;

namespace NetGuardian.App.Tests;

// 保留真实动画，先派发启动工作，再等待渲染值稳定；超时仍由测试报告失败。
internal static class UiTransitionWait
{
    // 锁屏时离屏窗口的自然帧间隔可能超过整段动画。只请求重绘，仍从 WPF 真实渲染帧取值。
    internal sealed class FrameRequests : IDisposable
    {
        private readonly DispatcherTimer _timer;

        internal FrameRequests(Window window)
        {
            _timer = new DispatcherTimer(DispatcherPriority.Render, window.Dispatcher)
                { Interval = TimeSpan.FromMilliseconds(16) };
            _timer.Tick += (_, _) => window.InvalidateVisual();
            _timer.Start();
        }

        public void Dispose() => _timer.Stop();
    }

    internal static bool UntilFrame(Func<bool> condition, int timeoutMs)
    {
        if (condition()) return true;
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(timeoutMs) };
        EventHandler onRender = (_, _) => { if (condition()) frame.Continue = false; };
        timer.Tick += (_, _) => frame.Continue = false;
        CompositionTarget.Rendering += onRender;
        timer.Start();
        try { Dispatcher.PushFrame(frame); }
        finally
        {
            timer.Stop();
            CompositionTarget.Rendering -= onRender;
        }
        return condition();
    }

    internal static void Settle(Window window, Func<bool>? completed = null)
    {
        Drain(window);
        WaitForStableLayout(window, DispatcherPriority.ContextIdle, completed);
        Drain(window);
    }

    // 测速进度条会持续渲染，空闲优先级的轮询有时无法获得足够的布局样本。
    // 保持相同的全窗快照、稳定时长和超时条件，按渲染优先级观察。
    internal static void SettleWhileRendering(Window window)
    {
        Drain(window);
        WaitForStableLayout(window, DispatcherPriority.Render);
        Drain(window);
    }

    internal static void RecordFrames(Window window, Action trigger, Action sample)
    {
        // 持续订阅 Rendering 时，空闲优先级可能长时间得不到调度。采样期间与渲染同级检查，
        // 布局稳定后先解除订阅，再等空闲并核对最终位置。
        EventHandler onRender = (_, _) => sample();
        sample();
        CompositionTarget.Rendering += onRender;
        try
        {
            trigger();
            window.UpdateLayout();
            WaitForStableLayout(window, DispatcherPriority.Render);
        }
        finally { CompositionTarget.Rendering -= onRender; }
        Drain(window);
        sample();
    }

    private static void WaitForStableLayout(Window window, DispatcherPriority priority, Func<bool>? completed = null)
    {
        var duration = new[] { "ExpansionAnimationDuration", "WifiDetailsTransitionDuration", "FeedbackEnterDuration", "FeedbackExitDuration" }
            .Select(key => (Duration)window.FindResource(key)).Max(value => value.TimeSpan);
        var minimum = duration + TimeSpan.FromMilliseconds(300);
        var elapsed = Stopwatch.StartNew();
        var stableSince = elapsed.Elapsed;
        string? previous = null;
        var settled = false;
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(priority) { Interval = TimeSpan.FromMilliseconds(25) };
        timer.Tick += (_, _) =>
        {
            window.UpdateLayout();
            var snapshot = string.Join(';', DesktopFixture.Descendants(window).OfType<FrameworkElement>().Select(element =>
                $"{element.ActualWidth:R},{element.ActualHeight:R},{element.Visibility},{element.Opacity:R},{element.RenderTransform.Value}"));
            if (snapshot != previous) { previous = snapshot; stableSince = elapsed.Elapsed; }
            settled = elapsed.Elapsed >= minimum && elapsed.Elapsed - stableSince >= TimeSpan.FromMilliseconds(100)
                && (completed?.Invoke() ?? true);
            if (settled || elapsed.Elapsed >= TimeSpan.FromSeconds(3)) frame.Continue = false;
        };
        timer.Start();
        try { Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
        Assert.True(settled, "UI 动画与渲染布局未在 3 秒内稳定并达到预期状态。");
    }

    private static void Drain(Window window)
    {
        window.UpdateLayout();
        window.Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
        window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
        window.UpdateLayout();
    }
}
