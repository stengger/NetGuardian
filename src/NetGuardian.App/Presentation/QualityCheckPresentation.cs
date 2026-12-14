using System.Windows;
using System.Windows.Controls;
using NetGuardian.Core.Localization;

namespace NetGuardian.App.Presentation;

internal static class QualityCheckPresentation
{
    public static void Apply(QualityCheckSession session, Localizer labels, FrameworkElement summary,
        TextBlock empty, TextBlock status)
    {
        summary.Visibility = session.Report is null && session.Phase == QualityCheckPhase.Idle
            ? Visibility.Collapsed : Visibility.Visible;
        empty.Visibility = session.Report is { Probes.Count: 0 } ? Visibility.Visible : Visibility.Collapsed;
        empty.Text = labels.T("NoQualityRows");
        status.Text = session.Phase switch
        {
            QualityCheckPhase.Idle => labels.T("QualityCheckStartHint"),
            QualityCheckPhase.Running => labels.T("QualityCheckRunning"),
            QualityCheckPhase.Cancelled => labels.T("QualityCheckCancelledHint"),
            QualityCheckPhase.Failed => $"{labels.T("QualityCheckFailedHint")} {session.Error}",
            _ => string.Empty
        };
    }
}
