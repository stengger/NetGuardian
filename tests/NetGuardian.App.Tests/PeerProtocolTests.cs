using System.IO;
using System.Net.NetworkInformation;
using System.Text.Json;
using NetGuardian.App.Mcp;
using NetGuardian.App.Presentation;
using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.App.Tests;

public sealed class PeerProtocolTests
{
    [Fact]
    public async Task 采样和历史分页使用相同的整机计数且不同协议可单独失败()
    {
        var dir = Directory.CreateTempSubdirectory("ng-protocol-query-");
        try
        {
            long clock = 0;
            var source = new PeerTrafficSource(
                ipv6 => ipv6 ? throw new UnauthorizedAccessException() : (clock, clock / 10),
                ipv6 => ipv6 ? (clock * 2, 1L) : throw new NetworkInformationException());
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var sampler = new PeerSampler(null, null)
            {
                Milliseconds = () => clock, Protocols = source,
                Wait = (delay, _) => { clock += delay; return Task.CompletedTask; },
                Counter = () => null,
                Probe = (_, _) => Task.FromResult((IPStatus.Success, 2))
            };
            var list = new List<TimedSample>();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sampler.RunTimedAsync(s =>
            {
                list.Add(s);
                if (list.Count == 2) stop.Cancel();
                return Task.CompletedTask;
            }, stop.Token));
            Assert.Null(list[0].Protocol);
            var data = list[1].Protocol!;
            Assert.Null(data.IPv6.TcpSent);
            Assert.Null(data.IPv4.UdpSent);
            Assert.Equal(100, data.IPv4.TcpResent);
            Assert.Equal(0, data.IPv6.UdpReceiveErrors);
            var journal = new DiagnosticJournal(dir.FullName);
            var writer = new JournalWriter(journal);
            var row = writer.Add(list[1], null);
            await writer.StopAsync();
            var call = new McpCall("read_samples", JsonSerializer.SerializeToElement(new
                { id = row.Session.ToString("N"), startSeconds = 0, seconds = 5 }), true);
            var result = new JournalPages().Read(call, journal, null, CancellationToken.None);
            var block = JsonSerializer.SerializeToElement(result.Data).GetProperty("samples")[0].GetProperty("systemProtocol");
            Assert.Equal(1000, block.GetProperty("elapsedMs").GetInt32());
            Assert.Equal(2000, block.GetProperty("ipv6").GetProperty("udpSent").GetInt32());
            Assert.Equal(100, block.GetProperty("ipv4").GetProperty("tcpResent").GetInt32());
            Assert.DoesNotContain("udpResent", block.ToString());
            Assert.DoesNotContain("Protocol", JsonSerializer.Serialize(row.Frame));
        }
        finally { dir.Delete(true); }
    }
}
