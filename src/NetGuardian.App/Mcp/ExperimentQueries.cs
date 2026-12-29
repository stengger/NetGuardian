using System;
using System.Linq;
using System.Threading;
using NetGuardian.App.Presentation;
using NetGuardian.Core.PeerDiagnostics;

namespace NetGuardian.App.Mcp;

internal static class ExperimentQueries
{
    public static McpReply Read(McpCall call, DiagnosticJournal journal, ExperimentStore store, CancellationToken token,
        TrafficJournal? traffic = null, bool english = false)
    {
        if (!call.ReadOnly || call.Name is not ("analyze_history" or "list_experiments" or "compare_experiments"))
            return McpReply.Fail("unknown_tool");
        token.ThrowIfCancellationRequested();
        var snapshot = journal.Snapshot();
        token.ThrowIfCancellationRequested();
        Guid Id(string field) => Guid.ParseExact(call.Arguments.GetProperty(field).GetString()!, "N");
        if (call.Name == "analyze_history")
        {
            var key = Id("id");
            var session = JournalSession.From(snapshot).FirstOrDefault(s => s.Id == key);
            if (session == null) return McpReply.Fail("session_unavailable");
            var offset = call.Number("startSeconds");
            var seconds = call.Number("seconds");
            if (offset < 0 || seconds is < 1 or > 3600 || (long)offset + seconds > int.MaxValue)
                return McpReply.Fail("invalid_range");
            var from = session.Started.AddSeconds(offset);
            var until = from.AddSeconds(seconds);
            var window = session.Rows.Where(r => r.Frame.Local.At >= from && r.Frame.Local.At < until).ToArray();
            if (window.Length == 0) return McpReply.Fail("no_samples");
            var line = PeerInsights.Timeline(window, 80, [], [], traffic);
            token.ThrowIfCancellationRequested();
            return new(new
            {
                startUtc = from, endExclusiveUtc = until, first = line.Summary.First, last = line.Summary.Last,
                line.Summary.Analysis, line.Summary.Gaps, line.ProcessReadings, line.TrafficLimited, snapshot.Damaged, snapshot.Limited,
                uplink = line.Uplink, processProtocol = line.ProcessProtocol, wireless = line.Summary.Wireless,
                report = PeerInsights.Report(line, false), limits = PeerReport.Limits
            });
        }
        var now = DateTimeOffset.UtcNow;
        var all = store.Read();
        token.ThrowIfCancellationRequested();
        object Describe(ExperimentSummary s) => new
        {
            id = s.Id.ToString("N"), s.First, s.Last, s.Expires, detailsAvailable = s.DetailsAvailable(snapshot.Rows, now),
            pinned = s.Pinned, ordinaryExpired = s.Expires <= now, detailStatus = s.DetailState(snapshot.Rows,now).ToString(),
            stream = s.Stream is not { } log ? null : new
            {
                origin = "firstLocalSample", signals = log.Signals,
                observations = log.Marks.OrderBy(m => m.StartMs).Select(m => new
                {
                    startMs = m.StartMs, endExclusiveMs = m.EndExclusiveMs,
                    precision = m.EndExclusiveMs.HasValue ? "range" : "point",
                    source = m.Source.ToString(), side = m.Side.ToString(), symptom = m.Symptom.ToString(),
                    mode = m.Mode.ToString(), actualMbps = m.Actual?.ActualMbps, actualFps = m.Actual?.ActualFps,
                    lossPercent = m.Actual?.LossPercent, frameMs = m.Actual?.FrameMs,
                    actualWidth = m.Resolution?.Width, actualHeight = m.Resolution?.Height,
                    localUpload = m.Uplink == null ? null : new
                    {
                        windowBandMbps = PeerStream.Band(m.Uplink.AtBand),
                        earlierPeakBandMbps = PeerStream.Band(m.Uplink.EarlierPeakBand), earlierGaps = m.Uplink.EarlierGaps
                    }
                }).ToArray()
            },
            trial = s.Labels.Settings is not { } settings ? null : new
            {
                targetFps = settings.TargetFps, targetWidth = settings.Resolution?.Width, targetHeight = settings.Resolution?.Height,
                controllerNetwork = s.Labels.Network.ToString(), hostNetwork = settings.HostNetwork.ToString(),
                proxySetting = settings.Proxy.ToString(), backgroundUpload = settings.Background.ToString()
            },
            controller = s.Labels.Controller.ToString(), host = s.Labels.Host.ToString(), screens = s.Labels.Screens.ToString(),
            remote = s.Labels.Remote.ToString(), network = s.Labels.Network.ToString(), load = s.Labels.Load.ToString(),
            feeling = s.Labels.Feeling.ToString(), bitrateMbps = s.Labels.BitrateMbps == 0 ? (int?)null : s.Labels.BitrateMbps
        };
        if (call.Name == "list_experiments")
            return (call.Pages ?? new JournalPages()).Experiments(call.Number("offset"), all, Describe, token);
        var a = Id("first");
        var b = Id("second");
        if (a == b || all.FirstOrDefault(s => s.Id == a) is not { } first ||
            all.FirstOrDefault(s => s.Id == b) is not { } second) return McpReply.Fail("experiment_unavailable");
        object Metrics(ExperimentSummary s) => new
        {
            labels = Describe(s), s.Count, s.Gaps, s.Analysis, s.Wireless, s.MeanUpMbps, s.MeanDownMbps,
            s.ProbeP50Ms, s.ProbeP95Ms, s.Replies, s.MeanCpu, s.CpuSamples, s.MeanGpu, s.GpuSamples
        };
        var advice = PeerTrialAdvice.Describe(first,second,all,english);
        var evidence = advice.Evidence;
        token.ThrowIfCancellationRequested();
        return new(new { first = Metrics(first), second = Metrics(second), comparison = ExperimentComparison.Compare(first, second),
            recommendation = new
            {
                decision = evidence.Decision.ToString(), evidence.CanSuggest, evidence.Variable,
                evidence.Pairs, evidence.PreferFirst, evidence.PreferSecond, evidence.Ties, evidence.ComparedSeconds,
                evidence.Repeated, evidence.Different, evidence.Unusable, evidence.Unpaired, summary=advice.Summary
            },
            next = new
            {
                step = advice.Step, advice.BitrateMbps, text = advice.Action,
                preferred = evidence.Decision switch
                {
                    TrialDecision.TryBaseline => "first", TrialDecision.KeepCurrent => "second", _ => null
                }
            },
            report = PeerInsights.Comparison(first,second,advice,english),
            limits = english
                ? "User labels. Missing peers, uncertain timing, unequal coverage or multiple changes allow descriptive comparison only. A single change does not establish cause."
                : "标签来自用户。缺端、对时不可信、覆盖不一致或多变量变化只能描述差异。单变量对照也不能确定原因。" });
    }
}
