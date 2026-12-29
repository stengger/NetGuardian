using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.Tests;

public sealed class WitnessAlignmentTests
{
    [Theory]
    [InlineData(1400,1500,0,OverlapKind.Separate)]
    [InlineData(1450,1500,50,OverlapKind.Separate)]
    [InlineData(1390,1500,20,OverlapKind.Possible)]
    [InlineData(1390,1500,10,OverlapKind.Possible)]
    [InlineData(1100,1460,20,OverlapKind.Certain)]
    [InlineData(1100,1460,null,OverlapKind.Unknown)]
    [InlineData(1100,1460,-1,OverlapKind.Unknown)]
    [InlineData(1100,1100,0,OverlapKind.Unknown)]
    [InlineData(-1,100,0,OverlapKind.Unknown)]
    public void 只有可信的区间及误差才能判定交集(long start,long end,int? radius,OverlapKind expected)
    {
        var first = new SampleWindow(1000,1400);
        var other = new SampleWindow(start,end);
        Assert.Equal(expected,WitnessAlignment.Compare(first,other,radius));
        Assert.Equal(expected,WitnessAlignment.Compare(other,first,radius));
    }

    [Fact]
    public void 两边各四组超时扣除对端快两秒三五后只有一对可能相交()
    {
        SampleWindow[] local=[new(1000,1400),new(4000,4400),new(7000,7400),new(10000,10400)];
        SampleWindow[] other=[new(3740,4140),new(7350,7750),new(10350,10750),new(13350,13750)];
        var result = WitnessAlignment.Match(local,other,2350,20);
        Assert.Equal(new WindowMatches(1,0,3,3),result);
        Assert.Null(WitnessAlignment.Match(local,other,2350,null));
        // 反向投影时第二个窗口落在 [9700,10100)，与第四个本机窗口相交 100 ms。
        Assert.Equal(new WindowMatches(0,1,3,3),WitnessAlignment.Match(local,other,-2350,20));
        Assert.Equal(new WindowMatches(0,0,1,1),WitnessAlignment.Match([local[0]],[other[0]],-2350,20));
        Assert.Equal(result,WitnessAlignment.Match([local[0],..local],other,2350,20));
        Assert.Null(WitnessAlignment.Match(local,[other[1],other[0]],2350,20));
        Assert.Null(WitnessAlignment.Match(local,[new(long.MaxValue-2,long.MaxValue)],-1,20));
        Assert.Null(WitnessAlignment.Match(local,other,86400001,20));
        Assert.Equal(new WindowMatches(0,1,1,0),WitnessAlignment.Match(
            [new(100,200),new(250,350)],[new(99,360)],0,0));
    }

    [Fact]
    public void 偏移只改显示顺序不复用样本或修改原始时间()
    {
        var t = DateTimeOffset.UnixEpoch.AddYears(55);
        var main = new Clip(t,Marker.Stutter,[new(new(t)),new(new(t.AddSeconds(1)))]);
        var other = new Clip(t,Marker.Hang,[new(new(t.AddMilliseconds(2350),Up:2_000_000))]);
        var replay = WitnessReplay.Create(main,other,MachineRole.Controller);
        Assert.Equal(3,replay.Rows().Length);
        var rows = replay.Rows(2350);
        Assert.Equal(2,rows.Length);
        Assert.Same(other.Frames[0].Local,rows[0].Witness);
        Assert.Null(rows[1].Witness);
        Assert.Equal(t.AddMilliseconds(2350),rows[0].Witness!.At);
        Assert.Equal(3,replay.Rows(0).Length);
        Assert.Equal(3,replay.Rows(-86_400_000).Length);
        Assert.Throws<ArgumentOutOfRangeException>(()=>replay.Rows(int.MaxValue));
        var tie = WitnessReplay.Create(main,other with {Frames=[new(new(t.AddMilliseconds(500)))]},MachineRole.Host);
        Assert.Equal(3,tie.Rows().Length);
        Assert.All(tie.Rows(),r=>Assert.True((r.Original == null) != (r.Witness == null)));
    }

    [Fact]
    public void 分端统计独立去重并保留高负载无线和缺端()
    {
        var at=DateTimeOffset.UnixEpoch.AddYears(55);
        var peer = new Reading(at,ExitKind.Wireless,Gateway:2,PublicA:-1,PublicB:-1);
        var main = new Clip(at,Marker.Stutter,[new(new(at),new(peer,20,null,null,true)),
            new(new(at.AddSeconds(1)),new(peer,20,null,null,true))]);
        var third = new Clip(at,Marker.Hang,[new(new(at,ExitKind.Wireless,Gateway:1,PublicA:-1,PublicB:-1,Up:12_000_000))]);
        var view = WitnessReplay.Create(main,third,MachineRole.Controller);
        Assert.Equal(1,view.Peer.Samples);
        Assert.Equal(1,view.Peer.BothUnanswered);
        Assert.Equal(0,view.Local.PublicPairs);
        Assert.Equal(1,view.Reference.HighUpload);
        Assert.Equal(1,view.Reference.Wireless);
        Assert.Equal(1,view.Reference.GatewayRepliedDuringIssue);
        Assert.Equal(0,WitnessReplay.Create(main with {Frames=[new(new(at))]},third,MachineRole.Host).Peer.Samples);
    }
}
