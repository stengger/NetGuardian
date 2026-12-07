using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Models;
using NetGuardian.Core.Optimization;

namespace NetGuardian.App.Presentation;

internal static class OptimizationChartPresenter
{
    internal const string CurrentBrush = "StatusInfoBrush";
    internal const string BaselineBrush = "StatusDangerBrush";
    internal const string TargetBrush = "StatusHealthyBrush";
    internal const string OtherBrush = "TextFillColorSecondaryBrush";
    internal const string GridBrush = "ChartTrackBrush";
    private static readonly int[] Channels24 = Enumerable.Range(1, 13).ToArray();
    private static readonly int[] Channels5 = [36, 40, 44, 48, 52, 56, 60, 64, 149, 153, 157, 161, 165];

    internal sealed record SpectrumInterval(double Left, double PeakLeft, double PeakRight, double Right);
    internal sealed record LatencySeries(IReadOnlyList<IReadOnlyList<BurstPingSample>> Segments, IReadOnlyList<BurstPingSample> Losses,
        BurstPingSample? Peak);
    internal sealed record LatencyChart(int SampleCount, double MaximumMs, LatencySeries Baseline, LatencySeries Current);
    internal sealed record RoamingMarker(double X, RoamingTransitionKind Kind);
    internal sealed record RoamingChart(IReadOnlyList<IReadOnlyList<Point>> Segments, IReadOnlyList<RoamingMarker> Markers,
        double DurationSeconds, double MinimumDbm, double MaximumDbm);
    internal sealed record ComparisonChange(string Text, string Brush);

    private static (int Start, int End, double Offset)[] BandSegments(string band) => band == "2.4 GHz"
        ? [(1, 13, 0)] : [(36, 64, 0), (149, 165, 38)];

    internal static IReadOnlyList<SpectrumInterval> SpectrumIntervals(string band, int first, int last)
    {
        var is24 = band == "2.4 GHz";
        const double edge = 2;
        var shoulder = is24 ? 0.85 : 1;
        var total = is24 ? 16d : 58d;
        var intervals = new List<SpectrumInterval>();
        foreach (var (start, end, offset) in BandSegments(band))
        {
            var left = Math.Max(first - edge, start - edge);
            var right = Math.Min(last + edge, end + edge);
            if (left >= right) continue;
            double X(double channel) => (channel - start + edge + offset) / total;
            intervals.Add(new(X(left), X(Math.Clamp(first - shoulder, left, right)),
                X(Math.Clamp(last + shoulder, left, right)), X(right)));
        }
        return intervals;
    }

    internal static LatencyChart BuildLatency(IReadOnlyList<BurstPingSample>? baseline, IReadOnlyList<BurstPingSample>? current)
    {
        var before = BuildSeries(baseline);
        var after = BuildSeries(current);
        var peak = Math.Max(before.Peak?.RttMs ?? 0, after.Peak?.RttMs ?? 0);
        var padded = Math.Max(10, peak * 1.1);
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(padded)));
        var maximum = padded <= magnitude ? magnitude
            : padded <= 2 * magnitude ? 2 * magnitude : padded <= 5 * magnitude ? 5 * magnitude : 10 * magnitude;
        var count = Math.Max(baseline?.Select(sample => sample.Sequence).DefaultIfEmpty().Max() ?? 0,
            current?.Select(sample => sample.Sequence).DefaultIfEmpty().Max() ?? 0);
        return new(count, maximum, before, after);
    }

    private static LatencySeries BuildSeries(IReadOnlyList<BurstPingSample>? samples)
    {
        var segments = new List<IReadOnlyList<BurstPingSample>>();
        var losses = new List<BurstPingSample>();
        var segment = new List<BurstPingSample>();
        BurstPingSample? peak = null;
        foreach (var sample in (samples ?? []).OrderBy(sample => sample.Sequence))
        {
            if (sample.RttMs is double value && double.IsFinite(value) && value >= 0)
            {
                if (segment.Count == 0) segments.Add(segment);
                segment.Add(sample);
                if (peak is null || value > peak.RttMs) peak = sample;
            }
            else
            {
                losses.Add(sample);
                if (segment.Count > 0) segment = [];
            }
        }
        return new(segments, losses, peak);
    }

    internal static RoamingChart BuildRoaming(RoamingStabilitySummary? summary)
    {
        if (summary is null) return new([], [], 0, 0, 0);
        var samples = summary.Samples.OrderBy(sample => sample.Elapsed).ToArray();
        var duration = Math.Max(1, Math.Max(summary.ObservedDuration.TotalSeconds,
            Math.Max(samples.LastOrDefault()?.Elapsed.TotalSeconds ?? 0,
                summary.Events.Select(item => item.Elapsed.TotalSeconds).DefaultIfEmpty().Max())));
        double X(TimeSpan elapsed) => Math.Clamp(elapsed.TotalSeconds / duration, 0, 1);
        var signals = samples.Where(sample => sample is { Connected: true, RssiDbm: not null })
            .Select(sample => (double)sample.RssiDbm!.Value).ToArray();
        var markers = summary.Events.Where(item => item.Kind is RoamingTransitionKind.BssidSwitch
            or RoamingTransitionKind.BandSwitch or RoamingTransitionKind.Disconnected)
            .OrderBy(item => item.Elapsed).Select(item => new RoamingMarker(X(item.Elapsed), item.Kind)).ToArray();
        if (signals.Length == 0) return new([], markers, duration, 0, 0);

        var minimum = Math.Floor((signals.Min() - 1) / 5) * 5;
        var maximum = Math.Ceiling((signals.Max() + 1) / 5) * 5;
        var segments = new List<IReadOnlyList<Point>>();
        List<Point>? segment = null;
        foreach (var sample in samples)
        {
            if (!sample.Connected || sample.RssiDbm is not int rssi)
            {
                segment = null;
                continue;
            }
            if (segment is null)
            {
                segment = [];
                segments.Add(segment);
            }
            segment.Add(new(X(sample.Elapsed), (maximum - rssi) / (maximum - minimum)));
        }
        return new(segments, markers, duration, minimum, maximum);
    }

    internal static void DrawRoaming(Canvas canvas, RoamingChart chart, Localizer localizer)
    {
        canvas.Children.Clear();
        if ((chart.Segments.Count == 0 && chart.Markers.Count == 0) || !TryGetPlot(canvas, out var plot)) return;
        double X(double fraction) => plot.Left + fraction * plot.Width;
        if (chart.Segments.Count > 0)
        {
            DrawGridLine(canvas, plot, plot.Top, Value(chart.MaximumDbm, " dBm"));
            DrawGridLine(canvas, plot, plot.Bottom, Value(chart.MinimumDbm, " dBm"));
        }
        var seconds = localizer.T("OptimizationRoamingSeconds");
        DrawLabel(canvas, string.Format(seconds, 0), OtherBrush, plot.Left, plot.Bottom + 6, center: true);
        DrawLabel(canvas, string.Format(seconds, chart.DurationSeconds), OtherBrush, plot.Right, plot.Bottom + 6, center: true);

        foreach (var marker in chart.Markers)
        {
            var (brush, offset) = marker.Kind switch
            {
                RoamingTransitionKind.Disconnected => (BaselineBrush, 0),
                RoamingTransitionKind.BandSwitch => ("StatusWarningBrush", 8),
                _ => (TargetBrush, 16)
            };
            var x = X(marker.X);
            var hint = localizer.T("OptimizationRoamingEvent" + marker.Kind);
            DrawPolyline(canvas, [new(x, plot.Top), new(x, plot.Bottom)], brush, 2, 1, hint, [3, 3]);
            DrawMarker(canvas, x, plot.Top + offset - 5, brush, 7).ToolTip = hint;
        }
        foreach (var segment in chart.Segments)
        {
            var points = segment.Select(point => new Point(X(point.X), plot.Top + point.Y * plot.Height)).ToArray();
            if (points.Length == 1) DrawMarker(canvas, points[0].X, points[0].Y, CurrentBrush, 5);
            else DrawPolyline(canvas, points, CurrentBrush, 2, 1);
        }
    }

    internal static ComparisonChange FormatChange(MetricDelta metric, Localizer localizer)
    {
        if (metric.Change is not double change) return new("—", OtherBrush);
        if (change == 0) return new(localizer.T("OptimizationUnchanged"), OtherBrush);
        var higherIsBetter = metric.Metric is OptimizationMetric.RssiDbm or OptimizationMetric.ReceiveRateMbps or OptimizationMetric.TransmitRateMbps;
        var improved = (change > 0) == higherIsBetter;
        var amount = metric.PercentChange is double percent ? $"{Math.Abs(percent):0.0}%"
            : Value(Math.Abs(change), metric.Metric == OptimizationMetric.PacketLossPercent
                ? (localizer.Language == "en-US" ? " pp" : " 个百分点") : Unit(metric.Metric));
        var direction = change > 0 ? "↑" : "↓";
        return new($"{direction} {amount} · {localizer.T(improved ? "OptimizationImproved" : "OptimizationWorse")}",
            improved ? TargetBrush : BaselineBrush);
    }

    internal static string Unit(OptimizationMetric metric) => metric switch
    {
        OptimizationMetric.PacketLossPercent => "%",
        OptimizationMetric.RssiDbm => " dBm",
        OptimizationMetric.ReceiveRateMbps or OptimizationMetric.TransmitRateMbps => " Mbps",
        OptimizationMetric.StrongInterfererCount => "",
        _ => " ms"
    };

    internal static string Value(double? value, string unit = "") =>
        value is double number ? number.ToString("0.##", CultureInfo.CurrentCulture) + unit : "—";

    internal static void DrawSpectrum(Canvas canvas, SpectrumAnalysisResult? result, string band, Localizer localizer)
    {
        canvas.Children.Clear();
        if (!TryGetPlot(canvas, out var plot)) return;
        double Y(int dbm) => plot.Bottom - (Math.Clamp(dbm, -95, -30) + 95) / 65d * plot.Height;
        foreach (var tick in new[] { -95, -80, -65, -50, -30 })
            DrawGridLine(canvas, plot, Y(tick), tick == -30 ? "-30 dBm" : tick.ToString(CultureInfo.InvariantCulture));

        var is24 = band == "2.4 GHz";
        var total = is24 ? 16d : 58d;
        foreach (var (start, end, offset) in BandSegments(band))
        {
            foreach (var channel in (is24 ? Channels24 : Channels5).Where(channel => channel >= start && channel <= end))
            {
                var x = plot.Left + (channel - start + offset + 2) / total * plot.Width;
                DrawLabel(canvas, channel.ToString(CultureInfo.InvariantCulture), OtherBrush, x, plot.Bottom + 5, center: true);
            }
        }
        if (!is24) DrawLabel(canvas, "∕∕", OtherBrush, plot.Left + plot.Width * 36 / 58, plot.Bottom + 4, center: true);
        if (result is null) return;

        int Priority(WifiBssEntry entry) => entry.IsCurrentConnection ? 2 : result.StrongInterferers.Contains(entry) ? 1 : 0;
        var entries = result.Entries.Where(entry => entry.Band == band &&
            SpectrumIntervals(band, entry.CoveredChannelStart, entry.CoveredChannelEnd).Count > 0)
            .OrderBy(entry => Priority(entry)).ThenBy(entry => entry.RssiDbm).ToArray();
        if (entries.Length == 0) return;

        var analysis = is24 ? result.TwoPointFourGhz : result.FiveGhz;
        if (analysis.Recommendation is { } recommendation && analysis.Channels.FirstOrDefault(channel =>
            channel.PrimaryChannel == recommendation.PrimaryChannel && channel.ChannelWidthMhz == recommendation.ChannelWidthMhz) is { } block)
        {
            foreach (var interval in SpectrumIntervals(band, block.CoveredChannelStart, block.CoveredChannelEnd))
            {
                var left = plot.Left + interval.Left * plot.Width;
                var width = (interval.Right - interval.Left) * plot.Width;
                var frame = new Rectangle { Width = width, Height = plot.Height, StrokeThickness = 1.5, StrokeDashArray = [5, 3] };
                frame.SetResourceReference(Shape.StrokeProperty, TargetBrush);
                Add(canvas, frame, left, plot.Top);
                DrawLabel(canvas, string.Format(localizer.T("OptimizationTargetLabel"), recommendation.PrimaryChannel,
                    recommendation.ChannelWidthMhz), TargetBrush, left + 4, 0,
                    recommendation.Reason.InLanguage(localizer.Language == "en-US"));
            }
        }

        var labels = new List<Rect>();
        foreach (var entry in entries) DrawAccessPoint(entry, label: false);
        foreach (var entry in entries.Where(entry => Priority(entry) > 0).Reverse()) DrawAccessPoint(entry, label: true);

        void DrawAccessPoint(WifiBssEntry entry, bool label)
        {
            var priority = Priority(entry);
            var brush = priority == 2 ? CurrentBrush : priority == 1 ? BaselineBrush : OtherBrush;
            var intervals = SpectrumIntervals(band, entry.CoveredChannelStart, entry.CoveredChannelEnd);
            var y = Y(entry.RssiDbm);
            if (label)
            {
                var role = localizer.T(priority == 2 ? "OptimizationSpectrumCurrent" : "OptimizationSpectrumStrong");
                var caption = string.Format(localizer.T("OptimizationApLabel"), role, entry.PrimaryChannel, entry.ChannelWidthMhz, entry.RssiDbm);
                DrawLabel(canvas, caption, brush, plot.Left + intervals[0].PeakLeft * plot.Width, Math.Max(plot.Top + 2, y - 17),
                    entry.Ssid, labels: labels);
                return;
            }
            foreach (var interval in intervals.Concat(entry.SecondaryCenterChannel is int center
                ? SpectrumIntervals(band, center - 6, center + 6) : []))
            {
                Point[] points = [new(plot.Left + interval.Left * plot.Width, plot.Bottom),
                    new(plot.Left + interval.PeakLeft * plot.Width, y), new(plot.Left + interval.PeakRight * plot.Width, y),
                    new(plot.Left + interval.Right * plot.Width, plot.Bottom)];
                DrawPolygon(canvas, points, brush, priority == 0 ? 0.055 : 0.16, entry.Ssid);
                DrawPolyline(canvas, points, brush, priority == 0 ? 0.7 : 2, priority == 0 ? 0.32 : 1, entry.Ssid);
            }
        }
    }

    internal static void DrawLatency(Canvas canvas, LatencyChart chart, bool isComparison, Localizer localizer)
    {
        canvas.Children.Clear();
        if (!TryGetPlot(canvas, out var plot)) return;
        double X(BurstPingSample sample) => plot.Left + (chart.SampleCount <= 1 ? 0.5 : (sample.Sequence - 1d) / (chart.SampleCount - 1)) * plot.Width;
        double Y(double value) => plot.Bottom - value / chart.MaximumMs * plot.Height;
        foreach (var tick in new[] { 0d, chart.MaximumMs / 2, chart.MaximumMs })
            DrawGridLine(canvas, plot, Y(tick), Value(tick, " ms"));
        DrawPolyline(canvas, [new(plot.Left, Y(5)), new(plot.Right, Y(5))], OtherBrush, 1, 0.75, dash: [5, 3]);
        DrawLabel(canvas, localizer.T("OptimizationSampleAxis"), OtherBrush, plot.Left + plot.Width / 2,
            plot.Bottom + 6, center: true);
        if (chart.SampleCount == 0) return;
        DrawLabel(canvas, "1", OtherBrush, plot.Left, plot.Bottom + 6, center: true);
        if (chart.SampleCount > 1)
            DrawLabel(canvas, chart.SampleCount.ToString(CultureInfo.InvariantCulture), OtherBrush, plot.Right, plot.Bottom + 6, center: true);
        var peakLabels = new List<Rect>();
        DrawSeries(chart.Baseline, BaselineBrush, "OptimizationBefore", isBaseline: true);
        DrawSeries(chart.Current, CurrentBrush, isComparison ? "OptimizationAfter" : "OptimizationCurrent", isBaseline: false);

        void DrawSeries(LatencySeries series, string brush, string seriesKey, bool isBaseline)
        {
            foreach (var segment in series.Segments)
            {
                var points = segment.Select(sample => new Point(X(sample), Y(sample.RttMs!.Value))).ToArray();
                if (points.Length == 1) DrawMarker(canvas, points[0].X, points[0].Y, brush, 5);
                else
                {
                    if (!isComparison)
                        DrawPolygon(canvas, [new(points[0].X, plot.Bottom), .. points, new(points[^1].X, plot.Bottom)], brush, 0.16);
                    DrawPolyline(canvas, points, brush, 2, 1, dash: isBaseline ? [4, 2] : null);
                }
            }
            foreach (var loss in series.Losses)
            {
                var x = X(loss);
                var y = plot.Bottom - (isBaseline ? 13 : 5);
                var marker = DrawMarker(canvas, x, y, brush, 6);
                marker.ToolTip = $"{localizer.T(seriesKey)} · #{loss.Sequence} · {localizer.T("OptimizationGatewayLoss")}";
            }
            if (series.Peak is { RttMs: double peak } sample)
            {
                DrawMarker(canvas, X(sample), Y(peak), brush, 6);
                DrawLabel(canvas, string.Format(localizer.T("OptimizationPeak"), localizer.T(seriesKey), Value(peak, " ms")),
                    brush, X(sample) + 6, Math.Max(0, Y(peak) - 19), labels: peakLabels);
            }
        }
    }

    private static bool TryGetPlot(Canvas canvas, out Rect plot)
    {
        plot = Rect.Empty;
        if (canvas.ActualWidth <= 80 || canvas.ActualHeight <= 54) return false;
        plot = new Rect(62, 22, canvas.ActualWidth - 83, canvas.ActualHeight - 47);
        return true;
    }

    private static void DrawGridLine(Canvas canvas, Rect plot, double y, string text)
    {
        DrawPolyline(canvas, [new(plot.Left, y), new(plot.Right, y)], GridBrush, 1, 1);
        DrawLabel(canvas, text, OtherBrush, 0, y - 7);
    }

    private static void DrawLabel(Canvas canvas, string text, string brush, double x, double y,
        string? tooltip = null, bool center = false, List<Rect>? labels = null)
    {
        var label = new TextBlock { Text = text, FontSize = 11, ToolTip = tooltip };
        label.SetResourceReference(TextBlock.ForegroundProperty, brush);
        label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        if (center) x -= label.DesiredSize.Width / 2;
        x = Math.Clamp(x, 0, Math.Max(0, canvas.ActualWidth - label.DesiredSize.Width));
        y = Math.Max(0, y);
        if (labels is not null)
        {
            var bounds = new Rect(new Point(x, y), label.DesiredSize);
            while (labels.Any(other => other.IntersectsWith(bounds))) bounds.Offset(0, label.DesiredSize.Height + 2);
            if (bounds.Bottom > canvas.ActualHeight - 25) return;
            labels.Add(bounds);
            y = bounds.Y;
        }
        Add(canvas, label, x, y);
    }

    private static void DrawPolyline(Canvas canvas, Point[] points, string brush, double width, double opacity,
        string? tooltip = null, DoubleCollection? dash = null)
    {
        var line = new Polyline { Points = new(points), StrokeThickness = width, Opacity = opacity, ToolTip = tooltip,
            StrokeLineJoin = PenLineJoin.Round };
        if (dash is not null) line.StrokeDashArray = dash;
        line.SetResourceReference(Shape.StrokeProperty, brush);
        canvas.Children.Add(line);
    }

    private static void DrawPolygon(Canvas canvas, Point[] points, string brush, double opacity, string? tooltip = null)
    {
        var polygon = new Polygon { Points = new(points), Opacity = opacity, ToolTip = tooltip };
        polygon.SetResourceReference(Shape.FillProperty, brush);
        canvas.Children.Add(polygon);
    }

    private static Ellipse DrawMarker(Canvas canvas, double x, double y, string brush, double diameter)
    {
        var marker = new Ellipse { Width = diameter, Height = diameter };
        marker.SetResourceReference(Shape.FillProperty, brush);
        Add(canvas, marker, x - diameter / 2, y - diameter / 2);
        return marker;
    }

    private static void Add(Canvas canvas, UIElement element, double left, double top)
    {
        Canvas.SetLeft(element, left);
        Canvas.SetTop(element, top);
        canvas.Children.Add(element);
    }
}
