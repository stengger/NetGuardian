using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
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
                    var local = Assert.IsType<TextBlock>(view.FindName("LocalCoverage"));
                    var peer = Assert.IsType<TextBlock>(view.FindName("PeerCoverage"));
                    Assert.True(UiTransitionWait.UntilFrame(() => local.Text.Contains("#56"), 4000));
                    Assert.Contains("无读数", peer.Text);
                    Assert.DoesNotContain("对端", local.Text);
                    Assert.Contains("本机采样中", local.Text);
                    Assert.Contains("未连接", peer.Text);
                    Assert.Contains("本轮内存", Assert.IsType<string>(view.Rolling.Content));
                    Assert.Contains("7 天", view.HistoryTitle.Text);
                    Assert.Contains("本机记录", Assert.IsType<string>(view.JournalPanel.Header));
                    Assert.True(view.JournalPanel.TranslatePoint(new(), view.Scroll).Y < view.HistoryTitle.TranslatePoint(new(), view.Scroll).Y);
                    Assert.True(view.HistoryTitle.TranslatePoint(new(), view.Scroll).Y < view.Connection.TranslatePoint(new(), view.Scroll).Y);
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
                    Assert.Contains("标记本机", mini.Mark.Content.ToString());
                    Assert.Contains("对端采样与保存未确认", mini.Details.Text);
                    Assert.Single(mini.Details.Text.Split('\n'), s => s.Contains("采样中"));
                    Assert.DoesNotContain("未建立直连或摘要通道", mini.Details.Text);
                    Assert.Contains("#56", mini.Details.Text);
                    mini.Close();
                    Click(view.Monitor);
                    Click(view.Monitor);
                    Assert.True(UiTransitionWait.UntilFrame(() => local.Text.Contains("#56"), 4000));
                    Click(view.Monitor);
                    Assert.True(UiTransitionWait.UntilFrame(() => view.JournalDrained.IsCompleted && local.Text.Contains("已写入 #56"), 4000));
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
    [InlineData(ApplicationTheme.HighContrast, false, 960)]
    [InlineData(ApplicationTheme.HighContrast, true, 960)]
    [InlineData(ApplicationTheme.Light, true, 960)]
    public void 重开后从双端页回放和补标且不自动开始采样(ApplicationTheme theme, bool english, int width)
    {
        var dir = Directory.CreateTempSubdirectory("ng-history-");
        try
        {
            var journal = new DiagnosticJournal(Path.Combine(dir.FullName, "journal"));
            var at = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddMinutes(-2).ToUnixTimeMilliseconds()).AddTicks(700);
            var p = TimedProbe.Unknown;
            var id = Guid.NewGuid();
            var data = Enumerable.Range(-20, 31).Select(i => new JournalEntry(id, i + 21,
                new(new(at.AddSeconds(i), ExitKind.Ethernet, 1, 2, i == 0 ? -1 : 10, i == 0 ? -1 : 12,
                    Up: i == 0 ? 13_500_000 : 18_625_000)), null, p, p, p)).ToArray();
            data[^1] = data[^1] with
            {
                Performance = new(PerformanceState.Running, AppState.Responsive, 7.5, 512 * 1024 * 1024, 61.2, 28.6, null, 1240) { Codec = 41.2 },
                Protocol = new(new(29000, 30250), new(250, 5, 1200, 0), new(null, null, 10, null)),
                SpeedTest = new(at.AddSeconds(8), at.AddSeconds(10))
            };
            journal.AppendBatch(data);
            var later = Guid.NewGuid();
            journal.AppendBatch([data[0] with { Session = later, Frame = new(new(at.AddMinutes(1))) }], later);
            DesktopFixture.Run(window =>
            {
                window.MinWidth = 960;
                if (theme == ApplicationTheme.HighContrast)
                {
                    // 仅模拟窗口资源。与正式入口一致地替换旧调色板，避免混用深色主题和系统浅色。
                    var dictionaries = window.Resources.MergedDictionaries;
                    var preset = english ? "HCBlack" : "HCWhite";
                    dictionaries[0] = new ResourceDictionary
                    { Source = new Uri($"pack://application:,,,/Wpf.Ui;component/Resources/Theme/{preset}.xaml") };
                    var palette = AppThemePolicy.CreatePalette(theme);
                    palette[SystemColors.WindowColorKey] = english ? Colors.Black : Colors.White;
                    palette[SystemColors.WindowTextColorKey] = english ? Colors.White : Colors.Black;
                    palette[SystemColors.HighlightColorKey] = english ? Colors.Yellow : Colors.Navy;
                    palette[SystemColors.HighlightTextColorKey] = english ? Colors.Black : Colors.White;
                    var previous = Assert.Single(dictionaries, d => d.Source?.OriginalString.Contains("Palette.") == true);
                    dictionaries[dictionaries.IndexOf(previous)] = palette;
                    ((Panel)window.Content).SetResourceReference(Panel.BackgroundProperty, "ApplicationBackgroundBrush");
                    DesktopFixture.Layout(window, width, 760);
                }
                var labels = new Localizer();
                labels.SetLanguage(english ? "en-US" : "zh-CN");
                window.Language = System.Windows.Markup.XmlLanguage.GetLanguage(labels.Language);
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
                    PanelNavigationPresenter.Show(window, "PeerToolsTab", labels);
                    DesktopFixture.Layout(window, width, 760);
                    Assert.Equal((double)width, window.ActualWidth);
                    using var frames = new UiTransitionWait.FrameRequests(window);
                    var review = Assert.IsType<Button>(view.FindName("ReviewHistory"));
                    Assert.True(review.IsVisible);
                    Click(review);
                    Assert.True(UiTransitionWait.UntilFrame(() => view.Sessions.Items.Count == 2, 5000), view.JournalInfo.Text);
                    view.Sessions.SelectedIndex = 1;
                    Assert.Contains(english ? "Interrupted" : "未正常结束", view.JournalInfo.Text);
                    Assert.False(view.PastTen.IsEnabled);
                    Assert.False(view.PastThirty.IsEnabled);
                    Click(view.ReplaySession);
                    Assert.True(UiTransitionWait.UntilFrame(() => view.Seek.Maximum == 30, 3000));
                    Assert.False(view.IsSamplingActive);
                    Assert.Contains(english ? "past hour" : "最近一小时", view.McpHint.Text);
                    Assert.True(view.PerformancePanel.IsVisible);
                    Assert.Contains("512", view.PerformanceText.Text);
                    Assert.DoesNotContain("—%", view.LocalText.Text);
                    Assert.Contains(english ? "System CPU —" : "整机 CPU —", view.LocalText.Text);
                    Assert.Equal(labels.T("DiagnosticsWorkspace"), ((TextBlock)window.FindName("PageTitleText")).Text);
                    Assert.Contains("GPU", view.PerformanceText.Text);
                    Assert.Contains(english ? "Combined video" : "合并编解码", view.PerformanceText.Text);
                    Assert.Contains("41.2%", view.PerformanceText.Text);
                    Assert.Contains(english ? "Decode —" : "解码 —", view.PerformanceText.Text);
                    Assert.Contains("1.24", Assert.IsType<string>(view.PerformancePanel.Header));
                    view.PerformancePanel.IsExpanded = true;
                    UiTransitionWait.Settle(window);
                    view.PerformancePanel.BringIntoView();
                    UiTransitionWait.Settle(window);
                    DesktopFixture.Save(window, $"performance-{theme}-{english}.png");
                    if (Environment.GetEnvironmentVariable("NETGUARDIAN_DESKTOP_PREVIEW_DIR") is { Length: > 0 } plot)
                        UiAuditCaptureTests.Save(window, plot, $"performance-150-{theme}-{english}.png", 1.5);
                    view.PerformancePanel.IsExpanded = false;
                    Assert.True(view.ProtocolPanel.IsVisible);
                    Assert.Contains("IPv4", view.ProtocolText.Text);
                    Assert.Contains("IPv6", view.ProtocolText.Text);
                    Assert.Contains("200.0", view.ProtocolText.Text);
                    Assert.Contains(english ? "Speed test" : "主动测速", view.LocalText.Text);
                    view.ProtocolPanel.IsExpanded = true;
                    UiTransitionWait.Settle(window);
                    DesktopFixture.Save(window, $"protocol-{theme}-{english}.png");
                    var localReplay = Assert.IsType<TextBlock>(view.FindName("LocalCoverage"));
                    var peerReplay = Assert.IsType<TextBlock>(view.FindName("PeerCoverage"));
                    Assert.Contains(english ? "Replay" : "回放", localReplay.Text);
                    Assert.Contains(english ? "unconfirmed" : "未确认", peerReplay.Text);
                    Assert.DoesNotContain(english ? "stopped" : "已停止", localReplay.Text);
                    view.Seek.Value = 0;
                    Assert.False(view.ProtocolPanel.IsVisible);
                    Assert.False(view.PerformancePanel.IsVisible);
                    view.Seek.Value = 30;
                    view.ProtocolPanel.IsExpanded = false;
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
                    Assert.False(view.MarkTime.IsVisible);
                    view.Sessions.SelectedIndex = 0;
                    Click(view.ChooseTime);
                    Assert.Equal(1, view.Sessions.SelectedIndex);
                    Click(view.UsePosition);
                    Click(view.SpecifyTime);
                    Assert.True(view.MarkTime.IsVisible);
                    Assert.False(view.ReplayMark.IsVisible);
                    view.MarkTime.Text = "25:60:00";
                    Click(view.SavePast);
                    Assert.Empty(view.History.Items);
                    view.Seek.Value = 20;
                    Assert.Contains(at.ToLocalTime().ToString("HH:mm:ss"), view.Position.Text);
                    view.Sessions.SelectedIndex = 0;
                    view.JournalPanel.IsExpanded = false;
                    var replayMark = Assert.IsType<Button>(view.FindName("ReplayMark"));
                    Assert.True(replayMark.IsVisible && replayMark.IsEnabled);
                    Assert.Contains(at.ToLocalTime().ToString("HH:mm:ss.fff"), replayMark.Content.ToString());
                    view.Playback.BringIntoView();
                    UiTransitionWait.Settle(window);
                    DesktopFixture.Save(window, $"replay-mark-{theme}-{english}.png");
                    if (Environment.GetEnvironmentVariable("NETGUARDIAN_DESKTOP_PREVIEW_DIR") is { Length: > 0 } preview)
                        foreach (var scale in new[] { 1.25, 1.5, 2 })
                            UiAuditCaptureTests.Save(window, preview, $"replay-mark-{scale * 100:0}-{theme}-{english}.png", scale);
                    Click(replayMark);
                    Assert.True(UiTransitionWait.UntilFrame(() => view.History.Items.Count == 1, 5000));
                    var savedPosition = ClipStore.Read(Assert.Single(Directory.GetFiles(Path.Combine(dir.FullName, "clips"))));
                    Assert.Equal(at, savedPosition.At);
                    Assert.True(savedPosition.Complete);
                    Assert.Equal(20, view.Seek.Value);
                    Click(view.ChooseTime);
                    Assert.True(UiTransitionWait.UntilFrame(() => view.Sessions.Items.Count == 2, 5000));
                    Assert.Equal(1, view.Sessions.SelectedIndex);
                    Assert.False(replayMark.IsVisible);
                    Assert.True(view.SavePast.IsVisible);
                    UiTransitionWait.Settle(window);
                    var focused = System.Windows.Input.FocusManager.GetFocusedElement(window);
                    Assert.True(view.MarkTime.IsKeyboardFocusWithin || focused == view.MarkTime,
                        $"逻辑焦点：{(focused as FrameworkElement)?.Name}，时间选区：{view.MarkTime.SelectionLength}");
                    Assert.Equal(view.MarkTime.Text, view.MarkTime.SelectedText);
                    Assert.Contains(at.ToLocalTime().ToString("HH:mm:ss.fff"), view.MarkTime.Text);
                    foreach (var field in new FrameworkElement[] { view.MarkTime, view.SavePast })
                    {
                        var point = field.TranslatePoint(new Point(), view.Scroll);
                        Assert.InRange(point.Y, 0, view.Scroll.ViewportHeight - field.ActualHeight);
                        Assert.InRange(point.X, 0, view.Scroll.ViewportWidth - field.ActualWidth);
                    }
                    DesktopFixture.Save(window, $"specified-{theme}-{english}.png");
                    view.MarkTime.Text = at.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff");
                    Click(view.SavePast);
                    Assert.True(UiTransitionWait.UntilFrame(() => view.History.Items.Count == 2, 4000), view.JournalInfo.Text);
                    Assert.False(replayMark.IsVisible);
                    var saved = Assert.Single(Directory.GetFiles(Path.Combine(dir.FullName, "clips"))
                        .Select(ClipStore.Read), item => item.At == at.AddTicks(-700));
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
