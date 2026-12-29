using System.Net;
using System.Net.NetworkInformation;
using NetGuardian.App.Presentation;
using NetGuardian.Core.PeerDiagnostics;
using NetGuardian.Core.Wifi;
using Xunit;

namespace NetGuardian.App.Tests;

public sealed class PeerProbeTrafficTests
{
    [Theory]
    [InlineData("same")]
    [InlineData("changed")]
    [InlineData("gateway")]
    [InlineData("denied")]
    [InlineData("reset")]
    public async Task 等待期独立结束不等待慢无线也不推进常规计数(string condition)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        long now = 0;
        int starts = 0, reads = 0, probes = 0;
        var wait = new TaskCompletionSource<(IPStatus,int)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var list = new List<TimedSample>();
        var baseline = new PeerSampler.ExitCounter("nic/a/g",50,100,IPAddress.Loopback,ExitKind.Wireless,"adapter");
        var sampler = new PeerSampler(null,null)
        {
            Milliseconds = () => Interlocked.Read(ref now),
            Wait = (delay,token) => { token.ThrowIfCancellationRequested(); now += delay; return Task.CompletedTask; },
            Counter = () => ++starts == 1 ? baseline : baseline with { Up=10_000_100 },
            ProbeCounter = () =>
            {
                reads++;
                ended.TrySetResult();
                return condition switch
                {
                    "changed" => baseline with { Key="nic/b/g" },
                    "gateway" => baseline with { Gateway=IPAddress.Parse("127.0.0.2") },
                    "denied" => throw new UnauthorizedAccessException(),
                    "reset" => baseline with { Up=40 },
                    _ => baseline with { Up=5_900_100 }
                };
            },
            Probe = (_,token) => { probes++; return wait.Task.WaitAsync(token); },
            Connection = async token =>
            {
                Interlocked.Exchange(ref now,400);
                wait.SetResult((IPStatus.TimedOut,0));
                await ended.Task.WaitAsync(TimeSpan.FromSeconds(1),token);
                Interlocked.Exchange(ref now,700);
                return new WifiConnectionInfo(true,true,AdapterName:"adapter",SignalPercent:87);
            }
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sampler.RunTimedAsync(s =>
        {
            list.Add(s);
            if (list.Count == 2) stop.Cancel();
            return Task.CompletedTask;
        },stop.Token));
        Assert.Equal(2,starts);
        Assert.Equal(2,reads);
        Assert.Equal(6,probes);
        Assert.Equal(400,list[0].PublicA.Window!.Value.EndMs);
        Assert.Equal(87,list[0].Reading.Signal);
        Assert.Null(list[0].Traffic);
        Assert.Equal(new SampleWindow(0,1000),list[1].Traffic);
        Assert.Equal(10_000_000,list[1].Reading.Up);
        if (condition=="same")
        {
            Assert.Equal(new SampleWindow(0,400),list[0].ProbeTraffic!.Window);
            Assert.Equal(118,list[0].ProbeTraffic!.Mbps);
        }
        else Assert.Null(list[0].ProbeTraffic);
        Assert.Null(list[1].ProbeTraffic);
    }
}
