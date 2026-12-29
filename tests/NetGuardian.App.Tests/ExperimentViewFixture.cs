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

internal static class ExperimentViewFixture
{
    internal static JournalEntry[] Rows(DateTimeOffset start, int length=30)
    {
        var session = Guid.NewGuid();
        return Enumerable.Range(0,length).Select(i =>
        {
            long tick = i*1000;
            var at = start.AddSeconds(i);
            var probe = i==7 ? new TimedProbe(new(tick,tick+400),ProbeOutcome.TimedOut,null)
                : new TimedProbe(new(tick,tick+12),ProbeOutcome.Reply,12);
            var local = new Reading(at,ExitKind.Ethernet,1,5,probe.Legacy,probe.Legacy,
                Up:i is 8 or 12 ? 13_500_000 : 180000,Down:700000,Cpu:30);
            return new JournalEntry(session,i+1,new(local,new(new(at),17,null,null,true,LinkMode.Direct)),
                i==0?null:new(tick-1000,tick),new(new(tick,tick+5),ProbeOutcome.Reply,5),probe,probe,tick,start)
                { Observation=new(new(1.5,2,2),null) };
        }).ToArray();
    }

    internal static void Press(Button button)
    {
        Assert.True(button.IsEnabled,button.Name);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    internal static void FocusPanel(Window window, PeerDiagnosticsView view, FrameworkElement element)
    {
        UiTransitionWait.Settle(window);
        view.Scroll.ScrollToVerticalOffset(view.Scroll.VerticalOffset+element.TranslatePoint(new Point(),view.Scroll).Y-6);
        UiTransitionWait.Settle(window);
        Assert.True(view.Scroll.ExtentWidth <= view.Scroll.ViewportWidth+1);
    }

    internal static void Run(ApplicationTheme theme, bool english, int width, int height,
        Action<Window,PeerDiagnosticsView,ExperimentStore,JournalEntry[]> test, Action<string>? prepare = null,
        bool replay = true)
    {
        var dir = Directory.CreateTempSubdirectory("ng-experiment-view-");
        try
        {
            var rows = Rows(DateTimeOffset.UtcNow.AddMinutes(-3));
            if (replay) new DiagnosticJournal(Path.Combine(dir.FullName,"journal")).AppendBatch(rows,rows[0].Session);
            var path = Path.Combine(dir.FullName,"experiments");
            prepare?.Invoke(path);
            var store = new ExperimentStore(path);
            DesktopFixture.Run(window =>
            {
                if (theme==ApplicationTheme.HighContrast)
                    window.Resources.MergedDictionaries.Add(AppThemePolicy.CreatePalette(theme));
                var text = new Localizer();
                text.SetLanguage(english ? "en-US" : "zh-CN");
                UiAuditCaptureTests.PopulateLabels(window,text);
                var view = (PeerDiagnosticsView)window.FindName("PeerView");
                view.LocalAddresses = () => ["127.0.0.1"];
                view.Initialize(dir.FullName,null);
                view.SetLanguage(english);
                try
                {
                    PanelNavigationPresenter.Show(window,"PeerToolsTab",text);
                    window.MinWidth=960;
                    window.MinHeight=500;
                    DesktopFixture.Layout(window,width,height);
                    using var frames = new UiTransitionWait.FrameRequests(window);
                    if (!replay)
                    {
                        test(window,view,store,[]);
                        return;
                    }
                    view.JournalPanel.IsExpanded=true;
                    Assert.True(UiTransitionWait.UntilFrame(() => view.Sessions.Items.Count==1,4000));
                    Press(view.ReplaySession);
                    var panel = view.Insights;
                    panel.Section.IsExpanded=true;
                    Assert.True(UiTransitionWait.UntilFrame(() => panel.Save.IsEnabled,4000),panel.Status.Text);
                    panel.TagSection.IsExpanded=true;
                    test(window,view,store,rows);
                }
                finally { view.Shutdown(); }
            },theme==ApplicationTheme.HighContrast ? ApplicationTheme.Dark : theme);
        }
        finally { dir.Delete(true); }
    }

    internal static void Fill(PeerInsightsView panel)
    {
        panel.Controller.SelectedIndex=(int)Endpoint.PhoneA;
        panel.Host.SelectedIndex=(int)Endpoint.Desktop;
        panel.Network.SelectedIndex=(int)LinkCategory.Wireless;
        panel.HostNetwork.SelectedIndex=(int)LinkCategory.Wired;
        panel.Remote.SelectedIndex=(int)RemoteCategory.Uu;
        panel.Screens.SelectedIndex=(int)ScreenCount.Dual;
        panel.Load.SelectedIndex=(int)Workload.GameAndVideo;
        panel.Proxy.SelectedIndex=(int)ProxyCondition.Enabled;
        panel.BackgroundLoad.SelectedIndex=(int)BackgroundLoad.Quiet;
        panel.Bitrate.SelectedItem="30";
        panel.TargetFps.Text="144";
        panel.TargetWidth.Text="2560";
        panel.TargetHeight.Text="1440";
        panel.Feeling.SelectedIndex=(int)Experience.Stutter;
    }

    internal static void Save(PeerInsightsView panel,int count)
    {
        Press(panel.Save);
        Assert.True(UiTransitionWait.UntilFrame(() => panel.Save.IsEnabled && panel.Baselines.Items.Count==count,5000),
            panel.Message.Text + " " + panel.Status.Text);
    }
}
