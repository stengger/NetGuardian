using System;
using System.Runtime.InteropServices;

namespace NetGuardian.App.Presentation;

// 仅由用户启用。消息通过所属窗口的 WM_HOTKEY 转交，不安装键盘钩子。
internal sealed class PeerHotkey(Func<nint, int, uint, uint, bool> register,
    Func<nint, int, bool> unregister) : IDisposable
{
    internal const int Id = 0x4e47;
    private nint _owner;
    private Func<bool>? _mark;
    private long? _last;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(nint window, int id);

    public PeerHotkey() : this(RegisterHotKey, UnregisterHotKey) { }

    public bool Enable(nint owner, uint key, Func<bool> mark)
    {
        // Ctrl + Alt + F1…F11，保留系统调试键 F12。
        if (owner == 0 || _owner != 0 || key is < 0x70 or > 0x7a || !register(owner, Id, 0x4003, key))
            return false;
        _owner = owner;
        _mark = mark;
        _last = null;
        return true;
    }

    public bool Accept(int message, nint id, long now)
    {
        if (_owner == 0 || message != 0x0312 || id != Id || _last is { } previous && now - previous < 10_000)
            return false;
        // 权限、采样新鲜度和队列容量都通过后才开始冷却。
        if (_mark?.Invoke() != true) return false;
        _last = now;
        return true;
    }

    public void Dispose()
    {
        _mark = null;
        if (_owner != 0) unregister(_owner, Id);
        _owner = 0;
    }
}
