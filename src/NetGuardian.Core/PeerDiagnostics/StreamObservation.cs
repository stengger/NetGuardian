using System.Collections.Immutable;
using System.Globalization;

namespace NetGuardian.Core.PeerDiagnostics;

// 只接受用户看到的统计读数。这里的 loss 和帧耗时不用于解释公网探针或直连 RTT。
public sealed record StreamObservation(double? ActualMbps, double? ActualFps, double? LossPercent, double? FrameMs)
{
    private static bool Reading(double? value,double limit) => value is not { } n ||
        double.IsFinite(n) && n >= 0 && n <= limit && Math.Round(n,3) == n;

    public bool Valid => (ActualMbps != null || ActualFps != null || LossPercent != null || FrameMs != null) &&
        Reading(ActualMbps,1_000_000) && Reading(ActualFps,10_000) &&
        Reading(LossPercent,100) && Reading(FrameMs,3_600_000);

    // 两种语言均使用小数点。拒绝千分位、单位、科学计数法和会被四舍五入的输入。
    public static bool TryNumber(string text,out double? value)
    {
        value = null;
        if (text.Length == 0) return true;
        int dot = text.IndexOf('.');
        if (text.Length > 12 || dot == 0 || dot >= 0 && text.Length-dot-1 is not (>= 1 and <= 3) ||
            text.Any(c => !char.IsAsciiDigit(c) && c != '.') ||
            !double.TryParse(text,NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var n)) return false;
        value = n;
        return true;
    }

    public static bool TryOffset(string seconds,out int milliseconds)
    {
        milliseconds = 0;
        if (!TryNumber(seconds,out var value) || value is not (>= 0 and <= 3600)) return false;
        milliseconds = (int)Math.Round(value.Value*1000);
        return true;
    }
}

public enum StreamSide { Unknown, Controller, Host }
public enum StreamSymptom { Unknown, Frozen, Skipping, Blurry, Unnoticed, Smooth }
public enum StreamMode { Unknown, Direct, Relay }
public enum StreamSource { Unknown, Manual }

// 只存手记时点对应的本机上行档位和此前完整窗口的最高档。没有完整窗口则留空。
// 时间段不使用这份逐点对照。档位沿用上行分档，不能推算某个应用的码率。
public sealed record StreamUplink(int? AtBand,int? EarlierPeakBand,bool EarlierGaps)
{
    internal bool Valid => AtBand is null or >= 0 and <= 3 && EarlierPeakBand is null or >= 0 and <= 3;

    public static StreamUplink At(ExperimentSummary summary,JournalEntry[] rows,int offsetMs)
    {
        StreamSignals.CheckRows(summary,rows);
        if (offsetMs < 0 || offsetMs > StreamLog.Duration(summary)) throw new InvalidDataException();
        // 与界面选点和保存的峰值区间共用相对毫秒，避免一处仍在峰值、另一处已过峰值。
        int? at = null, previous = null;
        int matches = 0;
        bool gaps = false;
        int through = 0;
        foreach (var window in TrafficPeak.Windows(rows,summary.First,summary.Last,wholeWindow:true))
        {
            var from = StreamLog.RelativeMs(summary,window.From);
            var until = StreamLog.RelativeMs(summary,window.Until);
            if (from > offsetMs) continue;
            if (from != through && through < offsetMs) gaps = true;
            if (until > through) through = until;
            if (until <= offsetMs)
                previous = Math.Max(previous ?? 0,UplinkBreakdown.Band(window.Mbps)!.Value);
            else
            {
                matches++;
                at = UplinkBreakdown.Band(window.Mbps);
            }
        }
        return new(matches == 1 ? at : null,previous,gaps || through < offsetMs || matches > 1);
    }
}

// StartMs 相对本次选区的第一条本机记录。只记得一段时间时使用左闭右开区间。
public sealed record StreamMark(int StartMs,int? EndExclusiveMs,StreamSide Side,StreamSymptom Symptom,
    StreamMode Mode,StreamSource Source,StreamObservation? Actual,VideoSize? Resolution)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public StreamUplink? Uplink { get; init; }

    public bool Fits(int durationMs) => StartMs >= 0 && StartMs <= durationMs &&
        (EndExclusiveMs == null || EndExclusiveMs > StartMs && EndExclusiveMs <= durationMs) &&
        (Uplink == null || EndExclusiveMs == null && Uplink.Valid &&
            (StartMs > 0 || Uplink.EarlierPeakBand == null)) &&
        Side is StreamSide.Controller or StreamSide.Host && Enum.IsDefined(Symptom) && Enum.IsDefined(Mode) &&
        Source == StreamSource.Manual && Actual is not { Valid:false } && Resolution is not { Valid:false } &&
        (Symptom != StreamSymptom.Unknown || Mode != StreamMode.Unknown || Actual != null || Resolution != null);
}

// 只保留选区汇总，避免延长逐秒网卡和应用明细的寿命。峰值窗口来自独立网卡计数。
public sealed record StreamSignals(int ProcessReadings,double? ProcessPeakMbps,bool ProcessLimited,
    int ValidProbes,int Timeouts,int MissingProbes,double? AdapterPeakMbps,int? PeakFromMs,int? PeakUntilMs)
{
    internal bool Valid(int count,int durationMs) =>
        ProcessReadings >= 0 && ProcessReadings <= count &&
        (ProcessReadings == 0 ? ProcessPeakMbps == null : ProcessPeakMbps is >= 0 && double.IsFinite(ProcessPeakMbps.Value)) &&
        ValidProbes >= 0 && MissingProbes >= 0 && (long)ValidProbes + MissingProbes == count*2 &&
        Timeouts >= 0 && Timeouts <= ValidProbes &&
        (AdapterPeakMbps == null ? PeakFromMs == null && PeakUntilMs == null :
            AdapterPeakMbps >= 0 && double.IsFinite(AdapterPeakMbps.Value) &&
            PeakFromMs >= 0 && PeakUntilMs > PeakFromMs && PeakUntilMs <= durationMs);

    internal static void CheckRows(ExperimentSummary window,JournalEntry[] rows)
    {
        if (rows.Length != window.Count || rows.Length == 0 || rows.Any(r => r.Session != window.Session) ||
            rows[0].Frame.Local.At != window.First || rows[^1].Frame.Local.At != window.Last ||
            rows[0].Sequence != window.FirstSequence || rows[^1].Sequence != window.LastSequence)
            throw new InvalidDataException();
        for (int i=1;i<rows.Length;i++)
            if (rows[i].Sequence <= rows[i-1].Sequence || rows[i].Frame.Local.At <= rows[i-1].Frame.Local.At)
                throw new InvalidDataException();
    }

    public static StreamSignals From(DiagnosticTimeline line,JournalEntry[] rows)
    {
        var window = line.Summary;
        CheckRows(window,rows);
        var peak = TrafficPeak.Find(rows,window.First,window.Last,wholeWindow:true);
        int? from = null, until = null;
        if (peak != null && peak.From >= window.First && peak.Until <= window.Last)
        {
            from = StreamLog.RelativeMs(window,peak.From);
            until = StreamLog.RelativeMs(window,peak.Until);
        }
        return new(line.ProcessReadings,line.ProcessPeak,line.TrafficLimited,line.ValidProbes,line.TotalTimeouts,
            line.MissingProbes,from.HasValue ? peak!.Mbps : null,from,until);
    }
}

public sealed record StreamLog(Guid Session, DateTimeOffset First, DateTimeOffset Last,
    ImmutableArray<StreamMark> Marks, StreamSignals Signals)
{
    public const int Limit = 8;
    public static int RelativeMs(ExperimentSummary window,DateTimeOffset moment) =>
        checked((int)((moment-window.First).Ticks / TimeSpan.TicksPerMillisecond));
    public static int Duration(ExperimentSummary window) => RelativeMs(window,window.Last);

    public bool Fits(ExperimentSummary window)
    {
        if (Session == Guid.Empty || Session != window.Session || First != window.First || Last != window.Last ||
            Last < First || Last-First > TimeSpan.FromHours(1) || Marks.IsDefaultOrEmpty || Marks.Length > Limit)
            return false;
        var duration = Duration(window);
        if (Signals == null || !Signals.Valid(window.Count,duration)) return false;
        int maximum = UplinkBreakdown.Band(Signals.AdapterPeakMbps) ?? -1;
        return Marks.All(m => m != null && m.Fits(duration) &&
                (m.Uplink?.AtBand ?? -1) <= maximum && (m.Uplink?.EarlierPeakBand ?? -1) <= maximum) &&
            Marks.DistinctBy(m => m with { Uplink=null }).Count() == Marks.Length;
    }

    public bool CanAttach(ExperimentSummary window,DateTimeOffset now) => Fits(window) &&
        First > now.AddHours(-1) && Last <= now;

    public bool Equals(StreamLog? other) => other != null && Session == other.Session && First == other.First &&
        Last == other.Last && Signals == other.Signals && Marks.AsSpan().SequenceEqual(other.Marks.AsSpan());

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Session);
        hash.Add(First);
        hash.Add(Last);
        hash.Add(Signals);
        foreach (var entry in Marks.AsSpan()) hash.Add(entry);
        return hash.ToHashCode();
    }
}
