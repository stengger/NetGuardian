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
    [InlineData(ApplicationTheme.Light)]
    [InlineData(ApplicationTheme.Dark)]
    public void 先看无线再进窄窗测速仍按操作宽度排版(ApplicationTheme theme)
    {
        DesktopFixture.Run(window =>
        {
            window.MinWidth = 960;
            window.MinHeight = 500;
            var localizer = new Localizer();
            localizer.SetLanguage("en-US");
            UiAuditCaptureTests.PopulateLabels(window, localizer);
            PanelNavigationPresenter.Show(window, "WifiPanel", localizer);
            DesktopFixture.Layout(window, 960, 500);
            var tabs = (TabControl)window.FindName("ToolsTabControl");
            var speed = (SpeedTestView)window.FindName("SpeedView");
            var session = new SpeedTestSession();
            session.Begin();
            PanelNavigationPresenter.Show(window, "SpeedToolsTab", localizer);
            speed.Update(session, localizer, TimeSpan.Zero);
            DesktopFixture.Layout(window, 960, 500);
            UiTransitionWait.SettleWhileRendering(window);
            DesktopFixture.Save(window, $"speed-after-wifi-{theme}.png");
            var headers = tabs.Items.Cast<TabItem>().ToArray();
            var top = headers[0].TranslatePoint(new Point(), window).Y;
            Assert.All(headers, header => Assert.Equal(top, header.TranslatePoint(new Point(), window).Y));
            Assert.All(headers, header => Assert.InRange(header.Padding.Left, 5, 12));
            Assert.True(speed.CancelButton.IsVisible);
        }, theme);
    }

    [Theory]
    [InlineData(ApplicationTheme.Light)]
    [InlineData(ApplicationTheme.Dark)]
    public void 切换七个诊断子页及语言都提示当前操作(ApplicationTheme theme)
    {
        DesktopFixture.Run(window =>
        {
            var localizer = new Localizer();
            var tabs = (TabControl)window.FindName("ToolsTabControl");
            var title = (TextBlock)window.FindName("PageSubtitleText");
            var hints = new HashSet<string>();
            foreach (var language in new[] { "en-US", "zh-CN" })
            {
                localizer.SetLanguage(language);
                UiAuditCaptureTests.PopulateLabels(window, localizer);
                foreach (var tab in tabs.Items.Cast<TabItem>())
                {
                    tabs.SelectedItem = tab;
                    PanelNavigationPresenter.Show(window, "ToolsPanel", localizer);
                    DesktopFixture.Layout(window, 960, 500);
                    Assert.True(title.IsVisible && title.Text.Length > 6);
                    Assert.True(hints.Add(title.Text), title.Text);
                    Assert.DoesNotContain("ToolsTab", title.Text);
                    if (tab.Name == "PeerToolsTab")
                        Assert.Contains(language == "zh-CN" ? "回放" : "replay", title.Text);
                }
            }
        }, theme);
    }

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
                UiTransitionWait.SettleWhileRendering(window);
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
                if (name == "SpeedToolsTab")
                {
                    var scroll = DesktopFixture.Descendants(speed).OfType<ScrollViewer>().Single(s => s.Content == speed.ContentPanel);
                    Assert.True(scroll.ViewportHeight >= 95, $"测速状态可见高度 {scroll.ViewportHeight}");
                    Assert.True(speed.DownloadHint.IsVisible && speed.UploadHint.IsVisible && speed.ResponseHint.IsVisible);
                    Assert.Contains("Cloudflare", speed.DownloadHint.Text);
                    Assert.Contains("5 MB", speed.DownloadHint.Text);
                    Assert.Contains("1 MB", speed.UploadHint.Text);
                    Assert.Contains("HEAD", speed.ResponseHint.Text);
                    Assert.Contains(language == "zh-CN" ? "游戏" : "game", speed.ResponseHint.Text);
                }
                DesktopFixture.Save(window, $"tabs-{name}-{width}-{theme}-{language}.png");
            }
        }, theme);
    }
}
