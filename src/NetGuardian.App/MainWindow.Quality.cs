using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation.Peers;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Connectivity;

namespace NetGuardian.App;

public partial class MainWindow
{
    private readonly QualityCheckSession _qualitySession = new();
    private CancellationTokenSource? _qualityCancellation;
    private string? _qualityAnnouncement;

    private async Task RunQualityCheckAsync()
    {
        if (_qualityCancellation is not null || _resourcesCleaned) return;
        var policySnapshot = _settings.CreateSnapshot().Policy;
        using var cancellation = new CancellationTokenSource();
        _qualityCancellation = cancellation;
        var runId = _qualitySession.Begin();
        RefreshQualityUi();
        try
        {
            var ssid = await _wifi.GetCurrentSsidAsync(cancellation.Token);
            var diagnostics = await _wifi.GetAdapterDiagnosticsAsync(cancellation.Token);
            var report = await _connectivityTester.RunFullCheckAsync(policySnapshot, ssid, diagnostics, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            _qualitySession.Complete(runId, report);
            ApplyReport(report, ConnectivityReportOrigin.Manual);
            Log($"{_localizer.T("QualityCheckTitle")}: {StateText(report.State)} - {report.Summary}", report.Ok ? UiLogLevel.Information : UiLogLevel.Warning, UiLogSource.Diagnostic);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            _qualitySession.Cancel(runId);
        }
        catch (Exception ex)
        {
            _qualitySession.Fail(runId, ex.Message);
            Log($"{_localizer.T("QualityCheckFailed")}: {ex.Message}", UiLogLevel.Error, UiLogSource.Diagnostic);
        }
        finally
        {
            _qualityCancellation = null;
            if (!_resourcesCleaned) RefreshQualityUi();
        }
    }

    private void QualityCancel_Click(object sender, RoutedEventArgs e)
    {
        if (_qualityCancellation is null) return;
        _qualitySession.RequestCancel();
        _qualityCancellation.Cancel();
        RefreshQualityUi();
    }

    private void ResetQualityUi() => RefreshQualityUi();

    private void RefreshQualityUi()
    {
        string T(string key) => _localizer.T(key);
        var phase = _qualitySession.Phase;
        var report = _qualitySession.Report;
        QualityScopeText.Text = report is not null && _qualitySession.PreviewOrigin is { } origin
            ? ConnectivityReportPresentation.Context(report, origin, _localizer) : T("QualityCheckScope");
        var moveFocus = QualityEmptyAction.IsKeyboardFocused || QualityRunButton.IsKeyboardFocused || QualityCancelButton.IsKeyboardFocused;
        QualityRunButton.IsEnabled = !_qualitySession.IsBusy;
        QualityRunButton.Content = T(phase is QualityCheckPhase.Idle or QualityCheckPhase.Preview ? "RunQualityCheck" : "QualityCheckAgain");
        QualityCancelButton.Visibility = _qualitySession.IsBusy ? Visibility.Visible : Visibility.Collapsed;
        QualityCancelButton.IsEnabled = phase == QualityCheckPhase.Running;
        QualityActivityBar.Visibility = _qualitySession.IsBusy ? Visibility.Visible : Visibility.Collapsed;
        _qualityRows.Clear();
        var stateKey = phase switch
        {
            QualityCheckPhase.Running => "Checking", QualityCheckPhase.Cancelling => "QualityCheckCancelling",
            QualityCheckPhase.Cancelled => "QualityCheckCancelled", QualityCheckPhase.Failed => "QualityCheckFailed", _ => "NotChecked"
        };
        QualityStateText.Text = report is null ? T(stateKey) : StateText(report.State);
        AppThemePolicy.BindBrush(QualityStateText, System.Windows.Controls.TextBlock.ForegroundProperty,
            report is null ? "TextFillColorPrimaryBrush" : report.Ok ? "StatusHealthyBrush" : "StatusWarningBrush");
        QualityPassedText.Text = string.Empty;
        QualityCheckPresentation.Apply(_qualitySession, _localizer, QualityReportSummary, QualityEmptyText, QualityStatusText);
        if (report is not null)
        {
            var summary = ConnectivityQualitySummary.From(report);
            QualityPassedText.Text = string.Format(T("QualityCheckCounts"), summary.PassedChecks, summary.TotalChecks,
                string.IsNullOrWhiteSpace(report.CurrentSsid) ? T("QualityNoSsid") : report.CurrentSsid,
                report.CheckedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"));
            SetQualityTiming(QualityGatewayValue, QualityGatewaySamples, summary.Gateway);
            SetQualityTiming(QualityDnsValue, QualityDnsSamples, summary.Dns);
            SetQualityTiming(QualityHttpsValue, QualityHttpsSamples, summary.Https);
            QualityStatusText.Text = LocalizeSummary(report.Summary);
            foreach (var probe in report.Probes)
                _qualityRows.Add(new(LocalizeProbeName(probe.Name), T(probe.Ok ? "Pass" : "Fail"),
                    probe.LatencyMs is { } time && double.IsFinite(time) && time >= 0 ? $"{time:F0} ms" : "—", LocalizeProbeDetail(probe.Detail)));
        }
        else if (phase != QualityCheckPhase.Idle)
        {
            QualityGatewayValue.Text = QualityDnsValue.Text = QualityHttpsValue.Text = "—";
            QualityGatewaySamples.Text = QualityDnsSamples.Text = QualityHttpsSamples.Text = T("QualityNotMeasured");
        }
        if (moveFocus && phase == QualityCheckPhase.Running) QualityCancelButton.Focus();
        if (moveFocus && !_qualitySession.IsBusy && !QualityEmptyAction.IsKeyboardFocused) QualityRunButton.Focus();
        var announcement = QualityStateText.Text + QualityStatusText.Text;
        if (_qualityAnnouncement != announcement)
        {
            _qualityAnnouncement = announcement;
            var liveRegion = phase == QualityCheckPhase.Idle ? QualityInitialTitle : QualityStateText;
            var peer = UIElementAutomationPeer.FromElement(liveRegion) ?? UIElementAutomationPeer.CreatePeerForElement(liveRegion);
            peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
    }

    private void SetQualityTiming(TextBlock value, TextBlock samples, ProbeTimingSummary? timing)
    {
        var kind = ReferenceEquals(value, QualityGatewayValue) ? "Gateway" : ReferenceEquals(value, QualityDnsValue) ? "Dns" : "Https";
        DashboardPresentation.RenderTiming(value, samples, timing, kind, _localizer);
    }
}
