using NetGuardian.Core.Models;
using NetGuardian.Core.Settings;
using NetGuardian.Core.Wifi;
using Xunit;

namespace NetGuardian.Tests;

public sealed class SharedSettingsTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"NetGuardian-share-{Guid.NewGuid():N}");
    private SettingsStore Store => new(Path.Combine(_directory, "settings.json"));

    private static AppSettings Initial() => new()
    {
        EnableComputerRestart = true,
        Policy = new() { EnableHighRiskRecovery = true, EnableAdapterRestart = true, EnableWlanServiceRestart = true },
        Profiles =
        [
            new() { Ssid = "Campus", Priority = 1, CredentialSaved = true, PortalAuth = new()
            {
                CredentialId = Guid.NewGuid().ToString("N"), Enabled = true, Ready = true,
                AllowedOrigin = "https://portal.invalid", UsernameSelector = "#u", PasswordSelector = "#p", SubmitSelector = "#go"
            } },
            new() { Ssid = "Other", Priority = 2 }
        ]
    };

    private static bool Revoke(AppSettings current)
    {
        current.EnableComputerRestart = false;
        current.Policy.EnableHighRiskRecovery = false;
        current.Policy.PauseRecoveryUntilUtc = DateTimeOffset.Parse("2036-04-01T01:23:00Z");
        var portal = current.Profiles.Single(p => p.Ssid == "Campus").PortalAuth!;
        portal.Paused = true;
        portal.PauseReason = "拒绝";
        return true;
    }

    private static void CheckRevoked(AppSettings saved)
    {
        Assert.False(saved.EnableComputerRestart);
        Assert.False(saved.Policy.EnableHighRiskRecovery);
        Assert.NotNull(saved.Policy.PauseRecoveryUntilUtc);
        var portal = saved.Profiles.Single(p => p.Ssid == "Campus").PortalAuth!;
        Assert.True(portal.Paused);
        Assert.Equal("拒绝", portal.PauseReason);
    }

    [Fact]
    public void 常驻桌面不同字段连续保存保留守护暂停与撤权并更新手中对象()
    {
        var desktop = Store;
        desktop.Save(Initial());
        var live = desktop.Load();
        var row = live.Profiles[0];
        row.WindowsAutoConnect = false;
        Assert.True(Store.TryUpdatePrimary(Revoke, out _));
        live.Theme = "dark";
        desktop.Save(live);
        CheckRevoked(Store.Load());
        CheckRevoked(live);
        Assert.Same(row, live.Profiles[0]);
        Assert.False(row.WindowsAutoConnect);
        live.Language = "en-US";
        desktop.Save(live);
        var reloaded = Store.Load();
        CheckRevoked(reloaded);
        Assert.Equal("dark", reloaded.Theme);
        Assert.Equal("en-US", reloaded.Language);
    }

    [Fact]
    public void 并发导入与调序按网络匹配且不丢其他进程更改()
    {
        Store.Save(Initial());
        var snapshot = Store.Load().CreateSnapshot();
        snapshot.Profiles[0].Priority = 2;
        snapshot.Profiles[1].Priority = 1;
        snapshot.Profiles[0].Security = "WPA2";
        snapshot.Profiles.Add(new() { Ssid = "New", Priority = 3 });
        snapshot.Policy.CheckIntervalSeconds = 120;
        Assert.True(Store.TryUpdatePrimary(Revoke, out _));
        Store.Save(snapshot);
        var current = Store.Load();
        CheckRevoked(current);
        Assert.Equal(["Other", "Campus", "New"], current.Profiles.Select(p => p.Ssid));
        Assert.Equal("WPA2", current.Profiles[1].Security);
        Assert.Equal(120, current.Policy.CheckIntervalSeconds);
    }

    [Fact]
    public void 盘点不完整时将运行模式标为未知而不沿用旧冲突()
    {
        var original = Initial();
        Store.Save(original);
        original.Profiles[0].WindowsAutoConnect = false;
        var snapshot = original.CreateSnapshot();
        SavedWifiProfileImporter.Apply(snapshot, new(true, [], SkippedCount: 1), null);
        original.AcceptSavedSnapshot(snapshot);
        Assert.True(original.Profiles[0].CredentialSaved);
        Assert.Null(original.Profiles[0].WindowsAutoConnect);
        Assert.False(original.Profiles[0].HasModeConflict);
    }

    [Fact]
    public void 同字段冲突拒绝且保留主文件与备份()
    {
        Store.Save(Initial());
        var stale = Store.Load();
        stale.Policy.CheckIntervalSeconds = 350;
        Assert.True(Store.TryUpdatePrimary(current => { current.Policy.CheckIntervalSeconds = 180; return Revoke(current); }, out _));
        var primary = File.ReadAllText(Store.Path);
        var backup = File.ReadAllText(Store.Path + ".bak");
        Assert.ThrowsAny<IOException>(() => Store.Save(stale));
        Assert.Equal(primary, File.ReadAllText(Store.Path));
        Assert.Equal(backup, File.ReadAllText(Store.Path + ".bak"));
        Assert.Equal(350, stale.Policy.CheckIntervalSeconds);
    }

    [Fact]
    public void 已更换的门户凭据不能被旧认证结果暂停()
    {
        Store.Save(Initial());
        var stale = Store.Load();
        stale.Profiles[0].PortalAuth!.Paused = true;
        var id = Guid.NewGuid().ToString("N");
        Assert.True(Store.TryUpdatePrimary(current => { current.Profiles[0].PortalAuth!.CredentialId = id; return true; }, out _));
        Assert.ThrowsAny<IOException>(() => Store.Save(stale));
        var portal = Store.Load().Profiles[0].PortalAuth!;
        Assert.Equal(id, portal.CredentialId);
        Assert.False(portal.Paused);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 普通备份可恢复但不能重新启用高风险操作或旧门户(bool missing)
    {
        Store.Save(Initial());
        Assert.True(Store.TryUpdatePrimary(Revoke, out _));
        if (missing) File.Delete(Store.Path);
        else File.WriteAllText(Store.Path, "{");
        Assert.True(Store.TryLoad(out var hot));
        Assert.False(hot.EnableComputerRestart);
        Assert.False(hot.Policy.EnableHighRiskRecovery);
        Assert.False(hot.Profiles[0].PortalAuth!.CanAutoAuthenticate);
        Assert.False(Store.TryLoadPrimary(out _));
        var restored = Store.Load();
        Assert.Equal(2, restored.Profiles.Count);
        Assert.True(Store.TryLoadPrimary(out var primary));
        Assert.False(primary.EnableComputerRestart);
        Assert.False(primary.Policy.EnableHighRiskRecovery);
        Assert.False(primary.Profiles[0].PortalAuth!.CanAutoAuthenticate);
        Assert.True(File.Exists(Store.Path + ".bak"));
        restored.Theme = "dark";
        Store.Save(restored);
        Assert.False(Store.Load().EnableComputerRestart);
    }

    [Theory]
    [InlineData("""{"enableComputerRestart":false,"enableComputerRestart":true}""")]
    [InlineData("""{"policy":{"enableHighRiskRecovery":false,"enableHighRiskRecovery":true}}""")]
    [InlineData("""{"policy":{"enableHighRiskRecovery":false,"\u0065nableHighRiskRecovery":true}}""")]
    [InlineData("""{"profiles":[{"ssid":"Campus","portalAuth":{"paused":true,"paused":false}}]}""")]
    [InlineData("""{"notifications":{"webhookUrl":"dpapi:v1:not-a-secret","webhookUrl":""}}""")]
    public void 重复字段不能覆盖已有授权决定或使配置加载异常退出(string ambiguous)
    {
        Store.Save(Initial());
        Assert.True(Store.TryUpdatePrimary(Revoke, out var stale));
        File.WriteAllText(Store.Path, ambiguous);
        Assert.False(Store.TryLoadPrimary(out _));
        Assert.False(Store.TryUpdatePrimary(_ => true, out _));
        Assert.Throws<SettingsConflictException>(() => Store.Save(stale!));
        Assert.Equal(ambiguous, File.ReadAllText(Store.Path));
        Assert.True(Store.TryLoad(out var hot));
        Assert.False(hot.EnableComputerRestart);
        Assert.False(hot.Policy.EnableHighRiskRecovery);
        Assert.False(hot.Profiles[0].PortalAuth!.Ready);
        Assert.Equal(ambiguous, File.ReadAllText(Store.Path));
        var restored = Store.Load();
        Assert.Equal(2, restored.Profiles.Count);
        Assert.True(Store.TryLoadPrimary(out var latest));
        Assert.False(latest.EnableComputerRestart);
        Assert.False(latest.Policy.EnableHighRiskRecovery);
        Assert.False(latest.Profiles[0].PortalAuth!.Ready);
    }

    [Fact]
    public void 主配置和备份均有歧义时禁止自动修复或保存默认值()
    {
        Store.Save(Initial());
        const string primary = """{"enableComputerRestart":false,"enableComputerRestart":true}""";
        const string backup = """{"policy":{"enableHighRiskRecovery":false,"enableHighRiskRecovery":true}}""";
        File.WriteAllText(Store.Path, primary);
        File.WriteAllText(Store.Path + ".bak", backup);
        Assert.False(Store.TryLoad(out _));
        var defaults = Store.Load();
        Assert.False(defaults.EnableComputerRestart);
        Assert.False(defaults.Policy.EnableHighRiskRecovery);
        Assert.Null(Store.InitializePrimaryIfNew(defaults));
        Assert.Throws<SettingsConflictException>(() => Store.Save(defaults));
        Assert.Equal(primary, File.ReadAllText(Store.Path));
        Assert.Equal(backup, File.ReadAllText(Store.Path + ".bak"));
    }

    [Fact]
    public void 不同对象可有同名字段且保留原有区分大小写行为()
    {
        Store.Save(Initial());
        const string json = """
            {
              "enableComputerRestart": false, "EnableComputerRestart": true,
              "profiles": [
                {"ssid":"A","portalAuth":{"paused":true}},
                {"ssid":"B","portalAuth":{"paused":false}}
              ]
            }
            """;
        File.WriteAllText(Store.Path, json);
        Assert.True(Store.TryLoadPrimary(out var settings));
        Assert.False(settings.EnableComputerRestart);
        Assert.True(settings.Profiles[0].PortalAuth!.Paused);
        Assert.False(settings.Profiles[1].PortalAuth!.Paused);
        Assert.Equal(json, File.ReadAllText(Store.Path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 旧窗口不能覆盖已损坏或已删除的主文件(bool missing)
    {
        Store.Save(Initial());
        var stale = Store.Load();
        if (missing) File.Delete(Store.Path);
        else File.WriteAllText(Store.Path, "{");
        stale.Theme = "dark";
        Assert.ThrowsAny<IOException>(() => Store.Save(stale));
        if (missing) Assert.False(File.Exists(Store.Path));
        else Assert.Equal("{", File.ReadAllText(Store.Path));
    }

    [Fact]
    public void 被占用时取得的副本解锁后也不能覆盖有效主文件()
    {
        Store.Save(Initial());
        Assert.True(Store.TryUpdatePrimary(Revoke, out _));
        AppSettings stale;
        using (File.Open(Store.Path, FileMode.Open, FileAccess.Read, FileShare.None))
            stale = Store.Load();
        Assert.False(stale.EnableComputerRestart);
        stale.Theme = "dark";
        Assert.ThrowsAny<IOException>(() => Store.Save(stale));
        CheckRevoked(Store.Load());
    }

    [Fact]
    public async Task 同时写不同字段不会丢失其他进程结果()
    {
        Store.Save(Initial());
        var first = Store.Load();
        var second = Store.Load();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task SaveWhenReady(AppSettings settings)
        {
            await start.Task;
            Store.Save(settings);
        }
        first.Theme = "dark";
        second.Language = "en-US";
        var a = SaveWhenReady(first);
        var b = SaveWhenReady(second);
        start.SetResult();
        await Task.WhenAll(a, b).WaitAsync(TimeSpan.FromSeconds(5));
        var final = Store.Load();
        Assert.Equal("dark", final.Theme);
        Assert.Equal("en-US", final.Language);
    }

    [Fact]
    public void 锁内重新检查自动下载且拒绝后不写入调度()
    {
        Store.Save(Initial());
        var stale = Store.Load();
        stale.LastAutoUpdateCheckUtc = DateTimeOffset.UtcNow;
        Assert.True(Store.TryUpdatePrimary(s => { s.AutoDownloadUpdates = false; return true; }, out _));
        Assert.Throws<OperationCanceledException>(() => Store.Save(stale, s => s.AutoDownloadUpdates));
        var saved = Store.Load();
        Assert.False(saved.AutoDownloadUpdates);
        Assert.Null(saved.LastAutoUpdateCheckUtc);
    }

    [Fact]
    public void 交错撤销细分授权不能组合为旧版两项默认全开()
    {
        Store.Save(Initial());
        var stale = Store.Load();
        stale.Policy.EnableAdapterRestart = false;
        Assert.True(Store.TryUpdatePrimary(s => { s.Policy.EnableWlanServiceRestart = false; return true; }, out _));
        Assert.Throws<SettingsConflictException>(() => Store.Save(stale));
        Assert.True(Store.Load().Policy.EnableAdapterRestart);
        Assert.False(Store.Load().Policy.EnableWlanServiceRestart);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void 维护窗口交错修改不能拼成两方均未选择的时段(bool enabled, bool reverse)
    {
        var initial = Initial();
        initial.Policy.EnableMaintenanceWindow = enabled;
        Store.Save(initial);
        var a = Store.Load();
        var b = Store.Load();
        a.Policy.EnableMaintenanceWindow = b.Policy.EnableMaintenanceWindow = true;
        a.Policy.MaintenanceStartTime = "01:00";
        b.Policy.MaintenanceEndTime = "01:00";
        var now = new DateTimeOffset(2026, 12, 25, 3, 30, 0, TimeSpan.Zero);
        Assert.True(a.Policy.IsRecoverySuppressed(now, out _));
        Assert.True(b.Policy.IsRecoverySuppressed(now, out _));
        Store.Save(reverse ? b : a);
        var main = File.ReadAllBytes(Store.Path);
        var backup = File.ReadAllBytes(Store.Path + ".bak");
        Assert.Throws<SettingsConflictException>(() => Store.Save(reverse ? a : b));
        Assert.Equal(main, File.ReadAllBytes(Store.Path));
        Assert.Equal(backup, File.ReadAllBytes(Store.Path + ".bak"));
        Assert.True(Store.Load().Policy.IsRecoverySuppressed(now, out _));
    }

    [Fact]
    public void 维护窗口开关与起止时间按组复核但不影响相同或无关编辑()
    {
        Store.Save(Initial());
        var earlier = Store.Load();
        var same = Store.Load();
        var unrelated = Store.Load();
        var different = Store.Load();
        earlier.Policy.EnableMaintenanceWindow = same.Policy.EnableMaintenanceWindow = true;
        different.Policy.MaintenanceStartTime = "03:00";
        same.Policy.CheckIntervalSeconds = 120;
        unrelated.Policy.EnableHighRiskRecovery = false;
        Store.Save(earlier);
        Assert.Throws<SettingsConflictException>(() => Store.Save(different));
        Store.Save(same);
        Store.Save(unrelated);
        var saved = Store.Load();
        Assert.True(saved.Policy.EnableMaintenanceWindow);
        Assert.Equal("02:00", saved.Policy.MaintenanceStartTime);
        Assert.Equal(120, saved.Policy.CheckIntervalSeconds);
        Assert.False(saved.Policy.EnableHighRiskRecovery);
    }

    [Fact]
    public void 双方分别编辑不同网络保留最新凭据和修改()
    {
        Store.Save(Initial());
        var stale = Store.Load();
        stale.Profiles[1].Enabled = false;
        Assert.True(Store.TryUpdatePrimary(Revoke, out _));
        Store.Save(stale);
        CheckRevoked(Store.Load());
        Assert.False(Store.Load().Profiles[1].Enabled);
    }

    [Fact]
    public void 初始化提交前出现未参与写锁的主文件也不得被替换()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Store.Path, "其他实例");
        Assert.ThrowsAny<IOException>(() => NetGuardian.Core.Runtime.AtomicStateFile.Write(
            Store.Path, "待创建", createOnly: true));
        Assert.Equal("其他实例", File.ReadAllText(Store.Path));
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
    }

    [Fact]
    public async Task 首次监控前保存的默认配置允许正常重连且之后删除或破坏不会自行重建()
    {
        var store = Store;
        var loaded = store.Load();
        loaded.EnableComputerRestart = true;
        loaded.Policy.EnableHighRiskRecovery = true;
        loaded.Profiles.Add(new() { Ssid = "草稿", CredentialSaved = true });
        var saved = store.InitializePrimaryIfNew(loaded);
        Assert.NotNull(saved);
        Assert.True(store.TryLoadPrimary(out var disk));
        Assert.False(disk.EnableComputerRestart);
        Assert.False(disk.Policy.EnableHighRiskRecovery);
        Assert.Empty(disk.Profiles);
        Assert.True(disk.Policy.EnableCurrentWifiReconnect);
        Assert.True(disk.Policy.EnableWifiAdapterAutoEnable);

        var wifi = new FakeWifiClient { CurrentSsid = "A", ConnectSucceedsFor = { "A" } };
        var clock = new RecordingTimeProvider();
        var tester = new FakeConnectivityTester { NextState = NetworkState.InternetIssue };
        wifi.AfterDisconnect = () => tester.HealthySsids.Add("A");
        using var engine = new NetGuardian.Core.Monitoring.MonitoringEngine(wifi, tester, new FakeCommandRunner(),
            () => saved.Policy, () => saved.Profiles, clock, recoverySettings: () => store.TryLoadPrimary(out var latest) ? latest : null)
            { SsidPollInterval = TimeSpan.Zero };
        engine.Start();
        for (var i = 0; i < disk.Policy.ConsecutiveFailuresBeforeRecovery; i++) await engine.CheckNowAsync();
        Assert.Equal(["A"], wifi.ConnectAttempts);
        tester.HealthySsids.Clear();
        clock.Now = clock.Now.AddHours(1);
        File.Delete(store.Path);
        Assert.Null(store.InitializePrimaryIfNew(saved));
        Assert.False(File.Exists(store.Path));
        for (var i = 0; i < disk.Policy.ConsecutiveFailuresBeforeRecovery; i++) await engine.CheckNowAsync();
        File.WriteAllText(store.Path, "{");
        Assert.Null(store.InitializePrimaryIfNew(saved));
        await engine.CheckNowAsync();
        Assert.Equal("{", File.ReadAllText(store.Path));
        Assert.Single(wifi.DisconnectAttempts);
    }

    [Fact]
    public void 首次监控遇到另一进程已创建主文件只回读不改写()
    {
        var first = Store.Load();
        var pause = DateTimeOffset.UtcNow.AddHours(2);
        Store.Save(new AppSettings { Theme = "dark", Policy = new() { PauseRecoveryUntilUtc = pause } });
        var written = File.ReadAllBytes(Store.Path);
        var latest = Store.InitializePrimaryIfNew(first);
        Assert.NotNull(latest);
        Assert.Equal(pause, latest.Policy.PauseRecoveryUntilUtc);
        Assert.Equal("dark", latest.Theme);
        Assert.Equal(written, File.ReadAllBytes(Store.Path));
        Assert.False(File.Exists(Store.Path + ".bak"));
        Assert.Null(Store.InitializePrimaryIfNew(latest));
    }

    [Fact]
    public void 初次读取时已存在只读备份或损坏主文件不能当作首次运行()
    {
        Store.Save(Initial());
        Store.Save(Initial());
        AppSettings readOnly;
        using (File.Open(Store.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            readOnly = Store.Load();
        Assert.False(readOnly.EnableComputerRestart);
        File.Delete(Store.Path + ".bak");
        File.WriteAllText(Store.Path, "{");
        var corrupted = Store.Load();
        File.Delete(Store.Path);
        Assert.Null(Store.InitializePrimaryIfNew(readOnly));
        Assert.Null(Store.InitializePrimaryIfNew(corrupted));
        Assert.False(File.Exists(Store.Path));
    }

    [Fact]
    public void 首次运行能创建且延迟首次保存不覆盖他人创建的配置()
    {
        var empty = Store.Load();
        var other = Store.Load();
        empty.Language = "en-US";
        Store.Save(empty);
        other.Theme = "dark";
        Store.Save(other);
        Assert.Equal("en-US", Store.Load().Language);
        Assert.Equal("dark", Store.Load().Theme);
    }

    [Fact]
    public void 缺少新字段的配置可跨加密轮次合并不会透出凭据()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Store.Path, """{"theme":"light"}""");
        var desktop = Store.Load();
        var writer = Store.Load();
        const string hook = "https://example.invalid/hook/synthetic";
        writer.Notifications.WebhookUrl = hook;
        Store.Save(writer);
        desktop.Theme = "dark";
        Store.Save(desktop);
        Assert.DoesNotContain(hook, File.ReadAllText(Store.Path));
        Assert.Equal(hook, desktop.Notifications.WebhookUrl);
        Assert.True(Store.TryUpdatePrimary(s => { s.AutoScanWifiOnOpen = false; return true; }, out _));
        desktop.Notifications.Enabled = true;
        Store.Save(desktop);
        var saved = Store.Load();
        Assert.False(saved.AutoScanWifiOnOpen);
        Assert.True(saved.Notifications.Enabled);
        Assert.Equal(hook, saved.Notifications.WebhookUrl);
        Assert.Equal("dark", saved.Theme);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 没有有效备份时启动默认值不会覆盖损坏原件(bool backup)
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Store.Path, "{");
        if (backup) File.WriteAllText(Store.Path + ".bak", "null");
        var fallback = Store.Load();
        fallback.StartMonitoringOnLaunch = true;
        Assert.Throws<SettingsConflictException>(() => Store.Save(fallback));
        Assert.Equal("{", File.ReadAllText(Store.Path));
        if (backup) Assert.Equal("null", File.ReadAllText(Store.Path + ".bak"));
        else Assert.False(File.Exists(Store.Path + ".bak"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 首次调度在锁内检查最新开关(bool disabledByOther)
    {
        var draft = Store.Load();
        draft.LastAutoUpdateCheckUtc = DateTimeOffset.UtcNow;
        if (disabledByOther)
        {
            Store.Save(new() { AutoDownloadUpdates = false });
            Assert.Throws<OperationCanceledException>(() => Store.Save(draft, s => s.AutoDownloadUpdates));
            Assert.Null(Store.Load().LastAutoUpdateCheckUtc);
        }
        else
        {
            Store.Save(draft, s => s.AutoDownloadUpdates);
            Assert.Equal(draft.LastAutoUpdateCheckUtc, Store.Load().LastAutoUpdateCheckUtc);
        }
        Assert.Equal(!disabledByOther, Store.Load().AutoDownloadUpdates);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
}
