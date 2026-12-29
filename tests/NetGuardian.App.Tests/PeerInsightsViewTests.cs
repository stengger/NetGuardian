using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using NetGuardian.App.Views;
using NetGuardian.Core.PeerDiagnostics;
using NetGuardian.Core.Localization;
using NetGuardian.App.Presentation;
using Wpf.Ui.Appearance;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class PeerInsightsViewTests
{
    [Theory]
    [InlineData(ApplicationTheme.Light,false,1180,760)]
    [InlineData(ApplicationTheme.Dark,false,960,500)]
    [InlineData(ApplicationTheme.Dark,true,1030,630)]
    [InlineData(ApplicationTheme.HighContrast,true,960,500)]
    public void 回放保存实际档位和自定义值并复用条件不带旧体感(ApplicationTheme theme,bool english,int width,int height)
    {
        ExperimentViewFixture.Run(theme,english,width,height,(window,view,store,rows) =>
        {
            var panel = view.Insights;
            ExperimentViewFixture.Fill(panel);
            int count=0;
            foreach (var bitrate in new[] { "30","14","8" })
            {
                panel.Bitrate.SelectedItem=bitrate;
                ExperimentViewFixture.Save(panel,++count);
                Assert.Contains(bitrate+" Mbps",panel.SelectedBaseline.Text);
                Assert.Contains("2560×1440",panel.SelectedBaseline.Text);
                Assert.Contains("144 fps",panel.SelectedBaseline.Text);
            }
            panel.Bitrate.SelectedIndex=panel.Bitrate.Items.Count-1;
            Assert.Equal(Visibility.Visible,panel.CustomPanel.Visibility);
            foreach (var invalid in new[] { "","7.5","0","1001","14M","-12" })
            {
                panel.CustomBitrate.Text=invalid;
                ExperimentViewFixture.Press(panel.Save);
                Assert.Contains("1000",panel.Message.Text);
            }
            panel.CustomBitrate.Text="17";
            panel.TargetHeight.Text="abc";
            ExperimentViewFixture.Press(panel.Save);
            Assert.Contains("16384",panel.Message.Text);
            Assert.Equal(3,store.Read().Length);
            panel.TargetHeight.Text="1440";
            ExperimentViewFixture.Save(panel,4);
            Assert.Equal(new[] { 17,8,14,30 },store.Read().Select(s => s.Labels.BitrateMbps));
            Assert.All(store.Read(),s => Assert.True(s.Labels.Specified));
            ExperimentViewFixture.FocusPanel(window,view,panel.TagSection);
            panel.CustomBitrate.Focus();
            Assert.True(panel.CustomBitrate.IsFocused);
            DesktopFixture.Save(window,$"trial-settings-{theme}-{english}.png");
            if (Environment.GetEnvironmentVariable("NETGUARDIAN_DESKTOP_PREVIEW_DIR") is { Length:>0 } folder)
                UiAuditCaptureTests.Save(window,folder,$"trial-150-{theme}-{english}.png",1.5);
            ExperimentViewFixture.Press(panel.ClearLabels);
            Assert.Equal(0,panel.Bitrate.SelectedIndex);
            Assert.Empty(panel.TargetFps.Text);
            Assert.Empty(panel.CustomBitrate.Text);
            panel.Section.IsExpanded=false;
            panel.Section.IsExpanded=true;
            Assert.True(UiTransitionWait.UntilFrame(() => panel.Baselines.Items.Count==4 && panel.Save.IsEnabled,4000));
            ExperimentViewFixture.Press(panel.Reuse);
            Assert.Equal(0,panel.Feeling.SelectedIndex);
            Assert.Equal("17",panel.CustomBitrate.Text);
            Assert.Equal("144",panel.TargetFps.Text);
            panel.Baselines.SelectedIndex=1;
            panel.Feeling.SelectedIndex=(int)Experience.Smooth;
            ExperimentViewFixture.Press(panel.Compare);
            Assert.Contains("8 Mbps",panel.Message.Text);
            Assert.Contains("17 Mbps",panel.Message.Text);
            Assert.Contains(panel.Message.Text,panel.ExportReport());
            ExperimentViewFixture.FocusPanel(window,view,panel.SelectedBaseline);
            DesktopFixture.Save(window,$"trial-compare-{theme}-{english}.png");
            panel.TargetWidth.Text="1920";
            Assert.Empty(panel.Message.Text);
            panel.Bind(ExperimentViewFixture.Rows(rows[0].Frame.Local.At.AddSeconds(-40)),null,null,null,[],english);
            Assert.Empty(panel.TargetWidth.Text);
            Assert.Empty(panel.CustomBitrate.Text);
            Assert.Equal(0,panel.Proxy.SelectedIndex);
            Assert.Empty(panel.SelectedBaseline.Text);
        });
    }

    [Theory]
    [InlineData(ApplicationTheme.Dark,false,960,500)]
    [InlineData(ApplicationTheme.Light,false,1180,740)]
    [InlineData(ApplicationTheme.Dark,true,960,500)]
    [InlineData(ApplicationTheme.HighContrast,true,1000,620)]
    public void 置顶删除必须确认且新保存项按编号选中(ApplicationTheme theme,bool english,int width,int height)
    {
        ExperimentViewFixture.Run(theme,english,width,height,(window,view,store,rows) =>
        {
            var panel = view.Insights;
            void Press(Button b) => ExperimentViewFixture.Press(b);
            ExperimentViewFixture.Fill(panel);
            ExperimentViewFixture.Save(panel,1);
            var first = Assert.Single(store.Read());
            Press(panel.TogglePin);
            Assert.False(Assert.Single(store.Read()).Pinned);
            Assert.Contains(english?"1 hour":"1 小时",panel.ConfirmText.Text);
            ExperimentViewFixture.FocusPanel(window,view,panel.SelectedBaseline);
            DesktopFixture.Save(window,$"trial-pin-{theme}-{english}.png");
            Press(panel.CancelChange);
            Assert.False(Assert.Single(store.Read()).Pinned);
            Press(panel.TogglePin);
            panel.TagSection.IsExpanded=false;
            Assert.Equal(Visibility.Collapsed,panel.ConfirmPanel.Visibility);
            panel.TagSection.IsExpanded=true;
            Press(panel.TogglePin);
            Press(panel.ConfirmChange);
            Assert.True(UiTransitionWait.UntilFrame(() => panel.Save.IsEnabled &&
                panel.SelectedBaseline.Text.Contains(english?"Pinned":"已置顶"),5000),panel.Message.Text);
            Assert.True(Assert.Single(store.Read()).Pinned);
            panel.Bitrate.SelectedItem="14";
            ExperimentViewFixture.Save(panel,2);
            Assert.Equal(1,panel.Baselines.SelectedIndex);
            Assert.Contains("14 Mbps",panel.SelectedBaseline.Text);
            Assert.Contains(english?"verified":"已保存",panel.Message.Text);
            Press(panel.RemoveBaseline);
            panel.Baselines.SelectedIndex=0;
            Assert.Equal(Visibility.Collapsed,panel.ConfirmPanel.Visibility);
            Assert.Equal(2,store.Read().Length);
            Press(panel.TogglePin);
            Press(panel.ConfirmChange);
            Assert.True(UiTransitionWait.UntilFrame(() => panel.Save.IsEnabled &&
                panel.Message.Text.Contains(english?"unpinned":"已取消"),5000),panel.Message.Text);
            Assert.All(store.Read(),r => Assert.False(r.Pinned));
            Press(panel.RemoveBaseline);
            Assert.Contains(english?"Delete":"删除",panel.ConfirmText.Text);
            Press(panel.ConfirmChange);
            Assert.True(UiTransitionWait.UntilFrame(() => panel.Save.IsEnabled && panel.Baselines.Items.Count==1,5000));
            Assert.NotEqual(first.Id,Assert.Single(store.Read()).Id);
            Assert.Contains("14 Mbps",panel.SelectedBaseline.Text);
        });
    }

    [Theory]
    [InlineData(ApplicationTheme.Light,false)]
    [InlineData(ApplicationTheme.Dark,true)]
    public void 超期的置顶摘要先提示移除并支持放弃(ApplicationTheme theme,bool english)
    {
        var at = DateTimeOffset.UtcNow.AddDays(-8);
        ExperimentViewFixture.Run(theme,english,1000,620,(window,view,store,rows) =>
        {
            var panel = view.Insights;
            Assert.Contains(english?"Details expired":"明细已过期",panel.SelectedBaseline.Text);
            ExperimentViewFixture.Press(panel.Compare);
            Assert.Contains(english?"Descriptive":"仅描述",panel.Message.Text);
            ExperimentViewFixture.Press(panel.TogglePin);
            Assert.Contains(english?"immediately":"立即移除",panel.ConfirmText.Text);
            ExperimentViewFixture.FocusPanel(window,view,panel.SelectedBaseline);
            DesktopFixture.Save(window,$"expire-pin-{theme}-{english}.png");
            ExperimentViewFixture.Press(panel.CancelChange);
            Assert.True(Assert.Single(store.Read()).Pinned);
            ExperimentViewFixture.Press(panel.TogglePin);
            ExperimentViewFixture.Press(panel.ConfirmChange);
            Assert.True(UiTransitionWait.UntilFrame(() => panel.Save.IsEnabled && panel.Baselines.Items.Count==0,5000));
            Assert.Empty(store.Read());
            Assert.False(panel.TogglePin.IsEnabled);
            Assert.Empty(panel.SelectedBaseline.Text);
        },path =>
        {
            var previous = new ExperimentStore(path,()=>at.AddMinutes(1));
            var item = ExperimentSummary.From(ExperimentViewFixture.Rows(at),ExperimentLabels.Empty);
            previous.Save(item);
            previous.SetPinned(item.Id,true);
        });
    }

    [Fact]
    public void 没有逐秒记录仍可管理置顶摘要()
    {
        foreach (var (theme,english) in new[] { (ApplicationTheme.Light,false), (ApplicationTheme.Dark,true) })
        {
            var at = DateTimeOffset.UtcNow.AddDays(-9);
            ExperimentViewFixture.Run(theme,english,960,560,(window,view,store,_) =>
            {
                var panel = view.Insights;
                Assert.False(panel.IsVisible);
                ExperimentViewFixture.Press(view.ReviewHistory);
                UiTransitionWait.Settle(window);
                var manage = Assert.IsType<Button>(view.FindName("ManageBaselines"));
                Assert.True(manage.IsVisible);
                ExperimentViewFixture.Press(manage);
                Assert.Equal(Visibility.Visible,panel.TagSection.Visibility);
                Assert.True(UiTransitionWait.UntilFrame(() => panel.IsVisible && panel.TagSection.IsVisible &&
                    panel.TagSection.ActualHeight > 0,4000));
                Assert.True(panel.IsVisible);
                Assert.True(panel.TagSection.IsVisible);
                Assert.False(panel.Section.IsVisible);
                Assert.True(panel.TagSection.IsExpanded);
                Assert.True(UiTransitionWait.UntilFrame(() => panel.RemoveBaseline.IsEnabled,4000),panel.Message.Text);
                Assert.False(panel.Compare.IsEnabled);
                Assert.False(panel.Reuse.IsEnabled);
                Assert.False(panel.Save.IsVisible);
                Assert.False(panel.Save.IsEnabled);
                Assert.Contains(english?"Details expired":"明细已过期",panel.SelectedBaseline.Text);
                UiTransitionWait.Settle(window);
                Assert.InRange(panel.TagSection.TranslatePoint(new Point(),view.Scroll).Y,-1,view.Scroll.ViewportHeight-30);
                ExperimentViewFixture.Press(panel.TogglePin);
                Assert.Contains(english?"immediately":"立即移除",panel.ConfirmText.Text);
                panel.TagSection.IsExpanded = false;
                Assert.False(panel.ConfirmPanel.IsVisible);
                panel.TagSection.IsExpanded = true;
                Assert.True(UiTransitionWait.UntilFrame(() => panel.RemoveBaseline.IsEnabled,4000));
                ExperimentViewFixture.FocusPanel(window,view,panel.TagSection);
                DesktopFixture.Save(window,$"manage-empty-{theme}-{english}.png");
                ExperimentViewFixture.Press(panel.RemoveBaseline);
                ExperimentViewFixture.Press(panel.ConfirmChange);
                Assert.True(UiTransitionWait.UntilFrame(() => panel.Baselines.Items.Count==0 &&
                    panel.Message.Text.Contains(english?"removed":"已移除"),4000),panel.Message.Text);
                Assert.Empty(store.Read());
                Assert.False(panel.TogglePin.IsEnabled);
            },path =>
            {
                var old = new ExperimentStore(path,()=>at.AddMinutes(1));
                var item = ExperimentSummary.From(ExperimentViewFixture.Rows(at),ExperimentLabels.Empty);
                old.Save(item);
                old.SetPinned(item.Id,true);
            },replay:false);
        }
    }

    [Fact]
    public void 画质档按实际值选择并支持精确输入()
    {
        DesktopFixture.Run(window =>
        {
            var panel = ((PeerDiagnosticsView)window.FindName("PeerView")).Insights;
            foreach (var english in new[] { false, true })
            {
                panel.Bind([],null,null,null,[],english);
                foreach (var value in new[] { "30", "14", "8" })
                {
                    Assert.Contains(value,panel.Bitrate.Items.Cast<string>());
                    panel.Bitrate.SelectedItem = value;
                    Assert.Equal(value,panel.Bitrate.SelectedItem);
                }
                Assert.NotNull(panel.FindName("CustomBitrate"));
            }
        });
    }

    [Fact]
    public void 只有调用失败的分档保留缺口而不显示零分母()
    {
        var at = DateTimeOffset.UtcNow;
        var probe = new TimedProbe(new(0,400),ProbeOutcome.Failed,null);
        var row = new JournalEntry(Guid.NewGuid(),1,new(new(at,ExitKind.Ethernet,1)),
            null,TimedProbe.Unknown,probe,probe,0,at) { ProbeTraffic=new(new(0,400),100_000) };
        var line = DiagnosticTimeline.Build([row],10,[],[]);
        Assert.Equal(1,line.Uplink!.Waiting[0].Failed);
        Assert.DoesNotContain("0/0", PeerInsights.Bands(line,false));
        Assert.DoesNotContain("0/0", PeerInsights.Bands(line,true));
        Assert.Contains("失败 1", PeerInsights.Bands(line,false));
    }

    [Theory]
    [InlineData(ApplicationTheme.Light, false, 1180)]
    [InlineData(ApplicationTheme.Dark, false, 1040)]
    [InlineData(ApplicationTheme.Light, true, 960)]
    [InlineData(ApplicationTheme.HighContrast, true, 960)]
    public void 从双端历史切入报告再保存匿名实验(ApplicationTheme theme, bool english, int width)
    {
        var dir = Directory.CreateTempSubdirectory("ng-insights-");
        try
        {
            var id = Guid.NewGuid();
            var start = DateTimeOffset.UtcNow.AddMinutes(-4);
            var rows = Enumerable.Range(0, 60).Where(i => i is not (25 or 26 or 27)).Select(i =>
            {
                var slow = i is 6 or 45;
                long tick = i * 1000;
                TimedProbe Probe(int ms) => slow ? new(new(tick, tick + 750), ProbeOutcome.TimedOut, null)
                    : new(new(tick, tick + ms), ProbeOutcome.Reply, ms);
                var a = Probe(10 + i % 6);
                var b = Probe(12);
                return new JournalEntry(id, i+1, new(new(start.AddSeconds(i), ExitKind.Ethernet, 1, 2, a.Legacy, b.Legacy,
                    Down: 100000+i*5000, Up: i == 7 ? 13_500_000 : i == 12 ? 18_625_000 : 300000, Cpu: 30 + i%8)),
                    i == 0 ? null : new(tick-1000, tick), TimedProbe.Unknown, a, b, tick, start)
                {
                    SpeedTest = i is >= 32 and <= 38 ? new(start.AddSeconds(32), start.AddSeconds(38)) : null,
                    ProbeTraffic = i == 6 ? new(new(tick,tick+750),9_600_000) : null,
                    Protocol = i == 7 ? new(new(tick-1000,tick),new(40,2,50,0),new(null,null,null,null)) : null,
                    Performance = new(PerformanceState.Running, AppState.Responsive, 15, 50000000, i%24+24, null, null, 1500)
                };
            }).ToArray();
            new DiagnosticJournal(Path.Combine(dir.FullName, "journal")).AppendBatch(rows, id);
            var detail = new TrafficJournal(Path.Combine(dir.FullName,"traffic"));
            var capture = Guid.NewGuid();
            var second = DateTimeOffset.FromUnixTimeSeconds(start.ToUnixTimeSeconds());
            for (int i = 0; i < 60; i += 5)
            {
                if (i is 15 or 25) continue;
                detail.Append(id,Enumerable.Range(i,5).Select(n => new AppTrafficSecond(capture,second.AddSeconds(n),
                    TrafficQuality.Measured, [new(1,0,n == 12 ? 12_500_000 : 300_000 + n * 12000,0,0,0)])).ToArray());
            }
            DesktopFixture.Run(window =>
            {
                if (theme == ApplicationTheme.HighContrast)
                    window.Resources.MergedDictionaries.Add(AppThemePolicy.CreatePalette(theme));
                var text = new Localizer();
                text.SetLanguage(english ? "en-US" : "zh-CN");
                UiAuditCaptureTests.PopulateLabels(window, text);
                var view = (PeerDiagnosticsView)window.FindName("PeerView");
                view.LocalAddresses = () => ["127.0.0.1"];
                view.Initialize(dir.FullName, null);
                view.SetLanguage(english);
                try
                {
                    PanelNavigationPresenter.Show(window, "PeerToolsTab", text);
                    DesktopFixture.Layout(window, width, 760);
                    using var frames = new UiTransitionWait.FrameRequests(window);
                    view.JournalPanel.IsExpanded = true;
                    Assert.True(UiTransitionWait.UntilFrame(() => view.Sessions.Items.Count == 1, 4000));
                    view.ReplaySession.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var panel = view.Insights;
                    panel.Section.IsExpanded = true;
                    Assert.True(UiTransitionWait.UntilFrame(() => panel.Report.Text.Contains("149.0"), 5000), panel.Report.Text);
                    Assert.Contains("108.0", panel.Report.Text);
                    Assert.DoesNotContain(dir.FullName, panel.Report.Text);
                    Assert.NotNull(panel.Chart.Line);
                    Assert.Contains("4 / 114", panel.Report.Text);
                    Assert.Contains("100.0 Mbps", panel.Report.Text);
                    Assert.Contains(english ? "process" : "进程",panel.Report.Text);
                    Assert.Equal(100, panel.Chart.Line.Segments.SelectMany(s => s).Max(c => c.ProcessUpload?.Max));
                    Assert.Contains(panel.Chart.Line.Segments.SelectMany(s => s),c => c.ProcessUpload == null);
                    Assert.DoesNotContain(capture.ToString("N"),panel.Report.Text);
                    var legend = Assert.IsType<TextBlock>(panel.FindName("Legend"));
                    Assert.Contains(english ? "independent" : "刻度独立", legend.Text);
                    UiTransitionWait.Settle(window);
                    view.Scroll.ScrollToVerticalOffset(view.Scroll.VerticalOffset +
                        panel.Section.TranslatePoint(new Point(), view.Scroll).Y);
                    UiTransitionWait.Settle(window);
                    Assert.InRange(panel.Chart.TranslatePoint(new Point(), view.Scroll).Y, 0, view.Scroll.ViewportHeight - panel.Chart.ActualHeight);
                    UiTransitionWait.Settle(window);
                    DesktopFixture.Save(window, $"trends-{theme}-{english}.png");
                    Assert.Contains("≥75",panel.Bands.Text);
                    Assert.Contains(english ? "counterexamples" : "反例",panel.Bands.Text);
                    Assert.Contains(panel.Bands.Text,PeerInsights.Report(panel.Chart.Line,english));
                    panel.BandSection.IsExpanded=true;
                    UiTransitionWait.Settle(window);
                    view.Scroll.ScrollToVerticalOffset(view.Scroll.VerticalOffset +
                        panel.BandSection.TranslatePoint(new Point(),view.Scroll).Y);
                    UiTransitionWait.Settle(window);
                    Assert.InRange(panel.Bands.TranslatePoint(new Point(),view.Scroll).Y,0,view.Scroll.ViewportHeight-60);
                    DesktopFixture.Save(window,$"uplink-{theme}-{english}.png");
                    view.Scroll.ScrollToVerticalOffset(view.Scroll.VerticalOffset +
                        panel.Bands.TranslatePoint(new Point(0,panel.Bands.ActualHeight),view.Scroll).Y - view.Scroll.ViewportHeight + 10);
                    UiTransitionWait.Settle(window);
                    DesktopFixture.Save(window,$"uplink-end-{theme}-{english}.png");
                    panel.BandSection.IsExpanded=false;
                    var original = panel.Chart.Line;
                    var good = rows.Where(r => r.PublicA.Outcome == ProbeOutcome.Reply).ToArray();
                    var zero = DiagnosticTimeline.Build(good, 20, [], []);
                    Assert.Contains("0 / 110", PeerInsights.Report(zero, english));
                    panel.Chart.Display(zero, english);
                    panel.Report.Text = PeerInsights.Report(zero, english);
                    UiTransitionWait.Settle(window);
                    DesktopFixture.Save(window, $"trends-zero-{theme}-{english}.png");
                    var missing = DiagnosticTimeline.Build(rows.Select(r => r with
                        { PublicA = TimedProbe.Unknown, PublicB = new(null, ProbeOutcome.NotSent, null) }).ToArray(), 20, [], []);
                    Assert.Contains(english ? "No valid probes" : "无有效探测", PeerInsights.Report(missing, english));
                    panel.Chart.Display(original, english);
                    panel.Report.Text = PeerInsights.Report(original, english);
                    panel.TagSection.IsExpanded = true;
                    panel.Feeling.SelectedIndex = 1;
                    panel.Screens.SelectedIndex = 1;
                    panel.Save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.True(UiTransitionWait.UntilFrame(() => panel.Baselines.Items.Count == 1, 5000), panel.Message.Text);
                    panel.Baselines.SelectedIndex = 0;
                    panel.Screens.SelectedIndex = 2;
                    panel.Compare.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.Contains(english ? "Descriptive" : "仅描述", panel.Message.Text);
                    panel.TagSection.BringIntoView();
                    UiTransitionWait.Settle(window);
                    DesktopFixture.Save(window, $"comparison-{theme}-{english}.png");
                    Assert.DoesNotContain("1 gaps", panel.Report.Text);
                    var unknown = original with
                    {
                        Summary = original.Summary with { MeanGpu = null, MeanCpu = 0, ProbeP95Ms = null, GpuSamples = 0 }
                    };
                    panel.Chart.Display(unknown, english);
                    panel.Compare.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.DoesNotContain("—%", panel.Message.Text);
                    Assert.DoesNotContain("— ms", panel.Message.Text);
                    Assert.DoesNotContain("— Mbps", panel.Message.Text);
                    Assert.Contains(english ? "System CPU 0%" : "整机 CPU 0%", panel.Message.Text);
                    Assert.Contains(english ? "App GPU —" : "应用 GPU —", panel.Message.Text);
                    panel.Message.BringIntoView();
                    UiTransitionWait.Settle(window);
                    DesktopFixture.Save(window, $"comparison-missing-{theme}-{english}.png");
                    panel.Chart.Display(original, english);
                    Assert.Equal(7, panel.Chart.Line.Summary.Analysis.ActiveTests);
                    panel.Feeling.SelectedIndex = 2;
                    Assert.Empty(panel.Message.Text);
                    panel.Range.SelectedIndex = 1;
                    Assert.False(panel.Copy.IsEnabled);
                    Assert.Empty(AutomationProperties.GetName(panel.Chart));
                    Assert.True(UiTransitionWait.UntilFrame(() => panel.Chart.Line?.Summary.Count == 30, 4000));
                    DesktopFixture.ShowPage(window, "WifiPanel");
                    DesktopFixture.ShowPage(window, "PeerToolsTab");
                    Assert.True(UiTransitionWait.UntilFrame(() => panel.Chart.Line?.Summary.Count == 30 && panel.Save.IsEnabled, 4000));
                    panel.Save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    view.ShowClip(null);
                    Assert.False(panel.IsVisible);
                    Assert.Empty(panel.Report.Text);
                    Assert.Null(panel.Chart.Line);
                    Assert.Empty(AutomationProperties.GetName(panel.Chart));
                    Assert.False(panel.Save.IsEnabled);
                    Assert.False(panel.Copy.IsEnabled);
                    Assert.False(panel.Compare.IsEnabled);
                    Assert.True(UiTransitionWait.UntilFrame(() => new ExperimentStore(Path.Combine(dir.FullName, "experiments")).Read().Length == 2, 4000));
                    UiTransitionWait.Settle(window);
                    Assert.False(panel.Save.IsEnabled);
                    Assert.Empty(panel.Message.Text);
                }
                finally { view.Shutdown(); }
            }, theme == ApplicationTheme.HighContrast ? ApplicationTheme.Dark : theme);
        }
        finally { dir.Delete(true); }
    }
}
