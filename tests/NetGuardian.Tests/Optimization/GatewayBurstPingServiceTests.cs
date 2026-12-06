using NetGuardian.Core.Models;
using NetGuardian.Core.Optimization;
using NetGuardian.Core.Wifi;
using Xunit;

namespace NetGuardian.Tests.Optimization;

public sealed class GatewayBurstPingServiceTests
{
    [Fact]
    public async Task 计算健康延迟与P95()
    {
        var count = 0;
        var service = new GatewayBurstPingService((_, _, _) => Task.FromResult<double?>(++count));
        var result = await service.SampleAsync("192.168.1.1", new(4, 1, 100));

        Assert.Equal((4, 4, 0d), (result.Sent, result.Received, result.PacketLossPercent));
        Assert.Equal(1, result.MinMs);
        Assert.Equal(2.5, result.AvgMs);
        Assert.Equal(4, result.P95Ms);
        Assert.Equal(BurstPingRating.Excellent, result.Rating);
    }

    [Fact]
    public void 按发送时间识别半秒周期并排除不规则尖峰()
    {
        BurstPingSample[] samples = [new(1, TimeSpan.Zero, 60), new(2, TimeSpan.FromSeconds(0.1), 2),
            new(3, TimeSpan.FromSeconds(0.5), 70), new(4, TimeSpan.FromSeconds(0.6), 2),
            new(5, TimeSpan.FromSeconds(0.7), 2), new(6, TimeSpan.FromSeconds(1), 55),
            new(7, TimeSpan.FromSeconds(1.1), 2)];
        Assert.Equal(0.5, GatewayBurstPingService.Summarize("网关", DateTimeOffset.UnixEpoch, samples).EstimatedSpikePeriodSeconds);
        samples[5] = new(6, TimeSpan.FromSeconds(2), 55);
        Assert.False(GatewayBurstPingService.Summarize("网关", DateTimeOffset.UnixEpoch, samples).SuspectedPeriodicSpikes);
    }

    [Theory]
    [InlineData(true, 50)]
    [InlineData(false, 100)]
    public async Task 统计部分及全部丢包(bool oneReply, int loss)
    {
        var calls = 0;
        var service = new GatewayBurstPingService((_, _, _) => Task.FromResult<double?>(++calls == 1 && oneReply ? 5 : null));
        var result = await service.SampleAsync("192.168.1.1", new(2, 1, 100));

        Assert.Equal(loss, result.PacketLossPercent);
        Assert.Equal(oneReply ? 5 : (double?)null, result.AvgMs);
        Assert.Equal(BurstPingRating.Poor, result.Rating);
    }

    [Fact]
    public async Task 取消会传给正在等待的探针()
    {
        using var cancellation = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new GatewayBurstPingService(async (_, _, token) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return 1;
        });
        var task = service.SampleAsync("192.168.1.1", new(1, 1, 1000), cancellationToken: cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }
}
