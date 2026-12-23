using NetGuardian.App.Presentation;
using NetGuardian.Core.Models;
using Xunit;

namespace NetGuardian.App.Tests;

public sealed class IncidentReplayTests
{
    private static ReplayFrame Frame(IncidentStepKind kind, params ConnectivityProbe[] probes) =>
        IncidentReplay.Analyze(new("1", DateTimeOffset.UnixEpoch, kind, "后台", "s", Evidence: probes), false);

    [Fact]
    public void 网关静默与部分失败不能推翻已经通过的公网复测()
    {
        var frame = Frame(IncidentStepKind.PublicVerified, new("Gateway ping", false), new("DNS a", false),
            new("DNS b", true), new("HTTPS a", true, 22), new("HTTPS b", false), new("HTTPS c", true, 28));
        Assert.Equal(ReplayTone.Healthy, frame.Tone);
        Assert.Equal(ReplayTone.Warning, frame.Nodes[2].Tone);
        Assert.Equal(ReplayTone.Healthy, frame.Nodes[3].Tone);
        Assert.Contains("2/3", frame.Nodes[4].Status);
        Assert.Contains("25 ms", frame.Nodes[4].Metric);
        Assert.Equal(ReplayTone.Unknown, frame.Nodes[0].Tone);
    }

    [Fact]
    public void 失败分层优先依据实测且不泄露探测详情()
    {
        var dns = Frame(IncidentStepKind.Failure, new("Gateway ping", false), new("DNS private", false, 21, "secret"));
        Assert.Contains("DNS", dns.Title);
        Assert.Equal(ReplayTone.Unknown, dns.Nodes[4].Tone);
        Assert.DoesNotContain("secret", string.Join(" ", dns.Nodes));
        Assert.Contains("IPv4", Frame(IncidentStepKind.Failure, new("IPv4", false), new("Default gateway", false)).Title);
        Assert.Contains("Wi-Fi", Frame(IncidentStepKind.Failure, new ConnectivityProbe("Wi-Fi connection", false)).Title);
        Assert.Equal(ReplayTone.Danger, Frame(IncidentStepKind.Failure, new("HTTPS a", true), new("HTTPS b", false)).Nodes[4].Tone);
        Assert.Equal(ReplayTone.Healthy, Frame(IncidentStepKind.PublicVerified, new ConnectivityProbe("HTTPS a", true)).Nodes[4].Tone);
    }

    [Theory]
    [InlineData(IncidentStepKind.Boundary)]
    [InlineData(IncidentStepKind.ActionResult)]
    [InlineData(IncidentStepKind.LegacyRestored)]
    [InlineData(IncidentStepKind.WifiAssociated)]
    [InlineData(IncidentStepKind.Inconclusive)]
    public void 没有公网证据不能推断恢复(IncidentStepKind kind)
    {
        var frame = Frame(kind);
        Assert.NotEqual(ReplayTone.Healthy, frame.Tone);
        Assert.Equal(ReplayTone.Unknown, frame.Nodes[4].Tone);
        if (kind == IncidentStepKind.WifiAssociated) Assert.Equal(ReplayTone.Healthy, frame.Nodes[0].Tone);
    }

    [Fact]
    public void 演练选择改变结果且不会向历史写入()
    {
        foreach (var scenario in Enum.GetValues<DrillScenario>())
        foreach (var action in Enum.GetValues<DrillAction>())
        {
            var steps = IncidentDrill.Build(scenario, action);
            Assert.Equal(IncidentStepKind.Failure, steps[0].Kind);
            Assert.All(steps, step => Assert.Null(step.RawLog));
            Assert.True(steps.Zip(steps.Skip(1)).All(pair => pair.First.At < pair.Second.At));
            var success = action == DrillAction.Switch ? scenario != DrillScenario.DualOutage :
                action == DrillAction.Flush ? scenario == DrillScenario.Dns : scenario == DrillScenario.Transient;
            Assert.Equal(success, steps[^1].Kind == IncidentStepKind.PublicVerified);
            Assert.Equal(success, IncidentReplay.Analyze(steps[^1], true).Tone == ReplayTone.Healthy);
        }
    }
}
