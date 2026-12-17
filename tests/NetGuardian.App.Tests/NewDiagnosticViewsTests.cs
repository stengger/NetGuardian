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
                [new UnattendedHealthItem(
                    "remote-apps", "HealthCatRemoteApps", "HealthTitleRemoteApps",
                    HealthCheckSeverity.Healthy, HealthCheckIdentityScope.MachineOrSystem,
                    [new LocalizedMessageRef("HealthRemoteAppsHealthy", ["InternalLabBox"])],
                    "svc=Running/Auto",
                    new LocalizedMessageRef("NoActionNeeded"),
                    [new LocalizedMessageRef("HealthRemoteAppsHealthy", ["CustomApp-01"])])]), localizer);
            Assert.False(string.IsNullOrWhiteSpace(healthView.RedactedSummary));
            Assert.DoesNotContain("InternalLabBox", healthView.RedactedSummary);
            Assert.Contains("CustomApp-01", healthView.RedactedSummary);
            // 切换语言后动态重绘，不能残留旧语言。
            var switched = new Localizer();
            switched.SetLanguage(language == "zh-CN" ? "en-US" : "zh-CN");
            healthView.ApplyLocalization(switched);
            if (switched.Language == "en-US")
            {
                Assert.DoesNotMatch(@"[\u4e00-\u9fff]", healthView.RedactedSummary);
            }

            // 保存新基准时清除旧差异报告。
            var snap1 = new NetworkConfigSnapshot(1, "s1", DateTimeOffset.UtcNow.AddHours(-1), "B1", true, "WLAN", "192.168.1.1",
                [], new ProxyVpnSummaryRecord(false, null, null, [], []), new Dictionary<string, string>(),
                new HostsSnapshotRecord(true, 0, "aaa", []), new PowerAndServicesRecord(0, 0, false, []));
            var snap2 = snap1 with { SnapshotId = "s2", Label = "B2", DefaultGateway = "192.168.2.1" };
            diffView.SetSnapshots(new NetworkConfigSnapshotCollection { PinnedBaseline = snap1 }, localizer);
            diffView.SetDiffReport(NetworkConfigDiffCalculator.Compare(snap1, snap2), localizer);
            Assert.False(string.IsNullOrWhiteSpace(diffView.RedactedSummary));
            diffView.SetSnapshots(new NetworkConfigSnapshotCollection { PinnedBaseline = snap2 }, localizer, clearDiff: true);
            Assert.Equal("", diffView.RedactedSummary);
        });
    }
}
