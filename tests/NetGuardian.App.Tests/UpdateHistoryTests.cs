using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using NetGuardian.App.Presentation;
using NetGuardian.App.Updates;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Updates;
using Wpf.Ui.Appearance;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class UpdateHistoryTests
{
    private const string Failure = "原界面的 PID、路径或启动时间不匹配。";

    [Fact]
    public void 旧作业只读同一受保护目录的日志并保留失败原因()
    {
        var root = Directory.CreateTempSubdirectory("NetGuardian-history-");
        try
        {
            var job = root.CreateSubdirectory(Path.Combine("jobs", Guid.NewGuid().ToString()));
            var result = Path.Combine(root.FullName, "last-result.json");
            var log = Path.Combine(job.FullName, "update.log");
            var text = new Localizer();
            UpdateHistory? Load() => UpdateHistory.Load(root.FullName, _ => { });
            void Save(string directory, string stage = "WaitingForExit") =>
                File.WriteAllText(result, JsonSerializer.Serialize(new { Success = false, Stage = stage,
                    Message = Failure, Version = "1.8.10", RollbackSucceeded = false, JobDirectory = directory }));
            Assert.Null(Load());
            Save(job.FullName);
            var history = Assert.IsType<UpdateHistory>(Load());
            Assert.Equal(log, history.LogPath);
            Assert.Contains(Failure, history.Details(text));
            Assert.Contains("无需回滚", history.Details(text));
            Assert.Equal(text.T("UpdateLogMissing"), history.ReadLog(text, _ => { }));
            File.WriteAllText(log, "日志记录");
            Assert.Equal("日志记录", history.ReadLog(text, _ => { }));
            Assert.Equal(text.T("UpdateLogUnavailable"), history.ReadLog(text, item =>
            {
                if (item is FileInfo) throw new UnauthorizedAccessException();
            }));
            Assert.Equal(text.T("UpdateLogUnavailable"), history.ReadLog(text, _ => throw new IOException()));
            File.WriteAllText(log, new string('x', 256 * 1024 + 1));
            Assert.Equal(text.T("UpdateLogTooLarge"), history.ReadLog(text, _ => { }));
            foreach (var directory in new[] { root.FullName, Path.Combine(root.FullName, "jobs", "..", job.Name),
                @"\\server\share\jobs\" + job.Name, job.FullName + ":other" })
            {
                Save(directory);
                Assert.Null(Load()!.LogPath);
                Assert.Contains(Failure, Load()!.Details(text));
            }
            Save(job.FullName, "Installed");
            Assert.Null(Load());
            File.WriteAllText(result, """{"Success":false}""");
            Assert.Contains("无法确认回滚状态", Load()!.Details(text));
            File.WriteAllText(result, "[]");
            Assert.Null(Load());
            File.WriteAllText(result, "{");
            Assert.Null(Load());
            File.WriteAllText(result, new string(' ', 65536) + """{"Success":false}""");
            Assert.Null(Load());
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("Installing", true, "已成功回滚")]
    [InlineData("RollbackFailedAfterLaunchFailure", false, "回滚未成功")]
    [InlineData("RestartFailed", false, "无法确认回滚状态")]
    public void 回滚状态按阶段和结果区分且复制隐藏敏感信息(string stage, bool rollback, string expected)
    {
        var item = new UpdateHistory(false, "1.8.10", DateTime.Today, stage,
            @"C:\Users\Example\log.txt token=secret123", rollback, null);
        var summary = UpdateHistory.Redact(item.Details(new Localizer()));
        Assert.Contains(expected, summary);
        Assert.Contains(stage, summary);
        Assert.DoesNotContain("Example", summary);
        Assert.DoesNotContain("secret123", summary);
    }

    [Theory]
    [InlineData(ApplicationTheme.Dark, "zh-CN")]
    [InlineData(ApplicationTheme.Light, "en-US")]
    public void 上次失败自动展开且切换日志和刷新不重置折叠状态(ApplicationTheme theme, string language)
    {
        DesktopFixture.Run(window =>
        {
            var text = new Localizer();
            text.SetLanguage(language);
            DesktopFixture.SetLabels(window, text);
            PanelNavigationPresenter.Show(window, "SettingsPanel", text);
            using var http = new System.Net.Http.HttpClient();
            var version = typeof(MainWindow).Assembly.GetName().Version!;
            using var session = new UpdateSession(new GitHubUpdateService(http), version);
            UpdatePresentation.Apply(window, session, new Version(version.ToString(3)), text, true);
            T Find<T>(string name) => (T)window.FindName(name);
            Find<Wpf.Ui.Controls.ToggleSwitch>("AutoDownloadUpdatesCheckBox").Content = text.T("UpdateAutoDownload");
            Find<Wpf.Ui.Controls.ToggleSwitch>("ShowReleaseNotesAfterUpdateCheckBox").Content = text.T("UpdateShowReleaseNotes");
            Find<TextBlock>("AutoDownloadUpdatesDescription").Text = text.T("UpdateAutoDownloadDescription");
            var result = new UpdateHistory(false, "1.8.10", new DateTime(2026, 12, 22, 9, 30, 0),
                "WaitingForExit", Failure, false, @"C:\ProgramData\NetGuardian\updates\jobs\00000000-0000-0000-0000-000000000001\update.log");
            UpdatePresentation.ApplyHistory(window, text, result);
            var history = Find<Expander>("UpdateHistoryExpander");
            var log = Find<TextBox>("UpdateLogText");
            var scroll = Find<ScrollViewer>("SettingsScrollViewer");
            void Render(string mode)
            {
                DesktopFixture.Layout(window, 1040, 660);
                UiTransitionWait.Settle(window);
                scroll.ScrollToEnd();
                DesktopFixture.Layout(window, 1040, 660);
                Assert.InRange(scroll.ScrollableWidth, 0, 1);
                DesktopFixture.Save(window, $"history-{mode}-{theme}.png");
            }
            Render("error");
            Assert.True(history.IsExpanded);
            Assert.Contains(Failure, Find<TextBlock>("UpdateHistoryDetails").Text);
            foreach (var name in new[] { "UpdateGitHubButton", "UpdateCopyHistoryButton", "UpdateManualHistoryButton", "UpdateViewLogButton" })
                Assert.True(Find<Button>(name).IsVisible && Find<Button>(name).Focusable);
            Assert.False(log.IsVisible);
            UpdatePresentation.ToggleLog(window, text, () => "2026-12-22T01:30:00Z " +
                JsonSerializer.Serialize(new { result.Stage, result.Success, result.RollbackSucceeded }) + Environment.NewLine + Failure);
            Render("log");
            Assert.True(log.IsVisible && log.IsReadOnly);
            Assert.Contains("WaitingForExit", log.Text);
            UpdatePresentation.ToggleLog(window, text, () => throw new InvalidOperationException());
            Assert.False(log.IsVisible);
            history.IsExpanded = false;
            UpdatePresentation.ApplyHistory(window, text, result);
            Assert.False(history.IsExpanded);
        }, theme);
    }
}
