using System.IO;
using System.Windows;
using System.Windows.Controls;
using NetGuardian.App.Views;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Localization;
using NetGuardian.Core.PeerDiagnostics;
using Wpf.Ui.Appearance;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class PeerJournalViewTests
{
    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    [Theory]
    [InlineData(ApplicationTheme.Light)]
    [InlineData(ApplicationTheme.Dark)]
    public void 未配对快速补标与停止重启分别保存两轮(ApplicationTheme theme)
    {
        var dir = Directory.CreateTempSubdirectory("ng-stream-");
        try
        {
            DesktopFixture.Run(window =>
            {
                var view = (PeerDiagnosticsView)window.FindName("PeerView");
                view.Initialize(dir.FullName, null);
                view.LocalAddresses = () => ["127.0.0.1"];
                view.SampleSource = async (publish, token) =>
                {
                    var t = DateTimeOffset.UtcNow;
                    for (var i = -55; i <= 0; i++)
                        await publish(new(t.AddSeconds(i), ExitKind.Wireless, 1, 2, 10, 12, 70, 32000, 3000));
                    await Task.Delay(Timeout.Infinite, token);
                };
                try
                {
                    DesktopFixture.ShowPage(window, "PeerToolsTab");
                    using var frames = new UiTransitionWait.FrameRequests(window);
                    Click(view.Monitor);
                    Assert.True(UiTransitionWait.UntilFrame(() => view.Coverage.Text.Contains("#56"), 4000));
                    Assert.Contains("无读数", view.Coverage.Text);
                    view.JournalPanel.IsExpanded = true;
                    Assert.True(UiTransitionWait.UntilFrame(() => view.RefreshSessions.IsEnabled && view.PastThirty.IsEnabled, 3000));
                    Click(view.PastThirty);
                    Assert.True(UiTransitionWait.UntilFrame(() => view.History.Items.Count == 1, 4000), view.JournalInfo.Text);
                    PeerMiniWindow? opened = null;
                    view.ShowMini = dialog =>
                    {
                        opened = dialog;
                        dialog.Resources.MergedDictionaries.Add(window.Resources);
                        dialog.WindowStartupLocation = WindowStartupLocation.Manual;
                        dialog.ShowActivated = false;
                        dialog.Left = -20000;
                        dialog.Topmost = false;
                        TestDesktopWindow.Show(dialog);
                    };
                    Click(view.Mini);
                    var mini = Assert.IsType<PeerMiniWindow>(opened);
                    UiTransitionWait.Settle(mini);
                    DesktopFixture.Save(mini, $"journal-mini-{theme}.png");
                    Assert.Contains("对端采样与保存未确认", mini.Details.Text);
                    mini.Close();
                    Click(view.Monitor);
                    Click(view.Monitor);
                    Assert.True(UiTransitionWait.UntilFrame(() => view.Coverage.Text.Contains("#56"), 4000));
                    Click(view.Monitor);
                    Assert.True(UiTransitionWait.UntilFrame(() => view.JournalDrained.IsCompleted && view.Coverage.Text.Contains("已写入 #56"), 4000));
                    var result = new DiagnosticJournal(Path.Combine(dir.FullName, "journal")).Snapshot();
                    Assert.Equal(112, result.Rows.Length);
                    Assert.Equal(2, result.Closed.Count);
                }
                finally { view.Shutdown(); }
            }, theme);
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(ApplicationTheme.Light, false, 1180)]
    [InlineData(ApplicationTheme.Dark, false, 960)]
    [InlineData(ApplicationTheme.HighContrast, true, 960)]
    [InlineData(ApplicationTheme.Light, true, 960)]
    public void 重开后从双端页回放和补标且不自动开始采样(ApplicationTheme theme, bool english, int width)
    {
        var dir = Directory.CreateTempSubdirectory("ng-history-");
        try
        {
            var journal = new DiagnosticJournal(Path.Combine(dir.FullName, "journal"));
            var at = DateTimeOffset.UtcNow.AddMinutes(-2);
            var p = TimedProbe.Unknown;
            var id = Guid.NewGuid();
            var data = Enumerable.Range(-20, 31).Select(i => new JournalEntry(id, i + 21,
                new(new(at.AddSeconds(i), ExitKind.Ethernet, 1, 2, i == 0 ? -1 : 10, i == 0 ? -1 : 12,
                    Up: i == 0 ? 13_500_000 : 18_625_000)), null, p, p, p)).ToArray();
            journal.AppendBatch(data);
            var later = Guid.NewGuid();
            journal.AppendBatch([data[0] with { Session = later, Frame = new(new(at.AddMinutes(1))) }], later);
            DesktopFixture.Run(window =>
            {
                if (theme == ApplicationTheme.HighContrast)
                    window.Resources.MergedDictionaries.Add(AppThemePolicy.CreatePalette(theme));
                var labels = new Localizer();
                labels.SetLanguage(english ? "en-US" : "zh-CN");
                UiAuditCaptureTests.PopulateLabels(window, labels);
                var view = (PeerDiagnosticsView)window.FindName("PeerView");
                view.LocalAddresses = () => ["127.0.0.1"];
                view.Initialize(dir.FullName, null);
                view.SystemEvents = new((log, start, end) => log == "System" ?
                    [new(at.AddSeconds(20), "Microsoft-Windows-Kernel-Power", 41),
                     new(at.AddSeconds(22), "Microsoft-Windows-WER-SystemErrorReporting", 1001),
                     new(at.AddMinutes(1), "Microsoft-Windows-NDIS", 10400)] : []);
                view.SetLanguage(english);
                try
                {
                    DesktopFixture.ShowPage(window, "PeerToolsTab");
                    DesktopFixture.Layout(window, width, 760);
                    using var frames = new UiTransitionWait.FrameRequests(window);
                    view.JournalPanel.IsExpanded = true;
                    Assert.True(UiTransitionWait.UntilFrame(() => view.Sessions.Items.Count == 2, 5000), view.JournalInfo.Text);
                    view.Sessions.SelectedIndex = 1;
                    Assert.Contains(english ? "Interrupted" : "未正常结束", view.JournalInfo.Text);
                    Click(view.ReplaySession);
                    Assert.True(UiTransitionWait.UntilFrame(() => view.Seek.Maximum == 30, 3000));
                    Assert.False(view.IsSamplingActive);
                    Assert.Contains(english ? "past hour" : "最近一小时", view.McpHint.Text);
                    view.JournalPanel.BringIntoView();
                    UiTransitionWait.Settle(window);
                    DesktopFixture.Save(window, $"journal-{theme}-{english}.png");
                    if (Environment.GetEnvironmentVariable("NETGUARDIAN_DESKTOP_PREVIEW_DIR") is { Length: > 0 } path)
                        UiAuditCaptureTests.Save(window, path, $"journal-150-{theme}-{english}.png", 1.5);
                    view.EventPanel.IsExpanded = true;
                    Assert.Equal(2, view.EventRows.Items.Count);
                    Assert.True(UiTransitionWait.UntilFrame(() => view.EventRows.ActualHeight > 0, 3000));
                    UiTransitionWait.Settle(window);
                    var top = view.EventPanel.TranslatePoint(new Point(), view.Scroll).Y;
                    view.Scroll.ScrollToVerticalOffset(view.Scroll.VerticalOffset + top - 12);
                    UiTransitionWait.Settle(window);
                    var bottom = view.EventRows.TranslatePoint(new Point(0, view.EventRows.ActualHeight), view.Scroll).Y;
                    Assert.InRange(bottom, view.EventRows.ActualHeight, view.Scroll.ViewportHeight);
                    DesktopFixture.Save(window, $"events-{theme}-{english}.png");
                    view.MarkTime.Text = "25:60:00";
                    Click(view.SavePast);
                    Assert.Empty(view.History.Items);
                    view.MarkTime.Text = at.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff");
                    Click(view.SavePast);
                    Assert.True(UiTransitionWait.UntilFrame(() => view.History.Items.Count == 1, 4000), view.JournalInfo.Text);
                    var saved = ClipStore.Read(Assert.Single(Directory.GetFiles(Path.Combine(dir.FullName, "clips"))));
                    Assert.True(saved.Complete);
                    Assert.Equal(Marker.Stutter, saved.Kind);
                    Assert.False(view.IsSamplingActive);
                    Assert.Equal(32, journal.Snapshot().Rows.Length);
                }
                finally { view.Shutdown(); }
            }, theme == ApplicationTheme.HighContrast ? ApplicationTheme.Dark : theme);
        }
        finally { dir.Delete(true); }
    }
}
