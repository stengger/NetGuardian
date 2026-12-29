using System.ComponentModel;
using System.Globalization;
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
public sealed class PeerTrafficViewTests
{
    [Theory]
    [InlineData(ApplicationTheme.Dark,false,1180,760)]
    [InlineData(ApplicationTheme.Light,false,1040,720)]
    [InlineData(ApplicationTheme.Dark,true,960,500)]
    [InlineData(ApplicationTheme.Light,true,1180,760)]
    [InlineData(ApplicationTheme.HighContrast,false,960,600)]
    public void 限时采集只由本机明确发起且排行区分实时和匿名历史(ApplicationTheme theme,bool english,int width,int height)
    {
        var dir = Directory.CreateTempSubdirectory("ng-traffic-view-");
        try
        {
            DesktopFixture.Run(window =>
            {
                if (theme == ApplicationTheme.HighContrast)
                    window.Resources.MergedDictionaries.Add(AppThemePolicy.CreatePalette(theme));
                var text = new Localizer();
                text.SetLanguage(english ? "en-US" : "zh-CN");
                UiAuditCaptureTests.PopulateLabels(window,text);
                var view = (PeerDiagnosticsView)window.FindName("PeerView");
                view.LocalAddresses = () => ["127.0.0.1"];
                view.Initialize(dir.FullName,null);
                view.SampleSource = (_, token) => Task.Delay(Timeout.Infinite,token);
                view.SetLanguage(english);
                PanelNavigationPresenter.Show(window,"PeerToolsTab",text);
                window.MinWidth = 960;
                window.MinHeight = 500;
                DesktopFixture.Layout(window,width,height);
                using var frames = new UiTransitionWait.FrameRequests(window);
                var section = view.Traffic;
                var source = new Stub();
                var start = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()-90);
                int tick = 0, opens = 0, lag = 0;
                section.Create = (details,minutes) => new(details,minutes)
                {
                    Open = callback => { Interlocked.Increment(ref opens); source.Received=callback; return source; },
                    Clock = () => start.AddSeconds(tick + lag), Tick = () => (tick + lag) * 1000L,
                    Find = pid => pid == 3 ? null : new TrafficOwner(new(pid,start.UtcTicks),
                        pid == 1 ? "SampleStream-超长的模拟应用程序名称-0123456789-abcdefghijk" : "SampleVideo"),
                    Delay = async token =>
                    {
                        if (tick >= 15) await Task.Delay(Timeout.Infinite,token);
                        var at = start.AddSeconds(tick++);
                        source.Received!(new(at,1,10,1_500_000,new(TrafficScope.Loopback,Proxy:true)));
                        source.Received!(new(at,2,43,3_500_000));
                        source.Received!(new(at,3,26,4_000));
                    }
                };
                void Press(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                void Capture(string name)
                {
                    UiTransitionWait.Settle(window);
                    view.Scroll.ScrollToVerticalOffset(view.Scroll.VerticalOffset +
                        section.Section.TranslatePoint(new Point(),view.Scroll).Y);
                    UiTransitionWait.Settle(window);
                    Assert.InRange(section.Toggle.TranslatePoint(new Point(),view.Scroll).Y,0,
                        view.Scroll.ViewportHeight - section.Toggle.ActualHeight);
                    Assert.InRange(section.ActualWidth,300,view.Scroll.ViewportWidth);
                    DesktopFixture.Save(window,$"traffic-{name}-{theme}-{english}.png");
                    if (name == "live" && Environment.GetEnvironmentVariable("NETGUARDIAN_DESKTOP_PREVIEW_DIR") is { Length: > 0 } path)
                        UiAuditCaptureTests.Save(window,path,$"traffic-150-{theme}-{english}.png",1.5);
                    if (name is "live" or "custom")
                    {
                        view.Scroll.ScrollToVerticalOffset(view.Scroll.VerticalOffset +
                            section.Coverage.TranslatePoint(new Point(),view.Scroll).Y - 12);
                        UiTransitionWait.Settle(window);
                        Assert.InRange(section.Head.TranslatePoint(new Point(),view.Scroll).Y,
                            0,view.Scroll.ViewportHeight-section.Head.ActualHeight);
                        Assert.InRange(section.Rows.TranslatePoint(new Point(),view.Scroll).Y,
                            0,view.Scroll.ViewportHeight-section.Rows.ActualHeight);
                        DesktopFixture.Save(window,$"traffic-rows-{name}-{theme}-{english}.png");
                        if (name == "live" && Environment.GetEnvironmentVariable("NETGUARDIAN_DESKTOP_PREVIEW_DIR") is { Length: > 0 } folder)
                            UiAuditCaptureTests.Save(window,folder,$"traffic-rows-150-{theme}-{english}.png",1.5);
                    }
                }
                try
                {
                    Assert.False(section.Section.IsExpanded);
                    Assert.False(section.Toggle.IsEnabled);
                    Press(section.Toggle);
                    Assert.Equal(0,opens);
                    Press(view.Monitor);
                    section.Section.IsExpanded=true;
                    Assert.True(section.Toggle.IsEnabled);
                    Assert.Equal(0,opens);
                    Capture("empty");
                    Press(section.Toggle);
                    Assert.True(UiTransitionWait.UntilFrame(() => section.Rows.Items.Count == 3,4000),section.Status.Text);
                    Assert.Equal(1,opens);
                    Assert.False(section.Duration.IsEnabled);
                    Assert.Contains("SampleStream",section.Rows.Items[0].ToString());
                    Assert.Contains(english ? "Loopback" : "回环",section.Rows.Items[0].ToString());
                    Assert.Contains(english ? "ports" : "端口",section.Privacy.Text);
                    section.Order.SelectedIndex=1;
                    Assert.Contains("SampleVideo",section.Rows.Items[0].ToString());
                    Assert.DoesNotContain(english ? "left" : "剩余",section.Section.Header.ToString());
                    Capture("live");
                    section.WrapDetails.IsChecked = true;
                    UiTransitionWait.Settle(window);
                    Assert.Contains(DesktopFixture.Descendants(section.Rows).OfType<TextBlock>(),
                        item => item.Text.Contains("TCP") && item.TextWrapping == TextWrapping.Wrap);
                    section.WrapDetails.IsChecked = false;
                    lag = 5;
                    view.SetLanguage(english);
                    Assert.Empty(section.Rows.Items);
                    Assert.Contains(english ? "stale" : "过期",section.Coverage.Text);
                    Capture("stale");
                    lag = 0;
                    view.SetLanguage(english);
                    Assert.Equal(3,section.Rows.Items.Count);
                    section.Section.IsExpanded=false;
                    Assert.Equal(0,source.Stops);
                    Assert.Contains(english ? "left" : "剩余",section.Section.Header.ToString());
                    section.Section.IsExpanded=true;
                    Press(section.Toggle);
                    Assert.True(UiTransitionWait.UntilFrame(() => section.Duration.IsEnabled,4000));
                    Assert.Equal(1,source.Stops);
                    Assert.True(view.IsSamplingActive);
                    Assert.Contains("15",section.Status.Text);
                    section.Range.SelectedIndex=1;
                    Assert.True(UiTransitionWait.UntilFrame(() => section.Rows.Items.Count == 3,4000),section.Coverage.Text);
                    Assert.DoesNotContain("Sample",section.Rows.Items[0].ToString());
                    Assert.Contains("15",section.Coverage.Text);
                    Capture("recent");
                    section.Range.SelectedIndex=2;
                    Assert.True(UiTransitionWait.UntilFrame(() => section.RefreshButton.IsEnabled,4000));
                    section.Range.SelectedIndex=3;
                    section.From.Text = "invalid";
                    Press(section.RefreshButton);
                    Assert.Empty(section.Rows.Items);
                    Assert.Contains("yyyy",section.Coverage.Text);
                    string Local(DateTimeOffset t) => t.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture);
                    section.From.Text = Local(start.AddSeconds(2));
                    section.Until.Text = Local(start.AddSeconds(10));
                    Press(section.RefreshButton);
                    Assert.True(UiTransitionWait.UntilFrame(() => section.Rows.Items.Count == 3,4000));
                    Assert.Contains("8 / 8",section.Coverage.Text);
                    Capture("custom");
                    section.From.Text = Local(start.AddSeconds(3));
                    Assert.Empty(section.Rows.Items);
                    section.Range.SelectedIndex=0;
                    section.Create = (d,m) => new(d,m) { Open = _ => throw new Win32Exception(5) };
                    Press(section.Toggle);
                    Assert.True(UiTransitionWait.UntilFrame(() => section.Status.Text.Contains(english?"denied":"权限"),4000));
                    Assert.True(view.IsSamplingActive);
                    Capture("denied");
                    var next = new Stub();
                    section.Create = (d,m) => new(d,m){Open = _ => next};
                    Press(section.Toggle);
                    Assert.True(UiTransitionWait.UntilFrame(() => section.Running,4000));
                    Press(view.Monitor);
                    Assert.True(UiTransitionWait.UntilFrame(() => next.Stops == 1,4000));
                    Assert.False(view.IsSamplingActive);
                }
                finally { view.Shutdown(); }
            },theme == ApplicationTheme.HighContrast ? ApplicationTheme.Dark : theme);
        }
        finally { dir.Delete(true); }
    }

    private sealed class Stub : ITrafficTrace
    {
        public Action<NetworkSendReceive>? Received;
        public int Stops;
        public bool Lost => false;
        public bool StoppedCleanly => Stops == 1;
        public bool Healthy(bool flush = false) => Stops == 0;
        public ValueTask DisposeAsync() { Interlocked.Increment(ref Stops);return default; }
    }
}
