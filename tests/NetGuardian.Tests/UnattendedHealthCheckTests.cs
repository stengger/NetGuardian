using NetGuardian.Core.Diagnostics;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Models;
using NetGuardian.Core.Runtime;
using NetGuardian.Core.Settings;
using Xunit;

namespace NetGuardian.Tests;

public sealed class UnattendedHealthCheckTests
{
    [Fact]
    public void ParsePowerCfgAcHexValue_HandlesChineseAndEnglishOutput()
    {
        const string zh = """
            电源方案 GUID: 381b4222-f694-41f0-9685-ff5bb260df2e  (平衡)
              子组 GUID: 238c9fa8-0aad-41ed-83f4-97be242c8f20  (睡眠)
                当前交流电源设置索引: 0x00000708
                当前直流电源设置索引: 0x00000384
            """;
        const string en = """
            Power Scheme GUID: 381b4222-f694-41f0-9685-ff5bb260df2e  (Balanced)
              Current AC Power Setting Index: 0x00000000
              Current DC Power Setting Index: 0x00000384
            """;

        Assert.Equal(1800, WindowsUnattendedHealthEnvironment.ParsePowerCfgAcHexValue(zh));
        Assert.Equal(0, WindowsUnattendedHealthEnvironment.ParsePowerCfgAcHexValue(en));
        Assert.Null(WindowsUnattendedHealthEnvironment.ParsePowerCfgAcHexValue("no index"));
    }

    [Fact]
    public void ParseScheduledTaskAndServicesJson_ParsesExpectedFields()
    {
        var task = WindowsUnattendedHealthEnvironment.ParseScheduledTaskJson(
            "NetGuardian",
            """{"Exists":true,"Enabled":true,"State":"Running","ExecutePath":"C:\\Program Files\\NetGuardian\\guardian\\NetGuardian.Guardian.exe","PrincipalUserId":"SYSTEM"}""");
        Assert.True(task.QuerySucceeded);
        Assert.True(task.Exists);
        Assert.True(task.Enabled);
        Assert.Equal("SYSTEM", task.PrincipalUserId);

        var services = WindowsUnattendedHealthEnvironment.ParseServicesJson(
            ["WlanSvc", "Dhcp"],
            """[{"ServiceName":"WlanSvc","Exists":true,"State":"Running","StartMode":"Auto"},{"ServiceName":"Dhcp","Exists":true,"State":"Stopped","StartMode":"Disabled"}]""");
        Assert.Equal(2, services.Count);
        Assert.Equal("Running", services[0].State);
        Assert.Equal("Disabled", services[1].StartMode);
    }

    [Fact]
    public async Task RunAsync_AllHealthyEnvironment_ReportsHealthyAcrossAllConfiguredChecks()
    {
        var now = new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
        var env = new FakeHealthEnv
        {
            IsAdmin = true,
            IsMachine = true,
            MainTask = new("NetGuardian", true, true, true, "Running", @"C:\Program Files\NetGuardian\guardian\NetGuardian.Guardian.exe", "SYSTEM"),
            WatchdogTask = new("NetGuardian-Watchdog", true, true, true, "Ready", "powershell.exe", "SYSTEM"),
            Status = new(4321, now.AddHours(-2), now.AddSeconds(-20), "Monitoring", false),
            ProcessAlive = true,
            Power = new(true, 0, 0, false),
            Services =
            [
                new("WlanSvc", true, true, "Running", "Auto"),
                new("Dhcp", true, true, "Running", "Auto"),
                new("Dnscache", true, true, "Running", "Auto"),
                new("NlaSvc", true, true, "Running", "Auto")
            ],
            PendingReboot = new(true, false, false),
            RemoteAppResolver = app => new(app, new(app.ServiceName!, true, true, "Running", "Auto"), true, false)
        };

        var settings = new AppSettings
        {
            Profiles =
            [
                new WifiProfile { Ssid = "Lab-A", Enabled = true, AutoConnect = true, CredentialSaved = true },
                new WifiProfile { Ssid = "Lab-B", Enabled = true, AutoConnect = true, CredentialSaved = true }
            ],
            WatchedRemoteApps = [new WatchedRemoteAppConfig { Id = "rustdesk", DisplayName = "RustDesk", ServiceName = "RustDesk", ProcessName = "rustdesk", Enabled = true }]
        };

        var service = new UnattendedHealthCheckService(env, () => now);
        var report = await service.RunAsync(settings, new Localizer());

        Assert.Equal(7, report.Items.Count);
        Assert.Equal(7, report.HealthyCount);
        Assert.Equal(0, report.WarningCount);
        Assert.Equal(0, report.ErrorCount);
    }

    [Fact]
    public async Task RunAsync_DetectsUserScopeSleepPendingRebootAndStaleHeartbeat()
    {
        var now = new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
        var env = new FakeHealthEnv
        {
            IsAdmin = false,
            IsMachine = false,
            MainTask = new("NetGuardian", true, false, false, null, null, null),
            WatchdogTask = new("NetGuardian-Watchdog", true, false, false, null, null, null),
            Status = new(4321, now.AddHours(-2), now.AddMinutes(-10), "Monitoring", false),
            ProcessAlive = false,
            Power = new(true, 1800, 3, true),
            Services =
            [
                new("WlanSvc", true, true, "Stopped", "Disabled"),
                new("Dhcp", true, true, "Running", "Auto"),
                new("Dnscache", true, true, "Running", "Auto"),
                new("NlaSvc", true, true, "Running", "Auto")
            ],
            PendingReboot = new(true, true, false)
        };

        var settings = new AppSettings
        {
            Profiles =
            [
                new WifiProfile { Ssid = "Lab-A", Enabled = true, AutoConnect = true, CredentialSaved = true },
                new WifiProfile { Ssid = "Lab-B", Enabled = true, AutoConnect = true, CredentialSaved = true }
            ]
        };

        var service = new UnattendedHealthCheckService(env, () => now);
        var report = await service.RunAsync(settings, new Localizer());

        Assert.Equal(HealthCheckSeverity.Warning, report.Items.Single(i => i.Id == "guardian-tasks").Severity);
        Assert.Equal(HealthCheckSeverity.Error, report.Items.Single(i => i.Id == "guardian-heartbeat").Severity);
        var wifiItem = report.Items.Single(i => i.Id == "system-wifi");
        Assert.Equal(HealthCheckSeverity.Warning, wifiItem.Severity);
        Assert.Equal(HealthCheckIdentityScope.CurrentUserSession, wifiItem.IdentityScope);
        Assert.Equal(HealthCheckSeverity.Warning, report.Items.Single(i => i.Id == "power-policy").Severity);
        Assert.Equal(HealthCheckSeverity.Error, report.Items.Single(i => i.Id == "critical-services").Severity);
        Assert.Equal(HealthCheckSeverity.Warning, report.Items.Single(i => i.Id == "pending-reboot").Severity);
        Assert.Equal(HealthCheckSeverity.Unknown, report.Items.Single(i => i.Id == "remote-apps").Severity);
    }

    private sealed class FakeHealthEnv : IUnattendedHealthEnvironment
    {
        public bool IsAdmin { get; set; }
        public bool IsMachine { get; set; }
        public ScheduledTaskInspection MainTask { get; set; } = new("NetGuardian", true, false, false, null, null, null);
        public ScheduledTaskInspection WatchdogTask { get; set; } = new("NetGuardian-Watchdog", true, false, false, null, null, null);
        public GuardianStatus? Status { get; set; }
        public bool ProcessAlive { get; set; }
        public PowerPolicySnapshot Power { get; set; } = new(true, 0, 0, false);
        public IReadOnlyList<WindowsServiceSnapshot> Services { get; set; } = [];
        public PendingRebootSnapshot PendingReboot { get; set; } = new(true, false, false);
        public Func<WatchedRemoteAppConfig, RemoteAppCheckSnapshot>? RemoteAppResolver { get; set; }

        public bool IsCurrentProcessAdministrator() => IsAdmin;
        public bool IsMachineConfigPresent() => IsMachine;
        public bool IsProtectedInstallPath(string? executePath) => executePath?.Contains("Program Files", StringComparison.OrdinalIgnoreCase) == true;
        public Task<ScheduledTaskInspection> QueryScheduledTaskAsync(string taskName, CancellationToken cancellationToken) =>
            Task.FromResult(taskName.EndsWith("-Watchdog", StringComparison.Ordinal) ? WatchdogTask : MainTask);
        public GuardianStatus? ReadGuardianStatus() => Status;
        public bool IsProcessRunning(int processId) => ProcessAlive;
        public Task<PowerPolicySnapshot> InspectPowerPolicyAsync(CancellationToken cancellationToken) => Task.FromResult(Power);
        public Task<IReadOnlyList<WindowsServiceSnapshot>> InspectServicesAsync(IReadOnlyList<string> serviceNames, CancellationToken cancellationToken) =>
            Task.FromResult(Services);
        public PendingRebootSnapshot InspectPendingReboot() => PendingReboot;
        public Task<RemoteAppCheckSnapshot> InspectRemoteAppAsync(WatchedRemoteAppConfig app, CancellationToken cancellationToken) =>
            Task.FromResult(RemoteAppResolver is not null ? RemoteAppResolver(app) : new RemoteAppCheckSnapshot(app, null, false, false));
    }
}
