using NetGuardian.Core.Localization;
using NetGuardian.Core.Logging;
using NetGuardian.Core.Models;
using NetGuardian.Core.Monitoring;
using NetGuardian.Core.Notifications;
using NetGuardian.Core.Recovery;
using NetGuardian.Core.Settings;
using NetGuardian.Core.Wifi;
using NetGuardian.Core.SystemCommands;
using Xunit;

namespace NetGuardian.Tests;

public sealed class RecoveryOutcomeTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("NetGuardian-round-");
    private readonly RecordingTimeProvider _clock = new();
    private readonly FakeWifiClient _wifi = new();
    private readonly FakeCommandRunner _commands = new();
    private readonly List<WifiProfile> _profiles = [];
    private readonly List<EngineEventArgs> _events = [];
    private readonly List<CheckCompletedEventArgs> _checks = [];
    private readonly List<ProfileRecoveryResultEventArgs> _profilesRecorded = [];
    private readonly List<string> _sequence = [];
    private readonly List<RecoveryCompletedEventArgs> _rounds = [];
    private readonly MonitoringNotifications _notifications = new();
    private readonly Localizer _text = new();
    private readonly List<AlertNotificationMessage> _alerts = [];
    private readonly NotificationSettings _cfg = new() { Enabled = true, WebhookUrl = "https://fixture.invalid/notify" };
    private readonly MonitorPolicy _policy = new()
    {
        CheckIntervalSeconds = 3600, ConsecutiveFailuresBeforeRecovery = 1, EnableAutoSwitch = false,
        EnableCurrentWifiReconnect = false, EnableWifiAdapterAutoEnable = false, EnableDnsFlush = false,
        EnableHighRiskRecovery = true, PreferEthernetWhenHealthy = false, HighRiskAfterFailedRounds = 1
    };

    public void Dispose() => _directory.Delete(true);

    private MonitoringEngine Create(Func<string?, CancellationToken, Task<ConnectivityReport>> probe,
        bool wired = false, IHighRiskRecoveryService? recovery = null, Func<MonitorPolicy?>? highRiskPolicy = null,
        Func<AppSettings?>? recoverySettings = null)
    {
        var engine = new MonitoringEngine(_wifi, new ScriptedTester(probe), _commands,
            () => _policy, () => _profiles, _clock, recovery,
            wiredInternetProbe: (_, _) => Task.FromResult<(bool, string?)>((wired, "Ethernet")), highRiskPolicy: highRiskPolicy,
            recoverySettings: recoverySettings)
        {
            SsidPollInterval = TimeSpan.Zero,
            HighRiskSettleDelay = TimeSpan.Zero,
            AdapterEnableSettleDelay = TimeSpan.Zero
        };
        var journal = new EventJournal(_directory.FullName, _clock);
        journal.ObserveIncidents(engine, "模拟守护");
        engine.RecoveryCompleted += (_, result) =>
        {
            _rounds.Add(result);
            _sequence.Add("整轮-" + result.Outcome);
            if (MonitoringNotifications.Round(result, _cfg, _text) is { } message) _alerts.Add(message);
        };
        engine.EngineEvent += (_, e) =>
        {
            _events.Add(e);
            _sequence.Add(e.Kind.ToString());
            if (MonitoringNotifications.Action(e, _cfg, _text) is { } message) _alerts.Add(message);
        };
        engine.CheckCompleted += (_, e) =>
        {
            _checks.Add(e);
            if (_notifications.Check(e, _policy.ConsecutiveFailuresBeforeRecovery, _cfg, _text) is { } message)
                _alerts.Add(message);
            _sequence.Add("检测-" + e.Report.State);
            journal.RecordCheck(e.Report.State, e.Report.Ok);
        };
        engine.ProfileRecoveryResult += (_, e) => { _profilesRecorded.Add(e); _sequence.Add("候选-" + e.Succeeded); };
        engine.Start();
        return engine;
    }

    private ConnectivityReport Sample(NetworkState state, string? ssid = null)
    {
        _clock.Now = _clock.Now.AddSeconds(1);
        return new()
        {
            State = state, CurrentSsid = ssid, CheckedAt = _clock.Now, SampleStartedAt = _clock.Now.AddMilliseconds(-15),
            Ipv4 = "192.0.2.100", Gateway = "192.0.2.1", WifiInterfaceIndex = 21, NetworkContext = "fixture",
            Summary = $"真实探测-{state}", Probes = [new("HTTPS fixture", state == NetworkState.Healthy, 15, "测试证据")]
        };
    }

    private int Count(EngineEventKind kind) => _events.Count(e => e.Kind == kind);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(0)]
    public async Task 设备恢复动作全部结束后才产生唯一整轮结论(int recoveredAt)
    {
        var actions = 0;
        _commands.OnRun = file => { if (file is "net.exe" or "netsh.exe" && _commands.Invocations.Count % 2 == 0) actions++; };
        ConnectivityReport? last = null;
        using var engine = Create((ssid, _) => Task.FromResult(last = Sample(
            actions > 0 && actions == recoveredAt ? NetworkState.Healthy : NetworkState.WifiDisconnected, ssid)));
        await engine.CheckNowAsync();
        var recovered = recoveredAt != 0;
        Assert.Equal(recoveredAt == 1 ? 1 : 2, Count(EngineEventKind.HighRiskActionCompleted));
        var result = Assert.Single(_rounds);
        Assert.Equal(recovered ? RecoveryOutcome.Recovered : RecoveryOutcome.Failed, result.Outcome);
        Assert.Same(last, result.Report);
        Assert.Equal([AlertEventKind.OfflineDetected,
            .. Enumerable.Repeat(AlertEventKind.HighRiskActionTriggered, recoveredAt == 1 ? 1 : 2),
            recovered ? AlertEventKind.RecoverySucceeded : AlertEventKind.RecoveryFailed], _alerts.Select(m => m.EventKind));
        Assert.Equal(recovered ? 0 : 1, Count(EngineEventKind.RecoveryFailed));
        if (!recovered)
            Assert.True(_sequence.LastIndexOf("HighRiskActionCompleted") < _sequence.IndexOf("RecoveryFailed"));
        var actionsAndResult = File.ReadLines(Assert.Single(Directory.EnumerateFiles(_directory.FullName, "events-*.jsonl")))
            .Select(line => System.Text.Json.JsonSerializer.Deserialize<JournalRecord>(line)!)
            .Where(row => row.Type is "high-risk" || row.Type == "recovery" && row.Action != "started").ToArray();
        Assert.Equal(recoveredAt == 1 ? 2 : 3, actionsAndResult.Length);
        Assert.All(actionsAndResult.SkipLast(1), row => Assert.Equal("high-risk", row.Type));
        Assert.Equal(recovered ? "connected" : "failed", actionsAndResult.Last().Action);
        Assert.Same(last, _checks.Last().Report);
        Assert.Equal(recovered, _checks.Last().Report.Ok);
        Assert.Equal(recovered ? 0 : 1, engine.FailureStreak);
        Assert.Equal(recovered ? 0 : 1, engine.FailedRecoveryRounds);
        Assert.Equal(recovered ? 3600 : 10, _clock.Timer.Due.TotalSeconds);
        var incident = Assert.Single(new IncidentHistoryReader([_directory.FullName]).Read());
        Assert.Equal(recovered ? 1 : 0, incident.VerifiedRecoveries);
        Assert.Equal(recovered ? IncidentOutcome.RecoveredAfterAction : IncidentOutcome.Open, incident.Outcome);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 普通重连与切换必须上报保留原始探针和采样时间的报告(bool reconnect)
    {
        _policy.EnableAutoSwitch = !reconnect;
        _policy.EnableCurrentWifiReconnect = reconnect;
        _wifi.CurrentSsid = "A";
        var target = reconnect ? "A" : "B";
        _profiles.Add(new() { Ssid = target, CredentialSaved = true });
        _wifi.ScanHandler = _ => Task.FromResult(FakeWifiClient.Visible(target));
        _wifi.ConnectSucceedsFor.Add(target);
        ConnectivityReport? healthy = null;
        using var engine = Create((ssid, _) => Task.FromResult(_wifi.ConnectAttempts.Count == 0
            ? Sample(NetworkState.InternetIssue, ssid) : (healthy = Sample(NetworkState.Healthy, target))));
        await engine.CheckNowAsync();
        Assert.Equal(2, _checks.Count);
        Assert.Equal(RecoveryOutcome.Recovered, Assert.Single(_rounds).Outcome);
        Assert.Equal([AlertEventKind.OfflineDetected, AlertEventKind.RecoverySucceeded], _alerts.Select(m => m.EventKind));
        Assert.Same(healthy, _checks.Last().Report);
        Assert.Equal(0, _checks.Last().FailureStreak);
        Assert.True(Assert.Single(_profilesRecorded).Succeeded);
        Assert.Single(_events, e => e.Kind == EngineEventKind.RecoveryWifiConnected);
        Assert.True(_sequence.IndexOf("检测-Healthy") < _sequence.IndexOf("RecoveryWifiConnected"));
        Assert.Equal(0, Count(EngineEventKind.RecoveryFailed));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 同接口同名网络关联到其他系统配置不得认领为目标恢复(bool reconnect)
    {
        _policy.EnableAutoSwitch = !reconnect;
        _policy.EnableCurrentWifiReconnect = reconnect;
        _wifi.CurrentSsid = "A";
        var target = reconnect ? "A" : "B";
        _profiles.Add(new() { Ssid = target, WindowsProfileName = "目标", CredentialSaved = true });
        _wifi.ScanHandler = _ => Task.FromResult(FakeWifiClient.Visible(target));
        _wifi.ConnectHandler = (ssid, _) =>
        {
            _wifi.ReadConnection = () => new(true, true, ssid, "Wi-Fi") { WindowsProfileName = "手动选择" };
            return Task.FromResult(true);
        };
        using var engine = Create((ssid, _) => Task.FromResult(Sample(
            _wifi.ConnectAttempts.Count == 0 ? NetworkState.InternetIssue : NetworkState.Healthy, ssid)));
        await engine.CheckNowAsync();
        Assert.Equal(target, Assert.Single(_wifi.ConnectAttempts));
        Assert.Equal(RecoveryOutcome.Inconclusive, Assert.Single(_rounds).Outcome);
        Assert.Empty(_profilesRecorded);
        Assert.DoesNotContain(_checks, c => c.Report.Ok);
        Assert.Equal(AlertEventKind.OfflineDetected, Assert.Single(_alerts).EventKind);
    }

    [Theory]
    [InlineData("同接口重连")]
    [InlineData("其他接口接管")]
    [InlineData("查询异常")]
    public async Task 设备发令前已有无线关联或无法确认断开时不能重启组件(string change)
    {
        using var engine = Create((ssid, _) => Task.FromResult(Sample(NetworkState.WifiDisconnected, ssid)));
        engine.EngineEvent += (_, e) =>
        {
            if (e.Kind != EngineEventKind.HighRiskActionStarted) return;
            if (change == "查询异常") _wifi.ReadConnection = () => throw new IOException();
            else
            {
                _wifi.CurrentSsid = "手动连接";
                if (change == "其他接口接管") _wifi.ConnectedAdapterName = "无线 3";
            }
        };
        await engine.CheckNowAsync();
        Assert.Equal(1, Count(EngineEventKind.HighRiskActionStarted));
        Assert.Empty(_commands.Invocations);
        Assert.Equal(0, Count(EngineEventKind.HighRiskActionCompleted));
        Assert.Equal(RecoveryOutcome.Inconclusive, Assert.Single(_rounds).Outcome);
        Assert.Equal(0, engine.FailedRecoveryRounds);
        Assert.Null(engine.HighRiskCooldownUntilUtc);
    }

    [Theory]
    [InlineData("接口改变")]
    [InlineData("网络改变")]
    [InlineData("查询失败")]
    [InlineData("查询异常")]
    public async Task 健康探针后出口改变保持快速检测且不发布成功(string change)
    {
        _policy.EnableAutoSwitch = true;
        _profiles.Add(new() { Ssid = "B", Priority = 1, CredentialSaved = true });
        _profiles.Add(new() { Ssid = "C", Priority = 2, CredentialSaved = true });
        _wifi.ScanHandler = _ => Task.FromResult(FakeWifiClient.Visible("B", "C"));
        _wifi.ConnectSucceedsFor.Add("B");
        using var engine = Create((ssid, _) =>
        {
            if (ssid != "B") return Task.FromResult(Sample(NetworkState.InternetIssue, ssid));
            if (change == "接口改变") _wifi.ConnectedAdapterName = "其他";
            if (change == "网络改变") _wifi.CurrentSsid = "人工接管";
            if (change == "查询失败") _wifi.ReadConnection = () => new(false, false);
            if (change == "查询异常") _wifi.ReadConnection = () =>
            {
                _wifi.ReadConnection = null;
                throw new IOException();
            };
            return Task.FromResult(Sample(NetworkState.Healthy, ssid));
        });
        await engine.CheckNowAsync();
        Assert.Equal(["B"], _wifi.ConnectAttempts);
        Assert.Empty(_profilesRecorded);
        Assert.Equal(10, _clock.Timer.Due.TotalSeconds);
        Assert.DoesNotContain(_checks, c => c.Report.Ok);
        Assert.Equal(RecoveryOutcome.Inconclusive, Assert.Single(_rounds).Outcome);
        Assert.Equal(AlertEventKind.OfflineDetected, Assert.Single(_alerts).EventKind);
        Assert.NotEqual(0, engine.FailureStreak);
        Assert.Equal(0, Count(EngineEventKind.RecoveryWifiConnected));
        Assert.Equal(0, Count(EngineEventKind.RecoveryFailed));
        var incident = Assert.Single(new IncidentHistoryReader([_directory.FullName]).Read());
        Assert.Equal(0, incident.VerifiedRecoveries);
        Assert.Contains(incident.Steps, s => s.Kind == IncidentStepKind.Inconclusive && s.Evidence?.Any(p => p.Ok) == true);
    }

    [Theory]
    [InlineData("暂停")]
    [InlineData("有线健康")]
    [InlineData("预算拒绝")]
    [InlineData("无动作")]
    public async Task 抑制和预算拒绝与未执行不发送整轮失败(string reason)
    {
        _policy.EnableHighRiskRecovery = reason != "无动作";
        _policy.PreferEthernetWhenHealthy = reason == "有线健康";
        if (reason == "暂停") _policy.PauseRecoveryUntilUtc = _clock.Now.AddMinutes(1);
        var budget = new RecoveryBudget(_directory.FullName);
        if (reason == "预算拒绝")
        {
            Assert.True(budget.TryReserve("Adapter", DateTimeOffset.UtcNow, TimeSpan.FromHours(1)));
            Assert.True(budget.TryReserve("WlanService", DateTimeOffset.UtcNow, TimeSpan.FromHours(1)));
        }
        var service = new BudgetedRecoveryService(new HighRiskRecoveryService(_commands), budget, () => TimeSpan.FromHours(1));
        using var engine = Create((s, _) => Task.FromResult(Sample(NetworkState.WifiDisconnected, s)),
            wired: reason == "有线健康", recovery: service);
        await engine.CheckNowAsync();
        Assert.Empty(_commands.Invocations);
        Assert.Equal(0, Count(EngineEventKind.RecoveryFailed));
        var result = Assert.Single(_rounds);
        Assert.False(result.Issued);
        Assert.Equal(reason switch
        {
            "预算拒绝" => RecoveryOutcome.BudgetDenied,
            "无动作" => RecoveryOutcome.NotExecuted,
            _ => RecoveryOutcome.Suppressed
        }, result.Outcome);
        Assert.Equal(AlertEventKind.OfflineDetected, Assert.Single(_alerts).EventKind);
        Assert.Equal(0, engine.FailedRecoveryRounds);
        Assert.Equal(0, Count(EngineEventKind.HighRiskActionCompleted));
        Assert.Equal(1, engine.FailureStreak);
    }

    [Theory]
    [InlineData(NetworkState.WifiDisconnected)]
    [InlineData(NetworkState.AdapterFault)]
    public async Task 备用连接失败后确认有线健康不误发公网失败告警(NetworkState state)
    {
        _policy.EnableAutoSwitch = true;
        _policy.PreferEthernetWhenHealthy = true;
        _profiles.Add(new() { Ssid = "B", CredentialSaved = true });
        _wifi.ScanHandler = _ => Task.FromResult(FakeWifiClient.Visible("B"));
        using var engine = Create((ssid, _) => Task.FromResult(Sample(state, ssid)), wired: true);
        await engine.CheckNowAsync();

        Assert.Equal(["B"], _wifi.ConnectAttempts);
        Assert.Empty(_commands.Invocations);
        var round = Assert.Single(_rounds);
        Assert.True(round.Issued);
        Assert.Equal(RecoveryOutcome.Suppressed, round.Outcome);
        Assert.False(round.ReportSuccess);
        Assert.False(round.ReportFailure);
        Assert.Equal(1, Count(EngineEventKind.RecoverySuppressedByHealthyEthernet));
        Assert.Equal(0, Count(EngineEventKind.RecoveryFailed));
        Assert.Equal(AlertEventKind.OfflineDetected, Assert.Single(_alerts).EventKind);
        Assert.Equal(1, engine.FailureStreak);
        Assert.Equal(0, engine.FailedRecoveryRounds);
    }

    [Theory]
    [InlineData("摘要暂停", RecoveryOutcome.Failed)]
    [InlineData("下一个候选", RecoveryOutcome.Failed)]
    [InlineData("候选回调", RecoveryOutcome.Failed)]
    [InlineData("复测超时", RecoveryOutcome.TimedOut)]
    [InlineData("复测异常", RecoveryOutcome.Inconclusive)]
    [InlineData("出口变化", RecoveryOutcome.Inconclusive)]
    [InlineData("健康有线", RecoveryOutcome.Suppressed)]
    [InlineData("磁盘优先有线", RecoveryOutcome.Suppressed)]
    [InlineData("接管后授权不明", RecoveryOutcome.Inconclusive)]
    [InlineData("查询期间接管", RecoveryOutcome.Inconclusive)]
    public async Task 备用复测后拦下后续动作保留已有结论(string when, RecoveryOutcome expected)
    {
        _policy.EnableAutoSwitch = true;
        _policy.PreferEthernetWhenHealthy = when == "健康有线";
        _wifi.CurrentSsid = "A";
        var two = when is "下一个候选" or "候选回调";
        _profiles.Add(new() { Ssid = "B", CredentialSaved = true, Priority = 1 });
        if (two) _profiles.Add(new() { Ssid = "C", CredentialSaved = true, Priority = 2 });
        _wifi.ScanHandler = _ => Task.FromResult(FakeWifiClient.Visible("B", "C"));
        _wifi.ConnectSucceedsFor.Add("B");
        var timeout = when == "复测超时";
        var wired = when is "健康有线" or "磁盘优先有线";
        AppSettings? saved = new() { Policy = _policy, Profiles = _profiles };
        ConnectivityReport? sample = null;
        using var engine = Create((ssid, _) =>
        {
            if (ssid != "B") return Task.FromResult(Sample(NetworkState.InternetIssue, ssid));
            if (when == "复测异常") throw new IOException("模拟探针无法读取");
            return Task.FromResult(sample = Sample(timeout ? NetworkState.WifiDisconnected : NetworkState.InternetIssue, ssid));
        }, wired: wired, recoverySettings: () => saved);
        // 假时钟不会自行结束等待关联的定时器，只能由候选的验证时限取消。
        if (timeout) engine.WifiValidationTimeout = TimeSpan.FromSeconds(1);
        engine.ProfileRecoveryResult += (_, _) =>
        {
            if (when == "下一个候选") _policy.EnableAutoSwitch = false;
        };
        engine.EngineEvent += (_, e) =>
        {
            if (when == "候选回调" && e.Kind == EngineEventKind.RecoverySwitchWifi && e.Args[0] is "C")
                _policy.ConsecutiveFailuresBeforeRecovery = 3;
            if (!two && e.Kind == EngineEventKind.RecoveryWifiSwitchSummary)
            {
                if (when == "出口变化") _wifi.CurrentSsid = "手动接管";
                if (when == "查询期间接管") _wifi.ReadConnection = () =>
                {
                    saved = null;
                    return new(true, true, "B", "Wi-Fi");
                };
                if (when == "接管后授权不明") saved = null;
                else if (when == "磁盘优先有线")
                {
                    saved = saved!.CreateSnapshot();
                    saved.Policy.PreferEthernetWhenHealthy = true;
                    saved.Policy.PauseRecoveryUntilUtc = _clock.Now.AddHours(1);
                }
                else _policy.PauseRecoveryUntilUtc = _clock.Now.AddHours(1);
            }
        };
        await engine.CheckNowAsync().WaitAsync(TimeSpan.FromSeconds(8));

        Assert.Equal(["B"], _wifi.ConnectAttempts);
        Assert.Equal(when == "候选回调" ? 2 : 1, Count(EngineEventKind.RecoverySwitchWifi));
        Assert.Empty(_commands.Invocations);
        var round = Assert.Single(_rounds);
        Assert.True(round.Issued);
        Assert.Equal(expected, round.Outcome);
        var failed = expected == RecoveryOutcome.Failed;
        Assert.Equal(failed, round.ReportFailure);
        Assert.Equal(failed ? 1 : 0, Count(EngineEventKind.RecoveryFailed));
        Assert.Equal(0, engine.FailedRecoveryRounds);
        Assert.Equal(failed ? 2 : 1, _alerts.Count);
        Assert.Equal(wired ? 1 : 0, Count(EngineEventKind.RecoverySuppressedByHealthyEthernet));
        Assert.Equal(failed || wired ? 2 : 1, _checks.Count);
        if (timeout || failed) Assert.Same(sample, round.Report);
        if (failed) Assert.Same(sample, _checks.Last().Report);
    }

    [Fact]
    public async Task 冷却续试已复测失败再撤权只通知一次不增加设备升级计数()
    {
        _policy.EnableAutoSwitch = true;
        _policy.RecoveryCooldownSeconds = 300;
        _wifi.CurrentSsid = "A";
        _profiles.AddRange(new[] { "B", "C" }.Select(s => new WifiProfile { Ssid = s, CredentialSaved = true }));
        _wifi.ConnectSucceedsFor.Add("B");
        var visible = FakeWifiClient.Visible("其他");
        _wifi.ScanHandler = _ => Task.FromResult(visible);
        using var engine = Create((ssid, _) => Task.FromResult(Sample(NetworkState.InternetIssue, ssid)));
        await engine.CheckNowAsync();
        Assert.Equal(RecoveryOutcome.NotExecuted, Assert.Single(_rounds).Outcome);
        var cooldown = engine.RecoveryCooldownUntilUtc;
        _clock.Now = _clock.Now.AddSeconds(31);
        visible = FakeWifiClient.Visible("B", "C");
        engine.ProfileRecoveryResult += (_, _) => _policy.EnableAutoSwitch = false;
        await engine.CheckNowAsync();

        Assert.Equal(["B"], _wifi.ConnectAttempts);
        Assert.Equal(2, _rounds.Count);
        Assert.True(_rounds[1].Retry);
        Assert.Equal(RecoveryOutcome.Failed, _rounds[1].Outcome);
        Assert.Equal([AlertEventKind.OfflineDetected, AlertEventKind.RecoveryFailed], _alerts.Select(a => a.EventKind));
        Assert.Equal(0, engine.FailedRecoveryRounds);
        Assert.Equal(cooldown, engine.RecoveryCooldownUntilUtc);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task 双策略只安排共同允许的设备动作且不漏掉排在后面的网卡(bool service, bool adapter)
    {
        _policy.EnableWlanServiceRestart = false;
        _policy.EnableAdapterRestart = true;
        var disk = new MonitorPolicy
        {
            EnableHighRiskRecovery = true, EnableWlanServiceRestart = service, EnableAdapterRestart = adapter,
            HighRiskAfterFailedRounds = 1, PreferEthernetWhenHealthy = false
        };
        using var engine = Create((ssid, _) => Task.FromResult(Sample(NetworkState.WifiDisconnected, ssid)),
            highRiskPolicy: () => disk);
        await engine.CheckNowAsync();

        var allowed = adapter || !service;
        var round = Assert.Single(_rounds);
        Assert.Equal(allowed, round.Issued);
        Assert.Equal(allowed ? RecoveryOutcome.Failed : RecoveryOutcome.Suppressed, round.Outcome);
        Assert.Equal(allowed ? 1 : 0, Count(EngineEventKind.HighRiskActionStarted));
        Assert.Equal(allowed ? 1 : 0, Count(EngineEventKind.HighRiskActionCompleted));
        Assert.Equal(allowed ? 1 : 0, engine.FailedRecoveryRounds);
        if (!allowed) Assert.Empty(_commands.Invocations);
        else Assert.Equal(["interface set interface name=Wi-Fi admin=disabled", "interface set interface name=Wi-Fi admin=enabled"],
            _commands.Invocations.Select(c => c.Args));
    }

    [Fact]
    public async Task 服务重启复测失败再撤销网卡授权只保留一条动作告警和一条整轮失败()
    {
        _policy.EnableAdapterRestart = true;
        _policy.EnableWlanServiceRestart = true;
        using var engine = Create((ssid, _) => Task.FromResult(Sample(NetworkState.WifiDisconnected, ssid)));
        engine.EngineEvent += (_, e) =>
        {
            if (e.Kind == EngineEventKind.HighRiskActionStarted && e.Args[0] is "Adapter")
                _policy.EnableAdapterRestart = false;
        };
        await engine.CheckNowAsync();

        Assert.Equal(["stop WlanSvc", "start WlanSvc"], _commands.Invocations.Select(c => c.Args));
        Assert.Equal(RecoveryOutcome.Failed, Assert.Single(_rounds).Outcome);
        Assert.Equal([AlertEventKind.OfflineDetected, AlertEventKind.HighRiskActionTriggered, AlertEventKind.RecoveryFailed],
            _alerts.Select(m => m.EventKind));
        Assert.Equal(1, Count(EngineEventKind.RecoveryFailed));
        Assert.Equal(1, engine.FailedRecoveryRounds);
        var records = File.ReadLines(Assert.Single(Directory.EnumerateFiles(_directory.FullName, "events-*.jsonl")))
            .Select(line => System.Text.Json.JsonSerializer.Deserialize<JournalRecord>(line)!).ToArray();
        Assert.Single(records, r => r.Type == "high-risk");
        Assert.Single(records, r => r.Type == "recovery" && r.Action == "failed");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 刷新缓存只使用最终复测结果(bool recovered)
    {
        _policy.EnableDnsFlush = true;
        _wifi.CurrentSsid = "A";
        ConnectivityReport? last = null;
        using var engine = Create((ssid, _) => Task.FromResult(last = Sample(recovered && _commands.Invocations.Count > 0
            ? NetworkState.Healthy : NetworkState.DnsIssue, ssid)));
        await engine.CheckNowAsync();
        Assert.Single(_commands.Invocations);
        Assert.Same(last, _checks.Last().Report);
        Assert.Equal(recovered ? RecoveryOutcome.Recovered : RecoveryOutcome.Failed, Assert.Single(_rounds).Outcome);
        Assert.Equal([AlertEventKind.OfflineDetected, recovered ? AlertEventKind.RecoverySucceeded : AlertEventKind.RecoveryFailed],
            _alerts.Select(m => m.EventKind));
        Assert.Equal(recovered ? 0 : 1, Count(EngineEventKind.RecoveryFailed));
        Assert.Equal(recovered ? 0 : 1, engine.FailureStreak);
        Assert.Equal(recovered ? 3600 : 10, _clock.Timer.Due.TotalSeconds);
    }

    [Fact]
    public async Task 候选通知期间撤权不在故障回放伪造已尝试的动作()
    {
        _policy.EnableAutoSwitch = true;
        _profiles.Add(new() { Ssid = "B", CredentialSaved = true });
        _wifi.ScanHandler = _ => Task.FromResult(FakeWifiClient.Visible("B"));
        using var engine = Create((s, _) => Task.FromResult(Sample(NetworkState.InternetIssue, s)));
        engine.EngineEvent += (_, e) =>
        {
            if (e.Kind == EngineEventKind.RecoverySwitchWifi) _policy.EnableAutoSwitch = false;
        };
        await engine.CheckNowAsync();
        Assert.Empty(_wifi.ConnectAttempts);
        var incident = Assert.Single(new IncidentHistoryReader([_directory.FullName]).Read());
        Assert.Equal(0, incident.SwitchAttempts);
        Assert.Equal(0, new EventJournal(_directory.FullName, _clock).GetSummary().RecoveryAttempts);
    }

    [Theory]
    [InlineData("主动取消", RecoveryOutcome.Cancelled)]
    [InlineData("整轮超时", RecoveryOutcome.TimedOut)]
    [InlineData("探针异常", RecoveryOutcome.Inconclusive)]
    [InlineData("复测中换网", RecoveryOutcome.Inconclusive)]
    public async Task 设备命令返回后复测中断只保留动作告警(string cause, RecoveryOutcome outcome)
    {
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var engine = Create(async (ssid, token) =>
        {
            if (_commands.Invocations.Count == 0) return Sample(NetworkState.WifiDisconnected, ssid);
            entered.TrySetResult();
            if (cause == "探针异常") throw new InvalidOperationException("模拟复测失败");
            if (cause == "复测中换网")
            {
                _wifi.CurrentSsid = "人工网络";
                return Sample(NetworkState.Healthy, ssid);
            }
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException("不应到达");
        });
        if (cause == "整轮超时") engine.CheckTimeout = TimeSpan.FromSeconds(1);
        var check = engine.CheckNowAsync(cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        if (cause == "主动取消")
        {
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check.WaitAsync(TimeSpan.FromSeconds(3)));
        }
        else await check.WaitAsync(TimeSpan.FromSeconds(5));
        var result = Assert.Single(_rounds);
        Assert.Equal(outcome, result.Outcome);
        Assert.True(result.Issued);
        Assert.Equal([AlertEventKind.OfflineDetected, AlertEventKind.HighRiskActionTriggered], _alerts.Select(m => m.EventKind));
        Assert.Contains("确认", _alerts.Last().Body);
        Assert.DoesNotContain(_checks, c => c.Report.Ok);
        Assert.Single(_checks);
        Assert.DoesNotContain(_commands.Invocations, i => i.FileName == "netsh.exe");
        Assert.Equal(10, _clock.Timer.Due.TotalSeconds);
        Assert.False(engine.IsChecking);
    }

    [Theory]
    [InlineData("取消", RecoveryOutcome.Cancelled)]
    [InlineData("超时", RecoveryOutcome.TimedOut)]
    [InlineData("异常", RecoveryOutcome.Inconclusive)]
    [InlineData("异常后已联网", RecoveryOutcome.Recovered)]
    public async Task 设备命令中断后仍保留尝试与独立告警但不冒认修复(string change, RecoveryOutcome outcome)
    {
        _policy.EnableWlanServiceRestart = true;
        _policy.EnableAdapterRestart = false;
        using var cancel = new CancellationTokenSource();
        var budget = new RecoveryBudget(_directory.FullName);
        var service = new BudgetedRecoveryService(new HighRiskRecoveryService(_commands), budget,
            () => TimeSpan.FromHours(1), timeProvider: _clock);
        _commands.OnRun = _ =>
        {
            if (_commands.Invocations.Count != 1) return;
            if (change == "取消")
            {
                cancel.Cancel();
                cancel.Token.ThrowIfCancellationRequested();
            }
            if (change == "超时") throw new TimeoutException();
            throw new IOException();
        };
        var recovered = outcome == RecoveryOutcome.Recovered;
        using var engine = Create((ssid, _) => Task.FromResult(Sample(
            recovered && _commands.Invocations.Count > 0 ? NetworkState.Healthy : NetworkState.WifiDisconnected, ssid)),
            recovery: service);
        if (change == "取消")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.CheckNowAsync(cancel.Token));
        else await engine.CheckNowAsync(cancel.Token);
        Assert.Equal(["stop WlanSvc", "start WlanSvc"], _commands.Invocations.Select(c => c.Args));
        var result = Assert.Single(_rounds);
        Assert.True(result.Issued);
        Assert.False(result.ReportSuccess);
        Assert.False(result.ReportFailure);
        Assert.Equal(outcome, result.Outcome);
        Assert.NotNull(engine.HighRiskCooldownUntilUtc);
        Assert.Equal([AlertEventKind.OfflineDetected, AlertEventKind.HighRiskActionTriggered],
            _alerts.Select(message => message.EventKind));
        Assert.Contains("未确认", _alerts.Last().Body);
        var action = Assert.Single(_events, e => e.Kind == EngineEventKind.HighRiskActionCompleted);
        Assert.Null(action.Args[1]);
        Assert.Equal(recovered, action.Args[2] is true);
        var incident = Assert.Single(new IncidentHistoryReader([_directory.FullName]).Read());
        Assert.Single(incident.Steps, step => step.Kind == IncidentStepKind.ActionStarted);
        Assert.Equal(recovered ? IncidentOutcome.CauseUnknown : IncidentOutcome.Open, incident.Outcome);
        Assert.Equal(new WeeklySummary(1, 1, 0), new EventJournal(_directory.FullName, _clock).GetSummary());
        Assert.Equal(recovered ? 2 : 1, _checks.Count);
        Assert.Equal(recovered ? 0 : 1, engine.FailureStreak);
        Assert.False(budget.TryReserve("WlanService", _clock.Now, TimeSpan.FromHours(1)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 进入设备恢复时策略不可读或已暂停归为抑制(bool paused)
    {
        using var engine = Create((ssid, _) => Task.FromResult(Sample(NetworkState.WifiDisconnected, ssid)),
            highRiskPolicy: () => paused ? new() { PauseRecoveryUntilUtc = _clock.Now.AddHours(1) } : null);
        await engine.CheckNowAsync();
        var result = Assert.Single(_rounds);
        Assert.Equal(RecoveryOutcome.Suppressed, result.Outcome);
        Assert.False(result.Issued);
        Assert.Empty(_commands.Invocations);
        Assert.Null(engine.HighRiskCooldownUntilUtc);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 后一候选出口变化时不沿用前一网络的检测结果或超时(bool firstTimedOut)
    {
        _policy.EnableAutoSwitch = true;
        _wifi.CurrentSsid = "A";
        _profiles.AddRange(new[] { "B", "C" }.Select(s => new WifiProfile { Ssid = s, CredentialSaved = true }));
        _wifi.ScanHandler = _ => Task.FromResult(FakeWifiClient.Visible("B", "C"));
        _wifi.ConnectHandler = (ssid, _) =>
        {
            if (firstTimedOut && ssid == "B") throw new TimeoutException();
            _wifi.CurrentSsid = ssid;
            return Task.FromResult(true);
        };
        using var engine = Create((ssid, _) =>
        {
            if (ssid == "C") _wifi.CurrentSsid = "手动网络";
            return Task.FromResult(Sample(ssid == "C" ? NetworkState.Healthy : NetworkState.InternetIssue, ssid));
        });
        await engine.CheckNowAsync();
        Assert.Equal(["B", "C"], _wifi.ConnectAttempts);
        Assert.Equal(RecoveryOutcome.Inconclusive, Assert.Single(_rounds).Outcome);
        Assert.Equal("A", Assert.Single(_checks).Report.CurrentSsid);
        var failed = Assert.Single(_profilesRecorded);
        Assert.Equal("B", failed.Ssid);
        Assert.False(failed.Succeeded);
        Assert.Equal(1, engine.FailureStreak);
        var incident = Assert.Single(new IncidentHistoryReader([_directory.FullName]).Read());
        Assert.Equal(!firstTimedOut, incident.Steps.Any(s => s.Kind == IncidentStepKind.Failure && s.Target == "B"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 空扫描后首次发令的续试计入尝试且只通知一次(bool healthy)
    {
        _policy.EnableAutoSwitch = true;
        _policy.RecoveryCooldownSeconds = 300;
        _profiles.AddRange(new[] { "B", "C" }.Select(name => new WifiProfile { Ssid = name, CredentialSaved = true }));
        _wifi.CurrentSsid = "A";
        var visible = "未配置";
        _wifi.ScanHandler = _ => Task.FromResult(FakeWifiClient.Visible(visible));
        _wifi.ConnectSucceedsFor.UnionWith(["B", "C"]);
        using var engine = Create((ssid, _) => Task.FromResult(Sample(
            healthy && ssid == "B" ? NetworkState.Healthy : NetworkState.InternetIssue, ssid)));
        await engine.CheckNowAsync();
        Assert.Equal(RecoveryOutcome.NotExecuted, Assert.Single(_rounds).Outcome);
        Assert.Empty(_wifi.ConnectAttempts);
        var cooldown = engine.RecoveryCooldownUntilUtc;
        var initialRounds = engine.FailedRecoveryRounds;
        var journal = new EventJournal(_directory.FullName, _clock);
        Assert.Equal(new WeeklySummary(1, 0, 0), journal.GetSummary());
        _clock.Now = _clock.Now.AddSeconds(31);
        visible = "B";
        await engine.CheckNowAsync();
        Assert.True(_rounds[1].Retry);
        Assert.True(_rounds[1].Issued);
        Assert.Equal(healthy ? RecoveryOutcome.Recovered : RecoveryOutcome.Failed, _rounds[1].Outcome);
        Assert.Equal([AlertEventKind.OfflineDetected, healthy ? AlertEventKind.RecoverySucceeded : AlertEventKind.RecoveryFailed],
            _alerts.Select(alert => alert.EventKind));
        if (!healthy)
        {
            _clock.Now = _clock.Now.AddSeconds(31);
            visible = "C";
            await engine.CheckNowAsync();
            Assert.Equal(["B", "C"], _wifi.ConnectAttempts);
            Assert.Equal(2, _alerts.Count);
            Assert.Equal(1, Count(EngineEventKind.RecoveryFailed));
            Assert.Equal(initialRounds, engine.FailedRecoveryRounds);
            Assert.Equal(cooldown, engine.RecoveryCooldownUntilUtc);
        }
        Assert.Equal(new WeeklySummary(1, 1, healthy ? 1 : 0), journal.GetSummary());
        var rows = File.ReadLines(Assert.Single(Directory.GetFiles(_directory.FullName, "events-*.jsonl")))
            .Select(line => System.Text.Json.JsonSerializer.Deserialize<JournalRecord>(line)!)
            .Where(row => row.Type == "recovery");
        Assert.Equal(["started", healthy ? "connected" : "failed"], rows.Select(row => row.Action));
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    public async Task 计划回切失败保留试探证据但只在确认原网也失效时记录故障(bool rollbackHealthy, bool rollbackAccepted, bool changed)
    {
        _policy.EnablePrimaryFailback = true;
        _profiles.AddRange(new[] { "B", "A" }.Select((s, i) =>
            new WifiProfile { Ssid = s, Priority = i + 1, CredentialSaved = true }));
        _wifi.CurrentSsid = "A";
        _wifi.ScanHandler = _ => Task.FromResult(FakeWifiClient.Visible("A", "B"));
        _wifi.ConnectSucceedsFor.Add("B");
        if (rollbackAccepted) _wifi.ConnectSucceedsFor.Add("A");
        using var engine = Create((ssid, _) =>
        {
            if (changed && _wifi.ConnectAttempts.Count == 2) _wifi.CurrentSsid = "手动网络";
            return Task.FromResult(Sample(_wifi.ConnectAttempts.Count == 0 || rollbackHealthy && ssid == "A"
                ? NetworkState.Healthy : NetworkState.InternetIssue, ssid));
        });
        await engine.CheckNowAsync();
        Assert.Equal(["B", "A"], _wifi.ConnectAttempts);
        Assert.Empty(_rounds);
        Assert.Equal(2, _checks.Count);
        Assert.Equal(rollbackHealthy, _checks.Last().Report.Ok);
        if (changed) Assert.Null(_checks.Last().Report.CurrentSsid);
        var verifiedOutage = !rollbackHealthy && rollbackAccepted && !changed;
        var journal = new EventJournal(_directory.FullName, _clock);
        Assert.Equal(new WeeklySummary(verifiedOutage ? 1 : 0, 0, 0), journal.GetSummary());
        var incidents = new IncidentHistoryReader([_directory.FullName]).Read();
        if (verifiedOutage)
        {
            var issue = Assert.Single(incidents);
            Assert.Equal("A", issue.Steps[0].Target);
            Assert.Equal(IncidentOutcome.Open, issue.Outcome);
        }
        else Assert.Empty(incidents);
        var raw = File.ReadLines(Assert.Single(Directory.GetFiles(_directory.FullName, "events-*.jsonl")))
            .Select(row => System.Text.Json.JsonSerializer.Deserialize<JournalRecord>(row)!.Incident);
        Assert.Contains(raw, step => step is { Kind: IncidentStepKind.ActionResult, Target: "B", Evidence.Count: > 0 });
    }

    [Fact]
    public async Task 刷新命令尚未返回时已经记录动作但不发布最终结果()
    {
        _policy.EnableDnsFlush = true;
        _wifi.CurrentSsid = "A";
        var pending = new TaskCompletionSource<SystemCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _commands.PendingResult = pending.Task;
        using var engine = Create((ssid, _) => Task.FromResult(Sample(NetworkState.DnsIssue, ssid)));
        var check = engine.CheckNowAsync();
        try
        {
            Assert.Single(_commands.Invocations);
            Assert.Empty(_rounds);
            var incident = Assert.Single(new IncidentHistoryReader([_directory.FullName]).Read());
            Assert.Single(incident.Steps, s => s.Kind == IncidentStepKind.ActionStarted && s.Target == "DNS");
        }
        finally
        {
            pending.SetResult(new(1, "测试失败"));
            await check.WaitAsync(TimeSpan.FromSeconds(3));
        }
        Assert.True(Assert.Single(_rounds).ReportFailure);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(1, false)]
    [InlineData(0, true)]
    [InlineData(0, false)]
    public async Task 网关可达时刷新只复测一次且命令失败不冒认恢复(int exitCode, bool healthy)
    {
        _policy.EnableDnsFlush = true;
        _wifi.CurrentSsid = "A";
        _commands.ExitCode = exitCode;
        var probes = 0;
        using var engine = Create((ssid, _) =>
        {
            var sample = Sample(++probes > 1 && healthy ? NetworkState.Healthy : NetworkState.DnsIssue, ssid);
            sample.Probes.Add(new("Gateway ping", true, 1, "本地网关"));
            return Task.FromResult(sample);
        });
        await engine.CheckNowAsync();
        Assert.Equal(2, probes);
        Assert.Single(_commands.Invocations);
        var result = Assert.Single(_rounds);
        Assert.True(result.Issued);
        Assert.Equal(healthy, result.Report.Ok);
        Assert.Equal(healthy && exitCode == 0, result.ReportSuccess);
        Assert.Equal(!healthy, result.ReportFailure);
        Assert.Equal(healthy && exitCode == 0 ? 1 : 0, _alerts.Count(m => m.EventKind == AlertEventKind.RecoverySucceeded));
        Assert.Equal(new WeeklySummary(1, 1, healthy && exitCode == 0 ? 1 : 0),
            new EventJournal(_directory.FullName, _clock).GetSummary());
        var issue = Assert.Single(new IncidentHistoryReader([_directory.FullName]).Read());
        Assert.Equal(!healthy ? IncidentOutcome.Open : exitCode == 0
            ? IncidentOutcome.RecoveredAfterAction : IncidentOutcome.CauseUnknown, issue.Outcome);
    }

    [Fact]
    public async Task 升级前复测已自行恢复不执行设备命令也不计自动修复()
    {
        var probes = 0;
        using var engine = Create((ssid, _) => Task.FromResult(Sample(
            ++probes == 1 ? NetworkState.WifiDisconnected : NetworkState.Healthy, ssid)));
        await engine.CheckNowAsync();
        var result = Assert.Single(_rounds);
        Assert.False(result.Issued);
        Assert.Equal(RecoveryOutcome.Recovered, result.Outcome);
        Assert.True(_checks.Last().Report.Ok);
        Assert.Equal(0, engine.FailureStreak);
        Assert.Equal(0, engine.FailedRecoveryRounds);
        Assert.Equal(AlertEventKind.OfflineDetected, Assert.Single(_alerts).EventKind);
        Assert.Empty(_commands.Invocations);
        Assert.Equal(0, new EventJournal(_directory.FullName, _clock).GetSummary().RecoverySuccesses);
    }

    [Fact]
    public async Task 断网通知发送中恢复时先落盘再补发且整轮结论只送一次()
    {
        _policy.EnableDnsFlush = true;
        _wifi.CurrentSsid = "A";
        using var engine = Create((s, _) => Task.FromResult(Sample(_commands.Invocations.Count == 0
            ? NetworkState.DnsIssue : NetworkState.Healthy, s)));
        var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<(string Id, string Kind)>();
        var service = new AlertNotificationService(_directory.FullName, transport: async (_, json, _, token) =>
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var root = doc.RootElement;
            calls.Add((root.GetProperty("id").GetString()!, root.GetProperty("event").GetString()!));
            if (calls.Count != 1) return (true, null);
            sending.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
            return (false, "临时断网");
        });
        await engine.CheckNowAsync();
        Assert.Equal([AlertEventKind.OfflineDetected, AlertEventKind.RecoverySucceeded], _alerts.Select(m => m.EventKind));
        var first = _notifications.InOrderAsync(() => service.NotifyAsync(_cfg, _alerts.First()));
        await sending.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var flush = _notifications.InOrderAsync(() => service.FlushPendingAsync(_cfg));
        var last = _notifications.InOrderAsync(() => service.NotifyAsync(_cfg, _alerts.Last()));
        Assert.True(_notifications.HasPending);
        Assert.False(flush.IsCompleted);
        Assert.False(last.IsCompleted);
        release.SetResult();
        await Task.WhenAll(first, flush, last).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["OfflineDetected", "OfflineDetected", "RecoverySucceeded"], calls.Select(c => c.Kind));
        Assert.Equal(calls[0].Id, calls[1].Id);
        Assert.NotEqual(calls[0].Id, calls[2].Id);
        Assert.Empty(service.GetPendingSnapshot());
        Assert.False(_notifications.HasPending);
    }

    [Fact]
    public async Task 冷却期续试不重复报失败而下一次成功使用真实样本()
    {
        _policy.EnableAutoSwitch = true;
        _policy.RecoveryCooldownSeconds = 300;
        _profiles.AddRange(new[] { "B", "C", "D" }.Select(name => new WifiProfile { Ssid = name, CredentialSaved = true }));
        var target = "B";
        _wifi.CurrentSsid = "A";
        _wifi.ScanHandler = _ => Task.FromResult(FakeWifiClient.Visible(target));
        _wifi.ConnectSucceedsFor.Add("D");
        using var engine = Create((ssid, _) => Task.FromResult(Sample(
            ssid == "D" ? NetworkState.Healthy : NetworkState.InternetIssue, ssid)));
        foreach (var name in new[] { "B", "C", "D" })
        {
            target = name;
            await engine.CheckNowAsync();
            _clock.Now = _clock.Now.AddSeconds(31);
        }
        Assert.Equal([false, true, true], _rounds.Select(r => r.Retry));
        Assert.Equal([RecoveryOutcome.Failed, RecoveryOutcome.Failed, RecoveryOutcome.Recovered], _rounds.Select(r => r.Outcome));
        Assert.Equal([AlertEventKind.OfflineDetected, AlertEventKind.RecoveryFailed, AlertEventKind.RecoverySucceeded],
            _alerts.Select(m => m.EventKind));
        Assert.Single(_checks, check => check.Report.Ok);
        Assert.Same(_rounds.Last().Report, _checks.Last().Report);
        var journal = new EventJournal(_directory.FullName, _clock);
        Assert.Equal(new WeeklySummary(1, 1, 1), journal.GetSummary());
        // 开始与结果跨越滚动窗口时，成功率只以窗口内开始的轮次为准，原始回放仍保留成功。
        _clock.Now = _clock.Now.AddDays(7).AddSeconds(-45);
        Assert.Equal(new WeeklySummary(0, 0, 0), journal.GetSummary());
        Assert.Equal(IncidentOutcome.RecoveredAfterAction,
            Assert.Single(new IncidentHistoryReader([_directory.FullName]).Read()).Outcome);
        Assert.Equal(0, engine.FailedRecoveryRounds);
    }
}
