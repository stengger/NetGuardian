using System.IO;
using System.Windows;
using System.Windows.Controls;
using NetGuardian.App.Presentation;
using NetGuardian.App.Updates;
using NetGuardian.App.Views;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Updates;
using Wpf.Ui.Appearance;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class ReplayReleaseNotesTests
{
    [Theory]
    [InlineData(ApplicationTheme.Light)]
    [InlineData(ApplicationTheme.Dark)]
    public void 回放版本说明可在设置与首次启动窗口阅读(ApplicationTheme theme)
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
        var notes = File.ReadAllText(Path.Combine(root, "docs", "2026-12-23-release-1.9.0.md"));
        DesktopFixture.Run(window =>
        {
            var text = new Localizer();
            var old = new Version(1, 8, 13);
            DesktopFixture.ShowPage(window, "SettingsPanel");
            using var session = new UpdateSession(new Feed(notes), old);
            session.CheckAsync().GetAwaiter().GetResult();
            UpdatePresentation.Apply(window, session, old, text, true);
            var expander = (Expander)window.FindName("UpdateNotesExpander");
            expander.IsExpanded = true;
            DesktopFixture.Layout(window, 1180, 760);
            UiTransitionWait.Settle(window);
            ((ScrollViewer)window.FindName("SettingsScrollViewer")).ScrollToEnd();
            UiTransitionWait.Settle(window);
            Check((ReleaseNotesView)window.FindName("UpdateNotesView"));
            DesktopFixture.Save(window, $"update-{theme}.png");
            var dialog = new ReleaseNotesDialog(text, new Version(1, 9, 0), notes)
            {
                Owner = window, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, ShowActivated = false
            };
            foreach (var resources in window.Resources.MergedDictionaries)
                dialog.Resources.MergedDictionaries.Add(resources);
            try
            {
                TestDesktopWindow.Show(dialog);
                UiTransitionWait.Settle(dialog);
                Check(Assert.Single(DesktopFixture.Descendants(dialog).OfType<ReleaseNotesView>()));
                DesktopFixture.Save(dialog, $"notes-{theme}.png");
            }
            finally { dialog.Close(); }
        }, theme);
    }

    private static void Check(ReleaseNotesView view)
    {
        Assert.True(view.IsVisible && view.ActualHeight > 0);
        var content = view.GetPlainText();
        Assert.Contains("故障回放", content);
        Assert.Contains("恢复演练", content);
        Assert.Contains("证据与建议", content);
        Assert.DoesNotContain("**", content);
    }

    private sealed class Feed(string notes) : IUpdateService
    {
        public Task<UpdateRelease?> CheckAsync(Version version, CancellationToken token) => Task.FromResult<UpdateRelease?>(new(
            new Version(1, 9, 0), notes, new Uri("https://github.com/stengger/NetGuardian/releases/tag/v1.9.0"),
            new UpdateAsset("setup.exe", new Uri("https://github.com"), 100, null),
            new UpdateAsset("setup.exe.sha256", new Uri("https://github.com"), 100, null)));
        public Task<DownloadedUpdate> DownloadAsync(UpdateRelease release, string directory, IProgress<UpdateProgress>? progress, CancellationToken token) =>
            throw new NotSupportedException();
    }
}
