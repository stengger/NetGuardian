using System.Globalization;
using System.Windows;
using NetGuardian.App.Views;
using NetGuardian.Core.PeerDiagnostics;
using Wpf.Ui.Appearance;
using Xunit;
using static NetGuardian.App.Tests.ExperimentViewFixture;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class PeerInsightsViewStreamTests
{
    [Fact]
    public void 未回放先补记可定位首个样本并保持焦点收起重开不串入迟到时点()
    {
        Run(ApplicationTheme.Dark,false,960,520,(window,view,store,rows) =>
        {
            view.ShowClip(null);
            var panel=view.Insights;
            var edit=panel.StreamNotes;
            Assert.False(panel.IsVisible);
            var first=rows[0].Frame.Local.At.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff",CultureInfo.InvariantCulture);
            view.MarkTime.Text=first;
            Press(view.StreamPast);
            Assert.True(UiTransitionWait.UntilFrame(() => panel.Save.IsEnabled && edit.Side.IsVisible &&
                edit.Start.Text=="0",4500),view.JournalInfo.Text+" "+edit.Feedback.Text);
            UiTransitionWait.Settle(window);
            Assert.True(edit.Side.IsKeyboardFocusWithin || System.Windows.Input.FocusManager.GetFocusedElement(window)==edit.Side);
            Assert.Equal(first,view.MarkTime.Text);
            Assert.Contains("本机 30 条",view.JournalInfo.Text);
            DesktopFixture.Save(window,"manual-focus.png");
            Assert.InRange(edit.Side.TranslatePoint(new Point(),view.Scroll).Y,0,
                view.Scroll.ViewportHeight-edit.Side.ActualHeight+1);
            edit.Side.SelectedIndex=(int)StreamSide.Controller;
            edit.Symptom.SelectedIndex=(int)StreamSymptom.Frozen;
            Press(edit.AddMark);
            Assert.True(edit.HasNotes);
            panel.Section.IsExpanded=false;
            panel.Section.IsExpanded=true;
            Assert.True(UiTransitionWait.UntilFrame(() => panel.Save.IsEnabled,4000));
            Assert.True(edit.HasNotes);
            Assert.Empty(edit.Start.Text);
            Assert.Contains("冻结",panel.ExportReport());
            panel.Section.IsExpanded=false;
            view.Seek.Value=6;
            Press(view.StreamHere);
            view.ShowClip(null);
            UiTransitionWait.Settle(window);
            Assert.False(panel.IsVisible);
            Assert.False(edit.HasInput);
            Assert.False(edit.HasNotes);
            Assert.False(edit.Editor.IsExpanded);
            Assert.Empty(store.Read());
        });
    }

    [Theory]
    [InlineData(ApplicationTheme.Light,false,1180,760)]
    [InlineData(ApplicationTheme.Dark,false,960,500)]
    [InlineData(ApplicationTheme.Dark,true,1040,650)]
    [InlineData(ApplicationTheme.HighContrast,true,960,570)]
    public void 从回放时点和补标区录入目标以外的手动串流读数(ApplicationTheme theme,bool english,int width,int height)
    {
        Run(theme,english,width,height,(window,view,store,rows) =>
        {
            var panel = view.Insights;
            var edit = panel.StreamNotes;
            Fill(panel);
            view.Seek.Value = 10;
            Press(view.StreamHere);
            Assert.True(edit.Editor.IsExpanded);
            Assert.Equal("10",edit.Start.Text);
            edit.Side.SelectedIndex = (int)StreamSide.Controller;
            edit.Symptom.SelectedIndex = (int)StreamSymptom.Blurry;
            edit.Mode.SelectedIndex = (int)StreamMode.Relay;
            edit.ActualRate.Text = "22.8";
            edit.ActualFps.Text = "21";
            edit.Loss.Text = "43.4";
            edit.PixelsWide.Text = "1920";
            edit.PixelsHigh.Text = "1080";
            Assert.True(UiTransitionWait.UntilFrame(() => edit.Side.IsVisible && edit.Side.ActualWidth>0,4000));
            FocusPanel(window,view,edit.Editor);
            DesktopFixture.Save(window,$"manual-input-{theme}-{english}.png");
            if (Environment.GetEnvironmentVariable("NETGUARDIAN_DESKTOP_PREVIEW_DIR") is { Length:>0 } folder)
                UiAuditCaptureTests.Save(window,folder,$"manual-150-{theme}-{english}.png",1.5);
            Press(panel.Save);
            Assert.Contains(english?"pending":"尚未提交",panel.Message.Text);
            Assert.Empty(store.Read());
            view.Seek.Value = 12;
            Press(view.StreamHere);
            Assert.Equal("10",edit.Start.Text);
            Assert.Equal("22.8",edit.ActualRate.Text);
            Press(edit.AddMark);
            Assert.Single(edit.Saved.Items.Cast<string>());
            Assert.Contains("22.8 Mbps",edit.PreviewText.Text);
            Assert.Contains("loss 43.4%",edit.PreviewText.Text);
            Assert.Contains("1920×1080",edit.PreviewText.Text);
            Assert.Contains(english?"earlier":"峰值窗在前",edit.PreviewText.Text);
            Assert.Contains(english?"Local adapter <15 Mbps":"本机对应窗口上传 <15 Mbps",edit.PreviewText.Text);
            Assert.Contains("≥75 Mbps",edit.PreviewText.Text);
            Press(view.SpecifyTime);
            view.MarkTime.Text = rows[0].Frame.Local.At.AddSeconds(-5).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff",
                CultureInfo.InvariantCulture);
            Press(view.StreamPast);
            Assert.Contains(english?"valid local time":"有效本地时间",view.JournalInfo.Text);
            Assert.Empty(edit.Start.Text);
            view.MarkTime.Text = rows[15].Frame.Local.At.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff",
                CultureInfo.InvariantCulture);
            Press(view.StreamPast);
            Assert.True(StreamObservation.TryOffset(edit.Start.Text,out int at),edit.Feedback.Text);
            Assert.Equal(15000,at);
            Assert.Contains(english?"Local samples 30":"本机 30 条",view.JournalInfo.Text);
            edit.End.Text = "21";
            edit.Side.SelectedIndex = (int)StreamSide.Host;
            edit.Mode.SelectedIndex = (int)StreamMode.Direct;
            edit.Symptom.SelectedIndex = (int)StreamSymptom.Smooth;
            edit.ActualRate.Text = "28.1";
            edit.ActualFps.Text = "48";
            edit.Loss.Text = "0";
            edit.FrameTime.Text = "11";
            Press(edit.AddMark);
            Assert.Equal(2,edit.Saved.Items.Count);
            Assert.Contains("loss 0%",edit.PreviewText.Text);
            Assert.Contains(english?"Range only":"仅时段",edit.PreviewText.Text);
            Assert.Contains("108 Mbps",edit.PreviewText.Text);
            Assert.Contains(english?"Process send peak —":"进程发送峰值 —",edit.PreviewText.Text);
            Assert.Contains("2/60",edit.PreviewText.Text);
            FocusPanel(window,view,edit.PreviewText);
            DesktopFixture.Save(window,$"manual-window-{theme}-{english}.png");
            edit.Editor.IsExpanded = false;
            var report = panel.ExportReport();
            Assert.Contains("30 Mbps",report);
            Assert.Contains("144 fps",report);
            Assert.Contains("2560×1440",report);
            Assert.Contains(edit.PreviewText.Text,report);
            Assert.DoesNotContain(rows[0].Session.ToString(),report);
            panel.TagSection.IsExpanded = false;
            Assert.Equal(report,panel.ExportReport());
            panel.TagSection.IsExpanded = true;
            Save(panel,1);
            var summary = Assert.Single(store.Read());
            Assert.Equal(30,summary.Labels.BitrateMbps);
            Assert.Equal(144,summary.Labels.Settings!.TargetFps);
            Assert.Equal(2,summary.Stream!.Marks.Length);
            Assert.Equal(StreamSide.Controller,summary.Stream.Marks[0].Side);
            Assert.Equal(StreamSource.Manual,summary.Stream.Marks[0].Source);
            Assert.Equal(new StreamUplink(0,3,false),summary.Stream.Marks[0].Uplink);
            Assert.Null(summary.Stream.Marks[1].Uplink);
            Assert.Equal(0,summary.Stream.Marks[1].Actual!.LossPercent);
            Assert.Equal(21000,summary.Stream.Marks[1].EndExclusiveMs);
            Assert.Contains(edit.PreviewText.Text,panel.SelectedBaseline.Text);
            if (!english && theme == ApplicationTheme.Light)
            {
                Assert.False(view.McpRead.IsChecked);
                view.McpRead.IsChecked = true;
                using var client = new PeerMcpTests.Session();
                var listing = client.Call("list_experiments");
                Assert.Contains("Manual",listing);
                Assert.Contains("22.8",listing);
                Assert.Contains("\"lossPercent\":0",listing);
                Assert.DoesNotContain(summary.Session.ToString(),listing);
                Assert.DoesNotContain(summary.Session.ToString("N"),listing);
                client.Call("save_stream_mark",error:true);
                client.Call("list_experiments",new { path="private" },true);
                Assert.False(view.McpControl.IsChecked);
                view.McpRead.IsChecked = false;
                Assert.True(UiTransitionWait.UntilFrame(() => client.Closed,4000));
                Assert.Single(store.Read());
            }
            Press(panel.Compare);
            Assert.Contains("22.8 Mbps",panel.Message.Text);
            Assert.Contains(panel.Message.Text,panel.ExportReport());
            panel.Range.SelectedIndex = 1;
            Assert.Empty(edit.PreviewText.Text);
            Assert.Empty(edit.Saved.Items.Cast<string>());
            Assert.True(UiTransitionWait.UntilFrame(() => panel.Save.IsEnabled,4000));
            Assert.Contains("28.1 Mbps",panel.SelectedBaseline.Text);
            Press(panel.Reuse);
            Assert.Empty(edit.PreviewText.Text);
            Assert.Empty(edit.Start.Text);
            Assert.False(edit.HasInput);
        });
    }

    [Fact]
    public void 未留意与跳帧仅保存症状错误和超限不落盘切换后清除()
    {
        Run(ApplicationTheme.Light,false,1000,620,(window,view,store,rows) =>
        {
            var panel = view.Insights;
            var edit = panel.StreamNotes;
            edit.Editor.IsExpanded=true;
            edit.Side.SelectedIndex=(int)StreamSide.Controller;
            edit.Start.Text="2";
            edit.End.Text="1";
            Press(edit.AddMark);
            Assert.Contains("终点",edit.Feedback.Text);
            edit.End.Clear();
            edit.ActualRate.Text="30M";
            Press(edit.AddMark);
            Assert.Contains("单位",edit.Feedback.Text);
            edit.ActualRate.Clear();
            edit.Loss.Text="100.01";
            Press(edit.AddMark);
            Assert.Contains("0–100",edit.Feedback.Text);
            edit.Loss.Clear();
            edit.PixelsHigh.Text="1080";
            Press(edit.AddMark);
            Assert.Contains("16384",edit.Feedback.Text);
            edit.PixelsHigh.Clear();
            Press(edit.AddMark);
            Assert.Contains("至少",edit.Feedback.Text);
            Assert.Empty(edit.Saved.Items.Cast<string>());
            foreach (var i in Enumerable.Range(0,StreamLog.Limit))
            {
                edit.Start.Text=i.ToString(CultureInfo.InvariantCulture);
                edit.Side.SelectedIndex=(int)StreamSide.Controller;
                edit.Symptom.SelectedIndex=(int)(i%3==0 ? StreamSymptom.Unnoticed :
                    i%3==1 ? StreamSymptom.Frozen : StreamSymptom.Skipping);
                Press(edit.AddMark);
                Assert.Equal(i+1,edit.Saved.Items.Count);
            }
            Press(edit.AddMark);
            Assert.Contains("最多 8",edit.Feedback.Text);
            Assert.Empty(store.Read());
            Press(edit.Remove);
            Assert.Equal(7,edit.Saved.Items.Count);
            Save(panel,1);
            var data = Assert.Single(store.Read()).Stream!;
            Assert.Equal(7,data.Marks.Length);
            Assert.All(data.Marks,m => Assert.Null(m.Actual));
            Assert.Contains("未留意",panel.SelectedBaseline.Text);
            Assert.Contains("跳帧",panel.SelectedBaseline.Text);
            Assert.Contains("冻结",panel.SelectedBaseline.Text);
            view.ShowClip(null);
            Assert.Empty(edit.PreviewText.Text);
            Assert.Empty(edit.Saved.Items.Cast<string>());
            Assert.False(panel.IsVisible);
            Assert.Null(panel.ExportReport());
        });
    }
}
