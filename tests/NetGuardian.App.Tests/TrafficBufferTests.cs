using NetGuardian.App.Presentation;
using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.App.Tests;

public sealed class TrafficBufferTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 29, 11, 0, 0, TimeSpan.Zero);

    [Fact]
    public void 按事件秒而非投递时间聚合并丢弃首尾残秒()
    {
        int lookups = 0;
        var buffer = new TrafficBuffer(At.AddMilliseconds(-800), 10, pid =>
        {
            lookups++;
            return new(new(pid, At.AddMinutes(-1).Ticks), "本机应用");
        });
        buffer.Receive(new(At.AddTicks(-1), 42, 10, 666));
        buffer.Receive(new(At.AddSeconds(1), 42, 10, 40));
        for (int i = 0; i < 50000; i++) buffer.Receive(new(At.AddMilliseconds(910), 42, 26, 10000));
        buffer.Receive(new(At, 42, 43, 66));
        Assert.Equal(0, lookups);
        Assert.Empty(buffer.Advance(At.AddSeconds(3.5)));
        var first = Assert.Single(buffer.Advance(At.AddSeconds(4)));
        Assert.Equal(At, first.At);
        Assert.Equal(new AppBytes(1,0,500000000,0,0,66), Assert.Single(first.Totals));
        Assert.Equal("本机应用", buffer.Names[1]);
        var last = buffer.Advance(At.AddSeconds(3.9), final:true);
        Assert.Equal(2, last.Length);
        Assert.Equal(40, Assert.Single(last[0].Totals).TcpUp);
        Assert.Empty(last[1].Totals);
        Assert.Equal(TrafficQuality.Measured, last[1].Quality);
        Assert.Equal(2, lookups);
        Assert.False(buffer.Lost);
    }

    [Fact]
    public void 同名不同实例分开且创建时间晚于事件或无权限标未归属()
    {
        int generation = 0;
        var buffer = new TrafficBuffer(At, 30, pid => pid == 42
            ? new(new(pid, At.AddSeconds(generation).UtcTicks), "同名") : null);
        buffer.Receive(new(At,42,42,20));
        buffer.Receive(new(At,101,10,10));
        var row = Assert.Single(buffer.Advance(At.AddSeconds(4)));
        Assert.Contains(new AppBytes(1,0,0,0,20,0), row.Totals);
        Assert.Contains(new AppBytes(0,0,10,0,0,0), row.Totals);
        generation = 2;
        buffer.Receive(new(At.AddSeconds(1),42,11,15));
        buffer.Receive(new(At.AddSeconds(2),42,59,30));
        var next = buffer.Advance(At.AddSeconds(6));
        Assert.Equal(0, Assert.Single(next[0].Totals).App);
        Assert.Equal(new AppBytes(2,0,0,0,0,30), Assert.Single(next[1].Totals));
        Assert.Equal(2, buffer.Names.Count);
    }

    [Fact]
    public void 同一秒复用编号不把旧事件合并到新进程()
    {
        var buffer = new TrafficBuffer(At, 30, pid => new(new(pid, At.AddMilliseconds(200).UtcTicks),"同名"));
        buffer.Receive(new(At.AddMilliseconds(300),42,10,30));
        buffer.Receive(new(At.AddMilliseconds(100),42,10,40));
        var row = Assert.Single(buffer.Advance(At.AddSeconds(4)));
        Assert.Equal(new AppBytes(0,0,70,0,0,0), Assert.Single(row.Totals));
        Assert.Empty(buffer.Names);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void 队列超容或封账后迟到停止精确统计(int reason)
    {
        var buffer = new TrafficBuffer(At, 30, _ => null);
        if (reason == 0)
        {
            buffer.Advance(At.AddSeconds(4));
            buffer.Receive(new(At,42,10,40));
        }
        else if (reason == 1)
            for (int i=1; i<=257; i++) buffer.Receive(new(At,i,26,100));
        else buffer.Receive(new(At.AddSeconds(10),1,26,100));
        Assert.True(buffer.Lost);
        Assert.Empty(buffer.Advance(At.AddSeconds(8)));
    }

    [Fact]
    public void 不记录超出限定时间的事件且不跨整秒凑满时长()
    {
        var buffer = new TrafficBuffer(At.AddTicks(-1), 5, _ => null);
        buffer.Receive(new(At.AddSeconds(4), 1, 10, 30));
        buffer.Receive(new(At.AddSeconds(5), 1, 10, 40));
        var rows = buffer.Advance(At.AddSeconds(12), final:true);
        Assert.Equal(4, rows.Length);
        Assert.All(rows, r => Assert.Empty(r.Totals));
        Assert.False(buffer.Lost);
    }

    [Fact]
    public void 一个应用同秒走四类路径仍保留一行且代理不重复()
    {
        var buffer = new TrafficBuffer(At, 30, pid => new(new(pid, At.UtcTicks),"合成"));
        buffer.Receive(new(At,42,10,100,new(TrafficScope.Loopback,Proxy:true)));
        buffer.Receive(new(At,42,11,200,new(TrafficScope.OnLink,TrafficInterface.Physical)));
        buffer.Receive(new(At,42,42,300,new(TrafficScope.OffLink,TrafficInterface.Other)));
        buffer.Receive(new(At,42,59,400));
        buffer.RecordPhysical(new(At,At.AddSeconds(1),251,90,2));
        var row = Assert.Single(buffer.Advance(At.AddSeconds(4)));
        Assert.Equal(new AppBytes(1,0,100,200,300,400),Assert.Single(row.Totals));
        Assert.Equal(4,row.Parts!.Length);
        Assert.Equal(100,Assert.Single(row.Parts.Where(p => p.Path.Proxy)).Bytes.TcpUp);
        Assert.Equal(251,row.Physical!.Sent);
    }

    [Fact]
    public void 当前测试进程的创建时刻与本机名称来自同一实例()
    {
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        var owner = Assert.IsType<TrafficOwner>(TrafficOwner.Find(self.Id));
        Assert.Equal(new AppInstance(self.Id, self.StartTime.ToUniversalTime().Ticks), owner.Instance);
        Assert.Equal(self.ProcessName, owner.Name);
        Assert.Null(TrafficOwner.Find(0));
        Assert.Null(TrafficOwner.Find(-1));
    }
}
