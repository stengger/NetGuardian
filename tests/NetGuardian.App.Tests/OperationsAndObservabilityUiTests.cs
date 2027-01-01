using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Shapes;
using NetGuardian.App.Presentation;
using NetGuardian.App.Views;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Logging;
using NetGuardian.Core.Models;
using NetGuardian.Core.Network;
using NetGuardian.Core.Notifications;
using NetGuardian.Core.Wifi;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class OperationsAndObservabilityUiTests
{
    [Fact]
    public void CurrentWifiPresentation_AppendsRadioBandChannelRateAndBssid()
    {
        var info = new WifiConnectionInfo(
            ReadSucceeded: true,
            Connected: true,
            Ssid: "Campus-5G",
            AdapterName: "WLAN",
            SignalPercent: 92,
            Authentication: "WPA2-Personal",
            Encryption: "CCMP",
            Ipv4: "10.0.0.15",
            Bssid: "aa:bb:cc:11:22:33",
            RadioType: "802.11ax",
            Band: "5 GHz",
            Channel: 149,
            ReceiveRateMbps: 866.7,
            TransmitRateMbps: 780);

        var view = CurrentWifiPresentation.Create(info, new Localizer());
        Assert.Equal("Campus-5G", view.Name);
        Assert.Contains("5 GHz Ch149", view.Details);
        Assert.Contains("802.11ax", view.Details);
        Assert.Contains("866.7/780 Mbps", view.Details);
        Assert.Contains("aa:bb:cc:11:22:33", view.Details);
    }

    [Fact]
    public void 守护页配置远程告警且报告页导出诊断包并保留弹窗保存逻辑()
    {
        DesktopFixture.Run(window =>
        {
            DesktopFixture.ShowPage(window, "PolicyPanel");
            DesktopFixture.Layout(window, 1178, 758);
            var supportCard = (FrameworkElement)window.FindName("RemoteAlertsCard");
            Assert.True(supportCard.IsVisible);
            Assert.Contains((DependencyObject)window.FindName("ConfigureAlertsButton"), DesktopFixture.Descendants(supportCard));
            DesktopFixture.ShowPage(window, "ReportToolsTab");
            window.UpdateLayout();
            Assert.True(((FrameworkElement)window.FindName("ExportDiagnosticBundleButton")).IsVisible);
            Assert.False(supportCard.IsVisible);

            var localizer = new Localizer();
            var svc = new AlertNotificationService(System.IO.Path.Combine(System.IO.Path.GetTempPath(), Guid.NewGuid().ToString("N")));
            var initial = new NotificationSettings { Channel = NotificationChannelType.GenericWebhook };
            var dialog = new NotificationSettingsDialog(initial, localizer, svc, "Lab-WiFi")
            {
                Owner = window,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000
            };
            foreach (var dictionary in window.Resources.MergedDictionaries)
            {
                dialog.Resources.MergedDictionaries.Add(dictionary);
            }

            Exception? failure = null;
            dialog.Dispatcher.BeginInvoke(() =>
            {
                try
                {
                    dialog.EnableCheckBox.IsChecked = true;
                    dialog.ChannelComboBox.SelectedIndex = 2; // Feishu
                    dialog.WebhookUrlTextBox.Text = "https://open.feishu.cn/open-apis/bot/v2/hook/test-1234";
                    dialog.SaveButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                }
                catch (Exception ex)
                {
                    failure = ex;
                    dialog.DialogResult = false;
                }
            });

            var ok = TestDesktopWindow.ShowDialog(dialog);
            if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();

            Assert.True(ok);
            Assert.True(dialog.ResultSettings.Enabled);
            Assert.Equal(NotificationChannelType.Feishu, dialog.ResultSettings.Channel);
            Assert.Contains("hook/test-1234", dialog.ResultSettings.WebhookUrl);

            // 无法解密历史 Webhook 密文时，弹窗应展示明确提示，用户重新输入保存后清除不可读状态。
            var unreadable = new NotificationSettings
            {
                Enabled = false,
                Channel = NotificationChannelType.WeCom,
                WebhookUrl = string.Empty,
                WebhookSecretUnreadable = true,
                PreservedProtectedWebhookUrl = "dpapi:v1:invalid"
            };
            var warnDialog = new NotificationSettingsDialog(unreadable, localizer, svc, "Lab-WiFi")
            {
                Owner = window,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000
            };
            foreach (var dictionary in window.Resources.MergedDictionaries)
            {
                warnDialog.Resources.MergedDictionaries.Add(dictionary);
            }
            Assert.Contains("无法", warnDialog.CredentialWarning.Text);
            Assert.False(warnDialog.SaveButton.IsEnabled);

            Exception? warnFailure = null;
            warnDialog.Dispatcher.BeginInvoke(() =>
            {
                try
                {
                    warnDialog.WebhookUrlTextBox.Text = "https://qyapi.weixin.qq.com/cgi-bin/webhook/send?key=fresh";
                    warnDialog.Dispatcher.BeginInvoke(() =>
                    {
                        var confirm = warnDialog.OwnedWindows.OfType<FluentConfirmationDialog>().Single();
                        try
                        {
                            var buttons = DesktopFixture.Descendants(confirm).OfType<Button>().ToList();
                            Assert.True(buttons.Single(b => b.IsCancel).IsDefault);
                            Assert.Contains(DesktopFixture.Descendants(confirm).OfType<TextBlock>(), b => b.Text.Contains("0 条"));
                            Assert.Contains(DesktopFixture.Descendants(confirm).OfType<TextBlock>(), b => b.Text.Contains("替换原接收目标"));
                            DesktopFixture.Save(confirm, "alert-replace.png");
                            buttons.Single(b => Equals(b.Content, localizer.T("AlertReplace")))
                                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        }
                        catch (Exception ex) { warnFailure = ex; confirm.Close(); warnDialog.Close(); }
                    }, System.Windows.Threading.DispatcherPriority.ContextIdle);
                    warnDialog.SaveButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                }
                catch (Exception ex)
                {
                    warnFailure = ex;
                    warnDialog.DialogResult = false;
                }
            });
            var warnOk = TestDesktopWindow.ShowDialog(warnDialog);
            if (warnFailure is not null) ExceptionDispatchInfo.Capture(warnFailure).Throw();
            Assert.True(warnOk);
            Assert.False(warnDialog.ResultSettings.WebhookSecretUnreadable);
            Assert.Equal("https://qyapi.weixin.qq.com/cgi-bin/webhook/send?key=fresh", warnDialog.ResultSettings.WebhookUrl);
        });
    }

    [Fact]
    public void IncidentTimelineView_RendersSlaMetricsAndLatencyPolyline()
    {
        DesktopFixture.Run(window =>
        {
            DesktopFixture.ShowPage(window, "IncidentPanel");
            var host = (ContentControl)window.FindName("IncidentViewHost");
            var view = new IncidentTimelineView();
            host.Content = view;
            DesktopFixture.Layout(window, 1180, 760);

            var now = DateTimeOffset.Now;
            var sla7 = new NetworkSlaSummary(7, 2, 2, 99.55, 8.5, 12.0, 100.0,
                [new SsidStabilityStat("Dorm-5G", 2, 2, 8.5)], ObservedSeconds: 302400, CoveragePercent: 50);
            var sla30 = new NetworkSlaSummary(30, 3, 3, 99.82, 9.0, 12.0, 100.0, [], ObservedSeconds: 259200, CoveragePercent: 10);
            var trend = new QualityTrendSummary(3, 38.0, 95.0, 88.0,
            [
                new QualityTrendPoint(now.AddMinutes(-10), 32, 8, 2, 86, "Dorm-5G", true),
                new QualityTrendPoint(now.AddMinutes(-5), 38, 10, 3, 88, "Dorm-5G", true),
                new QualityTrendPoint(now, 98, 14, 4, 90, "Dorm-5G", true)
            ]);

            view.ShowIncidents([]);
            view.ShowObservability(sla7, sla30, trend);
            view.UpdateLayout();

            var obs7d = (TextBlock)view.FindName("Obs7dValue");
            var obs30d = (TextBlock)view.FindName("Obs30dValue");
            var mttr = (TextBlock)view.FindName("ObsMttrValue");
            var ranking = (TextBlock)view.FindName("ObsWifiRankingText");
            var polyline = (Polyline)view.FindName("LatencyTrendLine");

            Assert.Equal("99.55%", obs7d.Text);
            Assert.Equal("99.82%", obs30d.Text);
            Assert.Contains("8.5", mttr.Text);
            Assert.Contains("Dorm-5G", ranking.Text);
            Assert.Equal(3, polyline.Points.Count);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 无观测显示数据不足并标明覆盖率与未知结果(bool english)
    {
        DesktopFixture.Run(window =>
        {
            var host = (ContentControl)window.FindName("IncidentViewHost");
            var view = new IncidentTimelineView();
            host.Content = view;
            view.SetLanguage(english);
            var sla = NetworkObservabilityAnalyzer.ComputeSla([], 7);
            view.ShowObservability(sla, sla, new QualityTrendSummary(0, null, null, null, []));
            Assert.Equal(english ? "Insufficient data" : "暂无足够数据", ((TextBlock)view.FindName("Obs7dValue")).Text);
            var coverage = Assert.IsType<TextBlock>(view.FindName("Obs7dCoverageText"));
            Assert.Contains("0.00%", coverage.Text);
            var thirty = Assert.IsType<TextBlock>(view.FindName("Obs30dCoverageText"));
            void Update(double seconds, double fraction)
            {
                var sample = sla with { AvailabilityPercent = 100, ObservedSeconds = seconds, CoveragePercent = fraction };
                view.ShowObservability(sample, sample, new QualityTrendSummary(0, null, null, null, []));
            }
            Update(0, 0);
            Assert.Equal(english ? "Insufficient data" : "暂无足够数据", view.Obs7dValue.Text);
            Update(36, 0.0014);
            Assert.Equal(english ? "Low coverage" : "观测不足", view.Obs7dValue.Text);
            Assert.Contains("100.00%", coverage.Text);
            Assert.Contains(english ? "36 s" : "36 秒", coverage.Text);
            Assert.Contains("<0.01%", thirty.Text);
            Assert.Contains(english ? "Limited" : "样本有限", thirty.Text);
            Update(7200, 1.19);
            Assert.Contains("100.00%", coverage.Text);
            Assert.Contains(english ? "2 h" : "2 小时", coverage.Text);
            Assert.Contains(english ? "Limited" : "样本有限", coverage.Text);
            Update(30240, 5);
            Assert.Equal("100.00%", view.Obs7dValue.Text);
            Update(604800, 100);
            Assert.Contains(english ? "7 d" : "7 天", coverage.Text);
            Assert.DoesNotContain(english ? "Limited" : "样本有限", coverage.Text);
            view.ShowObservability(sla, sla, new QualityTrendSummary(0, null, null, null, []));
            Assert.Contains(english ? "unknown" : "结果未知", ((TextBlock)view.FindName("ObsRecoveryOutcomesText")).Text);
            Assert.Contains(english ? "observed" : "已观测", ((TextBlock)view.FindName("Obs7dLabel")).Text);
            DesktopFixture.ShowPage(window, "IncidentPanel");
            DesktopFixture.Layout(window, 1040, 660);
            Assert.True(coverage.ActualHeight > 0);
            DesktopFixture.Save(window, english ? "观测覆盖-英文.png" : "观测覆盖-中文.png");
        });
    }

    [Fact]
    public void MainWindow_FormatsProxyVpnBannerAndSavesOpsPolicy()
    {
        DesktopFixture.Run(window =>
        {
            var snap = new ProxyAndVpnSnapshot(
                SystemProxyEnabled: true,
                SystemProxyServer: "127.0.0.1:7890",
                SystemProxyOverride: "localhost",
                AutoConfigUrl: null,
                LocalProxyReachable: true,
                LocalProxyEndpoint: "127.0.0.1:7890",
                EnvironmentProxies: [],
                ActiveVpnInterfaces: [new DetectedVpnInterface("Clash", "Clash Tunnel", "Unknown", ["198.18.0.1"])],
                CapturedAtUtc: DateTimeOffset.UtcNow);

            var localizer = new Localizer();
            var bannerText = ProxyVpnPresentation.FormatBanner(snap, "WLAN", localizer);
            var proxyRowText = ProxyVpnPresentation.FormatSystemProxyValue(snap, localizer);
            var vpnRowText = ProxyVpnPresentation.FormatVpnValue(snap, localizer);
            Assert.Contains("127.0.0.1:7890", bannerText);
            Assert.Contains("Clash", bannerText);
            Assert.Contains("WLAN", bannerText);
            Assert.Contains("127.0.0.1:7890", proxyRowText);
            Assert.Contains("Clash (198.18.0.1)", vpnRowText);

            var detail = new AdapterExtendedDetail(
                InterfaceId: "if-1",
                Name: "WLAN",
                IsDefaultIpv4Route: true,
                Ipv4Metric: 25,
                MacAddress: "AA:BB:CC:11:22:33",
                LinkSpeedMbps: 866.7,
                Mtu: 1500,
                Ipv6Addresses: ["240e::1"],
                DhcpEnabled: true,
                DhcpServer: "192.168.1.1",
                DhcpLeaseRemaining: TimeSpan.FromHours(12));
            var detailText = ProxyVpnPresentation.FormatAdapterDetail(detail, localizer);
            Assert.Contains("AA:BB:CC:11:22:33", detailText);
            Assert.Contains("1500", detailText);
            Assert.Contains("192.168.1.1", detailText);

            var adapterBanner = (TextBlock)window.FindName("AdapterProxyVpnText");
            var adapterDetail = (TextBlock)window.FindName("AdapterDetailText");
            adapterBanner.Text = bannerText;
            adapterDetail.Text = detailText;
            Assert.Null(window.FindName("IpProxyVpnBanner"));

            DesktopFixture.ShowPage(window, "PolicyPanel");
            DesktopFixture.Layout(window, 1180, 760);
            Assert.NotNull(window.FindName("PolicyOpsCard"));
            Assert.NotNull(window.FindName("PauseRecoveryButton"));
            Assert.NotNull(window.FindName("EnablePrimaryFailbackCheckBox"));
        });
    }
}
