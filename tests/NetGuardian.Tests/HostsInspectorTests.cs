using NetGuardian.Core.Models;
using NetGuardian.Core.Network;
using NetGuardian.Core.Settings;
using Xunit;

namespace NetGuardian.Tests;

public sealed class HostsInspectorTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "ng_hosts_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void Inspect_ParsesActiveAndCommentedEntries_AndComputesStableEffectiveHash()
    {
        Directory.CreateDirectory(_tempDir);
        var fileA = Path.Combine(_tempDir, "hosts_a");
        var fileB = Path.Combine(_tempDir, "hosts_b");

        File.WriteAllText(fileA, """
            # Header comment
            127.0.0.1 localhost
            ::1 localhost
            192.168.1.50 lab-gpu.local lab-master.local # lab cluster
            # 10.0.0.2 old-server.local
            """);

        // 仅注释和顺序不同，有效映射集合一致，哈希应一致。
        File.WriteAllText(fileB, """
            192.168.1.50 lab-master.local
            192.168.1.50 lab-gpu.local
            ::1 localhost
            127.0.0.1 localhost
            """);

        var reportA = HostsInspector.Inspect(fileA);
        var reportB = HostsInspector.Inspect(fileB);

        Assert.True(reportA.ReadSucceeded);
        Assert.False(reportA.Truncated);
        Assert.Equal(4, reportA.ActiveEntries.Count);
        Assert.Equal(2, reportA.CustomActiveCount);
        Assert.Single(reportA.CommentedEntries);
        Assert.Equal("old-server.local", reportA.CommentedEntries[0].Hostname);
        Assert.Equal("lab cluster", reportA.ActiveEntries.Single(e => e.Hostname == "lab-gpu.local").InlineComment);
        Assert.Equal(reportA.EffectiveSha256, reportB.EffectiveSha256);
    }

    [Fact]
    public void Inspect_DetectsCriticalOverridesDuplicatesLoopbackBlocksAndMalformedLines()
    {
        Directory.CreateDirectory(_tempDir);
        var hostsPath = Path.Combine(_tempDir, "hosts");
        File.WriteAllText(hostsPath, """
            127.0.0.1 localhost
            127.0.0.1 github.com
            0.0.0.0 telemetry.example.com
            10.1.1.10 portal.campus.edu
            10.1.1.11 portal.campus.edu
            10.2.2.2 webhook.lab.internal
            not-an-ip broken.host
            """);

        var settings = new AppSettings();
        settings.Policy.HttpsProbeHosts = ["https://probe.lab.edu/check"];
        settings.Notifications.WebhookUrl = "https://webhook.lab.internal/hook/secret";
        settings.Profiles.Add(new WifiProfile
        {
            Ssid = "Campus",
            PortalAuth = new PortalAuthConfig { AllowedOrigin = "http://portal.campus.edu:8080/login" }
        });

        var report = HostsInspector.Inspect(hostsPath, settings);

        Assert.True(report.ReadSucceeded);
        Assert.Contains(report.Anomalies, a => a.Kind == HostsAnomalyKind.CriticalDomainOverride && a.Hostname == "github.com" && a.Severity == HostsAnomalySeverity.Critical);
        Assert.Contains(report.Anomalies, a => a.Kind == HostsAnomalyKind.CriticalDomainOverride && a.Hostname == "portal.campus.edu");
        Assert.Contains(report.Anomalies, a => a.Kind == HostsAnomalyKind.CriticalDomainOverride && a.Hostname == "webhook.lab.internal");
        Assert.Contains(report.Anomalies, a => a.Kind == HostsAnomalyKind.LoopbackBlock && a.Hostname == "telemetry.example.com" && a.Severity == HostsAnomalySeverity.Warning);
        Assert.Contains(report.Anomalies, a => a.Kind == HostsAnomalyKind.DuplicateHostname && a.Hostname == "portal.campus.edu" && a.Severity == HostsAnomalySeverity.Critical);
        Assert.Contains(report.Anomalies, a => a.Kind == HostsAnomalyKind.MalformedLine && a.Severity == HostsAnomalySeverity.Warning);
    }

    [Fact]
    public void Inspect_MissingFile_ReturnsEmptySuccessfulReport()
    {
        var missingPath = Path.Combine(_tempDir, "does-not-exist");
        var report = HostsInspector.Inspect(missingPath);

        Assert.True(report.ReadSucceeded);
        Assert.Empty(report.ActiveEntries);
        Assert.Empty(report.Anomalies);
        Assert.NotNull(report.EffectiveSha256);
    }
}
