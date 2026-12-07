using System;
using System.Windows;
using System.Windows.Interop;

namespace NetGuardian.App.Startup;

/// <summary>按“启动后最小化到托盘”决定启动时显示主窗口，还是只保留托盘图标。</summary>
internal static class StartupWindowPresenter
{
    public static (bool ForceShow, Guid? UpdateJob) ParseArguments(string[] args)
    {
        var forceShow = false;
        Guid? updateJob = null;
        for (var index = 0; index < args.Length; index++)
        {
            if (args[index] == "--show-window")
                forceShow = true;
            if (args[index] == "--update-ready" && index + 1 < args.Length &&
                Guid.TryParse(args[index + 1], out var job))
                updateJob = job;
        }
        return (forceShow || updateJob.HasValue, updateJob);
    }

    /// <param name="whenFirstLoaded">留在托盘时，窗口首次打开并加载后执行一次，用于补做依赖已加载窗口的初始化。</param>
    /// <returns>窗口是否已经显示。</returns>
    public static bool Present(Window window, bool startMinimizedToTray, bool forceShow, Action whenFirstLoaded)
    {
        // 更新和恢复后的重启都需要直接显示主窗口。
        if (!startMinimizedToTray || forceShow)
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
