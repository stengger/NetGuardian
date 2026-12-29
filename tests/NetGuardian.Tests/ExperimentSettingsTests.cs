using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.Tests;

public sealed class ExperimentSettingsTests
{
    [Fact]
    public void 目标画质与体感分开且只有受控变量变化才可比较()
    {
        var a = Sample();
        var b = AtRate(a,14);
        Assert.True(a.Labels.Specified);
        Assert.Equal(["BitrateMbps"], ExperimentComparison.Compare(a,b).Changed);
        Assert.True(ExperimentComparison.Compare(a,b).Controlled);
        var settings = a.Labels.Settings!;
        ExperimentComparison Compare(TrialSettings? changed) => ExperimentComparison.Compare(a,
            b with { Labels=a.Labels with { Settings=changed,Feeling=Experience.Smooth } });
        Assert.Equal(["TargetFps"],Compare(settings with { TargetFps=90 }).Changed);
        Assert.True(Compare(settings with { TargetFps=90 }).Controlled);
        Assert.Equal(["Resolution"],Compare(settings with { Resolution=new(1920,1080) }).Changed);
        Assert.Equal(["HostNetwork"],Compare(settings with { HostNetwork=LinkCategory.Wireless }).Changed);
        Assert.False(Compare(settings with { Proxy=ProxyCondition.Unknown }).Controlled);
        Assert.False(Compare(settings with { Background=BackgroundLoad.Unknown }).Controlled);
        Assert.False(Compare(settings with { TargetFps=90,Proxy=ProxyCondition.Disabled }).Controlled);
        Assert.False(Compare(null).Controlled);
        Assert.False((settings with { Schema=2 }).Valid);
        Assert.False((settings with { TargetFps=0 }).Valid);
        Assert.False((settings with { Resolution=new(0,1080) }).Valid);
        Assert.False((settings with { Resolution=new(16385,1080) }).Valid);
        Assert.False((settings with { Proxy=(ProxyCondition)90 }).Valid);
    }

    private static ExperimentSummary Sample() => ExperimentComparisonTests.Create(
        new ExperimentLabels(Endpoint.PhoneA,Endpoint.Desktop,ScreenCount.Dual,30,RemoteCategory.Uu,
            LinkCategory.Wireless,Workload.GameAndVideo,Experience.Stutter)
            { Settings = new(144,ProxyCondition.Enabled,new(2560,1440),LinkCategory.Wired,BackgroundLoad.Quiet) });

    private static ExperimentSummary AtRate(ExperimentSummary value, int rate) =>
        value with { Id=Guid.NewGuid(),Session=Guid.NewGuid(),
            First=value.First.AddMinutes(rate), Last=value.Last.AddMinutes(rate),
            Labels=value.Labels with { BitrateMbps=rate,Feeling=Experience.Smooth } };

    [Fact]
    public void 先补缺端和其他变化再排后台负载无线最后才试已确认的下一档()
    {
        var a = Sample();
        var b = AtRate(a,14);
        var c = AtRate(a,8);
        var many = b with { Labels=b.Labels with { Controller=Endpoint.PhoneB,Remote=RemoteCategory.Other } };
        var busy = a with { Labels=a.Labels with { Settings=a.Labels.Settings! with { Background=BackgroundLoad.Uploading } } };
        Assert.Equal(NextTrial.CollectPeer,TrialGuide.Next(a with { Analysis=a.Analysis with { UniquePeerSamples=0 } },many,[b,c]).Step);
        Assert.Equal(NextTrial.RestoreOtherSettings,TrialGuide.Next(a,many,[b,c]).Step);
        Assert.Equal(NextTrial.MatchCoverage,TrialGuide.Next(a with { Gaps=1 },b,[b,c]).Step);
        Assert.Equal(NextTrial.CheckBackground,TrialGuide.Next(busy,null,[b,c]).Step);
        Assert.Equal(NextTrial.WiredControl,TrialGuide.Next(a with { Wireless=new(1,1,0,1) },null,[b,c]).Step);
        Assert.Equal(NextTrial.CheckLowerSetting,TrialGuide.Next(a,null,[many,a]).Step);
        Assert.Equal(new TrialGuide(NextTrial.LowerBitrate,14),TrialGuide.Next(a,null,[b,c]));
        Assert.Equal(new TrialGuide(NextTrial.LowerBitrate,8),TrialGuide.Next(
            b with { Labels=b.Labels with { Feeling=Experience.Stutter } },a,[b,c]));
        Assert.Equal(NextTrial.CollectContrast,TrialGuide.Next(a with { Analysis=a.Analysis with { HighWithReplies=0 } },null,[b,c]).Step);
        Assert.NotEqual(NextTrial.LowerBitrate,TrialGuide.Next(c,null,[a,b,c]).Step);
    }

    [Fact]
    public void 同一无线缓存不重复计为观测或接入点变化()
    {
        var source = EvidenceAnalysisTests.Row(1,100,false);
        var first = source with { Frame=new(source.Frame.Local with { Exit=ExitKind.Wireless }),AnchorMs=1000,
            Wifi=new(1100,866.7,520,WirelessBand.Ghz5,44,true),Gateway=new(new(1000,1400),ProbeOutcome.TimedOut,null) };
        var cached = first with { AnchorMs=2000,Wifi=first.Wifi with { AccessPointChanged=null },Gateway=TimedProbe.Unknown };
        var missing = cached with { Wifi=null,AnchorMs=6000 };
        Assert.Equal(new WirelessCoverage(1,1,1,1),WirelessCoverage.From([first,cached,missing]));
    }

    [Fact]
    public void 旧实验缺少双端网络帧率和分辨率不能作为严格控制()
    {
        var labels = new ExperimentLabels(Endpoint.PhoneA,Endpoint.Desktop,ScreenCount.Dual,
            30,RemoteCategory.Uu,LinkCategory.Wireless,Workload.Game,Experience.Smooth);
        Assert.False(labels.Specified);
    }

    [Fact]
    public void 实际档位与未知设置不得互换()
    {
        Assert.Contains(14,TrialSettings.Presets());
        Assert.Contains(8,TrialSettings.Presets());
        var settings = new TrialSettings(144,ProxyCondition.Enabled,new(2560,1440),
            LinkCategory.Wired,BackgroundLoad.Quiet);
        Assert.True(settings.Complete);
        Assert.False((settings with { Proxy=ProxyCondition.Unknown }).Complete);
        Assert.False((settings with { TargetFps=null }).Complete);
        Assert.NotEqual(settings,settings with { TargetFps=90 });
    }
}
