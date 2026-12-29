using System.Net;
using System.Net.NetworkInformation;
using NetGuardian.App.Presentation;
using NetGuardian.Core.PeerDiagnostics;
using NetGuardian.Core.Wifi;
using Xunit;

namespace NetGuardian.App.Tests;

public sealed class PeerProbeTrafficTests
{
    [Fact]
    public async Task 无线五秒查询一次缓存不重复计算变化切网和失败后重建基线()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        long ms = 0;
        int count = 0;
        var seen = new List<TimedSample>();
        var source = new PeerSampler(null,null)
        {
            Milliseconds = () => ms,
            Wait = (delay, token) => { token.ThrowIfCancellationRequested(); ms += delay; return Task.CompletedTask; },
            Counter = () => new(ms < 7000 ? "a" : "b",ms,ms,IPAddress.Loopback,ExitKind.Wireless,"sensitive-interface"),
            Probe = (_,_) => Task.FromResult((IPStatus.Success,5)),
            Connection = token =>
            {
                count++;
                if (count == 4) throw new UnauthorizedAccessException("sensitive-interface");
                var row = new WifiConnectionInfo(true, true,"sensitive-network","sensitive-interface",87,
                    Bssid: $"02:01:02:03:04:{count:00}", Band:"5 GHz", Channel:44,
                    ReceiveRateMbps:933.3, TransmitRateMbps:count==1?866.7:520);
                return Task.FromResult(count switch
                {
                    6 => row with { Connected=false },
                    8 => row with { AdapterName="another" },
                    10 => row with { Bssid=null, BandInferred=true, TransmitRateMbps=double.NaN, Channel=-1 },
                    12 => row with { ReadSucceeded=false },
                    _ => row
                });
            }
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.RunTimedAsync(s =>
        {
            seen.Add(s);
            if (seen.Count==58) stop.Cancel();
            return Task.CompletedTask;
        },stop.Token));
        Assert.Equal(13,count);
        Assert.Equal(866.7,seen[0].Wifi!.TransmitMbps);
        Assert.Null(seen[0].Wifi!.AccessPointChanged);
        Assert.Equal(4000,seen[4].Wifi!.AgeMs(4000));
        Assert.True(seen[5].Wifi!.AccessPointChanged);
        Assert.Equal(520,seen[5].Wifi!.TransmitMbps);
        Assert.Equal(WirelessBand.Ghz5,seen[5].Wifi!.Band);
        Assert.Null(seen[6].Wifi!.AccessPointChanged);
        Assert.Equal(5000,seen[6].Wifi!.ObservedMs);
        Assert.Null(seen[7].Wifi!.AccessPointChanged);
        foreach (int i in new[] {12,22,32,52})
        {
            Assert.Null(seen[i].Wifi);
            Assert.Null(seen[i].Reading.Signal);
            Assert.Null(seen[i+4].Wifi);
            Assert.Null(seen[i+5].Wifi!.AccessPointChanged);
        }
        Assert.Null(seen[42].Wifi!.TransmitMbps);
        Assert.Null(seen[42].Wifi!.Channel);
        Assert.Equal(WirelessBand.Unknown,seen[42].Wifi!.Band);
        Assert.Null(seen[47].Wifi!.AccessPointChanged);
        string json = System.Text.Json.JsonSerializer.Serialize(seen);
        Assert.DoesNotContain("sensitive-",json);
        Assert.DoesNotContain("02:01:02",json);
    }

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
