using NetGuardian.Core.Wifi;
using Xunit;

namespace NetGuardian.Tests;

public sealed class WifiConnectionAttemptTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 超时或取消后必须等待系统收尾确认才能结束(bool cancel)
    {
        var attempt = new WifiConnectionAttempt(Guid.NewGuid(), "目标");
        var settling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var pending = attempt.WaitAsync(cancel ? TimeSpan.FromSeconds(5) : TimeSpan.FromMilliseconds(10), async () =>
        {
            settling.TrySetResult();
            await settled.Task;
        }, cancellation.Token);
        if (cancel) cancellation.Cancel();
        await settling.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(pending.IsCompleted);
        settled.SetResult();
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        else Assert.Null(await pending);
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    [InlineData(3u)]
    [InlineData(5u)]
    [InlineData(null)]
    public async Task 目标通知缺失时不打断新关联或状态不明的接口(uint? state)
    {
        var id = Guid.NewGuid();
        var attempt = new WifiConnectionAttempt(id, "自动候选");
        if (state == 1) attempt.Observe(8, 10, id, "用户已连上的配置", 0);
        Assert.False(attempt.Completion.IsCompleted);
        var calls = 0;
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        string? detail = null;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            attempt.WaitAsync(TimeSpan.FromSeconds(20), async () =>
            {
                detail = await NativeWifiScanner.SettleConnectionAsync(attempt, () => state,
                    () => { calls++; return 0; }, TimeSpan.Zero);
            }, stop.Token));
        Assert.Equal(0, calls);
        if (state is null or 3 or 5) Assert.Contains("未确认", detail);
        else if (state == 1) Assert.Contains("接管", detail);
        else Assert.Null(detail);
    }

    [Theory]
    [InlineData(5u)]
    [InlineData(6u)]
    [InlineData(7u)]
    public async Task 只终止本次仍在连接中的请求并等待接口稳定(uint state)
    {
        var id = Guid.NewGuid();
        var attempt = new WifiConnectionAttempt(id, "目标");
        attempt.Observe(8, 9, id, "目标", 0);
        attempt.Observe(8, 9, Guid.NewGuid(), "其他接口", 0);
        var calls = 0;
        var detail = await NativeWifiScanner.SettleConnectionAsync(attempt,
            () => calls == 0 ? state : 4u, () => { calls++; return 0; }, TimeSpan.FromSeconds(2));
        Assert.Equal(1, calls);
        Assert.Null(detail);
    }

    [Fact]
    public async Task 同一接口开始连接其他配置后不得再取消新请求()
    {
        var id = Guid.NewGuid();
        var attempt = new WifiConnectionAttempt(id, "目标");
        attempt.Observe(8, 9, id, "目标", 0);
        attempt.Observe(8, 9, id, "人工选择", 0);
        var calls = 0;
        var detail = await NativeWifiScanner.SettleConnectionAsync(attempt, () => 7u,
            () => { calls++; return 0; }, TimeSpan.Zero);
        Assert.Equal(0, calls);
        Assert.False(attempt.Completion.IsCompleted);
        Assert.Contains("接管", detail);
    }

    [Fact]
    public async Task 只接受当前接口与配置的连接完成通知()
    {
        var id = Guid.NewGuid();
        var attempt = new WifiConnectionAttempt(id, "中文 配置");
        attempt.Observe(8, 10, Guid.NewGuid(), "中文 配置", 0);
        attempt.Observe(8, 10, id, "其他配置", 0);
        attempt.Observe(4, 10, id, "中文 配置", 0);
        attempt.Observe(8, 7, id, "中文 配置", 0);
        Assert.False(attempt.Completion.IsCompleted);
        attempt.Observe(8, 10, id, "中文 配置", 0);
        Assert.True((await attempt.Completion).Connected);
    }

    [Theory]
    [InlineData(10u)]
    [InlineData(11u)]
    public async Task 系统最终失败保留原因且迟到成功不能覆盖(uint notification)
    {
        var id = Guid.NewGuid();
        var attempt = new WifiConnectionAttempt(id, "目标");
        attempt.Observe(8, notification, id, "目标", 163851);
        attempt.Observe(8, 10, id, "目标", 0);
        var result = await attempt.Completion;
        Assert.False(result.Connected);
        Assert.Equal(163851u, result.ReasonCode);
    }
}
