using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace NetGuardian.App.Tests;

internal static class TestDesktopWindow
{
    private const int DwmCloak = 13;

    // 离屏夹具以 96 DPI 比较逻辑像素和生成位图，避免继承测试宿主的显示缩放。
    // 只限定当前测试 STA；生产窗口和显式的多缩放比例检查不受影响。
    internal static IDisposable UseLogicalPixels() => new LogicalPixelScope();

    private sealed class LogicalPixelScope : IDisposable
    {
        private readonly IntPtr _previous = SetThreadDpiAwarenessContext(new IntPtr(-1));
        internal LogicalPixelScope()
        {
            if (_previous == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }
        public void Dispose() => SetThreadDpiAwarenessContext(_previous);
    }

    // 保留布局、键盘与 UI 自动化所需的真实 HWND，在首次 Show 前隐藏桌面预览。
    internal static void Show(Window window)
    {
        Prepare(window);
        window.Show();
    }

    internal static bool? ShowDialog(Window window)
    {
        Prepare(window);
        return window.ShowDialog();
    }

    internal static void Prepare(Window window)
    {
        window.ShowInTaskbar = false;
        var hwnd = new WindowInteropHelper(window).EnsureHandle();
        var cloak = 1;
        Marshal.ThrowExceptionForHR(DwmSetWindowAttribute(hwnd, DwmCloak, ref cloak, sizeof(int)));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
}
