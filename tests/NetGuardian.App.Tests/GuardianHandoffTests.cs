using System.IO;
using System.Windows;
using System.Windows.Controls;
using NetGuardian.App.Presentation;
using NetGuardian.App.Views;
using NetGuardian.Core.Diagnostics;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Runtime;
using NetGuardian.Core.Settings;
using Wpf.Ui.Appearance;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class GuardianHandoffTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 31, 10, 00, 00, TimeSpan.Zero);

    [Fact]
    public void 首次交接不丢表单不夺取前台控制且已用共享配置无需重复交接()
    {
        Assert.Equal("ScheduledStartupUnsaved", GuardianHandoff.RegistrationBlock(DesktopSettingsState.Local, true, false));
        Assert.Equal("ScheduledStartupUnsaved", GuardianHandoff.RegistrationBlock(DesktopSettingsState.Shared, true, false));
        Assert.Equal("ScheduledStartupForegroundBusy", GuardianHandoff.RegistrationBlock(DesktopSettingsState.Local, false, true));
        Assert.Equal("SharedSettingsReopen", GuardianHandoff.RegistrationBlock(DesktopSettingsState.ReopenRequired, false, false));
        Assert.Null(GuardianHandoff.RegistrationBlock(DesktopSettingsState.Shared, false, true));
        Assert.Null(GuardianHandoff.RegistrationBlock(DesktopSettingsState.Local, false, false));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 暂停和解除都要求本次保存后同值的有效后台读取(bool pause)
    {
        DateTimeOffset? until = pause ? Now.AddHours(1) : null;
        var saved = Now.AddSeconds(-10);
        var read = new GuardianPauseRead(Now.AddSeconds(-4), until);
        var status = new GuardianStatus(42, Now.AddMinutes(-2), Now.AddSeconds(-3), "Healthy", false,
            RunAccountKind: "SYSTEM", PauseRead: read);
        bool Accepted(GuardianStatus? candidate, ProcessVerificationState verified = ProcessVerificationState.Verified)
            => GuardianHandoff.HasPauseRead(candidate, until, saved, Now,
                (id, start) => id == 42 && start == status.ProcessStartedAt ? verified : ProcessVerificationState.NotRunningOrMismatch);

        var directory = Directory.CreateTempSubdirectory("ng-pause-read-");
        try
        {
            GuardianStatusStore.Write(directory.FullName, status);
            Assert.True(Accepted(GuardianStatusStore.Read(directory.FullName)));
            File.WriteAllText(Path.Combine(directory.FullName, "guardian-status.json"),
                System.Text.Json.JsonSerializer.Serialize(new { status.ProcessId, status.ProcessStartedAt,
                    status.HeartbeatAt, status.State, status.IsChecking, status.RunAccountKind }));
            var legacy = GuardianStatusStore.Read(directory.FullName);
            Assert.NotNull(legacy);
            Assert.False(Accepted(legacy));
        }
        finally { directory.Delete(true); }

        Assert.False(Accepted(null));
        Assert.False(Accepted(status with { ProcessId = 43 }));
        Assert.False(Accepted(status, ProcessVerificationState.Inconclusive));
        Assert.False(Accepted(status with { RunAccountKind = "User" }));
        Assert.False(Accepted(status with { State = "Stopped" }));
        Assert.False(Accepted(status with { State = "ManualControl" }));
        Assert.False(Accepted(status with { HeartbeatAt = Now.AddSeconds(1) }));
        Assert.False(Accepted(status with { PauseRead = read with { UntilUtc = pause ? null : Now.AddMinutes(5) } }));
        Assert.False(Accepted(status with { PauseRead = read with { ReadStartedAt = saved } }));
        Assert.False(Accepted(status with { PauseRead = read with { ReadStartedAt = Now } }));
        Assert.False(GuardianHandoff.HasPauseRead(status, until, saved, Now.AddSeconds(30),
            (_, _) => ProcessVerificationState.Verified));
    }

    [Fact]
    public void 模拟首次注册期间与交接后同一远控采样可继续发布读数()
    {
        var root = Directory.CreateTempSubdirectory("ng-live-handoff-");
        try
        {
            DesktopFixture.Run(window =>
            {
                using var frames = new UiTransitionWait.FrameRequests(window);
                var view = (PeerDiagnosticsView)window.FindName("PeerView");
                view.LocalAddresses = () => ["127.0.0.1"];
                view.Initialize(Path.Combine(root.FullName, "peer"), null);
                var samples = 0;
                var starts = 0;
                view.SampleSource = async (publish, token) =>
                {
                    Interlocked.Increment(ref starts);
                    while (true)
                    {
                        await publish(new(Now.AddSeconds(samples), Cpu: 23));
                        Interlocked.Increment(ref samples);
                        await Task.Delay(50, token);
                    }
                };
                try
                {
                    DesktopFixture.ShowPage(window, "PeerToolsTab");
                    view.Monitor.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.True(UiTransitionWait.UntilFrame(() => Volatile.Read(ref samples) > 0, 4000));
                    DesktopFixture.ShowPage(window, "PolicyPanel");
                    var user = Path.Combine(root.FullName, "user.json");
                    var machine = Path.Combine(root.FullName, "machine.json");
                    var store = new SettingsStore(user, machine);
                    store.Save(new AppSettings());
                    Assert.Null(GuardianHandoff.RegistrationBlock(store.DesktopState, false, false));
                    var registration = GuardianHandoff.RegisterAsync(store, async () =>
                    {
                        Assert.Equal(DesktopSettingsState.Registering, store.DesktopState);
                        File.Copy(user, machine);
                        await Task.Yield();
                        return (true, false);
                    }, () => Assert.True(view.IsSamplingActive));
                    Assert.True(UiTransitionWait.UntilFrame(() => registration.IsCompleted, 3000));
                    Assert.True(registration.GetAwaiter().GetResult().Success);
                    Assert.True(store.TryChangeSharedPause(null, Now.AddHours(1)));
                    var previous = Volatile.Read(ref samples);
                    Assert.True(UiTransitionWait.UntilFrame(() => Volatile.Read(ref samples) > previous, 3000));
                    Assert.True(view.IsSamplingActive);
                    Assert.Equal(1, starts);
                    view.Monitor.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.True(UiTransitionWait.UntilFrame(() => !view.IsSamplingActive, 3000));
                }
                finally { view.Shutdown(); }
            });
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(ApplicationTheme.Dark, "zh-CN", 960, 540)]
    [InlineData(ApplicationTheme.Light, "zh-CN", 1180, 760)]
    [InlineData(ApplicationTheme.Light, "en-US", 960, 540)]
    [InlineData(ApplicationTheme.Dark, "en-US", 1180, 760)]
    public void 交接提示和暂停反馈可以在策略页辨认(ApplicationTheme theme, string language, int width, int height)
    {
        DesktopFixture.Run(window =>
        {
            window.MinWidth = 960;
            window.MinHeight = 500;
            var text = new Localizer();
            text.SetLanguage(language);
            UiAuditCaptureTests.PopulateLabels(window, text);
            PanelNavigationPresenter.Show(window, "PolicyPanel", text);
            var startup = (TextBlock)window.FindName("ScheduledStartupStatusText");
            var pause = (TextBlock)window.FindName("PauseRecoveryStatusText");
            var button = (Button)window.FindName("PauseRecoveryButton");
            ((System.Windows.Controls.Primitives.ToggleButton)window.FindName("ScheduledStartupCheckBox")).IsChecked = true;
            var status = (TextBlock)window.FindName("PolicyStatusText");
            var feedback = new PolicyEditFeedback((Border)window.FindName("PolicyPanel"), status, text, () => "demo");
            var block = GuardianHandoff.SaveBlock(DesktopSettingsState.ReopenRequired);
            feedback.SetSaveBlock(block);
            ((Button)window.FindName("SavePolicyButton")).IsEnabled = block is null;
            Assert.Equal(text.T("SharedSettingsReopen"), status.Text);
            startup.Text = GuardianHandoff.StartupText(text, "ScheduledStartupEnabledStatus", DesktopSettingsState.ReopenRequired);
            Assert.Contains(text.T("SharedSettingsScope"), startup.Text);
            Assert.DoesNotContain(text.T("SharedSettingsScope"),
                GuardianHandoff.StartupText(text, "ScheduledStartupEnabledStatus", DesktopSettingsState.Shared));
            button.Content = text.T("ResumeRecoveryNowButton");
            pause.Text = GuardianHandoff.PauseText(text, Now.AddHours(1), Now, true, false);
            var confirmed = GuardianHandoff.PauseText(text, Now.AddHours(1), Now, true, true);
            Assert.NotEqual(confirmed, pause.Text);
            Assert.Contains(language == "zh-CN" ? "尚未确认" : "not confirmed", pause.Text);
            Assert.Contains(language == "zh-CN" ? "后台已读取" : "has read", confirmed);
            DesktopFixture.Layout(window, width, height);
            UiTransitionWait.Settle(window);
            Assert.True(startup.IsVisible && startup.ActualHeight > 0 && startup.ActualWidth > 100);
            Assert.False(((FrameworkElement)window.FindName("PolicyEditor")).IsEnabled);
            Assert.True(button.IsEnabled);
            Assert.InRange(button.TranslatePoint(new Point(0, button.ActualHeight), window).Y, 1, height - 50);
            DesktopFixture.Save(window, $"handoff-{theme}-{language}.png");
            var scroll = DesktopFixture.Descendants((Border)window.FindName("PolicyPanel")).OfType<ScrollViewer>().First();
            // 与手动滚动一致，让整行进入视区，等页面布局和滚动动画都稳定后再测量。
            var row = (FrameworkElement)pause.Parent;
            scroll.ScrollToVerticalOffset(scroll.VerticalOffset + row.TranslatePoint(new Point(), scroll).Y
                - (scroll.ViewportHeight - row.ActualHeight) / 2);
            UiTransitionWait.Settle(window);
            Assert.True(pause.IsVisible && pause.ActualHeight > 0 && pause.ActualWidth > 100);
            foreach (var element in new FrameworkElement[] { pause, button })
            {
                var y = element.TranslatePoint(new Point(), scroll).Y;
                Assert.InRange(y, 0, scroll.ViewportHeight - element.ActualHeight + 1);
            }
            Assert.True(pause.TranslatePoint(new Point(pause.ActualWidth, 0), window).X <= button.TranslatePoint(new Point(), window).X);
            DesktopFixture.Save(window, $"pause-{theme}-{language}.png");
            pause.Text = confirmed;
            UiTransitionWait.Settle(window);
            DesktopFixture.Save(window, $"confirmed-{theme}-{language}.png");
        }, theme);
    }
}
