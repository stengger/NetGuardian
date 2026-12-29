using System;
using System.IO;

using System.Collections.Generic;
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
                    { TrafficLimited = data.Limited || data.Damaged || data.Lost,
                        ProcessProtocol = ProcessProtocol.From(rows,data) };
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException
                or System.Security.SecurityException or ArgumentException)
            {
                return DiagnosticTimeline.Build(rows, columns, marks, events) with { TrafficLimited = true };
            }
        }
        return DiagnosticTimeline.Build(rows, columns, marks, events);
    }

    public static string Report(DiagnosticTimeline line, bool english) =>
        Overview(line,english) + "\n\n" + Bands(line,english);

    public static string Overview(DiagnosticTimeline line, bool english, bool includeNext = true)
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
            : T("保持同一画面和两端设置，分别标记流畅与卡顿，再核对同档反例。",
                "Keep the same scene and settings. Mark smooth and stuttering intervals and check the same upload band.");
        var overview = string.Join("\n",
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
            T($"缺少的数据   无法配准 {a.Unmatched} 组，另排除测速 {a.ActiveTests} 条。对端独立读数 {a.UniquePeerSamples} 条，其中对时可用 {a.CalibratedSamples} 条。网络探针未采集串流丢帧。",
                $"Coverage   {a.Unmatched} unmatched, {a.ActiveTests} test samples excluded. {a.UniquePeerSamples} unique peer readings, {a.CalibratedSamples} calibrated. Network probes do not measure dropped stream frames."),
            traffic,
            T($"判断   10 Mbps 是筛选门槛。两次探测均与同一网卡区间重叠才配准。超时、不可达或响应至少 100 ms 计为异常。仅邻近 1 秒的高上传 {a.HighNearIssue} 组。时间重叠不能确认卡顿原因。",
                $"Limits   10 Mbps is a filter. Both probes must overlap the same adapter interval. Anomalies include timeout, unreachable or at least 100 ms. Nearby-only high upload within 1 s appeared in {a.HighNearIssue} groups. Timing alone cannot identify a cause."));
        return includeNext ? overview+"\n"+T("下一次   ", "Next test   ")+next : overview;
    }

    public static string Next(TrialGuide guide, bool english)
    {
        string T(string zh, string en) => english ? en : zh;
        return guide.Step switch
        {
            NextTrial.CollectPeer => T("先补齐控制端和被控端记录，保持同一画面与设置。",
                "Record both the controller and host first, with the same scene and settings."),
            NextTrial.RestoreOtherSettings => T("恢复其余条件，再只改变一项设置。", "Restore the other conditions and change just one setting."),
            NextTrial.MatchCoverage => T("按相同时长重新采集两端连续、已对时且没有测速的记录。",
                "Repeat with aligned clocks, matching durations, continuous coverage and no speed test."),
            NextTrial.CompleteLabels => T("补齐两端网络、目标画质、代理、负载和体感，未核实的条件保留未知。",
                "Record both networks, video targets, proxy, load and experience. Leave unverified fields unknown."),
            NextTrial.CheckBackground => T("同一画面下只对照有、无已确认的后台上传，保持画质不变。",
                "Compare with and without the confirmed background upload. Keep the scene and quality fixed."),
            NextTrial.WiredControl => T("无线出口的网关也有异常。条件允许时，仅将该端换成有线做对照。",
                "The gateway also had issues on Wi-Fi. If possible, compare with only that end on Ethernet."),
            NextTrial.CheckLowerSetting => T("高上传时也有正常反例。先核实远控软件是否有更低的可选档位，保持目标帧率。",
                "There are normal high-upload samples too. Check for an available lower bitrate at the same target FPS."),
            NextTrial.LowerBitrate => T($"高上传时也有正常反例。仅把码率改为已记录的 {guide.BitrateMbps} Mbps 做对照，保持帧率和其余条件。",
                $"Normal high-upload cases also exist. Compare the recorded {guide.BitrateMbps} Mbps setting, keeping FPS and all other conditions fixed."),
            NextTrial.RepeatComparison => T("用互不重叠的新时段重复这一组单变量对照，并记录体感。",
                "Repeat this one-variable comparison in new, non-overlapping windows and record your experience."),
            _ => T("保持设置不变，分别标记流畅和卡顿时段。", "Keep settings fixed and mark smooth and stuttering intervals.")
        };
    }

    public static string Conditions(ExperimentLabels labels, bool english)
    {
        string T(string zh,string en) => english ? en : zh;
        string Pick(int value, string zh, string en) => T(zh,en).Split('|')[value];
        string Device(Endpoint device) => Pick((int)device,"未知|台式机|笔记本|手机 A|手机 B|平板","Unknown|Desktop|Laptop|Phone A|Phone B|Tablet");
        string Link(LinkCategory link) => Pick((int)link,"未知|有线|无线|移动网络","Unknown|Wired|Wi-Fi|Cellular");
        var settings = labels.Settings;
        var quality = labels.BitrateMbps == 0 ? "—" : labels.BitrateMbps + " Mbps";
        var path = settings == null ? T($"旧版网络 {Link(labels.Network)} · 新条件未知",$"Legacy network {Link(labels.Network)} · New conditions unknown")
            : $"{Device(labels.Controller)} ({Link(labels.Network)}) → {Device(labels.Host)} ({Link(settings.HostNetwork)})";
        if (settings == null) path = $"{Device(labels.Controller)} → {Device(labels.Host)} · " + path;
        else
        {
            var fps = settings.TargetFps is { } value ? $"{value} fps" : "—";
            quality += $" / {fps} / {settings.Resolution?.ToString() ?? "—"}";
            path += " · " + Pick((int)settings.Proxy,"代理未知|代理关|代理开","Proxy unknown|Proxy off|Proxy on") +
                " · " + Pick((int)settings.Background,"后台上传未知|无明显后台上传|有后台上传",
                    "Background upload unknown|No significant background upload|Background upload");
        }
        return string.Join(" · ",path, Pick((int)labels.Remote,"未知|UU|无界趣联|其他","Unknown|UU|Wujie|Other"),
            Pick((int)labels.Screens,"未知|单屏|双屏","Unknown|Single|Dual"), T("目标 ","Target ") + quality,
            Pick((int)labels.Load,"未知|游戏|视频|桌面|游戏和视频","Unknown|Game|Video|Desktop|Game + video"),
            Pick((int)labels.Feeling,"体感未知|流畅|卡顿|时好时坏","Experience unknown|Smooth|Stutter|Mixed"));
    }

    public static string Comparison(ExperimentSummary a, ExperimentSummary b, ExperimentSummary[] saved, bool english) =>
        Comparison(a,b,PeerTrialAdvice.Describe(a,b,saved,english),english);

    public static string Comparison(ExperimentSummary a, ExperimentSummary b, PeerTrialAdvice advice, bool english)
    {
        string T(string zh,string en) => english ? en : zh;
        var result = ExperimentComparison.Compare(a, b);
        static string N(double? value, string unit) => value is { } n ? n.ToString("0.#") + unit : "—";
        string Show(ExperimentSummary s) =>
            $"P95 {N(s.ProbeP95Ms, " ms")}   ·   ↑ {N(s.MeanUpMbps, " Mbps")}   ↓ {N(s.MeanDownMbps, " Mbps")}   ·   " +
            T("整机 CPU ", "System CPU ") + N(s.MeanCpu, "%") + "   " + T("应用 GPU ", "App GPU ") + N(s.MeanGpu, "%") +
            "   ·   " + T("异常 ", "Issues ") + (s.Analysis.IssueRate?.ToString("P1") ?? "—") +
            T($" · 高上传伴异常 / 正常 {s.Analysis.HighWithIssue} / {s.Analysis.HighWithReplies}",
              $" · High upload, issues / normal {s.Analysis.HighWithIssue} / {s.Analysis.HighWithReplies}");
        return (result.Controlled ?
            T("单变量对照，差异不能确认因果。", "Single change. Differences do not establish causation.") :
            T("仅描述差异。请核对标签、时长、对端覆盖和对时。", "Descriptive only. Check labels, duration, peer coverage and clock.")) +
            "\n" + T("基准   ", "Baseline   ") + Conditions(a.Labels,english) + "\n" + Show(a) +
            "\n" + PeerStream.Describe(a,english) +
            "\n" + T("当前   ", "Current   ") + Conditions(b.Labels,english) + "\n" + Show(b) +
            "\n" + PeerStream.Describe(b,english) +
            "\n" + advice.Summary + "\n" + T("下一次   ", "Next test   ") + advice.Action;
    }

    public static string Bands(DiagnosticTimeline line,bool english)
    {
        if (line.Uplink is not { } stats) return "";
        string T(string zh,string en) => english ? en : zh;
        var text = new List<string>();
        void Show(UploadBand[] bands,string title)
        {
            text.Add(title);
            for (int i=0; i<bands.Length; i++)
            {
                var b = bands[i];
                var rate = PeerStream.Band(i) + " Mbps";
                if (b.Groups == 0)
                {
                    text.Add(rate + (b.Failed == 0 ? T("   无可配准组","   No matched groups")
                        : T($"   无有效组 · 失败 {b.Failed}",$"   No valid groups · Failures {b.Failed}")));
                    continue;
                }
                text.Add(T($"{rate}   双超时 {b.BothTimeout}/{b.Groups} · 单目标异常 {b.SingleIssue} · 其他双异常 {b.OtherIssues} · 正常反例 {b.Normal} · 另有失败 {b.Failed}",
                    $"{rate}   Both timed out {b.BothTimeout}/{b.Groups} · One abnormal {b.SingleIssue} · Other dual issues {b.OtherIssues} · Normal counterexamples {b.Normal} · Other failures {b.Failed}"));
                text.Add(T($"    有效计数 {b.DurationMs/1000m:0.###} 秒 · 网关正常 {b.GatewayReply} / 慢 {b.GatewaySlow} / 未应答或不可达 {b.GatewayNoReply} / 未知 {b.GatewayUnknown}",
                    $"    Covered {b.DurationMs/1000m:0.###} s · Gateway normal {b.GatewayReply} / slow {b.GatewaySlow} / timeout or unreachable {b.GatewayNoReply} / unknown {b.GatewayUnknown}"));
            }
        }
        Show(stats.Regular,T($"常规上行分档 · 无对应窗口 {stats.NoRegularWindow} 组，排除测速 {stats.ExcludedTests} 条",
            $"Regular upload bands · Unmatched {stats.NoRegularWindow}, speed tests excluded {stats.ExcludedTests}"));
        text.Add(T("分母是有两项有效公网结果的探测组数。档位只用于对照，不能推算带宽上限。",
            "Denominators count groups with two valid public outcomes. Bands do not estimate link capacity."));
        text.Add("");
        Show(stats.Waiting,T("探测等待期 · 补充统计，不与上面相加","Waiting for probes · Separate counts, do not add to regular groups"));
        text.Add(T($"缺测 {stats.WaitMissing} · 不足 100 ms {stats.WaitTooShort} · 端点偏差超过 25 ms {stats.WaitMisaligned}。短响应与长超时的窗口不同，不能直接比较。",
            $"Missing {stats.WaitMissing} · Under 100 ms {stats.WaitTooShort} · Timing off by over 25 ms {stats.WaitMisaligned}. Short replies and long timeouts have different windows."));
        text.Add("");
        string Ms(double? n) => n is double value ? $"{value:0.#} ms" : "—";
        void Target(string label,TargetProfile p) => text.Add(T(
            $"{label}   回复 {p.Replies} · 中位数 {Ms(p.P50Ms)} / P95 {Ms(p.P95Ms)} · 超时 {p.Timeouts} · 不可达 {p.Unreachable} · 其他状态 {p.OtherStatus} · 调用失败 {p.Failed} · 未发出 {p.NotSent} · 未知 {p.Unknown}",
            $"{label}   Replies {p.Replies} · Median {Ms(p.P50Ms)} / P95 {Ms(p.P95Ms)} · Timeouts {p.Timeouts} · Unreachable {p.Unreachable} · Other {p.OtherStatus} · Failed {p.Failed} · Not sent {p.NotSent} · Unknown {p.Unknown}"));
        Target(T("网关","Gateway"),stats.Gateway);
        Target(T("公网 A","Public A"),stats.PublicA);
        Target(T("公网 B","Public B"),stats.PublicB);
        if (line.Summary.Wireless is { } wifi)
            text.Add(T($"Wi-Fi · 独立读取 {wifi.Readings} 次，接入点变化 {wifi.Changes} 次，缺测 {wifi.Missing} 条，网关异常 {wifi.GatewayIssues} 组。排除测速和重复缓存，重试计数待核。",
                $"Wi-Fi · {wifi.Readings} fresh readings, {wifi.Changes} access point changes, {wifi.Missing} missing samples, {wifi.GatewayIssues} gateway issues. Speed tests and repeated readings excluded. Retries unverified."));
        var protocol = stats.Protocol;
        var tcp = protocol.TcpSegments?.ToString() ?? "—";
        var udp = protocol.UdpDatagrams?.ToString() ?? "—";
        text.Add(T($"整机接口 · {protocol.Windows} 个窗口，{protocol.DurationMs/1000m:0.###} 秒。TCP 发送 {tcp} 段，UDP 发送 {udp} 个数据报。只计有效字段，不能换算字节占比。",
            $"All interfaces · {protocol.Windows} windows, {protocol.DurationMs/1000m:0.###} s. Sent {tcp} TCP segments, {udp} UDP datagrams. Available fields only, not byte shares."));
        if (line.ProcessProtocol is { } process)
        {
            string share = process.TcpPercent is double p ? $"{p:0.#}%" : "—";
            text.Add(T($"进程明细 {process.Seconds} 秒 · TCP 发 {process.TcpSent:N0} B，UDP 发 {process.UdpSent:N0} B。该层 TCP 占比 {share}，包含回环。",
                $"Process details {process.Seconds} s · TCP sent {process.TcpSent:N0} B, UDP sent {process.UdpSent:N0} B. TCP share here {share}, including loopback."));
        }
        return string.Join("\n",text);
    }
}
