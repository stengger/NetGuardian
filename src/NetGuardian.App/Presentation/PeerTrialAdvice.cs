using System.Globalization;
using NetGuardian.Core.PeerDiagnostics;

namespace NetGuardian.App.Presentation;

internal sealed record PeerTrialAdvice(TrialRecommendation Evidence,string Summary,string Action,string Step,int? BitrateMbps)
{
    internal static PeerTrialAdvice Describe(ExperimentSummary baseline,ExperimentSummary current,
        ExperimentSummary[] saved,bool english)
    {
        var result = TrialRecommendation.Evaluate(baseline,current,saved);
        string T(string zh,string en) => english ? en : zh;
        string Setting(ExperimentLabels labels) => result.Variable switch
        {
            nameof(ExperimentLabels.BitrateMbps) => $"{labels.BitrateMbps} Mbps",
            nameof(TrialSettings.TargetFps) => $"{labels.Settings!.TargetFps} fps",
            nameof(TrialSettings.Resolution) => labels.Settings!.Resolution!.ToString(),
            nameof(ExperimentLabels.Screens) => labels.Screens == ScreenCount.Single ? T("单屏","one screen") : T("双屏","two screens"),
            _ => ""
        };
        var reason = result.Decision switch
        {
            TrialDecision.Overlap => T("两段记录重叠或采样序号重复，不能独立计票。","The windows or sample sequences overlap. They do not count as independent trials."),
            TrialDecision.Incomplete => T("缺少同条件、同覆盖的单变量对照。","A matched one-variable comparison is missing."),
            TrialDecision.NotPictureSetting => T("本次变化不属于画质、帧率或屏幕数，暂不建议具体设置。","The change is outside video settings and screen count."),
            TrialDecision.UnmatchedLink => T("手记的远控连接模式不一致、发生变化或只记录了一侧。","Reported link modes differ, changed, or are missing on one side."),
            TrialDecision.Conflicting => T("有相反、混合或相互矛盾的反馈，暂不建议参数。","Opposing, mixed or conflicting feedback prevents a setting recommendation."),
            TrialDecision.NoDifference => T("两档存在相同体感，尚不能选出更合适的参数。","Some pairs felt the same. No setting is preferred."),
            TrialDecision.TooFew => T("还没有两组方向一致的独立对照。","Fewer than two independent pairs agree."),
            TrialDecision.CheckConditions => T("两档的体感有差异，但同时存在其他异常。先做下面的对照，暂不推荐参数。",
                "The settings felt different, but other issues occurred too. Run the next check before choosing a setting."),
            _ => T("同条件对照至少两组同向，未见相反反馈。仅供试用，不代表统计显著或设备上限。",
                   "At least two independent pairs agree with no contrary feedback. A trial suggestion only, not a significance test or a device limit.")
        };
        var seconds = result.ComparedSeconds.ToString("0.###",CultureInfo.InvariantCulture);
        var support = T(
            $"独立对照 {result.Pairs} 组，选区有效跨度合计 {seconds} 秒。基准更流畅 {result.PreferFirst} 组，当前更流畅 {result.PreferSecond} 组，体感相同 {result.Ties} 组。",
            $"Independent pairs {result.Pairs}, combined window span {seconds} s. Smoother baseline {result.PreferFirst}, smoother current {result.PreferSecond}, same experience {result.Ties}.");
        var exclusions = T(
            $"未纳入的记录   重复或重叠 {result.Repeated}，条件不同 {result.Different}，反馈或覆盖不足 {result.Unusable}，未配对 {result.Unpaired}。",
            $"Excluded windows   Repeated or overlapping {result.Repeated}, different conditions {result.Different}, insufficient feedback or coverage {result.Unusable}, unpaired {result.Unpaired}.");
        var description = result.Pairs == 0 && result.Decision is TrialDecision.Incomplete or TrialDecision.Overlap
            or TrialDecision.UnmatchedLink or TrialDecision.NotPictureSetting ? reason : support+"\n"+exclusions+"\n"+reason;
        if (!result.CanSuggest)
        {
            var action = result.Decision == TrialDecision.UnmatchedLink
                ? T("保持同一连接模式，两次都记录实际模式。","Keep the remote link mode fixed and record it in both runs.")
                : PeerInsights.Next(result.Next,english);
            return new(result,description,action,result.Next.Step.ToString(),null);
        }
        bool revert = result.Decision == TrialDecision.TryBaseline;
        var target = revert ? baseline.Labels : current.Labels;
        var old = revert ? current.Labels : baseline.Labels;
        var trial = revert
            ? T($"只把 {Setting(old)} 改回基准的 {Setting(target)} 试用，其余条件不变。若变差可恢复 {Setting(old)}。",
                $"Try the baseline setting {Setting(target)} instead of {Setting(old)}, holding everything else fixed. Return to {Setting(old)} if worse.")
            : T($"当前 {Setting(target)} 的体感更流畅，可先保留。若变差可恢复基准 {Setting(old)}。",
                $"The current {Setting(target)} felt smoother. Keep it for now. Revert to {Setting(old)} if worse.");
        return new(result,description,trial,result.Decision.ToString(),
            result.Variable == nameof(ExperimentLabels.BitrateMbps) ? target.BitrateMbps : null);
    }
}
