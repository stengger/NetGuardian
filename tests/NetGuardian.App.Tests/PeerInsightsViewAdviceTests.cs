using System.Text.Json;
using System.Windows;
using NetGuardian.App.Presentation;
using NetGuardian.App.Views;
using NetGuardian.Core.PeerDiagnostics;
using Wpf.Ui.Appearance;
using Xunit;
using static NetGuardian.App.Tests.ExperimentViewFixture;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class PeerInsightsViewAdviceTests
{
    private static ExperimentSummary Example(int back,int rate,Experience feeling)
    {
        var labels=new ExperimentLabels(Endpoint.PhoneA,Endpoint.Desktop,ScreenCount.Dual,rate,
            RemoteCategory.Uu,LinkCategory.Wireless,Workload.GameAndVideo,feeling)
            { Settings=new(144,ProxyCondition.Enabled,new(2560,1440),LinkCategory.Wired,BackgroundLoad.Quiet) };
        return ExperimentSummary.From(Rows(DateTimeOffset.UtcNow.AddMinutes(-back)),labels);
    }

    private static void Choose(PeerInsightsView panel,ExperimentStore store,Guid id)
    {
        var choices=store.Read();
        Assert.Equal(choices.Length,panel.Baselines.Items.Count);
        var index=Array.FindIndex(choices,item=>item.Id==id);
        Assert.True(index>=0);
        panel.Baselines.SelectedIndex=index;
    }

    [Theory]
    [InlineData(ApplicationTheme.Light,false,1180,760,false)]
    [InlineData(ApplicationTheme.Dark,false,960,500,true)]
    [InlineData(ApplicationTheme.Dark,true,1040,640,false)]
    [InlineData(ApplicationTheme.HighContrast,true,960,570,true)]
    public void 已保存的当前片段不重复计入且桌面复制和只读助手对照一致(
        ApplicationTheme theme,bool english,int width,int height,bool contrary)
    {
        var baseline=Example(5,30,Experience.Stutter);
        var past=new List<ExperimentSummary> { Example(9,30,Experience.Stutter),Example(7,14,Experience.Smooth),baseline };
        if (contrary)
        {
            past.Add(Example(13,30,Experience.Smooth));
            past.Add(Example(11,14,Experience.Stutter));
        }
        Run(theme,english,width,height,(window,view,store,rows) =>
        {
            var panel=view.Insights;
            Fill(panel);
            panel.Bitrate.SelectedItem="14";
            panel.Feeling.SelectedIndex=(int)Experience.Smooth;
            Save(panel,past.Count+1);
            var saved=store.Read();
            var current=Assert.Single(saved,s => s.Session==rows[0].Session);
            Choose(panel,store,baseline.Id);
            Press(panel.Compare);
            var advice=PeerTrialAdvice.Describe(baseline,current,saved,english);
            var result=advice.Evidence;
            Assert.Equal(contrary?TrialDecision.Conflicting:TrialDecision.KeepCurrent,result.Decision);
            Assert.Equal(contrary?3:2,result.Pairs);
            Assert.Equal(2,result.PreferSecond);
            Assert.Equal(contrary?1:0,result.PreferFirst);
            Assert.Equal(contrary?174:116,result.ComparedSeconds);
            Assert.Equal(0,result.Repeated);
            var comparison=panel.Message.Text;
            Assert.Equal(PeerInsights.Comparison(baseline,current,saved,english),comparison);
            Assert.Contains(advice.Summary,comparison);
            Assert.Contains(advice.Action,comparison);
            if (!contrary)
            {
                Assert.Contains("14 Mbps",advice.Action);
                Assert.Contains("30 Mbps",advice.Action);
                Assert.Equal(14,advice.BitrateMbps);
            }
            else
            {
                Assert.Null(advice.BitrateMbps);
                Assert.DoesNotContain("Mbps",advice.Action);
            }
            string next=english?"Next test   ":"下一次   ";
            var report=panel.ExportReport()!;
            Assert.EndsWith(comparison,report);
            Assert.Equal(1,report.Split(next).Length-1);
            Assert.DoesNotContain(next,panel.Report.Text);
            Assert.DoesNotContain(current.Session.ToString(),report);
            Assert.DoesNotContain(current.Id.ToString("N"),report);
            FocusPanel(window,view,panel.Message);
            DesktopFixture.Save(window,$"advice-{theme}-{english}.png");
            if (Environment.GetEnvironmentVariable("NETGUARDIAN_DESKTOP_PREVIEW_DIR") is { Length:>0 } folder)
                UiAuditCaptureTests.Save(window,folder,$"advice-150-{theme}-{english}.png",1.5);
            panel.Message.BringIntoView(new Rect(0,Math.Max(0,panel.Message.ActualHeight-35),150,30));
            UiTransitionWait.Settle(window);
            DesktopFixture.Save(window,$"advice-end-{theme}-{english}.png");
            panel.TagSection.IsExpanded=false;
            Assert.Equal(report,panel.ExportReport());
            panel.TagSection.IsExpanded=true;
            Assert.False(view.McpRead.IsChecked);
            view.McpRead.IsChecked=true;
            using (var client=new PeerMcpTests.Session())
            {
                var response=JsonSerializer.Deserialize<JsonElement>(client.Call("compare_experiments",
                    new { first=baseline.Id.ToString("N"),second=current.Id.ToString("N") }));
                Assert.Equal(comparison,response.GetProperty("report").GetString());
                var evidence=response.GetProperty("recommendation");
                Assert.Equal(result.Decision.ToString(),evidence.GetProperty("decision").GetString());
                Assert.Equal(result.Pairs,evidence.GetProperty("Pairs").GetInt32());
                Assert.Equal(0,evidence.GetProperty("Repeated").GetInt32());
                var action=response.GetProperty("next");
                Assert.Equal(advice.Step,action.GetProperty("step").GetString());
                Assert.Equal(advice.Action,action.GetProperty("text").GetString());
                var reverse=JsonSerializer.Deserialize<JsonElement>(client.Call("compare_experiments",
                    new { first=current.Id.ToString("N"),second=baseline.Id.ToString("N") }));
                Assert.Equal(contrary?"Conflicting":"TryBaseline",
                    reverse.GetProperty("recommendation").GetProperty("decision").GetString());
                client.Call("set_bitrate",new { value=14 },true);
                Assert.False(view.McpControl.IsChecked);
                view.McpRead.IsChecked=false;
                Assert.True(UiTransitionWait.UntilFrame(() => client.Closed,4000));
            }
            Assert.Equal(saved,store.Read());
            panel.TargetFps.Text="90";
            Assert.Empty(panel.Message.Text);
            Assert.Contains(next,panel.Report.Text);
            Assert.DoesNotContain(comparison,panel.ExportReport());
            Press(panel.Compare);
            Assert.Contains(english?"Descriptive only":"仅描述差异",panel.Message.Text);
            Assert.Contains(english?"Restore the other":"恢复其余条件",panel.Message.Text);
            Assert.Equal(1,panel.ExportReport()!.Split(next).Length-1);
            panel.Feeling.SelectedIndex=0;
            Assert.Empty(panel.Message.Text);
        },path =>
        {
            var store=new ExperimentStore(path);
            foreach (var item in past) store.Save(item);
            store.SetPinned(past[0].Id,true);
        });
    }

    [Fact]
    public void 仅一次改善和重复保存同一时段不能变成可试用的设置()
    {
        var baseline=Example(8,30,Experience.Stutter);
        Run(ApplicationTheme.Light,false,960,550,(window,view,store,_) =>
        {
            var panel=view.Insights;
            Fill(panel);
            panel.Feeling.SelectedIndex=(int)Experience.Smooth;
            panel.Bitrate.SelectedItem="14";
            for (int count=2;count<=3;count++)
            {
                Save(panel,count);
                Choose(panel,store,baseline.Id);
                Press(panel.Compare);
                Assert.Contains("独立对照 1 组",panel.Message.Text);
                Assert.Contains("还没有两组",panel.Message.Text);
                Assert.Contains("重复这一组",panel.Message.Text);
                Assert.DoesNotContain("可先保留",panel.Message.Text);
                Assert.Contains($"重复或重叠 {count-2}",panel.Message.Text);
            }
            panel.Baselines.SelectedIndex=0;
            Press(panel.Compare);
            Assert.Contains("重叠",panel.Message.Text);
            Assert.Contains("仅描述差异",panel.Message.Text);
        },path=>new ExperimentStore(path).Save(baseline));
    }
}
