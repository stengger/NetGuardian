using System.IO;
using System.Windows;
using System.Windows.Controls;
using NetGuardian.App.Presentation;
using NetGuardian.App.Views;
using NetGuardian.Core.Localization;
using NetGuardian.Core.PeerDiagnostics;
using Wpf.Ui.Appearance;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class PeerPreparationTests
{
    [Theory]
    [InlineData(ApplicationTheme.Light, false)]
    [InlineData(ApplicationTheme.Dark, false)]
    [InlineData(ApplicationTheme.Light, true)]
    [InlineData(ApplicationTheme.Dark, true)]
    public void 独立采样前能选应用且采样中准确显示范围(ApplicationTheme theme, bool english)
    {
        var root = Directory.CreateTempSubdirectory("ng-prep-");
        try
        {
            DesktopFixture.Run(window =>
            {
                using var frames = new UiTransitionWait.FrameRequests(window);
                var labels = new Localizer();
                labels.SetLanguage(english ? "en-US" : "zh-CN");
                UiAuditCaptureTests.PopulateLabels(window, labels);
                var view = (PeerDiagnosticsView)window.FindName("PeerView");
                view.LocalAddresses = () => ["192.0.2.8"];
                view.Initialize(root.FullName, null);
                try
                {
                    view.SetLanguage(english);
                    view.SampleSource = async (send, token) =>
                    {
                        await send(new(DateTimeOffset.UtcNow, ExitKind.Ethernet, 1, 2, 13, 18, Down: 125000, Up: null));
                        await Task.Delay(Timeout.Infinite, token);
                    };
                    PanelNavigationPresenter.Show(window, "PeerToolsTab", labels);
                    window.MinWidth = 960;
                    window.MinHeight = 500;
                    DesktopFixture.Layout(window, 960, 560);
                    UiTransitionWait.Settle(window);
                    Assert.InRange(view.Apps.TranslatePoint(new Point(), view.Scroll).Y, 0,
                        view.Scroll.ViewportHeight - view.Apps.ActualHeight);
                    var scope = Assert.IsType<TextBlock>(view.FindName("SamplingScope"));
                    Assert.Contains(english ? "Network" : "网络", scope.Text);
                    Assert.True(view.Monitor.IsEnabled);
                    view.CaptureAnomalies.IsChecked = false;
                    view.CaptureAnomalies.IsChecked = true;
                    Assert.False(view.IsSamplingActive);
                    const string appName = "Sample-Application-With-A-Long-Name · 123";
                    var app = new AppInstance(123, 100);
                    view.SetApplicationChoices([(appName, app)]);
                    view.Apps.SelectedIndex = 1;
                    view.SetApplicationChoices([(appName, new AppInstance(123, 101))]);
                    Assert.Equal(0, view.Apps.SelectedIndex);
                    view.SetApplicationChoices([(appName, app)]);
                    view.Apps.SelectedIndex = 1;
                    view.SetApplicationChoices([(appName, app), ("Other", new AppInstance(456, 102))]);
                    Assert.Equal(2, view.Apps.SelectedIndex);
                    Assert.Equal(appName, view.Apps.ToolTip);
                    Assert.Contains(appName, view.AppIdentity.Text);
                    Assert.DoesNotContain(english ? "Refresh and select" : "请在开始前刷新", scope.Text);
                    view.GoToPair.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    UiTransitionWait.Settle(window);
                    Assert.InRange(view.Addresses.TranslatePoint(new Point(), view.Scroll).Y, -1, view.Scroll.ViewportHeight - view.Addresses.ActualHeight);
                    DesktopFixture.Save(window, $"pair-entry-{theme}-{english}.png");
                    view.GoToFollow.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    UiTransitionWait.Settle(window);
                    Assert.InRange(view.FollowApp.TranslatePoint(new Point(), view.Scroll).Y, -1, view.Scroll.ViewportHeight);
                    view.Scroll.ScrollToTop();
                    UiTransitionWait.Settle(window);
                    DesktopFixture.Save(window, $"prepare-{theme}-{english}.png");
                    void Click() => view.Monitor.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Click();
                    Assert.True(UiTransitionWait.UntilFrame(() => view.Stutter.IsEnabled, 3500));
                    Assert.False(view.Apps.IsEnabled);
                    Assert.False(view.Refresh.IsEnabled);
                    Assert.False(view.GoToFollow.IsVisible);
                    Assert.True(view.AppIdentity.IsVisible);
                    Assert.Contains(appName, view.AppIdentity.Text);
                    Assert.Same(view.FindResource("PrimaryButtonStyle"), view.Stutter.Style);
                    Assert.Same(view.FindResource("SecondaryButtonStyle"), view.Monitor.Style);
                    Assert.Contains(english ? "Sampling" : "采样中", view.Summary.Text);
                    Assert.Contains(english ? "local" : "本机", scope.Text);
                    Assert.Contains(english ? "locked" : "已锁定", scope.Text);
                    Assert.Contains("1.00 Mbps", view.LocalText.Text);
                    Assert.Contains("122.1 KiB/s", view.LocalText.Text);
                    Assert.Contains("↑ —", view.LocalText.Text);
                    UiTransitionWait.Settle(window);
                    var progress = view.Progress.TranslatePoint(new Point(), window);
                    var auto = view.CaptureAnomalies.TranslatePoint(new Point(), window);
                    Assert.InRange(progress.Y, auto.Y, auto.Y + view.CaptureAnomalies.ActualHeight);
                    Assert.InRange(progress.X + view.Progress.ActualWidth, 1, window.ActualWidth);
                    DesktopFixture.Save(window, $"sampling-{theme}-{english}.png");
                    view.LocalText.BringIntoView();
                    UiTransitionWait.Settle(window);
                    DesktopFixture.Save(window, $"rate-{theme}-{english}.png");
                    Click();
                    Assert.True(view.Apps.IsEnabled);
                    view.GoToClips.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    UiTransitionWait.Settle(window);
                    Assert.InRange(view.Rolling.TranslatePoint(new Point(), view.Scroll).Y, -1, view.Scroll.ViewportHeight);
                    Assert.True(UiTransitionWait.UntilFrame(() => view.JournalDrained.IsCompleted, 3500));
                }
                finally { view.Shutdown(); }
            }, theme);
        }
        finally { root.Delete(true); }
    }
}
