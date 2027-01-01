using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NetGuardian.App.Presentation;
using NetGuardian.App.Updates;
using NetGuardian.App.Views;
using NetGuardian.Core.Diagnostics;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Network;
using NetGuardian.Core.Optimization;
using NetGuardian.Core.Updates;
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
            Assert.False(hostsView.ClearFilterButton.IsEnabled);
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

    [Fact]
    public void 新增诊断页在英文高对比度小窗口中保持可达()
    {
        DesktopFixture.Run(window =>
        {
            window.Resources.MergedDictionaries[0] = new ResourceDictionary
            { Source = new Uri("pack://application:,,,/Wpf.Ui;component/Resources/Theme/HCBlack.xaml") };
            window.Resources.MergedDictionaries.Add(AppThemePolicy.CreatePalette(Wpf.Ui.Appearance.ApplicationTheme.Dark));
            var localizer = new Localizer();
            localizer.SetLanguage("en-US");
            UiAuditCaptureTests.PopulateLabels(window, localizer);

            foreach (var page in new[] { "HostsConfigTab", "ConfigDiffTab", "MultiTargetToolsTab", "UnattendedHealthToolsTab" })
            {
                PanelNavigationPresenter.Show(window, page, localizer);
                DesktopFixture.Layout(window, 960, 500);
                UiTransitionWait.Settle(window);
                var visibleContent = page switch
                {
                    "HostsConfigTab" => (FrameworkElement)window.FindName("HostsInspectorView"),
                    "ConfigDiffTab" => (FrameworkElement)window.FindName("ConfigDiffView"),
                    "MultiTargetToolsTab" => (FrameworkElement)window.FindName("MultiTargetView"),
                    _ => (FrameworkElement)window.FindName("UnattendedHealthView")
                };
                Assert.True(visibleContent.IsVisible && visibleContent.ActualWidth > 0 && visibleContent.ActualHeight > 0,
                    $"{page} 在英文高对比度小窗口中不可见：{visibleContent.RenderSize}");
            }
        }, Wpf.Ui.Appearance.ApplicationTheme.Dark);
    }

    [Theory]
    [InlineData(Wpf.Ui.Appearance.ApplicationTheme.Dark)]
    [InlineData(Wpf.Ui.Appearance.ApplicationTheme.Light)]
    public void 新增诊断页面与更新说明在明暗主题下样式正确且无白块表头与多余展开箭头(Wpf.Ui.Appearance.ApplicationTheme theme)
    {
        var auditDir = Environment.GetEnvironmentVariable("NETGUARDIAN_UI_AUDIT_DIR");
        DesktopFixture.Run(window =>
        {
            var localizer = new Localizer();
            localizer.SetLanguage("zh-CN");
            UiAuditCaptureTests.PopulateLabels(window, localizer);
            var expectedHeaderBg = ((SolidColorBrush)window.FindResource("SurfaceCardBrush")).Color;
            var expectedHeaderFg = ((SolidColorBrush)window.FindResource("TextFillColorPrimaryBrush")).Color;

            // 1. 多目标诊断（复现 223.5.5.5 + 1.1.1.1 100% 丢包 + 微软域名参照 0% 丢包场景）
            PanelNavigationPresenter.Show(window, "MultiTargetToolsTab", localizer);
            var multiView = Assert.IsType<MultiTargetDiagnosticView>(window.FindName("MultiTargetView"));
            multiView.ApplyLocalization(localizer);
            multiView.SetReport(new MultiTargetDiagnosticReport(
                DateTimeOffset.UtcNow.AddSeconds(-4), DateTimeOffset.UtcNow, "WLAN", "192.168.31.1",
                [
                    new TargetDiagnosticOutcome(
                        new DiagnosticTargetSpec("Gateway", "192.168.31.1", "192.168.31.1", DiagnosticTargetKind.Gateway),
                        "192.168.31.1", null,
                        new BurstPingResult("192.168.31.1", DateTimeOffset.UtcNow, 10, 10, 0, 1.0, 1.3, 4.0, 4.5, 1.5, 0, 0, false, null, BurstPingRating.Excellent, []),
                        null, null, null),
                    new TargetDiagnosticOutcome(
                        new DiagnosticTargetSpec("DNS (223.5.5.5)", "223.5.5.5", "223.5.5.5", DiagnosticTargetKind.DnsServer, IsPublicReference: true),
                        "223.5.5.5", null,
                        new BurstPingResult("223.5.5.5", DateTimeOffset.UtcNow, 10, 10, 0, 9.5, 11.0, 13.0, 14.0, 1.0, 0, 0, false, null, BurstPingRating.Good, []),
                        null, null, null),
                    new TargetDiagnosticOutcome(
                        new DiagnosticTargetSpec("Cloudflare", "1.1.1.1", "1.1.1.1", DiagnosticTargetKind.PublicProbe, IsPublicReference: true),
                        "1.1.1.1", null,
                        new BurstPingResult("1.1.1.1", DateTimeOffset.UtcNow, 10, 0, 100, null, null, null, null, null, 0, 0, false, null, BurstPingRating.Poor, []),
                        null, null, null),
                    new TargetDiagnosticOutcome(
                        new DiagnosticTargetSpec("DNS Ref (www.msftconnecttest.com)", "www.msftconnecttest.com", "www.msftconnecttest.com", DiagnosticTargetKind.PublicProbe, IsPublicReference: true),
                        "23.197.226.104", 17,
                        new BurstPingResult("23.197.226.104", DateTimeOffset.UtcNow, 10, 10, 0, 62.0, 65.3, 68.0, 71.0, 1.3, 0, 0, false, null, BurstPingRating.Degraded, []),
                        true, 200, null)
                ],
                FaultLayerConclusion.MixedOrInconclusive, ["MultiTargetHintPartialPublicIssue"]), localizer);
            DesktopFixture.Layout(window, 1180, 760);

            var multiGrid = Assert.Single(DesktopFixture.Descendants(multiView).OfType<DataGrid>());
            Assert.Equal(DataGridHeadersVisibility.Column, multiGrid.HeadersVisibility);
            AssertDataGridHeadersMatchTheme(multiGrid, expectedHeaderBg, expectedHeaderFg, $"MultiTarget-{theme}");
            foreach (var col in multiGrid.Columns.OfType<DataGridTextColumn>())
                Assert.NotNull(col.ElementStyle);
            SaveAuditPng(window, auditDir, $"v182-MultiTarget-{theme}.png");
            multiView.CustomTargetTextBox.Text = "lab.invalid";
            multiView.SetBusy(true, statusOverride: localizer.T("Checking"));
            Assert.Contains("未加入", multiView.CustomTargetValidationText.Text);
            DesktopFixture.Layout(window, 1040, 660);
            SaveAuditPng(window, auditDir, $"multi-pending-{theme}.png");
            Assert.Contains("本轮", multiView.CustomTargetValidationText.Text);
            Assert.True(multiView.SamplePresetComboBox.ActualWidth >= 144);
            multiView.SetBusy(false);
            Assert.Contains("Enter", multiView.CustomTargetValidationText.Text);
            multiView.ClearCustomInput();
            Assert.Equal(Visibility.Collapsed, multiView.CustomTargetValidationText.Visibility);
            PanelNavigationPresenter.Show(window, "OptimizationPanel", localizer);
            var optimization = (NetworkOptimizationView)window.FindName("OptimizationPanel");
            optimization.ApplyLanguage(localizer);
            DesktopFixture.Layout(window, 1040, 660);
            Assert.False(optimization.SummaryCards.IsVisible);
            Assert.True(optimization.RunButton.IsVisible);
            Assert.True(optimization.RequirementsText.IsVisible);
            SaveAuditPng(window, auditDir, $"optimization-start-{theme}.png");
            optimization.SetResults(null, new OptimizationSnapshots(Baseline: new OptimizationSnapshot(DateTimeOffset.UtcNow)));
            DesktopFixture.Layout(window, 1040, 660);
            Assert.True(optimization.RetestMenuItem.IsEnabled);
            Assert.False(optimization.ExportMenuItem.IsEnabled);
            Assert.True(optimization.RequirementsText.IsVisible);
            Assert.Equal(localizer.T("OptimizationNeedsReport"), optimization.RequirementsText.Text);
            SaveAuditPng(window, auditDir, $"optimization-baseline-{theme}.png");

            // 2. HOSTS 只读检查（含正常条目、关键域名覆盖、重复域名与长 IPv6）
            PanelNavigationPresenter.Show(window, "HostsConfigTab", localizer);
            var hostsView = Assert.IsType<HostsInspectorView>(window.FindName("HostsInspectorView"));
            hostsView.ApplyLocalization(localizer);
            Assert.False(hostsView.ClearFilterButton.IsEnabled);
            hostsView.SetReport(new HostsInspectionReport(
                @"C:\Windows\System32\drivers\etc\hosts", true, DateTimeOffset.UtcNow, 512, false, "e3b0c44298fc1c14",
                [
                    new HostsEntry(12, "127.0.0.1", "localhost", "系统默认回环", false, true, false),
                    new HostsEntry(24, "127.0.0.1", "github.com", "临时调试残留", false, true, false),
                    new HostsEntry(25, "2001:0db8:abcd:1234:5678:90ab:cdef:1234", "lab-cluster-node-01.internal.university.edu.cn", "实验室内网长域名测试", false, false, false),
                    new HostsEntry(26, "192.168.31.88", "lab-cluster-node-01.internal.university.edu.cn", "重复映射示例", false, false, false)
                ],
                [],
                [
                    new HostsAnomaly(HostsAnomalyKind.CriticalDomainOverride, HostsAnomalySeverity.Critical, 24, "github.com", "127.0.0.1", "github.com -> 127.0.0.1"),
                    new HostsAnomaly(HostsAnomalyKind.DuplicateHostname, HostsAnomalySeverity.Warning, 26, "lab-cluster-node-01.internal.university.edu.cn", "192.168.31.88", "duplicate")
                ]), localizer);
            DesktopFixture.Layout(window, 1180, 760);

            Assert.False(hostsView.ClearFilterButton.IsEnabled);
            var hostsGrid = Assert.Single(DesktopFixture.Descendants(hostsView).OfType<DataGrid>());
            Assert.Equal(DataGridHeadersVisibility.Column, hostsGrid.HeadersVisibility);
            AssertDataGridHeadersMatchTheme(hostsGrid, expectedHeaderBg, expectedHeaderFg, $"Hosts-{theme}");
            foreach (var col in hostsGrid.Columns.OfType<DataGridTextColumn>())
                Assert.NotNull(col.ElementStyle);
            SaveAuditPng(window, auditDir, $"v182-Hosts-{theme}.png");

            var whole = hostsView.RedactedSummary;
            hostsView.SearchTextBox.Text = "absent.invalid";
            DesktopFixture.Layout(window, 1040, 660);
            Assert.Contains("全部 4 条 · 当前 0 条", hostsView.SummaryText.Text);
            Assert.Equal(whole, hostsView.RedactedSummary);
            Assert.True(hostsView.ClearFilterButton.IsEnabled);
            SaveAuditPng(window, auditDir, $"hosts-empty-{theme}.png");
            hostsView.ClearFilterButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(4, hostsGrid.Items.Count);
            Assert.False(hostsView.ClearFilterButton.IsEnabled);

            // 3. 无人值守体检（四类状态卡片，确认无 DataGrid 且 Expander 复用 ContentExpanderStyle）
            PanelNavigationPresenter.Show(window, "UnattendedHealthToolsTab", localizer);
            var healthView = Assert.IsType<UnattendedHealthView>(window.FindName("UnattendedHealthView"));
            healthView.ApplyLocalization(localizer);
            healthView.SetReport(new UnattendedHealthReport(
                DateTimeOffset.UtcNow, true, true,
                [
                    new UnattendedHealthItem("wlan-svc", "HealthCatNetwork", "HealthTitleCriticalServices",
                        HealthCheckSeverity.Healthy, HealthCheckIdentityScope.MachineOrSystem,
                        [new LocalizedMessageRef("HealthServicesHealthy")],
                        "WlanSvc=Running/Auto; Dhcp=Running/Auto; Dnscache=Running/Auto",
                        new LocalizedMessageRef("NoActionNeeded")),
                    new UnattendedHealthItem("power", "HealthCatSystem", "HealthTitlePowerPolicy",
                        HealthCheckSeverity.Warning, HealthCheckIdentityScope.MachineOrSystem,
                        [new LocalizedMessageRef("HealthPowerAcSleepEnabled", ["30"])],
                        "AC Sleep=30m; Wi-Fi PowerSaving=0; PnPCapabilities=0x18",
                        new LocalizedMessageRef("HealthPowerFixRec")),
                    new UnattendedHealthItem("guardian", "HealthCatGuardian", "HealthTitleGuardianHeartbeat",
                        HealthCheckSeverity.Error, HealthCheckIdentityScope.MachineOrSystem,
                        [new LocalizedMessageRef("HealthHeartbeatStale", ["185"])],
                        "Task=Running; LastHeartbeat=185s ago",
                        new LocalizedMessageRef("HealthHeartbeatStaleRec")),
                    new UnattendedHealthItem("reboot", "HealthCatSystem", "HealthTitlePendingReboot",
                        HealthCheckSeverity.Unknown, HealthCheckIdentityScope.MachineOrSystem,
                        [new LocalizedMessageRef("HealthRebootQueryFailed")],
                        "AccessDenied on CBS key",
                        new LocalizedMessageRef("HealthPowerQueryFailedRec"))
                ]), localizer);
            DesktopFixture.Layout(window, 1180, 760);

            Assert.Empty(DesktopFixture.Descendants(healthView).OfType<DataGrid>());
            var remoteExpander = Assert.IsType<Expander>(healthView.FindName("RemoteAppsExpander"));
            Assert.Same(window.FindResource("ContentExpanderStyle"), remoteExpander.Style);
            Assert.Equal("1", ((TextBlock)healthView.FindName("SummaryHealthyCount")).Text);
            Assert.Equal("1", ((TextBlock)healthView.FindName("SummaryWarningCount")).Text);
            Assert.Equal("1", ((TextBlock)healthView.FindName("SummaryErrorCount")).Text);
            Assert.Equal("1", ((TextBlock)healthView.FindName("SummaryUnknownCount")).Text);
            Assert.Equal(new[] { "Danger", "Warning", "Muted", "Healthy" },
                healthView.ResultsList.Items.Cast<HealthDisplayRow>().Select(row => row.Tone).ToArray());
            var summary = healthView.RedactedSummary.Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(2).ToArray();
            var rows = healthView.ResultsList.Items.Cast<HealthDisplayRow>().ToArray();
            Assert.Equal(rows.Length, summary.Length);
            for (var i = 0; i < rows.Length; i++)
            {
                Assert.StartsWith($"- [{rows[i].SeverityText}]", summary[i]);
                Assert.Contains(rows[i].TitleText, summary[i]);
            }
            SaveAuditPng(window, auditDir, $"v182-UnattendedHealth-{theme}.png");

            // 4. 配置快照对比（对比卡片，确认无 DataGrid 且新旧值清晰呈现）
            PanelNavigationPresenter.Show(window, "ConfigDiffTab", localizer);
            var diffView = Assert.IsType<ConfigSnapshotDiffView>(window.FindName("ConfigDiffView"));
            diffView.ApplyLocalization(localizer);
            var baseSnap = new NetworkConfigSnapshot(1, "s-base", DateTimeOffset.UtcNow.AddDays(-1), "昨天稳定基准", true, "WLAN", "192.168.31.1",
                [new AdapterConfigRecord("WLAN", "Up", "192.168.31.1", ["223.5.5.5", "119.29.29.29"], true, 1500, 25, "23.60.0.1", "2024-05-01")],
                new ProxyVpnSummaryRecord(false, null, null, [], []),
                new Dictionary<string, string> { ["Roaming Aggressiveness"] = "1. Lowest" },
                new HostsSnapshotRecord(true, 1, "hash-a", [new HostsMappingRecord("localhost", "127.0.0.1")]),
                new PowerAndServicesRecord(0, 0, false, [new ServiceStateRecord("WlanSvc", "Running", "Auto")]));
            var curSnap = baseSnap with
            {
                SnapshotId = "s-cur",
                CapturedAtUtc = DateTimeOffset.UtcNow,
                Label = "当前状态",
                DefaultGateway = "192.168.31.254",
                Adapters = [new AdapterConfigRecord("WLAN", "Up", "192.168.31.254", ["8.8.8.8", "1.1.1.1"], false, 1500, 25, "23.80.1.3", "2024-09-12")],
                ProxyAndVpn = new ProxyVpnSummaryRecord(true, "127.0.0.1:7890", null, [], ["Clash TUN"]),
                PowerAndServices = new PowerAndServicesRecord(1800, 2, true, [new ServiceStateRecord("WlanSvc", "Running", "Auto")])
            };
            diffView.SetSnapshots(new NetworkConfigSnapshotCollection { PinnedBaseline = baseSnap, History = [curSnap] }, localizer);
            diffView.SetDiffReport(NetworkConfigDiffCalculator.Compare(baseSnap, curSnap), localizer);
            DesktopFixture.Layout(window, 1180, 760);

            Assert.Empty(DesktopFixture.Descendants(diffView).OfType<DataGrid>());
            SaveAuditPng(window, auditDir, $"v182-ConfigDiff-{theme}.png");

            var minWidth = window.MinWidth;
            var minHeight = window.MinHeight;
            window.MinWidth = window.MinHeight = 0;
            diffView.SetSnapshots(new(), localizer, clearDiff: true);
            DesktopFixture.Layout(window, 960, 500);
            Assert.True(diffView.SaveBaselineButton.IsVisible);
            Assert.False(diffView.CompareButton.IsVisible);
            SaveAuditPng(window, auditDir, $"config-empty-{theme}.png");
            diffView.SetSnapshots(new() { PinnedBaseline = baseSnap,
                History = Enumerable.Range(0, 10).Select(i => curSnap with { SnapshotId = i.ToString() }).ToList() }, localizer);
            diffView.ManageSnapshots.IsExpanded = true;
            UiTransitionWait.Settle(window);
            DesktopFixture.Layout(window, 960, 500);
            Assert.True(diffView.ReplaceBaselineButton.IsVisible);
            Assert.False(diffView.SaveBaselineButton.IsVisible);
            Assert.Contains("10/10", diffView.ManageSnapshots.Header.ToString());
            SaveAuditPng(window, auditDir, $"config-manage-{theme}.png");
            diffView.SetBusy(true);
            Assert.False(diffView.ClearHistoryButton.IsEnabled);
            Assert.False(diffView.ReplaceBaselineButton.IsEnabled);
            diffView.SetBusy(false);
            diffView.SetSnapshots(new() { History = [curSnap] }, localizer);
            Assert.Same(diffView.FindResource("SecondaryButtonStyle"), diffView.SaveBaselineButton.Style);
            UiTransitionWait.Settle(window);
            SaveAuditPng(window, auditDir, $"config-history-{theme}.png");
            window.MinWidth = minWidth;
            window.MinHeight = minHeight;
            DesktopFixture.Layout(window, 1180, 760);

            // 5. 设置页更新说明 + 更新后弹窗（Markdown 渲染核验）
            const string sampleMarkdown = "# NetGuardian v1.8.2 更新说明\n\n本版本重点修复更新日志 Markdown 渲染、深色主题表格样式及多目标诊断误判。\n\n## 核心修复\n\n- **多目标上游判定修复**: 当本地 DNS 为 `223.5.5.5` 且仅 `1.1.1.1` 丢包时，不再误报整体上游故障。\n- **发布说明 Markdown 渲染**: 弹窗与设置页共用 `ReleaseNotesView`，支持标题、粗体、行内代码与列表。";
            PanelNavigationPresenter.Show(window, "SettingsPanel", localizer);
            using var updateSession = new UpdateSession(new SampleUpdateService(sampleMarkdown), new Version(1, 8, 1));
            updateSession.CheckAsync().GetAwaiter().GetResult();
            UpdatePresentation.Apply(window, updateSession, new Version(1, 8, 1), localizer, true);
            var notesExpander = (Expander)window.FindName("UpdateNotesExpander");
            notesExpander.IsExpanded = true;
            var settingsScroll = (ScrollViewer)window.FindName("SettingsScrollViewer");
            DesktopFixture.Layout(window, 1180, 760);
            settingsScroll.ScrollToEnd();
            window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
            window.UpdateLayout();
            var settingsNotesView = Assert.IsType<ReleaseNotesView>(window.FindName("UpdateNotesView"));
            Assert.DoesNotContain("##", settingsNotesView.GetPlainText());
            Assert.DoesNotContain("**", settingsNotesView.GetPlainText());
            SaveAuditPng(window, auditDir, $"v182-SettingsUpdateNotes-{theme}.png");

            var dialog = new ReleaseNotesDialog(localizer, new Version(1, 8, 2), sampleMarkdown)
            {
                Owner = window, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, ShowActivated = false
            };
            foreach (var res in window.Resources.MergedDictionaries)
                dialog.Resources.MergedDictionaries.Add(res);
            try
            {
                TestDesktopWindow.Show(dialog);
                dialog.UpdateLayout();
                var dlgNotes = Assert.Single(DesktopFixture.Descendants(dialog).OfType<ReleaseNotesView>());
                Assert.Contains(dlgNotes.Document!.Blocks, b => b is List);
                Assert.DoesNotContain("##", dlgNotes.GetPlainText());
                Assert.DoesNotContain("**", dlgNotes.GetPlainText());
                SaveAuditPng(dialog, auditDir, $"v182-ReleaseNotesDialog-{theme}.png");
            }
            finally { dialog.Close(); }

            // 6. DNS 设置页：宽窗口隐藏多余 > 行头，显示自动/手动 IPv4 来源；窄窗口自动恢复行头
            PanelNavigationPresenter.Show(window, "DnsPanel", localizer);
            var picker = (ComboBox)window.FindName("AdapterTargetComboBox");
            picker.ItemsSource = new[] { new { Name = "WLAN - Lab Wireless" } };
            picker.DisplayMemberPath = "Name";
            picker.SelectedIndex = 0;
            var dnsGrid = (DataGrid)window.FindName("DnsGrid");
            dnsGrid.ItemsSource = new[]
            {
                new { Adapter = "WLAN", Servers = "223.5.5.5, 223.6.6.6, fe80::5e02:14ff:feb6:c2a%20", Source = NetworkAdapterPresentation.DnsOriginText(DnsOriginKind.Static, localizer), Status = "链路已连接", LinkState = "Up" },
                new { Adapter = "以太网", Servers = "172.30.253.242, 172.30.253.241", Source = NetworkAdapterPresentation.DnsOriginText(DnsOriginKind.Automatic, localizer), Status = "链路未连接", LinkState = "Down" },
                new { Adapter = "vEthernet (Default Switch)", Servers = "fec0:0:0:ffff::1, fec0:0:0:ffff::2", Source = NetworkAdapterPresentation.DnsOriginText(DnsOriginKind.Unknown, localizer), Status = "链路已连接", LinkState = "Up" }
            };
            ((TextBlock)window.FindName("DnsCurrentText")).Text = string.Format(
                localizer.T("DnsCurrentAddresses"),
                "223.5.5.5, 223.6.6.6",
                NetworkAdapterPresentation.DnsOriginText(DnsOriginKind.Static, localizer));
            ((UIElement)window.FindName("DnsEmptyText")).Visibility = Visibility.Collapsed;
            DesktopFixture.Layout(window, 1180, 760);
            Assert.Equal("WLAN - Lab Wireless", ((TextBlock)window.FindName("DnsActionTarget")).Text);
            Assert.Equal(DataGridHeadersVisibility.Column, dnsGrid.HeadersVisibility);
            Assert.Equal(0d, dnsGrid.RowHeaderWidth);
            AssertDataGridHeadersMatchTheme(dnsGrid, expectedHeaderBg, expectedHeaderFg, $"DnsGrid-{theme}");
            SaveAuditPng(window, auditDir, $"v183-DnsPanel-{theme}.png");

            // 窄容器下 CompactColumns 生效时应自动恢复行头展开入口
            dnsGrid.Width = 420;
            dnsGrid.HorizontalAlignment = HorizontalAlignment.Left;
            DesktopFixture.Layout(window, 1180, 760);
            Assert.Equal(DataGridHeadersVisibility.All, dnsGrid.HeadersVisibility);
            Assert.Equal(36d, dnsGrid.RowHeaderWidth);
            dnsGrid.ClearValue(FrameworkElement.WidthProperty);
            dnsGrid.ClearValue(FrameworkElement.HorizontalAlignmentProperty);

            // IP 信息与综合报告页纯两列表无多余 > 行头
            var ipGrid = (DataGrid)window.FindName("IpInfoGrid");
            var reportGrid = (DataGrid)window.FindName("ReportGrid");
            Assert.Equal(DataGridHeadersVisibility.Column, ipGrid.HeadersVisibility);
            Assert.Equal(0d, ipGrid.RowHeaderWidth);
            Assert.Equal(DataGridHeadersVisibility.Column, reportGrid.HeadersVisibility);
            Assert.Equal(0d, reportGrid.RowHeaderWidth);
        }, theme);
    }

    [Fact]
    public void DnsOrigin_正确分类静态自动与未确认并支持中英文()
    {
        Assert.Equal(DnsOriginKind.Automatic, NetworkAdapterPresentation.ClassifyIpv4NameServerValue(null));
        Assert.Equal(DnsOriginKind.Automatic, NetworkAdapterPresentation.ClassifyIpv4NameServerValue("  "));
        Assert.Equal(DnsOriginKind.Static, NetworkAdapterPresentation.ClassifyIpv4NameServerValue("223.5.5.5,223.6.6.6"));
        Assert.Equal(DnsOriginKind.Static, NetworkAdapterPresentation.ClassifyIpv4NameServerValue("1.1.1.1"));
        Assert.Equal(DnsOriginKind.Unknown, NetworkAdapterPresentation.ClassifyIpv4NameServerValue("not-an-ip"));
        Assert.Equal(DnsOriginKind.Unknown, NetworkAdapterPresentation.ReadIpv4DnsOrigin("{invalid}", true));
        Assert.Equal(DnsOriginKind.Unknown, NetworkAdapterPresentation.ReadIpv4DnsOrigin(Guid.NewGuid().ToString("B"), false));

        var zh = new Localizer();
        var en = new Localizer();
        en.SetLanguage("en-US");
        Assert.Equal("自动 (IPv4)", NetworkAdapterPresentation.DnsOriginText(DnsOriginKind.Automatic, zh));
        Assert.Equal("手动 (IPv4)", NetworkAdapterPresentation.DnsOriginText(DnsOriginKind.Static, zh));
        Assert.Equal("Automatic (IPv4)", NetworkAdapterPresentation.DnsOriginText(DnsOriginKind.Automatic, en));
        Assert.Equal("Manual (IPv4)", NetworkAdapterPresentation.DnsOriginText(DnsOriginKind.Static, en));
    }

    private static void AssertDataGridHeadersMatchTheme(DataGrid grid, Color expectedBg, Color expectedFg, string context)
    {
        var headers = DesktopFixture.Descendants(grid).OfType<DataGridColumnHeader>()
            .Where(h => h.Column is not null && h.Visibility == Visibility.Visible)
            .OrderBy(h => h.Column.DisplayIndex)
            .ToArray();
        Assert.NotEmpty(headers);
        Assert.Equal(0d, grid.RowHeaderWidth);
        foreach (var header in headers)
        {
            var bg = Assert.IsType<SolidColorBrush>(header.Background);
            var fg = Assert.IsType<SolidColorBrush>(header.Foreground);
            Assert.True(bg.Color == expectedBg, $"{context} 列 [{header.Content}] 表头背景异常: 实际 {bg.Color}，期望 {expectedBg}");
            Assert.True(fg.Color == expectedFg, $"{context} 列 [{header.Content}] 表头文字色异常: 实际 {fg.Color}，期望 {expectedFg}");
        }
        var firstCell = DesktopFixture.Descendants(grid).OfType<DataGridCell>()
            .FirstOrDefault(c => c.Column == headers[0].Column && c.IsVisible);
        if (firstCell is not null)
        {
            var headerLeft = headers[0].TransformToAncestor(grid).Transform(new Point(0, 0)).X;
            var cellLeft = firstCell.TransformToAncestor(grid).Transform(new Point(0, 0)).X;
            Assert.True(Math.Abs(headerLeft - cellLeft) <= 2d, $"{context} 表头与单元格左边缘错位：header={headerLeft:F1}, cell={cellLeft:F1}");
        }
    }

    private static void SaveAuditPng(Window window, string? directory, string fileName)
    {
        if (string.IsNullOrWhiteSpace(directory)) return;
        Directory.CreateDirectory(directory);
        var width = Math.Max(1, (int)Math.Ceiling(window.ActualWidth));
        var height = Math.Max(1, (int)Math.Ceiling(window.ActualHeight));
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(directory, fileName));
        encoder.Save(stream);
        Assert.True(stream.Length > 0);
    }

    private sealed class SampleUpdateService(string markdownNotes) : IUpdateService
    {
        public Task<UpdateRelease?> CheckAsync(Version version, CancellationToken token) => Task.FromResult<UpdateRelease?>(new(
            new Version(1, 8, 2), markdownNotes, new Uri("https://github.com/Qiu220/NetGuardian/releases/tag/v1.8.2"),
            new UpdateAsset("NetGuardian-1.8.2-win-x64-Setup.exe", new Uri("https://github.com"), 12345678, null),
            new UpdateAsset("NetGuardian-1.8.2-win-x64-Setup.exe.sha256", new Uri("https://github.com"), 128, null)));

        public Task<DownloadedUpdate> DownloadAsync(UpdateRelease release, string directory, IProgress<UpdateProgress>? progress, CancellationToken token) =>
            Task.FromResult(new DownloadedUpdate(release.Version, "setup.exe", new string('a', 64)));
    }
}
