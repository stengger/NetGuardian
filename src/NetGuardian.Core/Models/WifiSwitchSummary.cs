namespace NetGuardian.Core.Models;

/// <summary>可见候选包括冷却与延后项。扫描异常时单列近期验证回退，不计入可见数。</summary>
public sealed record WifiSwitchSummary(
    bool Retry, string Scan, int Configured, int Visible, int Fallback, int Attempted,
    int Cooling, int Deferred, int Excluded, int Truncated, int OtherSkipped,
    string Reason, long ElapsedMs, long RemainingMs, string Details)
{
    public int Skipped => Cooling + Deferred + Excluded + Truncated + OtherSkipped;

    internal const string ChineseFormat = "{0}，{1}，配置 {2}，合格可见 {3}，近期回退 {4}，尝试 {5}，冷却 {6}，" +
        "上轮失败延后 {7}，不可见或未参与 {8}，预算或上限未试 {9}，其他跳过 {10}。{11}，耗时 {12} ms，剩余 {13} ms。{14}";

    public string Format(string template, string mode) => string.Format(template, mode, Scan, Configured, Visible,
        Fallback, Attempted, Cooling, Deferred, Excluded, Truncated, OtherSkipped, Reason, ElapsedMs, RemainingMs, Details);

    public override string ToString() => Format(ChineseFormat, Retry ? "备用续试" : "备用切换");
}
