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
        var right = ActualWidth - 92;
        double X(int col) => left + (right - left) * col / Math.Max(1, line.Columns - 1);
        var all = line.Segments.SelectMany(segment => segment).ToArray();
        string T(string zh, string en) => _english ? en : zh;
        Text(T("各行峰值", "Peak per row"), ActualWidth, 0, true);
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
        void Plot(string title, Func<TimelineCell, MetricRange?> read, string unit, bool percent = false)
        {
            double top = 23 + band++ * 25, bottom = top + 18;
            Text(title, 0, top);
            var peak = all.Max(c => read(c)?.Max);
            Text(peak.HasValue ? $"{peak:0.#} {unit}" : "—", ActualWidth, top, true);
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
                    if (previous.HasValue) dc.DrawLine(pen, previous.Value, point);
                    dc.DrawLine(pen, point, new(point.X, Math.Max(point.Y + 1, bottom - 17 * range.Min / scale)));
                    previous = point;
                }
            }
        }
        Plot(T("网卡上传", "Adapter up"), c => c.Upload, "Mbps");
        Plot(T("网卡下载", "Adapter down"), c => c.Download, "Mbps");
        Plot(T("进程上传", "App upload"), c => c.ProcessUpload, "Mbps");
        Plot(T("公网回复", "Public Ping"), c => c.Response, "ms");
        Plot(T("公网超时", "Timeouts"), c => c.Timeouts == 0 ? null : new(0, c.Timeouts), T("次", "hits"));
        Plot(T("整机 CPU", "System CPU"), c => c.Cpu, "%", true);
        Plot(T("应用 CPU", "App CPU"), c => c.AppCpu, "%", true);
        Plot(T("应用 GPU 峰值", "App GPU peak"), c => c.Gpu, "%", true);
        Text(T("断线表示缺测或换出口   ·   虚线为片段标记   ·   竖实线为系统事件   ·   顶部粗线为测速",
            "Gaps or route changes break lines. Dashed markers · Solid events · Top bar for speed tests"), 0, 230);
    }
}
