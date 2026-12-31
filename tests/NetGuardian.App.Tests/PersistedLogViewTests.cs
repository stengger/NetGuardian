using System.Windows.Controls;
using System.Windows.Data;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Localization;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class PersistedLogViewTests
{
    [Fact]
    public void 日志默认显示恢复切换和故障且仍能查到普通记录()
    {
        DesktopFixture.Run(window =>
        {
            EventLogPresentation.ResetFilters(window);
            var level = (ComboBox)window.FindName("LogLevelComboBox");
            Assert.Equal("Key", ((ComboBoxItem)level.SelectedItem).Tag);
            Assert.Contains(level.Items.Cast<ComboBoxItem>(), item => Equals(item.Tag, "all"));
            var store = new EventLogStore(new Localizer());
            var scan = store.Add("扫描完成", UiLogLevel.Information, UiLogSource.Interface);
            var connect = store.Add("手动连接", UiLogLevel.Information, UiLogSource.Network);
            var recovery = store.Add("尝试切换", UiLogLevel.Information, UiLogSource.Recovery);
            var failure = store.Add("扫描失败", UiLogLevel.Error, UiLogSource.Diagnostic);
            Assert.False(scan.Matches(null, null, null, keyEventsOnly: true));
            Assert.True(scan.Matches(null, null, null));
            Assert.All(new[] { connect, recovery, failure }, entry => Assert.True(entry.Matches(null, null, null, keyEventsOnly: true)));
        });
    }

    [Fact]
    public void 已绑定并筛选的表格能一次导入超过容量的历史记录()
    {
        DesktopFixture.Run(window =>
        {
            var store = new EventLogStore(new Localizer(), 20);
            var grid = (DataGrid)window.FindName("LogGrid");
            var view = CollectionViewSource.GetDefaultView(store.Entries);
            view.Filter = row => ((UiLogEntry)row).Matches("", null, null);
            grid.ItemsSource = view;
            store.Add("当前界面记录", UiLogLevel.Information, UiLogSource.Interface);
            DesktopFixture.ShowPage(window, "LogPanel");
            DesktopFixture.Layout(window, 1040, 660);
            var now = DateTimeOffset.Now;
            var records = Enumerable.Range(0, 36).Select(i => new PersistedLogEntry(i.ToString(), now.AddMinutes(i - 40),
                "后台记录" + i, UiLogLevel.Information, i == 2 ? UiLogSource.Recovery : UiLogSource.Background,
                IsRecoveryEvent: i == 2)).ToArray();
            EventLogPresentation.ImportHistory(grid, store, records, now);
            Assert.Equal(20, grid.Items.Count);
            Assert.Equal(store.Entries.ToArray(), view.Cast<UiLogEntry>().ToArray());
        });
    }

    [Fact]
    public void 真实日志表格显示历史后台与恢复来源并支持筛选和原文阅读()
    {
        DesktopFixture.Run(window =>
        {
            DesktopFixture.ShowPage(window, "LogPanel");
            var now = DateTimeOffset.Now;
            var localizer = new Localizer();
            var store = new EventLogStore(localizer);
            var raw = "{\"type\":\"recovery\",\"action\":\"failed\"}";
            var recovery = new PersistedLogEntry("journal", now.AddHours(-1), raw, UiLogLevel.Error,
                UiLogSource.Recovery, "自动恢复未成功（恢复事件记录）。", true);
            store.Import(new[]
            {
                recovery,
                new PersistedLogEntry("background", now.AddMinutes(-1), "RecoveryDnsFlush：", UiLogLevel.Information,
                    UiLogSource.Background, "恢复策略：刷新 DNS 缓存。")
            }, now);
            var grid = (DataGrid)window.FindName("LogGrid");
            var view = CollectionViewSource.GetDefaultView(store.Entries);
            grid.ItemsSource = view;
            var sources = (ComboBox)window.FindName("LogSourceComboBox");
            foreach (ComboBoxItem source in sources.Items)
                source.Content = localizer.T(source.Tag?.ToString() == "all" ? "LogAllSources" : "LogSource" + source.Tag);
            Assert.Contains(sources.Items.Cast<ComboBoxItem>(), item => Equals(item.Tag, "Background"));
            Assert.Contains(sources.Items.Cast<ComboBoxItem>(), item => Equals(item.Tag, "Recovery"));
            var item = store.Entries[0];
            grid.SelectedItem = item;
            DesktopFixture.Layout(window, 1180, 760);
            Assert.Equal(raw, ((TextBox)window.FindName("LogDetailsTextBox")).Text);
            Assert.Equal("恢复事件", item.SourceText);
            Assert.Equal("后台守护", store.Entries[1].SourceText);
            using (view.DeferRefresh()) store.Import(new[] { recovery with { Message = raw + "\n完整原文" } }, now);
            DesktopFixture.Layout(window, 1180, 760);
            Assert.Same(item, grid.SelectedItem);
            Assert.Contains("完整原文", ((TextBox)window.FindName("LogDetailsTextBox")).Text);
            view.Filter = row => ((UiLogEntry)row).Matches("自动恢复", UiLogLevel.Error, UiLogSource.Recovery);
            Assert.Single(view.Cast<UiLogEntry>());
            view.Filter = null;
            Assert.Equal(2, view.Cast<UiLogEntry>().Count());
            foreach (var (name, key) in new[]
            {
                ("LogSearchLabel", "LogSearch"), ("LogLevelLabel", "LogLevel"), ("LogSourceLabel", "LogSource")
            }) ((TextBlock)window.FindName(name)).Text = localizer.T(key);
            foreach (var (name, key) in new[]
            {
                ("LogTimeColumn", "LogTime"), ("LogLevelColumn", "LogLevel"),
                ("LogSourceColumn", "LogSource"), ("LogMessageColumn", "LogMessage")
            }) ((DataGridColumn)window.FindName(name)).Header = localizer.T(key);
            ((Button)window.FindName("ExportLogsButton")).Content = localizer.T("ExportLogs");
            foreach (ComboBoxItem level in ((ComboBox)window.FindName("LogLevelComboBox")).Items)
                level.Content = localizer.T(level.Tag?.ToString() == "all" ? "LogAllLevels" : "LogLevel" + level.Tag);
            ((CheckBox)window.FindName("LogFollowCheckBox")).Content = localizer.T("LogFollowLatest");
            ((Expander)window.FindName("LogDetailsExpander")).Header = localizer.T("LogSelectedDetails");
            ((TextBlock)window.FindName("LogCountText")).Text = "显示 2/2 条";
            ((TextBlock)window.FindName("LogScopeText")).Text = string.Format(localizer.T("LogSessionScope"), 500);
            EventLogPresentation.UpdateEmptyActions(window, 2, 2);
            DesktopFixture.Layout(window, 1180, 760);
            Assert.Equal(System.Windows.Visibility.Collapsed, ((TextBlock)window.FindName("LogEmptyText")).Visibility);
            DesktopFixture.Save(window, "历史及后台日志-1180x760.png");
        });
    }

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    public void 首页视图状态与日志关键事件筛选在双语下解析真实文案(string language)
    {
        DesktopFixture.Run(window =>
        {
            var localizer = new Localizer();
            localizer.SetLanguage(language);
            HomeViewPresentation.Apply(window, "standard", localizer);
            var stdStatus = System.Windows.Automation.AutomationProperties.GetItemStatus((Button)window.FindName("HomeViewStandardButton"));
            var minStatus = System.Windows.Automation.AutomationProperties.GetItemStatus((Button)window.FindName("HomeViewMinimalButton"));
            Assert.NotEqual("HomeViewSelected", stdStatus);
            Assert.NotEqual("HomeViewAvailable", minStatus);
            Assert.False(string.IsNullOrWhiteSpace(stdStatus));
            Assert.False(string.IsNullOrWhiteSpace(minStatus));

            var level = (ComboBox)window.FindName("LogLevelComboBox");
            foreach (ComboBoxItem item in level.Items)
                item.Content = localizer.T(item.Tag?.ToString() == "all" ? "LogAllLevels" : $"LogLevel{item.Tag}");
            var keyItem = level.Items.Cast<ComboBoxItem>().Single(i => Equals(i.Tag, "Key"));
            Assert.NotEqual("LogLevelKey", keyItem.Content);
            Assert.False(string.IsNullOrWhiteSpace(keyItem.Content?.ToString()));
        });
    }

    [Fact]
    public void 计划任务查询区分已注册确认不存在禁用与超时或拒绝访问未知状态并正确聚合双任务()
    {
        var enabled = new NetGuardian.Core.Diagnostics.ScheduledTaskInspection("NetGuardian", true, true, true,
            "Ready", null, null, "SYSTEM");
        Assert.Equal(MainWindow.ScheduledStartupQueryState.Registered, MainWindow.ParseScheduledTaskQuery(enabled));
        var disabled = MainWindow.ParseScheduledTaskQuery(enabled with { Enabled = false, State = "Disabled" });
        Assert.Equal(MainWindow.ScheduledStartupQueryState.TaskDisabled, disabled);
        Assert.Equal(MainWindow.ScheduledStartupQueryState.NotRegistered,
            MainWindow.ParseScheduledTaskQuery(enabled with { Exists = false, Enabled = false }));
        foreach (var error in new[] { "系统命令超时（30 秒）", "ERROR: Access is denied." })
            Assert.Equal(MainWindow.ScheduledStartupQueryState.Unknown,
                MainWindow.ParseScheduledTaskQuery(enabled with { QuerySucceeded = false, Exists = false, Error = error }));
        foreach (var other in Enum.GetValues<MainWindow.ScheduledStartupQueryState>())
        {
            Assert.Equal(MainWindow.ScheduledStartupEffectiveState.TaskDisabled,
                MainWindow.CombineScheduledStartupStates(disabled, other));
            Assert.Equal(MainWindow.ScheduledStartupEffectiveState.TaskDisabled,
                MainWindow.CombineScheduledStartupStates(other, disabled));
        }

        Assert.Equal(MainWindow.ScheduledStartupEffectiveState.Enabled,
            MainWindow.CombineScheduledStartupStates(MainWindow.ScheduledStartupQueryState.Registered, MainWindow.ScheduledStartupQueryState.Registered));
        Assert.Equal(MainWindow.ScheduledStartupEffectiveState.Disabled,
            MainWindow.CombineScheduledStartupStates(MainWindow.ScheduledStartupQueryState.NotRegistered, MainWindow.ScheduledStartupQueryState.NotRegistered));
        Assert.Equal(MainWindow.ScheduledStartupEffectiveState.Unknown,
            MainWindow.CombineScheduledStartupStates(MainWindow.ScheduledStartupQueryState.Unknown, MainWindow.ScheduledStartupQueryState.Unknown));
        foreach (var (main, watch) in new[]
        {
            (MainWindow.ScheduledStartupQueryState.Registered, MainWindow.ScheduledStartupQueryState.NotRegistered),
            (MainWindow.ScheduledStartupQueryState.Registered, MainWindow.ScheduledStartupQueryState.Unknown),
            (MainWindow.ScheduledStartupQueryState.NotRegistered, MainWindow.ScheduledStartupQueryState.Registered),
            (MainWindow.ScheduledStartupQueryState.NotRegistered, MainWindow.ScheduledStartupQueryState.Unknown),
            (MainWindow.ScheduledStartupQueryState.Unknown, MainWindow.ScheduledStartupQueryState.Registered),
            (MainWindow.ScheduledStartupQueryState.Unknown, MainWindow.ScheduledStartupQueryState.NotRegistered),
        })
        {
            Assert.Equal(MainWindow.ScheduledStartupEffectiveState.Partial, MainWindow.CombineScheduledStartupStates(main, watch));
        }

        Assert.Equal("ScheduledStartupTimeoutStatus",
            MainWindow.ResolveScheduledStartupStatusKey(MainWindow.ScheduledStartupEffectiveState.Partial, "ScheduledStartupTimeoutStatus"));
        Assert.Equal("ScheduledStartupPartialStatus",
            MainWindow.ResolveScheduledStartupStatusKey(MainWindow.ScheduledStartupEffectiveState.Partial));
        Assert.Equal("ScheduledStartupUnknownStatus",
            MainWindow.ResolveScheduledStartupStatusKey(MainWindow.ScheduledStartupEffectiveState.Unknown));
    }
}
