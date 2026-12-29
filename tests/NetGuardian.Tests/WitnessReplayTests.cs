using System.Text.Json;
using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.Tests;

public sealed class WitnessReplayTests
{
    private static readonly DateTimeOffset At = DateTimeOffset.UnixEpoch.AddYears(55);
    private static Clip Main => new(At,Marker.Stutter,
        [new(new(At),new(new(At,Gateway:2),17,new(1,10),null,true))]);
    private static Clip Third => new(At.AddHours(1),Marker.Stutter,
        [new(new(At.AddHours(1),Gateway:3),new(new(At,Gateway:99),99,null,null,true))]);

    [Fact]
    public void 同网记录保留原始对端并丢弃导入文件的对端()
    {
        var main = Main;
        var witness = Third;
        var replay = WitnessReplay.Create(main,witness,MachineRole.Host);
        var row = Assert.Single(replay.Rows());
        Assert.Same(main.Frames[0],row.Original);
        Assert.Equal(17,row.Original!.Direct?.Rtt);
        Assert.Equal(2,row.Original.Direct?.Peer?.Gateway);
        Assert.Same(witness.Frames[0].Local,row.Witness);
        Assert.Equal(3,row.Witness!.Gateway);
        Assert.Equal(MachineRole.Controller,replay.OtherRole);
        Assert.Null(WitnessRow.Combine(main.Frames[0],null).Witness);
        // 原来的两机离线比较仍然允许替代对端，不把文件伪装为直连。
        Assert.Null(Assert.Single(main.Compare(witness).Frames).Direct!.Rtt);
    }

    [Fact]
    public void 不完整片段和单侧观测原样保留且同一读数不补入两行()
    {
        var main = Main with { Frames=[new(new(At)),new(new(At.AddMilliseconds(800))),new(new(At.AddSeconds(4)))] };
        var third = Third with { Interrupted=true,Frames=[
            new(new(Third.At.AddSeconds(-5),Gateway:7)),new(new(Third.At.AddMilliseconds(550),Gateway:3))] };
        var replay = WitnessReplay.Create(main,third,MachineRole.Controller);
        Assert.True(replay.WitnessPartial);
        Assert.Equal(MachineRole.Host,replay.OtherRole);
        var rows = replay.Rows();
        Assert.Equal(4,rows.Length);
        Assert.Null(rows[0].Original);
        Assert.Equal(7,rows[0].Witness!.Gateway);
        Assert.Null(rows[1].Witness);
        Assert.Same(main.Frames[1],rows[2].Original);
        Assert.Null(rows[2].Original!.Direct);
        Assert.Equal(3,rows[2].Witness!.Gateway);
        Assert.Null(rows[3].Witness);
        Assert.Equal(main.Frames,rows.Select(r => r.Original).OfType<Frame>());
        Assert.Equal(third.Frames.Select(r => r.Local),rows.Select(r => r.Witness).OfType<Reading>());
    }

    [Fact]
    public void 选错角色重复导入错序滚动片段和越界数据不能作为第三端()
    {
        var main = Main;
        foreach (var role in new[]{ MachineRole.Unknown,MachineRole.SameNetwork,(MachineRole)123 })
            Assert.Throws<ArgumentOutOfRangeException>(() => WitnessReplay.Create(main,Third,role));
        var duplicate = main with { Kind=Marker.Crash,Frames=[new(main.Frames[0].Local)] };
        foreach (var bad in new[]{ main,duplicate,main with { Frames=[new(main.Frames[0].Direct!.Peer!)] },
            Third with { Kind=Marker.Rolling },Third with { Schema=2 },Third with { Frames=[] },
            Third with { Frames=[Third.Frames[0],Third.Frames[0]] },
            Third with { Frames=[new(new(Third.At,Exit:(ExitKind)777))] },
            Third with { Frames=[new(new(Third.At.AddSeconds(-21)))] },
            Third with { Frames=[new(new(Third.At),new(null,60001,null,null,false))] } })
            Assert.Throws<InvalidDataException>(()=>WitnessReplay.Create(main,bad,MachineRole.Host));
        Assert.Throws<InvalidDataException>(()=>WitnessReplay.Create(main with {Kind=Marker.Rolling},Third,MachineRole.Host));
    }

    [Fact]
    public void 文件导入只读有界可取消且不接收自定义字段()
    {
        var dir=Directory.CreateTempSubdirectory("ng-witness-");
        try
        {
            var file=Path.Combine(dir.FullName,"w.ngclip");
            ClipStore.Export(file,Third);
            var bytes=File.ReadAllBytes(file);
            var valid = WitnessReplay.Load(Main,file,MachineRole.Host,default);
            Assert.Equal(3,Assert.Single(valid.Rows()).Witness!.Gateway);
            Assert.Equal(bytes,File.ReadAllBytes(file));
            Assert.Throws<OperationCanceledException>(()=>WitnessReplay.Load(Main,file,MachineRole.Host,new(true)));
            Assert.Throws<InvalidDataException>(()=>WitnessReplay.Load(Main,"relative.ngclip",MachineRole.Host,default));
            Assert.Throws<InvalidDataException>(()=>WitnessReplay.Load(Main,file+".txt",MachineRole.Host,default));
            File.WriteAllText(file,File.ReadAllText(file).Replace("\"At\"","\"qa-unrecognized\":1,\"At\""));
            Assert.Throws<JsonException>(()=>WitnessReplay.Load(Main,file,MachineRole.Host,default));
            File.WriteAllBytes(file,bytes[..^1]);
            Assert.Throws<JsonException>(()=>WitnessReplay.Load(Main,file,MachineRole.Host,default));
            File.WriteAllBytes(file,new byte[256*1024+1]);
            Assert.Throws<InvalidDataException>(()=>WitnessReplay.Load(Main,file,MachineRole.Host,default));
        }
        finally { dir.Delete(true); }
    }
}
