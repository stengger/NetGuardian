using NetGuardian.Core.Diagnostics;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Models;
using NetGuardian.Core.Runtime;
using NetGuardian.Core.Settings;
using Xunit;

namespace NetGuardian.Tests;

public sealed partial class UnattendedHealthCheckTests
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
    public void IsPathUnderProtectedRoots_EnforcesDirectoryBoundary()
    {
        Assert.True(WindowsUnattendedHealthEnvironment.IsPathUnderProtectedRoots(
            @"C:\Program Files\NetGuardian\guardian\NetGuardian.Guardian.exe",
            @"C:\Program Files"));
        Assert.False(WindowsUnattendedHealthEnvironment.IsPathUnderProtectedRoots(
            @"C:\Program Files-Test\NetGuardian\guardian\NetGuardian.Guardian.exe",
            @"C:\Program Files"));
    }

    [Fact]
    public void IsGuardianModulePath_RequiresExpectedNameAndProtectedRoot()
    {
        Assert.True(WindowsUnattendedHealthEnvironment.IsGuardianModulePath(
            @"C:\Program Files\NetGuardian\guardian\NetGuardian.Guardian.exe",
            @"C:\Program Files"));
        Assert.False(WindowsUnattendedHealthEnvironment.IsGuardianModulePath(
            @"C:\Program Files\NetGuardian\guardian\Other.exe",
            @"C:\Program Files"));
        Assert.False(WindowsUnattendedHealthEnvironment.IsGuardianModulePath(
            @"C:\Temp\NetGuardian.Guardian.exe",
            @"C:\Program Files"));
    }

    [Fact]
    public void HealthPowerShellQueries_AreScopedToRootTaskPathAndRequestedServices()
    {
        var taskScript = WindowsUnattendedHealthEnvironment.BuildScheduledTaskQueryScript("NetGuardian");
        Assert.Contains("-TaskName 'NetGuardian' -TaskPath '\\'", taskScript);

        var serviceScript = WindowsUnattendedHealthEnvironment.BuildServiceQueryScript(["WlanSvc", "Dhcp"]);
        Assert.Contains("Get-CimInstance Win32_Service -Filter $filter -Property Name,State,StartMode", serviceScript);
        Assert.Contains("Name='WlanSvc' OR Name='Dhcp'", serviceScript);
        Assert.DoesNotContain("Get-CimInstance Win32_Service |", serviceScript);
    }

    [Fact]
    public void ParseScheduledTaskAndServicesJson_ParsesExpectedFields()
    {
        var task = WindowsUnattendedHealthEnvironment.ParseScheduledTaskJson(
            "NetGuardian",
            """{"Exists":true,"Enabled":true,"State":"Running","ExecutePath":"C:\\Program Files\\NetGuardian\\guardian\\NetGuardian.Guardian.exe","Arguments":"--settings \"C:\\ProgramData\\NetGuardian\\settings.json\"","PrincipalUserId":"SYSTEM"}""");
        Assert.True(task.QuerySucceeded);
        Assert.True(task.Exists);
        Assert.True(task.Enabled);
        Assert.Equal("SYSTEM", task.PrincipalUserId);
        Assert.Contains("--settings", task.Arguments);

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
        var machineSettings = new AppSettings
        {
            Profiles =
            [
                new WifiProfile { Ssid = "Lab-A", Enabled = true, AutoConnect = true, CredentialSaved = true },
                new WifiProfile { Ssid = "Lab-B", Enabled = true, AutoConnect = true, CredentialSaved = true }
            ]
        };

        var env = new FakeHealthEnv
        {
            IsAdmin = true,
            MachineSettings = new(true, true, machineSettings),
            MainTask = new("NetGuardian", true, true, true, "Running", @"C:\Program Files\NetGuardian\guardian\NetGuardian.Guardian.exe", "--settings", "SYSTEM"),
            WatchdogTask = new("NetGuardian-Watchdog", true, true, true, "Ready", "powershell.exe", """-NoProfile -File "C:\Program Files\NetGuardian\scripts\watch-netguardian.ps1" """, "SYSTEM"),
            MachineStatus = new(new(4321, now.AddHours(-2), now.AddSeconds(-20), "Monitoring", false,
                RunAccountKind: "SYSTEM", WifiInventory: GuardianWifiInventory.Capture(machineSettings,
                    new(true, ["Lab-A", "Lab-B"]), now.AddSeconds(-30), _ => throw new InvalidOperationException())), true, true),
            ProcessVerification = ProcessVerificationState.Verified,
            Power = new(true, 0, true, 0, true, false, "Wi-Fi"),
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

        var desktopSettings = new AppSettings
        {
            Profiles = machineSettings.Profiles,
            WatchedRemoteApps =
            [
                new WatchedRemoteAppConfig { Id = "rustdesk", DisplayName = "RustDesk", ServiceName = "RustDesk", ProcessName = "rustdesk", Enabled = true },
                new WatchedRemoteAppConfig { Id = "custom-secret", DisplayName = "SecretLabAgent", ServiceName = "LabSvc", ProcessName = null, Enabled = true }
            ]
        };

        var service = new UnattendedHealthCheckService(env, () => now);
        var report = await service.RunAsync(desktopSettings);

        Assert.Equal(7, report.Items.Count);
        Assert.Equal(7, report.HealthyCount);

        // 验证自定义远控名称在脱敏摘要中被替换，且同一报告可动态切换语言无混用。
        var remoteItem = report.Items.Single(i => i.Id == "remote-apps");
        var zh = new Localizer();
        var en = new Localizer();
        en.SetLanguage("en-US");
        Assert.Contains("SecretLabAgent", remoteItem.FormatSummary(zh));
        Assert.DoesNotContain("SecretLabAgent", remoteItem.FormatRedactedSummary(zh));
        Assert.Contains("CustomApp-01", remoteItem.FormatRedactedSummary(zh));
        Assert.DoesNotMatch(@"[\u4e00-\u9fff]", remoteItem.FormatRedactedSummary(en));
    }

    [Fact]
    public async Task RunAsync_AdminWithoutVerifiedSystemGuardian_DoesNotFalsePositiveSystemWifi()
    {
        var now = new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
        var settings = new AppSettings
        {
            Profiles =
            [
                new WifiProfile { Ssid = "Lab-A", Enabled = true, AutoConnect = true, CredentialSaved = true },
                new WifiProfile { Ssid = "Lab-B", Enabled = true, AutoConnect = true, CredentialSaved = true }
            ]
        };

        var env = new FakeHealthEnv
        {
            IsAdmin = true,
            MachineSettings = new(true, true, settings),
            MachineStatus = new(null, true, false),
            Power = new(false, null, true, 0, true, false),
            Services =
            [
                new("WlanSvc", true, true, "Running", "Auto"),
                new("Dhcp", true, true, "Running", "Auto"),
                new("Dnscache", true, true, "Running", "Auto"),
                new("NlaSvc", true, true, "Running", "Auto")
            ]
        };

        var report = await new UnattendedHealthCheckService(env, () => now).RunAsync(settings);

        // 缺少真实 SYSTEM 心跳证据时不得返回 Healthy。
        Assert.Equal(HealthCheckSeverity.Unknown, report.Items.Single(i => i.Id == "system-wifi").Severity);
        // 电源策略缺失 AC Sleep 时不得返回 Healthy。
        Assert.Equal(HealthCheckSeverity.Unknown, report.Items.Single(i => i.Id == "power-policy").Severity);
    }

    [Fact]
    public async Task RunAsync_LogonOnlyRemoteAppAndFutureHeartbeatAndWatchdogPath_FlaggedProperly()
    {
        var now = new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
        var env = new FakeHealthEnv
        {
            IsAdmin = false,
            MachineSettings = new(false, true, null),
            MainTask = new("NetGuardian", true, true, true, "Running", @"C:\Program Files\NetGuardian\guardian\NetGuardian.Guardian.exe", "", "SYSTEM"),
            WatchdogTask = new("NetGuardian-Watchdog", true, true, true, "Ready", "powershell.exe", """-File "C:\Temp\watch-netguardian.ps1" """, "SYSTEM"),
            MachineStatus = new(new(4321, now.AddHours(-1), now.AddMinutes(5), "Monitoring", false), true, true),
            ProcessVerification = ProcessVerificationState.Verified,
            Power = new(true, 1800, true, 3, true, true),
            Services =
            [
                new("WlanSvc", true, true, "Stopped", "Disabled"),
                new("Dhcp", true, true, "Running", "Auto"),
                new("Dnscache", true, true, "Running", "Auto"),
                new("NlaSvc", true, true, "Running", "Auto")
            ],
            PendingReboot = new(true, true, false),
            RemoteAppResolver = app => new(app, null, ProcessRunning: true, HasRunKeyAutoStart: true)
        };

        var settings = new AppSettings
        {
            Profiles =
            [
                new WifiProfile { Ssid = "Lab-A", Enabled = true, AutoConnect = true, CredentialSaved = true },
                new WifiProfile { Ssid = "Lab-B", Enabled = true, AutoConnect = true, CredentialSaved = true }
            ],
            WatchedRemoteApps = [new WatchedRemoteAppConfig { Id = "custom-rc", DisplayName = "MyRemote", ProcessName = "myremote", Enabled = true }]
        };

        var report = await new UnattendedHealthCheckService(env, () => now).RunAsync(settings);

        Assert.Equal(HealthCheckSeverity.Error, report.Items.Single(i => i.Id == "guardian-tasks").Severity);
        Assert.Equal(HealthCheckSeverity.Warning, report.Items.Single(i => i.Id == "guardian-heartbeat").Severity);
        Assert.Equal(HealthCheckSeverity.Warning, report.Items.Single(i => i.Id == "remote-apps").Severity);
        Assert.Contains(report.Items.Single(i => i.Id == "remote-apps").SummaryParts, p => p.Key == "HealthRemoteAppsLogonOnly");
        Assert.Equal(HealthCheckSeverity.Error, report.Items.Single(i => i.Id == "critical-services").Severity);
        Assert.Equal(HealthCheckSeverity.Warning, report.Items.Single(i => i.Id == "pending-reboot").Severity);
    }

    [Fact]
    public async Task RunAsync_Windows11NlaSvcStoppedManual_ReportsHealthyWhenCoreServicesRunning()
    {
        var now = new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
        var env = new FakeHealthEnv
        {
            Services =
            [
                new("WlanSvc", true, true, "Running", "Auto"),
                new("Dhcp", true, true, "Running", "Auto"),
                new("Dnscache", true, true, "Running", "Auto"),
                new("netprofm", true, true, "Running", "Manual"),
                new("NlaSvc", true, true, "Stopped", "Manual")
            ]
        };

        var report = await new UnattendedHealthCheckService(env, () => now).RunAsync(new AppSettings());
        var svcItem = report.Items.Single(i => i.Id == "critical-services");
        Assert.Equal(HealthCheckSeverity.Healthy, svcItem.Severity);
    }

    [Fact]
    public async Task RunAsync_NlaSvcExplicitlyDisabled_StillReportsError()
    {
        var now = new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
        var env = new FakeHealthEnv
        {
            Services =
            [
                new("WlanSvc", true, true, "Running", "Auto"),
                new("Dhcp", true, true, "Running", "Auto"),
                new("Dnscache", true, true, "Running", "Auto"),
                new("netprofm", true, true, "Running", "Manual"),
                new("NlaSvc", true, true, "Stopped", "Disabled")
            ]
        };

        var report = await new UnattendedHealthCheckService(env, () => now).RunAsync(new AppSettings());
        var svcItem = report.Items.Single(i => i.Id == "critical-services");
        Assert.Equal(HealthCheckSeverity.Error, svcItem.Severity);
        Assert.Contains(svcItem.SummaryParts, p => p.Key == "HealthServicesAbnormal" && p.Args is not null && p.Args.Contains("NlaSvc"));
    }

    [Fact]
    public async Task CreateWindowsDefault_ReadsRealPowerCfgAcValueOnWindows()
    {
        if (!OperatingSystem.IsWindows()) return;
        var runner = NetGuardian.Core.SystemCommands.ProcessCommandRunner.CreateWindowsDefault(TimeSpan.FromSeconds(10));
        var result = await runner.RunAsync("powercfg.exe", ["/query", "SCHEME_CURRENT", "SUB_SLEEP", "STANDBYIDLE"]);
        Assert.True(result.Ok, result.Output);
        Assert.NotNull(WindowsUnattendedHealthEnvironment.ParsePowerCfgAcHexValue(result.Output));
    }

    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
    private static AppSettings Networks() => new()
    {
        Profiles = [new() { Ssid = "Lab-A", CredentialSaved = true }, new() { Ssid = "Lab-B", CredentialSaved = true }]
    };

    private static FakeHealthEnv Machine(AppSettings settings, string? account = "SYSTEM") => new()
    {
        IsAdmin = true,
        MachineSettings = new(true, true, settings),
        MachineStatus = new(new(4321, Now.AddHours(-2), Now.AddSeconds(-10), "Monitoring", false, RunAccountKind: account), true, true),
        ProcessVerification = ProcessVerificationState.Verified
    };

    private static Task<UnattendedHealthReport> Inspect(FakeHealthEnv env) =>
        new UnattendedHealthCheckService(env, () => Now).RunAsync(Networks());

    [Theory]
    [InlineData(null)]
    [InlineData("Unknown")]
    [InlineData("ElevatedAdmin")]
    [InlineData("StandardUser")]
    [InlineData("SYSTEM")]
    public async Task 在线和两条磁盘标志均不能代替当前SYSTEM盘点(string? account)
    {
        var report = await Inspect(Machine(Networks(), account));
        Assert.Equal(HealthCheckSeverity.Healthy, report.Items.Single(i => i.Id == "guardian-heartbeat").Severity);
        var wifi = report.Items.Single(i => i.Id == "system-wifi");
        Assert.Equal(HealthCheckSeverity.Unknown, wifi.Severity);
        Assert.DoesNotContain("管理员 PowerShell", wifi.FormatRecommendation(new Localizer()));
    }

    [Theory]
    [InlineData("SSID")]
    [InlineData("共用配置")]
    [InlineData("排除")]
    public async Task 重复或排除的配置不能凑数(string reason)
    {
        var settings = Networks();
        if (reason == "SSID") settings.Profiles[1].Ssid = settings.Profiles[0].Ssid;
        if (reason == "共用配置") settings.Profiles[1].WindowsProfileName = settings.Profiles[0].Ssid;
        if (reason == "排除") settings.ExcludedWifiSsids.Add(settings.Profiles[0].Ssid);
        var report = await Inspect(Machine(settings));
        Assert.Equal(HealthCheckSeverity.Error, report.Items.Single(i => i.Id == "system-wifi").Severity);
    }

    [Fact]
    public void 无法读取的机器文件不能由存在性检查降级为用户模式()
    {
        var directory = Directory.CreateTempSubdirectory("NetGuardian-inventory-");
        try
        {
            Directory.CreateDirectory(Path.Combine(directory.FullName, "settings.json"));
            Directory.CreateDirectory(Path.Combine(directory.FullName, "guardian-status.json"));
            var env = new WindowsUnattendedHealthEnvironment(new FakeCommandRunner(), directory.FullName);
            Assert.False(env.ReadMachineSettings().ReadSucceeded);
            Assert.NotNull(env.ReadMachineGuardianStatus().Error);
        }
        finally { directory.Delete(true); }
    }

    private sealed class FakeHealthEnv : IUnattendedHealthEnvironment
    {
        public bool IsAdmin { get; set; }
        public MachineSettingsReadResult MachineSettings { get; set; } = new(false, true, null);
        public ScheduledTaskInspection MainTask { get; set; } = new("NetGuardian", true, false, false, null, null, null, null);
        public ScheduledTaskInspection WatchdogTask { get; set; } = new("NetGuardian-Watchdog", true, false, false, null, null, null, null);
        public GuardianStatusReadResult MachineStatus { get; set; } = new(null, true, false);
        public ProcessVerificationState ProcessVerification { get; set; } = ProcessVerificationState.NotRunningOrMismatch;
        public PowerPolicySnapshot Power { get; set; } = new(true, 0, true, 0, true, false);
        public IReadOnlyList<WindowsServiceSnapshot> Services { get; set; } = [];
        public PendingRebootSnapshot PendingReboot { get; set; } = new(true, false, false);
        public Func<WatchedRemoteAppConfig, RemoteAppCheckSnapshot>? RemoteAppResolver { get; set; }

        public bool IsCurrentProcessAdministrator() => IsAdmin;
        public MachineSettingsReadResult ReadMachineSettings() => MachineSettings;
        public bool IsProtectedInstallPath(string? executePath) =>
            WindowsUnattendedHealthEnvironment.IsPathUnderProtectedRoots(executePath, @"C:\Program Files");
        public Task<ScheduledTaskInspection> QueryScheduledTaskAsync(string taskName, CancellationToken cancellationToken) =>
            Task.FromResult(taskName.EndsWith("-Watchdog", StringComparison.Ordinal) ? WatchdogTask : MainTask);
        public GuardianStatusReadResult ReadMachineGuardianStatus() => MachineStatus;
        public ProcessVerificationState VerifyGuardianProcess(int processId, DateTimeOffset expectedStartedAt) => ProcessVerification;
        public Task<PowerPolicySnapshot> InspectPowerPolicyAsync(CancellationToken cancellationToken) => Task.FromResult(Power);
        public Task<IReadOnlyList<WindowsServiceSnapshot>> InspectServicesAsync(IReadOnlyList<string> serviceNames, CancellationToken cancellationToken) =>
            Task.FromResult(Services);
        public PendingRebootSnapshot InspectPendingReboot() => PendingReboot;
        public Task<RemoteAppCheckSnapshot> InspectRemoteAppAsync(WatchedRemoteAppConfig app, CancellationToken cancellationToken) =>
            Task.FromResult(RemoteAppResolver is not null ? RemoteAppResolver(app) : new RemoteAppCheckSnapshot(app, null, false, false));
    }
}
