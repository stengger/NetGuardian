using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using NetGuardian.App.Presentation;
using NetGuardian.App.Views;
using NetGuardian.Core.Localization;
using NetGuardian.Core.PeerDiagnostics;
using Wpf.Ui.Appearance;
using Xunit;
using Frame = NetGuardian.Core.PeerDiagnostics.Frame;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class PeerWitnessViewTests
{
    private static void Press(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    [Theory]
    [InlineData(ApplicationTheme.Light,false,1230,780)]
    [InlineData(ApplicationTheme.Dark,false,1180,760)]
    [InlineData(ApplicationTheme.Light,true,960,500)]
    [InlineData(ApplicationTheme.Dark,true,960,500)]
    [InlineData(ApplicationTheme.HighContrast,true,960,580)]
    public void 本机导入同网对照不替换直连且手动平移不授予校时(ApplicationTheme theme,bool english,int width,int height)
    {
        var dir = Directory.CreateTempSubdirectory("ng-compare-");
        try
        {
            var at = DateTimeOffset.UtcNow.AddMinutes(-2);
            var main = new Clip(at,Marker.Stutter,Enumerable.Range(-3,4).Select(i =>
                new Frame(new(at.AddSeconds(i),ExitKind.Wireless,2,2,-1,-1,84,10,13_000_000),
                    new(new(at.AddSeconds(i),ExitKind.Ethernet,1,3,32,41,Up:100_000),17,new(0,9),new(1,10),true))).ToArray());
            var witness = new Clip(at,Marker.Stutter,Enumerable.Range(-3,4).Select(i =>
                new Frame(new(at.AddSeconds(i).AddMilliseconds(2350),ExitKind.Wireless,1,1,-1,-1,78,20,12_800_000),
                    new(new(at,Gateway:59999),59999,null,null,true))).ToArray(),true);
            var primary = new ClipStore(Path.Combine(dir.FullName,"clips")).SaveFile(main);
            var extra = Path.Combine(dir.FullName,"qa-name-never-shown.ngclip");
            ClipStore.Export(extra,witness);
            var source = File.ReadAllBytes(primary);
            var before = File.ReadAllBytes(extra);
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
                view.SetLanguage(english);
                view.PickWitness = () => extra;
                try
                {
                    PanelNavigationPresenter.Show(window,"PeerToolsTab",text);
                    window.MinWidth=960; window.MinHeight=500;
                    DesktopFixture.Layout(window,width,height);
                    using var frames = new UiTransitionWait.FrameRequests(window);
                    Assert.False(view.WitnessPanel.IsVisible);
                    Assert.True(UiTransitionWait.UntilFrame(()=>view.History.Items.Count==1,4000));
                    Press(view.Open);
                    view.WitnessPanel.IsExpanded=true;
                    UiTransitionWait.Settle(window);
                    Assert.True(view.WitnessPanel.IsVisible);
                    Assert.False(view.ImportWitness.IsEnabled);
                    view.WitnessRole.SelectedIndex=2;
                    Assert.True(view.ImportWitness.IsEnabled);
                    Press(view.ImportWitness);
                    Assert.True(UiTransitionWait.UntilFrame(()=>view.WitnessControls.IsVisible,4000),view.WitnessMessage.Text);
                    Assert.Equal(5,view.Seek.Maximum);
                    Assert.Contains("17 ms",view.Transport.Text);
                    Assert.Contains(english ? "Relative only" : "仅相对对照",view.WitnessLimits.Text);
                    Assert.Contains(english ? "Wi-Fi" : "无线",view.WitnessLimits.Text);
                    Assert.Contains(english ? "high upload" : "高上传",view.WitnessLimits.Text);
                    Assert.Contains(english ? "Partial reference" : "对照机片段不完整",view.WitnessLimits.Text);
                    Assert.DoesNotContain("qa-name",view.WitnessMessage.Text);
                    view.WitnessOffset.Text="86400001";
                    Press(view.ApplyWitnessOffset);
                    Assert.NotEmpty(view.WitnessMessage.Text);
                    Assert.Equal(5,view.Seek.Maximum);
                    view.WitnessOffset.Text="2350";
                    Press(view.ApplyWitnessOffset);
                    Assert.Equal(3,view.Seek.Maximum);
                    Assert.Equal(3,view.Seek.Value);
                    Assert.Contains("2350",view.WitnessLimits.Text);
                    Assert.Contains("17 ms",view.Transport.Text);
                    Assert.Contains("4/4",view.WitnessCoverage.Text);
                    Assert.Contains("4/4",view.LocalCoverage.Text);
                    Assert.Contains("0/4",view.PeerCoverage.Text);
                    Assert.Contains("102.4",view.WitnessText.Text);
                    Assert.DoesNotContain("59999",view.WitnessText.Text);
                    Assert.DoesNotContain("59999",view.Transport.Text);
                    Assert.True(view.WitnessOffset.Focusable);
                    Assert.NotEmpty(AutomationProperties.GetName(view.WitnessOffset));
                    view.WitnessPanel.IsExpanded=false;
                    UiTransitionWait.Settle(window);
                    view.WitnessPanel.IsExpanded=true;
                    UiTransitionWait.Settle(window);
                    bool narrow = width < 1100;
                    Assert.Equal(narrow,view.WitnessSelect.IsVisible);
                    if (narrow)
                    {
                        for(int i=0;i<3;i++)
                        {
                            view.WitnessSelect.SelectedIndex=i;
                            UiTransitionWait.Settle(window);
                            Assert.Equal(i==0,view.LocalCard.IsVisible);
                            Assert.Equal(i==1,view.PeerCard.IsVisible);
                            Assert.Equal(i==2,view.WitnessCard.IsVisible);
                        }
                    }
                    else Assert.True(view.LocalCard.IsVisible && view.PeerCard.IsVisible && view.WitnessCard.IsVisible);
                    Assert.True(view.Scroll.ExtentWidth <= view.Scroll.ViewportWidth+1);
                    view.Scroll.ScrollToVerticalOffset(view.Scroll.VerticalOffset+
                        view.WitnessPanel.TranslatePoint(new Point(),view.Scroll).Y);
                    UiTransitionWait.Settle(window);
                    DesktopFixture.Save(window,$"witness-top-{theme}-{english}.png");
                    view.Scroll.ScrollToVerticalOffset(view.Scroll.VerticalOffset+
                        view.WitnessCard.TranslatePoint(new Point(),view.Scroll).Y-4);
                    UiTransitionWait.Settle(window);
                    DesktopFixture.Save(window,$"witness-data-{theme}-{english}.png");
                    if (Environment.GetEnvironmentVariable("NETGUARDIAN_DESKTOP_PREVIEW_DIR") is { Length:>0 } folder)
                        UiAuditCaptureTests.Save(window,folder,$"witness-150-{theme}-{english}.png",1.5);
                    Press(view.ResetWitnessOffset);
                    Assert.Equal("0",view.WitnessOffset.Text);
                    Assert.Equal(5,view.Seek.Maximum);
                    view.Seek.Value=view.Seek.Maximum;
                    Assert.DoesNotContain("17 ms",view.Transport.Text);
                    Assert.Contains(english?"No samples":"暂无样本",view.LocalText.Text);
                    Assert.Contains("102.4",view.WitnessText.Text);
                    Press(view.RemoveWitness);
                    Assert.False(view.WitnessCard.IsVisible);
                    Assert.True(view.LocalCard.IsVisible && view.PeerCard.IsVisible);
                    Assert.Equal(3,view.Seek.Maximum);
                    Assert.Contains("17 ms",view.Transport.Text);
                    view.PickWitness = () => primary;
                    Press(view.ImportWitness);
                    Assert.True(UiTransitionWait.UntilFrame(()=>view.ImportWitness.IsEnabled,4000));
                    Assert.NotEmpty(view.WitnessMessage.Text);
                    Assert.False(view.WitnessCard.IsVisible);
                    Assert.Contains("17 ms",view.Transport.Text);
                    Assert.DoesNotContain(dir.FullName,view.WitnessMessage.Text);
                    view.ShowClip(main.Compare(witness),true);
                    Assert.False(view.WitnessPanel.IsVisible);
                    Assert.DoesNotContain("17 ms",view.Transport.Text);
                    Press(view.Live);
                    Assert.False(view.WitnessPanel.IsVisible);
                }
                finally { view.Shutdown(); }
            },theme == ApplicationTheme.HighContrast ? ApplicationTheme.Dark : theme);
            Assert.Equal(source,File.ReadAllBytes(primary));
            Assert.Equal(before,File.ReadAllBytes(extra));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void 取消和换片后迟到的读入不能覆盖当前回放()
    {
        var t=DateTimeOffset.UtcNow;
        var main=new Clip(t,Marker.Crash,[new(new(t),new(null,13,null,null,true))]);
        var next=new Clip(t,Marker.Stutter,[new(new(t),new(null,33,null,null,true))]);
        var extra=new Clip(t,Marker.Stutter,[new(new(t,Gateway:7))]);
        DesktopFixture.Run(window=>
        {
            var view=(PeerDiagnosticsView)window.FindName("PeerView");
            view.LocalAddresses=()=>["127.0.0.1"];
            PanelNavigationPresenter.Show(window,"PeerToolsTab",new Localizer());
            DesktopFixture.Layout(window,1180,760);
            using var frames = new UiTransitionWait.FrameRequests(window);
            try
            {
                foreach(bool cancel in new[]{true,false})
                {
                    var pending = new TaskCompletionSource<WitnessReplay>(TaskCreationOptions.RunContinuationsAsynchronously);
                    CancellationToken observed=default;
                    view.PickWitness=()=>"qa.ngclip";
                    view.ReadWitness=(_,_,_,token)=>{ observed=token;return pending.Task; };
                    view.ShowClip(main);
                    view.WitnessPanel.IsExpanded=true;
                    view.WitnessRole.SelectedIndex=1;
                    Press(view.ImportWitness);
                    Assert.False(view.ImportWitness.IsEnabled);
                    if(cancel)Press(view.CancelWitness);
                    else view.ShowClip(next);
                    Assert.True(observed.IsCancellationRequested);
                    pending.SetResult(WitnessReplay.Create(main,extra,MachineRole.Controller));
                    UiTransitionWait.Settle(window);
                    Assert.False(view.WitnessCard.IsVisible);
                    Assert.Contains(cancel?"13 ms":"33 ms",view.Transport.Text);
                }
                view.ShowClip(main);
                view.WitnessRole.SelectedIndex=2;
                view.ReadWitness=(a,_,role,_)=>Task.FromResult(WitnessReplay.Create(a,extra,role));
                Press(view.ImportWitness);
                Assert.Contains("控制端",view.WitnessLimits.Text);
                PanelNavigationPresenter.Show(window,"SettingsPanel",new Localizer());
                UiTransitionWait.Settle(window);
                Assert.Empty(view.WitnessText.Text);
            }
            finally { view.Shutdown(); }
        },ApplicationTheme.Light);
    }
}
