using System;
using System.Windows;
using System.Windows.Interop;

namespace NetGuardian.App.Startup;

/// <summary>按“启动后最小化到托盘”决定启动时显示主窗口，还是只保留托盘图标。</summary>
internal static class StartupWindowPresenter
{
    /// <param name="whenFirstLoaded">留在托盘时，窗口首次打开并加载后执行一次，用于补做依赖已加载窗口的初始化。</param>
    /// <returns>窗口是否已经显示。</returns>
    public static bool Present(Window window, bool startMinimizedToTray, bool updateReady, Action whenFirstLoaded)
    {
        // 更新安装后的重启要等界面加载完成才发出就绪信号，此时总是显示窗口。
        if (!startMinimizedToTray || updateReady)
        {
            window.Show();
            return true;
        }

        // 不显示也先创建句柄：托盘菜单定位和以主窗口为所有者的对话框都依赖它。
        new WindowInteropHelper(window).EnsureHandle();
        RoutedEventHandler? loaded = null;
        loaded = (_, _) =>
        {
            window.Loaded -= loaded;
            whenFirstLoaded();
        };
        window.Loaded += loaded;
        return false;
    }
}
