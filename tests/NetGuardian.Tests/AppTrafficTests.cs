using System.Text.Json;
using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.Tests;

public sealed class AppTrafficTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 28, 16, 0, 0, TimeSpan.Zero);

    [Fact]
    public void 只计传输事件并分开地址族方向出口和复用的进程()
    {
        var session = new AppTrafficCapture(Start, 60);
        var instance = new AppInstance(61234, 76432);
        session.Add(10, 0, instance, 2, 100);
        session.Add(27, 0, instance, 2, 200);
        session.Add(42, 0, instance, 2, 80);
        session.Add(59, 0, instance, 2, 5);
        session.Add(11, 0, instance, 3, 75);
        session.Add(26, 0, new(61234, 76433), 2, 900);
        session.Add(43, 0, null, null, 15);
        session.Add(14, 0, instance, 2, 999); // 重传不能再加一遍
        var row = session.FinishSecond(Start);
        Assert.Equal(TrafficQuality.Measured, row.Quality);
        Assert.Equal(4, row.Totals.Length);
        Assert.Contains(new AppBytes(1, 2, 100, 200, 80, 5), row.Totals);
        Assert.Contains(new AppBytes(1, 3, 0, 75, 0, 0), row.Totals);
        Assert.Contains(new AppBytes(2, 2, 900, 0, 0, 0), row.Totals);
        Assert.Contains(new AppBytes(0, 0, 0, 0, 0, 15), row.Totals);
        var data = JsonSerializer.Serialize(row);
        Assert.DoesNotContain("61234", data);
        Assert.DoesNotContain("76432", data);
        Assert.DoesNotContain("Process", data);
    }

    [Fact]
    public void 事件漏记和未知版本使整秒无效且不污染下一秒()
    {
        var source = new AppTrafficCapture(Start, 3);
        source.Add(10, 0, new(42, 1), 2, 500);
        source.LostEvents();
        var lost = source.FinishSecond(Start);
        Assert.Empty(lost.Totals);
        Assert.Equal(TrafficQuality.Lost, lost.Quality);
        source.Add(10, 1, new(42, 1), 2, 500);
        Assert.Equal(TrafficQuality.Lost, source.FinishSecond(Start.AddSeconds(1)).Quality);
        Assert.Equal(TrafficQuality.Measured, source.FinishSecond(Start.AddSeconds(2)).Quality);
        Assert.Equal(TrafficQuality.Stopped, source.FinishSecond(Start.AddSeconds(3)).Quality);
        Assert.Throws<ArgumentOutOfRangeException>(() => new AppTrafficCapture(Start, 3601));
    }

    [Fact]
    public void 容量越界和计时不连续时不把残缺数据当成实测零()
    {
        var session = new AppTrafficCapture(Start, 60);
        for (int i = 1; i <= 300; i++) session.Add(42, 0, new(i, 1), 1, 100);
        Assert.Equal(TrafficQuality.Lost, session.FinishSecond(Start).Quality);
        Assert.Equal(TrafficQuality.Lost, session.FinishSecond(Start.AddSeconds(3)).Quality);
        Assert.Equal(TrafficQuality.Stopped, session.FinishSecond(Start.AddSeconds(2)).Quality);
    }

    [Fact]
    public async Task 拒绝访问不保留替代数值且取消只释放自己的会话()
    {
        var denied = await AppTrafficCapture.RunAsync(1, () => throw new UnauthorizedAccessException(),
            (_, _) => Task.CompletedTask, CancellationToken.None);
        Assert.Equal(TrafficQuality.Denied, denied);
        var owned = new Owned();
        using var stop = new CancellationTokenSource();
        var result = await AppTrafficCapture.RunAsync(60, () => owned, (_, token) =>
        {
            stop.Cancel();
            return Task.Delay(10000, token);
        }, stop.Token);
        Assert.Equal(TrafficQuality.Stopped, result);
        Assert.True(owned.Disposed);
        var untouched = new Owned();
        await AppTrafficCapture.RunAsync(5, () => untouched, (_, _) => Task.CompletedTask, stop.Token);
        Assert.False(untouched.Disposed);
    }

    private sealed class Owned : IDisposable
    {
        public bool Disposed;
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void 合并的负数和溢出不形成可计量读数()
    {
        var source = new AppTrafficCapture(Start, 2);
        source.Add(10, 0, null, null, long.MaxValue);
        source.Add(10, 0, null, null, 1);
        Assert.Equal(TrafficQuality.Lost, source.FinishSecond(Start).Quality);
        source.Add(10, 0, null, null, -1);
        Assert.Equal(TrafficQuality.Lost, source.FinishSecond(Start.AddSeconds(1)).Quality);
    }
}
