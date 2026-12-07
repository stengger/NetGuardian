using System.IO;
using System.Windows;
using System.Windows.Controls;
using NetGuardian.App.Updates;
using NetGuardian.Core.Localization;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class UpdateReleaseNotesTests
{
    private static readonly Version CurrentVersion = new(1, 4, 0);
    private static readonly PendingReleaseNotes CurrentNotes = new("1.4.0", "本版更新说明", DateTimeOffset.UnixEpoch);

    [Fact]
    public void 待展示记录可写入替换读取和清除()
    {
        var directory = Directory.CreateTempSubdirectory("NetGuardian-release-notes-");
        try
        {
            var store = new PendingReleaseNotesStore(directory.FullName, () => directory.FullName,
                _ => { }, file => file.Open(FileMode.CreateNew, FileAccess.Write, FileShare.None));
            Assert.Null(store.TryLoad());
            store.Save(CurrentNotes);
            Assert.Equal(CurrentNotes, store.TryLoad());
            var replacement = CurrentNotes with { Notes = "修改后的内容" };
            store.Save(replacement);
            Assert.Equal(replacement, store.TryLoad());
            Assert.Equal("pending-release-notes.json", Assert.Single(directory.GetFiles()).Name);
            store.Clear();
            store.Clear();
            Assert.Null(store.TryLoad());
            Assert.Empty(directory.GetFiles());
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(null, true, null, false, true, false, null)]
    [InlineData("无效版本", true, "1.4.1", false, true, false, null)]
    [InlineData("1.3.5", true, "1.4.0", true, true, true, "本版更新说明")]
    [InlineData("1.3.5", false, "1.4.0", false, true, true, null)]
    [InlineData("1.3.5", true, "1.4.1", true, true, false, null)]
    [InlineData("1.3.5", false, null, false, true, false, null)]
    [InlineData("1.4.0", true, null, false, false, false, null)]
    [InlineData("1.5.0", true, null, false, false, false, null)]
    public void 根据版本基线和待展示记录决定是否弹窗(string? lastSeen, bool enabled, string? pendingVersion,
        bool show, bool persist, bool clear, string? notes)
    {
        var pending = pendingVersion is null ? null : CurrentNotes with { Version = pendingVersion };
        var decision = UpdateReleaseNotesPolicy.Evaluate(CurrentVersion, enabled, lastSeen, pending);
        Assert.Equal((show, persist, clear, notes), decision);
        if (decision.ShouldClearPending)
        {
            var nextLaunch = UpdateReleaseNotesPolicy.Evaluate(CurrentVersion, enabled, CurrentVersion.ToString(), null);
            Assert.False(nextLaunch.ShouldShow);
        }
    }

    [Theory]
    [InlineData("zh-CN", "已更新至 NetGuardian v1.4.0", "知道了", "软件更新")]
    [InlineData("en-US", "Updated to NetGuardian v1.4.0", "Got it", "Software updates")]
    public void 更新日志以当前语言渲染并可选择复制(string language, string title, string buttonText, string fallback)
    {
        DesktopFixture.Run(owner =>
        {
            var localizer = new Localizer();
            localizer.SetLanguage(language);
            var dialog = new ReleaseNotesDialog(localizer, CurrentVersion, CurrentNotes.Notes)
            {
                Owner = owner, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, ShowActivated = false
            };
            foreach (var resources in owner.Resources.MergedDictionaries)
                dialog.Resources.MergedDictionaries.Add(resources);
            try
            {
                TestDesktopWindow.Show(dialog);
                dialog.UpdateLayout();
                Assert.Equal(title, dialog.Title);
                var body = Assert.Single(DesktopFixture.Descendants(dialog).OfType<TextBox>());
                Assert.True(body.IsReadOnly);
                Assert.Equal(ScrollBarVisibility.Auto, body.VerticalScrollBarVisibility);
                body.SelectAll();
                Assert.Equal(CurrentNotes.Notes, body.SelectedText);
                Assert.Contains(DesktopFixture.Descendants(dialog).OfType<Button>(), button => Equals(buttonText, button.Content));
            }
            finally { dialog.Close(); }

            var withoutNotes = new ReleaseNotesDialog(localizer, CurrentVersion, null);
            try
            {
                var shell = Assert.IsType<Grid>(withoutNotes.Content);
                var body = Assert.IsAssignableFrom<TextBox>(Assert.Single(shell.Children.OfType<ScrollViewer>()).Content);
                Assert.Contains(fallback, body.Text);
            }
            finally { withoutNotes.Close(); }
        });
    }
}
