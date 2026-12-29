using System.Net;
using NetGuardian.App.Presentation;
using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.App.Tests;

public sealed class TrafficMapTests
{
    private static readonly DateTimeOffset At = DateTimeOffset.UtcNow;
    private static readonly IPAddress A = IPAddress.Parse("192.0.2.3"), B = IPAddress.Parse("198.51.100.4");

    [Fact]
    public void 双网卡本地绑定与时效只能证明已知维度()
    {
        var first = new TrafficBinding(A,24,TrafficInterface.Physical);
        var second = new TrafficBinding(B,24,TrafficInterface.Other);
        var map = new TrafficMap(At,[first,second],[]);
        TrafficPath Check(string target,int ms=100,TrafficMap? source=null) =>
            TrafficMap.Resolve(source ?? map,At.AddMilliseconds(ms),42,false,TrafficAddress.From(A),120,
                TrafficAddress.From(IPAddress.Parse(target)),123);
        Assert.Equal(TrafficScope.OnLink,Check("192.0.2.4").Scope);
        Assert.Equal(TrafficScope.SameHost,Check(B.ToString()).Scope);
        Assert.Equal(TrafficScope.OffLink,Check("10.0.0.1").Scope);
        Assert.Equal(TrafficInterface.Physical,Check("10.0.0.1").Interface);
        Assert.Equal(default,Check("10.0.0.1",1500));
        Assert.Equal(default,Check("10.0.0.1",-1));
        Assert.Equal(default,Check("10.0.0.1",0,new(At,[first,first],[])));
        Assert.Equal(TrafficScope.Unknown,Check("10.0.0.1",0,new(At,[first,second with
            { Interface = TrafficInterface.VirtualOrTunnel }],[])).Scope);
    }

    [Fact]
    public void 网卡总量要求稳定集合和非负差值()
    {
        var before = new TrafficSnapshots.Snapshot(new(At,[],[]),[new("a",1,2),new("b",5,6)]);
        var after = new TrafficSnapshots.Snapshot(new(At.AddSeconds(1),[],[]),[new("a",3,4),new("b",10,10)]);
        var window = TrafficSnapshots.Between(before,after);
        Assert.Equal(7,window!.Sent);
        Assert.Equal(6,window.Received);
        Assert.Null(TrafficSnapshots.Between(before,after with { Adapters = [new("c",3,4),new("b",10,10)] }));
        Assert.Null(TrafficSnapshots.Between(before,after with { Adapters = [new("a",0,4),new("b",10,10)] }));
        Assert.Null(TrafficSnapshots.Between(before,after with { Map = new(At.AddSeconds(5),[],[]) }));
        Assert.Null(TrafficSnapshots.Between(null,after));
    }

    [Fact]
    public void 必须同时确认监听者和本地双向连接()
    {
        var ip = IPAddress.Loopback;
        var listener = new TrafficSnapshots.TcpRow(2,21,IPAddress.Any,1080,IPAddress.Any,0);
        var client = new TrafficSnapshots.TcpRow(5,33,ip,49200,ip,1080);
        var accepted = new TrafficSnapshots.TcpRow(5,21,ip,1080,ip,49200);
        Assert.Equal(33,Assert.Single(TrafficSnapshots.Match([listener,client,accepted],ip,1080)).Pid);
        Assert.Empty(TrafficSnapshots.Match([listener,client],ip,1080));
        Assert.Empty(TrafficSnapshots.Match([listener,client,accepted with { Pid=34 }],ip,1080));
        Assert.Empty(TrafficSnapshots.Match([listener,client,accepted,listener with { Pid=77 }],ip,1080));
        Assert.Empty(TrafficSnapshots.Match([listener,client,accepted],A,1080));
    }

    [Fact]
    public void 同端口或过期的连接不能确认转发()
    {
        var ip = IPAddress.Loopback;
        var key = TrafficAddress.From(ip);
        var map = new TrafficMap(At,[],[new(10,ip,1234,ip,3456)]);
        TrafficPath Check(int pid, int port, int ms, bool tcp) =>
            TrafficMap.Resolve(map,At.AddMilliseconds(ms),pid,tcp,key,port,key,3456);
        Assert.True(Check(10,1234,0,true).Proxy);
        Assert.False(Check(11,1234,0,true).Proxy);
        Assert.False(Check(10,2345,0,true).Proxy);
        Assert.False(Check(10,1234,0,false).Proxy);
        Assert.False(Check(10,1234,2000,true).Proxy);
    }
}
