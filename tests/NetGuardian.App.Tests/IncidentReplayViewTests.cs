using System.Windows;
using System.Windows.Controls;
using System.IO;
using System.Text.Json;
using NetGuardian.Core.Logging;
using NetGuardian.App.Presentation;
using NetGuardian.App.Views;
using NetGuardian.Core.Models;
using Wpf.Ui.Appearance;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class IncidentReplayViewTests
{
    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    [Fact]
    public void 日志会话中断后回放不会跨缺口比较且播放结束释放计时器()
    {
        var directory = Directory.CreateTempSubdirectory("NetGuardian-replay-");
        try
        {
            var path = IncidentDrill.Build(DrillScenario.Upstream, DrillAction.Switch);
            var steps = new[] { path[0], path[^1] with { Session = "new-session" } };
            File.WriteAllLines(Path.Combine(directory.FullName, "events-202612.jsonl"), steps.Select(s =>
                JsonSerializer.Serialize(new JournalRecord { Timestamp = s.At, Type = "incident", Schema = 2, Incident = s })));
            var incident = Assert.Single(new IncidentHistoryReader([directory.FullName]).Read());
            Assert.True(incident.HasObservationGap);
            DesktopFixture.Run(window =>
            {
                window.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/NetGuardian;component/Themes/Palette.HighContrast.xaml")
                });
                var view = new IncidentTimelineView();
                ((ContentControl)window.FindName("IncidentViewHost")).Content = view;
                DesktopFixture.ShowPage(window, "IncidentPanel");
                view.ShowIncidents([incident]);
                Click(view.OpenReplay);
                var replay = Assert.IsType<IncidentReplayView>(view.ReplayHost.Content);
                DesktopFixture.Layout(window, 1040, 660);
                replay.Seek.Value = 1;
                Assert.Contains("观测中断", replay.FindingTitle.Text);
                Assert.All(replay.Nodes.Items.Cast<ReplayNode>(), node => Assert.Equal(ReplayTone.Unknown, node.Tone));
                DesktopFixture.Save(window, "gap-contrast.png");
                Click(replay.Play);
                using var frames = new UiTransitionWait.FrameRequests(window);
                Assert.True(UiTransitionWait.UntilFrame(() => !replay.IsPlaying && replay.Track.SelectedIndex == 2, 6000));
                Assert.Empty(replay.Difference.Text);
                replay.SourcePicker.SelectedIndex = 1;
                Assert.True(replay.ActionPicker.IsVisible);
                replay.SourcePicker.SelectedIndex = 0;
                Assert.False(replay.ActionPicker.IsVisible);
                Assert.Contains("历史快照", replay.SourceLabel.Text);
            });
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(ApplicationTheme.Dark, false)]
    [InlineData(ApplicationTheme.Light, false)]
    [InlineData(ApplicationTheme.Dark, true)]
    public void 回放快照隔离轮询并随导航释放(ApplicationTheme theme, bool english)
    {
        DesktopFixture.Run(window =>
        {
            var view = new IncidentTimelineView();
            ((ContentControl)window.FindName("IncidentViewHost")).Content = view;
            DesktopFixture.ShowPage(window, "IncidentPanel");
            view.SetLanguage(english);
            var steps = IncidentDrill.Build(DrillScenario.Upstream, DrillAction.Switch)
                .Select(s => s with { At = new DateTimeOffset(2026, 12, 22, 17, 32, 15, TimeSpan.FromHours(8)) + (s.At - DateTimeOffset.UnixEpoch),
                    Actor = "后台", Target = s.Target + "-实验室无线网络-LongName-123456789" }).ToArray();
            var incident = new IncidentSummary("1", steps[0].At, steps[^1].At, steps[0].Target,
                IncidentOutcome.RecoveredAfterAction, TimeSpan.FromSeconds(9), false, false, steps);
            view.ShowIncidents([incident]);
            DesktopFixture.Layout(window, 1180, 760);
            UiTransitionWait.Settle(window);
            Assert.True(view.OpenReplay.IsVisible);
            DesktopFixture.Save(window, $"overview-{theme}-{english}.png");
            Click(view.OpenReplay);
            DesktopFixture.Layout(window, 1180, 760);
            var replay = Assert.IsType<IncidentReplayView>(view.ReplayHost.Content);
            Assert.True(replay.IsVisible);
            Assert.Equal(5, replay.Nodes.Items.Count);
            Assert.Contains("HTTPS", replay.FindingTitle.Text);
            Assert.True(replay.ActionPicker.Visibility == Visibility.Collapsed);
            replay.Seek.Value = 2;
            Assert.Contains("Wi-Fi", replay.FindingTitle.Text);
            view.ShowIncidents([incident with { Steps = steps.Take(2).ToArray() }]);
            Assert.Equal(2, replay.Track.SelectedIndex);
            Click(replay.Next);
            Assert.Contains("HTTPS", replay.Difference.Text);
            Assert.False(replay.Next.IsEnabled);
            UiTransitionWait.Settle(window);
            DesktopFixture.Save(window, $"snapshot-{theme}-{english}.png");
            Click(replay.Play);
            Assert.True(replay.IsPlaying);
            Assert.Equal(0, replay.Track.SelectedIndex);
            Click(replay.Next);
            Assert.False(replay.IsPlaying);
            Click(replay.Back);
            Assert.Null(view.ReplayHost.Content);
            Assert.Equal("1", view.SelectedIncidentId);
            view.ShowIncidents([]);
            Click(view.OpenReplay);
            replay = Assert.IsType<IncidentReplayView>(view.ReplayHost.Content);
            replay.SourcePicker.SelectedIndex = (int)DrillScenario.Upstream;
            DesktopFixture.Layout(window, 1180, 760);
            UiTransitionWait.Settle(window);
            Assert.True(replay.ActionPicker.IsVisible);
            Assert.True(replay.Seek.ActualWidth > 50);
            Assert.Equal(4, replay.Track.Items.Count);
            DesktopFixture.Save(window, $"drill-{theme}-{english}.png");
            replay.ActionPicker.SelectedIndex = (int)DrillAction.Wait;
            Assert.Equal(3, replay.Track.Items.Count);
            replay.SourcePicker.SelectedIndex = (int)DrillScenario.Transient;
            replay.Track.SelectedIndex = 2;
            DesktopFixture.Layout(window, 900, 610);
            UiTransitionWait.Settle(window);
            Assert.Contains(english ? "ping" : "Ping", replay.Advice.Text);
            Assert.True(replay.BodyScroll.ExtentWidth <= replay.BodyScroll.ViewportWidth + 1);
            DesktopFixture.Save(window, $"small-{theme}-{english}.png");
            Click(replay.Play);
            DesktopFixture.ShowPage(window, "SettingsPanel");
            UiTransitionWait.Settle(window);
            Assert.False(replay.IsPlaying);
            Assert.Null(view.ReplayHost.Content);
        }, theme);
    }
}
