using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.Tests;

public sealed class TrialRecommendationTests
{
    [Fact]
    public void 先补缺失证据或对照后台和无线异常不能直接给出画质参数()
    {
        var first=Sample(0,30,Experience.Stutter);
        var second=Sample(1,14,Experience.Smooth);
        var more=new[] { Sample(2,30,Experience.Stutter),Sample(3,14,Experience.Smooth) };
        var missing=first with { Analysis=first.Analysis with { UniquePeerSamples=0,CalibratedSamples=0 } };
        var duplicate=missing with { Id=Guid.NewGuid(),Labels=second.Labels };
        var weak=TrialRecommendation.Evaluate(missing,duplicate,more);
        Assert.False(weak.CanSuggest);
        Assert.Equal(NextTrial.CollectPeer,weak.Next.Step);
        static ExperimentSummary Busy(ExperimentSummary s) => s with
        {
            Labels=s.Labels with { Settings=s.Labels.Settings! with { Background=BackgroundLoad.Uploading } }
        };
        var traffic=TrialRecommendation.Evaluate(Busy(first),Busy(second),more.Select(Busy));
        Assert.Equal(2,traffic.PreferSecond);
        Assert.Equal(NextTrial.CheckBackground,traffic.Next.Step);
        Assert.False(traffic.CanSuggest);
        var gateway=TrialRecommendation.Evaluate(first,second with { Wireless=new(1,0,0,1) },more);
        Assert.Equal(2,gateway.PreferSecond);
        Assert.Equal(NextTrial.WiredControl,gateway.Next.Step);
        Assert.False(gateway.CanSuggest);
        var ordinary=TrialRecommendation.Evaluate(first,second with { Wireless=new(1,0,0,0) },more);
        Assert.True(ordinary.CanSuggest);
        var firstWifi=first with { Wireless=new(1,0,0,1) };
        var baseline=TrialRecommendation.Evaluate(firstWifi,second,more);
        Assert.Equal(TrialDecision.CheckConditions,baseline.Decision);
        Assert.Equal(NextTrial.WiredControl,baseline.Next.Step);
        var otherSetting=Sample(4,8,Experience.Stutter) with { Wireless=new(1,0,0,1) };
        var ignored=TrialRecommendation.Evaluate(first,second,[..more,otherSetting]);
        Assert.Equal(1,ignored.Different);
        Assert.True(ignored.CanSuggest);
        var both=TrialRecommendation.Evaluate(Busy(firstWifi),Busy(second),more.Select(Busy));
        Assert.Equal(NextTrial.CheckBackground,both.Next.Step);
        Assert.False(both.CanSuggest);
    }

    [Theory]
    [InlineData(Experience.Stutter,TrialDecision.NoDifference)]
    [InlineData(Experience.Smooth,TrialDecision.TooFew)]
    [InlineData(Experience.Mixed,TrialDecision.Conflicting)]
    public void 体感相同或有反例或只试一组时不引导继续降档(Experience initial,TrialDecision decision)
    {
        var first=Sample(0,30,initial);
        var second=Sample(1,14,Experience.Stutter);
        var result=TrialRecommendation.Evaluate(first,second,[]);
        Assert.Equal(decision,result.Decision);
        Assert.False(result.CanSuggest);
        Assert.Null(result.Next.BitrateMbps);
        Assert.Equal(NextTrial.RepeatComparison,result.Next.Step);
    }

    [Fact]
    public void 画面当前选区与刚保存的基准使用相同票数和排除项()
    {
        var first = Sample(0,30,Experience.Stutter);
        var second = Sample(1,14,Experience.Smooth);
        ExperimentSummary[] saved = [second,first,Sample(2,30,Experience.Stutter),Sample(3,14,Experience.Smooth)];
        var read=TrialRecommendation.Evaluate(first,second,saved);
        var ui=TrialRecommendation.Evaluate(first,second with { Id=Guid.NewGuid() },saved);
        Assert.Equal(0,read.Repeated);
        Assert.Equal(read,ui);
        var pinned=TrialRecommendation.Evaluate(first,second with { Id=Guid.NewGuid() },
            [second with { Pinned=true },..saved[1..]]);
        Assert.Equal(read,pinned);
        var duplicate=TrialRecommendation.Evaluate(first,second,[..saved,second with { Id=Guid.NewGuid() }]);
        Assert.Equal(1,duplicate.Repeated);
        Assert.True(duplicate.CanSuggest);
    }

    [Fact]
    public void 重叠断点和连接模式冲突不能显示成已控制单一设置()
    {
        var first=Sample(0,30,Experience.Stutter);
        var other=Sample(1,14,Experience.Smooth);
        var copies = new[] {
            other with { Id=first.Id },
            other with { First=first.First,Last=first.Last },
            other with { First=first.Last,Last=first.Last.AddSeconds(4) },
            other with { Session=first.Session },
            other with { LastSequence=12 },
            other with { Stream=StreamObservationTests.Observations(other) }
        };
        Assert.True(ExperimentComparison.Compare(first,other).Controlled);
        Assert.All(copies,s => Assert.False(ExperimentComparison.Compare(first,s).Controlled));
        var invalid=other with { First=other.Last };
        Assert.False(ExperimentComparison.Compare(first,invalid).Controlled);
    }

    [Fact]
    public void 两组匹配后不能忽略同条件未配对的相反体验或用低档掩盖混合反馈()
    {
        var a=Sample(0,30,Experience.Stutter);
        var b=Sample(1,14,Experience.Smooth);
        var c=Sample(2,30,Experience.Stutter);
        var d=Sample(3,14,Experience.Smooth);
        var unpaired=TrialRecommendation.Evaluate(a,b,[c,d,Sample(4,30,Experience.Smooth)]);
        Assert.Equal(TrialDecision.Conflicting,unpaired.Decision);
        Assert.Equal(1,unpaired.Unpaired);
        var mixed=TrialRecommendation.Evaluate(a,b,[c,d,Sample(4,14,Experience.Mixed)]);
        Assert.False(mixed.CanSuggest);
        Assert.Equal(1,mixed.Unusable);
        var lack=TrialRecommendation.Evaluate(b,a,[a,b]);
        Assert.False(lack.CanSuggest);
        Assert.Equal(NextTrial.RepeatComparison,lack.Next.Step);
        Assert.Null(lack.Next.BitrateMbps);
    }

    private static ExperimentSummary Sample(int slot,int rate,Experience feeling)
    {
        var labels = new ExperimentLabels(Endpoint.PhoneA,Endpoint.Desktop,ScreenCount.Dual,rate,
            RemoteCategory.Uu,LinkCategory.Wireless,Workload.GameAndVideo,feeling)
            { Settings=new(144,ProxyCondition.Disabled,new(2560,1440),LinkCategory.Wired,BackgroundLoad.Quiet) };
        var s = ExperimentComparisonTests.Create(labels);
        return s with { First=s.First.AddMinutes(slot),Last=s.Last.AddMinutes(slot) };
    }

    [Fact]
    public void 双向反例混合反馈与无改善均否决建议且时长不重复()
    {
        var a=Sample(0,30,Experience.Stutter);
        var b=Sample(1,14,Experience.Smooth);
        var c=Sample(2,30,Experience.Stutter);
        var d=Sample(3,14,Experience.Smooth);
        var yes=TrialRecommendation.Evaluate(a,b,[c,d]);
        Assert.Equal(TrialDecision.KeepCurrent,yes.Decision);
        Assert.Equal(16,yes.ComparedSeconds);
        Assert.Equal(2,yes.Pairs);
        Assert.Equal(TrialDecision.TryBaseline,TrialRecommendation.Evaluate(b,a,[d,c]).Decision);
        var contrary=TrialRecommendation.Evaluate(a,b,[c,d,Sample(4,30,Experience.Smooth),Sample(5,14,Experience.Stutter)]);
        Assert.Equal(2,contrary.PreferSecond);
        Assert.Equal(1,contrary.PreferFirst);
        Assert.Equal(TrialDecision.Conflicting,contrary.Decision);
        Assert.False(contrary.CanSuggest);
        var mixed=TrialRecommendation.Evaluate(a,b,[c,d,Sample(4,14,Experience.Mixed)]);
        Assert.Equal(TrialDecision.Conflicting,mixed.Decision);
        var tie=TrialRecommendation.Evaluate(a,Sample(1,14,Experience.Stutter),[c,Sample(3,14,Experience.Stutter)]);
        Assert.False(tie.CanSuggest);
        Assert.Equal(2,tie.Ties);
        Assert.Equal(TrialDecision.NoDifference,tie.Decision);
        var inconsistent=TrialRecommendation.Evaluate(a,b,[c,d,b with
            { Id=Guid.NewGuid(),Labels=b.Labels with { Feeling=Experience.Stutter } }]);
        Assert.False(inconsistent.CanSuggest);
        Assert.Equal(1,inconsistent.Repeated);
    }

    [Fact]
    public void 仅探针改善缺端时间不可信负载变化和多变量均不能推荐()
    {
        var a=Sample(0,30,Experience.Stutter);
        var b=Sample(1,14,Experience.Smooth);
        var c=Sample(2,30,Experience.Stutter);
        var d=Sample(3,14,Experience.Smooth);
        TrialRecommendation Check(ExperimentSummary value) => TrialRecommendation.Evaluate(a,value,[a,b,c,d]);
        var unknown=b with { Labels=b.Labels with { Feeling=Experience.Unknown },ProbeP95Ms=2,ProbeP50Ms=1 };
        Assert.False(Check(unknown).CanSuggest);
        Assert.False(Check(b with { Analysis=b.Analysis with { CalibratedSamples=0 } }).CanSuggest);
        Assert.False(Check(b with { Labels=b.Labels with { Controller=Endpoint.PhoneB } }).CanSuggest);
        Assert.False(Check(b with { Labels=b.Labels with { Settings=null,Load=Workload.Game } }).CanSuggest);
        Assert.False(Check(b with { Labels=b.Labels with { Settings=b.Labels.Settings! with { Background=BackgroundLoad.Uploading } } }).CanSuggest);
        Assert.False(Check(b with { CpuSamples=0 }).CanSuggest);
        Assert.False(Check(b with { Routes=2 }).CanSuggest);
        Assert.False(Check(b with { Gaps=1 }).CanSuggest);
        Assert.False(Check(b with { First=b.First.AddSeconds(-1) }).CanSuggest);
        Assert.Equal(TrialDecision.Overlap,Check(b with { First=a.First,Last=a.Last }).Decision);
        Assert.Equal(TrialDecision.Overlap,Check(b with { First=a.Last,Last=a.Last.AddSeconds(4) }).Decision);
        Assert.Equal(TrialDecision.Overlap,Check(b with { Session=a.Session }).Decision);
        Assert.Equal(TrialDecision.NotPictureSetting,Check(b with
            { Labels=a.Labels with { Remote=RemoteCategory.Other } }).Decision);
        Assert.False(TrialRecommendation.Evaluate(a,b,[c,d with { Analysis=d.Analysis with { CalibratedSamples=3 } }]).CanSuggest);
        Assert.False(TrialRecommendation.Evaluate(a,b,[c,d with { Labels=d.Labels with { BitrateMbps=8 } }]).CanSuggest);
        Assert.False(TrialRecommendation.Evaluate(a,b,[c,unknown]).CanSuggest);
    }

    [Fact]
    public void 帧率单独比较连接模式不一和混合画面反馈均保留不确定性()
    {
        var a=Sample(0,30,Experience.Stutter);
        var smooth=a.Labels with { Feeling=Experience.Smooth,Settings=a.Labels.Settings! with { TargetFps=90 } };
        var b=Sample(1,30,Experience.Smooth) with { Labels=smooth };
        var c=Sample(2,30,Experience.Stutter);
        var d=Sample(3,30,Experience.Smooth) with { Labels=smooth };
        var fps=TrialRecommendation.Evaluate(a,b,[d,c]);
        Assert.True(fps.CanSuggest);
        Assert.Equal("TargetFps",fps.Variable);
        static ExperimentSummary Note(ExperimentSummary row,StreamMode mode,StreamSymptom feeling)
        {
            var study=StreamObservationTests.Observations(row) with
                { Marks=[StreamObservationTests.Blur() with { Mode=mode,Symptom=feeling }] };
            return row with { Stream=study };
        }
        var direct=Note(a,StreamMode.Direct,StreamSymptom.Frozen);
        var relay=Note(b,StreamMode.Relay,StreamSymptom.Smooth);
        Assert.Equal(TrialDecision.UnmatchedLink,TrialRecommendation.Evaluate(direct,relay,[c,d]).Decision);
        Assert.False(TrialRecommendation.Evaluate(direct,b,[c,d]).CanSuggest);
        var mixed=b with { Stream=StreamObservationTests.Observations(b) };
        Assert.Equal(TrialDecision.UnmatchedLink,TrialRecommendation.Evaluate(a,mixed,[c,d]).Decision);
        Assert.False(TrialRecommendation.Evaluate(a,Note(b,StreamMode.Unknown,StreamSymptom.Frozen),[c,d]).CanSuggest);
        var incomplete=TrialRecommendation.Evaluate(a,b,[c,Note(d,StreamMode.Relay,StreamSymptom.Smooth)]);
        Assert.Equal(1,incomplete.Unusable);
        Assert.False(incomplete.CanSuggest);
    }

    [Fact]
    public void 不同顺序不改变结论且不把同会话重复序号算成新窗口()
    {
        var a=Sample(0,30,Experience.Stutter);
        var b=Sample(1,14,Experience.Smooth);
        var c=Sample(2,30,Experience.Stutter);
        var d=Sample(3,14,Experience.Smooth);
        var duplicate=c with { Id=Guid.NewGuid(),Pinned=true,Session=Guid.NewGuid() };
        var values = new[]{ a,b,c,d,duplicate,Sample(10,8,Experience.Smooth) };
        var result=TrialRecommendation.Evaluate(a,b,values);
        Assert.Equal(result,TrialRecommendation.Evaluate(a,b,values.Reverse()));
        Assert.Equal(1,result.Repeated);
        Assert.Equal(1,result.Different);
        Assert.Equal(16,result.ComparedSeconds);
        Assert.Equal(2,result.Pairs);
        Assert.False(TrialRecommendation.Evaluate(a,b,[c with { Session=a.Session },d]).CanSuggest);
        Assert.False(TrialRecommendation.Evaluate(a,b,[c with { First=a.First.AddSeconds(2),Last=a.Last.AddSeconds(2) },d]).CanSuggest);
        Assert.True(TrialRecommendation.Evaluate(a,b,[c with { Session=a.Session,FirstSequence=6,LastSequence=10 },d]).CanSuggest);
        Assert.False(TrialRecommendation.Evaluate(a,b,[c with { LastSequence=12 },d]).CanSuggest);
    }

    [Fact]
    public void 两组独立同向才有建议且首次不能凭上传峰值推荐()
    {
        var first = Sample(0,30,Experience.Stutter);
        var second = Sample(1,14,Experience.Smooth);
        var alone = TrialRecommendation.Evaluate(first,second,[first,second]);
        Assert.False(alone.CanSuggest);
        Assert.Equal(1,alone.PreferSecond);
        var repeat = TrialRecommendation.Evaluate(first,second,
            [first,second,Sample(2,30,Experience.Stutter),Sample(3,14,Experience.Smooth)]);
        Assert.Equal(2,repeat.PreferSecond);
        Assert.True(repeat.CanSuggest);
        Assert.Equal(0,repeat.PreferFirst);
    }

    [Fact]
    public void 同一片段反复保存置顶换编号和改写会话都不增加票数()
    {
        var first=Sample(0,30,Experience.Stutter);
        var second=Sample(1,14,Experience.Smooth);
        var value=TrialRecommendation.Evaluate(first,second,[first,second,
            first with { Id=Guid.NewGuid(),Session=Guid.NewGuid(),Pinned=true },
            second with { Id=Guid.NewGuid(),Pinned=true }]);
        Assert.Equal(1,value.PreferSecond);
        Assert.False(value.CanSuggest);
    }
}
