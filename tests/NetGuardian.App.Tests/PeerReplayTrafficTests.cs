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
public sealed class PeerReplayTrafficTests
{
    [Theory]
    [InlineData(ApplicationTheme.Light,false,1180,760)]
    [InlineData(ApplicationTheme.Dark,false,960,500)]
    [InlineData(ApplicationTheme.Dark,true,960,500)]
    [InlineData(ApplicationTheme.HighContrast,true,960,600)]
    public void 从本机历史查选中秒不能串到其他会话或沿用旧排行(ApplicationTheme theme,bool english,int width,int height)
    {
        var dir = Directory.CreateTempSubdirectory("ng-traffic-replay-");
        try
        {
            var id = Guid.NewGuid();
            var at = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()-60);
            var start = at.AddMilliseconds(430);
            var rows = Enumerable.Range(0,4).Select(i =>
                new JournalEntry(id,i+1,new(new(start.AddSeconds(i),ExitKind.Ethernet,1,Down:1000,Up:i==2?15_000_000:2000)),
                    i == 0 ? null : new(1000L*i-1000,1000L*i),TimedProbe.Unknown,TimedProbe.Unknown,
                    TimedProbe.Unknown,1000L*i,start)).ToArray();
            rows[0] = rows[0] with { Frame = new(rows[0].Frame.Local with { Exit=ExitKind.Wireless }) };
            rows[1] = rows[1] with { Frame = new(rows[1].Frame.Local with { PublicA = -1,Exit=ExitKind.Wireless }),
                Wifi = new(1100,866.7,520,WirelessBand.Ghz5,44,true),
                PublicA = new(new(1000,1400),ProbeOutcome.TimedOut,null),ProbeTraffic = new(new(1000,1400),5_900_000) };
            new DiagnosticJournal(Path.Combine(dir.FullName,"journal")).AppendBatch(rows,id);
            var store = new TrafficJournal(Path.Combine(dir.FullName,"traffic"));
            var capture = Guid.NewGuid();
            store.Append(id,[new(capture,at.AddSeconds(1),TrafficQuality.Measured,[new(1,0,345,60,0,0)])
                { Parts=[new(new(TrafficScope.Loopback,Proxy:true),new(1,0,345,60,0,0))] }]);
            store.Append(Guid.NewGuid(),[new(Guid.NewGuid(),at.AddSeconds(2),TrafficQuality.Measured,[new(1,0,987,0,0,0)])]);
            DesktopFixture.Run(window =>
            {
                if (theme == ApplicationTheme.HighContrast)
                    window.Resources.MergedDictionaries.Add(AppThemePolicy.CreatePalette(theme));
                var text = new Localizer();
                text.SetLanguage(english?"en-US":"zh-CN");
                UiAuditCaptureTests.PopulateLabels(window,text);
                var view = (PeerDiagnosticsView)window.FindName("PeerView");
                view.LocalAddresses = () => ["127.0.0.1"];
                view.Initialize(dir.FullName,null);
                view.SetLanguage(english);
                void Press(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                try
                {
                    PanelNavigationPresenter.Show(window,"PeerToolsTab",text);
                    window.MinWidth=960;
                    window.MinHeight=500;
                    DesktopFixture.Layout(window,width,height);
                    using var frames = new UiTransitionWait.FrameRequests(window);
                    view.JournalPanel.IsExpanded=true;
                    Assert.True(UiTransitionWait.UntilFrame(() => view.Sessions.Items.Count==1,4000));
                    Press(view.ReplaySession);
                    view.Seek.Value = 0;
                    Assert.Contains(english?"No valid":"未取得",view.WifiText.Text);
                    view.Seek.Value = 1;
                    Assert.Contains(english?"Access point changed":"接入点已变",(string)view.WifiPanel.Header);
                    Assert.Contains("866.7 / 520 Mbps",view.WifiText.Text);
                    view.WifiPanel.IsExpanded = true;
                    UiTransitionWait.Settle(window);
                    view.WifiPanel.BringIntoView();
                    UiTransitionWait.Settle(window);
                    DesktopFixture.Save(window,$"wifi-link-{theme}-{english}.png");
                    view.WifiPanel.IsExpanded = false;
                    var check = Assert.IsType<Button>(view.FindName("ReplayTraffic"));
                    UiTransitionWait.Settle(window);
                    check.BringIntoView();
                    UiTransitionWait.Settle(window);
                    Assert.True(check.IsVisible);
                    Assert.Contains("118 Mbps",view.LocalText.Text);
                    Assert.Contains("1000–1400",view.LocalText.Text);
                    Assert.True(view.Seek.ActualWidth >= 90, view.Seek.ActualWidth.ToString());
                    DesktopFixture.Save(window,$"replay-point-{theme}-{english}.png");
                    Press(view.Play);
                    Press(check);
                    var traffic = view.Traffic;
                    Assert.True(UiTransitionWait.UntilFrame(() => traffic.Rows.Items.Count == 1,4000),traffic.Coverage.Text);
                    Assert.Contains("345 B",traffic.Rows.Items[0].ToString());
                    Assert.Contains("1 / 1",traffic.Coverage.Text);
                    Assert.Equal(english ? "Play" : "播放",view.Play.Content);
                    Assert.Equal(4,traffic.Range.SelectedIndex);
                    Assert.False(traffic.Toggle.IsEnabled);
                    UiTransitionWait.Settle(window);
                    DesktopFixture.Save(window,$"replay-rank-{theme}-{english}.png");
                    Assert.InRange(traffic.Rows.TranslatePoint(new Point(),view.Scroll).Y,0,
                        view.Scroll.ViewportHeight-traffic.Rows.ActualHeight);
                    view.Seek.Value = 2;
                    Assert.Equal(Visibility.Collapsed,view.WifiPanel.Visibility);
                    Assert.Empty(view.WifiText.Text);
                    Assert.Empty(traffic.Rows.Items);
                    Press(check);
                    Assert.True(UiTransitionWait.UntilFrame(() => traffic.Coverage.Text.Contains("0 / 1"),4000),traffic.Coverage.Text);
                    Assert.Empty(traffic.Rows.Items);
                    Assert.Contains(english?"unknown":"无记录",traffic.Coverage.Text);
                    var peak = Assert.IsType<Button>(view.FindName("PeakTraffic"));
                    Assert.True(peak.IsVisible);
                    Press(peak);
                    Assert.True(UiTransitionWait.UntilFrame(() => traffic.Rows.Items.Count == 1,4000),traffic.Coverage.Text);
                    Assert.Contains("120",traffic.Coverage.Text);
                    Assert.Contains(english ? "Loopback" : "回环",traffic.Rows.Items[0].ToString());
                    Assert.Contains(english ? "proxy" : "代理",traffic.Rows.Items[0].ToString());
                    Assert.Contains("345 B",traffic.Rows.Items[0].ToString());
                    UiTransitionWait.Settle(window);
                    DesktopFixture.Save(window,$"traffic-peak-{theme}-{english}.png");
                    view.Seek.Value = 1;
                    Press(check);
                    view.ShowClip(null);
                    UiTransitionWait.Settle(window);
                    Assert.Empty(traffic.Rows.Items);
                    Assert.False(check.IsVisible);
                    Assert.Contains(english?"replay":"回放",traffic.Coverage.Text);
                }
                finally { view.Shutdown(); }
            },theme==ApplicationTheme.HighContrast?ApplicationTheme.Dark:theme);
        }
        finally { dir.Delete(true); }
    }
}
