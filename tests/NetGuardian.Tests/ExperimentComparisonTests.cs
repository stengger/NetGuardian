using System.Text.Json;
using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.Tests;

public sealed class ExperimentComparisonTests
{
    private static readonly ExperimentLabels Labels = new(Endpoint.PhoneA, Endpoint.Desktop, ScreenCount.Single,
        20, RemoteCategory.Uu, LinkCategory.Wireless, Workload.Game, Experience.Smooth)
        { Settings=new(144,ProxyCondition.Enabled,new(2560,1440),LinkCategory.Wired,BackgroundLoad.Quiet) };

    internal static ExperimentSummary Create(ExperimentLabels labels, int length = 5, bool paired = true)
    {
        var key = Guid.NewGuid();
        var rows = Enumerable.Range(0, length).Select(i =>
        {
            var row = EvidenceAnalysisTests.Row(i, 18_625_000, i == 2);
            return row with
            {
                Session = key,
                Frame = new(row.Frame.Local with { Cpu = 33 }, !paired ? null :
                    new(new(row.Frame.Local.At), 10, null, null, true, LinkMode.Direct)),
                Observation = paired ? new(new(1.5, 2, 2), null) : null
            };
        }).ToArray();
        return ExperimentSummary.From(rows, labels);
    }

    [Fact]
    public void 体感是结果且单改屏数不能被解释成因果()
    {
        var baseline = Create(Labels);
        var overlapping = Create(Labels with { Screens = ScreenCount.Dual, Feeling = Experience.Stutter });
        Assert.False(ExperimentComparison.Compare(baseline,overlapping).Controlled);
        var other = overlapping with { First=overlapping.First.AddMinutes(1),Last=overlapping.Last.AddMinutes(1) };
        var compare = ExperimentComparison.Compare(baseline, other);
        Assert.True(compare.Controlled);
        Assert.Equal(["Screens"], compare.Changed);
        Assert.Equal(12, baseline.ProbeP95Ms);
        Assert.Equal(149, baseline.MeanUpMbps);
        Assert.Equal(33, baseline.MeanCpu);
        Assert.Null(baseline.MeanGpu);
        Assert.Equal(1, baseline.Analysis.HighWithIssue);
        Assert.Equal(Experience.Smooth, baseline.Labels.Feeling);
    }

    [Fact]
    public void 同时换手机和软件或缺端时只作描述()
    {
        var first = Create(Labels);
        var second = Create(Labels with { Controller = Endpoint.PhoneB, Remote = RemoteCategory.Other });
        var result = ExperimentComparison.Compare(first, second);
        Assert.False(result.Controlled);
        Assert.Equal(["Controller", "Remote"], result.Changed);
        Assert.False(ExperimentComparison.Compare(first, Create(Labels with { Screens = ScreenCount.Dual }, paired: false)).Controlled);
        Assert.False(ExperimentComparison.Compare(first, Create(Labels with { Screens = ScreenCount.Dual }, 6)).Controlled);
        Assert.False(ExperimentComparison.Compare(first, first).Controlled);
        Assert.False(ExperimentComparison.Compare(first, Create(Labels with { BitrateMbps = 0 })).Controlled);
    }

    [Fact]
    public void 保存的匿名基准能跨重开查到且不会使原始明细续期()
    {
        var dir = Directory.CreateTempSubdirectory("ng-experiments-");
        try
        {
            var baseline = Create(Labels);
            var now = baseline.Last.AddMinutes(2);
            var store = new ExperimentStore(dir.FullName, () => now);
            store.Save(baseline);
            store.Save(baseline);
            var reopened = new ExperimentStore(dir.FullName, () => now);
            var only = Assert.Single(reopened.Read());
            Assert.Equal(baseline, only);
            var raw = File.ReadAllText(Assert.Single(dir.GetFiles()).FullName);
            Assert.DoesNotContain("Frame", raw);
            Assert.DoesNotContain("Pid", raw);
            now = now.AddHours(2);
            Assert.Single(reopened.Read());
            Assert.False(baseline.DetailsAvailable([], now));
            now = now.AddDays(7);
            Assert.Empty(reopened.Read());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void 未知版本和非法类别不能污染基准()
    {
        var dir = Directory.CreateTempSubdirectory("ng-experiment-invalid-");
        try
        {
            var value = Create(Labels);
            var store = new ExperimentStore(dir.FullName, () => value.Last.AddMinutes(2));
            Assert.Throws<InvalidDataException>(() => store.Save(value with { Labels = Labels with { Remote = (RemoteCategory)999 } }));
            store.Save(value);
            var path = Assert.Single(dir.GetFiles()).FullName;
            File.WriteAllText(path, "{\"Schema\":800,\"Rows\":[]}");
            Assert.Throws<InvalidDataException>(() => store.Read());
            Assert.Throws<InvalidDataException>(() => store.Save(value));
            Assert.Contains("800", File.ReadAllText(path));
        }
        finally { dir.Delete(true); }
    }
}
