using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using NetGuardian.App.Presentation;
using NetGuardian.App.Views;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Models;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class IncidentPresentationTests
{
    private static IncidentSummary Incident(string id, string ssid, IncidentOutcome outcome)
    {
        var at = new DateTimeOffset(2026, 11, 22, 14, 05, 00, TimeSpan.FromHours(8));
        return new(id, at, outcome == IncidentOutcome.Open ? null : at.AddSeconds(36), ssid, outcome,
            TimeSpan.FromSeconds(36), false, false, [new(id, at, IncidentStepKind.Failure, "前台", "session", ssid)]);
    }

    [Fact]
    public void 首页能读到原网络结果及可复算的时长()
    {
        var text = IncidentPresentation.HomeText(Incident("a", "实验室主网", IncidentOutcome.NaturalRecovery));
        Assert.Contains("实验室主网", text);
        Assert.Contains("自然恢复", text);
        Assert.Contains("36 秒", text);
        Assert.Contains("暂无", IncidentPresentation.HomeText(null));
    }

    [Fact]
    public void 最近事件与恢复历史使用故障标识定位且语言切换保留标识()
    {
        var incident = Incident("同一故障", "实验室", IncidentOutcome.CauseUnknown);
        var localizer = new NetGuardian.Core.Localization.Localizer();
        var zh = IncidentPresentation.HistoryEntry(incident, localizer);
        localizer.SetLanguage("en-US");
        var en = IncidentPresentation.HistoryEntry(incident, localizer);
        Assert.Equal(incident.Id, IncidentPresentation.LinkedIncident(zh));
        Assert.Equal(incident.Id, IncidentPresentation.LinkedIncident(en));
        Assert.Contains("原因未确认", zh.Summary);
        Assert.Contains("cause unknown", en.Summary);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 旧日志只在详情解释证据范围且列表与时间线各有标题(bool english)
    {
        DesktopFixture.Run(window =>
        {
            var original = Incident("旧记录", "", IncidentOutcome.CauseUnknown);
            var incident = original with { IsLegacy = true, OriginalNetwork = null,
                Steps = [new(original.Id, original.StartedAt, IncidentStepKind.Failure, "旧版日志", "v1"), new("恢复", original.EndedAt!.Value, IncidentStepKind.LegacyRestored, "旧版日志", "v1", "恢复时的网络")] };
            var summary = IncidentPresentation.HomeText(incident, english);
            Assert.Contains(english ? "Recovery recorded" : "已记录恢复", summary);
            Assert.DoesNotContain(english ? "unknown" : "未知", summary);
            Assert.DoesNotContain("恢复时的网络", summary);
            Assert.Contains(english ? "Network at recovery: 恢复时的网络" : "恢复时网络：恢复时的网络", IncidentPresentation.Describe(incident.Steps[^1], english));
            var view = new IncidentTimelineView();
            ((ContentControl)window.FindName("IncidentViewHost")).Content = view;
            DesktopFixture.ShowPage(window, "IncidentPanel");
            view.SetLanguage(english);
            view.ShowIncidents([incident]);
            DesktopFixture.Layout(window, 1040, 660);
            var history = (TextBlock)view.FindName("HistoryHeading");
            var timeline = (TextBlock)view.FindName("TimelineHeading");
            Assert.True(history.IsVisible && timeline.IsVisible);
            Assert.True(timeline.TranslatePoint(new(), window).X > history.TranslatePoint(new(), window).X + history.ActualWidth);
            if (!english) DesktopFixture.Save(window, "故障记录分区.png");
            Assert.Equal(english ? "Incident history" : "历史故障", ((TextBlock)view.FindName("HistoryHeading")).Text);
            Assert.Equal(english ? "Incident timeline" : "本次故障经过", ((TextBlock)view.FindName("TimelineHeading")).Text);
            Assert.Contains(english ? "original network" : "断网前的网络", ((TextBlock)view.FindName("CountsText")).Text);
            Assert.False(((Expander)view.FindName("RawDetails")).IsExpanded);
        });
    }

    [Theory]
    [InlineData(Wpf.Ui.Appearance.ApplicationTheme.Dark, false)]
    [InlineData(Wpf.Ui.Appearance.ApplicationTheme.Light, false)]
    [InlineData(Wpf.Ui.Appearance.ApplicationTheme.Dark, true)]
    public void 故障选中项使用圆角淡色描边且支持键盘切换(Wpf.Ui.Appearance.ApplicationTheme theme, bool highContrast)
    {
        DesktopFixture.Run(window =>
        {
            if (highContrast) window.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/NetGuardian;component/Themes/Palette.HighContrast.xaml")
            });
            var view = new IncidentTimelineView();
            ((ContentControl)window.FindName("IncidentViewHost")).Content = view;
            DesktopFixture.ShowPage(window, "IncidentPanel");
            var original = Incident("第一条", "", IncidentOutcome.CauseUnknown);
            var legacy = original with { IsLegacy = true, OriginalNetwork = null,
                Steps = [new(original.Id, original.StartedAt, IncidentStepKind.Failure, "旧版日志", "v1"),
                    new("恢复", original.EndedAt!.Value, IncidentStepKind.LegacyRestored, "旧版日志", "v1", "恢复时的网络")] };
            view.ShowIncidents([legacy, Incident("第二条", "备用网络", IncidentOutcome.Open)]);
            DesktopFixture.Layout(window, 1040, 660);
            var list = (ListBox)view.FindName("HistoryList");
            var item = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
            item.ApplyTemplate();
            var surface = Assert.IsType<Border>(item.Template.FindName("IncidentRowSurface", item));
            Assert.Equal((CornerRadius)window.FindResource("CornerCard"), surface.CornerRadius);
            Assert.True(surface.CornerRadius.TopLeft > 0);
            Assert.Equal(new Thickness(1), surface.BorderThickness);
            Assert.Same(window.FindResource("RowSelectedBrush"), surface.Background);
            Assert.Same(window.FindResource("AccentTextFillColorPrimaryBrush"), surface.BorderBrush);
            Assert.Same(window.FindResource("TextFillColorPrimaryBrush"), item.Foreground);
            if (!highContrast) Assert.InRange(Assert.IsType<SolidColorBrush>(surface.Background).Color.A, (byte)1, (byte)100);
            Assert.Contains(item.Template.Triggers.OfType<Trigger>(), t => t.Property == UIElement.IsMouseOverProperty);
            Assert.Contains(item.Template.Triggers.OfType<Trigger>(), t => t.Property == UIElement.IsKeyboardFocusWithinProperty);
            item.Focus();
            item.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(item)!, Environment.TickCount, Key.Down)
                { RoutedEvent = Keyboard.KeyDownEvent });
            DesktopFixture.Layout(window, 1040, 660);
            Assert.Equal("第二条", view.SelectedIncidentId);
            Assert.Contains("备用网络", ((ItemsControl)view.FindName("StepsList")).Items.Cast<string>().Single());
            Assert.Same(window.FindResource("RowSelectedBrush"), ((Border)((ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(1)).Template
                .FindName("IncidentRowSurface", (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(1))).Background);
            list.SelectedIndex = 0;
            ((TabItem)window.FindName("IncidentsReportTab")).Focus();
            DesktopFixture.Layout(window, 1040, 660);
            var unselected = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(1);
            var unselectedSurface = (Border)unselected.Template.FindName("IncidentRowSurface", unselected);
            Assert.Equal(Colors.Transparent, Assert.IsType<SolidColorBrush>(unselectedSurface.Background).Color);
            Assert.Equal(Colors.Transparent, Assert.IsType<SolidColorBrush>(unselectedSurface.BorderBrush).Color);
            DesktopFixture.Save(window, $"故障记录圆角-{(highContrast ? "HighContrast" : theme.ToString())}.png");
        }, theme);
    }

    [Fact]
    public void 首页钻取指定记录刷新仍保留选择并可展开原始证据()
    {
        DesktopFixture.Run(_ =>
        {
            var view = new IncidentTimelineView();
            var a = Incident("第一条", "甲", IncidentOutcome.Open);
            var b = Incident("第二条", "乙", IncidentOutcome.CauseUnknown);
            view.ShowIncidents([a, b], b.Id);
            Assert.Equal(b.Id, view.SelectedIncidentId);
            var raw = (Expander)view.FindName("RawDetails");
            Assert.False(raw.IsExpanded);
            raw.IsExpanded = true;
            view.ShowIncidents([a with { OriginalNetwork = "新网络" }, b]);
            Assert.Equal(b.Id, view.SelectedIncidentId);
            Assert.True(raw.IsExpanded);
            view.ShowIncidents([a, b], a.Id);
            Assert.Equal(a.Id, view.SelectedIncidentId);
            Assert.False(raw.IsExpanded);
        });
    }

    [Theory]
    [InlineData("Dark", false)]
    [InlineData("Dark", true)]
    [InlineData("Light", false)]
    [InlineData("Light", true)]
    [InlineData("HighContrast", false)]
    [InlineData("HighContrast", true)]
    public void 故障列表与经过独立滚动且概览按视口折叠(string theme, bool english)
    {
        DesktopFixture.Run(window =>
        {
            if (theme == "HighContrast") window.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/NetGuardian;component/Themes/Palette.HighContrast.xaml")
            });
            window.MinWidth = 960;
            window.MinHeight = 500;
            var labels = new Localizer();
            labels.SetLanguage(english ? "en-US" : "zh-CN");
            UiAuditCaptureTests.PopulateLabels(window, labels);
            PanelNavigationPresenter.Show(window, "IncidentPanel", labels);
            var view = new IncidentTimelineView();
            ((ContentControl)window.FindName("IncidentViewHost")).Content = view;
            view.SetLanguage(english);
            view.ShowIncidents(LongHistory());
            var now = DateTimeOffset.Now;
            view.ShowObservability(new(7, 2, 2, 99.55, 8.5, 12, 100, [new("Lab-5G", 2, 2, 8.5)], ObservedSeconds: 36, CoveragePercent: 36d / 6048),
                new(30, 3, 3, 99.82, 9, 12, 100, [], ObservedSeconds: 2160000, CoveragePercent: 83.333), new(3, 38, 95, 88,
                [new(now.AddMinutes(-10), 32, 8, 2, 86, "Lab-5G", true), new(now.AddMinutes(-5), 98, 10, 3, 88, "Lab-5G", true), new(now, 38, 14, 4, 90, "Lab-5G", true)]));
            var history = (ListBox)view.FindName("HistoryList");
            var timeline = (ScrollViewer)view.FindName("TimelineScroll");
            var splitter = (GridSplitter)view.FindName("HistorySplitter");
            var trends = (ScrollViewer)view.FindName("TrendDetails");
            var toggle = (Button)view.FindName("TrendToggle");
            var details = (Grid)view.FindName("HistoryDetails");
            Assert.IsType<Grid>(view.Content);
            Assert.True(double.IsPositiveInfinity(history.MaxHeight));
            Assert.False(((Border)view.FindName("HistoryEmptyState")).IsVisible);
            foreach (var (width, height) in new[] { (1178, 758), (1040, 660), (960, 500) })
            {
                DesktopFixture.Layout(window, width, height);
                Assert.Equal(view.ActualHeight > 560, trends.IsVisible);
                Assert.Equal(toggle.Content, AutomationProperties.GetName(toggle));
                Assert.Equal(labels.T(trends.IsVisible ? "ObsCollapseTrends" : "ObsExpandTrends"), toggle.Content);
                Assert.True(history.ActualHeight > 36 && timeline.ViewportHeight > 36);
                var historyBounds = history.TransformToAncestor(view).TransformBounds(new Rect(history.RenderSize));
                var timelineBounds = timeline.TransformToAncestor(view).TransformBounds(new Rect(timeline.RenderSize));
                Assert.True(timelineBounds.Bottom <= view.ActualHeight + 1 && timelineBounds.Right <= view.ActualWidth + 1);
                Assert.True(historyBounds.Top >= ((Border)view.FindName("ObservabilityCard")).ActualHeight);
                if (view.ActualWidth >= 720)
                {
                    Assert.Equal(GridResizeDirection.Columns, splitter.ResizeDirection);
                    Assert.True(timelineBounds.Left > historyBounds.Right);
                }
                else
                {
                    Assert.Equal(GridResizeDirection.Rows, splitter.ResizeDirection);
                    Assert.True(timelineBounds.Top > historyBounds.Bottom);
                }
                DesktopFixture.Save(window, $"incidents-{theme}-{labels.Language}-{width}.png");
                var inner = DesktopFixture.Descendants(history).OfType<ScrollViewer>().First();
                Assert.True(inner.ScrollableHeight > 20 && timeline.ScrollableHeight > 20);
                var first = (ListBoxItem)history.ItemContainerGenerator.ContainerFromIndex(0);
                var surface = (Border)first.Template.FindName("IncidentRowSurface", first);
                var right = surface.TranslatePoint(new Point(surface.ActualWidth, 0), history).X;
                Assert.InRange(history.ActualWidth - right, 12, 16);
                Wheel(first, -120);
                DesktopFixture.Layout(window, width, height);
                Assert.True(inner.VerticalOffset > 0);
                Assert.Equal(0, timeline.VerticalOffset);
                var offset = inner.VerticalOffset;
                Wheel((ItemsControl)view.FindName("StepsList"), -120);
                DesktopFixture.Layout(window, width, height);
                Assert.Equal(offset, inner.VerticalOffset);
                Assert.True(timeline.VerticalOffset > 0);
                inner.ScrollToTop();
                timeline.ScrollToTop();
                DesktopFixture.Layout(window, width, height);
            }
            var collapsedHeight = details.ActualHeight;
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            DesktopFixture.Layout(window, 960, 500);
            Assert.True(trends.IsVisible && details.ActualHeight < collapsedHeight);
            Assert.True(details.ActualHeight >= 162 && timeline.ActualHeight > 0);
            DesktopFixture.Save(window, $"incidents-expanded-{theme}-{labels.Language}-960.png");
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            DesktopFixture.Layout(window, 960, 500);
            Assert.Equal(collapsedHeight, details.ActualHeight);
            DesktopFixture.Layout(window, 1178, 758);
            Assert.False(trends.IsVisible);
            timeline.ScrollToBottom();
            window.UpdateLayout();
            Assert.True(timeline.VerticalOffset > 0);
            var item = (ListBoxItem)history.ItemContainerGenerator.ContainerFromIndex(1);
            item.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                { RoutedEvent = Mouse.MouseDownEvent });
            DesktopFixture.Layout(window, 1178, 758);
            Assert.Equal("故障-1", view.SelectedIncidentId);
            Assert.Contains("Lab-1", (string)((ItemsControl)view.FindName("StepsList")).Items[0]);
            Assert.Equal(0, timeline.VerticalOffset);
        }, theme == "Light" ? Wpf.Ui.Appearance.ApplicationTheme.Light : Wpf.Ui.Appearance.ApplicationTheme.Dark);
    }

    private static IncidentSummary[] LongHistory() => Enumerable.Range(0, 60).Select(i =>
    {
        var incident = Incident($"故障-{i}", $"Lab-{i}", IncidentOutcome.NaturalRecovery);
        return incident with { Steps = Enumerable.Range(0, 30).Select(step =>
            new IncidentStep($"步骤-{i}-{step}", incident.StartedAt.AddSeconds(step),
                IncidentStepKind.Failure, "后台守护", "session", $"Lab-{i}")).ToArray() };
    }).ToArray();

    private static void Wheel(UIElement target, int delta)
    {
        var args = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta)
        {
            RoutedEvent = Mouse.PreviewMouseWheelEvent
        };
        target.RaiseEvent(args);
        if (args.Handled) return;
        args.RoutedEvent = Mouse.MouseWheelEvent;
        target.RaiseEvent(args);
    }
}
