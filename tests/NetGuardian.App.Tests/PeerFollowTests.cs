using System.IO;
using System.Windows;
using System.Windows.Controls;
using NetGuardian.App.Presentation;
using NetGuardian.App.Views;
using NetGuardian.Core.PeerDiagnostics;
using Wpf.Ui.Appearance;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class PeerFollowTests
{
    [Fact]
    public void 跟随遇到拒绝读取或采样中断时不当作用户停采也不循环重试()
    {
        var folder = Directory.CreateTempSubdirectory("ng-follow-failure-");
        try
        {
            DesktopFixture.Run(window =>
            {
                using var frames = new UiTransitionWait.FrameRequests(window);
                var view = (PeerDiagnosticsView)window.FindName("PeerView");
                var first = new AppInstance(11, 100);
                var ran = 0;
                view.LocalAddresses = () => ["127.0.0.1"];
                view.Initialize(folder.FullName, null);
                view.SampleSource = (_, _) => { Interlocked.Increment(ref ran); throw new IOException(); };
                view.ResolveTarget = _ => "private-test.exe";
                view.FindTarget = _ => new([], true);
                DesktopFixture.ShowPage(window, "PeerToolsTab");
                try
                {
                    view.SetApplicationChoices([("测试", first)]);
                    view.Apps.SelectedIndex = 1;
                    view.FollowApp.IsChecked = true;
                    Assert.True(UiTransitionWait.UntilFrame(() => view.FollowNotice.Text.Contains("无权") && !view.FollowBusy, 3500));
                    Assert.DoesNotContain("private-test", view.FollowNotice.Text);
                    Assert.Equal(0, ran);
                    view.FindTarget = _ => new([first], false);
                    _ = view.PollFollowAsync();
                    Assert.True(UiTransitionWait.UntilFrame(() => !view.FollowRunning && view.FollowNotice.Text.Contains("中断"), 3500));
                    Assert.False(view.FollowApp.IsChecked);
                    _ = view.PollFollowAsync();
                    Assert.Equal(1, ran);
                    view.SampleSource = (_, token) => Task.Delay(Timeout.Infinite, token);
                    view.FollowApp.IsChecked = true;
                    Assert.True(UiTransitionWait.UntilFrame(() => view.Owner == SamplingOwner.Application, 3500));
                    view.FindTarget = _ => new([], false);
                    _ = view.PollFollowAsync();
                    Assert.True(UiTransitionWait.UntilFrame(() => !view.IsSamplingActive && !view.FollowBusy, 3500));
                    Assert.Contains("窗口已关闭", view.FollowNotice.Text);
                }
                finally { view.Shutdown(); }
            });
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void 进程查询阻塞时仍按时停采并丢弃撤权前发起的旧结果()
    {
        var folder = Directory.CreateTempSubdirectory("ng-follow-delay-");
        try
        {
            DesktopFixture.Run(window =>
            {
                using var frames = new UiTransitionWait.FrameRequests(window);
                var view = (PeerDiagnosticsView)window.FindName("PeerView");
                var first = new AppInstance(11, 100);
                var next = new AppInstance(11, 200);
                long now = 0;
                view.LocalAddresses = () => ["127.0.0.1"];
                view.Initialize(folder.FullName, null);
                view.SampleSource = (_, token) => Task.Delay(Timeout.Infinite, token);
                view.FollowClock = () => now;
                view.ResolveTarget = _ => "test.exe";
                view.FindTarget = _ => new([first], false);
                DesktopFixture.ShowPage(window, "PeerToolsTab");
                using var started = new ManualResetEventSlim();
                using var release = new ManualResetEventSlim();
                try
                {
                    view.SetApplicationChoices([("测试窗口", first)]);
                    view.Apps.SelectedIndex = 1;
                    view.FollowDuration.SelectedIndex = 0;
                    view.FollowApp.IsChecked = true;
                    Assert.True(UiTransitionWait.UntilFrame(() => !view.FollowBusy && view.Owner == SamplingOwner.Application, 3500));
                    view.FindTarget = _ =>
                    {
                        started.Set();
                        if (!release.Wait(6000)) throw new InvalidOperationException();
                        return new([next], false);
                    };
                    var pending = view.PollFollowAsync();
                    Assert.True(UiTransitionWait.UntilFrame(() => started.IsSet, 3500));
                    now = 300_000;
                    Assert.True(view.PollFollowAsync().IsCompletedSuccessfully);
                    Assert.False(view.IsSamplingActive);
                    Assert.Contains("时限", view.FollowNotice.Text);
                    view.FollowApp.IsChecked = false;
                    release.Set();
                    Assert.True(UiTransitionWait.UntilFrame(() => pending.IsCompletedSuccessfully, 3500));
                    Assert.False(view.IsSamplingActive);
                    Assert.False(view.FollowRunning);
                    Assert.Empty(view.FollowNotice.Text);
                }
                finally
                {
                    release.Set();
                    view.Shutdown();
                }
            }, ApplicationTheme.Dark);
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData(ApplicationTheme.Light, false)]
    [InlineData(ApplicationTheme.Dark, true)]
    public void 跟随限定应用撤权与手动接管互不干扰(ApplicationTheme theme, bool english)
    {
        var folder = Directory.CreateTempSubdirectory("ng-follow-");
        try
        {
            DesktopFixture.Run(window =>
            {
                using var frames = new UiTransitionWait.FrameRequests(window);
                var view = (PeerDiagnosticsView)window.FindName("PeerView");
                var first = new AppInstance(6, 100);
                var other = new AppInstance(6, 200);
                AppInstance[] active = [first];
                long clock = 0;
                view.LocalAddresses = () => ["127.0.0.1"];
                view.Initialize(folder.FullName, null);
                view.SetLanguage(english);
                view.SampleSource = async (send, token) =>
                {
                    await send(new(DateTimeOffset.UtcNow, ExitKind.Ethernet, 1, 1, 11, 10));
                    await Task.Delay(Timeout.Infinite, token);
                };
                view.FollowClock = () => clock;
                view.ResolveTarget = instance => instance == first ? "test.exe" : null;
                view.FindTarget = path => new(path == "test.exe" ? active : [], false);
                DesktopFixture.ShowPage(window, "PeerToolsTab");
                DesktopFixture.Layout(window, 1040, 760);
                try
                {
                    Assert.False(view.FollowApp.IsChecked);
                    Assert.False(view.IsSamplingActive);
                    view.FollowApp.IsChecked = true;
                    Assert.False(view.FollowApp.IsChecked);
                    view.SetApplicationChoices([("测试窗口",first)]);
                    view.Apps.SelectedIndex = 1;
                    view.FollowDuration.SelectedIndex = 0;
                    view.FollowApp.IsChecked = true;
                    Assert.True(UiTransitionWait.UntilFrame(() => view.Owner == SamplingOwner.Application, 3500));
                    Assert.False(view.Apps.IsEnabled);
                    Assert.True(UiTransitionWait.UntilFrame(() => view.FollowNotice.Text.Length > 0 && !view.FollowBusy,3000));
                    UiTransitionWait.Settle(window);
                    view.Scroll.ScrollToVerticalOffset(view.Scroll.VerticalOffset +
                        view.FollowApp.TranslatePoint(new Point(),view.Scroll).Y - 180);
                    UiTransitionWait.Settle(window);
                    Assert.InRange(view.FollowNotice.TranslatePoint(new Point(),view.Scroll).Y,0,
                        view.Scroll.ViewportHeight - view.FollowNotice.ActualHeight);
                    DesktopFixture.Save(window,$"follow-{theme}.png");
                    void Click() => view.Monitor.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    // 两个同名窗口短暂并存，老实例退出后新实例应有独立的时限。
                    var replacement = new AppInstance(9, 150);
                    active = [replacement, first];
                    _ = view.PollFollowAsync();
                    Assert.True(UiTransitionWait.UntilFrame(() => !view.FollowBusy, 3500));
                    clock = 290_000;
                    active = [replacement];
                    _ = view.PollFollowAsync();
                    Assert.True(UiTransitionWait.UntilFrame(() => !view.FollowBusy, 3500));
                    Assert.Equal(SamplingOwner.Application, view.Owner);
                    clock = 300_000;
                    _ = view.PollFollowAsync();
                    Assert.True(UiTransitionWait.UntilFrame(() => !view.FollowBusy, 3500));
                    Assert.Equal(SamplingOwner.Application, view.Owner);
                    Click();
                    Assert.False(view.IsSamplingActive);
                    _ = view.PollFollowAsync();
                    Assert.True(UiTransitionWait.UntilFrame(() => !view.FollowBusy, 3500));
                    Assert.False(view.IsSamplingActive);
                    Assert.Contains("test.exe", view.AppIdentity.Text);
                    Assert.DoesNotContain("PID", view.AppIdentity.Text);
                    active = [other];
                    _ = view.PollFollowAsync();
                    Assert.True(UiTransitionWait.UntilFrame(() => view.Owner == SamplingOwner.Application,3500));
                    clock += 300_001;
                    _ = view.PollFollowAsync();
                    Assert.True(UiTransitionWait.UntilFrame(() => !view.IsSamplingActive,3500));
                    Assert.Contains(english ? "limit" : "时限", view.FollowNotice.Text);
                    Click();
                    Assert.Equal(SamplingOwner.Manual,view.Owner);
                    view.FollowApp.IsChecked = false;
                    Assert.Equal(SamplingOwner.Manual,view.Owner);
                    Click();
                    clock += 4000;
                    active = [first];
                    view.FollowApp.IsChecked = true;
                    Assert.True(UiTransitionWait.UntilFrame(() => view.Owner == SamplingOwner.Application, 3500));
                    view.FollowApp.IsChecked = false;
                    Assert.False(view.IsSamplingActive);
                    Assert.True(UiTransitionWait.UntilFrame(() => view.JournalDrained.IsCompleted,3500));
                }
                finally { view.Shutdown(); }
                Assert.False(view.FollowRunning);
            },theme);
        }
        finally { folder.Delete(true); }
    }
}
