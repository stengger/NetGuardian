using System.IO;
using System.Windows;
using System.Windows.Controls;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Models;
using NetGuardian.Core.Portal;
using NetGuardian.Core.Settings;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class SharedSettingsPresentationTests
{
    [Theory]
    [InlineData("空目录")]
    [InlineData("新主配置")]
    [InlineData("主文件占用")]
    [InlineData("损坏")]
    [InlineData("备份出现")]
    public void 首启监控等待主配置落盘或回读后才放行(string scenario)
    {
        var root = Directory.CreateTempSubdirectory("NetGuardian-initial-monitor-");
        try
        {
            var store = new SettingsStore(Path.Combine(root.FullName, "settings.json"));
            var live = store.Load();
            var unsaved = live.CreateSnapshot();
            unsaved.Policy.EnableHighRiskRecovery = true;
            if (scenario == "新主配置") new SettingsStore(store.Path).Save(new() { Theme = "dark" });
            if (scenario == "损坏") File.WriteAllText(store.Path, "{");
            if (scenario == "备份出现") File.WriteAllText(store.Path + ".bak", "{}");
            using var locked = scenario == "主文件占用"
                ? File.Open(store.Path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None) : null;
            var errors = new List<Exception>();
            var published = 0;
            bool Prepare() => SettingsEditTransaction.TryPrepareMonitoring(store, live, saved =>
            {
                Assert.True(store.TryLoadPrimary(out _));
                live.AcceptSavedSnapshot(saved);
                published++;
            }, errors.Add);
            if (scenario is "空目录" or "新主配置")
            {
                Assert.True(Prepare());
                Assert.True(Prepare());
                Assert.Equal(1, published);
                Assert.Empty(errors);
                Assert.Equal(scenario == "空目录" ? "auto" : "dark", live.Theme);
                Assert.False(store.Load().Policy.EnableHighRiskRecovery);
                Assert.True(unsaved.Policy.EnableHighRiskRecovery);
            }
            else
            {
                Assert.False(Prepare());
                Assert.Single(errors);
                Assert.Equal(0, published);
                if (scenario == "损坏") Assert.Equal("{", File.ReadAllText(store.Path));
                if (scenario == "备份出现") Assert.False(File.Exists(store.Path));
            }
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void 门户配置确认后才清理未共享凭据且失败不污染原件(bool conflict, bool shared)
    {
        var directory = Directory.CreateTempSubdirectory("NetGuardian-portal-draft-");
        try
        {
            var store = new SettingsStore(Path.Combine(directory.FullName, "settings.json"));
            var credentials = new InMemoryPortalCredentialStore();
            var oldId = Guid.NewGuid().ToString("N");
            var newId = Guid.NewGuid().ToString("N");
            credentials.Save(oldId, new("demo", "old"));
            var initial = new AppSettings { Profiles = [new() { Ssid = "first", PortalAuth = new() { CredentialId = oldId } }] };
            if (shared) initial.Profiles.Add(new() { Ssid = "second", PortalAuth = new() { CredentialId = oldId } });
            store.Save(initial);
            var live = store.Load();
            AppSettings Commit() => PortalSettingsTransaction.Commit(store, credentials, live, "first",
                new() { CredentialId = newId }, new("demo", "new"));
            if (conflict)
            {
                Assert.True(store.TryUpdatePrimary(s => { s.Profiles[0].PortalAuth!.Paused = true; return true; }, out _));
                Assert.Throws<SettingsConflictException>(Commit);
                Assert.True(store.Load().Profiles[0].PortalAuth!.Paused);
                Assert.True(credentials.Exists(oldId));
                Assert.False(credentials.Exists(newId));
            }
            else
            {
                var saved = Commit();
                Assert.Equal(newId, saved.Profiles[0].PortalAuth!.CredentialId);
                Assert.Equal(newId, store.Load().Profiles[0].PortalAuth!.CredentialId);
                Assert.True(credentials.Exists(newId));
                Assert.Equal(shared, credentials.Exists(oldId));
            }
            Assert.Equal(oldId, live.Profiles[0].PortalAuth!.CredentialId);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void 修改策略保留告警密文并吸收其他进程已撤销的授权()
    {
        var directory = Directory.CreateTempSubdirectory("NetGuardian-policy-");
        try
        {
            var store = new SettingsStore(Path.Combine(directory.FullName, "settings.json"));
            const string cipher = "dpapi:v1:not-valid-base64!!!";
            File.WriteAllText(store.Path, """
                {"enableComputerRestart":true,"policy":{"enableHighRiskRecovery":true},
                 "notifications":{"enabled":true,"webhookUrl":"dpapi:v1:not-valid-base64!!!"}}
                """);
            var live = store.Load();
            var other = new SettingsStore(store.Path);
            Assert.True(other.TryUpdatePrimary(s =>
            {
                s.EnableComputerRestart = false;
                s.Policy.EnableHighRiskRecovery = false;
                return true;
            }, out _));
            var policy = live.CreateSnapshot().Policy;
            policy.CheckIntervalSeconds = 200;
            PolicySaveTransaction.Commit(live, policy, store.Save);
            Assert.Contains(cipher, File.ReadAllText(store.Path));
            Assert.False(live.Policy.EnableHighRiskRecovery);
            Assert.False(live.EnableComputerRestart);
            Assert.False(live.Notifications.IsConfigured());
            Assert.True(live.Notifications.WebhookSecretUnreadable);
            Assert.Equal(200, store.Load().Policy.CheckIntervalSeconds);
            live.Theme = "dark";
            store.Save(live);
            Assert.False(store.Load().EnableComputerRestart);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void 更新偏好保存失败恢复控件与原值且不重复写入()
    {
        DesktopFixture.Run(window =>
        {
            var settings = new AppSettings();
            var auto = (Wpf.Ui.Controls.ToggleSwitch)window.FindName("AutoDownloadUpdatesCheckBox");
            var notes = (Wpf.Ui.Controls.ToggleSwitch)window.FindName("ShowReleaseNotesAfterUpdateCheckBox");
            var writes = 0;
            _ = new UpdateSettingsControls(auto, notes, (TextBlock)window.FindName("AutoDownloadUpdatesDescription"),
                settings, edit => WithLockedSettings(settings, edit, () => writes++));
            auto.IsChecked = false;
            Assert.True(settings.AutoDownloadUpdates);
            Assert.True(auto.IsChecked);
            notes.IsChecked = false;
            Assert.True(settings.ShowReleaseNotesAfterUpdate);
            Assert.True(notes.IsChecked);
            Assert.Equal(2, writes);
        });
    }

    [Fact]
    public void 首页模式保存失败维持原有显示()
    {
        DesktopFixture.Run(window =>
        {
            var settings = new AppSettings();
            var reported = false;
            HomeViewPresentation.Initialize(window, settings, new Localizer(),
                edit => WithLockedSettings(settings, edit, () => reported = true));
            var button = (Button)window.FindName("HomeViewMinimalButton");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(reported);
            Assert.Equal("standard", settings.HomeViewMode);
            Assert.Equal(Visibility.Visible, ((UIElement)window.FindName("StatusStandardView")).Visibility);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 策略冲突重新载入或干净表单同步顶层撤权后可再次编辑(bool dirty)
    {
        DesktopFixture.Run(window =>
        {
            var directory = Directory.CreateTempSubdirectory("NetGuardian-policy-form-");
            try
            {
                var store = new SettingsStore(Path.Combine(directory.FullName, "settings.json"));
                store.Save(new AppSettings { EnableComputerRestart = true, Policy = new() { CheckIntervalSeconds = 90 } });
                var live = store.Load();
                var form = live.CreateSnapshot();
                var field = (TextBox)window.FindName("DnsProbeHostsTextBox");
                field.Text = "90";
                var feedback = new PolicyEditFeedback((Border)window.FindName("PolicyPanel"),
                    (TextBlock)window.FindName("PolicyStatusText"), new Localizer(), () => field.Text);
                if (dirty) field.Text = "120";
                Assert.Equal(dirty, feedback.IsDirty);
                Assert.True(new SettingsStore(store.Path).TryUpdatePrimary(s =>
                {
                    s.EnableComputerRestart = false;
                    if (dirty) s.Policy.CheckIntervalSeconds = 180;
                    return true;
                }, out _));

                void Save()
                {
                    var policy = form.CreateSnapshot().Policy;
                    policy.CheckIntervalSeconds = int.Parse(field.Text);
                    policy.EnableHighRiskRecovery = !dirty;
                    PolicySaveTransaction.Commit(form, policy, store.Save);
                }
                var oldRestart = live.EnableComputerRestart;
                if (dirty) Assert.Throws<SettingsConflictException>(Save);
                else { live.Theme = "dark"; store.Save(live); }
                var oldPolicy = live.Policy;
                live.AcceptSavedSnapshot(store.Load());
                void LoadForm()
                {
                    form = live.CreateSnapshot();
                    field.Text = form.Policy.CheckIntervalSeconds.ToString();
                }
                feedback.SyncPublishedPolicy(form, oldRestart != live.EnableComputerRestart || !ReferenceEquals(oldPolicy, live.Policy),
                    conflict: dirty, LoadForm);
                Assert.False(feedback.IsDirty);
                Assert.False(form.EnableComputerRestart);
                Assert.Equal(dirty ? "180" : "90", field.Text);
                field.Text = "240";
                Save();
                var result = store.Load();
                Assert.Equal(240, result.Policy.CheckIntervalSeconds);
                Assert.False(result.EnableComputerRestart);
                Assert.Equal(!dirty, result.Policy.EnableHighRiskRecovery);
            }
            finally { directory.Delete(true); }
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 只读启动后重载相同策略仅刷新未编辑表单的保存基线(bool dirty)
    {
        DesktopFixture.Run(window =>
        {
            var directory = Directory.CreateTempSubdirectory("NetGuardian-policy-reload-");
            try
            {
                var store = new SettingsStore(Path.Combine(directory.FullName, "settings.json"));
                store.Save(new AppSettings());
                AppSettings live;
                using (File.Open(store.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    live = store.Load();
                var form = live.CreateSnapshot();
                var field = (TextBox)window.FindName("DnsProbeHostsTextBox");
                field.Text = form.Policy.CheckIntervalSeconds.ToString();
                var feedback = new PolicyEditFeedback((Border)window.FindName("PolicyPanel"),
                    (TextBlock)window.FindName("PolicyStatusText"), new Localizer(), () => field.Text);
                if (dirty) field.Text = "240";

                // 文件刚恢复可读，第一次偏好编辑必须先拒绝覆盖，随后回读主配置。
                var published = false;
                Assert.False(SettingsEditTransaction.TryCommit(store, live.CreateSnapshot(), draft => draft.Theme = "dark",
                    latest =>
                    {
                        published = true;
                        var oldPolicy = live.Policy;
                        live.AcceptSavedSnapshot(latest);
                        Assert.Same(oldPolicy, live.Policy);
                        feedback.SyncPublishedPolicy(form, changed: false, conflict: false, () =>
                        {
                            form = live.CreateSnapshot();
                            field.Text = form.Policy.CheckIntervalSeconds.ToString();
                        });
                    }, error => Assert.IsType<SettingsConflictException>(error)));
                Assert.True(published);
                Assert.Equal(dirty, feedback.IsDirty);
                Assert.Equal(dirty, form.IsReadOnlySnapshot);
                Assert.False(live.IsReadOnlySnapshot);
                Assert.DoesNotContain(nameof(AppSettings.IsReadOnlySnapshot), File.ReadAllText(store.Path), StringComparison.OrdinalIgnoreCase);
                if (dirty) Assert.Equal("240", field.Text);
                else field.Text = "240";

                var policy = form.CreateSnapshot().Policy;
                policy.CheckIntervalSeconds = int.Parse(field.Text);
                void Save() => PolicySaveTransaction.Commit(form, policy, store.Save);
                if (dirty) Assert.Throws<SettingsConflictException>(Save);
                else Save();
                Assert.Equal(dirty ? live.Policy.CheckIntervalSeconds : 240, store.Load().Policy.CheckIntervalSeconds);
                Assert.False(store.Load().Policy.EnableHighRiskRecovery);
            }
            finally { directory.Delete(true); }
        });
    }

    private static bool WithLockedSettings(AppSettings settings, Action<AppSettings> edit, Action failed)
    {
        var directory = Directory.CreateTempSubdirectory("NetGuardian-control-write-");
        try
        {
            var store = new SettingsStore(Path.Combine(directory.FullName, "settings.json"));
            store.Save(new AppSettings());
            using var locked = File.Open(store.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return SettingsEditTransaction.TryCommit(store, settings.CreateSnapshot(), edit, _ => Assert.Fail(),
                ex => { Assert.IsAssignableFrom<IOException>(ex); failed(); });
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void 监控回调不污染内存且遇到门户冲突后可以继续保存()
    {
        var directory = Directory.CreateTempSubdirectory("NetGuardian-callback-");
        try
        {
            var store = new SettingsStore(Path.Combine(directory.FullName, "settings.json"));
            var newer = Guid.NewGuid().ToString("N");
            var live = new AppSettings { Profiles = [new() { Ssid = "campus", PortalAuth = new() { CredentialId = Guid.NewGuid().ToString("N") } }] };
            store.Save(live);
            var row = live.Profiles[0];
            var failures = new List<Exception>();
            bool TryEdit(Action<AppSettings> edit) => SettingsEditTransaction.TryCommit(store,
                live.CreateSnapshot(), edit, saved => live.AcceptSavedSnapshot(saved), failures.Add);
            using (File.Open(store.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.False(TryEdit(s => s.Profiles[0].FailureCount++));
                Assert.Equal(0, row.FailureCount);
            }
            Assert.True(new SettingsStore(store.Path).TryUpdatePrimary(s =>
            {
                s.Profiles[0].PortalAuth!.CredentialId = newer;
                return true;
            }, out _));
            Assert.False(TryEdit(s => s.Profiles[0].PortalAuth!.Paused = true));
            Assert.IsType<SettingsConflictException>(failures[1]);
            Assert.Same(row, live.Profiles[0]);
            Assert.False(row.PortalAuth!.Paused);
            Assert.Equal(newer, row.PortalAuth.CredentialId);
            Assert.True(TryEdit(s => s.Profiles[0].PortalAuth!.PauseReason = "新凭据"));
            Assert.True(TryEdit(s => s.Theme = "dark"));
            var disk = store.Load();
            Assert.Equal("dark", disk.Theme);
            Assert.Equal("新凭据", disk.Profiles[0].PortalAuth!.PauseReason);
            Assert.Equal(0, disk.Profiles[0].FailureCount);
        }
        finally { directory.Delete(true); }
    }
}
