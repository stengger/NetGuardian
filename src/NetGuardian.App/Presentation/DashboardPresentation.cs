using System;
using System.Globalization;
using System.Windows.Controls;
using NetGuardian.Core.Connectivity;
using NetGuardian.Core.Localization;

namespace NetGuardian.App.Presentation;

internal static class DashboardPresentation
{
    internal static string SuccessRate(int successes, int attempts) => attempts <= 0 ? "—"
        : (100d * successes / attempts).ToString("0", CultureInfo.CurrentCulture) + "%";

    internal static string LatencyBrushKey(double? latency, double good, double warning) =>
        latency is not { } value || !double.IsFinite(value) || value < 0 ? "TextFillColorSecondaryBrush"
        : value <= good ? "StatusHealthyBrush" : value <= warning ? "StatusWarningBrush" : "StatusDangerBrush";

    internal static bool RenderMeasurement(TextBlock value, TextBlock samples, DashboardMeasurement? sample,
        string kind, Localizer localizer, MeasurementFreshness freshness, DateTimeOffset now)
    {
        var highLatency = RenderTiming(value, samples, sample?.Timing, kind, localizer);
        if (sample is null)
        {
            value.ToolTip = samples.ToolTip = samples.Text = localizer.T("MetricWaiting");
            return false;
        }
        var details = samples.Text;
        var at = sample.Report.CheckedAt.ToLocalTime();
        var caption = at.ToString("HH:mm:ss");
        if (freshness == MeasurementFreshness.Current) caption = localizer.T("MetricCurrent") + " · " + caption;
        if (sample.Timing.Succeeded == 0)
        {
            value.Text = localizer.T("MetricFailed");
            if (sample.LastValidMs is { } last)
                caption += " · " + string.Format(localizer.T("MetricPrevious"), last, sample.LastValidAt?.ToLocalTime());
        }
        else if (sample.Timing.Succeeded < sample.Timing.Attempted)
            caption += $" · {sample.Timing.Succeeded}/{sample.Timing.Attempted}";
        if (freshness == MeasurementFreshness.Expired)
        {
            var age = now - at;
            var (key, count) = age.Days > 0 ? ("MetricDaysAgo", age.Days) : age.Hours > 0
                ? ("MetricHoursAgo", age.Hours) : ("MetricMinutesAgo", age.Minutes);
            caption = localizer.T("MetricExpired") + " · " + string.Format(localizer.T(key), count);
            AppThemePolicy.BindBrush(value, TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        }
        else if (freshness == MeasurementFreshness.Skipped)
        {
            caption = localizer.T("MetricSkipped") + " · " + caption;
            AppThemePolicy.BindBrush(value, TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        }
        samples.Text = caption;
        value.ToolTip = samples.ToolTip = $"{at:yyyy-MM-dd HH:mm:ss} · {details}" +
            (freshness == MeasurementFreshness.Current ? "" : " · " + caption);
        return freshness == MeasurementFreshness.Current && highLatency;
    }

    internal static bool RenderTiming(TextBlock value, TextBlock samples, ProbeTimingSummary? timing,
        string kind, Localizer localizer)
    {
        var good = (double)value.FindResource("Latency" + kind + "Good");
        var warning = (double)value.FindResource("Latency" + kind + "Warning");
        var key = LatencyBrushKey(timing?.AverageMs, good, warning);
        var hasAttempts = timing is { Attempted: > 0 };
        if (hasAttempts && timing!.Succeeded == 0) key = "StatusDangerBrush";
        else if (hasAttempts && timing!.Succeeded < timing.Attempted && key == "StatusHealthyBrush") key = "StatusWarningBrush";
        value.Text = timing?.AverageMs is { } average && double.IsFinite(average) && average >= 0 ? $"{average:F0} ms"
            : localizer.T(hasAttempts ? "MetricFailed" : "NotChecked");
        AppThemePolicy.BindBrush(value, TextBlock.ForegroundProperty, key);
        samples.Text = !hasAttempts ? localizer.T("QualityNotMeasured")
            : string.Format(localizer.T("QualityTimingSamples"), timing!.Succeeded, timing.Attempted, timing.Measured);
        value.ToolTip = samples.Text;
        return timing is { Succeeded: > 0, AverageMs: { } ms } && double.IsFinite(ms) && ms > good;
    }
}
