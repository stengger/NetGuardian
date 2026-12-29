using System.Text.Json;
using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.Tests;

public sealed class TrafficBucketTests
{
    [Fact]
    public void 首读回退和协议不可用均不填零()
    {
        Assert.Null(TrafficBucket.Delta(null, 99));
        Assert.Null(TrafficBucket.Delta(10, 5));
        Assert.Null(TrafficBucket.Delta(10, null));
        Assert.Equal(0L, TrafficBucket.Delta(10, 10));
        var sampler = new TrafficBucket();
        ProtocolCounters first = new(100, 10, 120, null);
        Assert.Null(sampler.Update(200, first, null));
        var result = sampler.Update(2200, new(160, 2, 120, 3), new(10, 5, null, null))!;
        Assert.Equal(new SampleWindow(200, 2200), result.Window);
        Assert.Equal(60, result.IPv4.TcpSent);
        Assert.Equal(30d, result.PerSecond(result.IPv4.TcpSent));
        Assert.Null(result.IPv4.TcpResent);
        Assert.Equal(0L, result.IPv4.UdpSent);
        Assert.Null(result.IPv4.UdpReceiveErrors);
        Assert.Null(result.IPv6.TcpSent);
        Assert.Null(sampler.Update(2200, first, null));
        Assert.Null(sampler.Update(100, first, null));
        Assert.Null(sampler.Update(101, null, null));
        Assert.Null(sampler.Update(102, first, null));
    }

    [Fact]
    public async Task 协议突发保留分族和时间范围且不进入旧消息()
    {
        var dir = Directory.CreateTempSubdirectory("ng-protocol-");
        try
        {
            var journal = new DiagnosticJournal(dir.FullName);
            var writer = new JournalWriter(journal);
            var sample = TimedSample.Untimed(new(DateTimeOffset.UtcNow)) with
            {
                Protocol = new(new(2, 1252), new(800, 1, 400, 2), new(90, 3, 9000, 0))
            };
            var item = writer.Add(sample, null);
            await writer.StopAsync();
            var saved = Assert.Single(journal.Snapshot().Rows);
            Assert.Equal(item.Protocol, saved.Protocol);
            Assert.Equal(7200d, saved.Protocol!.PerSecond(saved.Protocol.IPv6.UdpSent));
            Assert.DoesNotContain("TcpSent", JsonSerializer.Serialize(saved.Frame));
            Assert.Throws<InvalidDataException>(() => journal.AppendBatch([item with
                { Protocol = item.Protocol! with { IPv4 = new(1, -1, 1, 0) } }]));
        }
        finally { dir.Delete(true); }
    }
}
