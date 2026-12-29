using System.Windows;
using System.Windows.Controls;
using NetGuardian.App.Presentation;
using NetGuardian.App.Views;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Network;
using Wpf.Ui.Appearance;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class DiagnosticTabLayoutTests
{
    [Theory]
    [InlineData(ApplicationTheme.Dark, "zh-CN")]
    [InlineData(ApplicationTheme.Light, "zh-CN")]
    [InlineData(ApplicationTheme.Dark, "en-US")]
    [InlineData(ApplicationTheme.Light, "en-US")]
    public void 七个诊断页签留有间距且小窗测速操作不会挤换行(ApplicationTheme theme, string language)
    {
        DesktopFixture.Run(window =>
        {
            window.MinWidth = 960;
            window.MinHeight = 500;
            var localizer = new Localizer();
            localizer.SetLanguage(language);
            UiAuditCaptureTests.PopulateLabels(window, localizer);
            var tabs = (TabControl)window.FindName("ToolsTabControl");
            var headers = tabs.Items.Cast<TabItem>().ToArray();
            Assert.Equal(7, headers.Length);
            var session = new SpeedTestSession();
            session.Begin();
            var speed = (SpeedTestView)window.FindName("SpeedView");
            Rect Bounds(FrameworkElement element) =>
                element.TransformToAncestor(window).TransformBounds(new Rect(element.RenderSize));

            foreach (var width in new[] { 1180, 960, 1040 })
            foreach (var name in new[] { "PeerToolsTab", "SpeedToolsTab" })
            {
                tabs.SelectedItem = window.FindName(name);
                PanelNavigationPresenter.Show(window, "ToolsPanel", localizer);
                speed.Update(session, localizer, TimeSpan.FromSeconds(1));
                DesktopFixture.Layout(window, width, width == 960 ? 500 : 760);
                UiTransitionWait.Settle(window);
                var row = headers.Select(Bounds).ToArray();
                Assert.All(row, rect => Assert.Equal(row[0].Top, rect.Top));
                var labels = headers.Select(header => Bounds(
                    (ContentPresenter)header.Template.FindName("HeaderLabel", header))).ToArray();
                for (var i = 1; i < labels.Length; i++)
                {
                    var gap = labels[i].Left - labels[i - 1].Right;
                    var minimum = width == 960 && name == "SpeedToolsTab" ? 10 : 24;
                    Assert.True(gap >= minimum, $"{width} / {name} / {language}：第 {i} 处文字间距 {gap}，应至少为 {minimum}");
                }
                var actions = (FrameworkElement)window.FindName("SpeedPageActions");
                var right = actions.IsVisible ? Bounds(actions).Left - 7 : Bounds(tabs).Right;
                Assert.True(row[^1].Right <= right, $"{width} / {language}：最后一项超出可用范围");
                Assert.Equal(name == "SpeedToolsTab", actions.IsVisible);
                DesktopFixture.Save(window, $"tabs-{name}-{width}-{theme}-{language}.png");
            }
        }, theme);
    }
}
