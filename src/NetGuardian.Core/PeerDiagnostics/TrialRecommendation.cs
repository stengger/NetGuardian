using static NetGuardian.Core.PeerDiagnostics.ExperimentComparison;

namespace NetGuardian.Core.PeerDiagnostics;

public enum TrialDecision
{
    Incomplete, Overlap, UnmatchedLink, NotPictureSetting, TooFew, Conflicting, NoDifference,
    CheckConditions, TryBaseline, KeepCurrent
}

// 每份摘要最多参与一次比较。重复保存、置顶或切换采集编号都不能使重叠窗口变得独立。
public sealed record TrialRecommendation(TrialDecision Decision,string? Variable,
    int PreferFirst,int PreferSecond,int Ties,int Repeated,int Different,int Unusable,int Unpaired,
    double ComparedSeconds,TrialGuide Next)
{
    public bool CanSuggest => Decision is TrialDecision.TryBaseline or TrialDecision.KeepCurrent;
    public int Pairs => PreferFirst+PreferSecond+Ties;

    private static bool SameSetup(ExperimentLabels a,ExperimentLabels b) =>
        a with { Feeling=Experience.Unknown } == b with { Feeling=Experience.Unknown };

    private static bool Ambiguous(ExperimentSummary item) => item.Labels.Feeling == Experience.Mixed ||
        item.Labels.Feeling == Experience.Smooth && item.Stream != null &&
        item.Stream.Marks.Any(m => m.Symptom is StreamSymptom.Frozen or StreamSymptom.Skipping or StreamSymptom.Blurry);

    public static TrialRecommendation Evaluate(ExperimentSummary first,ExperimentSummary second,
        IEnumerable<ExperimentSummary> saved)
    {
        var comparison = ExperimentComparison.Compare(first,second);
        var variable = comparison.Changed is [var name] ? name : null;
        var history = saved.ToArray();
        // 界面重绘时为本段生成的是临时编号。仅当其余内容完全相同时，复用已保存的同一份摘要。
        ExperimentSummary Identify(ExperimentSummary item)
        {
            if (history.Any(s => s.Id == item.Id)) return item;
            return history.FirstOrDefault(s => (s with { Id=item.Id,Pinned=item.Pinned }) == item) ?? item;
        }
        var source = new[] { Identify(first),Identify(second) }.Concat(history).DistinctBy(s => s.Id).ToArray();
        var guide = TrialGuide.Next(second,first,source);
        // 对照结论只取决于独立试验和体感，不能凭高上传就建议继续降档。
        if (guide.Step is NextTrial.LowerBitrate or NextTrial.CheckLowerSetting)
            guide = new(comparison.Controlled ? NextTrial.RepeatComparison : NextTrial.CollectContrast);
        TrialRecommendation Skip(TrialDecision decision,TrialGuide fallback) =>
            new(decision,variable,0,0,0,0,0,2,0,0,fallback);

        if (guide.Step == NextTrial.CollectPeer) return Skip(TrialDecision.Incomplete,guide);
        if (first.Id == second.Id || Intersects(first,second))
            return Skip(TrialDecision.Overlap,new(NextTrial.RepeatComparison));
        if (!comparison.SameCoverage || !comparison.BothCalibrated ||
            !first.Labels.Specified || !second.Labels.Specified || variable == null)
            return Skip(TrialDecision.Incomplete,guide);
        var mode = ObservedMode(first);
        if (!mode.HasValue || mode != ObservedMode(second))
            return Skip(TrialDecision.UnmatchedLink,new(NextTrial.RestoreOtherSettings));
        if (!comparison.Controlled) return Skip(TrialDecision.Incomplete,guide);
        if (variable is not (nameof(ExperimentLabels.BitrateMbps) or nameof(TrialSettings.TargetFps)
            or nameof(TrialSettings.Resolution) or nameof(ExperimentLabels.Screens)))
            return Skip(TrialDecision.NotPictureSetting,guide);

        var independent = new List<ExperimentSummary>();
        int repeated=0, different=0, unusable=0;
        bool conflicting = false;
        // 先按窗口终点去重，选择过程与置顶次序、是否流畅无关。
        foreach (var item in source.OrderBy(s => s.Last).ThenBy(s => s.First).ThenBy(s => s.Id))
        {
            bool isFirst = SameSetup(item.Labels,first.Labels);
            if (!isFirst && !SameSetup(item.Labels,second.Labels)) { different++; continue; }
            var other = isFirst ? second : first;
            var match = ExperimentComparison.Compare(item,other);
            if (!item.Labels.Specified || !match.SameCoverage || !match.BothCalibrated ||
                ObservedMode(item) != mode) { unusable++; continue; }
            if (Ambiguous(item)) { conflicting=true; unusable++; continue; }
            var duplicates = independent.Where(s => Intersects(s,item)).ToArray();
            if (duplicates.Length != 0)
            {
                if (duplicates.Any(s => s.Labels != item.Labels)) conflicting = true;
                repeated++;
                continue;
            }
            independent.Add(item);
        }

        var left = independent.Where(s => SameSetup(s.Labels,first.Labels)).ToArray();
        var right = independent.Where(s => SameSetup(s.Labels,second.Labels)).ToList();
        if (left.Select(s => s.Labels.Feeling).Distinct().Count()>1 ||
            right.Select(s => s.Labels.Feeling).Distinct().Count()>1) conflicting = true;
        int preferFirst=0, preferSecond=0, ties=0;
        double seconds=0;
        NextTrial? check = null;
        foreach (var a in left)
        {
            // 按时间先后配对，不从所有交叉组合中挑选有利结果。
            var b = right.FirstOrDefault(s => ExperimentComparison.Compare(a,s).Controlled);
            if (b == null) continue;
            right.Remove(b);
            // 已有可复现的差异时，仍须先核对同组中已知的后台上传和无线网关异常。
            foreach (var step in new[] { TrialGuide.CheckConditions(a),TrialGuide.CheckConditions(b) })
                if (check == null || step == NextTrial.CheckBackground) check = step;
            seconds += (a.Last-a.First).TotalSeconds+(b.Last-b.First).TotalSeconds;
            if (a.Labels.Feeling == b.Labels.Feeling) ties++;
            else if (a.Labels.Feeling == Experience.Smooth) preferFirst++;
            else preferSecond++;
        }
        int pairs = preferFirst+preferSecond+ties;
        var decision = conflicting || preferFirst>0 && preferSecond>0 ? TrialDecision.Conflicting :
            ties>0 ? TrialDecision.NoDifference :
            preferFirst>=2 ? TrialDecision.TryBaseline : preferSecond>=2 ? TrialDecision.KeepCurrent : TrialDecision.TooFew;
        if (check.HasValue)
        {
            guide = new(check.Value);
            if (decision is TrialDecision.TryBaseline or TrialDecision.KeepCurrent)
                decision = TrialDecision.CheckConditions;
        }
        return new(decision,variable,preferFirst,preferSecond,ties,repeated,different,unusable,
            independent.Count-2*pairs,Math.Round(seconds,3),guide);
    }
}
