using System.Windows;
using System.Windows.Controls;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Localization;
using Wpf.Ui.Appearance;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class AutoLoadAndIpInfoTests
{
    [Fact]
    public void 自动加载策略准确控制本地快照配置缓存无人值守节流与公网开关()
    {
        var t0 = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);

        Assert.True(WorkspaceAutoLoadPolicy.ShouldRefreshLocalSnapshot(null, -1, 0, t0));
        Assert.False(WorkspaceAutoLoadPolicy.ShouldRefreshLocalSnapshot(t0, 0, 0, t0.AddSeconds(2)));
        Assert.True(WorkspaceAutoLoadPolicy.ShouldRefreshLocalSnapshot(t0, 0, 0, t0.AddSeconds(5)));
        Assert.True(WorkspaceAutoLoadPolicy.ShouldRefreshLocalSnapshot(t0, 0, 1, t0.AddSeconds(1)));

        Assert.True(WorkspaceAutoLoadPolicy.ShouldRefreshConfigSnapshot(null, -1, 0, t0));
        Assert.False(WorkspaceAutoLoadPolicy.ShouldRefreshConfigSnapshot(t0, 0, 0, t0.AddSeconds(3)));
        Assert.True(WorkspaceAutoLoadPolicy.ShouldRefreshConfigSnapshot(t0, 0, 0, t0.AddSeconds(6)));
        Assert.True(WorkspaceAutoLoadPolicy.ShouldRefreshConfigSnapshot(t0, 0, 2, t0.AddSeconds(1)));

        Assert.True(WorkspaceAutoLoadPolicy.ShouldAutoRunUnattendedHealth(null, null, t0));
        Assert.False(WorkspaceAutoLoadPolicy.ShouldAutoRunUnattendedHealth(t0, null, t0.AddSeconds(45)));
        Assert.True(WorkspaceAutoLoadPolicy.ShouldAutoRunUnattendedHealth(t0, null, t0.AddSeconds(61)));
        Assert.False(WorkspaceAutoLoadPolicy.ShouldAutoRunUnattendedHealth(null, t0, t0.AddSeconds(15)));
        Assert.True(WorkspaceAutoLoadPolicy.ShouldAutoRunUnattendedHealth(null, t0, t0.AddSeconds(31)));

        Assert.False(WorkspaceAutoLoadPolicy.ShouldAutoQueryPublicIp(autoEnabled: false, hasValidCache: false, null, -1, 0, t0));
        Assert.False(WorkspaceAutoLoadPolicy.ShouldAutoQueryPublicIp(autoEnabled: true, hasValidCache: true, null, -1, 0, t0));
        Assert.True(WorkspaceAutoLoadPolicy.ShouldAutoQueryPublicIp(autoEnabled: true, hasValidCache: false, null, -1, 0, t0));
        Assert.False(WorkspaceAutoLoadPolicy.ShouldAutoQueryPublicIp(autoEnabled: true, hasValidCache: false, t0, 0, 0, t0.AddSeconds(10)));
        Assert.True(WorkspaceAutoLoadPolicy.ShouldAutoQueryPublicIp(autoEnabled: true, hasValidCache: false, t0, 0, 1, t0.AddSeconds(2)));

        Assert.True(WorkspaceAutoLoadPolicy.ShouldAutoPreviewQuality(QualityCheckPhase.Idle, hasMonitorReport: true));
        Assert.False(WorkspaceAutoLoadPolicy.ShouldAutoPreviewQuality(QualityCheckPhase.Running, hasMonitorReport: true));
        Assert.True(WorkspaceAutoLoadPolicy.ShouldAutoPreviewDiagnosticReport(hasFullReport: false, isBusy: false, DiagnosticPhase.Idle, hasMonitorReport: true));
        Assert.False(WorkspaceAutoLoadPolicy.ShouldAutoPreviewDiagnosticReport(hasFullReport: false, isBusy: false, DiagnosticPhase.Cancelled, hasMonitorReport: true));
        Assert.False(WorkspaceAutoLoadPolicy.ShouldAutoPreviewDiagnosticReport(hasFullReport: false, isBusy: false, DiagnosticPhase.Failed, hasMonitorReport: true));
        Assert.False(WorkspaceAutoLoadPolicy.ShouldAutoPreviewDiagnosticReport(hasFullReport: false, isBusy: true, DiagnosticPhase.Idle, hasMonitorReport: true));
        Assert.False(WorkspaceAutoLoadPolicy.ShouldAutoPreviewDiagnosticReport(hasFullReport: true, isBusy: false, DiagnosticPhase.Idle, hasMonitorReport: true));

        Assert.True(WorkspaceAutoLoadPolicy.ShouldLoadCachedWifi(null, -1, 0, t0));
        Assert.False(WorkspaceAutoLoadPolicy.ShouldLoadCachedWifi(t0, 0, 0, t0.AddSeconds(10)));
        Assert.True(WorkspaceAutoLoadPolicy.ShouldLoadCachedWifi(t0, 0, 0, t0.AddSeconds(16)));
        Assert.True(WorkspaceAutoLoadPolicy.ShouldLoadCachedWifi(t0, 0, 1, t0.AddSeconds(2)));
        // 完整实时扫描后第 20 秒重新进页：15 秒缓存窗口已过，但 60 秒实时扫描仍有效，禁止缓存覆盖完整列表。
        Assert.False(WorkspaceAutoLoadPolicy.ShouldLoadCachedWifi(t0, 0, t0, 0, 0, t0.AddSeconds(20)));
        Assert.True(WorkspaceAutoLoadPolicy.ShouldLoadCachedWifi(t0, 0, t0, 0, 0, t0.AddSeconds(61)));
        Assert.True(WorkspaceAutoLoadPolicy.ShouldLoadCachedWifi(t0, 0, t0, 0, 1, t0.AddSeconds(5)));

        Assert.False(WorkspaceAutoLoadPolicy.ShouldAutoScanWifi(false, false, null, -1, null, -1, 0, t0));
        Assert.False(WorkspaceAutoLoadPolicy.ShouldAutoScanWifi(true, peerSamplingActive: true, null, -1, null, -1, 0, t0));
        Assert.True(WorkspaceAutoLoadPolicy.ShouldAutoScanWifi(true, false, null, -1, null, -1, 0, t0));
        Assert.False(WorkspaceAutoLoadPolicy.ShouldAutoScanWifi(true, false, t0, 0, null, -1, 0, t0.AddSeconds(45)));
        Assert.True(WorkspaceAutoLoadPolicy.ShouldAutoScanWifi(true, false, t0, 0, null, -1, 0, t0.AddSeconds(61)));
        Assert.True(WorkspaceAutoLoadPolicy.ShouldAutoScanWifi(true, false, t0, 0, null, -1, 1, t0.AddSeconds(5)));
        Assert.False(WorkspaceAutoLoadPolicy.ShouldAutoScanWifi(true, false, null, -1, t0, 0, 0, t0.AddSeconds(15)));
        Assert.True(WorkspaceAutoLoadPolicy.ShouldAutoScanWifi(true, false, null, -1, t0, 0, 0, t0.AddSeconds(31)));
        Assert.True(WorkspaceAutoLoadPolicy.ShouldAutoScanWifi(true, false, null, -1, t0, 0, 1, t0.AddSeconds(5)));

        Assert.False(WorkspaceAutoLoadPolicy.ShouldAutoRunMultiTarget(autoEnabled: false, null, -1, null, -1, 0, t0));
        Assert.True(WorkspaceAutoLoadPolicy.ShouldAutoRunMultiTarget(autoEnabled: true, null, -1, null, -1, 0, t0));
        Assert.False(WorkspaceAutoLoadPolicy.ShouldAutoRunMultiTarget(autoEnabled: true, t0, 0, null, -1, 0, t0.AddSeconds(45)));
        Assert.True(WorkspaceAutoLoadPolicy.ShouldAutoRunMultiTarget(autoEnabled: true, t0, 0, null, -1, 0, t0.AddSeconds(61)));
        Assert.True(WorkspaceAutoLoadPolicy.ShouldAutoRunMultiTarget(autoEnabled: true, t0, 0, null, -1, 1, t0.AddSeconds(5)));
        Assert.False(WorkspaceAutoLoadPolicy.ShouldAutoRunMultiTarget(autoEnabled: true, null, -1, t0, 0, 0, t0.AddSeconds(15)));
        Assert.True(WorkspaceAutoLoadPolicy.ShouldAutoRunMultiTarget(autoEnabled: true, null, -1, t0, 0, 0, t0.AddSeconds(31)));
        Assert.True(WorkspaceAutoLoadPolicy.ShouldAutoRunMultiTarget(autoEnabled: true, null, -1, t0, 0, 1, t0.AddSeconds(5)));
    }

    private sealed record Row(string Name, string Value);

    [Theory]
    [InlineData(ApplicationTheme.Light, "zh-CN", 1180, 760)]
    [InlineData(ApplicationTheme.Dark, "zh-CN", 1180, 760)]
    [InlineData(ApplicationTheme.Dark, "en-US", 960, 560)]
    public void IP信息页分层展示本机网络与公网出口且公网失败不影响内网与路由器地址(
        ApplicationTheme theme, string language, double width, double height)
    {
        DesktopFixture.Run(window =>
        {
            var labels = new Localizer();
            labels.SetLanguage(language);
            UiAuditCaptureTests.PopulateLabels(window, labels);
            var tabs = (TabControl)window.FindName("ToolsTabControl");
            tabs.SelectedItem = window.FindName("IpInfoToolsTab");
            PanelNavigationPresenter.Show(window, "ToolsPanel", labels);

            var localGrid = (DataGrid)window.FindName("LocalIpInfoGrid");
            var publicGrid = (DataGrid)window.FindName("IpInfoGrid");
            var localCard = (FrameworkElement)window.FindName("LocalIpSectionCard");
            var otherExpander = (Expander)window.FindName("OtherAdaptersExpander");
            var otherText = (TextBlock)window.FindName("OtherAdaptersText");
            var autoBox = (CheckBox)window.FindName("IpInfoAutoQueryCheckBox");
            var status = (TextBlock)window.FindName("IpInfoStatusText");
            var updated = (TextBlock)window.FindName("LocalIpUpdatedText");

            autoBox.IsChecked = true;
            updated.Text = string.Format(labels.T("LocalIpUpdatedFormat"), "23:25:10");
            localGrid.ItemsSource = new[]
            {
                new Row(labels.T("LocalIpAdapterLabel"), "WLAN (Wi-Fi)"),
                new Row(labels.T("LocalIpIpv4Label"), "192.168.3.222/24"),
                new Row(labels.T("LocalIpGatewayLabel"), "192.168.3.1"),
                new Row(labels.T("LocalIpDnsLabel"), "192.168.3.1, 223.5.5.5"),
                new Row(labels.T("LocalIpIpv6Label"), labels.T("Ipv6NotAssigned")),
                new Row(labels.T("SystemProxyRowLabel"), "127.0.0.1:10808"),
                new Row(labels.T("ActiveVpnRowLabel"), "-")
            };
            otherExpander.Header = string.Format(labels.T("LocalIpOtherAdaptersHeader"), 1);
            otherText.Text = "vEthernet (Default Switch)  ·  IPv4: 172.19.240.1/20  ·  " + labels.T("Gateway") + ": " + labels.T("LocalIpGatewayNone");
            otherExpander.Visibility = Visibility.Visible;

            publicGrid.ItemsSource = new[]
            {
                new Row(labels.T("PublicIp"), "198.51.100.42"),
                new Row(labels.T("CountryRegion"), "Test (TS)"),
                new Row(labels.T("Isp"), "Example ISP"),
                new Row(labels.T("AutonomousSystem"), "AS64500"),
                new Row(labels.T("LastRefresh"), "2026-12-24 23:25:11")
            };
            status.Text = string.Format(labels.T("IpInfoQueryResultDetail"), "198.51.100.42", "2026-12-24 23:25:11", labels.T("IpInfoQueryCacheTag"));
            ((Button)window.FindName("IpInfoCancelButton")).Visibility = Visibility.Collapsed;

            window.MinWidth = width;
            window.MinHeight = height;
            DesktopFixture.Layout(window, width, height);
            UiTransitionWait.Settle(window);

            Assert.True(localCard.IsVisible);
            Assert.True(localGrid.IsVisible && localGrid.Items.Count == 7);
            Assert.True(publicGrid.IsVisible && publicGrid.Items.Count == 5);
            Assert.True(autoBox.IsVisible);
            Assert.Equal(DataGridHeadersVisibility.Column, localGrid.HeadersVisibility);
            Assert.Equal(0d, localGrid.RowHeaderWidth);
            DesktopFixture.Save(window, $"ipinfo-layered-{theme}-{language}.png");

            // 模拟公网查询失败：公网表清空并提示失败，但本机内网 IP 与默认网关（路由器）卡片必须保持完整可见
            publicGrid.ItemsSource = Array.Empty<Row>();
            status.Text = $"{labels.T("DiagnosticFailed")} All public IP providers failed.";
            var retry = (Button)window.FindName("IpInfoRetryButton");
            MainWindow.ApplyDiagnosticRetry(retry, labels.T("RetryIp"), DiagnosticPhase.Failed);
            DesktopFixture.Layout(window, width, height);
            UiTransitionWait.Settle(window);
            Assert.True(localCard.IsVisible && localGrid.IsVisible && localGrid.Items.Count == 7);
            Assert.False(publicGrid.IsVisible);
            Assert.True(status.IsVisible);
            if (language == "zh-CN") DesktopFixture.Save(window, $"ipinfo-public-failed-{theme}.png");
        }, theme);
    }

    [Theory]
    [InlineData(ApplicationTheme.Light, "zh-CN", 1180, 760)]
    [InlineData(ApplicationTheme.Dark, "zh-CN", 1180, 760)]
    [InlineData(ApplicationTheme.Dark, "en-US", 960, 560)]
    public void WiFi缓存提示与多目标自动检测开关在明暗主题及窄窗下完整可见(
        ApplicationTheme theme, string language, double width, double height)
    {
        DesktopFixture.Run(window =>
        {
            var labels = new Localizer();
            labels.SetLanguage(language);
            UiAuditCaptureTests.PopulateLabels(window, labels);

            // 1. 验证 Wi-Fi 页系统缓存提示与缓存网络列表渲染
            PanelNavigationPresenter.Show(window, "WifiPanel", labels);
            var nearbyGrid = (DataGrid)window.FindName("NearbyGrid");
            nearbyGrid.ItemsSource = new[]
            {
                new { Ssid = "Office-5G", SignalPercent = 88, Authentication = "WPA2-PSK", PriorityBadge = "—" },
                new { Ssid = "Lab-Guest", SignalPercent = 64, Authentication = "WPA2-PSK", PriorityBadge = "#1" }
            };
            ((TextBlock)window.FindName("NearbyEmptyText")).Visibility = Visibility.Collapsed;
            var cachedAt = string.Format(labels.T("WifiCachedAt"), "11:12:05");
            var cachedSummary = string.Format(labels.T("WifiCachedSummary"), 2);
            WifiWorkspacePresentation.ApplyScanStatus(window, cachedAt, cachedSummary, failed: false);

            window.MinWidth = width;
            window.MinHeight = height;
            DesktopFixture.Layout(window, width, height);
            UiTransitionWait.Settle(window);

            var caption = (TextBlock)window.FindName("WifiLastScanText");
            Assert.True(caption.IsVisible);
            Assert.Equal(cachedAt, caption.Text);
            Assert.Contains(cachedSummary, caption.ToolTip?.ToString() ?? "");
            DesktopFixture.Save(window, $"wifi-cached-{theme}-{language}.png");

            // 2. 验证多目标页顶部自动检测开关与结果表在明暗与 960 窄窗下无重叠、完整可见
            var tabs = (TabControl)window.FindName("ToolsTabControl");
            tabs.SelectedItem = window.FindName("MultiTargetToolsTab");
            PanelNavigationPresenter.Show(window, "ToolsPanel", labels);
            var view = (Views.MultiTargetDiagnosticView)window.FindName("MultiTargetView");
            view.ApplyLocalization(labels);
            view.SetAutoRun(true);
            var nowUtc = DateTimeOffset.UtcNow;
            var sampleReport = new Core.Diagnostics.MultiTargetDiagnosticReport(
                nowUtc.AddSeconds(-2),
                nowUtc,
                "WLAN",
                "192.168.31.1",
                [
                    new Core.Diagnostics.TargetDiagnosticOutcome(
                        new Core.Diagnostics.DiagnosticTargetSpec("192.168.31.1", "192.168.31.1", "192.168.31.1", Core.Diagnostics.DiagnosticTargetKind.Gateway),
                        "192.168.31.1", null,
                        new Core.Optimization.BurstPingResult("192.168.31.1", nowUtc, 10, 10, 0, 1.2, 2.4, 3.5, 3.8, 0.7, 0, 0, false, null, Core.Optimization.BurstPingRating.Excellent, []),
                        null, null, null),
                    new Core.Diagnostics.TargetDiagnosticOutcome(
                        new Core.Diagnostics.DiagnosticTargetSpec("223.5.5.5", "223.5.5.5", "223.5.5.5", Core.Diagnostics.DiagnosticTargetKind.DnsServer),
                        "223.5.5.5", null,
                        new Core.Optimization.BurstPingResult("223.5.5.5", nowUtc, 10, 10, 0, 11.5, 13.8, 16.4, 17.2, 1.4, 0, 0, false, null, Core.Optimization.BurstPingRating.Excellent, []),
                        null, null, null)
                ],
                Core.Diagnostics.FaultLayerConclusion.Healthy,
                ["MultiTargetHintHealthy"]);
            view.SetReport(sampleReport, labels);
            var hint = (TextBlock)view.FindName("ConclusionHintText");
            Assert.Contains("2", hint.Text);
            Assert.Contains(labels.T("MultiTargetLayerGateway"), hint.Text);
            Assert.Contains("DNS", hint.Text);
            Assert.DoesNotContain(labels.T("MultiTargetLayerPublic"), hint.Text);
            Assert.DoesNotContain(labels.T("MultiTargetLayerCustom"), hint.Text);
            Assert.Contains(hint.Text, view.RedactedSummary);
            Assert.DoesNotContain("192.168.31.1", view.RedactedSummary);

            DesktopFixture.Layout(window, width, height);
            UiTransitionWait.Settle(window);

            var autoBox = (CheckBox)view.FindName("AutoRunCheckBox");
            var runBtn = (Button)view.FindName("RunButton");
            Assert.True(autoBox.IsVisible);
            Assert.True(autoBox.IsChecked == true);
            var autoBounds = autoBox.TransformToAncestor(window).TransformBounds(new Rect(autoBox.RenderSize));
            var runBounds = runBtn.TransformToAncestor(window).TransformBounds(new Rect(runBtn.RenderSize));
            Assert.False(autoBounds.IntersectsWith(runBounds), $"自动检测开关与运行按钮重叠：{autoBounds} vs {runBounds}");
            Assert.InRange(autoBounds.Right, 1, window.ActualWidth);
            DesktopFixture.Save(window, $"multitarget-autoload-{theme}-{language}.png");
            foreach (var header in tabs.Items.Cast<TabItem>())
            {
                var item = (ContentPresenter)header.Template.FindName("HeaderLabel", header);
                Assert.True(header.ActualWidth - item.ActualWidth >= 10,
                    $"{header.Name}：可用间距 {header.ActualWidth - item.ActualWidth}，内边距 {header.Padding}");
            }

            var gateway = sampleReport.Outcomes[0];
            var dns = sampleReport.Outcomes[1];
            var silent = gateway with { Ping = gateway.Ping with { Received = 0, PacketLossPercent = 100 } };
            var reference = dns with { Spec = dns.Spec with { IsPublicReference = true } };
            void Display(params Core.Diagnostics.TargetDiagnosticOutcome[] outcomes)
            {
                var (conclusion, keys) = Core.Diagnostics.MultiTargetDiagnosticService.ClassifyFaultLayer(outcomes);
                view.SetReport(sampleReport with { Outcomes = outcomes, Conclusion = conclusion, HintKeys = keys }, labels);
            }
            Display(silent, reference);
            Assert.Contains(labels.T("MultiTargetHintGatewayIcmpBlocked"), hint.Text);
            Assert.Contains("1", hint.Text);
            Assert.DoesNotContain("2", hint.Text);
            Assert.Contains(hint.Text, view.RedactedSummary);
            var custom = dns with { Spec = dns.Spec with { Kind = Core.Diagnostics.DiagnosticTargetKind.CustomHost, Label = "private-app" } };
            Display(gateway, dns, custom);
            Assert.Contains("3", hint.Text);
            Assert.Contains(labels.T("MultiTargetLayerCustom"), hint.Text);
            Assert.DoesNotContain("private-app", view.RedactedSummary);
            Display(gateway, custom with { Ping = silent.Ping, HttpReachable = true, HttpStatusCode = 200 });
            Assert.Contains(labels.T("MultiTargetHintIcmpBlocked"), hint.Text);
            Display(gateway, custom with { Spec = custom.Spec with { PingHost = "test.invalid" }, ResolvedAddress = null });
            Assert.Contains(labels.T("MultiTargetHintDnsIssue"), hint.Text);
            Display();
            Assert.Equal(labels.T("MultiTargetHintNoTargets"), hint.Text);
            view.SetReport(null, labels);
            Assert.Empty(view.RedactedSummary);
        }, theme);
    }

    [Fact]
    public void 恢复等待状态提示准确区分暂停高风险冷却与设备故障持续时长()
    {
        var nowUtc = new DateTimeOffset(2026, 12, 25, 4, 0, 0, TimeSpan.Zero);
        var zh = new Localizer();
        zh.SetLanguage("zh-CN");
        var en = new Localizer();
        en.SetLanguage("en-US");
        var policy = new Core.Models.MonitorPolicy { EnableHighRiskRecovery = true, HighRiskAfterFailedRounds = 2 };

        Assert.Null(RecoveryWaitPresentation.BuildHint(
            Core.Models.NetworkState.Healthy, policy, 1, nowUtc.AddMinutes(-2), nowUtc.AddSeconds(90), null, nowUtc, zh));

        var cooldownZh = RecoveryWaitPresentation.BuildHint(
            Core.Models.NetworkState.AdapterFault, policy, 1, nowUtc.AddSeconds(-85), nowUtc.AddSeconds(125), null, nowUtc, zh);
        Assert.NotNull(cooldownZh);
        Assert.Contains("1 分 25 秒", cooldownZh);
        Assert.Contains("2 分 5 秒", cooldownZh);
        Assert.Contains("1/1", cooldownZh);

        var highRiskEn = RecoveryWaitPresentation.BuildHint(
            Core.Models.NetworkState.AdapterFault, policy, 1, nowUtc.AddMinutes(-4), nowUtc.AddSeconds(90), nowUtc.AddMinutes(26), nowUtc, en);
        Assert.NotNull(highRiskEn);
        Assert.Contains("4m", highRiskEn);
        Assert.Contains("26m", highRiskEn);

        policy.PauseRecoveryUntilUtc = nowUtc.AddMinutes(30);
        var pausedZh = RecoveryWaitPresentation.BuildHint(
            Core.Models.NetworkState.AdapterFault, policy, 0, nowUtc.AddSeconds(-30), null, null, nowUtc, zh);
        Assert.NotNull(pausedZh);
        Assert.Contains("暂停", pausedZh);
    }

    [Theory]
    [InlineData(ApplicationTheme.Light, "zh-CN", 1180, 760)]
    [InlineData(ApplicationTheme.Dark, "zh-CN", 1180, 760)]
    [InlineData(ApplicationTheme.Dark, "en-US", 960, 560)]
    public void 概览页设备故障冷却与持续时长提示在明暗主题及窄窗下完整可见(
        ApplicationTheme theme, string language, double width, double height)
    {
        DesktopFixture.Run(window =>
        {
            var labels = new Localizer();
            labels.SetLanguage(language);
            UiAuditCaptureTests.PopulateLabels(window, labels);
            PanelNavigationPresenter.Show(window, "StatusPanel", labels);

            var nowUtc = new DateTimeOffset(2026, 12, 25, 4, 0, 0, TimeSpan.Zero);
            var policy = new Core.Models.MonitorPolicy { EnableHighRiskRecovery = true, HighRiskAfterFailedRounds = 2 };
            var hint = RecoveryWaitPresentation.BuildHint(
                Core.Models.NetworkState.AdapterFault, policy, 1, nowUtc.AddSeconds(-85),
                nowUtc.AddSeconds(125), nowUtc.AddMinutes(27), nowUtc, labels);

            ((TextBlock)window.FindName("HealthStateText")).Text = labels.T("AdapterFault");
            AppThemePolicy.BindBrush((TextBlock)window.FindName("HealthStateText"), TextBlock.ForegroundProperty, "StatusDangerBrush");
            var summary = (TextBlock)window.FindName("SummaryText");
            summary.Text = $"MediaTek Wi-Fi 7 MT7925 Wireless LAN Card (Code 10) · {hint}";
            ((TextBlock)window.FindName("FailureStreakText")).Text = "5";
            ((TextBlock)window.FindName("NextCheckText")).Text = "8 s";

            window.MinWidth = width;
            window.MinHeight = height;
            DesktopFixture.Layout(window, width, height);
            UiTransitionWait.Settle(window);

            Assert.True(summary.IsVisible);
            var bounds = summary.TransformToAncestor(window).TransformBounds(new Rect(summary.RenderSize));
            Assert.InRange(bounds.Right, 1, window.ActualWidth);
            Assert.InRange(bounds.Bottom, 1, window.ActualHeight);
            DesktopFixture.Save(window, $"adapter-fault-wait-{theme}-{language}.png");
        }, theme);
    }

    [Theory]
    [InlineData(ApplicationTheme.Light, "zh-CN")]
    [InlineData(ApplicationTheme.Dark, "zh-CN")]
    [InlineData(ApplicationTheme.Dark, "en-US")]
    public void WiFi直连加密密码弹窗在明暗主题及双语下完整可见(ApplicationTheme theme, string language)
    {
        DesktopFixture.Run(window =>
        {
            var labels = new Localizer();
            labels.SetLanguage(language);
            var network = new Core.Models.WifiNetwork("Office-Secure-5G", 82, "WPA3-SAE", "AES/CCMP", true, true);
            var dialog = new AddWifiDialog(labels, network, authenticationOptions: ["Open", "WPA2-PSK", "WPA3-SAE"],
                connectMode: true, showAddToRecoveryOption: true)
            {
                Owner = window,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000,
                ShowActivated = false
            };
            foreach (var resources in window.Resources.MergedDictionaries)
                dialog.Resources.MergedDictionaries.Add(resources);
            try
            {
                TestDesktopWindow.Show(dialog);
                UiTransitionWait.Settle(dialog);
                Assert.Equal(labels.T("WifiConnectDialogTitle"), dialog.Title);
                Assert.False(dialog.AddToRecoveryList);
                var authBox = DesktopFixture.Descendants(dialog).OfType<ComboBox>().Single();
                Assert.False(authBox.IsEnabled);
                Assert.Equal("WPA3-SAE", dialog.Authentication);
                var primary = DesktopFixture.Descendants(dialog).OfType<Wpf.Ui.Controls.Button>()
                    .Single(b => b.IsDefault);
                Assert.Equal(labels.T("Connect"), primary.Content);
                Assert.False(primary.IsEnabled);
                var pwd = DesktopFixture.Descendants(dialog).OfType<Wpf.Ui.Controls.PasswordBox>().Single();
                // 纯空格密码与底层校验一致，不可提交。
                pwd.Password = "    ";
                UiTransitionWait.Settle(dialog);
                Assert.False(primary.IsEnabled);
                pwd.Password = "sample-pass-123";
                UiTransitionWait.Settle(dialog);
                Assert.True(primary.IsEnabled);
                DesktopFixture.Save(dialog, $"wifi-connect-dialog-{theme}-{language}.png");
            }
            finally { dialog.Close(); }
        }, theme);
    }

    [Theory]
    [InlineData(ApplicationTheme.Light, "zh-CN")]
    [InlineData(ApplicationTheme.Dark, "zh-CN")]
    [InlineData(ApplicationTheme.Light, "en-US")]
    [InlineData(ApplicationTheme.Dark, "en-US")]
    public void WiFi失败保留缓存与双端采样提示和更多菜单开关在明暗主题下完整可见(ApplicationTheme theme, string language)
    {
        DesktopFixture.Run(window =>
        {
            var labels = new Localizer();
            labels.SetLanguage(language);
            UiAuditCaptureTests.PopulateLabels(window, labels);
            PanelNavigationPresenter.Show(window, "WifiPanel", labels);

            var nearbyGrid = (DataGrid)window.FindName("NearbyGrid");
            nearbyGrid.ItemsSource = new[]
            {
                new { Ssid = "Redmi_9F56_5G", SignalPercent = 85, Authentication = "WPA2-PSK", PriorityBadge = "#1" }
            };
            ((TextBlock)window.FindName("NearbyEmptyText")).Visibility = Visibility.Collapsed;
            var summaryText = (TextBlock)window.FindName("WifiRecoverySummaryText");
            summaryText.Text = string.Format(labels.T("WifiRecoverySummary"), 1, 2, "—");

            // 1. 主动扫描失败但保留缓存且顶部附近可用显示横线
            var cachedAt = string.Format(labels.T("WifiCachedAt"), "15:10:02");
            var failDetail = string.Format(labels.T("WifiCachedAfterScanFailureSummary"), 1, "无线网卡实时扫描等待超时。");
            WifiWorkspacePresentation.ApplyScanStatus(window, cachedAt, failDetail, failed: true);
            var autoScanItem = (MenuItem)window.FindName("AutoScanWifiMenuItem");
            autoScanItem.IsChecked = true;

            window.MinWidth = 1180;
            window.MinHeight = 760;
            DesktopFixture.Layout(window, 1180, 760);
            UiTransitionWait.Settle(window);

            var caption = (TextBlock)window.FindName("WifiLastScanText");
            Assert.Contains("—", summaryText.Text);
            Assert.Contains(failDetail, caption.ToolTip?.ToString() ?? "");
            DesktopFixture.Save(window, $"wifi-scan-failed-cached-{theme}-{language}.png");

            // 1b. 展开「更多」菜单并验证收口后的“验证并加入恢复列表”与“进入页面自动扫描”均完整可见且主栏无“添加选中”按钮
            Assert.Null(window.FindName("AddSelectedButton"));
            var moreButton = (Button)window.FindName("WifiMoreButton");
            WifiWorkspacePresentation.DisplayTarget(window, labels, "Wifi-Lab-ABCDEF-0123456789", false);
            var moreMenu = moreButton.ContextMenu!;
            moreMenu.PlacementTarget = moreButton;
            moreMenu.StaysOpen = true;
            try
            {
                // 菜单在独立的弹出窗口中，主窗口布局稳定不能证明菜单项已呈现。
                var addItem = (MenuItem)moreMenu.Items[2];
                using var frames = new UiTransitionWait.FrameRequests(window);
                moreMenu.IsOpen = true;
                Assert.True(UiTransitionWait.UntilFrame(() =>
                    moreMenu.IsOpen && moreMenu.IsVisible && moreMenu.IsArrangeValid &&
                    addItem.IsVisible && addItem.ActualHeight > 0 &&
                    autoScanItem.IsVisible && autoScanItem.ActualHeight > 0, 3000),
                    $"菜单打开={moreMenu.IsOpen}，添加项可见={addItem.IsVisible}，自动扫描可见={autoScanItem.IsVisible}");
                Assert.Contains("Wifi-Lab-ABCDEF-0123456789", ((TextBlock)((MenuItem)moreMenu.Items[0]).Header).Text);
                Assert.True(addItem.IsVisible);
                Assert.Equal(labels.T("AddSelected"), addItem.Header);
                Assert.True(autoScanItem.IsVisible);
                Assert.Equal(labels.T("AutoScanWifiOnOpen"), autoScanItem.Header);
                var previewDir = Environment.GetEnvironmentVariable("NETGUARDIAN_DESKTOP_PREVIEW_DIR");
                if (!string.IsNullOrWhiteSpace(previewDir) && moreMenu.ActualWidth > 0 && moreMenu.ActualHeight > 0)
                {
                    var bounds = System.Windows.Media.VisualTreeHelper.GetDescendantBounds(moreMenu);
                    var width = Math.Max(1, (int)Math.Ceiling(bounds.Width + 16));
                    var height = Math.Max(1, (int)Math.Ceiling(bounds.Height + 16));
                    var dv = new System.Windows.Media.DrawingVisual();
                    using (var dc = dv.RenderOpen())
                    {
                        var bg = (System.Windows.Media.Brush)window.FindResource("ApplicationBackgroundBrush");
                        dc.DrawRectangle(bg, null, new Rect(0, 0, width, height));
                        var brush = new System.Windows.Media.VisualBrush(moreMenu) { Stretch = System.Windows.Media.Stretch.None };
                        dc.DrawRectangle(brush, null, new Rect(8, 8, bounds.Width, bounds.Height));
                    }
                    var menuBitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
                        width, height, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                    menuBitmap.Render(dv);
                    var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(menuBitmap));
                    System.IO.Directory.CreateDirectory(previewDir);
                    using var stream = System.IO.File.Create(System.IO.Path.Combine(previewDir, $"wifi-more-menu-{theme}-{language}.png"));
                    encoder.Save(stream);
                }
            }
            finally
            {
                moreMenu.IsOpen = false;
                moreMenu.StaysOpen = false;
            }

            // 2. 双端诊断采样期间停留在只读缓存提示
            var peerSummary = string.Format(labels.T("WifiCachedPeerActiveSummary"), 1);
            WifiWorkspacePresentation.ApplyScanStatus(window, cachedAt, peerSummary, failed: false);
            DesktopFixture.Layout(window, 1180, 760);
            UiTransitionWait.Settle(window);
            Assert.Contains(peerSummary, caption.ToolTip?.ToString() ?? "");
            if (language == "zh-CN" && theme == ApplicationTheme.Dark)
                DesktopFixture.Save(window, "wifi-peer-active-cached-Dark.png");
        }, theme);
    }
}
