using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using NetGuardian.App.Startup;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class StartupWindowPresenterTests
{
    [Fact]
    public void 勾选启动后最小化到托盘时不显示窗口但已创建句柄()
    {
        RunSta(() =>
        {
            var window = NewWindow();
            try
            {
                Assert.False(StartupWindowPresenter.Present(window, startMinimizedToTray: true, forceShow: false, () => { }));
                Pump(window);
                Assert.False(window.IsVisible);
                // 托盘菜单定位与以主窗口为所有者的对话框都需要句柄。
                Assert.NotEqual(IntPtr.Zero, new WindowInteropHelper(window).Handle);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void 从托盘首次打开窗口后补做加载回调且只做一次()
    {
        RunSta(() =>
        {
            var window = NewWindow();
            var callbacks = 0;
            try
            {
                StartupWindowPresenter.Present(window, startMinimizedToTray: true, forceShow: false, () => callbacks++);
                TestDesktopWindow.Show(window);
                Pump(window);
                window.Hide();
                TestDesktopWindow.Show(window);
                Pump(window);
                Assert.Equal(1, callbacks);
            }
            finally { window.Close(); }
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void 未勾选或更新后重启时显示并加载窗口(bool startMinimizedToTray, bool updateReady)
    {
        RunSta(() =>
        {
            var window = NewWindow();
            try
            {
                TestDesktopWindow.Prepare(window);
                Assert.True(StartupWindowPresenter.Present(window, startMinimizedToTray, updateReady, () => { }));
                Pump(window);
                // 更新安装脚本以界面加载完成作为就绪信号。
                Assert.True(window.IsVisible && window.IsLoaded);
            }
            finally { window.Close(); }
        });
    }

    [Theory]
    [InlineData("--show-window", "", true, null)]
    [InlineData("--update-ready", "1234567890abcdef1234567890abcdef", true, "1234567890abcdef1234567890abcdef")]
    [InlineData("--update-ready", "12345678-90ab-cdef-1234-567890abcdef", true, "1234567890abcdef1234567890abcdef")]
    [InlineData("--update-ready", "无效令牌", false, null)]
    [InlineData("--update-ready", null, false, null)]
    [InlineData(null, null, false, null)]
    public void 启动参数决定托盘启动时是否显示窗口(string? flag, string? token, bool showWindow, string? readyToken)
    {
        string[] args = flag is null ? [] : token is null ? [flag] : ["--other", flag, token];
        var startup = StartupWindowPresenter.ParseArguments(args);
        Assert.Equal(readyToken, startup.UpdateJob?.ToString("N"));
        RunSta(() =>
        {
            var window = NewWindow();
            try
            {
                if (showWindow) TestDesktopWindow.Prepare(window);
                Assert.Equal(showWindow, StartupWindowPresenter.Present(window, true, startup.ForceShow, () => { }));
                Pump(window);
                Assert.Equal(showWindow, window.IsVisible);
            }
            finally { window.Close(); }
        });
    }

    private static Window NewWindow() => new() { ShowInTaskbar = false, Width = 100, Height = 100 };

    private static void Pump(Window window) => window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);

    private static void RunSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception exception) { failure = exception; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)), "启动窗口验证超时。");
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
