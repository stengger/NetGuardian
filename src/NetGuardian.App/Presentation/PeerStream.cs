using System;
using System.Globalization;
using System.Linq;
using NetGuardian.Core.PeerDiagnostics;

namespace NetGuardian.App.Presentation;

// 这里的时间是用户在本机回放里选的时点或范围，不推算另一端的时钟。
internal static class PeerStream
{
    internal static string[] Sides(bool en) => en ? ["Choose side","Controller","Host"] : ["选择一端","控制端","被控端"];
    internal static string[] Symptoms(bool en) => en
        ? ["Unknown","Frozen","Frame skips","Blurry","Didn't notice","Smooth"]
        : ["未知","冻结","跳帧","变糊","未留意","流畅"];
    internal static string[] Modes(bool en) => en ? ["Unknown","Direct","Relay"] : ["未知","直连","中继"];
    internal static string? Band(int? value) => value switch
    {
        0 => "<15", 1 => "15–<40", 2 => "40–<75", 3 => "≥75", _ => null
    };

    internal static string Seconds(int ms) => (ms/1000d).ToString("0.###",CultureInfo.InvariantCulture);
    private static string Rate(double? value,string unit) => value is { } n
        ? n.ToString("0.###",CultureInfo.InvariantCulture)+unit : "—";

    internal static string When(StreamMark item,bool en) => item.EndExclusiveMs is { } end
        ? (en ? "Range " : "时段 ")+$"[{Seconds(item.StartMs)}, {Seconds(end)}) s"
        : $"+{Seconds(item.StartMs)} s";

    internal static string Entry(StreamMark item,bool en)
    {
        var actual = item.Actual;
        var data = actual == null && item.Resolution == null ? (en ? "No readings" : "未填读数")
            : $"{Rate(actual?.ActualMbps," Mbps")} / {Rate(actual?.ActualFps," fps")} / " +
                $"loss {Rate(actual?.LossPercent,"%")} / " + (en ? "Frame " : "帧耗时 ") +
                $"{Rate(actual?.FrameMs," ms")} / {item.Resolution?.ToString() ?? "—"}";
        return string.Join(" · ",When(item,en),Sides(en)[(int)item.Side],Symptoms(en)[(int)item.Symptom],
            (en ? "Link " : "连接 ")+Modes(en)[(int)item.Mode],data);
    }

    public static string Describe(ExperimentSummary summary,bool en)
    {
        string T(string zh,string english) => en ? english : zh;
        if (summary.Stream is not { } log) return T("串流实际值   未记录。","Stream readings   None recorded.");
        var signals = log.Signals;
        var adapter = signals.PeakFromMs is { } from && signals.PeakUntilMs is { } end
            ? Rate(signals.AdapterPeakMbps," Mbps")+$" [{Seconds(from)}, {Seconds(end)}) s" : "—";
        var process = Rate(signals.ProcessPeakMbps," Mbps")+$" ({signals.ProcessReadings}/{summary.Count})" +
            (signals.ProcessLimited ? T("，覆盖受限",", partial") : "");
        var entries = log.Marks.OrderBy(m => m.StartMs).Select(m =>
        {
            var entry = Entry(m,en);
            if (m.EndExclusiveMs != null)
                return entry + T(" · 仅时段，不能定位到某秒"," · Range only, no exact second");
            if (m.Uplink is { } uplink)
            {
                string Show(int? value) => Band(value) is { } band ? band+" Mbps" : T("缺测","unavailable");
                entry += T($" · 本机对应窗口上传 {Show(uplink.AtBand)}，此前完整窗口最高档 {Show(uplink.EarlierPeakBand)}",
                    $" · Local adapter {Show(uplink.AtBand)}, highest earlier complete band {Show(uplink.EarlierPeakBand)}");
                if (uplink.EarlierGaps) entry += T("（覆盖有缺口）"," (coverage gaps)");
            }
            if (signals.PeakUntilMs <= m.StartMs)
                return entry + T(" · 网卡峰值窗在前"," · Adapter peak was earlier");
            if (signals.PeakFromMs > m.StartMs)
                return entry + T(" · 网卡峰值窗在后"," · Adapter peak was later");
            return entry;
        });
        var limits = signals.ProcessReadings == 0
            ? T("，无可用进程明细",", no process detail")
            : T("，含可能的转发",", possibly forwarded");
        var probes = signals.ValidProbes == 0 ? T("无有效探测","No valid probes") : $"{signals.Timeouts}/{signals.ValidProbes}";
        return string.Join("\n",T("手动串流观察 · 本机选区起点 ","Manual stream notes · Local window starts ") +
                log.First.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff",CultureInfo.InvariantCulture),
            string.Join("\n",entries),
            T($"本机网卡上传峰值 {adapter}（排除测速）。全段进程发送峰值 {process}{limits}。公网超时 / 有效探测 {probes}，缺测 {signals.MissingProbes}。",
              $"Local adapter peak {adapter} (speed tests excluded). Process send peak {process}{limits}. Public timeouts / valid {probes}, missing {signals.MissingProbes}."),
            T("用户所见 loss 与探针未应答分别统计。帧耗时不代表网络延迟。上传变化不能确认降码率或掉帧，先后顺序不能证明原因。",
              "Reported loss is separate from probe timeouts. Frame time is not network latency. Upload changes cannot confirm a bitrate cut or skipped frames. Timing alone cannot establish cause."));
    }
}
