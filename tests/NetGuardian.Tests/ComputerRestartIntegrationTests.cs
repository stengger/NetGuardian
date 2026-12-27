using System.IO.Compression;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using NetGuardian.Core.Connectivity;
using NetGuardian.Core.Logging;
using NetGuardian.Core.Models;
using NetGuardian.Core.Monitoring;
using NetGuardian.Core.Network;
using NetGuardian.Core.Recovery;
using NetGuardian.Core.Runtime;
using NetGuardian.Core.Settings;
using NetGuardian.Core.SystemCommands;
using NetGuardian.Core.Wifi;
using Xunit;

namespace NetGuardian.Tests;

public sealed class ComputerRestartIntegrationTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("NetGuardian-restart-");
    private const string AdapterA = @"PCI\TEST\DEVICE_A";
    private const string AdapterB = @"PCI\TEST\DEVICE_B";
    private static readonly DateTimeOffset Start = new(2026, 12, 25, 3, 30, 0, TimeSpan.Zero);
    private static WifiAdapterDiagnostics Fault(string id = AdapterA) =>
        new(id, true, false, null, null, "设备故障", "测试", id, 10);

    public void Dispose() => _dir.Delete(recursive: true);

    // 所有命令只进入此替身。即使生产代码捕获了命令异常，也在每例结束时反查意外调用。
    private sealed class Commands : ISystemCommandRunner
    {
        public List<string> Calls { get; } = [];
        public Func<string, CancellationToken, Task<SystemCommandResult>> Run { get; set; } =
            (_, _) => Task.FromResult(new SystemCommandResult(0, ""));
        public Task<SystemCommandResult> RunAsync(string file, IReadOnlyList<string> args, CancellationToken token)
        {
            var command = (file, args) switch
            {
                ("pnputil.exe", ["/restart-device", AdapterA]) => "PnP",
                ("net.exe", ["stop", "WlanSvc"]) => "Stop",
                ("net.exe", ["start", "WlanSvc"]) => "Start",
                ("shutdown.exe", ["/r", "/t", "60", "/c", "NetGuardian：持续无线设备故障，执行已授权的恢复重启"]) => "Restart",
                _ => "Unexpected"
            };
            Calls.Add(command);
            if (command == "Unexpected") throw new InvalidOperationException("意外的系统命令");
            return Run(command, token);
        }
    }

    // 真实 ConnectivityTester 执行状态分类，所有网络 I/O 和接口快照均为合成数据。
    private sealed class Network : IConnectivityTester, IConnectivityEnvironment, IConnectivityProbes
    {
        public string Condition { get; set; } = "healthy";
        public NetworkSnapshot Capture() => new("Wi-Fi", true, true, "192.0.2.3", "192.0.2.1", 12);
        public Task<bool> PingAsync(string name, TimeSpan timeout, CancellationToken token) => Task.FromResult(true);
        public Task ResolveAsync(string name, CancellationToken token) => Condition == "dns"
            ? Task.FromException(new SocketException((int)SocketError.HostNotFound)) : Task.CompletedTask;
        public Task<HttpStatusCode> HttpsHeadAsync(string host, CancellationToken token) =>
            throw new InvalidOperationException("不能使用未绑定出口");
        public Task<HttpStatusCode> WifiHttpsHeadAsync(string name, IPAddress address, int index, CancellationToken token) =>
            Task.FromResult(Condition == "healthy" ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable);
        public Task<PortalEvidence> WifiPortalAsync(IPAddress address, int index, CancellationToken token) =>
            Task.FromResult(Condition == "portal" ? PortalEvidence.Redirect : PortalEvidence.None);
        public Task<ConnectivityReport> RunFullCheckAsync(MonitorPolicy policy, string? ssid,
            WifiAdapterDiagnostics? wifiDiagnostics = null, CancellationToken cancellationToken = default) =>
            new ConnectivityTester(policy, this, this, requireWifiRoute: true).RunFullCheckAsync(ssid, wifiDiagnostics, cancellationToken);
    }

    private sealed class Scenario : IDisposable
    {
        public readonly string Directory;
        public readonly SettingsStore Store;
        public readonly RecoveryBudget Budget;
        public readonly RecordingTimeProvider Clock = new();
        public readonly Commands Commands = new();
        public readonly FakeWifiClient Wifi = new() { Diagnostics = Fault() };
        public readonly Network Network = new();
        public readonly ComputerRestartCoordinator Restart;
        public readonly MonitoringEngine Engine;
        public readonly EventJournal Journal;
        public readonly List<EngineEventArgs> Events = [];
        public readonly List<RecoveryCompletedEventArgs> Rounds = [];
        public readonly List<ConnectivityReport> Checks = [];
        public readonly List<ComputerRestartResult> Results = [];
        public Action<ComputerRestartResult>? OnResult;
        public bool Wired;
        public Action? OnWiredCheck;
        public Func<MonitorPolicy, CancellationToken, Task<(bool Healthy, string? AdapterName)>>? WiredProbe;
        public AppSettings Settings;
        public string BudgetFile => Path.Combine(Directory, "recovery-budget.json");

        public Scenario(string directory, DateTimeOffset? start = null, bool legacy = false)
        {
            Clock.Now = start ?? Start;
            Directory = directory;
            Budget = new(directory);
            Store = new(Path.Combine(directory, "settings.json"));
            if (!Store.TryLoadPrimary(out Settings))
            {
                Settings = new()
                {
                    EnableComputerRestart = true, DeviceFailureMinutesBeforeRestart = 10,
                    Policy = new()
                    {
                        ConsecutiveFailuresBeforeRecovery = 2, EnableHighRiskRecovery = true,
                        EnableAdapterRestart = !legacy, EnableWlanServiceRestart = !legacy,
                        EnableCurrentWifiReconnect = false, EnableAutoSwitch = false, EnableWifiAdapterAutoEnable = false,
                        HighRiskCooldownMinutes = 30, RecoveryCooldownSeconds = 180, PreferEthernetWhenHealthy = true
                    }
                };
                Store.Save(Settings);
            }
            Journal = new(Path.Combine(directory, "logs"), Clock);
            Restart = new(Store.Path, () => Settings, Budget, result =>
            {
                Results.Add(result);
                Journal.RecordComputerRestart(result);
                OnResult?.Invoke(result);
            });
            AppSettings? Current() => !ManualControlRequestStore.BlocksRecovery(directory, Clock.Now)
                && Store.TryLoadPrimary(out var primary) ? primary : null;
            var highRisk = new BudgetedRecoveryService(new HighRiskRecoveryService(Commands), Budget,
                () => TimeSpan.FromMinutes(Settings.Policy.HighRiskCooldownMinutes),
                authorized: action => RecoveryPlanner.AllowsHighRiskAction(Current()?.Policy, action, Clock.GetLocalNow()),
                timeProvider: Clock);
            Engine = new(Wifi, Network, Commands, () => Settings.Policy, () => Settings.Profiles, Clock,
                highRiskService: highRisk, highRiskPolicy: () => Current()?.Policy,
                wiredInternetProbe: (policy, token) =>
                {
                    OnWiredCheck?.Invoke();
                    return WiredProbe?.Invoke(policy, token) ?? Task.FromResult((Wired, Wired ? "Test" : null));
                },
                recoverySettings: Current, computerRestart: Restart)
            {
                HighRiskSettleDelay = TimeSpan.Zero, AdapterEnableSettleDelay = TimeSpan.Zero
            };
            Engine.CheckCompleted += (_, e) => Checks.Add(e.Report);
            Engine.EngineEvent += (_, e) => Events.Add(e);
            Engine.RecoveryCompleted += (_, e) => Rounds.Add(e);
            Journal.ObserveIncidents(Engine, "后台守护");
            Engine.Start();
        }

        public void Connect(string condition = "healthy")
        {
            Network.Condition = condition;
            Wifi.CurrentSsid = "Lab";
            Wifi.Diagnostics = new("Wi-Fi", true, true, true, true, "已连接", "", AdapterEnabled: true);
        }

        public void ChangeDisk(Action<AppSettings> change)
        {
            var writer = new SettingsStore(Store.Path);
            Assert.True(writer.TryLoadPrimary(out var current));
            change(current);
            writer.Save(current);
        }

        public Task Check(int seconds, CancellationToken token = default)
        {
            Clock.Now = Clock.Now.AddSeconds(seconds);
            return Engine.CheckNowAsync(token).WaitAsync(TimeSpan.FromSeconds(10));
        }

        public async Task BeforeThreshold()
        {
            await Check(0);
            Assert.Empty(Commands.Calls);
            await Check(10);
            for (var i = 0; i < 9; i++) await Check(60);
            await Check(49);
            Assert.DoesNotContain("Restart", Commands.Calls);
        }

        public void Dispose()
        {
            Engine.Dispose();
            Assert.DoesNotContain("Unexpected", Commands.Calls);
            Assert.Empty(Wifi.DisconnectAttempts);
            Assert.Empty(Wifi.ConnectAttempts);
            Assert.Empty(Wifi.AdapterEnableAttempts);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 明确故障只安排双侧允许的服务动作且不会凑齐重启证据(bool legacy)
    {
        using var s = new Scenario(_dir.FullName, legacy: legacy);
        s.Settings.Policy.EnableAdapterRestart = false;
        s.Settings.Policy.EnableWlanServiceRestart = true;
        await s.Check(0);
        await s.Check(10);

        Assert.Equal(["Stop", "Start"], s.Commands.Calls);
        Assert.Equal("WlanService", Assert.Single(s.Events, e => e.Kind == EngineEventKind.HighRiskActionStarted).Args[0]);
        Assert.Equal("WlanService", Assert.Single(s.Events, e => e.Kind == EngineEventKind.HighRiskActionCompleted).Args[0]);
        Assert.Equal(RecoveryOutcome.Failed, Assert.Single(s.Rounds).Outcome);
        Assert.False(s.Restart.RecoveryAttemptsCompleted);
        var ledger = JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(File.ReadAllText(s.BudgetFile))!;
        Assert.Equal("WlanService", Assert.Single(ledger).Key);
        Assert.Empty(s.Results);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task 持续十分钟同一故障仅发出一次模拟重启且保留诊断证据(bool legacy, bool noInterface)
    {
        using var s = new Scenario(_dir.FullName, legacy: legacy);
        // 驱动启动失败可能令 WLAN 接口消失，此时唯一明确的 PnP 设备故障仍是独立证据。
        if (noInterface) s.Wifi.ReadConnection = () => new(false, false, Error: "没有无线接口");
        await s.BeforeThreshold();
        Assert.Equal(Start, s.Restart.FailedSince);
        Assert.True(s.Restart.RecoveryAttemptsCompleted);
        Assert.Equal(["PnP", "Stop", "Start"], s.Commands.Calls);
        Assert.Equal(["Adapter", "WlanService"], s.Events.Where(e => e.Kind == EngineEventKind.HighRiskActionCompleted)
            .Select(e => e.Args[0] as string));
        Assert.All(s.Checks, c =>
        {
            Assert.Equal(NetworkState.AdapterFault, c.State);
            Assert.Contains(c.Probes, p => p.Detail?.Contains("PnP 代码 10") == true);
        });
        Assert.Equal(RecoveryOutcome.Failed, s.Rounds[0].Outcome);
        Assert.Empty(s.Results);
        await s.Check(1);
        await s.Check(30);
        Assert.Equal(["PnP", "Stop", "Start", "Restart"], s.Commands.Calls);
        Assert.Equal([ComputerRestartStage.Reserved, ComputerRestartStage.Requested, ComputerRestartStage.Accepted],
            s.Results.Select(r => r.Stage));
        Assert.True(s.Results[0].BudgetReserved);
        Assert.False(s.Results[0].CommandRequested);
        Assert.True(s.Results[1].CommandRequested);
        Assert.False(s.Results[1].CommandAccepted);
        Assert.True(s.Restart.Latest!.CommandAccepted);
        Assert.False(s.Restart.Latest.RestartConfirmed);
        var ledger = JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(File.ReadAllText(s.BudgetFile))!;
        Assert.Equal(Start.AddSeconds(10), ledger["Adapter"]);
        Assert.Equal(Start.AddSeconds(10), ledger["WlanService"]);
        Assert.Equal(Start.AddMinutes(10), ledger["ComputerRestart"]);
        var records = File.ReadAllLines(Directory.GetFiles(s.Journal.Directory, "events-*.jsonl").Single())
            .Select(line => JsonSerializer.Deserialize<JournalRecord>(line)!).Where(r => r.Type == "computer-restart").ToList();
        Assert.Equal(["Reserved", "Requested", "Accepted"], records.Select(r => r.Action));
        Assert.All(records, r => Assert.Null(r.Ok));
        GuardianStatusStore.Write(s.Directory, new(42, Start, s.Clock.Now, "AdapterFault", false,
            DeviceFaultSinceUtc: s.Restart.FailedSince, ComputerRestart: s.Restart.Latest));
        Assert.Equal(s.Restart.Latest, GuardianStatusStore.Read(s.Directory)!.ComputerRestart);
        var zip = Path.Combine(s.Directory, "inspection.zip");
        DiagnosticBundleExporter.ExportAt(zip, s.Settings, s.Directory, new ProxyAndVpnSnapshot(false, null, null, null,
            null, null, [], [], s.Clock.Now), 3, DiagnosticExportMode.Privacy, s.Clock.Now);
        using var bundle = ZipFile.OpenRead(zip);
        using var summary = JsonDocument.Parse(bundle.GetEntry("runtime/recovery-summary.json")!.Open());
        var result = summary.RootElement.GetProperty("guardian").GetProperty("computerRestart");
        Assert.Equal("Accepted", result.GetProperty("stage").GetString());
        Assert.False(result.GetProperty("restartConfirmed").GetBoolean());
        Assert.DoesNotContain("DEVICE_A", result.GetRawText());
    }

    [Theory]
    [InlineData("PnP")]
    [InlineData("Start")]
    public async Task 任一设备动作恢复公网后立即清空故障证据(string healAt)
    {
        using var s = new Scenario(_dir.FullName);
        s.Commands.Run = (command, _) =>
        {
            if (command == healAt) s.Connect();
            return Task.FromResult(new SystemCommandResult(0, ""));
        };
        await s.BeforeThreshold();
        await s.Check(1);
        Assert.Equal(healAt == "PnP" ? ["PnP"] : new[] { "PnP", "Stop", "Start" }, s.Commands.Calls);
        Assert.Null(s.Restart.FailedSince);
        Assert.False(s.Restart.RecoveryAttemptsCompleted);
        Assert.True(Assert.Single(s.Rounds).ReportSuccess);
        Assert.True(s.Checks[^1].Ok);
        Assert.Empty(s.Results);
    }

    [Theory]
    [InlineData("PnP", "failed")]
    [InlineData("PnP", "timeout")]
    [InlineData("PnP", "exception")]
    [InlineData("PnP", "cancel")]
    [InlineData("PnP", "denied")]
    [InlineData("Stop", "failed")]
    [InlineData("Stop", "timeout")]
    [InlineData("Stop", "exception")]
    [InlineData("Stop", "cancel")]
    [InlineData("Start", "failed")]
    [InlineData("Start", "timeout")]
    [InlineData("Start", "exception")]
    [InlineData("Start", "cancel")]
    [InlineData("Start", "denied")]
    public async Task 未完成的设备动作没有升级资格且已经停止的服务必须收尾(string step, string reason)
    {
        using var s = new Scenario(_dir.FullName);
        using var cancel = new CancellationTokenSource();
        if (reason == "denied")
            Assert.True(s.Budget.TryReserve(step == "PnP" ? "Adapter" : "WlanService", Start, TimeSpan.FromHours(1)));
        s.Commands.Run = (command, token) =>
        {
            if (command == "Start") token.ThrowIfCancellationRequested();
            if (command != step) return Task.FromResult(new SystemCommandResult(0, ""));
            if (reason == "cancel") cancel.Cancel();
            return reason switch
            {
                "failed" => Task.FromResult(new SystemCommandResult(5, "拒绝")),
                "timeout" => Task.FromResult(new SystemCommandResult(124, "超时")),
                "exception" => Task.FromException<SystemCommandResult>(new IOException("模拟异常")),
                _ => Task.FromResult(new SystemCommandResult(0, ""))
            };
        };
        await s.Check(0);
        if (reason == "cancel")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => s.Check(10, cancel.Token));
        else await s.Check(10);
        if (reason == "denied") Assert.DoesNotContain(step, s.Commands.Calls);
        else Assert.Contains(step, s.Commands.Calls);
        if (step == "Stop") Assert.Equal("Start", s.Commands.Calls.Last());
        for (var i = 0; i < 12; i++) await s.Check(60);
        Assert.DoesNotContain("Restart", s.Commands.Calls);
        Assert.False(s.Restart.RecoveryAttemptsCompleted);
        Assert.DoesNotContain("ComputerRestart", File.ReadAllText(s.BudgetFile));
    }

    [Theory]
    [InlineData("upstream", NetworkState.InternetIssue)]
    [InlineData("dns", NetworkState.DnsIssue)]
    [InlineData("portal", NetworkState.InternetIssue)]
    [InlineData("missing", NetworkState.Disconnected)]
    [InlineData("unknown", NetworkState.Failed)]
    [InlineData("noId", NetworkState.AdapterFault)]
    [InlineData("disabled", NetworkState.WifiDisabled)]
    [InlineData("radio", NetworkState.AdapterFault)]
    public async Task 上游门户禁用及不明确的设备故障均不得升级(string condition, NetworkState expected)
    {
        using var s = new Scenario(_dir.FullName);
        switch (condition)
        {
            case "missing": s.Wifi.Diagnostics = new(null, false, false, null, null, "", ""); break;
            case "unknown": s.Wifi.ReadDiagnostics = () => throw new IOException("无法读取"); break;
            case "noId": s.Wifi.Diagnostics = Fault() with { DeviceInstanceId = null }; break;
            case "disabled": s.Wifi.Diagnostics = Fault() with { ProblemCode = 22, AdapterEnabled = false }; break;
            case "radio": s.Wifi.Diagnostics = Fault() with { HardwareRadioOn = false }; break;
            default: s.Connect(condition); break;
        }
        await s.BeforeThreshold();
        await s.Check(1);
        Assert.All(s.Checks, c => Assert.Equal(expected, c.State));
        if (condition == "portal") Assert.Equal(PortalEvidence.Redirect, s.Checks[^1].PortalEvidence);
        Assert.Empty(s.Commands.Calls);
        Assert.Null(s.Restart.FailedSince);
        Assert.Empty(s.Results);
    }

    [Theory]
    [InlineData("device")]
    [InlineData("code")]
    [InlineData("normal")]
    [InlineData("interrupted")]
    [InlineData("noId")]
    [InlineData("stop")]
    [InlineData("gap")]
    public async Task 故障中断后原设备再次出现也需重新积累两类动作(string change)
    {
        using var s = new Scenario(_dir.FullName);
        await s.BeforeThreshold();
        Assert.True(s.Restart.RecoveryAttemptsCompleted);
        switch (change)
        {
            case "device": s.Wifi.Diagnostics = Fault(AdapterB); break;
            case "code": s.Wifi.Diagnostics = Fault() with { ProblemCode = 43 }; break;
            case "normal": s.Connect(); break;
            case "interrupted": s.Wifi.ReadDiagnostics = () => throw new IOException(); break;
            case "noId": s.Wifi.Diagnostics = Fault() with { DeviceInstanceId = null }; break;
            case "stop": s.Engine.Stop(); s.Engine.Start(); break;
            case "gap": s.Clock.Now = s.Clock.Now.AddMinutes(5); break;
        }
        await s.Check(1);
        Assert.False(s.Restart.RecoveryAttemptsCompleted);
        s.Wifi.ReadDiagnostics = null;
        s.Wifi.Diagnostics = Fault();
        s.Wifi.CurrentSsid = null;
        await s.Check(10);
        Assert.True(s.Restart.FailedSince > Start);
        Assert.False(s.Restart.RecoveryAttemptsCompleted);
        Assert.DoesNotContain("Restart", s.Commands.Calls);
    }

    private static void Interrupt(Scenario s, string reason)
    {
        switch (reason)
        {
            case "off": s.ChangeDisk(a => a.EnableComputerRestart = false); break;
            case "memory": s.Settings = new(); break;
            case "risk": s.ChangeDisk(a => a.Policy.EnableHighRiskRecovery = false); break;
            case "oneAction": s.ChangeDisk(a => a.Policy.EnableAdapterRestart = false); break;
            case "threshold": s.ChangeDisk(a => a.DeviceFailureMinutesBeforeRestart = 30); break;
            case "paused": s.ChangeDisk(a => a.Policy.PauseRecoveryUntilUtc = s.Clock.Now.AddHours(1)); break;
            case "maintenance":
                s.ChangeDisk(a =>
                {
                    a.Policy.EnableMaintenanceWindow = true;
                    a.Policy.MaintenanceStartTime = s.Clock.GetLocalNow().AddMinutes(-5).ToString("HH:mm");
                    a.Policy.MaintenanceEndTime = s.Clock.GetLocalNow().AddMinutes(5).ToString("HH:mm");
                });
                break;
            case "manual":
                ManualControlRequestStore.Write(s.Directory, new(Guid.NewGuid(), s.Clock.Now.AddSeconds(30)));
                break;
            case "unknownRequest": File.WriteAllText(Path.Combine(s.Directory, "manual-control.json"), "{"); break;
            case "duplicateExpiry":
                var now = s.Clock.Now;
                File.WriteAllText(Path.Combine(s.Directory, "manual-control.json"),
                    $$"""{"Id":"{{Guid.NewGuid()}}","ExpiresAt":"{{now.AddSeconds(30):O}}","ExpiresAt":"{{now.AddSeconds(-1):O}}"}""");
                break;
            case "missingExpiry":
                File.WriteAllText(Path.Combine(s.Directory, "manual-control.json"), JsonSerializer.Serialize(new { Id = Guid.NewGuid() }));
                break;
            case "stopRequest": File.WriteAllText(Path.Combine(s.Directory, "stop.request"), ""); break;
            case "corrupt": File.WriteAllText(s.Store.Path, "{"); break;
            case "stop": s.Engine.Stop(); break;
            case "ethernet": s.Wired = true; break;
            case "wifi": s.Connect(); break;
            case "device": s.Wifi.Diagnostics = Fault(AdapterB); break;
            case "code": s.Wifi.Diagnostics = Fault() with { ProblemCode = 43 }; break;
            case "disabled": s.Wifi.Diagnostics = Fault() with { ProblemCode = 22 }; break;
            case "recovered": s.Wifi.Diagnostics = Fault() with { ProblemCode = 0 }; break;
            case "unknown": s.Wifi.ReadDiagnostics = () => throw new IOException("不可读"); break;
            default: throw new ArgumentOutOfRangeException(nameof(reason));
        }
    }

    [Theory]
    [InlineData("off")]
    [InlineData("memory")]
    [InlineData("risk")]
    [InlineData("oneAction")]
    [InlineData("threshold")]
    [InlineData("paused")]
    [InlineData("maintenance")]
    [InlineData("manual")]
    [InlineData("unknownRequest")]
    [InlineData("missingExpiry")]
    [InlineData("duplicateExpiry")]
    [InlineData("stopRequest")]
    [InlineData("corrupt")]
    [InlineData("ethernet")]
    public async Task 到达门槛时内存与当前主配置必须同时允许(string reason)
    {
        using var s = new Scenario(_dir.FullName);
        await s.BeforeThreshold();
        Interrupt(s, reason);
        await s.Check(1);
        Assert.DoesNotContain("Restart", s.Commands.Calls);
        Assert.DoesNotContain("ComputerRestart", File.ReadAllText(s.BudgetFile));
        Assert.DoesNotContain(s.Results, r => r.BudgetReserved || r.CommandRequested);
    }

    [Theory]
    [InlineData("off")]
    [InlineData("memory")]
    [InlineData("risk")]
    [InlineData("oneAction")]
    [InlineData("threshold")]
    [InlineData("paused")]
    [InlineData("maintenance")]
    [InlineData("manual")]
    [InlineData("unknownRequest")]
    [InlineData("duplicateExpiry")]
    [InlineData("missingExpiry")]
    [InlineData("stopRequest")]
    [InlineData("corrupt")]
    [InlineData("stop")]
    [InlineData("ethernet")]
    [InlineData("wifi")]
    [InlineData("device")]
    [InlineData("code")]
    [InlineData("disabled")]
    [InlineData("recovered")]
    [InlineData("unknown")]
    public async Task 预留后撤权介入或证据变化不得请求命令也不退还预算(string reason)
    {
        using var s = new Scenario(_dir.FullName);
        await s.BeforeThreshold();
        s.OnResult = r =>
        {
            if (r.Stage == ComputerRestartStage.Reserved) Interrupt(s, reason);
        };
        await s.Check(1);
        Assert.Equal(ComputerRestartStage.Reserved, s.Results.First().Stage);
        Assert.Equal(2, s.Results.Count);
        Assert.True(s.Restart.Latest!.BudgetReserved);
        Assert.False(s.Restart.Latest.CommandRequested);
        Assert.False(s.Restart.Latest.CommandAccepted);
        Assert.Contains(s.Restart.Latest.Stage, new[] { ComputerRestartStage.Suppressed, ComputerRestartStage.Unverified,
            ComputerRestartStage.Cancelled, ComputerRestartStage.DeviceChanged });
        Assert.DoesNotContain("Restart", s.Commands.Calls);
        Assert.Equal(RecoveryBudgetDecision.CoolingDown,
            new RecoveryBudget(s.Directory).Reserve("ComputerRestart", s.Clock.Now.AddHours(23), TimeSpan.FromHours(24)).Decision);
    }

    [Theory]
    [InlineData("off")]
    [InlineData("paused")]
    [InlineData("manual")]
    [InlineData("duplicateExpiry")]
    public async Task 最终设备查询期间修改主配置或人工接管会被重新核实(string reason)
    {
        using var s = new Scenario(_dir.FullName);
        await s.BeforeThreshold();
        var changes = 0;
        s.OnResult = r =>
        {
            if (r.Stage != ComputerRestartStage.Reserved) return;
            s.Wifi.ReadDiagnostics = () =>
            {
                changes++;
                Interrupt(s, reason);
                return Fault();
            };
        };
        await s.Check(1);
        Assert.Equal(1, changes);
        Assert.Equal(ComputerRestartStage.Suppressed, s.Restart.Latest!.Stage);
        Assert.DoesNotContain("Restart", s.Commands.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 预留后的设备查询期间出现新出口必须阻止模拟重启(bool ethernet)
    {
        using var s = new Scenario(_dir.FullName);
        await s.BeforeThreshold();
        var changed = false;
        s.OnResult = result =>
        {
            if (result.Stage != ComputerRestartStage.Reserved) return;
            s.Wifi.ReadDiagnostics = () =>
            {
                // 设备 A 仍报告 Code 10，但系统在等待 PnP 查询期间已取得另一条出口。
                changed = true;
                if (ethernet) s.Wired = true;
                else
                {
                    s.Wifi.CurrentSsid = "Backup";
                    s.Wifi.ConnectedAdapterName = "Wi-Fi 2";
                }
                return Fault();
            };
        };
        await s.Check(1);
        Assert.True(changed);
        Assert.DoesNotContain("Restart", s.Commands.Calls);
        Assert.True(s.Restart.Latest!.BudgetReserved);
        Assert.False(s.Restart.Latest.CommandRequested);
        Assert.Equal(ethernet ? ComputerRestartStage.Suppressed : ComputerRestartStage.DeviceChanged, s.Restart.Latest.Stage);
        Assert.False(new RecoveryBudget(s.Directory).TryReserve("ComputerRestart", s.Clock.Now.AddHours(23), TimeSpan.FromHours(24)));
    }

    [Theory]
    [InlineData("ComputerRestart", false)]
    [InlineData("ComputerRestart", true)]
    [InlineData("Adapter", false)]
    [InlineData("WlanService", true)]
    public async Task 有线探测期间故障设备已变更或禁用不得发出新命令(string action, bool disabled)
    {
        using var s = new Scenario(_dir.FullName);
        var changed = false;
        s.OnWiredCheck = () =>
        {
            if (changed || !File.Exists(s.BudgetFile) || !File.ReadAllText(s.BudgetFile).Contains(action, StringComparison.Ordinal)) return;
            changed = true;
            s.Wifi.Diagnostics = disabled ? Fault() with { ProblemCode = 22, AdapterEnabled = false } : Fault(AdapterB);
        };
        if (action == "ComputerRestart")
        {
            await s.BeforeThreshold();
            await s.Check(1);
            Assert.Equal(["PnP", "Stop", "Start"], s.Commands.Calls);
            Assert.True(s.Restart.Latest!.BudgetReserved);
            Assert.False(s.Restart.Latest.CommandRequested);
            Assert.Equal(ComputerRestartStage.DeviceChanged, s.Restart.Latest.Stage);
        }
        else
        {
            await s.Check(0);
            await s.Check(10);
            Assert.Equal(action == "Adapter" ? Array.Empty<string>() : ["PnP"], s.Commands.Calls);
        }
        Assert.True(changed);
        Assert.False(s.Restart.RecoveryAttemptsCompleted);
    }

    [Theory]
    [InlineData("risk")]
    [InlineData("paused")]
    [InlineData("maintenance")]
    [InlineData("manual")]
    [InlineData("duplicateExpiry")]
    [InlineData("corrupt")]
    public async Task 设备预算写入后复核期间撤销授权不能触发任何设备命令(string reason)
    {
        using var s = new Scenario(_dir.FullName);
        var revoked = false;
        s.Wifi.ReadDiagnostics = () =>
        {
            if (!revoked && File.Exists(s.BudgetFile))
            {
                revoked = true;
                Interrupt(s, reason);
            }
            return Fault();
        };
        await s.Check(0);
        await s.Check(10);
        Assert.True(revoked);
        Assert.Empty(s.Commands.Calls);
        Assert.False(s.Restart.RecoveryAttemptsCompleted);
        Assert.False(Assert.Single(s.Rounds).Issued);
        Assert.DoesNotContain(s.Events, e => e.Kind == EngineEventKind.HighRiskActionCompleted);
    }

    [Theory]
    [InlineData("rejected", ComputerRestartStage.Rejected, 5)]
    [InlineData("timeout", ComputerRestartStage.TimedOut, 124)]
    [InlineData("timeoutException", ComputerRestartStage.TimedOut, null)]
    [InlineData("exception", ComputerRestartStage.Failed, null)]
    [InlineData("cancel", ComputerRestartStage.Cancelled, null)]
    public async Task 重启请求失败中断超时时不宣称完成且不能快速重试(string reason, ComputerRestartStage expected, int? exitCode)
    {
        using var s = new Scenario(_dir.FullName);
        using var cancellation = new CancellationTokenSource();
        await s.BeforeThreshold();
        s.Commands.Run = (_, token) =>
        {
            if (reason == "cancel") cancellation.Cancel();
            return reason switch
            {
                "exception" => Task.FromException<SystemCommandResult>(new IOException("private-error")),
                "timeoutException" => Task.FromException<SystemCommandResult>(new TimeoutException("private-timeout")),
                "cancel" => Task.FromCanceled<SystemCommandResult>(token),
                _ => Task.FromResult(new SystemCommandResult(exitCode!.Value, "private-output"))
            };
        };
        if (reason == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => s.Check(1, cancellation.Token));
        else await s.Check(1);
        Assert.Equal([ComputerRestartStage.Reserved, ComputerRestartStage.Requested, expected], s.Results.Select(r => r.Stage));
        var last = s.Restart.Latest!;
        Assert.True(last.BudgetReserved && last.CommandRequested);
        Assert.False(last.CommandAccepted || last.RestartConfirmed);
        Assert.Equal(exitCode, last.ExitCode);
        Assert.DoesNotContain("private-", JsonSerializer.Serialize(last));
        await s.Check(10);
        Assert.Equal(1, s.Commands.Calls.Count(x => x == "Restart"));
        Assert.Equal(last, s.Restart.Latest);
        Assert.False(new RecoveryBudget(s.Directory).TryReserve("ComputerRestart", s.Clock.Now.AddHours(1), TimeSpan.FromHours(24)));
    }

    [Theory]
    [InlineData("corrupt")]
    [InlineData("empty")]
    [InlineData("badName")]
    [InlineData("duplicateReservation")]
    [InlineData("unwritable")]
    [InlineData("competing")]
    public async Task 最终预算损坏被占用或被其他进程抢先预留时零请求(string reason)
    {
        using var s = new Scenario(_dir.FullName);
        await s.BeforeThreshold();
        var original = File.ReadAllText(s.BudgetFile);
        var corrupt = reason switch
        {
            "corrupt" => "{断写",
            "empty" => "{}",
            "badName" => """{"\uD800":"2026-12-25T03:30:00Z"}""",
            "duplicateReservation" => """{"ComputerRestart":"2026-12-25T03:30:00Z","computerrestart":"2026-12-20T03:30:00Z"}""",
            _ => null
        };
        if (corrupt is not null) File.WriteAllText(s.BudgetFile, corrupt);
        if (reason == "competing")
            Assert.True(new RecoveryBudget(s.Directory).TryReserve("ComputerRestart", s.Clock.Now, TimeSpan.FromHours(24)));
        using (reason == "unwritable" ? File.Open(s.BudgetFile, FileMode.Open, FileAccess.Read, FileShare.Read) : null)
            await s.Check(1);
        var result = Assert.Single(s.Results);
        Assert.Equal(reason == "competing" ? ComputerRestartStage.CoolingDown : ComputerRestartStage.BudgetUnavailable, result.Stage);
        Assert.False(result.BudgetReserved);
        Assert.DoesNotContain("Restart", s.Commands.Calls);
        if (reason == "unwritable") Assert.Equal(original, File.ReadAllText(s.BudgetFile));
        if (corrupt is not null)
        {
            Assert.Equal(corrupt, File.ReadAllText(s.BudgetFile + ".corrupt"));
            Assert.Contains("RecordReset", File.ReadAllText(s.BudgetFile));
            Assert.False(new RecoveryBudget(s.Directory).TryReserve("ComputerRestart", s.Clock.Now.AddHours(23), TimeSpan.FromHours(24)));
        }
    }

    [Fact]
    public async Task 守护接受停止请求后引擎停稳前独立检测不能触发重启()
    {
        using var s = new Scenario(_dir.FullName);
        await s.BeforeThreshold();
        var request = Path.Combine(s.Directory, "stop.request");
        var shutdown = new GuardianShutdown(s.Directory, message => Assert.Fail(message));
        Assert.False(shutdown.TryAcceptRequest());
        File.WriteAllText(request, "停止并等待网络恢复收尾");
        Assert.True(shutdown.TryAcceptRequest());

        // 和定时器一样不使用主循环取消令牌，固定在收到停止请求与调用引擎 Stop 之间完成复核。
        await s.Check(1);
        Assert.DoesNotContain("Restart", s.Commands.Calls);
        Assert.DoesNotContain("ComputerRestart", File.ReadAllText(s.BudgetFile));
        Assert.True(await shutdown.StopAndWaitAsync(() =>
        {
            Assert.True(ManualControlRequestStore.BlocksRecovery(s.Directory, s.Clock.Now));
            s.Engine.Stop();
        }, () => s.Engine.IsChecking, TimeSpan.Zero));
        Assert.False(s.Engine.IsMonitoring);
        Assert.False(File.Exists(request));
        Assert.False(ManualControlRequestStore.BlocksRecovery(s.Directory, s.Clock.Now));
    }

    [Fact]
    public async Task 同时预留的独立预算实例仅一个获得许可()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, 8).Select(async _ =>
        {
            var budget = new RecoveryBudget(_dir.FullName);
            await gate.Task;
            return budget.Reserve("ComputerRestart", Start, TimeSpan.FromHours(24));
        }).ToArray();
        gate.SetResult();
        var decisions = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(decisions, d => d.Granted);
        Assert.All(decisions.Where(d => !d.Granted), d => Assert.Equal(RecoveryBudgetDecision.CoolingDown, d.Decision));
        Assert.False(new RecoveryBudget(_dir.FullName).TryReserve("ComputerRestart", Start.AddHours(24).AddTicks(-1), TimeSpan.FromHours(24)));
    }

    [Theory]
    [InlineData(false, false, 90, false)]
    [InlineData(true, false, 90, false)]
    [InlineData(false, true, 90, false)]
    [InlineData(true, true, 90, false)]
    [InlineData(false, true, 40, true)]
    [InlineData(true, false, 40, true)]
    public async Task 重建守护后设备动作仍遵守两份策略中较长的冷却(bool memory, bool afterReservation, int minutes, bool allowed)
    {
        using (var first = new Scenario(_dir.FullName))
        {
            await first.Check(0);
            await first.Check(10);
            Assert.Equal(["PnP", "Stop", "Start"], first.Commands.Calls);
        }
        using var s = new Scenario(_dir.FullName, Start.AddMinutes(40));
        Dictionary<string, DateTimeOffset> ReadBudget() =>
            JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(File.ReadAllText(s.BudgetFile))!;
        var previous = Start.AddSeconds(10);
        var changed = false;
        void Change()
        {
            if (memory) s.Settings.Policy.HighRiskCooldownMinutes = minutes;
            else s.ChangeDisk(a => a.Policy.HighRiskCooldownMinutes = minutes);
            changed = true;
        }
        if (!afterReservation) Change();
        s.Wifi.ReadDiagnostics = () =>
        {
            if (!changed && ReadBudget()["Adapter"] > previous) Change();
            return Fault();
        };
        await s.Check(0);
        await s.Check(10);
        Assert.True(changed);
        Assert.Equal(allowed, Assert.Single(s.Rounds).Issued);
        Assert.Equal(allowed, s.Restart.RecoveryAttemptsCompleted);
        Assert.Equal(allowed || afterReservation ? s.Clock.Now : previous, ReadBudget()["Adapter"]);
        if (allowed) Assert.Equal(["PnP", "Stop", "Start"], s.Commands.Calls);
        else
        {
            Assert.Empty(s.Commands.Calls);
            Assert.Equal(previous, ReadBudget()["WlanService"]);
            Assert.DoesNotContain(s.Events, e => e.Kind == EngineEventKind.HighRiskActionCompleted);
        }
    }

    [Fact]
    public async Task 重建守护后重新走完设备动作也不能提前获得下一次重启预算()
    {
        foreach (var hours in new[] { 0, 2, 24 })
        {
            using var s = new Scenario(_dir.FullName, Start.AddHours(hours));
            Assert.Null(s.Restart.FailedSince);
            await s.BeforeThreshold();
            Assert.True(s.Restart.RecoveryAttemptsCompleted);
            await s.Check(1);
            Assert.Equal(hours == 2 ? 0 : 1, s.Commands.Calls.Count(c => c == "Restart"));
            Assert.Equal(hours == 2 ? ComputerRestartStage.CoolingDown : ComputerRestartStage.Accepted, s.Restart.Latest!.Stage);
        }
    }

    [Fact]
    public async Task 终审和命令等待期间引擎不允许并发检测或重复请求()
    {
        using var s = new Scenario(_dir.FullName);
        await s.BeforeThreshold();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<SystemCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        s.Commands.Run = (_, token) =>
        {
            entered.SetResult();
            return release.Task.WaitAsync(token);
        };
        var active = s.Check(1);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(s.Engine.IsChecking);
            var count = s.Checks.Count;
            await s.Engine.CheckNowAsync().WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(count, s.Checks.Count);
            Assert.Equal(ComputerRestartStage.Requested, s.Restart.Latest!.Stage);
            Assert.False(s.Restart.Latest.CommandAccepted);
            Assert.Equal(1, s.Commands.Calls.Count(c => c == "Restart"));
        }
        finally
        {
            release.TrySetResult(new SystemCommandResult(0, ""));
            await active;
        }
        Assert.False(s.Engine.IsChecking);
        Assert.True(s.Restart.Latest!.CommandAccepted);
    }

    [Fact]
    public async Task 维护窗口交错修改不得在故障门槛解除保护并请求重启()
    {
        using var s = new Scenario(_dir.FullName);
        await s.BeforeThreshold();
        var now = s.Clock.GetLocalNow().AddSeconds(1);
        string At(int minutes) => now.AddMinutes(minutes).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        s.ChangeDisk(x =>
        {
            x.Policy.MaintenanceStartTime = At(-30);
            x.Policy.MaintenanceEndTime = At(60);
        });
        var other = new SettingsStore(s.Store.Path);
        var a = s.Store.Load();
        var b = other.Load();
        a.Policy.EnableMaintenanceWindow = b.Policy.EnableMaintenanceWindow = true;
        a.Policy.MaintenanceStartTime = b.Policy.MaintenanceEndTime = At(-60);
        Assert.True(a.Policy.IsRecoverySuppressed(now, out _));
        Assert.True(b.Policy.IsRecoverySuppressed(now, out _));
        s.Store.Save(a);
        var conflict = Record.Exception(() => other.Save(b));

        // 内存仍允许恢复，必须由磁盘上的最新维护窗口阻断预算和命令。
        await s.Check(1);
        Assert.DoesNotContain("Restart", s.Commands.Calls);
        Assert.DoesNotContain("ComputerRestart", File.ReadAllText(s.BudgetFile));
        Assert.IsType<SettingsConflictException>(conflict);
    }

    [Theory]
    [InlineData("manual-control.lock")]
    [InlineData("settings.json.write.lock")]
    public async Task 最后发令前人工接管或配置事务持锁时不能重启(string file)
    {
        using var s = new Scenario(_dir.FullName);
        await s.BeforeThreshold();
        using var occupied = File.Open(Path.Combine(s.Directory, file), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        await s.Check(1);
        Assert.True(s.Restart.Latest!.BudgetReserved);
        Assert.False(s.Restart.Latest.CommandRequested);
        Assert.Equal(ComputerRestartStage.Unverified, s.Restart.Latest.Stage);
        Assert.DoesNotContain("Restart", s.Commands.Calls);
    }

    [Theory]
    [InlineData("PnP")]
    [InlineData("Start")]
    public async Task 同次长故障中后一次设备动作失败不能沿用前一次的成功(string failed)
    {
        using var s = new Scenario(_dir.FullName);
        s.Settings.DeviceFailureMinutesBeforeRestart = 35;
        s.Store.Save(s.Settings);
        await s.BeforeThreshold();
        Assert.True(s.Restart.RecoveryAttemptsCompleted);
        s.Commands.Run = (command, _) => Task.FromResult(new SystemCommandResult(command == failed ? 5 : 0, ""));
        for (var n = 0; n < 26; n++) await s.Check(60);
        Assert.Equal(2, s.Commands.Calls.Count(c => c == failed));
        Assert.DoesNotContain("Restart", s.Commands.Calls);
        Assert.False(s.Restart.RecoveryAttemptsCompleted);
    }

    [Fact]
    public async Task 最终复核中时钟跳变使故障证据失效()
    {
        using var s = new Scenario(_dir.FullName);
        await s.BeforeThreshold();
        s.OnResult = r =>
        {
            if (r.Stage == ComputerRestartStage.Reserved) s.Clock.Now = s.Clock.Now.AddHours(1);
        };
        await s.Check(1);
        Assert.True(s.Restart.Latest!.BudgetReserved);
        Assert.False(s.Restart.Latest.CommandRequested);
        Assert.DoesNotContain("Restart", s.Commands.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 设备查询期间新启用有线保护不能当作已做过探测(bool inPlace)
    {
        using var s = new Scenario(_dir.FullName);
        s.Wired = true;
        s.Settings.Policy.PreferEthernetWhenHealthy = false;
        s.ChangeDisk(a => a.Policy.PreferEthernetWhenHealthy = false);
        var changed = false;
        s.Wifi.ReadDiagnostics = () =>
        {
            if (!changed && File.Exists(s.BudgetFile))
            {
                if (!inPlace) s.Settings = s.Settings.CreateSnapshot();
                s.Settings.Policy.PreferEthernetWhenHealthy = true;
                changed = true;
            }
            return Fault();
        };
        await s.Check(0);
        await s.Check(10);
        Assert.True(changed);
        Assert.Empty(s.Commands.Calls);
        Assert.False(Assert.Single(s.Rounds).Issued);
    }

    [Theory]
    [InlineData("before", 0, RecoveryOutcome.Failed)]
    [InlineData("before", 124, RecoveryOutcome.TimedOut)]
    [InlineData("started", 5, RecoveryOutcome.Failed)]
    [InlineData("started", -1, RecoveryOutcome.Inconclusive)]
    [InlineData("paused", 0, RecoveryOutcome.Failed)]
    [InlineData("paused", 124, RecoveryOutcome.TimedOut)]
    [InlineData("threshold", 0, RecoveryOutcome.Failed)]
    [InlineData("threshold", -1, RecoveryOutcome.Inconclusive)]
    [InlineData("ethernet", 0, RecoveryOutcome.Suppressed)]
    [InlineData("ethernet", 124, RecoveryOutcome.TimedOut)]
    [InlineData("ethernet", -1, RecoveryOutcome.Inconclusive)]
    public async Task 第二项设备动作被拦截不能覆盖首项实测或未确认的结论(string when, int exitCode, RecoveryOutcome expected)
    {
        using var s = new Scenario(_dir.FullName);
        s.Commands.Run = (_, _) => exitCode == -1
            ? Task.FromException<SystemCommandResult>(new IOException("模拟设备命令无法确认"))
            : Task.FromResult(new SystemCommandResult(exitCode, ""));
        s.Engine.EngineEvent += (_, e) =>
        {
            if (when == "before" && e.Kind == EngineEventKind.HighRiskActionCompleted && e.Args[0] is "Adapter"
                || when == "started" && e.Kind == EngineEventKind.HighRiskActionStarted && e.Args[0] is "WlanService")
                s.ChangeDisk(a => a.Policy.EnableWlanServiceRestart = false);
        };
        s.Wifi.ReadDiagnostics = () =>
        {
            if (File.Exists(s.BudgetFile) && File.ReadAllText(s.BudgetFile).Contains("WlanService", StringComparison.Ordinal))
            {
                s.Wifi.ReadDiagnostics = null;
                if (when == "paused") s.ChangeDisk(a => a.Policy.PauseRecoveryUntilUtc = s.Clock.Now.AddHours(1));
                if (when == "threshold") s.ChangeDisk(a => a.Policy.ConsecutiveFailuresBeforeRecovery = 5);
                if (when == "ethernet") s.Wired = true;
            }
            return Fault();
        };

        await s.Check(0);
        await s.Check(10);

        Assert.Equal(["PnP"], s.Commands.Calls);
        Assert.Equal("Adapter", Assert.Single(s.Events, e => e.Kind == EngineEventKind.HighRiskActionCompleted).Args[0]);
        Assert.Equal(when == "before" ? 1 : 2, s.Events.Count(e => e.Kind == EngineEventKind.HighRiskActionStarted));
        Assert.Equal(when is "paused" or "threshold" or "ethernet",
            File.ReadAllText(s.BudgetFile).Contains("WlanService", StringComparison.Ordinal));
        var round = Assert.Single(s.Rounds);
        Assert.True(round.Issued);
        Assert.Equal(expected, round.Outcome);
        Assert.Equal(NetworkState.AdapterFault, round.Report.State);
        Assert.Equal(expected == RecoveryOutcome.Failed, round.ReportFailure);
        Assert.Equal(expected == RecoveryOutcome.Failed ? 1 : 0, s.Events.Count(e => e.Kind == EngineEventKind.RecoveryFailed));
        var unconfirmed = expected is RecoveryOutcome.TimedOut or RecoveryOutcome.Inconclusive;
        Assert.Equal(unconfirmed ? 2 : 3, s.Checks.Count);
        Assert.Equal(unconfirmed ? null : Start, s.Restart.FailedSince);
        Assert.False(s.Restart.RecoveryAttemptsCompleted);
        Assert.Empty(s.Results);
    }

    [Theory]
    [InlineData("Adapter")]
    [InlineData("WlanService")]
    public async Task 设备发令前查询期间出现健康有线出口时只保留已经执行的动作(string action)
    {
        using var s = new Scenario(_dir.FullName);
        s.Wifi.ReadDiagnostics = () =>
        {
            if (File.Exists(s.BudgetFile) && File.ReadAllText(s.BudgetFile).Contains(action, StringComparison.Ordinal))
                s.Wired = true;
            return Fault();
        };
        await s.Check(0);
        await s.Check(10);
        Assert.True(s.Wired);
        Assert.Equal(action == "Adapter" ? Array.Empty<string>() : ["PnP"], s.Commands.Calls);
        Assert.Contains(s.Events, e => e.Kind == EngineEventKind.RecoverySuppressedByHealthyEthernet);
        Assert.False(s.Restart.RecoveryAttemptsCompleted);
        Assert.Equal(action == "WlanService", Assert.Single(s.Rounds).Issued);
    }

    private sealed class Ethernet(string name) : NetworkInterface
    {
        public override string Name => name;
        public override OperationalStatus OperationalStatus => OperationalStatus.Up;
        public override NetworkInterfaceType NetworkInterfaceType => NetworkInterfaceType.Ethernet;
    }

    [Theory]
    [InlineData("exception", false)]
    [InlineData("timeout", false)]
    [InlineData("unhealthy", false)]
    [InlineData("exception", true)]
    [InlineData("timeout", true)]
    [InlineData("unhealthy", true)]
    public async Task 第一张有线网卡探测异常也要识别另一健康出口(string reason, bool final)
    {
        using var s = new Scenario(_dir.FullName);
        if (final) await s.BeforeThreshold();
        var probes = new List<string>();
        s.WiredProbe = (policy, token) => MonitoringEngine.ProbeActiveEthernetInternetAsync(policy, token,
            () => [new Ethernet("A"), new Ethernet("B"), new Ethernet("C")], (nic, _, _, _) =>
            {
                probes.Add(nic.Name);
                return nic.Name == "A" ? reason switch
                {
                    "exception" => Task.FromException<bool>(new HttpRequestException()),
                    "timeout" => Task.FromException<bool>(new TaskCanceledException()),
                    _ => Task.FromResult(false)
                } : Task.FromResult(true);
            });
        if (final)
        {
            await s.Check(1);
            Assert.Equal(["PnP", "Stop", "Start"], s.Commands.Calls);
            Assert.Equal(ComputerRestartStage.Suppressed, s.Restart.Latest!.Stage);
            Assert.False(s.Restart.Latest.BudgetReserved);
            Assert.DoesNotContain("ComputerRestart", File.ReadAllText(s.BudgetFile));
        }
        else
        {
            await s.Check(0);
            await s.Check(10);
            Assert.Empty(s.Commands.Calls);
            Assert.False(File.Exists(s.BudgetFile));
            var alert = Assert.Single(s.Events, e => e.Kind == EngineEventKind.RecoverySuppressedByHealthyEthernet);
            Assert.Equal("B", alert.Args[0]);
        }
        Assert.Equal(["A", "B"], probes);
    }

    [Theory]
    [InlineData("first")]
    [InlineData("reserved")]
    [InlineData("final")]
    public async Task 有线单项超时且没有其他健康出口时保留超时结论且不发令(string phase)
    {
        using var s = new Scenario(_dir.FullName);
        if (phase == "final") await s.BeforeThreshold();
        var probes = new List<string>();
        s.WiredProbe = (policy, token) => phase == "reserved" && !File.Exists(s.BudgetFile)
            ? Task.FromResult((false, (string?)null))
            : MonitoringEngine.ProbeActiveEthernetInternetAsync(policy, token,
                () => [new Ethernet("A"), new Ethernet("B")], (nic, _, _, _) =>
                {
                    probes.Add(nic.Name);
                    return nic.Name == "A" ? Task.FromException<bool>(new TaskCanceledException()) : Task.FromResult(false);
                });
        if (phase == "final")
        {
            await s.Check(1);
            Assert.Equal(ComputerRestartStage.TimedOut, s.Restart.Latest!.Stage);
            Assert.False(s.Restart.Latest.BudgetReserved);
            Assert.DoesNotContain("Restart", s.Commands.Calls);
        }
        else
        {
            await s.Check(0);
            await s.Check(10);
            var round = Assert.Single(s.Rounds);
            Assert.False(round.Issued);
            Assert.Equal(RecoveryOutcome.TimedOut, round.Outcome);
            Assert.Empty(s.Commands.Calls);
            Assert.Equal(phase == "reserved", File.Exists(s.BudgetFile));
            if (phase == "reserved")
            {
                var budget = JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(File.ReadAllText(s.BudgetFile))!;
                Assert.Equal("Adapter", Assert.Single(budget).Key);
                Assert.Single(s.Events, e => e.Kind == EngineEventKind.HighRiskActionStarted);
            }
        }
        Assert.Equal(["A", "B"], probes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 未能枚举有线接口时无依据发令也不能记作已重启(bool final)
    {
        using var s = new Scenario(_dir.FullName);
        if (final) await s.BeforeThreshold();
        s.WiredProbe = (policy, token) => MonitoringEngine.ProbeActiveEthernetInternetAsync(policy, token,
            () => throw new NetworkInformationException(), (_, _, _, _) => throw new InvalidOperationException());
        if (final)
        {
            await s.Check(1);
            Assert.Equal(ComputerRestartStage.Unverified, s.Restart.Latest!.Stage);
            Assert.False(s.Restart.Latest.BudgetReserved);
            Assert.DoesNotContain("Restart", s.Commands.Calls);
        }
        else
        {
            await s.Check(0);
            await s.Check(10);
            Assert.Equal(RecoveryOutcome.Inconclusive, Assert.Single(s.Rounds).Outcome);
            Assert.Empty(s.Commands.Calls);
            Assert.False(File.Exists(s.BudgetFile));
        }
    }

    [Fact]
    public async Task 有线多网卡探测遇到整轮取消不得调度下一张网卡()
    {
        using var stop = new CancellationTokenSource();
        var probes = new List<string>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MonitoringEngine.ProbeActiveEthernetInternetAsync(
            new(), stop.Token, () => [new Ethernet("A"), new Ethernet("B")], (nic, _, _, _) =>
            {
                probes.Add(nic.Name);
                stop.Cancel();
                return Task.FromResult(false);
            }));
        Assert.Equal(["A"], probes);
    }

    [Fact]
    public async Task 设备动作回调后已有健康有线出口时不能执行新命令()
    {
        using var s = new Scenario(_dir.FullName);
        s.Engine.EngineEvent += (_, e) => { if (e.Kind == EngineEventKind.HighRiskActionStarted) s.Wired = true; };
        await s.Check(0);
        await s.Check(10);
        Assert.True(s.Wired);
        Assert.Empty(s.Commands.Calls);
        Assert.Contains(s.Events, e => e.Kind == EngineEventKind.RecoverySuppressedByHealthyEthernet);
        Assert.False(Assert.Single(s.Rounds).Issued);
    }

    [Fact]
    public async Task 整轮截止中断正在等待的重启命令时报告超时并继续保留预算()
    {
        using var s = new Scenario(_dir.FullName);
        await s.BeforeThreshold();
        s.Engine.CheckTimeout = TimeSpan.FromSeconds(2);
        s.Commands.Run = (_, token) =>
            new TaskCompletionSource<SystemCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously).Task.WaitAsync(token);
        await s.Check(1);
        Assert.False(s.Engine.IsChecking);
        Assert.Equal(ComputerRestartStage.TimedOut, s.Restart.Latest!.Stage);
        Assert.True(s.Restart.Latest.CommandRequested && s.Restart.Latest.BudgetReserved);
        Assert.False(s.Restart.Latest.CommandAccepted || s.Restart.Latest.RestartConfirmed);
        Assert.False(new RecoveryBudget(s.Directory).TryReserve("ComputerRestart", s.Clock.Now.AddHours(1), TimeSpan.FromHours(24)));
        Assert.Equal(1, s.Commands.Calls.Count(c => c == "Restart"));
    }
}
