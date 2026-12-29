using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using NetGuardian.Core.PeerDiagnostics;

namespace NetGuardian.App.Presentation;

public sealed class PeerTrendChart : FrameworkElement
{
    internal DiagnosticTimeline? Line { get; private set; }
    private bool _english;

    internal void Display(DiagnosticTimeline? value, bool english)
    {
        Line = value;
        _english = english;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (Line is not { } line || ActualWidth < 320) return;
        var ink = (Brush)FindResource("TextFillColorPrimaryBrush");
        var accent = (Brush)FindResource("StatusInfoBrush");
        var warning = (Brush)FindResource("StatusWarningBrush");
        var font = new Typeface((FontFamily)FindResource("AppFontFamily"), FontStyles.Normal,
            FontWeights.Normal, FontStretches.Normal);
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        void Text(string label, double x, double y, bool right = false)
        {
            var run = new FormattedText(label, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                font, 12, ink, dpi);
            dc.DrawText(run, new Point(right ? x - run.Width : x, y));
        }
        const double left = 125;
        var right = ActualWidth - 109;
        double X(int col) => left + (right - left) * col / Math.Max(1, line.Columns - 1);
        var all = line.Segments.SelectMany(segment => segment).ToArray();
        string T(string zh, string en) => _english ? en : zh;
        Text(T("峰值 / 超时合计", "Peak / total"), ActualWidth, 0, true);
        Text(line.Summary.First.ToLocalTime().ToString("HH:mm:ss"), left, 0);
        Text(line.Summary.Last.ToLocalTime().ToString("HH:mm:ss"), right, 0, true);
        foreach (var segment in line.Segments.Where(s => s[0].Load))
        {
            double from = X(segment[0].Column), to = X(segment[^1].Column);
            dc.DrawLine(new Pen(warning, 3), new(from, 19), new(Math.Max(from + 2, to), 19));
        }
        foreach (var point in line.Events) dc.DrawLine(new Pen(warning, 1), new(X(point), 20), new(X(point), 224));
        foreach (var point in line.Markers) dc.DrawLine(new Pen(ink, 1) { DashStyle = DashStyles.Dash }, new(X(point), 20), new(X(point), 224));
        int band = 0;
        void Plot(string title, Func<TimelineCell, MetricRange?> read, string unit, bool percent = false, string? total = null, bool process = false)
        {
            double top = 23 + band++ * 25, bottom = top + 18;
            Text(title, 0, top);
            var peak = all.Max(c => read(c)?.Max);
            Text(total ?? (peak.HasValue ? $"{peak:0.#} {unit}" : T("无数据", "No data")), ActualWidth, top, true);
            dc.PushOpacity(.16);
            dc.DrawLine(new Pen(ink, 1), new(left, bottom), new(right, bottom));
            dc.Pop();
            double scale = percent ? 100 : Math.Max(1, peak ?? 0);
            foreach (var segment in line.Segments)
            {
                Point? previous = null;
                var pen = new Pen(segment[0].Load ? warning : accent, 1.6);
                foreach (var cell in segment)
                {
                    if (read(cell) is not { } range) { previous = null; continue; }
                    var point = new Point(X(cell.Column), bottom - 17 * range.Max / scale);
                    if (process && cell.ProcessGap) previous = null;
                    if (previous.HasValue) dc.DrawLine(pen, previous.Value, point);
                    dc.DrawLine(pen, point, new(point.X, Math.Max(point.Y + 1, bottom - 17 * range.Min / scale)));
                    previous = process && cell.ProcessGap ? null : point;
                }
            }
        }
        Plot(T("网卡上传", "Adapter up"), c => c.Upload, "Mbps");
        Plot(T("网卡下载", "Adapter down"), c => c.Download, "Mbps");
        Plot(T("进程发送合计", "Processes sent"), c => c.ProcessUpload, "Mbps", process: true);
        Plot(T("公网回复", "Public Ping"), c => c.Response, "ms");
        Plot(T("公网超时 / 有效", "Timeouts / valid"), c => c.TimeoutRange, "",
            total: line.ValidProbes == 0 ? T("无有效探测", "No valid probes") : $"{line.TotalTimeouts} / {line.ValidProbes}");
        Plot(T("整机 CPU", "System CPU"), c => c.Cpu, "%", true);
        Plot(T("应用 CPU", "App CPU"), c => c.AppCpu, "%", true);
        Plot(T("应用 GPU 峰值", "App GPU peak"), c => c.Gpu, "%", true);
    }
}
