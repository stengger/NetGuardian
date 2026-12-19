using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using NetGuardian.App.Updates;
using NetGuardian.App.Views;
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
        const string markdownNotes = "# NetGuardian v1.4.0\n\n## 核心改进\n\n- **隐私脱敏**: 替换 `Adapter-01` 并保留结构。\n- 支持 [发布页](https://github.com/Qiu220/NetGuardian) 链接。";
        DesktopFixture.Run(owner =>
        {
            var localizer = new Localizer();
            localizer.SetLanguage(language);
            var dialog = new ReleaseNotesDialog(localizer, CurrentVersion, markdownNotes)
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
                var notesView = Assert.Single(DesktopFixture.Descendants(dialog).OfType<ReleaseNotesView>());
                var viewer = Assert.Single(DesktopFixture.Descendants(notesView).OfType<FlowDocumentScrollViewer>());
                Assert.Equal(ScrollBarVisibility.Auto, viewer.VerticalScrollBarVisibility);
                var doc = Assert.IsType<FlowDocument>(notesView.Document);
                Assert.Contains(doc.Blocks, b => b is Paragraph p && p.FontWeight == FontWeights.SemiBold);
                var list = Assert.Single(doc.Blocks.OfType<List>());
                Assert.Equal(2, list.ListItems.Count);
                var firstItemPara = Assert.Single(list.ListItems.FirstListItem.Blocks.OfType<Paragraph>());
                Assert.Contains(firstItemPara.Inlines, i => i is Bold);
                Assert.Contains(firstItemPara.Inlines, i => i is Span s && s is not Bold && s is not Hyperlink);
                var secondItemPara = Assert.Single(list.ListItems.LastListItem.Blocks.OfType<Paragraph>());
                Assert.Contains(secondItemPara.Inlines, i => i is Hyperlink);

                var plainText = notesView.GetPlainText();
                Assert.Contains("隐私脱敏", plainText);
                Assert.Contains("Adapter-01", plainText);
                Assert.DoesNotContain("##", plainText);
                Assert.DoesNotContain("**", plainText);
                Assert.DoesNotContain("`", plainText);

                notesView.SelectAll();
                Assert.Contains("隐私脱敏", notesView.SelectedText);
                Assert.Contains(DesktopFixture.Descendants(dialog).OfType<Button>(), button => Equals(buttonText, button.Content));
            }
            finally { dialog.Close(); }

            var withoutNotes = new ReleaseNotesDialog(localizer, CurrentVersion, null);
            try
            {
                var shell = Assert.IsType<Grid>(withoutNotes.Content);
                var border = Assert.IsType<Border>(Assert.Single(shell.Children.OfType<ScrollViewer>()).Content);
                var notesView = Assert.IsType<ReleaseNotesView>(border.Child);
                Assert.Contains(fallback, notesView.GetPlainText());
            }
            finally { withoutNotes.Close(); }
        });
    }

    [Fact]
    public void 更新日志只把Https链接渲染为可导航链接()
    {
        DesktopFixture.Run(owner =>
        {
            var view = new ReleaseNotesView { Markdown = "[安全](https://example.com/a) [不安全](http://example.com/b)" };
            foreach (var resources in owner.Resources.MergedDictionaries)
                view.Resources.MergedDictionaries.Add(resources);
            view.UpdateLayout();

            var inlines = view.Document!.Blocks.OfType<Paragraph>().Single().Inlines.ToArray();
            var links = inlines.OfType<Hyperlink>().ToArray();
            Assert.Single(links);
            Assert.Equal("https", links[0].NavigateUri!.Scheme);
            Assert.Contains(inlines, inline => inline is Run run && run.Text.Contains("不安全"));
        });
    }
}
