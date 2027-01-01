using System.IO;
using System.Windows;
using System.Windows.Controls;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Network;
using NetGuardian.Core.Portal;
using Wpf.Ui.Appearance;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Models;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public class ReportEvidenceTests
{
    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    public void 未测项目不能建议无需处理且报告保留真实故障(string language)
    {
        var text = new Localizer();
        text.SetLanguage(language);
        var report = new ConnectivityReport { State = NetworkState.DnsIssue, Probes = [new("DNS test", false)] };
        var rows = DiagnosticReportPresentation.Rows(report, text);
        Assert.Equal(text.T("TryDnsSettings"), rows.Single(r => r.Item == text.T("DnsTools")).Advice);
        var conclusion = DiagnosticReportPresentation.Conclusion(report, text);
        Assert.Contains(string.Format(text.T("ReportFailedProbes"), 1, 1), conclusion);
        Assert.Contains("HTTPS " + text.T("ReportUntested"), conclusion);
        var internet = rows.Single(r => r.Item == text.T("Internet"));
        Assert.NotEqual(text.T("NoActionNeeded"), internet.Advice);
        Assert.Equal(language == "en-US" ? "Not tested" : "未检测", internet.Result);
    }

    [Fact]
    public void 配置有效不等于凭据可用()
    {
        var profile = new WifiProfile { PortalAuth = Credentials() };
        Assert.True(profile.PortalAuth.CanAutoAuthenticate);
        var status = SelectedPortalPresentation.Status(profile, new Localizer());
        Assert.DoesNotContain("已就绪", status);
        Assert.Contains("已配置", status);
    }

    [Fact]
    public void 网关未回应不能推翻公网成功且轻量检测不声称测过解析()
    {
        var text = new Localizer();
        DiagnosticReportRow Row(ConnectivityReport report, string key) =>
            DiagnosticReportPresentation.Rows(report, text).Single(r => r.Item == text.T(key));
        var full = new ConnectivityReport
        {
            State = NetworkState.Healthy, Gateway = "192.0.2.1",
            Probes = [new("Gateway ping", false), new("DNS one", true), new("HTTPS one", true)]
        };
        Assert.Contains("1/3", DiagnosticReportPresentation.Conclusion(full, text));
        Assert.Contains("Ping", Row(full, "Gateway").Advice);
        Assert.Equal(text.T("NoActionNeeded"), Row(full, "HealthState").Advice);
        Assert.Equal(text.T("NoActionNeeded"), Row(full, "Internet").Advice);
        var light = new ConnectivityReport
        {
            IsLightweight = true, State = NetworkState.Healthy, Gateway = "192.0.2.1", Probes = [new("HTTPS one", true)]
        };
        Assert.Equal(text.T("ReportLight"), Row(light, "DnsTools").Advice);
        Assert.Contains("未检测", Row(light, "Gateway").Advice);
        var offline = new ConnectivityReport { State = NetworkState.WifiDisconnected };
        Assert.All(DiagnosticReportPresentation.Rows(offline, text), row => Assert.NotEqual(text.T("NoActionNeeded"), row.Advice));
        var failure = new ConnectivityReport
        {
            State = NetworkState.InternetIssue, Probes = [new("HTTPS a", true), new("HTTPS b", false), new("DNS a", true)]
        };
        Assert.Equal(text.T("CheckProxyOrIsp"), Row(failure, "Internet").Advice);
        Assert.Equal("1/2", Row(failure, "Internet").Result);
        Assert.Equal(text.T("NoActionNeeded"), Row(failure, "DnsTools").Advice);
    }

    [Fact]
    public async Task 同轮报告重绘保留代理路由且取消重测后不沿用上一轮证据()
    {
        var text = new Localizer();
        var session = new DiagnosticSession<DiagnosticReportSnapshot>();
        var first = Snapshot();
        await session.RunAsync(_ => Task.FromResult(first), () => { });
        var other = first with { Route = "adapter-b", Proxy = first.Proxy with { SystemProxyServer = "other.invalid" } };
        Assert.Contains("adapter-b", DiagnosticReportPresentation.Rows(other, text).Last().Result);
        text.SetLanguage("en-US");
        var rows = DiagnosticReportPresentation.Rows(session.Result!, text);
        Assert.Contains("adapter-a", rows.Last().Result);
        Assert.Contains("proxy.invalid", rows.Last().Result);
        Assert.DoesNotContain("other.invalid", rows.Last().Result);
        Assert.NotEqual(text.T("NoActionNeeded"), rows[^2].Advice);
        Assert.NotEqual(text.T("NoActionNeeded"), rows[^1].Advice);
        await session.RunAsync(_ => { session.Cancel(); return Task.FromResult(other); }, () => { });
        Assert.Equal(DiagnosticPhase.Cancelled, session.Phase);
        Assert.Null(session.Result);
    }

    [Theory]
    [InlineData(ApplicationTheme.Light, "zh-CN")]
    [InlineData(ApplicationTheme.Dark, "en-US")]
    public void 站点重测与网络说明在短窗可读(ApplicationTheme theme, string language)
    {
        DesktopFixture.Run(window =>
        {
            var text = new Localizer();
            text.SetLanguage(language);
            UiAuditCaptureTests.PopulateLabels(window, text);
            window.MinWidth = 960;
            window.MinHeight = 500;
            PanelNavigationPresenter.Show(window, "WebsiteToolsTab", text);
            ((Button)window.FindName("WebsiteCancelButton")).Visibility = Visibility.Collapsed;
            foreach (var name in new[] { "Apple", "GitHub", "Google", "YouTube" })
                ((Button)window.FindName("Website" + name + "Button")).Content = name;
            var input = (TextBox)window.FindName("WebsiteUrlTextBox");
            ((TextBlock)window.FindName("WebsiteStatusText")).Text = text.T("DiagnosticFailed");
            var retry = (Button)window.FindName("WebsiteRetryButton");
            MainWindow.BindWebsiteRetry(input, retry);
            input.Text = "  ";
            Assert.False(retry.IsEnabled);
            input.Text = "https://lab.invalid/";
            Assert.True(retry.IsEnabled);
            var apple = (Button)window.FindName("WebsiteAppleButton");
            Assert.Equal("Apple", MainWindow.WebsiteLabel("https://www.apple.com/", text, apple));
            Assert.Equal(text.T("CustomWebsite"), MainWindow.WebsiteLabel(input.Text, text, apple));
            MainWindow.ApplyDiagnosticRetry(retry, text.T("RetryWebsite"), DiagnosticPhase.Complete, failedResult: true);
            DesktopFixture.Layout(window, 960, 500);
            Assert.True(retry.IsVisible && retry.ActualHeight > 0);
            DesktopFixture.Save(window, $"retry-site-{theme}.png");
            var speed = (NetGuardian.App.Views.SpeedTestView)window.FindName("SpeedView");
            PanelNavigationPresenter.Show(window, "SpeedToolsTab", text);
            var session = new SpeedTestSession();
            session.Fail(session.Begin(), "429", true);
            speed.Update(session, text, TimeSpan.FromSeconds(1));
            DesktopFixture.Layout(window, 960, 500);
            UiTransitionWait.SettleWhileRendering(window);
            Assert.True(speed.StatusText.IsVisible);
            Assert.Contains(text.T("SpeedRateLimited"), speed.StatusText.Text);
            DesktopFixture.Save(window, $"speed-limited-{theme}.png");
            WifiWorkspacePresentation.DisplayTarget(window, text, null, false);
            ((TextBlock)window.FindName("PriorityListTitle")).Text = text.T("NearbyPriorityList");
            ((TextBlock)window.FindName("DragHintText")).Text = text.T("DoubleClickWifiHint");
            foreach (var selection in new[] { false, true })
            {
                var dialog = WifiWorkspacePresentation.CreateHelp(window, text, selection);
                dialog.WindowStartupLocation = WindowStartupLocation.Manual;
                dialog.Left = -20000;
                TestDesktopWindow.Show(dialog);
                try
                {
                    UiTransitionWait.Settle(dialog);
                    Assert.Equal(text.T(selection ? "WifiSelectionTitle" : "NearbyPriorityList"), dialog.Title);
                    var close = Assert.Single(DesktopFixture.Descendants(dialog).OfType<Button>(),
                        button => Equals(button.Content, text.T("Close")));
                    Assert.True(close.IsCancel && close.IsDefault);
                    DesktopFixture.Save(dialog, $"wifi-{(selection ? "unselected" : "help")}-{theme}.png");
                }
                finally { dialog.Close(); }
            }
        }, theme);
    }

    private static DiagnosticReportSnapshot Snapshot() => new(
        new ConnectivityReport
        {
            CurrentSsid = "Campus-Guest", State = NetworkState.DnsIssue, Ipv4 = "192.0.2.8", Gateway = "192.0.2.1",
            Probes = [new("Wi-Fi connection", true), new("IPv4", true), new("Gateway ping", false), new("DNS a", false)]
        }, new HostsFileSummary(0, [], false, "test"), new ProxyAndVpnSnapshot(true, "proxy.invalid", null,
            null, false, "localhost", [], [], DateTimeOffset.UtcNow), "adapter-a");

    [Fact]
    public void 文件检查不解密且用户目录和共享目录互不替代()
    {
        var text = new Localizer();
        var profile = new WifiProfile { PortalAuth = Credentials() };
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var user = new DpapiPortalCredentialStore(Path.Combine(root.FullName, "user"), false);
            var shared = new DpapiPortalCredentialStore(Path.Combine(root.FullName, "machine"), true);
            Directory.CreateDirectory(user.DirectoryPath);
            var file = Path.Combine(user.DirectoryPath, profile.PortalAuth.CredentialId + ".bin");
            File.WriteAllBytes(file, []);
            Assert.Contains("为空或不可读", SelectedPortalPresentation.Status(profile, text, user));
            File.WriteAllBytes(file, [1]);
            var status = SelectedPortalPresentation.Status(profile, text, user);
            Assert.Contains("未验证内容", status);
            Assert.Contains("用户配置", status);
            Assert.DoesNotContain(profile.PortalAuth.CredentialId!, status);
            var machine = SelectedPortalPresentation.Status(profile, text, shared);
            Assert.Contains("共享配置", machine);
            Assert.Contains("缺少凭据", machine);
            Assert.Contains("未能读取", SelectedPortalPresentation.Describe(profile.PortalAuth, text, loaded: false));
            Assert.Contains("已读取", SelectedPortalPresentation.Describe(profile.PortalAuth, text, loaded: true));
            profile.PortalAuth.Mode = PortalAuthMode.OneClickConsent;
            profile.PortalAuth.CredentialId = null;
            Assert.Contains("无需账号密码", SelectedPortalPresentation.Status(profile, text, shared));
            profile.PortalAuth.Paused = true;
            Assert.Contains("暂停", SelectedPortalPresentation.Status(profile, text, shared));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(ApplicationTheme.Light, "zh-CN")]
    [InlineData(ApplicationTheme.Dark, "zh-CN")]
    [InlineData(ApplicationTheme.Light, "en-US")]
    [InlineData(ApplicationTheme.Dark, "en-US")]
    public void 窄窗报告和认证状态实际渲染(ApplicationTheme theme, string language)
    {
        DesktopFixture.Run(window =>
        {
            var text = new Localizer();
            text.SetLanguage(language);
            UiAuditCaptureTests.PopulateLabels(window, text);
            window.MinWidth = 960;
            window.MinHeight = 560;
            PanelNavigationPresenter.Show(window, "ReportToolsTab", text);
            ((TabControl)window.FindName("ReportsTabs")).SelectedItem = window.FindName("DiagnosticReportTab");
            foreach (var key in new[] { "Item", "Result", "Advice" })
                ((DataGridColumn)window.FindName($"Report{key}Column")).Header = text.T(key);
            ((Button)window.FindName("ReportRunButton")).Content = text.T("RunDiagnosticReport");
            ((Button)window.FindName("ExportDiagnosticBundleButton")).Content = text.T("ExportDiagnosticBundleButton");
            var grid = (DataGrid)window.FindName("ReportGrid");
            grid.ItemsSource = DiagnosticReportPresentation.Rows(Snapshot(), text);
            ((TextBlock)window.FindName("ReportConclusion")).Text = DiagnosticReportPresentation.Conclusion(Snapshot().Report, text);
            ((TextBlock)window.FindName("ReportStatusText")).Text = "2027-01-01 10:00:00 · " + text.T("TryDnsSettings");
            DesktopFixture.Layout(window, 960, 640);
            UiTransitionWait.Settle(window);
            Assert.True(grid.IsVisible);
            Assert.Contains(DesktopFixture.Descendants(grid).OfType<TextBlock>(), b => b.Text == text.T("ReportUntested"));
            DesktopFixture.Save(window, $"evidence-report-{theme}-{language}.png");
            grid.ScrollIntoView(grid.Items[grid.Items.Count - 1]);
            UiTransitionWait.Settle(window);
            Assert.Contains(DesktopFixture.Descendants(grid).OfType<TextBlock>(), b => b.Text.Contains("adapter-a"));

            var config = Credentials();
            config.LastAuthenticatedAt = new DateTimeOffset(2026, 10, 12, 11, 10, 0, TimeSpan.Zero);
            var profile = new WifiProfile { Ssid = "Campus-Guest-Wireless-5GHz", PortalAuth = config };
            DesktopFixture.ShowPage(window, "WifiPanel");
            var profiles = (DataGrid)window.FindName("ProfileGrid");
            WifiPortalDetails.SetUiLanguage(profiles, language);
            profiles.ItemsSource = new[] { profile };
            profiles.SelectedItem = profile;
            ((TextBlock)window.FindName("CurrentWifiSelectionText")).Text = profile.Ssid;
            ((Button)window.FindName("EditSelectedPortalButton")).Content = text.T("EditPortalAuth");
            ((TextBlock)window.FindName("SelectedPortalStatusText")).Text = SelectedPortalPresentation.Status(profile, text,
                new DpapiPortalCredentialStore(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), true));
            DesktopFixture.Layout(window, 960, 680);
            var row = Assert.IsType<DataGridRow>(profiles.ItemContainerGenerator.ContainerFromIndex(0));
            row.DetailsVisibility = Visibility.Visible;
            row.BringIntoView();
            UiTransitionWait.Settle(window);
            Assert.Contains(DesktopFixture.Descendants(row).OfType<TextBlock>(), b => b.Text.Contains("2026-10-"));
            DesktopFixture.Save(window, $"evidence-wifi-{theme}-{language}.png");

            var dialog = new PortalAuthDialog(text, profile.Ssid, config, hasExistingCredential: false, machineScope: true)
            { Owner = window, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000 };
            foreach (var dictionary in window.Resources.MergedDictionaries) dialog.Resources.MergedDictionaries.Add(dictionary);
            dialog.Dispatcher.BeginInvoke(() =>
            {
                try
                {
                    dialog.UpdateLayout();
                    DesktopFixture.Save(dialog, $"evidence-portal-{theme}-{language}.png");
                }
                finally { dialog.Close(); }
            }, System.Windows.Threading.DispatcherPriority.ContextIdle);
            TestDesktopWindow.ShowDialog(dialog);
            Assert.Contains(DesktopFixture.Descendants(dialog).OfType<TextBlock>(), b =>
                b.Text == text.T("PortalAllowHttpCheck") && b.TextWrapping == TextWrapping.Wrap);
            Assert.Contains(DesktopFixture.Descendants(dialog).OfType<TextBlock>(),
                b => b.Text.Contains(text.T("PortalLoadFailed")) && b.Text.Contains(text.T("PortalShared")));
        }, theme);
    }

    private static PortalAuthConfig Credentials() => new()
    {
        Enabled = true, Ready = true, CredentialId = Guid.NewGuid().ToString("N"),
        AllowedOrigin = "https://portal.example.org", SubmitSelector = "#submit",
        UsernameSelector = "#account", PasswordSelector = "#password"
    };
}
