using System.IO.Compression;
using System.Text.Json;
using NetGuardian.Core.Diagnostics;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Logging;
using NetGuardian.Core.Models;
using NetGuardian.Core.Network;
using NetGuardian.Core.Portal;
using NetGuardian.Core.Runtime;
using NetGuardian.Core.Settings;
using Xunit;

namespace NetGuardian.Tests;

public sealed partial class UnattendedHealthCheckTests
{
    private static FakeHealthEnv WithInventory(AppSettings settings, string[]? names = null,
        Func<string, PortalCredentialFileState>? inspect = null)
    {
        var env = Machine(settings);
        var inventory = GuardianWifiInventory.Capture(settings, new(true, names ?? ["Lab-A", "Lab-B"]),
            Now.AddSeconds(-35), inspect ?? (_ => throw new InvalidOperationException("不应读取凭据")));
        env.MachineStatus = env.MachineStatus with { Status = env.MachineStatus.Status! with { WifiInventory = inventory } };
        return env;
    }

    private static async Task<UnattendedHealthItem> Wifi(FakeHealthEnv env) =>
        (await Inspect(env)).Items.Single(i => i.Id == "system-wifi");

    [Theory]
    [InlineData(1, true, HealthCheckSeverity.Error)]
    [InlineData(2, false, HealthCheckSeverity.Healthy)]
    public async Task 机器盘点优先于旧标记且不会回写配置(int available, bool old, HealthCheckSeverity expected)
    {
        var settings = Networks();
        settings.Profiles[1].WindowsProfileName = "Windows专名";
        settings.Profiles.ForEach(p => p.CredentialSaved = old);
        var env = WithInventory(settings, available == 1 ? ["Lab-A", "Lab-A", "Lab-B"] : ["Lab-A", "Windows专名"]);
        var item = await Wifi(env);
        Assert.Equal(expected, item.Severity);
        Assert.Equal([available.ToString(), available.ToString()], item.SummaryParts.Single(s => s.Key == "HealthWifiReady").Args);
        Assert.Contains(item.SummaryParts, s => s.Key == "HealthWifiConnectivityUnverified");
        Assert.All(settings.Profiles, p => Assert.Equal(old, p.CredentialSaved));
        Assert.DoesNotContain("Lab-A", item.FormatRedactedSummary(new Localizer()));
        Assert.DoesNotContain("Windows专名", JsonSerializer.Serialize(env.MachineStatus.Status!.WifiInventory));
    }

    [Theory]
    [InlineData("wrongDirectory")]
    [InlineData("processChanged")]
    [InlineData("noPermission")]
    [InlineData("unreadableSettings")]
    [InlineData("StandardUser")]
    [InlineData("ElevatedAdmin")]
    [InlineData("Unknown")]
    [InlineData("future")]
    [InlineData("expired")]
    [InlineData("Stopped")]
    [InlineData("failed")]
    [InlineData("late")]
    [InlineData("pastProcess")]
    [InlineData("stale")]
    [InlineData("negative")]
    [InlineData("inconsistent")]
    [InlineData("changed")]
    [InlineData("portalChanged")]
    [InlineData("badAccount")]
    public async Task 证据不属于本次机器守护与当前配置时不能报告就绪(string reason)
    {
        var settings = Networks();
        settings.Profiles[0].PortalAuth = Form();
        var env = WithInventory(settings, inspect: _ => PortalCredentialFileState.Present);
        var s = env.MachineStatus.Status!;
        var i = s.WifiInventory!;
        switch (reason)
        {
            case "wrongDirectory": env.MachineStatus = env.MachineStatus with { FromMachineDirectory = false }; break;
            case "processChanged": env.ProcessVerification = ProcessVerificationState.NotRunningOrMismatch; break;
            case "noPermission": env.ProcessVerification = ProcessVerificationState.Inconclusive; break;
            case "unreadableSettings": env.MachineSettings = new(true, false, null); break;
            case "StandardUser" or "ElevatedAdmin" or "Unknown": s = s with { RunAccountKind = reason }; break;
            case "future": s = s with { HeartbeatAt = Now.AddSeconds(1) }; break;
            case "expired": s = s with { HeartbeatAt = Now.AddMinutes(-4) }; break;
            case "Stopped": s = s with { State = "Stopped" }; break;
            case "failed": i = i with { Success = false }; break;
            case "late": i = i with { CheckedAtUtc = s.HeartbeatAt.AddSeconds(1) }; break;
            case "pastProcess": s = s with { ProcessStartedAt = i.CheckedAtUtc.AddSeconds(2) }; break;
            case "stale": i = i with { CheckedAtUtc = Now.AddMinutes(-4) }; break;
            case "negative": i = i with { MissingCredentials = -1 }; break;
            case "inconsistent": i = i with { ReadableProfiles = 1 }; break;
            case "changed": settings.Profiles[1].Ssid = "替换为等量新候选"; break;
            case "portalChanged": settings.Profiles[0].PortalAuth!.SubmitSelector = "#new"; break;
            case "badAccount": s = s with { RunAccountKind = "SYSTEM-Private", State = "Private-State" }; break;
            default: throw new ArgumentOutOfRangeException(nameof(reason));
        }
        env.MachineStatus = env.MachineStatus with { Status = s with { WifiInventory = i } };
        var report = await Inspect(env);
        var item = report.Items.Single(x => x.Id == "system-wifi");
        Assert.Equal(HealthCheckSeverity.Unknown, item.Severity);
        Assert.DoesNotContain(item.SummaryParts, x => x.Key == "HealthWifiReady");
        Assert.All(report.Items, x => Assert.DoesNotContain("Private", x.FormatRedactedSummary(new Localizer())));
    }

    [Theory]
    [InlineData("removed", HealthCheckSeverity.Error)]
    [InlineData("disabled", HealthCheckSeverity.Error)]
    [InlineData("manualOnly", HealthCheckSeverity.Error)]
    [InlineData("control", HealthCheckSeverity.Warning)]
    [InlineData("switchOff", HealthCheckSeverity.Warning)]
    [InlineData("paused", HealthCheckSeverity.Warning)]
    [InlineData("maintenance", HealthCheckSeverity.Warning)]
    [InlineData("oldMarker", HealthCheckSeverity.Healthy)]
    public async Task 盘点后仍要核对恢复策略和人工接管(string reason, HealthCheckSeverity expected)
    {
        var settings = Networks();
        var env = WithInventory(settings);
        switch (reason)
        {
            case "removed": settings.Profiles.RemoveAt(1); break;
            case "disabled": settings.Profiles[1].Enabled = false; break;
            case "manualOnly": settings.Profiles[1].AutoConnect = false; break;
            case "control": env.MachineStatus = env.MachineStatus with { Status = env.MachineStatus.Status! with { State = "ManualControl" } }; break;
            case "switchOff": settings.Policy.EnableAutoSwitch = false; break;
            case "paused": settings.Policy.PauseRecoveryUntilUtc = Now.AddMinutes(5); break;
            case "maintenance":
                settings.Policy.EnableMaintenanceWindow = true;
                settings.Policy.MaintenanceStartTime = Now.ToLocalTime().AddMinutes(-5).ToString("HH:mm");
                settings.Policy.MaintenanceEndTime = Now.ToLocalTime().AddMinutes(5).ToString("HH:mm");
                break;
            case "oldMarker": settings.Profiles[1].CredentialSaved = false; break;
        }
        var item = await Wifi(env);
        Assert.Equal(expected, item.Severity);
        if (expected == HealthCheckSeverity.Warning) Assert.Contains(item.SummaryParts, m => m.Key == "HealthWifiSwitchOff");
    }

    private static PortalAuthConfig Form() => new()
    {
        Enabled = true, Ready = true, CredentialId = Guid.NewGuid().ToString("N"),
        AllowedOrigin = "https://portal.invalid", UsernameSelector = "#user", PasswordSelector = "#pass", SubmitSelector = "#submit"
    };

    [Theory]
    [InlineData("Missing", "HealthWifiPortalMissing")]
    [InlineData("Unavailable", "HealthWifiPortalUnavailable")]
    [InlineData("Present", "HealthWifiPortalPresent")]
    [InlineData("NoId", "HealthWifiPortalMissing")]
    [InlineData("Paused", "HealthWifiPortalInactive")]
    [InlineData("OneClick", null)]
    public async Task 仅提示门户文件证据且一键同意不读凭据(string scenario, string? expected)
    {
        var settings = Networks();
        var auth = settings.Profiles[0].PortalAuth = Form();
        if (scenario is "NoId" or "OneClick") auth.CredentialId = null;
        if (scenario == "Paused") auth.Paused = true;
        if (scenario == "OneClick") auth.Mode = PortalAuthMode.OneClickConsent;
        var calls = 0;
        var env = WithInventory(settings, inspect: id =>
        {
            calls++;
            Assert.Equal(auth.CredentialId, id);
            return Enum.Parse<PortalCredentialFileState>(scenario);
        });
        var item = await Wifi(env);
        Assert.Equal(expected is null ? HealthCheckSeverity.Healthy : HealthCheckSeverity.Warning, item.Severity);
        if (expected is not null) Assert.Contains(item.SummaryParts, p => p.Key == expected);
        Assert.Equal(scenario is "Paused" or "OneClick" or "NoId" ? 0 : 1, calls);
        var serialized = JsonSerializer.Serialize(env.MachineStatus.Status) + item.FormatRedactedSummary(new Localizer());
        Assert.DoesNotContain("portal.invalid", serialized);
        if (auth.CredentialId is { } key) Assert.DoesNotContain(key, serialized);
    }

    [Fact]
    public void 机器文件检查只验证当前目录可读性且不会迁移或解密()
    {
        var dir = Directory.CreateTempSubdirectory("NetGuardian-portal-check-");
        try
        {
            var store = new DpapiPortalCredentialStore(dir.FullName, true);
            var id = Guid.NewGuid().ToString("N");
            Assert.Equal(PortalCredentialFileState.Missing, store.InspectFile(id));
            Assert.False(Directory.Exists(store.DirectoryPath));
            Directory.CreateDirectory(store.DirectoryPath);
            var path = Path.Combine(store.DirectoryPath, id + ".bin");
            File.WriteAllBytes(path, []);
            Assert.Equal(PortalCredentialFileState.Unavailable, store.InspectFile(id));
            File.WriteAllText(path, "isolated-test-data");
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.Equal(PortalCredentialFileState.Unavailable, store.InspectFile(id));
            Assert.Equal(PortalCredentialFileState.Present, store.InspectFile(id));
            Assert.Equal("isolated-test-data", File.ReadAllText(path));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(DiagnosticExportMode.Privacy, true)]
    [InlineData(DiagnosticExportMode.Detailed, true)]
    [InlineData(DiagnosticExportMode.Privacy, false)]
    [InlineData(DiagnosticExportMode.Detailed, false)]
    public async Task 诊断包两种模式都必须移除内部配置标记且与体检一致(DiagnosticExportMode mode, bool verified)
    {
        var dir = Directory.CreateTempSubdirectory("NetGuardian-health-export-");
        try
        {
            var settings = Networks();
            settings.Profiles[0].PortalAuth = Form();
            var env = WithInventory(settings, inspect: _ => PortalCredentialFileState.Missing);
            var status = env.MachineStatus.Status!;
            GuardianStatusStore.Write(dir.FullName, status);
            var zip = Path.Combine(dir.FullName, "audit.zip");
            var proxy = new ProxyAndVpnSnapshot(false, null, null, null, null, null, [], [], Now);
            if (!verified) env.ProcessVerification = ProcessVerificationState.Inconclusive;
            var item = await Wifi(env);
            DiagnosticBundleExporter.ExportAt(zip, settings, dir.FullName, proxy, 3, mode, Now, env);
            using var archive = ZipFile.OpenRead(zip);
            Assert.NotNull(archive.GetEntry("runtime/recovery-summary.json"));
            Assert.NotNull(archive.GetEntry("runtime/guardian-status.json"));
            foreach (var entry in archive.Entries)
            {
                using var reader = new StreamReader(entry.Open());
                var content = reader.ReadToEnd();
                Assert.DoesNotContain("ConfigurationStamp", content, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(status.WifiInventory!.ConfigurationStamp!, content);
                Assert.DoesNotContain(settings.Profiles[0].PortalAuth!.CredentialId!, content);
                if (mode == DiagnosticExportMode.Privacy) Assert.DoesNotContain("Lab-A", content);
                if (entry.FullName != "runtime/recovery-summary.json") continue;
                using var json = JsonDocument.Parse(content);
                var guardian = json.RootElement.GetProperty("guardian");
                Assert.Equal(verified, guardian.GetProperty("machineHeartbeatVerified").GetBoolean());
                var wifi = guardian.GetProperty("systemWifi");
                Assert.Equal(item.Severity.ToString(), wifi.GetProperty("severity").GetString());
                Assert.Equal(verified, wifi.GetProperty("evidenceVerified").GetBoolean());
                Assert.False(wifi.GetProperty("individualInternetAccessVerified").GetBoolean());
                if (verified)
                {
                    Assert.Equal(2, wifi.GetProperty("candidates").GetInt32());
                    Assert.Equal(1, wifi.GetProperty("missingCredentials").GetInt32());
                }
                else Assert.Equal(JsonValueKind.Null, wifi.GetProperty("candidates").ValueKind);
            }
        }
        finally { dir.Delete(true); }
    }
}
