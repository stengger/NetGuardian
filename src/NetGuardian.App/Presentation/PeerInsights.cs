using System;
using System.IO;
using NetGuardian.Core.PeerDiagnostics;

namespace NetGuardian.App.Presentation;

internal static class PeerInsights
{
    internal static DiagnosticTimeline Timeline(JournalEntry[] rows, int columns, DateTimeOffset[] marks,
        DateTimeOffset[] events, TrafficJournal? traffic)
    {
        if (traffic != null && rows.Length > 0)
        {
            try
            {
                var data = traffic.Read(rows[0].Session);
                return DiagnosticTimeline.Build(rows, columns, marks, events, data.Align(rows)) with
                    { TrafficLimited = data.Limited || data.Damaged || data.Lost };
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException
                or System.Security.SecurityException or ArgumentException)
            {
                return DiagnosticTimeline.Build(rows, columns, marks, events) with { TrafficLimited = true };
            }
        }
        return DiagnosticTimeline.Build(rows, columns, marks, events);
    }

    public static string Report(DiagnosticTimeline line, bool english)
    {
        string T(string chinese, string en) => english ? en : chinese;
        string Rate(double? value) => value.HasValue ? $"{value.Value:F1} Mbps" : "—";
        var summary = line.Summary;
        var a = summary.Analysis;
        var time = $"{summary.First.ToLocalTime():yyyy-MM-dd HH:mm:ss} – {summary.Last.ToLocalTime():HH:mm:ss}";
        var probes = line.ValidProbes == 0 ? T("无有效探测", "No valid probes") : $"{line.TotalTimeouts} / {line.ValidProbes}";
        var traffic = line.ProcessReadings == 0
            ? T("本段无进程流量明细，不能推断此前的应用占用。", "No process traffic readings in this interval.")
            : T($"进程发送合计   {line.ProcessReadings} / {summary.Count} 条样本对应的整秒有记录，峰值 {Rate(line.ProcessPeak)}。含回环和可能的代理转发，无法确定物理出口。",
                $"All processes   {line.ProcessReadings} / {summary.Count} samples have process totals for that second. Peak sent {Rate(line.ProcessPeak)}. Includes loopback and possible forwarding. Interface unknown.");
        if (line.TrafficLimited) traffic += T(" 部分明细无效或受限。", " Some readings are unavailable.");
        var next = a.UniquePeerSamples == 0
            ? T("保持设备和画面设置不变，两端同时采样，再各标记一次流畅与卡顿时段。",
                "Keep devices and video settings fixed. Sample both ends and mark smooth and stuttering intervals.")
            : T("保持两端设备、网络和应用不变，只降低一个码率档位，再比较等长时段。",
                "Keep devices, network and app fixed. Lower only the bitrate by one step and compare equal windows.");
        return string.Join("\n",
            T($"本机记录   {time}   ·   {summary.Count} 条   ·   {summary.Gaps} 处缺口",
                $"Local history   {time}   ·   Samples {summary.Count}   ·   Gaps {summary.Gaps}"),
            T($"观察   网卡平均上传 {Rate(summary.MeanUpMbps)}，下载 {Rate(summary.MeanDownMbps)}。公网 Ping 回复 P95 {summary.ProbeP95Ms?.ToString() ?? "—"} ms。",
                $"Observed   Adapter mean upload {Rate(summary.MeanUpMbps)}, download {Rate(summary.MeanDownMbps)}. Public Ping reply P95 {summary.ProbeP95Ms?.ToString() ?? "—"} ms."),
            T($"全段   公网超时 / 有效探测 {probes}，缺测或失败 {line.MissingProbes} 次。含测速时段。",
                $"Full range   Public timeouts / valid probes {probes}, missing or failed {line.MissingProbes}. Includes speed tests."),
            T($"证据   可配准 {a.Matched} 组。高上传伴异常 {a.HighWithIssue} 组，其他上传伴异常 {a.OtherWithIssue} 组。异常时最高上传 {Rate(a.IssuePeakMbps)}。",
                $"Evidence   {a.Matched} matched groups. Anomalies with high upload {a.HighWithIssue}, other upload {a.OtherWithIssue}. Peak during anomalies {Rate(a.IssuePeakMbps)}."),
            T($"反例   高上传且两个公网响应均低于 100 ms 有 {a.HighWithReplies} 组，最高上传 {Rate(a.CounterexamplePeakMbps)}。",
                $"Counterexamples   Both public replies under 100 ms during high upload in {a.HighWithReplies} case(s). Peak {Rate(a.CounterexamplePeakMbps)}."),
            T($"缺少的数据   无法配准 {a.Unmatched} 组，另排除测速 {a.ActiveTests} 条。对端独立读数 {a.UniquePeerSamples} 条，其中对时可用 {a.CalibratedSamples} 条。未采集远控串流丢帧。",
                $"Coverage   {a.Unmatched} unmatched, {a.ActiveTests} test samples excluded. {a.UniquePeerSamples} unique peer readings, {a.CalibratedSamples} calibrated. Stream frame loss was not measured."),
            traffic,
            T($"判断   10 Mbps 是筛选门槛。两次探测均与同一网卡区间重叠才配准。超时、不可达或响应至少 100 ms 计为异常。仅邻近 1 秒的高上传 {a.HighNearIssue} 组。时间重叠不能确认卡顿原因。",
                $"Limits   10 Mbps is a filter. Both probes must overlap the same adapter interval. Anomalies include timeout, unreachable or at least 100 ms. Nearby-only high upload within 1 s appeared in {a.HighNearIssue} groups. Timing alone cannot identify a cause."),
            T("下一次   ", "Next test   ") + next);
    }
}
