using System.IO;
using System.Windows;
using System.Windows.Controls;
using NetGuardian.Core.Localization;
using Wpf.Ui.Appearance;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class WindowLogsTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("NetGuardian-WindowLogs-");
    private readonly DateTimeOffset _now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
    private string User => _root.CreateSubdirectory("profile").FullName;
    private string Machine => _root.CreateSubdirectory("system").FullName;
    private LogExportResult Export(LogExportOptions options) => EventLogExporter.Export(_root.FullName,
        EventLogExporter.Sources(User, Machine, User + "\\", Machine.ToUpperInvariant()), options, new Localizer(), _now);

    [Fact]
    public void 同秒导出独立分目录且不覆盖同名或原文件()
    {
        const string file = "app-20261216.log";
        File.WriteAllText(Path.Combine(User, file), "user");
        File.WriteAllText(Path.Combine(Machine, file), "machine");
        File.WriteAllText(Path.Combine(_root.FullName, file), "original");
        var first = Export(new(All: true));
        File.WriteAllText(Path.Combine(User, file), "changed");
        var next = Export(new(All: true));
        Assert.Equal(2, first.Copied);
        Assert.Contains("20261216-120000", first.Folder);
        Assert.NotEqual(first.Folder, next.Folder);
        Assert.Equal("user", File.ReadAllText(Path.Combine(first.Folder, "user", file)));
        Assert.Equal("machine", File.ReadAllText(Path.Combine(first.Folder, "machine", file)));
        Assert.Equal("changed", File.ReadAllText(Path.Combine(next.Folder, "user", file)));
        Assert.Equal("original", File.ReadAllText(Path.Combine(_root.FullName, file)));
    }

    [Fact]
    public void 近七天逐条筛选月报和多行文本且锁定文件不影响其他来源()
    {
        const string month = "events-202612.jsonl";
        var start = new DateTimeOffset(_now.LocalDateTime.Date.AddDays(-6));
        var first = System.Text.Json.JsonSerializer.Serialize(new { ts = start });
        const string crash = "crash.log";
        File.WriteAllLines(Path.Combine(User, month), [
            System.Text.Json.JsonSerializer.Serialize(new { ts = start.AddSeconds(-1) }), "broken",
            first, """{"ts":"2026-12-17T00:00:00Z"}"""]);
        File.WriteAllText(Path.Combine(Machine, crash),
            "2026-12-09 11:59:59 +00:00\nold\n2026-12-16 19:59:00 +08:00\nrecent\nstack\n");
        File.WriteAllText(Path.Combine(User, "settings.json"), "secret");
        using var locked = File.Create(Path.Combine(Machine, "app-20261216.log"));
        var result = Export(new(IncludeCrashes: true));
        Assert.Equal(2, result.Copied);
        Assert.Equal(1, result.Failed);
        Assert.Equal(1, result.InvalidRecords);
        Assert.Equal(first, Assert.Single(File.ReadAllLines(Path.Combine(result.Folder, "user", month))));
        var text = File.ReadAllText(Path.Combine(result.Folder, "machine", crash));
        Assert.Contains("stack", text);
        Assert.DoesNotContain("old", text);
        var notes = File.ReadAllText(Path.Combine(result.Folder, "README.txt"));
        Assert.Contains("未脱敏", notes);
        Assert.Contains("app-20261216.log", notes);
        Assert.DoesNotContain(_root.FullName, notes);
        Assert.Equal(3, Directory.GetFiles(result.Folder, "*", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public void 超大旧日志保留在轮转之外且只按需导出()
    {
        var file = Path.Combine(User, "crash.log");
        const int limit = 5 * 1024 * 1024;
        using (var stream = File.Create(file)) stream.SetLength(limit + 1);
        Assert.Equal(0, Export(new(All: true, IncludeCrashes: true)).Copied);
        var writer = new CrashLogWriter();
        for (int i = 0; i < 6; i++)
        {
            using (var stream = File.OpenWrite(file))
                if (i > 0) stream.SetLength(limit);
            writer.Write(User, new Exception($"failure-{i}"), _now);
        }
        Assert.Contains("failure-5", File.ReadAllText(file));
        var legacy = Assert.Single(Directory.GetFiles(User, "crash-legacy-*.log"));
        Assert.Equal(limit + 1, new FileInfo(legacy).Length);
        Assert.Equal(5, Directory.GetFiles(User, "crash*.log").Length);
        Assert.Equal(0, Export(new(All: true)).Copied);
        Assert.Equal(4, Export(new(All: true, IncludeCrashes: true)).Copied);
        Assert.Equal(5, Export(new(All: true, IncludeCrashes: true, IncludeLegacy: true)).Copied);
    }

    [Fact]
    public void 不同异常交替触发时一分钟内去重且失败后允许重试()
    {
        var writer = new CrashLogWriter();
        var path = Path.Combine(User, "crash.log");
        using (File.Create(path)) writer.Write(User, new Exception("alpha"), _now);
        Parallel.For(0, 40, i => writer.Write(User, new Exception(i % 2 == 0 ? "alpha" : "beta"), _now));
        writer.Write(User, new Exception("alpha"), _now.AddMinutes(1));
        var text = File.ReadAllText(path);
        Assert.Equal(3, text.Split("alpha").Length);
        Assert.Equal(2, text.Split("beta").Length);
    }

    [Theory]
    [InlineData("zh-CN", ApplicationTheme.Light)]
    [InlineData("en-US", ApplicationTheme.Dark)]
    [InlineData("zh-CN", ApplicationTheme.HighContrast)]
    public void 导出窗口默认近七天且提示隐私并可选全部和旧日志(string language, ApplicationTheme theme)
    {
        DesktopFixture.Run(owner =>
        {
            var localizer = new Localizer();
            localizer.SetLanguage(language);
            var dialog = new LogExportDialog(localizer) { Owner = owner, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000 };
            var resources = dialog.Resources.MergedDictionaries;
            foreach (var dictionary in owner.Resources.MergedDictionaries) resources.Add(dictionary);
            if (theme == ApplicationTheme.HighContrast)
            {
                resources[0] = new ResourceDictionary { Source = new Uri("pack://application:,,,/Wpf.Ui;component/Resources/Theme/HCBlack.xaml") };
                resources.Add(Presentation.AppThemePolicy.CreatePalette(theme));
            }
            TestDesktopWindow.Show(dialog);
            try
            {
                dialog.UpdateLayout();
                Assert.Equal(new LogExportOptions(), dialog.Options);
                var controls = DesktopFixture.Descendants(dialog).ToList();
                Assert.Contains(controls.OfType<TextBlock>(), t => t.IsVisible && t.ActualHeight > 0 &&
                    t.Text.Contains(language == "zh-CN" ? "未脱敏" : "unredacted"));
                var next = controls.OfType<System.Windows.Controls.Button>().Single(button => button.IsDefault);
                Assert.Contains(localizer.T("UiLastSevenDays"), next.Content.ToString());
                DesktopFixture.Save(dialog, $"logs-recent-{language}-{theme}.png");
                var checks = controls.OfType<CheckBox>().ToArray();
                Assert.False(checks[1].IsEnabled);
                controls.OfType<RadioButton>().Last().IsChecked = true;
                checks[0].IsChecked = true;
                Assert.True(checks[1].IsEnabled);
                checks[1].IsChecked = true;
                Assert.Equal(new LogExportOptions(true, true, true), dialog.Options);
                Assert.Contains(localizer.T("LogExportWithCrashes"), next.Content.ToString());
                Assert.Contains(localizer.T("IncidentAllLogs"), next.Content.ToString());
                dialog.UpdateLayout();
                DesktopFixture.Save(dialog, $"WindowLogs-{language}-{theme}.png");
                checks[0].IsChecked = false;
                Assert.False(dialog.Options.IncludeLegacy);
            }
            finally { dialog.Close(); }
        }, theme == ApplicationTheme.HighContrast ? ApplicationTheme.Dark : theme);
    }

    public void Dispose() => _root.Delete(true);
}
