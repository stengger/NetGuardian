using NetGuardian.Core.Models;
using NetGuardian.Core.Monitoring;
using NetGuardian.Core.Settings;
using NetGuardian.Core.Wifi;
using Xunit;

namespace NetGuardian.Tests;

public sealed class RecoveryActionGuardTests
{
    private readonly RecordingTimeProvider _clock = new();
    private readonly FakeWifiClient _wifi = new() { CurrentSsid = "A", ConnectedAdapterName = "无线 2" };
    private readonly FakeCommandRunner _commands = new();
    private readonly FakeConnectivityTester _tester = new() { NextState = NetworkState.InternetIssue };
    private readonly List<WifiProfile> _profiles = [new() { Ssid = "A", WindowsProfileName = "保存的 A", CredentialSaved = true, Priority = 2 }];
    private readonly List<EngineEventKind> _events = [];
    private readonly List<ProfileRecoveryResultEventArgs> _results = [];
    private MonitorPolicy _policy = MakePolicy();
    private bool _excluded;

    private static MonitorPolicy MakePolicy() => new()
    {
        ConsecutiveFailuresBeforeRecovery = 1, EnableAutoSwitch = false, EnableCurrentWifiReconnect = true,
        RecoveryCooldownSeconds = 120, EnableDnsFlush = false, EnableWifiAdapterAutoEnable = false
    };

    private MonitoringEngine Create(Func<AppSettings?>? saved = null)
    {
        var engine = new MonitoringEngine(_wifi, _tester, _commands, () => _policy, () => _profiles, _clock,
            wiredInternetProbe: (_, _) => Task.FromResult<(bool, string?)>((false, null)),
            isExcluded: _ => _excluded, recoverySettings: saved) { SsidPollInterval = TimeSpan.Zero };
        engine.EngineEvent += (_, e) => _events.Add(e.Kind);
        engine.ProfileRecoveryResult += (_, e) => _results.Add(e);
        engine.Start();
        return engine;
    }

    [Theory]
    [InlineData("暂停")]
    [InlineData("移除")]
    [InlineData("禁用重连")]
    [InlineData("排除")]
    [InlineData("接管")]
    [InlineData("文件不可读")]
    public async Task 热加载前写入的撤权也能阻断动作(string change)
    {
        var directory = Directory.CreateTempSubdirectory("NetGuardian-recheck-");
        try
        {
            var store = new SettingsStore(Path.Combine(directory.FullName, "settings.json"));
            store.Save(new AppSettings { Policy = MakePolicy(), Profiles = _profiles }.CreateSnapshot());
            var manual = false;
            using var engine = Create(() => !manual && store.TryLoadPrimary(out var settings) ? settings : null);
            var changed = false;
            engine.EngineEvent += (_, e) =>
            {
                if (e.Kind != EngineEventKind.RecoveryReconnectCurrent) return;
                if (change == "文件不可读") File.WriteAllText(store.Path, "{");
                else if (change == "接管") manual = true;
                else
                {
                    changed = new SettingsStore(store.Path).TryUpdatePrimary(s =>
                    {
                        if (change == "暂停") s.Policy.PauseRecoveryUntilUtc = _clock.Now.AddMinutes(3);
                        if (change == "移除") s.Profiles.Clear();
                        if (change == "禁用重连") s.Policy.EnableCurrentWifiReconnect = false;
                        if (change == "排除") s.ExcludedWifiSsids.Add("A");
                        return true;
                    }, out var updated);
                    return;
                }
                changed = true;
            };
            await engine.CheckNowAsync();
            Assert.True(changed);
            AssertNotStarted(engine);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task 软重连断开已生效但命令抛出异常时仍收尾()
    {
        _wifi.ConnectSucceedsFor.Add("A");
        _wifi.AfterDisconnect = () => throw new IOException();
        using var engine = Create();
        await engine.CheckNowAsync();
        Assert.Equal(["无线 2"], _wifi.DisconnectAttempts);
        Assert.Equal(["无线 2"], _wifi.TargetedConnectAdapters);
        Assert.Equal("A", _wifi.CurrentSsid);
        Assert.DoesNotContain(EngineEventKind.RecoveryWifiConnected, _events);
    }

    [Fact]
    public async Task 暂停后恢复请求收尾期间保持检查锁且不启动新操作()
    {
        using var engine = Create();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _wifi.AfterDisconnect = engine.Stop;
        _wifi.ConnectHandler = (_, token) =>
        {
            entered.TrySetResult();
            return finish.Task.WaitAsync(token);
        };
        var check = engine.CheckNowAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(engine.IsChecking);
            engine.Start();
            await engine.CheckNowAsync();
            Assert.Single(_wifi.ConnectAttempts);
            Assert.False(check.IsCompleted);
        }
        finally { finish.TrySetResult(true); }
        await check.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(engine.IsChecking);
        Assert.Empty(_results);
    }

    [Theory]
    [InlineData("原网共用")]
    [InlineData("备用共用")]
    [InlineData("冲突项为手动")]
    [InlineData("重复SSID")]
    [InlineData("仅能原生连接")]
    [InlineData("无效名称")]
    public async Task 跳过不能精确请求的候选后仍可验证独立备用网(string reason)
    {
        _policy.EnableAutoSwitch = true;
        _policy.EnableCurrentWifiReconnect = reason is "原网共用" or "仅能原生连接";
        if (reason == "仅能原生连接") _profiles[0].WindowsProfileName = "配置*";
        else if (reason == "原网共用")
            _profiles.Add(new() { Ssid = "旧映射", WindowsProfileName = "保存的 A", CredentialSaved = true });
        else
        {
            _profiles.Add(new() { Ssid = "B", WindowsProfileName = reason == "无效名称" ? "损坏\0B" : "配置 B",
                Priority = 1, CredentialSaved = true });
            if (reason != "无效名称")
                _profiles.Add(new() { Ssid = reason == "重复SSID" ? "B" : "旧映射", WindowsProfileName = "配置 B",
                    AutoConnect = reason != "冲突项为手动", CredentialSaved = true });
        }
        _profiles.Add(new() { Ssid = "C", CredentialSaved = true });
        _wifi.ScanHandler = _ => Task.FromResult(FakeWifiClient.Visible("B", "C"));
        _wifi.ConnectSucceedsFor.Add("C");
        _tester.HealthySsids.Add("C");
        using var engine = Create();
        await engine.CheckNowAsync();
        Assert.Empty(_wifi.DisconnectAttempts);
        Assert.Equal([("C", "C")], _wifi.ProfileConnectAttempts);
        Assert.True(Assert.Single(_results).Succeeded);
        Assert.Equal(0, engine.FailureStreak);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 发令前新增另一网络共用目标配置则停止切换(bool onDisk)
    {
        _policy.EnableAutoSwitch = true;
        _policy.EnableCurrentWifiReconnect = false;
        _profiles.Add(new() { Ssid = "B", CredentialSaved = true });
        var saved = new AppSettings { Policy = _policy, Profiles = _profiles }.CreateSnapshot();
        _wifi.ScanHandler = _ => Task.FromResult(FakeWifiClient.Visible("B"));
        using var engine = Create(() => saved);
        engine.EngineEvent += (_, e) =>
        {
            if (e.Kind == EngineEventKind.RecoverySwitchWifi)
                (onDisk ? saved.Profiles : _profiles).Add(new() { Ssid = "C", WindowsProfileName = "B", CredentialSaved = true });
        };
        await engine.CheckNowAsync();
        Assert.Contains(EngineEventKind.RecoverySwitchWifi, _events);
        Assert.Empty(_wifi.ConnectAttempts);
        Assert.Empty(_results);
        Assert.Null(engine.RecoveryCooldownUntilUtc);
    }

    [Fact]
    public async Task 共用配置的主网不触发回切()
    {
        PrepareFailback();
        _profiles.Add(new() { Ssid = "其他", WindowsProfileName = "B", CredentialSaved = true });
        using var engine = Create();
        await engine.CheckNowAsync();
        Assert.Empty(_wifi.ConnectAttempts);
        Assert.DoesNotContain(EngineEventKind.PrimaryFailbackStarted, _events);
    }

    [Fact]
    public async Task 候选关联后暂停不向下一候选发请求()
    {
        _policy.EnableAutoSwitch = true;
        _policy.EnableCurrentWifiReconnect = false;
        _profiles.Add(new() { Ssid = "B", CredentialSaved = true });
        _profiles.Add(new() { Ssid = "C", CredentialSaved = true });
        _wifi.ScanHandler = _ => Task.FromResult(FakeWifiClient.Visible("B", "C"));
        _wifi.ConnectHandler = (ssid, _) =>
        {
            _wifi.CurrentSsid = ssid;
            _policy.PauseRecoveryUntilUtc = _clock.Now.AddMinutes(1);
            return Task.FromResult(true);
        };
        using var engine = Create();
        await engine.CheckNowAsync();
        Assert.Equal(["B"], _wifi.ConnectAttempts);
        Assert.Single(_results);
        Assert.NotNull(engine.RecoveryCooldownUntilUtc);
        Assert.Equal(0, engine.FailedRecoveryRounds);
        Assert.Single(_events, e => e == EngineEventKind.RecoveryFailed);
        Assert.DoesNotContain(EngineEventKind.HighRiskActionStarted, _events);
    }

    [Fact]
    public async Task 自动回切期间人工换网后不再盲目回滚()
    {
        _tester.NextState = NetworkState.Healthy;
        _policy.EnablePrimaryFailback = true;
        _profiles.Add(new() { Ssid = "B", Priority = 1, CredentialSaved = true });
        _wifi.ScanHandler = _ => Task.FromResult(FakeWifiClient.Visible("B"));
        _wifi.ConnectHandler = (_, _) => { _wifi.CurrentSsid = "C"; return Task.FromResult(false); };
        using var engine = Create();
        await engine.CheckNowAsync();
        Assert.Equal(["B"], _wifi.ConnectAttempts);
        Assert.Equal("C", _wifi.CurrentSsid);
        Assert.DoesNotContain(EngineEventKind.PrimaryFailbackRolledBack, _events);
    }

    private void PrepareFailback()
    {
        _tester.HealthySsids.Add("A");
        _policy.EnablePrimaryFailback = true;
        _profiles.Add(new() { Ssid = "B", Priority = 1, CredentialSaved = true });
        _wifi.ScanHandler = _ => Task.FromResult(FakeWifiClient.Visible("B"));
    }

    [Fact]
    public async Task 回切前发现原网使用了另一个同名配置时保持健康关联()
    {
        PrepareFailback();
        _wifi.ReadConnection = () => new(true, true, "A", "无线 2") { WindowsProfileName = "手动 A" };
        using var engine = Create();
        await engine.CheckNowAsync();
        Assert.Empty(_wifi.ConnectAttempts);
        Assert.DoesNotContain(EngineEventKind.PrimaryFailbackStarted, _events);
        Assert.Equal(0, engine.FailureStreak);
    }

    [Theory]
    [InlineData("暂停")]
    [InlineData("维护")]
    [InlineData("关闭回切")]
    [InlineData("停止")]
    [InlineData("取消")]
    [InlineData("原网未入表")]
    [InlineData("命令异常")]
    public async Task 回切已离开健康原网后即使中断仍对原接口收尾(string change)
    {
        PrepareFailback();
        if (change == "原网未入表")
        {
            _profiles.RemoveAt(0);
            _wifi.ReadConnection = () => new(true, _wifi.CurrentSsid != null, _wifi.CurrentSsid, "无线 2")
                { WindowsProfileName = _wifi.CurrentSsid == "A" ? "保存的 A" : _wifi.CurrentSsid };
        }
        using var engine = Create();
        using var cancel = new CancellationTokenSource();
        _wifi.ConnectHandler = (ssid, token) =>
        {
            token.ThrowIfCancellationRequested();
            _wifi.CurrentSsid = ssid;
            if (ssid == "A") return Task.FromResult(true);
            switch (change)
            {
                case "停止": _wifi.CurrentSsid = null; engine.Stop(); break;
                case "取消": cancel.Cancel(); break;
                case "暂停": _policy.PauseRecoveryUntilUtc = _clock.Now.AddMinutes(10); break;
                case "维护":
                    _policy.EnableMaintenanceWindow = true;
                    _policy.MaintenanceStartTime = _clock.GetLocalNow().AddMinutes(-1).ToString("HH:mm");
                    _policy.MaintenanceEndTime = _clock.GetLocalNow().AddMinutes(10).ToString("HH:mm");
                    break;
                case "关闭回切": _policy.EnablePrimaryFailback = false; break;
                case "命令异常": _wifi.CurrentSsid = null; throw new IOException();
            }
            token.ThrowIfCancellationRequested();
            return Task.FromResult(true);
        };
        if (change == "取消")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.CheckNowAsync(cancel.Token));
        else await engine.CheckNowAsync(cancel.Token);
        Assert.Equal([("B", "B"), ("保存的 A", "A")], _wifi.ProfileConnectAttempts);
        Assert.Equal(["无线 2", "无线 2"], _wifi.TargetedConnectAdapters);
        Assert.Equal("A", _wifi.CurrentSsid);
        Assert.DoesNotContain(EngineEventKind.PrimaryFailbackSucceeded, _events);
        if (change is "停止" or "取消")
        {
            Assert.Empty(_results);
            Assert.DoesNotContain(EngineEventKind.PrimaryFailbackRolledBack, _events);
        }
        else Assert.Contains(EngineEventKind.PrimaryFailbackRolledBack, _events);
    }

    [Theory]
    [InlineData("人工接管")]
    [InlineData("已在原网")]
    [InlineData("其他配置")]
    [InlineData("其他接口")]
    [InlineData("移除")]
    [InlineData("排除")]
    [InlineData("查询失败")]
    [InlineData("原网改为手动")]
    public async Task 回切后人工接管或资格丢失时不得夺回连接(string change)
    {
        PrepareFailback();
        AppSettings? disk = new AppSettings { Policy = _policy, Profiles = _profiles }.CreateSnapshot();
        using var engine = Create(() => disk);
        _wifi.ConnectHandler = (ssid, _) =>
        {
            _wifi.CurrentSsid = ssid;
            switch (change)
            {
                case "人工接管": disk = null; break;
                case "已在原网": _wifi.CurrentSsid = "A"; break;
                case "其他配置": _wifi.ReadConnection = () => new(true, true, "B", "无线 2") { WindowsProfileName = "手动 B" }; break;
                case "其他接口": _wifi.ConnectedAdapterName = "无线 3"; break;
                case "移除": disk!.Profiles.RemoveAt(0); break;
                case "排除": _excluded = true; break;
                case "查询失败": _wifi.ReadConnection = () => throw new IOException(); break;
                case "原网改为手动": _profiles[0].AutoConnect = false; break;
            }
            return Task.FromResult(change != "已在原网");
        };
        await engine.CheckNowAsync();
        Assert.Equal(["B"], _wifi.ConnectAttempts);
        if (change == "已在原网") Assert.Contains(EngineEventKind.PrimaryFailbackRolledBack, _events);
        else Assert.DoesNotContain(EngineEventKind.PrimaryFailbackRolledBack, _events);
    }

    [Fact]
    public async Task 回切取消后等待原接口收尾结束才允许再次检查()
    {
        PrepareFailback();
        using var engine = Create();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _wifi.ConnectHandler = (ssid, token) =>
        {
            if (ssid == "B")
            {
                _wifi.CurrentSsid = null;
                engine.Stop();
                return Task.FromCanceled<bool>(token);
            }
            entered.TrySetResult();
            return finish.Task.WaitAsync(token);
        };
        var check = engine.CheckNowAsync();
        try
        {
            await Task.WhenAny(check, entered.Task).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(entered.Task.IsCompleted);
            engine.Start();
            await engine.CheckNowAsync();
            Assert.True(engine.IsChecking);
            Assert.False(check.IsCompleted);
            Assert.Equal(["B", "A"], _wifi.ConnectAttempts);
        }
        finally { finish.TrySetResult(true); }
        await check.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(engine.IsChecking);
        Assert.Empty(_results);
    }

    [Theory]
    [InlineData("接管")]
    [InlineData("排除")]
    [InlineData("移除")]
    public async Task 已经断开后也要尊重操作接管与原网资格撤销(string change)
    {
        AppSettings? disk = new AppSettings { Policy = _policy, Profiles = _profiles }.CreateSnapshot();
        using var engine = Create(() => disk);
        _wifi.AfterDisconnect = () =>
        {
            if (change == "接管") disk = null;
            if (change == "排除") disk!.ExcludedWifiSsids.Add("A");
            if (change == "移除") _profiles.Clear();
        };
        await engine.CheckNowAsync();
        Assert.Single(_wifi.DisconnectAttempts);
        Assert.Empty(_wifi.ConnectAttempts);
    }

    private void AssertNotStarted(MonitoringEngine engine)
    {
        Assert.Empty(_wifi.DisconnectAttempts);
        Assert.Empty(_wifi.ConnectAttempts);
        Assert.Empty(_commands.Invocations);
        Assert.Empty(_results);
        Assert.Null(engine.RecoveryCooldownUntilUtc);
        Assert.Equal(0, engine.FailedRecoveryRounds);
        Assert.DoesNotContain(EngineEventKind.RecoveryFailed, _events);
    }

    [Theory]
    [InlineData("检测回调")]
    [InlineData("整轮开始")]
    [InlineData("替换策略")]
    [InlineData("提高阈值")]
    [InlineData("暂停")]
    [InlineData("跨夜维护")]
    [InlineData("移除")]
    [InlineData("排除")]
    [InlineData("改为手动")]
    [InlineData("改配置名")]
    [InlineData("凭据失效")]
    [InlineData("换网")]
    [InlineData("同名换接口")]
    [InlineData("接口未知")]
    [InlineData("查询失败")]
    [InlineData("查询异常")]
    public async Task 未发出断开前撤权或出口变化不打断用户网络(string change)
    {
        using var engine = Create();
        if (change == "跨夜维护")
        {
            _clock.Now = TimeZoneInfo.ConvertTimeToUtc(new DateTime(2026, 10, 18, 23, 58, 0));
            _policy.EnableMaintenanceWindow = true;
            _policy.MaintenanceStartTime = "23:59";
            _policy.MaintenanceEndTime = "01:00";
        }
        engine.CheckCompleted += (_, _) =>
        {
            if (change == "检测回调") _policy = new() { PauseRecoveryUntilUtc = _clock.Now.AddHours(1) };
        };
        engine.EngineEvent += (_, e) =>
        {
            if (change == "整轮开始" && e.Kind == EngineEventKind.RecoveryStarted)
                _policy.PauseRecoveryUntilUtc = _clock.Now.AddMinutes(5);
            if (e.Kind != EngineEventKind.RecoveryReconnectCurrent) return;
            switch (change)
            {
                case "替换策略": _policy = MakePolicy(); _policy.EnableCurrentWifiReconnect = false; break;
                case "提高阈值": _policy.ConsecutiveFailuresBeforeRecovery = 3; break;
                case "暂停": _policy.PauseRecoveryUntilUtc = _clock.Now.AddMinutes(3); break;
                case "跨夜维护": _clock.Now = _clock.Now.AddMinutes(1); break;
                case "移除": _profiles.Clear(); break;
                case "排除": _excluded = true; break;
                case "改为手动": _profiles[0].AutoConnect = false; break;
                case "改配置名": _profiles[0].WindowsProfileName = "其他"; break;
                case "凭据失效": _profiles[0].CredentialSaved = false; break;
                case "换网": _wifi.CurrentSsid = "B"; break;
                case "同名换接口": _wifi.ConnectedAdapterName = "无线 3"; break;
                case "接口未知": _wifi.ConnectedAdapterName = null; break;
                case "查询失败": _wifi.ReadConnection = () => new(false, false); break;
                case "查询异常": _wifi.ReadConnection = () => throw new IOException(); break;
            }
        };
        await engine.CheckNowAsync();
        AssertNotStarted(engine);
        Assert.Equal(change == "换网" ? "B" : "A", _wifi.CurrentSsid);
    }

    [Fact]
    public async Task 最后一次查询等待期间暂停不再执行()
    {
        using var engine = Create();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<WifiConnectionInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.EngineEvent += (_, e) =>
        {
            if (e.Kind == EngineEventKind.RecoveryReconnectCurrent)
                _wifi.ReadConnectionAsync = token => { entered.TrySetResult(); return finish.Task.WaitAsync(token); };
        };
        var check = engine.CheckNowAsync();
        await Task.WhenAny(entered.Task, check).WaitAsync(TimeSpan.FromSeconds(5));
        _policy.PauseRecoveryUntilUtc = _clock.Now.AddHours(1);
        finish.SetResult(new(true, true, "A", "无线 2"));
        await check.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(entered.Task.IsCompleted);
        AssertNotStarted(engine);
    }

    [Theory]
    [InlineData("暂停")]
    [InlineData("停止")]
    [InlineData("取消")]
    [InlineData("已接管")]
    [InlineData("同接口已恢复")]
    [InlineData("新接口")]
    [InlineData("查询失败")]
    public async Task 确认断开后只对仍空闲的原接口执行有界收尾(string change)
    {
        using var engine = Create();
        using var cancel = new CancellationTokenSource();
        var reads = 0;
        _wifi.ConnectSucceedsFor.Add("A");
        _wifi.AfterDisconnect = () =>
        {
            switch (change)
            {
                case "暂停": _policy.PauseRecoveryUntilUtc = _clock.Now.AddHours(1); break;
                case "停止": engine.Stop(); break;
                case "取消": cancel.Cancel(); break;
                case "已接管": _wifi.CurrentSsid = "B"; break;
                case "同接口已恢复": _wifi.CurrentSsid = "A"; break;
                case "新接口": _wifi.ConnectedAdapterName = "无线 3"; break;
                case "查询失败": _wifi.ReadConnection = () => ++reads <= 2 ? new(false, false) : throw new IOException(); break;
            }
        };
        if (change == "取消")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.CheckNowAsync(cancel.Token));
        else await engine.CheckNowAsync(cancel.Token);
        Assert.Equal(["无线 2"], _wifi.DisconnectAttempts);
        if (change is "暂停" or "停止" or "取消")
        {
            Assert.Equal("A", _wifi.CurrentSsid);
            Assert.Equal([("保存的 A", "A")], _wifi.ProfileConnectAttempts);
            Assert.Equal(["无线 2"], _wifi.TargetedConnectAdapters);
        }
        else Assert.Empty(_wifi.ConnectAttempts);
        if (change == "已接管") Assert.Equal("B", _wifi.CurrentSsid);
        Assert.DoesNotContain(EngineEventKind.RecoveryWifiConnected, _events);
        Assert.Empty(_commands.Invocations);
    }

    [Theory]
    [InlineData("暂停")]
    [InlineData("换网")]
    [InlineData("关闭")]
    public async Task 刷新解析缓存前再次确认策略与失败的网络(string change)
    {
        _tester.NextState = NetworkState.DnsIssue;
        _policy.EnableDnsFlush = true;
        using var engine = Create();
        engine.EngineEvent += (_, e) =>
        {
            if (e.Kind != EngineEventKind.RecoveryDnsFlush) return;
            if (change == "换网") _wifi.CurrentSsid = "B";
            if (change == "暂停") _policy.PauseRecoveryUntilUtc = _clock.Now.AddHours(1);
            if (change == "关闭") _policy = MakePolicy();
        };
        await engine.CheckNowAsync();
        AssertNotStarted(engine);
    }

    [Theory]
    [InlineData("备用移除")]
    [InlineData("备用换网")]
    [InlineData("回切暂停")]
    [InlineData("回切换网")]
    [InlineData("回切换接口")]
    [InlineData("回切改优先级")]
    public async Task 备用与回切事件后再次确认原出口和目标(string change)
    {
        var failback = change.StartsWith("回切", StringComparison.Ordinal);
        _policy.EnableCurrentWifiReconnect = false;
        _policy.EnablePrimaryFailback = failback;
        _policy.EnableAutoSwitch = true;
        if (failback) _tester.NextState = NetworkState.Healthy;
        _profiles.Add(new() { Ssid = "B", CredentialSaved = true, Priority = 1 });
        _wifi.ScanHandler = _ => Task.FromResult(FakeWifiClient.Visible("B"));
        using var engine = Create();
        engine.EngineEvent += (_, e) =>
        {
            if (e.Kind != (failback ? EngineEventKind.PrimaryFailbackStarted : EngineEventKind.RecoverySwitchWifi)) return;
            switch (change)
            {
                case "备用移除": _profiles.RemoveAt(1); break;
                case "回切暂停": _policy.PauseRecoveryUntilUtc = _clock.Now.AddHours(1); break;
                case "回切改优先级": _profiles[1].Priority = 4; break;
                case "回切换接口": _wifi.ConnectedAdapterName = "无线 3"; break;
                default: _wifi.CurrentSsid = "C"; break;
            }
        };
        await engine.CheckNowAsync();
        Assert.Contains(failback ? EngineEventKind.PrimaryFailbackStarted : EngineEventKind.RecoverySwitchWifi, _events);
        AssertNotStarted(engine);
        Assert.DoesNotContain(EngineEventKind.PrimaryFailbackRolledBack, _events);
    }

    [Fact]
    public async Task 同步查询忽略取消时轮询仍响应取消且不循环读取()
    {
        _policy.EnableAutoSwitch = true;
        _policy.EnableCurrentWifiReconnect = false;
        _profiles.Add(new() { Ssid = "B", CredentialSaved = true });
        _wifi.ScanHandler = _ => Task.FromResult(FakeWifiClient.Visible("B"));
        using var cancel = new CancellationTokenSource();
        using var engine = Create();
        var reads = 0;
        _wifi.ConnectHandler = (_, _) =>
        {
            _wifi.ReadConnection = () =>
            {
                if (++reads > 1) throw new IOException("取消后不应继续查询");
                cancel.Cancel();
                return new(true, false);
            };
            return Task.FromResult(true);
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.CheckNowAsync(cancel.Token));
        Assert.Equal(1, reads);
        Assert.Empty(_results);
    }

    [Fact]
    public async Task 解析缓存刷新后换策略保留仍被允许的切网并用新参数复测()
    {
        _tester.NextState = NetworkState.DnsIssue;
        _policy.EnableDnsFlush = true;
        _profiles.Add(new() { Ssid = "B", CredentialSaved = true });
        _wifi.ScanHandler = _ => Task.FromResult(FakeWifiClient.Visible("B"));
        _wifi.ConnectHandler = (ssid, _) =>
        {
            _policy = MakePolicy();
            _policy.EnableAutoSwitch = true;
            _policy.EnableCurrentWifiReconnect = false;
            _wifi.CurrentSsid = ssid;
            return Task.FromResult(true);
        };
        _tester.HealthySsids.Add("B");
        using var engine = Create();
        engine.EngineEvent += (_, e) =>
        {
            if (e.Kind != EngineEventKind.RecoveryDnsFlushCompleted) return;
            _policy = MakePolicy();
            _policy.EnableCurrentWifiReconnect = false;
            _policy.EnableAutoSwitch = true;
        };
        await engine.CheckNowAsync();
        Assert.Single(_commands.Invocations);
        Assert.DoesNotContain(EngineEventKind.RecoveryReconnectCurrent, _events);
        Assert.Equal(["B"], _wifi.ConnectAttempts);
        Assert.True(Assert.Single(_results).Succeeded);
        Assert.Same(_policy, _tester.LastPolicy);
    }

    [Theory]
    [InlineData("关闭切换")]
    [InlineData("暂停")]
    [InlineData("提高阈值")]
    [InlineData("磁盘撤权")]
    public async Task 冷却回调中换策略后不再扫描或消耗续试机会(string change)
    {
        _policy.EnableAutoSwitch = true;
        _policy.EnableCurrentWifiReconnect = false;
        _profiles.Add(new() { Ssid = "B", CredentialSaved = true });
        var scans = 0;
        _wifi.ScanHandler = _ => { scans++; return Task.FromResult(FakeWifiClient.Visible("B")); };
        var allowed = true;
        using var engine = Create(() => allowed ? new AppSettings { Policy = _policy, Profiles = _profiles } : null);
        await engine.CheckNowAsync();
        var first = scans;
        Assert.True(first > 0);
        _clock.Now = _clock.Now.AddSeconds(31);
        var old = _policy;
        engine.EngineEvent += (_, e) =>
        {
            if (e.Kind != EngineEventKind.RecoveryCooldownActive || _events.Count(k => k == e.Kind) > 1) return;
            _policy = MakePolicy();
            _policy.EnableAutoSwitch = change != "关闭切换";
            if (change == "暂停") _policy.PauseRecoveryUntilUtc = _clock.Now.AddMinutes(5);
            if (change == "提高阈值") _policy.ConsecutiveFailuresBeforeRecovery = 6;
            if (change == "磁盘撤权") allowed = false;
        };
        await engine.CheckNowAsync();
        Assert.Contains(EngineEventKind.RecoveryCooldownActive, _events);
        Assert.Equal(first, scans);
        _policy = old;
        allowed = true;
        _clock.Now = _clock.Now.AddSeconds(1);
        await engine.CheckNowAsync();
        Assert.True(scans > first);
    }

    [Fact]
    public async Task 冷却期续扫事件期间撤销候选不会消耗候选次数()
    {
        _policy.EnableAutoSwitch = true;
        _policy.EnableCurrentWifiReconnect = false;
        _profiles.Add(new() { Ssid = "B", CredentialSaved = true });
        _profiles.Add(new() { Ssid = "C", CredentialSaved = true });
        _wifi.ScanHandler = _ => Task.FromResult(FakeWifiClient.Visible("B"));
        using var engine = Create();
        await engine.CheckNowAsync();
        var cooldown = engine.RecoveryCooldownUntilUtc;
        var rounds = engine.FailedRecoveryRounds;
        _wifi.ScanHandler = _ => Task.FromResult(FakeWifiClient.Visible("C"));
        _clock.Now = _clock.Now.AddSeconds(31);
        var revoked = false;
        engine.EngineEvent += (_, e) =>
        {
            if (e.Kind != EngineEventKind.RecoverySwitchWifi || e.Args[0] as string != "C") return;
            revoked = true;
            _profiles[2].CredentialSaved = false;
        };
        await engine.CheckNowAsync();
        Assert.True(revoked);
        Assert.Equal(["B"], _wifi.ConnectAttempts);
        Assert.Single(_results);
        Assert.Equal(cooldown, engine.RecoveryCooldownUntilUtc);
        Assert.Equal(rounds, engine.FailedRecoveryRounds);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "无线*")]
    [InlineData(false, "无线 2")]
    [InlineData(true, "无线 2")]
    public async Task 备用与回切只能对原接口发出请求(bool failback, string? adapter)
    {
        _policy.EnableCurrentWifiReconnect = false;
        _policy.EnableAutoSwitch = true;
        _policy.EnablePrimaryFailback = failback;
        if (failback) _tester.NextState = NetworkState.Healthy;
        _wifi.ConnectedAdapterName = adapter;
        _wifi.ScanHandler = _ => Task.FromResult(FakeWifiClient.Visible("B"));
        _wifi.ConnectSucceedsFor.Add("B");
        _tester.HealthySsids.Add("B");
        _profiles.Add(new() { Ssid = "B", WindowsProfileName = "保存的 B", Priority = 1, CredentialSaved = true });
        using var engine = Create();
        await engine.CheckNowAsync();
        Assert.Contains(failback ? EngineEventKind.PrimaryFailbackStarted : EngineEventKind.RecoverySwitchWifi, _events);
        if (adapter != "无线 2")
        {
            AssertNotStarted(engine);
            return;
        }
        Assert.Equal(["无线 2"], _wifi.TargetedConnectAdapters);
        Assert.Equal([("保存的 B", "B")], _wifi.ProfileConnectAttempts);
        Assert.True(Assert.Single(_results).Succeeded);
    }

    [Fact]
    public async Task 原关联未入表时仍能按原接口完成软重连()
    {
        _profiles.Clear();
        _wifi.ConnectSucceedsFor.Add("A");
        _wifi.AfterDisconnect = () => _tester.HealthySsids.Add("A");
        using var engine = Create();
        await engine.CheckNowAsync();
        Assert.Equal(["无线 2"], _wifi.DisconnectAttempts);
        Assert.Equal(["无线 2"], _wifi.TargetedConnectAdapters);
        Assert.True(Assert.Single(_results).Succeeded);
        Assert.Equal(0, engine.FailureStreak);
        Assert.NotNull(engine.RecoveryCooldownUntilUtc);
    }
}
