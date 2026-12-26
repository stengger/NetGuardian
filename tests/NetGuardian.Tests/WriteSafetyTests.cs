using NetGuardian.Core.Logging;
using NetGuardian.Core.Notifications;
using NetGuardian.Core.Runtime;
using NetGuardian.Core.Settings;
using Xunit;

namespace NetGuardian.Tests;

public sealed class WriteSafetyTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("NetGuardian-private-").FullName;
    private readonly CaptureLog _log = new();
    private static NotificationSettings Settings => new() { Enabled = true, WebhookUrl = "https://example.invalid/?token=PRIVATE" };
    private static AlertNotificationMessage Message(string id) =>
        new(id, AlertEventKind.OfflineDetected, "测试", "PRIVATE", null, DateTimeOffset.UtcNow);
    private AlertNotificationService Offline() => new(_directory, _log,
        transport: (_, _, _, _) => Task.FromResult<(bool, string?)>((false, "offline")));

    [Fact]
    public void 手动请求不能覆盖其他写入者的临时文件()
    {
        var temporary = Path.Combine(_directory, "manual-control.json.tmp");
        File.WriteAllText(temporary, "other");
        var now = DateTimeOffset.UtcNow;
        var request = new ManualControlRequest(Guid.NewGuid(), now.AddSeconds(20));
        ManualControlRequestStore.Write(_directory, request);
        Assert.Equal(request, ManualControlRequestStore.Read(_directory, now));
        Assert.Equal("other", File.ReadAllText(temporary));
    }

    [Fact]
    public void 授权只接受有效主配置且读取不修复文件()
    {
        var store = new SettingsStore(Path.Combine(_directory, "settings.json"));
        store.Save(new() { EnableComputerRestart = true });
        store.Save(new() { EnableComputerRestart = false });
        Assert.True(store.TryLoadPrimary(out var primary));
        Assert.False(primary.EnableComputerRestart);
        using (File.Open(store.Path, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.False(store.TryLoadPrimary(out _));
        foreach (var invalid in new[] { "{", "null", """{"policy":null}""" })
        {
            File.WriteAllText(store.Path, invalid);
            Assert.False(store.TryLoadPrimary(out var rejected));
            Assert.False(rejected.EnableComputerRestart);
            Assert.Equal(invalid, File.ReadAllText(store.Path));
            Assert.True(store.TryLoad(out var fallback));
            // 备份仍可读取普通字段，但在热加载内部也不能重新授予已撤销的重启权限。
            Assert.False(fallback.EnableComputerRestart);
        }
        File.Delete(store.Path);
        Assert.False(store.TryLoadPrimary(out _));
        Assert.False(File.Exists(store.Path));
    }

    [Fact]
    public async Task 请求文件不可写时返回不可用并释放请求锁()
    {
        using var lease = MonitoringLease.TryAcquire(_directory);
        GuardianStatusStore.Write(_directory, new(1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "Running", false,
            ControlProtocolVersion: ManualControlRequestStore.ProtocolVersion));
        Directory.CreateDirectory(Path.Combine(_directory, "manual-control.json"));
        var error = await Assert.ThrowsAsync<ManualControlException>(() => ManualNetworkAccess.AcquireAsync(_directory));
        Assert.Equal(ManualControlFailure.Unavailable, error.Reason);
        Assert.Contains("manual-control.json", error.Message);
        Assert.DoesNotContain(_directory, error.ToString());
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
        using var canRetry = File.Open(Path.Combine(_directory, "manual-control.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public void 配置主文件被占用不能将过时的备份交给热加载()
    {
        var store = new SettingsStore(Path.Combine(_directory, "settings.json"));
        store.Save(new() { Language = "old" });
        store.Save(new() { Language = "new" });
        using (File.Open(store.Path, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.False(store.TryLoad(out _));
        Assert.Equal("new", store.Load().Language);
    }

    [Fact]
    public void 损坏的配置不能覆盖有效备份()
    {
        var store = new SettingsStore(Path.Combine(_directory, "settings.json"));
        store.Save(new() { Language = "backup" });
        store.Save(new() { Language = "current" });
        File.WriteAllText(store.Path, "{");
        store.Save(new() { Language = "next" });
        Assert.Equal("next", store.Load().Language);
        Assert.Equal("backup", new SettingsStore(store.Path + ".bak").Load().Language);
    }

    [Fact]
    public void 写入持续受阻时只报告异常类别及文件名并保留原件()
    {
        var store = new SettingsStore(Path.Combine(_directory, "settings.json"));
        store.Save(new() { Language = "original" });
        using (File.Open(store.Path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var error = Assert.ThrowsAny<IOException>(() => store.Save(new() { Language = "PRIVATE" }));
            Assert.Contains("settings.json", error.Message);
            Assert.Contains("IOException", error.Message);
            Assert.DoesNotContain(_directory, error.ToString());
            Assert.DoesNotContain("PRIVATE", error.ToString());
        }
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
        Assert.Equal("original", store.Load().Language);
    }

    [Theory]
    [InlineData("{PRIVATE")]
    [InlineData("null")]
    [InlineData("[null]")]
    [InlineData("[{}]")]
    public async Task 队列损坏时保留原件并报告未入队且诊断脱敏(string json)
    {
        var service = Offline();
        Directory.CreateDirectory(Path.GetDirectoryName(service.QueueFilePath)!);
        File.WriteAllText(service.QueueFilePath, json);
        var result = await service.NotifyAsync(Settings, Message("new"));
        Assert.False(result.Succeeded);
        Assert.False(result.QueuedForRetry);
        Assert.Contains("pending-notifications.json", result.ErrorMessage);
        Assert.Contains("JsonException", result.ErrorMessage);
        Assert.Equal(0, await service.FlushPendingAsync(Settings));
        Assert.Empty(service.GetPendingSnapshot());
        Assert.Equal(json, File.ReadAllText(service.QueueFilePath));
        Assert.Contains("JsonException", _log.Text);
        Assert.DoesNotContain("PRIVATE", _log.Text + result.ErrorMessage);
        Assert.DoesNotContain(_directory, _log.Text + result.ErrorMessage);
    }

    [Fact]
    public async Task 队列被占用时不得误报入队成功且释放后可重试()
    {
        var service = Offline();
        await service.NotifyAsync(Settings, Message("first"));
        using (File.Open(service.QueueFilePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var result = await service.NotifyAsync(Settings, Message("second"));
            Assert.False(result.QueuedForRetry);
            Assert.Contains("IOException", result.ErrorMessage);
        }
        Assert.True((await service.NotifyAsync(Settings, Message("third"))).QueuedForRetry);
        Assert.Equal(["first", "third"], service.GetPendingSnapshot().Select(item => item.Id));
    }

    [Fact]
    public async Task 不同服务同时入队不丢消息()
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ids = Enumerable.Range(0, 12).Select(i => i.ToString("D2")).ToArray();
        var tasks = ids.Select(async id =>
        {
            var service = Offline();
            await start.Task;
            Assert.True((await service.NotifyAsync(Settings, Message(id))).QueuedForRetry);
        }).ToArray();
        start.SetResult();
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ids, Offline().GetPendingSnapshot().Select(item => item.Id).Order());
    }

    [Fact]
    public async Task 补发同一编号的第一条后不能删除未成功的第二条()
    {
        await Offline().NotifyAsync(Settings, Message("same") with { Title = "first" });
        await Offline().NotifyAsync(Settings, Message("same") with { Title = "second" });
        var service = new AlertNotificationService(_directory, transport: (_, json, _, _) =>
            Task.FromResult<(bool, string?)>((json.Contains("first"), null)));
        Assert.Equal(1, await service.FlushPendingAsync(Settings));
        var remaining = Assert.Single(service.GetPendingSnapshot());
        Assert.Equal("second", remaining.Title);
        Assert.Equal(2, remaining.AttemptCount);
    }

    [Fact]
    public async Task 补发期间另一实例不能重复发送但仍可追加()
    {
        await Offline().NotifyAsync(Settings, Message("one"));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new AlertNotificationService(_directory, transport: async (_, _, _, _) =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(5));
            return (true, null);
        });
        var flush = first.FlushPendingAsync(Settings);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        try
        {
            var second = new AlertNotificationService(_directory, transport: (_, _, _, _) =>
                throw new InvalidOperationException("重复发送"));
            Assert.Equal(0, await second.FlushPendingAsync(Settings));
            Assert.True((await Offline().NotifyAsync(Settings, Message("two"))).QueuedForRetry);
        }
        finally { release.SetResult(); }
        Assert.Equal(1, await flush);
        Assert.Equal("two", Assert.Single(first.GetPendingSnapshot()).Id);
    }

    private sealed class CaptureLog : ILogSink
    {
        public string Text { get; private set; } = "";
        public void Write(string message) { lock (this) Text += message; }
    }

    public void Dispose() => Directory.Delete(_directory, true);
}
