using System.IO;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using NetGuardian.App.Presentation;
using NetGuardian.App.Views;
using NetGuardian.Core.PeerDiagnostics;
using Wpf.Ui.Appearance;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class PeerShortcutTests
{
    [Fact]
    public void 未采样时标记失败不占用冷却且立即开始后可再标记()
    {
        var dir = Directory.CreateTempSubdirectory("ng-shortcut-idle-");
        try
        {
            DesktopFixture.Run(window =>
            {
                using var frames = new UiTransitionWait.FrameRequests(window);
                var view = (PeerDiagnosticsView)window.FindName("PeerView");
                view.Initialize(dir.FullName, null);
                view.LocalAddresses = () => ["127.0.0.1"];
                view.SampleSource = async (send, ct) =>
                {
                    await send(new(DateTimeOffset.UtcNow, Cpu: 10));
                    await Task.Delay(Timeout.Infinite, ct);
                };
                view.Shortcut = new((_, _, _, _) => true, (_, _) => true);
                try
                {
                    DesktopFixture.ShowPage(window, "PeerToolsTab");
                    view.EnableKey.IsChecked = true;
                    Assert.False(view.Shortcut.Accept(0x0312, PeerHotkey.Id, 10));
                    Assert.Contains("未标记", view.KeyNotice.Text);
                    view.Monitor.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.True(UiTransitionWait.UntilFrame(() => view.Stutter.IsEnabled, 3000));
                    Assert.True(view.Shortcut.Accept(0x0312, PeerHotkey.Id, 100));
                    Assert.False(view.Shortcut.Accept(0x0312, PeerHotkey.Id, 101));
                    view.Monitor.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.True(UiTransitionWait.UntilFrame(() => view.History.Items.Count == 1, 3000));
                    Assert.DoesNotContain("等待保存", view.KeyNotice.Text);
                }
                finally { view.Shutdown(); }
            });
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(ApplicationTheme.Dark, false)]
    [InlineData(ApplicationTheme.Light, true)]
    public async Task 替身热键在已确认的回环内双向联动并回读文件(ApplicationTheme theme, bool english)
    {
        var dir = Directory.CreateTempSubdirectory("ng-shortcut-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var port = DirectTestPort.Find();
        var remote = new DirectSession(new DeviceStore(Path.Combine(dir.FullName,"other")),
            () => new(DateTimeOffset.UtcNow, ExitKind.Ethernet, 1, 2, 10, 11), port);
        Task? run = null;
        int released = 0;
        try
        {
            DesktopFixture.Run(window =>
            {
                using var frames = new UiTransitionWait.FrameRequests(window);
                var view = (PeerDiagnosticsView)window.FindName("PeerView");
                view.LocalAddresses = () => ["127.0.0.1"];
                view.DirectPort = port;
                // 对端确认收到后再推进合成时间，完整保留标记后的十秒样本。
                var advance = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                view.SampleSource = async (send, ct) =>
                {
                    var start = DateTimeOffset.UtcNow;
                    for (int i=-25; ; i++)
                    {
                        await send(new(start.AddSeconds(i), ExitKind.Ethernet, 1, 2, 10, 11));
                        if (i >= 0 && !advance.Task.IsCompleted)
                            await Task.WhenAny(advance.Task, Task.Delay(1000, ct));
                        if (i >= 30) await Task.Delay(Timeout.Infinite, ct);
                    }
                };
                view.Initialize(dir.FullName, null);
                view.SetLanguage(english);
                DesktopFixture.ShowPage(window, "PeerToolsTab");
                DesktopFixture.Layout(window, 1050, 740);
                bool conflict = true;
                view.Shortcut = new PeerHotkey((owner, id, mod, key) =>
                    !conflict && owner != 0 && mod == 0x4003 && key == 0x77, (_,_) => {released++; return true;});
                try
                {
                    Assert.False(view.EnableKey.IsChecked);
                    Assert.False(view.ShareMark.IsEnabled);
                    view.Shortcuts.IsExpanded = true;
                    view.EnableKey.IsChecked = true;
                    Assert.False(view.EnableKey.IsChecked);
                    Assert.Contains(english ? "unavailable" : "不可用", view.KeyNotice.Text);
                    conflict = false;
                    view.EnableKey.IsChecked = true;
                    Assert.True(view.EnableKey.IsChecked);
                    view.Invite.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.True(UiTransitionWait.UntilFrame(() => view.Output.Text.StartsWith("NG1/"), 4500));
                    string invite = view.Output.Text;
                    run = Task.Run(() => remote.RunAsync(false, invite, null, deadline.Token));
                    Assert.True(UiTransitionWait.UntilFrame(() => view.CheckCode.Text.Length==6 && remote.Status.Code!=null, 5500));
                    Assert.True(remote.Confirm(view.CheckCode.Text,true));
                    view.Accept.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.True(UiTransitionWait.UntilFrame(() => view.ShareMark.IsEnabled && remote.Marks.Available, 5500));
                    Assert.False(view.ShareMark.IsChecked);
                    view.ShareMark.IsChecked = true;
                    remote.Marks.Consent = true;
                    Assert.True(UiTransitionWait.UntilFrame(() => remote.Marks.Ready && view.MarkChannel?.Ready == true, 5500));
                    Assert.True(view.Shortcut.Accept(0x0312, PeerHotkey.Id, 30000));
                    PeerMark? outbound = null;
                    Assert.True(UiTransitionWait.UntilFrame(() => (outbound ??= remote.Marks.Take(DateTimeOffset.UtcNow)) != null, 4000));
                    Assert.True(remote.Marks.TrySend(DateTimeOffset.UtcNow));
                    Assert.True(UiTransitionWait.UntilFrame(() => remote.Marks.Progress == MarkProgress.Received, 4500));
                    advance.SetResult();
                    Assert.True(UiTransitionWait.UntilFrame(() => remote.Marks.Progress == MarkProgress.Saved && view.History.Items.Count == 2, 4500),
                        $"{remote.Marks.Progress} {view.History.Items.Count} {view.Notice.Text}");
                    var saved = Directory.GetFiles(Path.Combine(dir.FullName, "clips")).Select(ClipStore.Read).ToArray();
                    Assert.Single(saved, item => item.Kind == Marker.PeerStutter);
                    Assert.Single(saved, item => item.Kind == Marker.Stutter);
                    Assert.All(saved, item => Assert.True(item.Complete));
                    Assert.Contains(english ? "received" : "已收到", view.LinkNotice.Text);
                    remote.Marks.Confirm(outbound!.Id,true);
                    Assert.True(UiTransitionWait.UntilFrame(() => view.LinkNotice.Text.Contains(english ? "saved" : "已保存"), 4500));
                    view.Shortcuts.BringIntoView();
                    UiTransitionWait.Settle(window);
                    DesktopFixture.Save(window,$"shortcut-{theme}.png");
                    // 仅推进测试标记时间。不会更改系统时钟或占用实际快捷键。
                    var next = DateTimeOffset.UtcNow.AddMinutes(1);
                    var channel = Assert.IsType<PeerMarkChannel>(view.MarkChannel);
                    Assert.True(channel.TrySend(next));
                    Assert.Null(channel.Take(next.AddSeconds(21)));
                    Assert.True(UiTransitionWait.UntilFrame(() => view.LinkNotice.Text.Contains(english ? "expired" : "过期"), 2500));
                    UiTransitionWait.Settle(window);
                    Assert.InRange(view.LinkNotice.TranslatePoint(new Point(), view.Scroll).Y, 0,
                        view.Scroll.ViewportHeight - view.LinkNotice.ActualHeight);
                    DesktopFixture.Save(window, $"shortcut-expired-{theme}.png");
                    view.ShareMark.IsChecked = false;
                    Assert.False(view.MarkChannel?.Ready);
                    Assert.True(UiTransitionWait.UntilFrame(() => !remote.Marks.Ready, 3000));
                }
                finally { view.Shutdown(); }
                Assert.Equal(1,released);
                Assert.False(view.Shortcut.Accept(0x0312, PeerHotkey.Id, 50000));
            }, theme);
        }
        finally
        {
            deadline.Cancel();
            if (run != null)
                try { await run.WaitAsync(TimeSpan.FromSeconds(4)); }
                catch (Exception e) when (e is OperationCanceledException or IOException or SocketException) { }
            dir.Delete(true);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint handle, int message, nint id, nint data);

    [Theory]
    [InlineData(ApplicationTheme.Light, false)]
    [InlineData(ApplicationTheme.Dark, true)]
    public void 隐藏测试窗口仍接收定向标记且写入受阻后可以原位重试(ApplicationTheme theme, bool restart)
    {
        var folder = Directory.CreateTempSubdirectory("ng-mark-hidden-");
        try
        {
            var path = Path.Combine(folder.FullName, "clips");
            File.WriteAllText(path, "模拟目录不可写");
            DesktopFixture.Run(window =>
            {
                using var frames = new UiTransitionWait.FrameRequests(window);
                var view = (PeerDiagnosticsView)window.FindName("PeerView");
                view.Initialize(folder.FullName, null);
                view.LocalAddresses = () => ["127.0.0.1"];
                view.SampleSource = async (send, ct) =>
                {
                    await send(new(DateTimeOffset.UtcNow, Cpu: 10));
                    await Task.Delay(Timeout.Infinite, ct);
                };
                var released = 0;
                nint hwnd = 0;
                view.Shortcut = new((owner, _, _, _) => (hwnd = owner) != 0, (owner, _) =>
                {
                    Assert.Equal(hwnd, owner);
                    released++;
                    return true;
                });
                try
                {
                    DesktopFixture.ShowPage(window, "PeerToolsTab");
                    view.Shortcuts.IsExpanded = true;
                    view.EnableKey.IsChecked = true;
                    Assert.NotEqual(0, hwnd);
                    void Toggle() => view.Monitor.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Toggle();
                    Assert.True(UiTransitionWait.UntilFrame(() => view.Stutter.IsEnabled, 3000));
                    window.Hide();
                    // 只向测试宿主自己的隐藏窗口同步发送消息，不输入任何系统按键。
                    SendMessage(hwnd, 0x0312, PeerHotkey.Id, 0x770003);
                    Assert.Contains("仅标记本机", view.KeyNotice.Text);
                    Assert.False(window.IsVisible);
                    window.Show();
                    Assert.True(view.Shortcut.Accept(0x0312, PeerHotkey.Id, Environment.TickCount64 + 11000));
                    Toggle();
                    Assert.True(UiTransitionWait.UntilFrame(() => view.KeyNotice.Text.Contains("失败"), 4000));
                    Assert.Contains("待保存 2", view.Progress.Text);
                    var retry = Assert.IsType<Button>(view.FindName("RetryClips"));
                    Assert.True(retry.IsVisible);
                    view.Shortcuts.BringIntoView();
                    UiTransitionWait.Settle(window);
                    DesktopFixture.Save(window, $"shortcut-retry-{theme}.png");
                    if (restart) Toggle();
                    File.Delete(path);
                    retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.True(UiTransitionWait.UntilFrame(() => view.History.Items.Count == 2 && !retry.IsVisible, 4000));
                    Assert.DoesNotContain("失败", view.Notice.Text);
                    if (restart) Assert.Empty(view.KeyNotice.Text);
                    else Assert.Contains("已保存并核对", view.KeyNotice.Text);
                    Assert.Equal(2, Directory.GetFiles(path).Length);
                    Assert.Contains("已核对 2 个", view.WriteOutcome.Text);
                    Assert.Equal(restart, view.WriteOutcome.Text.Contains("先前采样"));
                    view.Scroll.ScrollToTop();
                    UiTransitionWait.Settle(window);
                    DesktopFixture.Save(window, $"write-confirmed-{theme}.png");
                    view.SetLanguage(true);
                    Assert.Contains("Verified: 2", view.WriteOutcome.Text);
                    if (restart) Toggle();
                    Toggle();
                    Assert.Empty(view.WriteOutcome.Text);
                }
                finally { view.Shutdown(); }
                Assert.Equal(1, released);
            }, theme);
        }
        finally { folder.Delete(true); }
    }
}
