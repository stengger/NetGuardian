namespace NetGuardian.Core.PeerDiagnostics;

public enum ProxyCondition { Unknown, Disabled, Enabled }
public enum BackgroundLoad { Unknown, Quiet, Uploading }

public sealed record VideoSize(int Width, int Height)
{
    public bool Valid => Width is >= 1 and <= 16384 && Height is >= 1 and <= 16384;
    public override string ToString() => $"{Width}×{Height}";
}

// Network 仍保留在旧标签中。只有新版的条件组存在时，它才明确指控制端网络。
public sealed record TrialSettings(int? TargetFps, ProxyCondition Proxy, VideoSize? Resolution,
    LinkCategory HostNetwork, BackgroundLoad Background)
{
    public int Schema { get; init; } = 1;
    public static int[] Presets() => [5,8,10,14,15,20,25,30,40,50,60,80,100];
    public bool Valid => Schema == 1 && TargetFps is null or >= 1 and <= 1000 &&
        Resolution is not { Valid:false } && Enum.IsDefined(Proxy) && Enum.IsDefined(HostNetwork) &&
        Enum.IsDefined(Background);
    public bool Complete => Valid && TargetFps.HasValue && Resolution != null &&
        Proxy != ProxyCondition.Unknown && HostNetwork != LinkCategory.Unknown && Background != BackgroundLoad.Unknown;
}

public sealed record WirelessCoverage(int Readings, int Changes, int Missing, int GatewayIssues)
{
    internal bool Valid(int count) => Readings >= 0 && Readings <= count && Changes >= 0 && Changes <= Readings &&
        Missing >= 0 && Missing <= count - Readings && GatewayIssues >= 0 && GatewayIssues <= count;

    public static WirelessCoverage? From(JournalEntry[] rows)
    {
        var wireless = rows.Where(r => r.Frame.Local.Exit == ExitKind.Wireless && r.SpeedTest == null).ToArray();
        if (wireless.Length == 0) return null;
        var fresh = wireless.Where(r => r.Wifi is { } w && w.Valid(r.AnchorMs) && w.ObservedMs >= r.AnchorMs)
            .DistinctBy(r => (r.Session,r.Frame.Local.Route,r.Wifi!.ObservedMs)).ToArray();
        return new(fresh.Length,fresh.Count(r => r.Wifi!.AccessPointChanged == true),
            wireless.Count(r => r.Wifi == null), wireless.Count(r => EvidenceAnalysis.Issue(r.Gateway) == true));
    }
}

public enum NextTrial
{
    CollectPeer, RestoreOtherSettings, MatchCoverage, CompleteLabels, CheckBackground,
    WiredControl, CheckLowerSetting, LowerBitrate, RepeatComparison, CollectContrast
}

public sealed record TrialGuide(NextTrial Step, int? BitrateMbps = null)
{
    internal static NextTrial? CheckConditions(ExperimentSummary sample)
    {
        var settings = sample.Labels.Settings;
        if (settings?.Background == BackgroundLoad.Uploading && sample.Analysis.HighWithIssue > 0)
            return NextTrial.CheckBackground;
        if (sample.Wireless is { GatewayIssues: > 0 } &&
            (sample.Labels.Network == LinkCategory.Wireless || settings?.HostNetwork == LinkCategory.Wireless))
            return NextTrial.WiredControl;
        return null;
    }

    // 只选一个可执行的下一步。候选值来自实际保存的同条件实验，绝不来自控件预设。
    public static TrialGuide Next(ExperimentSummary current, ExperimentSummary? baseline,
        IEnumerable<ExperimentSummary> saved)
    {
        var evidence = current.Analysis;
        if (evidence.UniquePeerSamples == 0 || baseline?.Analysis.UniquePeerSamples == 0 ||
            current.Labels.Controller == Endpoint.Unknown) return new(NextTrial.CollectPeer);
        var comparison = baseline == null ? null : ExperimentComparison.Compare(baseline,current);
        if (comparison?.Changed.Length > 1) return new(NextTrial.RestoreOtherSettings);
        if (comparison is { SameCoverage:false } or { BothCalibrated:false } ||
            evidence.CalibratedSamples != current.Count || current.Gaps != 0 || current.Routes != 1 ||
            evidence.ActiveTests != 0 || evidence.Matched == 0 || evidence.Unmatched > 1)
            return new(NextTrial.MatchCoverage);
        if (CheckConditions(current) is { } step) return new(step);
        if (!current.Labels.Specified || baseline is { Labels.Specified:false })
            return new(NextTrial.CompleteLabels);
        if (current.Labels.Feeling is Experience.Stutter or Experience.Mixed &&
            evidence is { HighWithIssue: > 0, HighWithReplies: > 0 })
        {
            var lower = saved.Where(s => s.Labels.BitrateMbps < current.Labels.BitrateMbps &&
                ExperimentComparison.Compare(s,current) is { Controlled:true, Changed:[nameof(ExperimentLabels.BitrateMbps)] })
                .Select(s => (int?)s.Labels.BitrateMbps).Max();
            return lower.HasValue ? new(NextTrial.LowerBitrate,lower) : new(NextTrial.CheckLowerSetting);
        }
        return new(comparison?.Controlled == true ? NextTrial.RepeatComparison : NextTrial.CollectContrast);
    }
}
