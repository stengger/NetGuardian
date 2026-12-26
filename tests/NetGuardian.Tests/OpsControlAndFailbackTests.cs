using NetGuardian.Core.Connectivity;
using NetGuardian.Core.Models;
using NetGuardian.Core.Monitoring;
using NetGuardian.Core.SystemCommands;
using NetGuardian.Core.Wifi;
using Xunit;

namespace NetGuardian.Tests;

public sealed class OpsControlAndFailbackTests
{
    [Fact]
    public void IsRecoverySuppressed_HandlesSameDayOvernightAndTemporaryPause()
    {
        var policy = new MonitorPolicy
        {
            EnableMaintenanceWindow = true,
            MaintenanceStartTime = "23:00",
            MaintenanceEndTime = "05:00"
        };
        policy.Normalize();

        var lateNight = new DateTimeOffset(2026, 11, 27, 23, 30, 0, TimeSpan.FromHours(8));
        var earlyMorning = new DateTimeOffset(2026, 11, 28, 4, 15, 0, TimeSpan.FromHours(8));
        var daytime = new DateTimeOffset(2026, 11, 27, 14, 0, 0, TimeSpan.FromHours(8));

        Assert.True(policy.IsRecoverySuppressed(lateNight, out _));
        Assert.True(policy.IsRecoverySuppressed(earlyMorning, out _));
        Assert.False(policy.IsRecoverySuppressed(daytime, out _));

        policy.PauseRecoveryUntilUtc = daytime.AddMinutes(30).ToUniversalTime();
        Assert.True(policy.IsRecoverySuppressed(daytime, out _));
        Assert.False(policy.IsRecoverySuppressed(daytime.AddMinutes(31), out _));
    }

    [Fact]
    public async Task Engine_SuppressesRecoveryDuringMaintenanceAndHighRiskWhenEthernetHealthy()
    {
        var t0 = new DateTimeOffset(2026, 11, 27, 2, 30, 0, TimeSpan.FromHours(8));
        var policy = new MonitorPolicy
        {
            ConsecutiveFailuresBeforeRecovery = 1,
            EnableMaintenanceWindow = true,
            MaintenanceStartTime = "02:00",
            MaintenanceEndTime = "05:00",
            EnableHighRiskRecovery = true,
            HighRiskAfterFailedRounds = 1,
            PreferEthernetWhenHealthy = true
        };
        policy.Normalize();

        var wifi = new StubWifiClient("Backup-WiFi", [new WifiNetwork("Primary-WiFi", 88, "WPA2-Personal", "CCMP", true, true)]);
        var tester = new StubConnectivityTester((_, _) => new ConnectivityReport
        {
            State = NetworkState.WifiDisconnected,
            Summary = "wifi disconnected"
        });
        var commands = new StubCommandRunner();
        var events = new List<EngineEventKind>();

        using var engine = new MonitoringEngine(
            wifi,
            tester,
            commands,
            () => policy,
            () => [new WifiProfile { Ssid = "Primary-WiFi", Priority = 0, Enabled = true, AutoConnect = true, CredentialSaved = true }],
            timeProvider: new StubTimeProvider(t0),
            wiredInternetProbe: (_, _) => Task.FromResult((true, (string?)"Ethernet")));

        engine.EngineEvent += (_, e) => events.Add(e.Kind);
        engine.Start();
        await engine.CheckNowAsync();

        Assert.Contains(EngineEventKind.RecoverySuppressedByMaintenanceOrPause, events);
        Assert.DoesNotContain(EngineEventKind.RecoveryStarted, events);

        // 关闭维护窗口但保持有线健康，应进入轻恢复但跳过高风险设备层动作。
        events.Clear();
        policy.EnableMaintenanceWindow = false;
        policy.EnableAutoSwitch = false;
        policy.EnableCurrentWifiReconnect = false;
        await engine.CheckNowAsync();

        Assert.Contains(EngineEventKind.RecoverySuppressedByHealthyEthernet, events);
        Assert.DoesNotContain(EngineEventKind.HighRiskActionStarted, events);
    }

    [Fact]
    public async Task Engine_AttemptsPrimaryFailbackAndRollsBackWhenPrimaryFailsValidation()
    {
        var t0 = new DateTimeOffset(2026, 11, 27, 15, 0, 0, TimeSpan.FromHours(8));
        var time = new StubTimeProvider(t0);
        var policy = new MonitorPolicy
        {
            EnablePrimaryFailback = true,
            PrimaryFailbackIntervalMinutes = 10
        };
        policy.Normalize();

        var profiles = new[]
        {
            new WifiProfile { Ssid = "Primary-WiFi", Priority = 0, Enabled = true, AutoConnect = true, CredentialSaved = true },
            new WifiProfile { Ssid = "Backup-WiFi", Priority = 1, Enabled = true, AutoConnect = true, CredentialSaved = true }
        };

        var wifi = new StubWifiClient(
            "Backup-WiFi",
            [
                new WifiNetwork("Primary-WiFi", 90, "WPA2-Personal", "CCMP", true, true),
                new WifiNetwork("Backup-WiFi", 75, "WPA2-Personal", "CCMP", true, true)
            ]);

        var tester = new StubConnectivityTester((ssid, _) =>
        {
            // 当切到 Primary-WiFi 时故意判定公网不可达，迫使回滚到 Backup-WiFi。
            if (ssid == "Primary-WiFi")
            {
                return new ConnectivityReport { State = NetworkState.InternetIssue, CurrentSsid = ssid, Summary = "primary no internet" };
            }
            return new ConnectivityReport { State = NetworkState.Healthy, CurrentSsid = ssid, Summary = "ok" };
        });

        var events = new List<EngineEventArgs>();
        using var engine = new MonitoringEngine(
            wifi,
            tester,
            new StubCommandRunner(),
            () => policy,
            () => profiles,
            timeProvider: time)
        {
            WifiValidationTimeout = TimeSpan.FromSeconds(2),
            SsidPollInterval = TimeSpan.FromMilliseconds(10)
        };
        engine.EngineEvent += (_, e) => events.Add(e);
        engine.Start();

        await engine.CheckNowAsync();

        Assert.Contains(events, e => e.Kind == EngineEventKind.PrimaryFailbackStarted);
        Assert.Contains(events, e => e.Kind == EngineEventKind.PrimaryFailbackRolledBack);
        Assert.Equal("Backup-WiFi", wifi.CurrentSsid);
    }

    [Fact]
    public async Task 主网和备用网均失败不得报告已经回滚()
    {
        var policy = new MonitorPolicy { EnablePrimaryFailback = true };
        var profiles = new[] {
            new WifiProfile { Ssid = "Primary-WiFi", Priority = 0, CredentialSaved = true },
            new WifiProfile { Ssid = "Backup-WiFi", Priority = 1, CredentialSaved = true }
        };
        var wifi = new StubWifiClient("Backup-WiFi", [new WifiNetwork("Primary-WiFi", 90, "WPA2-Personal", "CCMP", true, true)]);
        var first = true;
        var tester = new StubConnectivityTester((ssid, _) => {
            var healthy = first; first = false;
            return new ConnectivityReport { CurrentSsid = ssid, State = healthy ? NetworkState.Healthy : NetworkState.InternetIssue };
        });
        var events = new List<EngineEventArgs>();
        using var engine = new MonitoringEngine(wifi, tester, new StubCommandRunner(), () => policy, () => profiles)
        { WifiValidationTimeout = TimeSpan.FromMilliseconds(300), SsidPollInterval = TimeSpan.FromMilliseconds(1) };
        engine.EngineEvent += (_, e) => events.Add(e);
        engine.Start();
        await engine.CheckNowAsync();
        Assert.DoesNotContain(events, e => e.Kind == EngineEventKind.PrimaryFailbackRolledBack);
        Assert.Contains(events, e => e.Kind.ToString() == "PrimaryFailbackRollbackFailed");
        Assert.True(engine.FailureStreak > 0);
        Assert.True(engine.NextCheckAt <= DateTimeOffset.Now.AddSeconds(12));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 回切期间出口变化或停止不得报告成功(bool stop)
    {
        var policy = new MonitorPolicy { EnablePrimaryFailback = true };
        var profiles = new[] { new WifiProfile { Ssid = "Primary-WiFi", Priority = 0, CredentialSaved = true },
            new WifiProfile { Ssid = "Backup-WiFi", Priority = 1, CredentialSaved = true } };
        var wifi = new StubWifiClient("Backup-WiFi", [new WifiNetwork("Primary-WiFi", 90, "WPA2-Personal", "CCMP", true, true)]);
        MonitoringEngine? active = null;
        var probes = 0;
        var events = new List<EngineEventArgs>();
        ConnectivityReport? latest = null;
        var tester = new StubConnectivityTester((ssid, _) =>
        {
            if (++probes > 1)
            {
                if (stop) active!.Stop();
                else wifi.CurrentSsid = "出口已改变";
            }
            return new ConnectivityReport { CurrentSsid = ssid, State = NetworkState.Healthy };
        });
        using var engine = new MonitoringEngine(wifi, tester, new StubCommandRunner(), () => policy, () => profiles);
        active = engine;
        engine.EngineEvent += (_, e) => events.Add(e);
        engine.CheckCompleted += (_, e) => latest = e.Report;
        engine.Start();
        await engine.CheckNowAsync();
        Assert.DoesNotContain(events, e => e.Kind is EngineEventKind.PrimaryFailbackSucceeded or EngineEventKind.PrimaryFailbackRolledBack);
        if (stop)
        {
            Assert.False(engine.IsMonitoring);
            Assert.DoesNotContain(events, e => e.Kind == EngineEventKind.PrimaryFailbackRollbackFailed);
        }
        else
        {
            Assert.False(latest!.Ok);
            Assert.Contains(events, e => e.Kind == EngineEventKind.PrimaryFailbackRollbackFailed);
        }
    }

    [Fact]
    public async Task 稳态轻量健康轮询到期可触发主网回切且主网不可见时不重复扫描()
    {
        var clock = new DrivenFailbackClock(new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.FromHours(8)));
        var policy = new MonitorPolicy
        {
            CheckIntervalSeconds = 60,
            EnablePrimaryFailback = true,
            PrimaryFailbackIntervalMinutes = 10
        };
        policy.Normalize();

        var profiles = new[]
        {
            new WifiProfile { Ssid = "Primary-WiFi", Priority = 0, Enabled = true, AutoConnect = true, CredentialSaved = true },
            new WifiProfile { Ssid = "Backup-WiFi", Priority = 1, Enabled = true, AutoConnect = true, CredentialSaved = true }
        };

        var primaryVisible = false;
        var scanCount = 0;
        var wifi = new StubWifiClient("Backup-WiFi", [])
        {
            ScanProvider = () =>
            {
                scanCount++;
                return primaryVisible
                    ? [new WifiNetwork("Primary-WiFi", 88, "WPA2-Personal", "CCMP", true, true)]
                    : [new WifiNetwork("Backup-WiFi", 75, "WPA2-Personal", "CCMP", true, true)];
            }
        };

        var lightChecks = 0;
        var tester = new StubConnectivityTester((ssid, lightweight) =>
        {
            if (lightweight) lightChecks++;
            return new ConnectivityReport
            {
                IsLightweight = lightweight,
                State = NetworkState.Healthy,
                CurrentSsid = lightweight ? null : ssid,
                Summary = "ok"
            };
        });

        var events = new List<EngineEventArgs>();
        using var engine = new MonitoringEngine(
            wifi,
            tester,
            new StubCommandRunner(),
            () => policy,
            () => profiles,
            timeProvider: clock)
        {
            WifiValidationTimeout = TimeSpan.FromSeconds(2),
            SsidPollInterval = TimeSpan.FromMilliseconds(10)
        };
        engine.EngineEvent += (_, e) => events.Add(e);
        engine.Start();

        // 首次完整检测：主网不可见，扫描 1 次并记录检查时间。
        await engine.CheckNowAsync();
        Assert.Equal(1, scanCount);
        Assert.DoesNotContain(events, e => e.Kind == EngineEventKind.PrimaryFailbackStarted);

        // 连续推进 5 轮轻量检测（共 5 分钟 < 10 分钟间隔）：主网即使不可见也不应每轮额外扫描。
        for (var i = 0; i < 5; i++)
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            await WaitIdleAsync(engine);
        }
        Assert.True(lightChecks >= 5);
        Assert.Equal(1, scanCount);

        // 主网恢复可见，再推进至超过 10 分钟间隔，在纯轻量健康轮询下应成功回切主网。
        primaryVisible = true;
        for (var i = 0; i < 6; i++)
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            await WaitIdleAsync(engine);
        }

        Assert.Contains(events, e => e.Kind == EngineEventKind.PrimaryFailbackStarted);
        Assert.Contains(events, e => e.Kind == EngineEventKind.PrimaryFailbackSucceeded);
        Assert.Equal("Primary-WiFi", wifi.CurrentSsid);
    }

    [Fact]
    public async Task 主网故障切至备用网后冷却期内不会因后续完整检测立即回切()
    {
        var clock = new DrivenFailbackClock(new DateTimeOffset(2026, 12, 20, 11, 0, 0, TimeSpan.FromHours(8)));
        var policy = new MonitorPolicy
        {
            ConsecutiveFailuresBeforeRecovery = 1,
            RecoveryCooldownSeconds = 60,
            EnableCurrentWifiReconnect = false,
            EnableAutoSwitch = true,
            EnablePrimaryFailback = true,
            PrimaryFailbackIntervalMinutes = 10
        };
        policy.Normalize();

        var profiles = new[]
        {
            new WifiProfile { Ssid = "Primary-WiFi", Priority = 0, Enabled = true, AutoConnect = true, CredentialSaved = true },
            new WifiProfile { Ssid = "Backup-WiFi", Priority = 1, Enabled = true, AutoConnect = true, CredentialSaved = true }
        };

        var wifi = new StubWifiClient(
            "Primary-WiFi",
            [
                new WifiNetwork("Primary-WiFi", 90, "WPA2-Personal", "CCMP", true, true),
                new WifiNetwork("Backup-WiFi", 80, "WPA2-Personal", "CCMP", true, true)
            ]);

        var tester = new StubConnectivityTester((ssid, _) =>
            ssid == "Backup-WiFi"
                ? new ConnectivityReport { State = NetworkState.Healthy, CurrentSsid = ssid, Summary = "backup ok" }
                : new ConnectivityReport { State = NetworkState.InternetIssue, CurrentSsid = ssid, Summary = "primary broken" });

        var events = new List<EngineEventArgs>();
        using var engine = new MonitoringEngine(
            wifi,
            tester,
            new StubCommandRunner(),
            () => policy,
            () => profiles,
            timeProvider: clock)
        {
            WifiValidationTimeout = TimeSpan.FromSeconds(2),
            SsidPollInterval = TimeSpan.FromMilliseconds(10)
        };
        engine.EngineEvent += (_, e) => events.Add(e);
        engine.Start();

        // 第一轮：主网故障并成功切换至备用网。
        await engine.CheckNowAsync();
        Assert.Equal("Backup-WiFi", wifi.CurrentSsid);
        Assert.Contains(events, e => e.Kind == EngineEventKind.RecoveryWifiConnected);

        // 1 秒后网络变化触发一次完整检测：仍在回切冷却期内，绝对不能立即回切刚失败的主网。
        clock.Advance(TimeSpan.FromSeconds(1));
        await engine.CheckNowAsync();
        Assert.DoesNotContain(events, e => e.Kind == EngineEventKind.PrimaryFailbackStarted);
        Assert.Equal("Backup-WiFi", wifi.CurrentSsid);
    }

    private static async Task WaitIdleAsync(MonitoringEngine engine)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(3);
        while (engine.IsChecking && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(10);
        }
        await Task.Delay(20);
    }

    private sealed class DrivenFailbackClock(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;
        private readonly List<DrivenTimer> _timers = [];
        public override DateTimeOffset GetUtcNow() => _now.ToUniversalTime();
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.CreateCustomTimeZone("UTC+8", TimeSpan.FromHours(8), "UTC+8", "UTC+8");
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new DrivenTimer(this, callback, state);
            _timers.Add(timer);
            timer.Change(dueTime, period);
            return timer;
        }
        public void Advance(TimeSpan elapsed)
        {
            _now += elapsed;
            foreach (var timer in _timers.ToArray()) timer.Fire();
        }
        private sealed class DrivenTimer(DrivenFailbackClock clock, TimerCallback callback, object? state) : ITimer
        {
            private DateTimeOffset? _due;
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                _due = dueTime == Timeout.InfiniteTimeSpan ? null : clock._now + dueTime;
                return true;
            }
            public void Fire()
            {
                if (_due is null || _due > clock._now) return;
                _due = null;
                callback(state);
            }
            public void Dispose() => _due = null;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private sealed class StubWifiClient : IWifiClient
    {
        private readonly IReadOnlyList<WifiNetwork> _scanList;
        public Func<IReadOnlyList<WifiNetwork>>? ScanProvider { get; init; }
        public string? CurrentSsid { get; set; }
        public string? LastConnectionFailure => null;
        public string? LastAdapterEnableFailure => null;

        public StubWifiClient(string? initialSsid, IReadOnlyList<WifiNetwork> scanList)
        {
            CurrentSsid = initialSsid;
            _scanList = scanList;
        }

        public Task<WifiConnectionInfo> GetConnectionInfoAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new WifiConnectionInfo(true, CurrentSsid is not null, CurrentSsid, "WLAN", 80));

        public Task<string?> GetCurrentSsidAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(CurrentSsid);

        public Task<WifiAdapterDiagnostics> GetAdapterDiagnosticsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new WifiAdapterDiagnostics(
                AdapterName: "WLAN",
                AdapterPresent: true,
                AdapterUp: true,
                HardwareRadioOn: true,
                SoftwareRadioOn: true,
                State: "connected",
                Detail: "ok"));

        public Task<bool> TryEnableWifiAdapterAsync(string? adapterName = null, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<WifiRecoveryScan> ScanForRecoveryAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new WifiRecoveryScan(WifiScanStatus.Completed, ScanProvider?.Invoke() ?? _scanList));

        public Task<WifiProfileInventory> GetProfileInventoryAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new WifiProfileInventory(true, []));

        public Task<IReadOnlyList<string>> GetProfileNamesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>(["Primary-WiFi", "Backup-WiFi"]);

        public Task<string?> GetSavedPasswordAsync(string ssid, CancellationToken cancellationToken = default)
            => Task.FromResult<string?>(null);

        public Task<WifiSavedProfileHandle?> SaveTemporaryProfileAsync(string profileName, string ssid, string? password, string authentication, Guid? preferredInterfaceGuid = null, CancellationToken cancellationToken = default)
            => Task.FromResult<WifiSavedProfileHandle?>(new(preferredInterfaceGuid ?? Guid.Empty, profileName, ssid, CreatedNew: true));

        public Task<WifiSavedProfileHandle?> SaveFinalProfileAsync(string profileName, string ssid, string? password, string authentication, bool automatic, bool allowOverwrite, Guid? preferredInterfaceGuid = null, CancellationToken cancellationToken = default)
            => Task.FromResult<WifiSavedProfileHandle?>(new(preferredInterfaceGuid ?? Guid.Empty, profileName, ssid, CreatedNew: !allowOverwrite));

        public Task<WifiProfileDeleteResult> DeleteExactProfileAsync(WifiSavedProfileHandle handle, CancellationToken cancellationToken = default)
            => Task.FromResult(new WifiProfileDeleteResult(true));

        public Task<bool> ConnectAsync(string ssid, CancellationToken cancellationToken = default)
        {
            CurrentSsid = ssid;
            return Task.FromResult(true);
        }

        public Task<bool> ConnectProfileAsync(string profileName, string ssid, CancellationToken cancellationToken = default)
        {
            CurrentSsid = ssid;
            return Task.FromResult(true);
        }

        public Task<bool> ConnectOnInterfaceAsync(string adapterName, string profileName, string ssid,
            CancellationToken cancellationToken = default) =>
            adapterName == "WLAN" ? ConnectProfileAsync(profileName, ssid, cancellationToken) : Task.FromResult(false);

        public Task<bool> DisconnectAsync(CancellationToken cancellationToken = default)
        {
            CurrentSsid = null;
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<WifiNetwork>> ScanAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(_scanList);
    }

    private sealed class StubConnectivityTester : IConnectivityTester
    {
        private readonly Func<string?, bool, ConnectivityReport> _factory;
        public StubConnectivityTester(Func<string?, bool, ConnectivityReport> factory) => _factory = factory;

        public Task<ConnectivityReport> RunFullCheckAsync(MonitorPolicy policy, string? currentSsid, WifiAdapterDiagnostics? wifiDiagnostics = null, CancellationToken cancellationToken = default)
            => Task.FromResult(_factory(currentSsid, false));

        public Task<ConnectivityReport> RunLightweightCheckAsync(MonitorPolicy policy, CancellationToken cancellationToken = default)
            => Task.FromResult(_factory(null, true));
    }

    private sealed class StubCommandRunner : ISystemCommandRunner
    {
        public Task<SystemCommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken cancellationToken = default)
            => Task.FromResult(new SystemCommandResult(0, ""));
    }

    private sealed class StubTimeProvider : TimeProvider
    {
        private DateTimeOffset _now;
        public StubTimeProvider(DateTimeOffset initial) => _now = initial;
        public override DateTimeOffset GetUtcNow() => _now.ToUniversalTime();
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.CreateCustomTimeZone("UTC+8", TimeSpan.FromHours(8), "UTC+8", "UTC+8");
    }
}
