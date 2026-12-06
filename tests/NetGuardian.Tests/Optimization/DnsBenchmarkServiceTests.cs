using NetGuardian.Core.Models;
using NetGuardian.Core.Optimization;
using NetGuardian.Core.Wifi;
using Xunit;

namespace NetGuardian.Tests.Optimization;

public sealed class DnsBenchmarkServiceTests
{
    [Fact]
    public void DNS报文编码并校验压缩回答()
    {
        byte[] expected = [0x12, 0x34, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 7, 101, 120, 97, 109, 112, 108, 101, 3, 99, 111, 109, 0, 0, 1, 0, 1];
        var query = DnsBenchmarkService.BuildQuery("example.com", 0x1234);
        Assert.Equal(expected, query);

        byte[] response = [.. query, 0xC0, 12, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, 93, 184, 216, 34];
        response[2] = 0x81;
        response[3] = 0x80;
        response[7] = 1;
        Assert.True(DnsBenchmarkService.IsValidResponse(response, query));
        Assert.False(DnsBenchmarkService.IsValidResponse(response[..^1], query));
        response[0] = 0;
        Assert.False(DnsBenchmarkService.IsValidResponse(response, query));
    }

    [Theory]
    [InlineData(60d, 45d, true)]
    [InlineData(80d, 64d, false)]
    [InlineData(40d, 28d, false)]
    [InlineData(16d, 60d, false)]
    [InlineData(null, 60d, true)]
    public async Task 只有达到两个改善门槛或当前丢包才推荐(double? current, double candidate, bool recommend)
    {
        var service = new DnsBenchmarkService((address, _, _, _) => Task.FromResult<double?>(address.ToString() switch
        {
            "192.168.1.1" => current,
            "223.5.5.5" => candidate,
            _ => null
        }));
        var result = await service.BenchmarkAsync([System.Net.IPAddress.Parse("192.168.1.1")]);
        Assert.Equal(6, result.Servers.Count);
        Assert.Equal(current, result.Servers[0].AvgMs);
        Assert.Equal(recommend ? "223.5.5.5" : null, result.RecommendedServer?.Address);
    }

    [Fact]
    public async Task 当前部分丢包时只推荐无丢包的公共服务器()
    {
        var currentCalls = 0;
        var unreliableCalls = 0;
        var service = new DnsBenchmarkService((address, _, _, _) => Task.FromResult<double?>(address.ToString() switch
        {
            "192.168.1.1" => ++currentCalls == 1 ? null : 2,
            "223.5.5.5" => ++unreliableCalls == 1 ? null : 1,
            "1.1.1.1" => 20,
            _ => null
        }));

        var result = await service.BenchmarkAsync([System.Net.IPAddress.Parse("192.168.1.1")]);

        Assert.Equal(2, result.CurrentPrimary!.Received);
        Assert.Equal("1.1.1.1", result.RecommendedServer?.Address);
        Assert.Null((await service.BenchmarkAsync([])).RecommendedServer);
    }
}
