using System.Windows;
using System.Windows.Controls;
using NetGuardian.App.Presentation;
using NetGuardian.App.Views;
using NetGuardian.Core.Diagnostics;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Network;
using NetGuardian.Core.Optimization;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class NewDiagnosticViewsTests
{
    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    public void 新诊断与配置标签页在主窗口中可切换且正确显示或隐藏网卡选择器(string language)
    {
        DesktopFixture.Run(window =>
        {
            var localizer = new Localizer();
            localizer.SetLanguage(language);
            UiAuditCaptureTests.PopulateLabels(window, localizer);

            PanelNavigationPresenter.Show(window, "HostsConfigTab", localizer);
            DesktopFixture.Layout(window, 1180, 760);
            Assert.Equal(Visibility.Visible, ((UIElement)window.FindName("ConfigurationWorkspace")).Visibility);
            Assert.Equal(Visibility.Collapsed, ((UIElement)window.FindName("AdapterTargetSelectorHost")).Visibility);
            var hostsView = Assert.IsType<HostsInspectorView>(window.FindName("HostsInspectorView"));
            hostsView.ApplyLocalization(localizer);
            hostsView.SetReport(new HostsInspectionReport(
                @"C:\Windows\System32\drivers\etc\hosts", true, DateTimeOffset.UtcNow, 128, false, "abcdef123456",
                [new HostsEntry(1, "127.0.0.1", "github.com", "override", false, true, false)],
                [],
                [new HostsAnomaly(HostsAnomalyKind.CriticalDomainOverride, HostsAnomalySeverity.Critical, 1, "github.com", "127.0.0.1", "github.com -> 127.0.0.1")]),
                localizer);
            DesktopFixture.Layout(window, 1040, 660);
            Assert.Contains("host-1", hostsView.RedactedSummary);
            Assert.DoesNotContain("github.com", hostsView.RedactedSummary);

            PanelNavigationPresenter.Show(window, "ConfigDiffTab", localizer);
            DesktopFixture.Layout(window, 1040, 660);
            Assert.Equal(Visibility.Collapsed, ((UIElement)window.FindName("AdapterTargetSelectorHost")).Visibility);
            var diffView = Assert.IsType<ConfigSnapshotDiffView>(window.FindName("ConfigDiffView"));
            diffView.ApplyLocalization(localizer);

            PanelNavigationPresenter.Show(window, "NetworkPanel", localizer);
            DesktopFixture.Layout(window, 1040, 660);
            Assert.Equal(Visibility.Visible, ((UIElement)window.FindName("AdapterTargetSelectorHost")).Visibility);

            PanelNavigationPresenter.Show(window, "MultiTargetToolsTab", localizer);
            DesktopFixture.Layout(window, 1040, 660);
            Assert.Equal(Visibility.Visible, ((UIElement)window.FindName("ToolsPanel")).Visibility);
            var multiView = Assert.IsType<MultiTargetDiagnosticView>(window.FindName("MultiTargetView"));
            multiView.ApplyLocalization(localizer);
            multiView.SetReport(new MultiTargetDiagnosticReport(
                DateTimeOffset.UtcNow.AddSeconds(-3), DateTimeOffset.UtcNow, "WLAN", "192.168.1.1",
                [new TargetDiagnosticOutcome(
                    new DiagnosticTargetSpec("Gateway", "192.168.1.1", "192.168.1.1", DiagnosticTargetKind.Gateway),
                    "192.168.1.1", null,
                    new BurstPingResult("192.168.1.1", DateTimeOffset.UtcNow, 10, 10, 0, 1, 2, 3, 4, 0.5, 0, 0, false, null, BurstPingRating.Excellent, []),
                    null, null, null)],
                FaultLayerConclusion.Healthy, ["MultiTargetHintHealthy"]), localizer);
            Assert.False(string.IsNullOrWhiteSpace(multiView.RedactedSummary));

            PanelNavigationPresenter.Show(window, "UnattendedHealthToolsTab", localizer);
            DesktopFixture.Layout(window, 1040, 660);
            var healthView = Assert.IsType<UnattendedHealthView>(window.FindName("UnattendedHealthView"));
            healthView.ApplyLocalization(localizer);
            healthView.SetReport(new UnattendedHealthReport(
                DateTimeOffset.UtcNow, true, true,
                [new UnattendedHealthItem("guardian-tasks", "HealthCatGuardian", "HealthTitleGuardianTasks",
                    HealthCheckSeverity.Healthy, HealthCheckIdentityScope.MachineOrSystem, "OK", "Running", "None")]), localizer);
            Assert.False(string.IsNullOrWhiteSpace(healthView.RedactedSummary));
        });
    }
}
