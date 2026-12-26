using NetGuardian.Core.Runtime;
using Xunit;

namespace NetGuardian.Tests;

public sealed class GuardianRuntimeTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "NetGuardian-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void 同一路径只允许一个监控控制者且退出后可接管()
    {
        using (var first = MonitoringLease.TryAcquire(_directory))
        {
            Assert.NotNull(first);
            Assert.Null(MonitoringLease.TryAcquire(_directory));
        }
        using var replacement = MonitoringLease.TryAcquire(_directory);
        Assert.NotNull(replacement);
    }

    [Fact]
    public void 心跳原子保存后能恢复进程身份和状态()
    {
        var status = new GuardianStatus(123, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "Healthy", false);
        GuardianStatusStore.Write(_directory, status);
        Assert.Equal(status, GuardianStatusStore.Read(_directory));
    }

    [Fact]
    public void 心跳无法替换时返回失败而不抛出异常()
    {
        // 目标位置被目录占用时替换必然失败，模拟界面正在读取或权限导致的写入异常。
        Directory.CreateDirectory(Path.Combine(_directory, "guardian-status.json"));
        var status = new GuardianStatus(123, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "Healthy", false);
        Assert.False(GuardianStatusStore.TryWrite(_directory, status, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void 心跳写入成功时可读回最新状态()
    {
        var first = new GuardianStatus(123, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "Healthy", false);
        var second = first with { State = "InternetIssue", FailureStreak = 2 };
        Assert.True(GuardianStatusStore.TryWrite(_directory, first, out _));
        Assert.True(GuardianStatusStore.TryWrite(_directory, second, out var error));
        Assert.Null(error);
        Assert.Equal(second, GuardianStatusStore.Read(_directory));
    }

    [Fact]
    public void 心跳读句柄允许并发原子替换()
    {
        var first = new GuardianStatus(123, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "Healthy", false);
        var second = first with { State = "InternetIssue" };
        GuardianStatusStore.Write(_directory, first);

        using (File.Open(Path.Combine(_directory, "guardian-status.json"), FileMode.Open, FileAccess.Read,
                   FileShare.ReadWrite | FileShare.Delete))
        {
            Assert.True(GuardianStatusStore.TryWrite(_directory, second, out var error), error);
        }

        Assert.Equal(second, GuardianStatusStore.Read(_directory));
    }

    [Fact]
    public void 心跳占用解除后下一轮写入恢复成功()
    {
        // Windows 替换被其他进程打开的文件会失败；守护进程只能跳过本轮，下一轮必须能继续写入。
        var blocker = Path.Combine(_directory, "guardian-status.json");
        Directory.CreateDirectory(blocker);
        var status = new GuardianStatus(123, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "Healthy", false);
        Assert.False(GuardianStatusStore.TryWrite(_directory, status, out _));
        Directory.Delete(blocker);
        Assert.True(GuardianStatusStore.TryWrite(_directory, status, out var error), error);
        Assert.Equal(status, GuardianStatusStore.Read(_directory));
    }

    [Fact]
    public void 心跳损坏时读取为空()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Path.Combine(_directory, "guardian-status.json"), "{坏数据");
        Assert.Null(GuardianStatusStore.Read(_directory));
    }

    [Theory]
    [InlineData("""{"RunAccountKind":"StandardUser","RunAccountKind":"SYSTEM"}""")]
    [InlineData("""{"WifiInventory":{"Success":false,"\u0053uccess":true}}""")]
    [InlineData("""{"ComputerRestart":{"Stage":"Rejected","Stage":"Accepted"}}""")]
    [InlineData("""{"State":"Running","\uD800":false}""")]
    public void 心跳身份盘点和重启结果存在歧义或名称无效时拒绝采信(string json)
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "guardian-status.json");
        File.WriteAllText(path, json);
        Assert.Null(GuardianStatusStore.Read(_directory));
        Assert.Equal(json, File.ReadAllText(path));
    }

    [Fact]
    public void 自定义配置路径使用其所在目录作为守护运行目录()
    {
        var settingsPath = Path.Combine(_directory, "isolated", "settings.json");
        Assert.Equal(Path.Combine(_directory, "isolated"), GuardianPaths.GetDirectoryForSettingsPath(settingsPath));
    }

    [Fact]
    public async Task 停止收尾完成后返回成功()
    {
        var checking = true;
        var stopCalled = false;

        var completed = await MonitoringShutdown.StopAndWaitAsync(
            () => { stopCalled = true; checking = false; },
            () => checking,
            TimeSpan.FromSeconds(1),
            TimeSpan.FromMilliseconds(1));

        Assert.True(stopCalled);
        Assert.True(completed);
    }

    [Fact]
    public async Task 检测不结束时停止收尾按时超时返回失败()
    {
        var stopCalled = false;

        var completed = await MonitoringShutdown.StopAndWaitAsync(
            () => stopCalled = true,
            () => true,
            TimeSpan.FromMilliseconds(50),
            TimeSpan.FromMilliseconds(1));

        Assert.True(stopCalled);
        Assert.False(completed);
    }

    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }
}
