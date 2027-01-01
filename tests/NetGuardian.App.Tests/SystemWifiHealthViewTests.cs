using System.Windows;
using System.Windows.Controls;
using NetGuardian.App.Presentation;
using NetGuardian.App.Views;
using NetGuardian.Core.Diagnostics;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Models;
using NetGuardian.Core.Portal;
using NetGuardian.Core.Runtime;
using NetGuardian.Core.Settings;
using Wpf.Ui.Appearance;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class SystemWifiHealthViewTests
{
    [Theory]
    [InlineData("zh-CN", ApplicationTheme.Dark)]
    [InlineData("en-US", ApplicationTheme.Dark)]
    [InlineData("zh-CN", ApplicationTheme.Light)]
    [InlineData("en-US", ApplicationTheme.Light)]
    public async Task 无人值守卡片和脱敏摘要共享证据(string language, ApplicationTheme theme)
    {
        var env = new Machine();
        var service = new UnattendedHealthCheckService(env, () => env.Now);
        var reports = new List<UnattendedHealthReport>();
        foreach (var expected in new[] { HealthCheckSeverity.Healthy, HealthCheckSeverity.Warning, HealthCheckSeverity.Error, HealthCheckSeverity.Unknown })
        {
            env.Prepare(expected);
            var report = await service.RunAsync(new());
            Assert.Equal(expected, report.Items[2].Severity);
            reports.Add(report);
        }

        DesktopFixture.Run(window =>
        {
            var text = new Localizer();
            text.SetLanguage(language);
            window.MinWidth = 960;
            window.MinHeight = 500;
            DesktopFixture.SetLabels(window, text);
            ((TabItem)window.FindName("MultiTargetToolsTab")).Header = text.T("MultiTargetTab");
            ((TabItem)window.FindName("UnattendedHealthToolsTab")).Header = text.T("HealthTab");
            ((TabItem)window.FindName("PeerToolsTab")).Header = text.T("PeerTab");
            ((ContentControl)window.FindName("OptimizationNavButton")).Content = text.T("OptimizationWorkspace");
            PanelNavigationPresenter.Show(window, "UnattendedHealthToolsTab", text);
            var view = Assert.IsType<UnattendedHealthView>(window.FindName("UnattendedHealthView"));
            view.ApplyLocalization(text);
            var scroll = (ScrollViewer)view.FindName("ResultsScrollViewer");
            var list = (ItemsControl)view.FindName("ResultsList");
            foreach (var report in reports)
            {
                var wifi = report.Items[2];
                var small = wifi.Severity is HealthCheckSeverity.Error or HealthCheckSeverity.Unknown;
                void Layout() => DesktopFixture.Layout(window, small ? 960 : 1040, small ? 500 : 660);
                view.SetReport(report, text);
                Layout();
                UiTransitionWait.Settle(window);
                if (wifi.Severity == HealthCheckSeverity.Healthy)
                {
                    scroll.ScrollToTop();
                    Layout();
                    DesktopFixture.Save(window, $"top-{language}-{theme}.png");
                }
                var row = Assert.Single(list.Items.Cast<HealthDisplayRow>(), item => item.TitleText == text.T(wifi.TitleKey));
                Assert.Equal(wifi.FormatSummary(text), row.Summary);
                Assert.Contains(row.Summary, view.RedactedSummary);
                Assert.Contains(report.Items[1].FormatSummary(text), view.RedactedSummary);
                Assert.DoesNotContain("Private", view.RedactedSummary);
                Assert.DoesNotContain("HealthWifi", view.RedactedSummary);
                if (language == "en-US") Assert.DoesNotMatch(@"[\u4e00-\u9fff]", view.RedactedSummary);
                var item = (FrameworkElement)list.ItemContainerGenerator.ContainerFromItem(row);
                scroll.ScrollToVerticalOffset(item.TranslatePoint(new Point(), (UIElement)scroll.Content).Y);
                Layout();
                Assert.Equal(small ? 500 : 660, window.ActualHeight);
                Assert.True(scroll.ViewportHeight >= item.ActualHeight - 8,
                    $"无法完整查看网络体检卡片，结果区域 {scroll.ViewportHeight}，卡片高度 {item.ActualHeight - 8}");
                Assert.InRange(scroll.ScrollableWidth, 0, 1);
                DesktopFixture.Save(window, $"wifi-{language}-{theme}-{wifi.Severity}.png");
                item.BringIntoView(new Rect(0, item.ActualHeight - 2, 1, 1));
                Layout();
                Assert.InRange(item.TranslatePoint(new Point(0, item.ActualHeight - 2), scroll).Y, 0, scroll.ActualHeight + 1);
                if (wifi.Severity == HealthCheckSeverity.Unknown)
                {
                    var expander = (Expander)view.FindName("RemoteAppsExpander");
                    expander.IsExpanded = true;
                    Layout();
                    UiTransitionWait.Settle(window);
                    scroll.ScrollToVerticalOffset(item.TranslatePoint(new Point(), (UIElement)scroll.Content).Y);
                    Layout();
                    Assert.True(scroll.ViewportHeight >= item.ActualHeight - 8);
                    Assert.InRange(item.TranslatePoint(new Point(), scroll).Y, -1, 2);
                    expander.IsExpanded = false;
                }
            }
        }, theme);
    }

    private sealed class Machine : IUnattendedHealthEnvironment
    {
        public DateTimeOffset Now { get; } = new(2026, 12, 25, 5, 45, 0, TimeSpan.Zero);
        private readonly AppSettings _settings = new()
        {
            Profiles = Enumerable.Range(0, 4).Select(n => new WifiProfile { Ssid = "PrivateWifi-" + n }).ToList()
        };
        private GuardianStatus? _status;
        public void Prepare(HealthCheckSeverity severity)
        {
            foreach (var p in _settings.Profiles) p.PortalAuth = null;
            if (severity == HealthCheckSeverity.Warning)
            {
                foreach (var p in _settings.Profiles) p.PortalAuth = new()
                {
                    Enabled = true, Ready = true, CredentialId = Guid.NewGuid().ToString("N"),
                    AllowedOrigin = "https://portal.invalid", SubmitSelector = "submit", UsernameSelector = "user", PasswordSelector = "pass"
                };
                _settings.Profiles[3].PortalAuth!.Paused = true;
            }
            var names = _settings.Profiles.Select(p => p.Ssid).Take(severity == HealthCheckSeverity.Error ? 1 : 4).ToArray();
            var state = 0;
            _status = new(4321, Now.AddMinutes(-10), Now.AddSeconds(-5), "Monitoring", false, RunAccountKind: "SYSTEM",
                WifiInventory: GuardianWifiInventory.Capture(_settings, new(severity != HealthCheckSeverity.Unknown, names),
                    Now.AddSeconds(-15), _ => (PortalCredentialFileState)state++));
        }

        public bool IsCurrentProcessAdministrator() => false;
        public bool IsProtectedInstallPath(string? executePath) => true;
        public MachineSettingsReadResult ReadMachineSettings() => new(true, true, _settings);
        public GuardianStatusReadResult ReadMachineGuardianStatus() => new(_status, true, true);
        public ProcessVerificationState VerifyGuardianProcess(int processId, DateTimeOffset expectedStartedAt) => ProcessVerificationState.Verified;
        public Task<ScheduledTaskInspection> QueryScheduledTaskAsync(string name, CancellationToken token) =>
            Task.FromResult(new ScheduledTaskInspection(name, true, true, true, "Running", "NetGuardian.Guardian.exe", "", "PrivateAccount"));
        public Task<PowerPolicySnapshot> InspectPowerPolicyAsync(CancellationToken token) => Task.FromResult(new PowerPolicySnapshot(true, 0, true, 0, true, false));
        public Task<IReadOnlyList<WindowsServiceSnapshot>> InspectServicesAsync(IReadOnlyList<string> names, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<WindowsServiceSnapshot>>([]);
        public PendingRebootSnapshot InspectPendingReboot() => new(true, false, false);
        public Task<RemoteAppCheckSnapshot> InspectRemoteAppAsync(WatchedRemoteAppConfig app, CancellationToken token) => throw new InvalidOperationException();
    }
}
