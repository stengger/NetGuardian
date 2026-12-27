using System.IO.Compression;
using System.Text.Json;
using NetGuardian.Core.Logging;
using NetGuardian.Core.Models;
using NetGuardian.Core.Monitoring;
using NetGuardian.Core.Network;
using NetGuardian.Core.Notifications;
using NetGuardian.Core.Recovery;
using NetGuardian.Core.Runtime;
using NetGuardian.Core.Settings;
using NetGuardian.Core.Wifi;
using Xunit;

namespace NetGuardian.Tests;

public sealed class ExplicitDeviceFaultEscalationTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "ng_pnp_fault_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
    }

    private static WifiAdapterDiagnostics Code10Diagnostics() => new(
        AdapterName: @"PCI\VEN_14C3&DEV_7925\TEST",
        AdapterPresent: true,
        AdapterUp: false,
        HardwareRadioOn: null,
        SoftwareRadioOn: null,
        State: "设备异常",
        Detail: "无线设备管理器代码 10：MediaTek Wi-Fi 7 MT7925 Wireless LAN Card",
        DeviceInstanceId: @"PCI\VEN_14C3&DEV_7925\TEST",
        ProblemCode: 10,
        AdapterEnabled: null);

    [Theory]
    [InlineData("复测换卡")]
    [InlineData("回调换卡")]
    [InlineData("回调改码")]
    [InlineData("回调恢复")]
    [InlineData("回调禁用")]
    [InlineData("回退前换卡")]
    [InlineData("回退前改码")]
    public async Task 明确故障改变后不得沿用原设备的恢复授权(string stage)
    {
        var fault = Code10Diagnostics();
        var replacement = fault with { AdapterName = @"USB\OTHER\B", DeviceInstanceId = @"USB\OTHER\B" };
        var clock = new RecordingTimeProvider();
        var commands = new FakeCommandRunner();
        var policy = new MonitorPolicy
        {
            ConsecutiveFailuresBeforeRecovery = 1, HighRiskAfterFailedRounds = 1,
            EnableHighRiskRecovery = true, PreferEthernetWhenHealthy = false
        };
        var wifi = new FakeWifiClient { ReadDiagnostics = () => fault };
        var events = new List<EngineEventKind>();
        using var engine = new MonitoringEngine(wifi, new FakeConnectivityTester { NextState = NetworkState.AdapterFault },
            commands, () => policy, () => [], clock)
        { HighRiskSettleDelay = TimeSpan.Zero };
        engine.EngineEvent += (_, e) =>
        {
            events.Add(e.Kind);
            if (e.Kind == EngineEventKind.RecoveryStarted && stage == "复测换卡") fault = replacement;
            if (e.Kind != EngineEventKind.HighRiskActionStarted) return;
            if (stage.StartsWith("回退前") != (e.Args[0] as string == "WlanService")) return;
            fault = stage switch
            {
                "回调换卡" or "回退前换卡" => replacement,
                "回调改码" or "回退前改码" => fault with { ProblemCode = 43 },
                "回调恢复" => fault with { ProblemCode = 0 },
                "回调禁用" => fault with { ProblemCode = 22, AdapterEnabled = false },
                _ => fault
            };
        };
        engine.Start();
        await engine.CheckNowAsync();
        var expected = stage.StartsWith("回退前") ? 1 : 0;
        Assert.Equal(expected, commands.Invocations.Count);
        Assert.Equal(expected, events.Count(e => e == EngineEventKind.HighRiskActionCompleted));
        if (expected == 1) Assert.Equal("pnputil.exe", commands.Invocations[0].FileName);
    }

    [Fact]
    public async Task 明确代码10故障达到阈值后跳过空转与常规冷却并优先重启设备实例()
    {
        var clock = new RecordingTimeProvider();
        var healed = false;
        var scans = 0;
        var wifi = new FakeWifiClient
        {
            ReadDiagnostics = () => healed
                ? new("WLAN", true, true, true, true, "已连接", "", AdapterEnabled: true)
                : Code10Diagnostics(),
            ScanHandler = _ => { scans++; return Task.FromResult(FakeWifiClient.Visible()); }
        };
        var commands = new FakeCommandRunner();
        commands.OnRun = file =>
        {
            if (file == "pnputil.exe") healed = true;
        };
        var policy = new MonitorPolicy
        {
            CheckIntervalSeconds = 60,
            ConsecutiveFailuresBeforeRecovery = 3,
            RecoveryCooldownSeconds = 180,
            EnableAutoSwitch = true,
            EnableCurrentWifiReconnect = true,
            EnableWifiAdapterAutoEnable = true,
            EnableHighRiskRecovery = true,
            EnableWlanServiceRestart = true,
            EnableAdapterRestart = true,
            HighRiskAfterFailedRounds = 2,
            HighRiskCooldownMinutes = 30,
            PreferEthernetWhenHealthy = false
        };
        var events = new List<EngineEventArgs>();
        using var engine = new MonitoringEngine(
            wifi,
            new ScriptedTester((_, _) => Task.FromResult(new ConnectivityReport
            {
                State = healed ? NetworkState.Healthy : NetworkState.AdapterFault,
                CurrentSsid = healed ? "Home-5G" : null,
                Summary = healed ? "Network is healthy." : "无线设备管理器代码 10"
            })),
            commands,
            () => policy,
            () => [new WifiProfile { Ssid = "Backup", Priority = 1, CredentialSaved = true }],
            clock)
        {
            SsidPollInterval = TimeSpan.Zero,
            AdapterEnableSettleDelay = TimeSpan.Zero,
            HighRiskSettleDelay = TimeSpan.Zero
        };
        engine.EngineEvent += (_, e) => events.Add(e);
        engine.Start();

        // 前两次未达阈值，不触发任何重启
        await engine.CheckNowAsync();
        await engine.CheckNowAsync();
        Assert.Empty(commands.Invocations);
        Assert.Equal(2, engine.FailureStreak);

        // 第 3 次达到阈值：无需等待 180 秒冷却或第 2 轮，直接优先执行 pnputil 设备实例重启，且不再重启 WlanSvc
        await engine.CheckNowAsync();

        Assert.Equal(0, scans);
        Assert.DoesNotContain(events, e => e.Kind == EngineEventKind.RecoveryNoActionsEnabled);
        var call = Assert.Single(commands.Invocations);
        Assert.Equal("pnputil.exe", call.FileName);
        Assert.Equal(@"/restart-device PCI\VEN_14C3&DEV_7925\TEST", call.Args);
        Assert.Equal(0, engine.FailureStreak);
        Assert.Equal(0, engine.FailedRecoveryRounds);
    }

    [Fact]
    public async Task 明确代码10设备实例重启未消除故障时回退重启WlanSvc且遵守30分钟冷却且不空扫备用WiFi()
    {
        var clock = new RecordingTimeProvider();
        var scans = 0;
        var wifi = new FakeWifiClient
        {
            ReadDiagnostics = Code10Diagnostics,
            ScanHandler = _ => { scans++; return Task.FromResult(FakeWifiClient.Visible()); }
        };
        var commands = new FakeCommandRunner();
        var tracker = new DeviceFailureTracker();
        tracker.Record(NetworkState.AdapterFault, clock.GetUtcNow(), Code10Diagnostics());
        var budget = new RecoveryBudget(_tempDir);
        var policy = new MonitorPolicy
        {
            CheckIntervalSeconds = 60,
            ConsecutiveFailuresBeforeRecovery = 1,
            RecoveryCooldownSeconds = 180,
            EnableAutoSwitch = true,
            EnableHighRiskRecovery = true,
            EnableWlanServiceRestart = true,
            EnableAdapterRestart = true,
            HighRiskAfterFailedRounds = 2,
            HighRiskCooldownMinutes = 30,
            PreferEthernetWhenHealthy = false
        };
        var highRisk = new BudgetedRecoveryService(
            new HighRiskRecoveryService(commands),
            budget,
            () => TimeSpan.FromMinutes(policy.HighRiskCooldownMinutes),
            tracker.RecordRecoveryAttempt);
        var events = new List<EngineEventArgs>();
        using var engine = new MonitoringEngine(
            wifi,
            new ScriptedTester((_, _) => Task.FromResult(new ConnectivityReport
            {
                State = NetworkState.AdapterFault,
                Summary = "无线设备管理器代码 10"
            })),
            commands,
            () => policy,
            () => [new WifiProfile { Ssid = "Backup", Priority = 1, CredentialSaved = true }],
            clock,
            highRiskService: highRisk)
        {
            SsidPollInterval = TimeSpan.Zero,
            AdapterEnableSettleDelay = TimeSpan.Zero,
            HighRiskSettleDelay = TimeSpan.Zero
        };
        engine.EngineEvent += (_, e) => events.Add(e);
        engine.Start();

        await engine.CheckNowAsync();

        // 先执行 pnputil 设备实例重启，再回退执行 WlanSvc 重启
        Assert.Equal(
            [
                ("pnputil.exe", @"/restart-device PCI\VEN_14C3&DEV_7925\TEST"),
                ("net.exe", "stop WlanSvc"),
                ("net.exe", "start WlanSvc")
            ],
            commands.Invocations);
        Assert.True(tracker.RecoveryAttemptsCompleted);
        Assert.Equal(0, scans);
        Assert.NotNull(engine.RecoveryCooldownUntilUtc);
        Assert.NotNull(engine.HighRiskCooldownUntilUtc);

        // 180 秒普通冷却期内即使跨过 30 秒续试间隔，也不空扫备用 Wi-Fi，且发出带轮次进度的冷却事件
        clock.Now = clock.Now.AddSeconds(40);
        await engine.CheckNowAsync();
        clock.Now = clock.Now.AddSeconds(40);
        await engine.CheckNowAsync();
        Assert.Equal(0, scans);
        var cooldownEvent = events.Last(e => e.Kind == EngineEventKind.RecoveryCooldownActive);
        Assert.True(cooldownEvent.Args.Count >= 4 && cooldownEvent.Args[3] is true);

        // 跨过 180 秒普通冷却但仍在 30 分钟高风险冷却内：不得重复重启设备或服务
        clock.Now = clock.Now.AddSeconds(120);
        await engine.CheckNowAsync();
        Assert.Equal(3, commands.Invocations.Count);
        Assert.Contains(events, e => e.Kind == EngineEventKind.HighRiskCooldownActive);
    }

    [Theory]
    [InlineData("暂停")]
    [InlineData("维护窗口")]
    [InlineData("健康有线")]
    [InlineData("关闭高风险")]
    [InlineData("仅开服务未开网卡")]
    [InlineData("复测期撤权")]
    [InlineData("预算拒绝")]
    public async Task 明确代码10快速通道严格遵守暂停维护有线抑制授权与持久化预算(string scenario)
    {
        var clock = new RecordingTimeProvider();
        var wifi = new FakeWifiClient { ReadDiagnostics = Code10Diagnostics };
        var commands = new FakeCommandRunner();
        var policy = new MonitorPolicy
        {
            CheckIntervalSeconds = 60,
            ConsecutiveFailuresBeforeRecovery = 1,
            RecoveryCooldownSeconds = 180,
            EnableAutoSwitch = true,
            EnableHighRiskRecovery = true,
            EnableWlanServiceRestart = true,
            EnableAdapterRestart = true,
            HighRiskAfterFailedRounds = 2,
            HighRiskCooldownMinutes = 30,
            PreferEthernetWhenHealthy = scenario == "健康有线"
        };

        if (scenario == "暂停") policy.PauseRecoveryUntilUtc = clock.GetUtcNow().AddHours(1);
        if (scenario == "维护窗口")
        {
            policy.EnableMaintenanceWindow = true;
            var local = clock.GetLocalNow();
            policy.MaintenanceStartTime = local.AddMinutes(-5).ToString("HH:mm");
            policy.MaintenanceEndTime = local.AddMinutes(30).ToString("HH:mm");
        }
        if (scenario == "关闭高风险") policy.EnableHighRiskRecovery = false;
        if (scenario == "仅开服务未开网卡") policy.EnableAdapterRestart = false;

        IHighRiskRecoveryService? customHighRisk = null;
        if (scenario == "预算拒绝")
        {
            var budget = new RecoveryBudget(_tempDir);
            Assert.True(budget.TryReserve("Adapter", DateTimeOffset.UtcNow, TimeSpan.FromHours(1)));
            Assert.True(budget.TryReserve("WlanService", DateTimeOffset.UtcNow, TimeSpan.FromHours(1)));
            customHighRisk = new BudgetedRecoveryService(
                new HighRiskRecoveryService(commands), budget, () => TimeSpan.FromHours(1));
        }

        var probes = 0;
        var events = new List<EngineEventArgs>();
        using var engine = new MonitoringEngine(
            wifi,
            new ScriptedTester((_, _) =>
            {
                if (++probes == 2 && scenario == "复测期撤权") policy.EnableHighRiskRecovery = false;
                return Task.FromResult(new ConnectivityReport { State = NetworkState.AdapterFault, Summary = "代码 10" });
            }),
            commands,
            () => policy,
            () => [],
            clock,
            highRiskService: customHighRisk,
            wiredInternetProbe: (_, _) => Task.FromResult((scenario == "健康有线", scenario == "健康有线" ? "以太网" : null)))
        {
            HighRiskSettleDelay = TimeSpan.Zero,
            SsidPollInterval = TimeSpan.Zero,
            AdapterEnableSettleDelay = TimeSpan.Zero
        };
        engine.EngineEvent += (_, e) => events.Add(e);
        engine.Start();
        await engine.CheckNowAsync();

        if (scenario == "仅开服务未开网卡")
        {
            Assert.Equal([("net.exe", "stop WlanSvc"), ("net.exe", "start WlanSvc")], commands.Invocations);
            return;
        }

        Assert.Empty(commands.Invocations);
        Assert.DoesNotContain(events, e => e.Kind == EngineEventKind.HighRiskActionCompleted);
        if (scenario is "暂停" or "维护窗口")
            Assert.Contains(events, e => e.Kind == EngineEventKind.RecoverySuppressedByMaintenanceOrPause);
        if (scenario == "健康有线")
            Assert.Contains(events, e => e.Kind == EngineEventKind.RecoverySuppressedByHealthyEthernet);
        if (scenario == "关闭高风险")
            Assert.Contains(events, e => e.Kind == EngineEventKind.RecoveryNoActionsEnabled
                && e.Args.Count > 0 && e.Args[0]?.ToString()?.Contains("代码 10") == true);
        if (scenario == "预算拒绝")
            Assert.Contains(events, e => e.Kind == EngineEventKind.HighRiskCooldownActive);
    }

    [Fact]
    public async Task 快速通道复测时若不再是明确PnP故障则回退遵守常规轮次门槛()
    {
        var clock = new RecordingTimeProvider();
        var reads = 0;
        var wifi = new FakeWifiClient
        {
            ReadDiagnostics = () => ++reads == 1
                ? Code10Diagnostics()
                : new("WLAN", true, false, true, true, "未连接", "", AdapterEnabled: true),
            ScanHandler = _ => Task.FromResult(FakeWifiClient.Visible())
        };
        var commands = new FakeCommandRunner();
        var policy = new MonitorPolicy
        {
            ConsecutiveFailuresBeforeRecovery = 1,
            RecoveryCooldownSeconds = 180,
            EnableAutoSwitch = false,
            EnableHighRiskRecovery = true,
            HighRiskAfterFailedRounds = 2,
            PreferEthernetWhenHealthy = false
        };
        var probes = 0;
        using var engine = new MonitoringEngine(
            wifi,
            new ScriptedTester((_, _) => Task.FromResult(new ConnectivityReport
            {
                State = ++probes == 1 ? NetworkState.AdapterFault : NetworkState.WifiDisconnected
            })),
            commands,
            () => policy,
            () => [],
            clock)
        { HighRiskSettleDelay = TimeSpan.Zero };
        engine.Start();
        await engine.CheckNowAsync();

        // 复测时已不再是明确 PnP 代码 10，必须回退遵守 2 轮门槛，首轮不得重启
        Assert.Empty(commands.Invocations);
    }

    private JsonElement ReadRecoverySummary(DateTimeOffset now, DiagnosticExportMode mode = DiagnosticExportMode.Privacy,
        Action? atCapture = null)
    {
        var path = Path.Combine(_tempDir, "summary.zip");
        var proxy = new ProxyAndVpnSnapshot(false, null, null, null, null, null, [], [], now);
        var settings = new AppSettings { Policy = new() { HighRiskCooldownMinutes = 30 } };
        DiagnosticBundleExporter.ExportCore(path, settings, _tempDir, proxy, 3, mode, () => { atCapture?.Invoke(); return now; });
        using var archive = ZipFile.OpenRead(path);
        using var summary = JsonDocument.Parse(archive.GetEntry("runtime/recovery-summary.json")!.Open());
        if (File.Exists(Path.Combine(_tempDir, "recovery-budget.json")))
        {
            using var original = JsonDocument.Parse(archive.GetEntry("runtime/recovery-budget.json")!.Open());
            if (atCapture is not null) Assert.True(original.RootElement.TryGetProperty("Adapter", out _));
        }
        return summary.RootElement.Clone();
    }

    [Theory]
    [InlineData(10, 1200, 85800, DiagnosticExportMode.Privacy)]
    [InlineData(60, 0, 82800, DiagnosticExportMode.Detailed)]
    [InlineData(1440, 0, 0, DiagnosticExportMode.Privacy)]
    public void 损坏重建后诊断按设备和整机两个冷却期分别列出剩余秒数(int minutes, int device, int restart, DiagnosticExportMode mode)
    {
        Directory.CreateDirectory(_tempDir);
        var path = Path.Combine(_tempDir, "recovery-budget.json");
        File.WriteAllText(path, "{损坏");
        var reset = new DateTimeOffset(2026, 12, 25, 4, 0, 0, TimeSpan.Zero);
        var budget = new RecoveryBudget(_tempDir);
        Assert.False(budget.TryReserve("Adapter", reset, TimeSpan.FromMinutes(30)));
        var now = reset.AddMinutes(minutes);
        var details = ReadRecoverySummary(now, mode).GetProperty("highRiskBudget");
        Assert.True(details.GetProperty("corruptBackupExists").GetBoolean());
        var record = details.GetProperty("entries").GetProperty("RecordReset");
        Assert.Equal(reset, record.GetProperty("lastRunUtc").GetDateTimeOffset());
        Assert.Equal(device, record.GetProperty("cooldownRemainingSeconds").GetInt32());
        Assert.Equal(device, record.GetProperty("deviceCooldownRemainingSeconds").GetInt32());
        Assert.Equal(restart, record.GetProperty("computerRestartCooldownRemainingSeconds").GetInt32());
        Assert.Equal(TimeSpan.FromSeconds(device), budget.Reserve("Adapter", now, TimeSpan.FromMinutes(30)).Remaining);
        Assert.Equal(TimeSpan.FromSeconds(restart), budget.Reserve("ComputerRestart", now, TimeSpan.FromHours(24)).Remaining);
    }

    [Fact]
    public void 诊断与预算共用较晚的记录时间且与脱敏附件使用同一份快照()
    {
        Directory.CreateDirectory(_tempDir);
        var path = Path.Combine(_tempDir, "recovery-budget.json");
        var now = new DateTimeOffset(2026, 12, 25, 4, 0, 0, TimeSpan.Zero);
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            Adapter = now.AddHours(-1), recordReset = now.AddMinutes(-15), computerRestart = now.AddMinutes(-5)
        }));
        var budget = new RecoveryBudget(_tempDir);
        var adapter = budget.Reserve("Adapter", now, TimeSpan.FromMinutes(30));
        var restart = budget.Reserve("ComputerRestart", now, TimeSpan.FromHours(24));
        var data = ReadRecoverySummary(now, atCapture: () => File.WriteAllText(path, "{}"))
            .GetProperty("highRiskBudget").GetProperty("entries");
        Assert.Equal((long)adapter.Remaining.TotalSeconds, data.GetProperty("Adapter").GetProperty("cooldownRemainingSeconds").GetInt64());
        Assert.Equal((long)restart.Remaining.TotalSeconds, data.GetProperty("computerRestart").GetProperty("cooldownRemainingSeconds").GetInt64());
        Assert.Equal(85500, data.GetProperty("recordReset").GetProperty("computerRestartCooldownRemainingSeconds").GetInt32());
    }

    [Theory]
    [InlineData("""{"Adapter":"2026-12-24T03:00:00Z","adapter":"2026-12-25T03:00:00Z"}""")]
    [InlineData("""{"Adapter":"2026-12-24T03:00:00Z","\uD800":"2026-12-25T03:00:00Z"}""")]
    [InlineData("""{"Adapter":"2026-12-24T03:00:00Z","RecordReset":"\uD800"}""")]
    [InlineData("{}")]
    public void 诊断遇到无效预算不采信局部数据也不触发重建(string content)
    {
        Directory.CreateDirectory(_tempDir);
        var path = Path.Combine(_tempDir, "recovery-budget.json");
        File.WriteAllText(path, content);
        var budget = ReadRecoverySummary(DateTimeOffset.UtcNow).GetProperty("highRiskBudget");
        Assert.Equal("InvalidJson", budget.GetProperty("readError").GetString());
        Assert.Empty(budget.GetProperty("entries").EnumerateObject());
        Assert.Equal(content, File.ReadAllText(path));
        Assert.False(File.Exists(path + ".corrupt"));
    }

    [Fact]
    public void 诊断不得从冲突的心跳字段报告已接受命令()
    {
        Directory.CreateDirectory(_tempDir);
        File.WriteAllText(Path.Combine(_tempDir, "guardian-status.json"),
            """{"ComputerRestart":{"Stage":"Rejected","Stage":"Accepted"}}""");
        Assert.Null(GuardianStatusStore.Read(_tempDir));
        var guardian = ReadRecoverySummary(DateTimeOffset.UtcNow).GetProperty("guardian");
        Assert.False(guardian.GetProperty("statusPresent").GetBoolean());
        Assert.Equal(JsonValueKind.Null, guardian.GetProperty("computerRestart").ValueKind);
    }

    [Theory]
    [InlineData(DiagnosticExportMode.Privacy, true)]
    [InlineData(DiagnosticExportMode.Detailed, false)]
    public void 诊断包始终导出脱敏的恢复摘要含守护身份策略与预算余额(DiagnosticExportMode mode, bool hasBudgetFile)
    {
        Directory.CreateDirectory(Path.Combine(_tempDir, "alerts"));
        var nowUtc = new DateTimeOffset(2026, 12, 25, 4, 0, 0, TimeSpan.Zero);
        GuardianStatusStore.Write(_tempDir, new GuardianStatus(
            ProcessId: 4242,
            ProcessStartedAt: nowUtc.AddHours(-1),
            HeartbeatAt: nowUtc,
            State: "AdapterFault",
            IsChecking: false,
            FailureStreak: 5,
            ControlProtocolVersion: 1,
            RunAccountKind: "SYSTEM",
            FailedRecoveryRounds: 1,
            DeviceFaultSinceUtc: nowUtc.AddMinutes(-3),
            RecoveryCooldownUntilUtc: nowUtc.AddSeconds(120),
            HighRiskCooldownUntilUtc: null));

        if (hasBudgetFile)
        {
            var budget = new RecoveryBudget(_tempDir);
            Assert.True(budget.TryReserve("Adapter", nowUtc.AddMinutes(-10), TimeSpan.FromMinutes(30)));
            HighRiskAlertWriter.Write(
                new HighRiskAlert(nowUtc.AddMinutes(-10), "Adapter", true, true, "AdapterFault", "Healthy"),
                Path.Combine(_tempDir, "alerts"));
        }
        else
        {
            HighRiskAlertWriter.Write(
                new HighRiskAlert(nowUtc, "WlanService", null, null, "AdapterFault", null),
                Path.Combine(_tempDir, "alerts"));
        }

        var settings = new AppSettings
        {
            EnableComputerRestart = true,
            Policy = new MonitorPolicy
            {
                EnableHighRiskRecovery = true,
                HighRiskCooldownMinutes = 30,
                RecoveryCooldownSeconds = 180
            },
            Notifications = new NotificationSettings
            {
                Enabled = true,
                WebhookUrl = "https://example.invalid/hook/top-secret-token-xyz"
            }
        };
        var zipPath = Path.Combine(_tempDir, $"bundle-{mode}.zip");
        var proxy = new ProxyAndVpnSnapshot(false, null, null, null, null, null, [], [], nowUtc);

        DiagnosticBundleExporter.ExportAt(zipPath, settings, _tempDir, proxy, recentDays: 3, mode, nowUtc);

        using var archive = ZipFile.OpenRead(zipPath);
        var summaryEntry = archive.GetEntry("runtime/recovery-summary.json");
        Assert.NotNull(summaryEntry);
        using var reader = new StreamReader(summaryEntry!.Open());
        var json = reader.ReadToEnd();
        Assert.DoesNotContain("top-secret-token-xyz", json);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("SYSTEM", root.GetProperty("guardian").GetProperty("runAccountKind").GetString());
        Assert.Equal(1, root.GetProperty("guardian").GetProperty("failedRecoveryRounds").GetInt32());
        Assert.Equal(180, root.GetProperty("policySnapshot").GetProperty("recoveryCooldownSeconds").GetInt32());
        Assert.Equal(hasBudgetFile, root.GetProperty("highRiskBudget").GetProperty("fileExists").GetBoolean());
        if (hasBudgetFile)
        {
            var adapterEntry = root.GetProperty("highRiskBudget").GetProperty("entries").GetProperty("Adapter");
            Assert.InRange(adapterEntry.GetProperty("cooldownRemainingSeconds").GetInt32(), 1190, 1210);
            Assert.NotNull(archive.GetEntry("alerts/last-high-risk.json"));
            Assert.Equal("Adapter", root.GetProperty("lastHighRiskAlert").GetProperty("action").GetString());
            Assert.True(root.GetProperty("lastHighRiskAlert").GetProperty("commandOk").GetBoolean());
        }
        else
        {
            var alert = root.GetProperty("lastHighRiskAlert");
            Assert.Equal(JsonValueKind.Null, alert.GetProperty("commandOk").ValueKind);
            Assert.Equal(JsonValueKind.Null, alert.GetProperty("networkOkAfter").ValueKind);
        }
    }
}
