using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Connectivity;
using NetGuardian.Core.Models;

namespace NetGuardian.App;

public partial class MainWindow
{
    private DateTimeOffset _nextMetricRefresh;

    private void DashboardNetworkChanged(object? sender, EventArgs e)
    {
        var changedAt = DateTimeOffset.Now;
        if (Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_resourcesCleaned) return;
            _reportSelection.NetworkChanged(changedAt);
            CurrentSsidText.Text = _reportSelection.KnownSsid ?? "—";
            RenderDashboardMetrics(_reportSelection.Report);
            if (AdapterConfigTab.IsVisible || IpInfoToolsTab.IsVisible) RefreshProxyAndVpnBanners();
        }), DispatcherPriority.Send);
    }

    private void RefreshMetricAge()
    {
        if (StatusPanel.IsVisible && DateTimeOffset.Now >= _nextMetricRefresh)
            RenderDashboardMetrics(_reportSelection.Report);
    }

    private void RenderDashboardMetrics(ConnectivityReport? report)
    {
        var now = DateTimeOffset.Now;
        HomeDiagnosticsButton.IsEnabled = report is not null;
        if (report is null)
        {
            HealthStateText.Text = _localizer.T(_reportSelection.WaitingForRecheck ? "WaitingForRecheck" : "NotChecked");
            SummaryText.Text = ReportContextText.Text = string.Empty;
            ReportContextText.Visibility = Visibility.Collapsed;
        }
        _nextMetricRefresh = now.AddMinutes(1);
        var highLatency = false;
        Render(HomeGatewayValue, HomeGatewaySamples, "Gateway");
        Render(HomeDnsValue, HomeDnsSamples, "Dns");
        Render(HomeHttpsValue, HomeHttpsSamples, "Https");
        void Render(TextBlock value, TextBlock text, string kind)
        {
            var sample = _reportSelection.Measurement(kind);
            var freshness = _reportSelection.Freshness(sample, now, _settings.Policy.CheckIntervalSeconds);
            var slow = DashboardPresentation.RenderMeasurement(value, text, sample, kind, _localizer, freshness, now);
            highLatency |= slow;
            HomeViewPresentation.RenderRing(this, kind, sample?.Timing, report?.State == NetworkState.Recovering || slow, freshness);
        }
        HomeGatewayLabel.Text = _localizer.T("QualityGatewayTiming");
        HomeDnsLabel.Text = _localizer.T("QualityDnsTiming");
        HomeHttpsLabel.Text = _localizer.T("QualityHttpsTiming");
        var slowConnection = report?.State == NetworkState.Healthy && highLatency;
        if (report is not null)
            HealthStateText.Text = slowConnection ? _localizer.T("ConnectedHighLatency") : StateText(report.State);
        HealthStateIcon.Symbol = report?.State switch
        {
            NetworkState.Healthy when slowConnection => Wpf.Ui.Controls.SymbolRegular.Warning24,
            NetworkState.Healthy => Wpf.Ui.Controls.SymbolRegular.Checkmark24, NetworkState.Recovering => Wpf.Ui.Controls.SymbolRegular.ArrowSync24,
            NetworkState.GatewayIssue or NetworkState.DnsIssue or NetworkState.InternetIssue => Wpf.Ui.Controls.SymbolRegular.Warning24,
            null => Wpf.Ui.Controls.SymbolRegular.Info24, _ => Wpf.Ui.Controls.SymbolRegular.ErrorCircle24
        };
        var brush = report?.State switch
        {
            NetworkState.Healthy when slowConnection => "StatusWarningBrush",
            NetworkState.Healthy => "StatusHealthyBrush", NetworkState.Recovering or NetworkState.GatewayIssue
                or NetworkState.DnsIssue or NetworkState.InternetIssue => "StatusWarningBrush",
            null => "TextFillColorSecondaryBrush", _ => "StatusDangerBrush"
        };
        AppThemePolicy.BindBrush(HealthStateIcon, Wpf.Ui.Controls.SymbolIcon.ForegroundProperty, brush);
        AppThemePolicy.BindBrush(HealthStateText, TextBlock.ForegroundProperty, brush);
    }
}
