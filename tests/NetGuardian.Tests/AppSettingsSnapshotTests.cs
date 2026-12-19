using NetGuardian.Core.Models;
using NetGuardian.Core.Notifications;
using NetGuardian.Core.Settings;
using Xunit;

namespace NetGuardian.Tests;

public sealed class AppSettingsSnapshotTests
{
    [Fact]
    public void CreateSnapshot_DeepCopiesMutableDiagnosticSettings()
    {
        var settings = new AppSettings
        {
            Language = "en-US",
            Policy = new MonitorPolicy
            {
                DnsProbeHosts = ["dns.example.test"],
                HttpsProbeHosts = ["https.example.test"],
                ProbeTimeoutSeconds = 4.5
            },
            Notifications = new NotificationSettings
            {
                Enabled = true,
                WebhookUrl = "https://notify.example.test/hook-secret"
            },
            Profiles =
            [
                new WifiProfile
                {
                    Ssid = "办公网络",
                    PortalAuth = new PortalAuthConfig
                    {
                        Enabled = true,
                        AllowedOrigin = "https://portal.example.test",
                        SubmitSelector = "#submit",
                        UsernameSelector = "#user",
                        PasswordSelector = "#password",
                        CredentialId = "00112233445566778899aabbccddeeff",
                        FixedSelectValues = [new PortalFieldSelection { Selector = "#tenant", Value = "lab" }]
                    }
                }
            ],
            ExcludedWifiSsids = ["访客网络"],
            CustomDiagnosticTargets = ["1.1.1.1"],
            WatchedRemoteApps =
            [
                new WatchedRemoteAppConfig { Id = "remote", DisplayName = "远程桌面", ProcessName = "remote.exe" }
            ]
        };

        var snapshot = settings.CreateSnapshot();

        Assert.NotSame(settings, snapshot);
        Assert.NotSame(settings.Policy, snapshot.Policy);
        Assert.NotSame(settings.Policy.DnsProbeHosts, snapshot.Policy.DnsProbeHosts);
        Assert.NotSame(settings.Notifications, snapshot.Notifications);
        Assert.NotSame(settings.Profiles, snapshot.Profiles);
        Assert.NotSame(settings.Profiles[0], snapshot.Profiles[0]);
        Assert.NotSame(settings.Profiles[0].PortalAuth, snapshot.Profiles[0].PortalAuth);
        Assert.NotSame(settings.CustomDiagnosticTargets, snapshot.CustomDiagnosticTargets);
        Assert.NotSame(settings.WatchedRemoteApps, snapshot.WatchedRemoteApps);
        Assert.NotSame(settings.WatchedRemoteApps[0], snapshot.WatchedRemoteApps[0]);

        snapshot.Policy.DnsProbeHosts[0] = "changed.example.test";
        snapshot.Notifications.WebhookUrl = "https://changed.example.test";
        snapshot.Profiles[0].PortalAuth!.FixedSelectValues[0].Value = "changed";
        snapshot.CustomDiagnosticTargets.Add("example.test");
        snapshot.WatchedRemoteApps[0].DisplayName = "changed";

        Assert.Equal("dns.example.test", settings.Policy.DnsProbeHosts[0]);
        Assert.Equal("https://notify.example.test/hook-secret", settings.Notifications.WebhookUrl);
        Assert.Equal("lab", settings.Profiles[0].PortalAuth!.FixedSelectValues[0].Value);
        Assert.Single(settings.CustomDiagnosticTargets);
        Assert.Equal("远程桌面", settings.WatchedRemoteApps[0].DisplayName);
    }
}
