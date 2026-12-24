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
        Assert.True(WorkspaceAutoLoadPolicy.ShouldAutoPreviewDiagnosticReport(hasFullReport: false, isBusy: false, hasMonitorReport: true));
        Assert.False(WorkspaceAutoLoadPolicy.ShouldAutoPreviewDiagnosticReport(hasFullReport: true, isBusy: false, hasMonitorReport: true));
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
            DesktopFixture.Layout(window, width, height);
            UiTransitionWait.Settle(window);
            Assert.True(localCard.IsVisible && localGrid.IsVisible && localGrid.Items.Count == 7);
            Assert.False(publicGrid.IsVisible);
            Assert.True(status.IsVisible);
            if (language == "zh-CN") DesktopFixture.Save(window, $"ipinfo-public-failed-{theme}.png");
        }, theme);
    }
}
