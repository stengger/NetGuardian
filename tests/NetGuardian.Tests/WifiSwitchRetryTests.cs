using NetGuardian.Core.Logging;
using NetGuardian.Core.Models;
using NetGuardian.Core.Monitoring;
using NetGuardian.Core.Wifi;
using Xunit;

namespace NetGuardian.Tests;

public sealed class WifiSwitchRetryTests
{
    private readonly RecordingTimeProvider _clock = new();
    private readonly FakeWifiClient _wifi = new() { CurrentSsid = "主网" };
    private readonly FakeCommandRunner _commands = new();
    private readonly MonitorPolicy _policy = new()
    {
        ConsecutiveFailuresBeforeRecovery = 1, EnableCurrentWifiReconnect = false,
        PreferEthernetWhenHealthy = false, EnableHighRiskRecovery = true, HighRiskAfterFailedRounds = 2
    };
    private readonly List<EngineEventArgs> _events = [];
    private string[] _visible = ["A"];
    private int _scans;
    private NetworkState _state = NetworkState.InternetIssue;
    private WifiSwitchSummary Summary => Assert.IsType<WifiSwitchSummary>(
        _events.Last(e => e.Kind == EngineEventKind.RecoveryWifiSwitchSummary).Args[6]);

    private MonitoringEngine Create(params string[] configured)
    {
        _wifi.ScanHandler ??= _ =>
        {
            _scans++;
            return Task.FromResult(FakeWifiClient.Visible(_visible));
        };
        var profiles = configured.Select((ssid, index) =>
            new WifiProfile { Ssid = ssid, Priority = index + 1, CredentialSaved = true }).ToArray();
        var engine = new MonitoringEngine(_wifi, new ScriptedTester((ssid, _) =>
            Task.FromResult(new ConnectivityReport { CurrentSsid = ssid, State = ssid == "热点" ? NetworkState.Healthy : _state })),
            _commands, () => _policy, () => profiles, _clock)
        {
            SsidPollInterval = TimeSpan.Zero, AdapterEnableSettleDelay = TimeSpan.Zero, HighRiskSettleDelay = TimeSpan.Zero
        };
        engine.EngineEvent += (_, e) => _events.Add(e);
        return engine;
    }

    [Fact]
    public async Task 快速拒绝释放验证名额但最多六次请求()
    {
        _visible = ["A", "B", "C", "D", "E", "F", "G"];
        using var engine = Create(_visible);
        engine.Start();
        await engine.CheckNowAsync();
        Assert.Equal(_visible.Take(6), _wifi.ConnectAttempts);
        Assert.Equal(1, Summary.Truncated);
        Assert.Equal(6, Summary.Attempted);
        _clock.Now = _clock.Now.AddSeconds(30);
        await engine.CheckNowAsync();
        Assert.Equal(_visible, _wifi.ConnectAttempts);
        Assert.True(Summary.Retry);
        Assert.Equal(6, Summary.Cooling);
        Assert.Equal(1, Summary.Attempted);
    }

    [Fact]
    public async Task 三个公网失败后冷却期只续试剩余网络且不累计恢复轮次()
    {
        _visible = ["A", "B", "C", "D"];
        _wifi.ConnectSucceedsFor.UnionWith(_visible);
        using var engine = Create(_visible);
        engine.Start();
        await engine.CheckNowAsync();
        Assert.Equal(_visible.Take(3), _wifi.ConnectAttempts);
        Assert.Contains("公网 InternetIssue", Summary.Details);
        Assert.Equal(1, Summary.Truncated);
        _clock.Now = _clock.Now.AddSeconds(29);
        await engine.CheckNowAsync();
        Assert.Equal(1, _scans);
        _policy.EnableCurrentWifiReconnect = _policy.EnableDnsFlush = true;
        _state = NetworkState.DnsIssue;
        _clock.Now = _clock.Now.AddSeconds(1);
        await engine.CheckNowAsync();
        Assert.Equal(_visible, _wifi.ConnectAttempts);
        Assert.Empty(_commands.Invocations);
        Assert.Single(_events, e => e.Kind == EngineEventKind.RecoveryFailed);
        _state = NetworkState.AdapterFault;
        _policy.HighRiskAfterFailedRounds = 3;
        _clock.Now = _clock.Now.AddSeconds(270);
        await engine.CheckNowAsync();
        Assert.Equal(2, _events.Count(e => e.Kind == EngineEventKind.RecoveryStarted));
        Assert.Empty(_commands.Invocations);
    }

    [Fact]
    public async Task 冷却期无新候选不重试且新热点恢复后清零()
    {
        _state = NetworkState.AdapterFault;
        using var engine = Create("A", "热点");
        engine.Start();
        await engine.CheckNowAsync();
        _wifi.Diagnostics = new("WLAN", true, false, true, false, "", "", AdapterEnabled: true);
        _clock.Now = _clock.Now.AddSeconds(60);
        await engine.CheckNowAsync();
        Assert.Equal(2, _scans);
        Assert.Equal(["A"], _wifi.ConnectAttempts);
        _visible = ["A", "热点"];
        _wifi.ConnectSucceedsFor.Add("热点");
        _clock.Now = _clock.Now.AddSeconds(30);
        await engine.CheckNowAsync();
        Assert.Equal(["A", "热点"], _wifi.ConnectAttempts);
        Assert.Empty(_wifi.AdapterEnableAttempts);
        Assert.Empty(_commands.Invocations);
        Assert.Equal(0, engine.FailureStreak);
    }

    [Theory]
    [InlineData("暂停")]
    [InlineData("维护")]
    [InlineData("关闭")]
    public async Task 暂停维护或关闭切换禁止续试(string mode)
    {
        using var engine = Create("A", "热点");
        engine.Start();
        await engine.CheckNowAsync();
        _visible = ["热点"];
        _clock.Now = _clock.Now.AddSeconds(31);
        if (mode == "暂停") _policy.PauseRecoveryUntilUtc = _clock.Now.AddMinutes(1);
        if (mode == "关闭") _policy.EnableAutoSwitch = false;
        if (mode == "维护")
        {
            _policy.EnableMaintenanceWindow = true;
            _policy.MaintenanceStartTime = _clock.GetLocalNow().AddMinutes(-1).ToString("HH:mm");
            _policy.MaintenanceEndTime = _clock.GetLocalNow().AddMinutes(1).ToString("HH:mm");
        }
        await engine.CheckNowAsync();
        Assert.Equal(1, _scans);
        Assert.Equal(["A"], _wifi.ConnectAttempts);
    }

    [Theory]
    [InlineData(0, 46)]
    [InlineData(100, 21)]
    public async Task 初次检测和扫描消耗各自预算后不能再发请求(int initial, int scan)
    {
        _wifi.ReadCurrentSsid = () => { _clock.Now = _clock.Now.AddSeconds(initial); return "主网"; };
        _wifi.ScanHandler = _ =>
        {
            _clock.Now = _clock.Now.AddSeconds(scan);
            return Task.FromResult(FakeWifiClient.Visible("A"));
        };
        using var engine = Create("A");
        engine.Start();
        await engine.CheckNowAsync();
        Assert.Empty(_wifi.ConnectAttempts);
        Assert.Equal(0, Summary.RemainingMs);
        Assert.Equal(1, Summary.Truncated);
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 3)]
    public async Task 快速拒绝仍受总预算约束而慢拒绝占用验证名额(int seconds, int expected)
    {
        _visible = ["A", "B", "C", "D"];
        _wifi.ConnectHandler = (_, _) =>
        {
            _clock.Now = _clock.Now.AddSeconds(seconds);
            return Task.FromResult(false);
        };
        using var engine = Create(_visible);
        if (seconds == 1) engine.WifiSwitchBudget = TimeSpan.FromSeconds(2);
        engine.Start();
        await engine.CheckNowAsync();
        Assert.Equal(_visible.Take(expected), _wifi.ConnectAttempts);
        Assert.Equal(4 - expected, Summary.Truncated);
        Assert.Equal(seconds * expected * 1000, Summary.ElapsedMs);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 公网复测受切换剩余预算和完整探测时限共同约束(bool budgetFirst)
    {
        _wifi.ScanHandler = _ => Task.FromResult(FakeWifiClient.Visible("A", "热点"));
        _wifi.ConnectSucceedsFor.UnionWith(["A", "热点"]);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var engine = new MonitoringEngine(_wifi, new ScriptedTester(async (ssid, token) =>
        {
            if (ssid == "A")
            {
                try { await Task.Delay(Timeout.Infinite, token); }
                finally { if (token.IsCancellationRequested) cancelled.TrySetResult(); }
            }
            return new ConnectivityReport { CurrentSsid = ssid, State = ssid == "热点" ? NetworkState.Healthy : _state };
        }), _commands, () => _policy, () => new[] { "A", "热点" }.Select(s => new WifiProfile { Ssid = s, CredentialSaved = true }))
        {
            WifiSwitchBudget = TimeSpan.FromMilliseconds(budgetFirst ? 100 : 5000),
            FullProbeTimeout = TimeSpan.FromMilliseconds(budgetFirst ? 5000 : 100)
        };
        engine.EngineEvent += (_, e) => _events.Add(e);
        engine.Start();
        await engine.CheckNowAsync().WaitAsync(TimeSpan.FromSeconds(3));
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(budgetFirst ? new[] { "A" } : ["A", "热点"], _wifi.ConnectAttempts);
        Assert.Contains("公网复测", Summary.Details);
        Assert.Equal(budgetFirst ? 1 : 0, Summary.Truncated);
    }

    [Fact]
    public async Task 扫描挂起时共享预算到期不再补扫()
    {
        _wifi.ScanHandler = async token =>
        {
            _scans++;
            await Task.Delay(Timeout.Infinite, token);
            return [];
        };
        using var engine = Create("A");
        engine.WifiSwitchBudget = TimeSpan.FromMilliseconds(80);
        engine.Start();
        await engine.CheckNowAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, _scans);
        Assert.Empty(_wifi.ConnectAttempts);
        Assert.Contains("预算耗尽", Summary.Reason);
    }

    [Fact]
    public async Task 续试扫描过程中暂停立即阻止请求()
    {
        _wifi.ScanHandler = _ =>
        {
            if (++_scans == 2) _policy.PauseRecoveryUntilUtc = _clock.Now.AddMinutes(1);
            return Task.FromResult(FakeWifiClient.Visible(_visible));
        };
        using var engine = Create("A", "热点");
        engine.Start();
        await engine.CheckNowAsync();
        _visible = ["热点"];
        _clock.Now = _clock.Now.AddSeconds(30);
        await engine.CheckNowAsync();
        Assert.Equal(2, _scans);
        Assert.Equal(["A"], _wifi.ConnectAttempts);
        Assert.Equal(0, Summary.Attempted);
    }

    [Fact]
    public async Task 结构化摘要可重读且区分延后不可见和原生连接失败()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            _wifi.LastConnectionFailure = "原生错误码 5，异步原因码 163851";
            using var engine = Create("A", "B", "离线", "主网");
            new EventJournal(directory.FullName, _clock).ObserveIncidents(engine, "测试");
            engine.Start();
            await engine.CheckNowAsync();
            _visible = ["A", "B", "主网"];
            _clock.Now = _clock.Now.AddSeconds(300);
            await engine.CheckNowAsync();
            Assert.Equal(4, Summary.Configured);
            Assert.Equal(2, Summary.Visible);
            Assert.Equal(2, Summary.Excluded);
            Assert.Equal(1, Summary.Deferred);
            Assert.Equal(1, Summary.Attempted);
            Assert.Equal(3, Summary.Skipped);
            Assert.Contains("A(优先级 1，信号 80%)", Summary.Details);
            Assert.Contains("B(优先级 2，信号 80%) 连接请求失败", Summary.Details);
            Assert.Contains("原因码 163851", Summary.Details);
            var reader = new IncidentHistoryReader([directory.FullName]);
            var incident = Assert.Single(reader.Read());
            Assert.Empty(reader.Errors);
            Assert.Equal(Summary, incident.Steps.Last(s => s.WifiSwitch != null).WifiSwitch);
            Assert.Equal(2, incident.SwitchAttempts);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task 冷却期复扫失败不把未出现过的历史成功项当新热点()
    {
        _wifi.CurrentSsid = "热点";
        using var engine = Create("A", "热点");
        engine.Start();
        await engine.CheckNowAsync();
        _wifi.CurrentSsid = "主网";
        await engine.CheckNowAsync();
        _clock.Now = _clock.Now.AddSeconds(30);
        _wifi.ScanHandler = _ => throw new InvalidOperationException("扫描失败");
        await engine.CheckNowAsync();
        Assert.Equal(["A"], _wifi.ConnectAttempts);
        Assert.Equal("扫描失败", Summary.Scan);
        Assert.Equal(0, Summary.Fallback);
    }

    [Fact]
    public async Task 冷却期复扫失败只回退到上轮未试且近期验证通过的候选()
    {
        _wifi.CurrentSsid = "热点";
        _visible = ["A", "B", "C", "热点"];
        _wifi.ConnectSucceedsFor.UnionWith(_visible);
        using var engine = Create(_visible);
        engine.Start();
        await engine.CheckNowAsync();
        _wifi.CurrentSsid = "主网";
        await engine.CheckNowAsync();
        Assert.Equal(1, Summary.Truncated);
        _clock.Now = _clock.Now.AddSeconds(30);
        _wifi.ScanHandler = _ => throw new InvalidOperationException("扫描失败");
        await engine.CheckNowAsync();
        Assert.Equal(_visible, _wifi.ConnectAttempts);
        Assert.Equal(1, Summary.Fallback);
        Assert.Equal(0, Summary.Visible);
        Assert.Equal(0, engine.FailureStreak);
    }

    [Fact]
    public async Task 原生收尾遇到永久中间态有界退出且正常结束不会误报超时()
    {
        Assert.False(await NativeWifiScanner.WaitForDisconnectAsync(() => false, TimeSpan.FromMilliseconds(40))
            .WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(await NativeWifiScanner.WaitForDisconnectAsync(() => true, TimeSpan.FromSeconds(10)));
        Assert.Contains("原因码 0", NativeWifiScanner.DescribeConnectionFailure(0));
    }
}
