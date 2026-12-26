using System.Net;
using NetGuardian.Core.Connectivity;
using NetGuardian.Core.Logging;
using NetGuardian.Core.Models;
using NetGuardian.Core.Monitoring;
using NetGuardian.Core.Portal;
using NetGuardian.Core.Wifi;
using Xunit;

namespace NetGuardian.Tests;

public sealed class PortalRecoveryEngineTests
{
    private static WifiProfile CreatePortalProfile(string ssid, int priority, string credentialId, bool paused = false) => new()
    {
        Ssid = ssid,
        Priority = priority,
        CredentialSaved = true,
        PortalAuth = new PortalAuthConfig
        {
            Enabled = true,
            Ready = true,
            Paused = paused,
            CredentialId = credentialId,
            AllowedOrigin = "https://portal.campus.invalid",
            AllowedLoginPath = "/login",
            AllowedSubmitPath = "/sign-in",
            UsernameSelector = "#user",
            PasswordSelector = "#pass",
            SubmitSelector = "#submit"
        }
    };

    private static MonitorPolicy Policy(int failures = 1, bool autoSwitch = true, bool enableHighRisk = true) => new()
    {
        ConsecutiveFailuresBeforeRecovery = failures,
        RecoveryCooldownSeconds = 30,
        EnableAutoSwitch = autoSwitch,
        EnableCurrentWifiReconnect = true,
        EnableHighRiskRecovery = enableHighRisk,
        HighRiskAfterFailedRounds = 1,
        HighRiskCooldownMinutes = 5
    };

    [Fact]
    public async Task 认证器确认原网已联网且从未提交时仅视为自行恢复()
    {
        var wifi = new FakeWifiClient { CurrentSsid = "校园" };
        var tester = new PortalAwareTester();
        tester.NextStateBySsid["校园"] = (NetworkState.InternetIssue, PortalEvidence.Redirect, new("https://portal.campus.invalid/login"));
        var id = Guid.NewGuid().ToString("N");
        var credentials = new InMemoryPortalCredentialStore();
        credentials.Save(id, new("demo", "demo"));
        var profile = CreatePortalProfile("校园", 1, id);
        var auth = new FakePortalAuthenticator
        {
            OnAuthenticate = _ =>
            {
                tester.NextStateBySsid["校园"] = (NetworkState.Healthy, PortalEvidence.None, null);
                return Task.FromResult(new PortalAuthResult(PortalAuthOutcome.AlreadyOnline, "已联网"));
            }
        };
        using var engine = new MonitoringEngine(wifi, tester, new FakeCommandRunner(), () => Policy(), () => [profile],
            portalAuthenticator: auth, portalCredentials: credentials);
        var directory = Directory.CreateTempSubdirectory("NetGuardian-already-online-");
        try
        {
            var journal = new EventJournal(directory.FullName);
            journal.ObserveIncidents(engine, "模拟桌面");
            var rounds = new List<RecoveryCompletedEventArgs>();
            var profiles = new List<ProfileRecoveryResultEventArgs>();
            engine.RecoveryCompleted += (_, e) => rounds.Add(e);
            engine.ProfileRecoveryResult += (_, e) => profiles.Add(e);
            engine.Start();
            await engine.CheckNowAsync();
            var result = Assert.Single(rounds);
            Assert.True(result.Report.Ok);
            Assert.False(result.Issued);
            Assert.False(result.ReportSuccess);
            Assert.Null(result.WifiSuccess);
            Assert.Empty(profiles);
            Assert.Null(profile.PortalAuth!.LastAuthenticatedAt);
            Assert.Equal(0, engine.FailureStreak);
            Assert.Equal(new WeeklySummary(1, 0, 0), journal.GetSummary());
            Assert.Equal(IncidentOutcome.NaturalRecovery, Assert.Single(new IncidentHistoryReader([directory.FullName]).Read()).Outcome);
        }
        finally
        {
            engine.Stop();
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task 当前网门户原地认证成功并经公网复测确认时不触发切网()
    {
        var wifi = new FakeWifiClient { CurrentSsid = "CampusNet" };
        var tester = new PortalAwareTester
        {
            NextStateBySsid = { ["CampusNet"] = (NetworkState.InternetIssue, PortalEvidence.Redirect, new Uri("https://portal.campus.invalid/login?s=1")) }
        };
        var credId = Guid.NewGuid().ToString("N");
        var creds = new InMemoryPortalCredentialStore();
        creds.Save(credId, new PortalCredential("student", "secret"));
        var auth = new FakePortalAuthenticator
        {
            OnAuthenticate = req =>
            {
                tester.NextStateBySsid["CampusNet"] = (NetworkState.Healthy, PortalEvidence.None, null);
                return Task.FromResult(new PortalAuthResult(PortalAuthOutcome.Submitted, "已提交", "https://portal.campus.invalid/login"));
            }
        };

        var profiles = new[]
        {
            CreatePortalProfile("CampusNet", 1, credId),
            new WifiProfile { Ssid = "BackupNet", Priority = 2, CredentialSaved = true }
        };

        using var engine = new MonitoringEngine(wifi, tester, new FakeCommandRunner(), () => Policy(), () => profiles, portalAuthenticator: auth, portalCredentials: creds)
        {
            WifiValidationTimeout = TimeSpan.FromMilliseconds(200),
            WifiRestoreTimeout = TimeSpan.FromMilliseconds(200),
            SsidPollInterval = TimeSpan.FromMilliseconds(10)
        };
        var events = new List<EngineEventKind>();
        engine.EngineEvent += (_, e) => events.Add(e.Kind);

        engine.Start();
        await engine.CheckNowAsync();

        Assert.Equal(1, auth.AuthCalls);
        Assert.Empty(wifi.ConnectAttempts);
        Assert.Contains(EngineEventKind.RecoveryPortalAuthStarted, events);
        Assert.Contains(EngineEventKind.RecoveryWifiConnected, events);
        Assert.Equal(0, engine.FailureStreak);
    }

    [Theory]
    [InlineData("手动")]
    [InlineData("缺少无线配置")]
    [InlineData("已排除")]
    public async Task 当前网本就不参加恢复时跳过门户并继续可用备用网(string reason)
    {
        var id = Guid.NewGuid().ToString("N");
        var active = CreatePortalProfile("A", 1, id);
        if (reason == "手动") active.AutoConnect = false;
        if (reason == "缺少无线配置") active.CredentialSaved = false;
        var profiles = new[] { active, new WifiProfile { Ssid = "B", Priority = 2, CredentialSaved = true } };
        var wifi = new FakeWifiClient { CurrentSsid = "A", ConnectSucceedsFor = { "B" },
            ScanHandler = _ => Task.FromResult(FakeWifiClient.Visible("B")) };
        var tester = new PortalAwareTester();
        tester.NextStateBySsid["A"] = (NetworkState.InternetIssue, PortalEvidence.Redirect, new Uri("https://portal.campus.invalid/login"));
        tester.NextStateBySsid["B"] = (NetworkState.Healthy, PortalEvidence.None, null);
        var creds = new InMemoryPortalCredentialStore();
        creds.Save(id, new PortalCredential("fixture", "fixture"));
        var auth = new FakePortalAuthenticator();
        using var engine = new MonitoringEngine(wifi, tester, new FakeCommandRunner(), () => Policy(), () => profiles,
            portalAuthenticator: auth, portalCredentials: creds, isExcluded: ssid => ssid == "A" && reason == "已排除");
        var events = new List<EngineEventKind>();
        engine.EngineEvent += (_, e) => events.Add(e.Kind);
        engine.Start();
        await engine.CheckNowAsync();
        Assert.DoesNotContain(EngineEventKind.RecoveryPortalAuthStarted, events);
        Assert.Equal(0, auth.AuthCalls);
        Assert.Equal(["B"], wifi.ConnectAttempts);
        Assert.Contains(EngineEventKind.RecoveryWifiConnected, events);
    }

    [Fact]
    public async Task 认证声称成功但公网仍不通时立即切换备用WiFi()
    {
        var wifi = new FakeWifiClient
        {
            CurrentSsid = "CampusNet",
            ConnectSucceedsFor = { "BackupNet" },
            ScanHandler = _ => Task.FromResult<IReadOnlyList<WifiNetwork>>([new WifiNetwork("BackupNet", 80, "WPA2-Personal", "AES", true, true)])
        };
        var tester = new PortalAwareTester
        {
            NextStateBySsid =
            {
                ["CampusNet"] = (NetworkState.InternetIssue, PortalEvidence.Redirect, new Uri("https://portal.campus.invalid/login?s=1")),
                ["BackupNet"] = (NetworkState.Healthy, PortalEvidence.None, null)
            }
        };
        var credId = Guid.NewGuid().ToString("N");
        var creds = new InMemoryPortalCredentialStore();
        creds.Save(credId, new PortalCredential("student", "secret"));
        var auth = new FakePortalAuthenticator
        {
            OnAuthenticate = _ => Task.FromResult(new PortalAuthResult(PortalAuthOutcome.Submitted, "已提交", "https://portal.campus.invalid/login"))
        };
        var profiles = new[]
        {
            CreatePortalProfile("CampusNet", 1, credId),
            new WifiProfile { Ssid = "BackupNet", Priority = 2, CredentialSaved = true }
        };

        using var engine = new MonitoringEngine(wifi, tester, new FakeCommandRunner(), () => Policy(), () => profiles, portalAuthenticator: auth, portalCredentials: creds)
        {
            WifiValidationTimeout = TimeSpan.FromMilliseconds(500),
            SsidPollInterval = TimeSpan.FromMilliseconds(10)
        };

        engine.Start();
        await engine.CheckNowAsync();

        Assert.Equal("BackupNet", wifi.CurrentSsid);
        Assert.Equal(["BackupNet"], wifi.ConnectAttempts);
    }

    [Fact]
    public async Task 密码错误或欠费时暂停当前配置跳过重连并切到备用网且下轮不重复提交()
    {
        var wifi = new FakeWifiClient
        {
            CurrentSsid = "CampusNet",
            ConnectSucceedsFor = { "BackupNet" },
            ScanHandler = _ => Task.FromResult<IReadOnlyList<WifiNetwork>>([new WifiNetwork("BackupNet", 80, "WPA2-Personal", "AES", true, true)])
        };
        var tester = new PortalAwareTester
        {
            NextStateBySsid =
            {
                ["CampusNet"] = (NetworkState.InternetIssue, PortalEvidence.Redirect, new Uri("https://portal.campus.invalid/login?s=1")),
                ["BackupNet"] = (NetworkState.Healthy, PortalEvidence.None, null)
            }
        };
        var credId = Guid.NewGuid().ToString("N");
        var creds = new InMemoryPortalCredentialStore();
        creds.Save(credId, new PortalCredential("student", "wrong"));
        var auth = new FakePortalAuthenticator
        {
            OnAuthenticate = _ => Task.FromResult(new PortalAuthResult(PortalAuthOutcome.CredentialsRejected, "密码错误", "https://portal.campus.invalid/login", ShouldPause: true))
        };
        var profiles = new[]
        {
            CreatePortalProfile("CampusNet", 1, credId),
            new WifiProfile { Ssid = "BackupNet", Priority = 2, CredentialSaved = true }
        };

        using var engine = new MonitoringEngine(wifi, tester, new FakeCommandRunner(), () => Policy(autoSwitch: true), () => profiles, portalAuthenticator: auth, portalCredentials: creds)
        {
            WifiValidationTimeout = TimeSpan.FromMilliseconds(500),
            SsidPollInterval = TimeSpan.FromMilliseconds(10)
        };
        var paused = new List<string?>();
        engine.EngineEvent += (_, e) =>
        {
            if (e.Kind == EngineEventKind.RecoveryPortalAuthPaused) paused.Add(e.Args[0]?.ToString());
        };

        engine.Start();
        await engine.CheckNowAsync();

        Assert.Single(paused, "CampusNet");
        Assert.Equal(["BackupNet"], wifi.ConnectAttempts);

        // 模拟再次切回 CampusNet 且失败，引擎内存暂停标记应阻止重复提交错误密码。
        wifi.CurrentSsid = "CampusNet";
        wifi.ConnectSucceedsFor.Clear();
        await Task.Delay(50);
        await engine.CheckNowAsync();
        Assert.Equal(1, auth.AuthCalls);
    }

    [Fact]
    public async Task 认证剩余预算不足以预留备用切换时跳过原地认证直接切网()
    {
        var wifi = new FakeWifiClient
        {
            CurrentSsid = "CampusNet",
            ConnectSucceedsFor = { "BackupNet" },
            ScanHandler = _ => Task.FromResult<IReadOnlyList<WifiNetwork>>([new WifiNetwork("BackupNet", 80, "WPA2-Personal", "AES", true, true)])
        };
        var tester = new PortalAwareTester
        {
            NextStateBySsid =
            {
                ["CampusNet"] = (NetworkState.InternetIssue, PortalEvidence.Redirect, new Uri("https://portal.campus.invalid/login?s=1")),
                ["BackupNet"] = (NetworkState.Healthy, PortalEvidence.None, null)
            }
        };
        var credId = Guid.NewGuid().ToString("N");
        var creds = new InMemoryPortalCredentialStore();
        creds.Save(credId, new PortalCredential("student", "secret"));
        var auth = new FakePortalAuthenticator();
        var profiles = new[]
        {
            CreatePortalProfile("CampusNet", 1, credId),
            new WifiProfile { Ssid = "BackupNet", Priority = 2, CredentialSaved = true }
        };

        using var engine = new MonitoringEngine(wifi, tester, new FakeCommandRunner(), () => Policy(), () => profiles, portalAuthenticator: auth, portalCredentials: creds)
        {
            CheckTimeout = TimeSpan.FromSeconds(5),
            BackupSwitchReserveBudget = TimeSpan.FromSeconds(10),
            WifiValidationTimeout = TimeSpan.FromMilliseconds(500),
            SsidPollInterval = TimeSpan.FromMilliseconds(10)
        };

        engine.Start();
        await engine.CheckNowAsync();

        Assert.Equal(0, auth.AuthCalls);
        Assert.Equal("BackupNet", wifi.CurrentSsid);
    }

    [Fact]
    public async Task 备用网连接后也需要认证时自动完成认证与公网验证()
    {
        var wifi = new FakeWifiClient
        {
            CurrentSsid = "DeadNet",
            ConnectSucceedsFor = { "CampusBackup" },
            ScanHandler = _ => Task.FromResult<IReadOnlyList<WifiNetwork>>([new WifiNetwork("CampusBackup", 80, "WPA2-Personal", "AES", true, true)])
        };
        var credId = Guid.NewGuid().ToString("N");
        var creds = new InMemoryPortalCredentialStore();
        creds.Save(credId, new PortalCredential("student", "secret"));
        var tester = new PortalAwareTester
        {
            NextStateBySsid =
            {
                ["DeadNet"] = (NetworkState.InternetIssue, PortalEvidence.None, null),
                ["CampusBackup"] = (NetworkState.InternetIssue, PortalEvidence.Redirect, new Uri("https://portal.campus.invalid/login?s=2"))
            }
        };
        var auth = new FakePortalAuthenticator
        {
            OnAuthenticate = req =>
            {
                Assert.Equal("CampusBackup", req.Ssid);
                tester.NextStateBySsid["CampusBackup"] = (NetworkState.Healthy, PortalEvidence.None, null);
                return Task.FromResult(new PortalAuthResult(PortalAuthOutcome.Submitted, "已提交", "https://portal.campus.invalid/login"));
            }
        };
        var profiles = new[]
        {
            new WifiProfile { Ssid = "DeadNet", Priority = 1, CredentialSaved = true },
            CreatePortalProfile("CampusBackup", 2, credId)
        };

        using var engine = new MonitoringEngine(wifi, tester, new FakeCommandRunner(), () => Policy(), () => profiles, portalAuthenticator: auth, portalCredentials: creds)
        {
            WifiValidationTimeout = TimeSpan.FromMilliseconds(500),
            WifiRestoreTimeout = TimeSpan.FromMilliseconds(200),
            SsidPollInterval = TimeSpan.FromMilliseconds(10)
        };

        var successes = 0;
        var notifications = 0;
        engine.ProfileRecoveryResult += (_, e) => { if (e.Succeeded) successes++; };
        engine.EngineEvent += (_, e) => { if (e.Kind == EngineEventKind.RecoveryWifiConnected) notifications++; };
        engine.Start();
        await engine.CheckNowAsync();

        Assert.Equal(1, successes);
        Assert.Equal(1, notifications);
        Assert.Equal(1, auth.AuthCalls);
        Assert.Equal("CampusBackup", wifi.CurrentSsid);
        Assert.Equal(0, engine.FailureStreak);
    }

    [Fact]
    public async Task 复测期间无线连接切换时作废认证结果并避免升级设备重启()
    {
        var wifi = new FakeWifiClient { CurrentSsid = "CampusNet" };
        var credId = Guid.NewGuid().ToString("N");
        var creds = new InMemoryPortalCredentialStore();
        creds.Save(credId, new PortalCredential("student", "secret"));
        var tester = new PortalAwareTester
        {
            NextStateBySsid =
            {
                ["CampusNet"] = (NetworkState.InternetIssue, PortalEvidence.Redirect, new Uri("https://portal.campus.invalid/login?s=1")),
                ["OtherNet"] = (NetworkState.Healthy, PortalEvidence.None, null)
            }
        };
        var auth = new FakePortalAuthenticator
        {
            OnAuthenticate = _ =>
            {
                wifi.CurrentSsid = "OtherNet";
                return Task.FromResult(new PortalAuthResult(PortalAuthOutcome.Submitted, "已提交"));
            }
        };
        var commands = new FakeCommandRunner();
        var profiles = new[] { CreatePortalProfile("CampusNet", 1, credId) };

        using var engine = new MonitoringEngine(wifi, tester, commands, () => Policy(autoSwitch: false, enableHighRisk: true), () => profiles, portalAuthenticator: auth, portalCredentials: creds)
        {
            WifiRestoreTimeout = TimeSpan.FromMilliseconds(200),
            SsidPollInterval = TimeSpan.FromMilliseconds(10)
        };
        var events = new List<EngineEventKind>();
        engine.EngineEvent += (_, e) => events.Add(e.Kind);

        engine.Start();
        await engine.CheckNowAsync();

        Assert.DoesNotContain(EngineEventKind.RecoveryWifiConnected, events);
        Assert.DoesNotContain(EngineEventKind.HighRiskActionStarted, events);
    }

    [Fact]
    public async Task 认证事件正确记录到故障时间线且无明文凭据()
    {
        var logDir = Path.Combine(Path.GetTempPath(), "NetGuardian-PortalJournal-" + Guid.NewGuid().ToString("N"));
        try
        {
            var journal = new EventJournal(logDir);
            var wifi = new FakeWifiClient { CurrentSsid = "CampusNet" };
            var tester = new PortalAwareTester
            {
                NextStateBySsid = { ["CampusNet"] = (NetworkState.InternetIssue, PortalEvidence.Redirect, new Uri("https://portal.campus.invalid/login?secret=querytoken")) }
            };
            var credId = Guid.NewGuid().ToString("N");
            var creds = new InMemoryPortalCredentialStore();
            creds.Save(credId, new PortalCredential("secret-student", "super-secret-password"));
            var auth = new FakePortalAuthenticator
            {
                OnAuthenticate = _ =>
                {
                    tester.NextStateBySsid["CampusNet"] = (NetworkState.Healthy, PortalEvidence.None, null);
                    return Task.FromResult(new PortalAuthResult(PortalAuthOutcome.Submitted, "已提交", "https://portal.campus.invalid/login"));
                }
            };
            var profiles = new[] { CreatePortalProfile("CampusNet", 1, credId) };

            using var engine = new MonitoringEngine(wifi, tester, new FakeCommandRunner(), () => Policy(), () => profiles, portalAuthenticator: auth, portalCredentials: creds);
            journal.ObserveIncidents(engine, "后台守护");
            engine.Start();
            await engine.CheckNowAsync();

            var files = Directory.GetFiles(logDir, "events-*.jsonl");
            Assert.Single(files);
            var text = await File.ReadAllTextAsync(files[0]);
            Assert.DoesNotContain("super-secret-password", text, StringComparison.Ordinal);
            Assert.DoesNotContain("secret-student", text, StringComparison.Ordinal);
            Assert.DoesNotContain("querytoken", text, StringComparison.Ordinal);

            var incidents = new IncidentHistoryReader([logDir]).Read();
            var incident = Assert.Single(incidents);
            Assert.Contains(incident.Steps, step => step.Detail is not null && step.Detail.Contains("尝试 Wi-Fi 网页认证", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(logDir)) Directory.Delete(logDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("暂停")]
    [InlineData("撤资格")]
    [InlineData("改凭据")]
    [InlineData("改来源")]
    [InlineData("换接口")]
    [InlineData("换网")]
    [InlineData("原配置不符")]
    public async Task 门户认证通知后按最新配置和原出口决定是否仍可提交(string change)
    {
        var wifi = new FakeWifiClient { CurrentSsid = "A", ConnectedAdapterName = "无线 2" };
        if (change == "原配置不符")
            wifi.ReadConnection = () => new(true, true, "A", "无线 2") { WindowsProfileName = "其他" };
        var tester = new PortalAwareTester
        {
            NextStateBySsid = { ["A"] = (NetworkState.InternetIssue, PortalEvidence.Redirect, new Uri("https://portal.campus.invalid/login")) }
        };
        var id = Guid.NewGuid().ToString("N");
        var profile = CreatePortalProfile("A", 1, id);
        var credentials = new InMemoryPortalCredentialStore();
        credentials.Save(id, new("demo", "sample"));
        var auth = new FakePortalAuthenticator();
        var policy = Policy(autoSwitch: false);
        using var engine = new MonitoringEngine(wifi, tester, new FakeCommandRunner(), () => policy, () => [profile],
            portalAuthenticator: auth, portalCredentials: credentials);
        var notified = false;
        engine.EngineEvent += (_, e) =>
        {
            if (e.Kind != EngineEventKind.RecoveryPortalAuthStarted) return;
            notified = true;
            switch (change)
            {
                case "暂停": policy.PauseRecoveryUntilUtc = DateTimeOffset.UtcNow.AddHours(1); break;
                case "撤资格": profile.AutoConnect = false; break;
                case "改凭据": profile.PortalAuth!.CredentialId = Guid.NewGuid().ToString("N"); break;
                case "改来源": profile.PortalAuth!.AllowedOrigin = "https://other.invalid"; break;
                case "换接口": wifi.ConnectedAdapterName = "无线 3"; break;
                case "换网": wifi.CurrentSsid = "B"; break;
            }
        };
        engine.Start();
        await engine.CheckNowAsync();
        Assert.True(notified);
        Assert.Equal(0, auth.AuthCalls);
        Assert.Empty(wifi.DisconnectAttempts);
        Assert.Null(engine.RecoveryCooldownUntilUtc);
        Assert.Equal(0, engine.FailedRecoveryRounds);
    }

    [Theory]
    [InlineData("重连")]
    [InlineData("回切")]
    [InlineData("回滚")]
    public async Task 关联后才出现门户仅发布一次可信结果且回切不重复报恢复(string mode)
    {
        var failback = mode != "重连";
        var rollback = mode == "回滚";
        var target = rollback ? "备用" : "主网";
        var current = failback ? "备用" : "主网";
        var wifi = new FakeWifiClient
        {
            CurrentSsid = current,
            ScanHandler = _ => Task.FromResult(FakeWifiClient.Visible("主网", "备用")),
            ConnectSucceedsFor = { "主网", "备用" }
        };
        var policy = Policy(autoSwitch: false, enableHighRisk: false);
        policy.EnablePrimaryFailback = failback;
        var creds = new InMemoryPortalCredentialStore();
        var id = Guid.NewGuid().ToString("N");
        creds.Save(id, new("test", "test"));
        var profiles = new[] { CreatePortalProfile("主网", 1, id), CreatePortalProfile("备用", 2, id) };
        var auth = new FakePortalAuthenticator
        {
            OnAuthenticate = _ => Task.FromResult(new PortalAuthResult(PortalAuthOutcome.Submitted, "已提交"))
        };
        ConnectivityReport? verified = null;
        var tester = new ScriptedTester((ssid, _) =>
        {
            var initial = wifi.ConnectAttempts.Count == 0;
            var needsAuth = !initial && target == ssid && auth.AuthCalls == 0;
            var healthy = initial ? failback : target == ssid && auth.AuthCalls == 1;
            var sample = new ConnectivityReport
            {
                CurrentSsid = ssid, State = healthy ? NetworkState.Healthy : NetworkState.InternetIssue,
                PortalEvidence = needsAuth ? PortalEvidence.Redirect : PortalEvidence.None,
                PortalEntryUri = needsAuth ? new Uri("https://portal.campus.invalid/login") : null,
                Probes = [new("HTTPS portal-test", healthy, 34, "证据")]
            };
            if (!initial && healthy) verified = sample;
            return Task.FromResult(sample);
        });
        using var engine = new MonitoringEngine(wifi, tester, new FakeCommandRunner(), () => policy, () => profiles,
            portalAuthenticator: auth, portalCredentials: creds) { SsidPollInterval = TimeSpan.Zero };
        var events = new List<EngineEventKind>();
        var results = new List<ProfileRecoveryResultEventArgs>();
        var reports = new List<ConnectivityReport>();
        engine.EngineEvent += (_, e) => events.Add(e.Kind);
        engine.ProfileRecoveryResult += (_, e) => results.Add(e);
        engine.CheckCompleted += (_, e) => reports.Add(e.Report);
        engine.Start();
        await engine.CheckNowAsync();
        Assert.Equal(1, auth.AuthCalls);
        Assert.Equal(target, Assert.Single(results, e => e.Succeeded).Ssid);
        Assert.Equal(2, reports.Count);
        Assert.NotNull(verified);
        Assert.Same(verified, reports.Last());
        Assert.Equal(failback ? 0 : 1, events.Count(k => k == EngineEventKind.RecoveryWifiConnected));
        Assert.Equal(failback ? 1 : 0, events.Count(k => k == (rollback
            ? EngineEventKind.PrimaryFailbackRolledBack : EngineEventKind.PrimaryFailbackSucceeded)));
        Assert.DoesNotContain(EngineEventKind.RecoveryFailed, events);
    }

    [Theory]
    [InlineData("暂停")]
    [InlineData("关闭回切")]
    public async Task 回切时撤权仅恢复原关联并复测不提交门户(string change)
    {
        var wifi = new FakeWifiClient
        {
            CurrentSsid = "备用",
            ScanHandler = _ => Task.FromResult(FakeWifiClient.Visible("主网")),
            ConnectSucceedsFor = { "主网", "备用" }
        };
        var policy = Policy(autoSwitch: false, enableHighRisk: false);
        policy.EnablePrimaryFailback = true;
        var credentials = new InMemoryPortalCredentialStore();
        var id = Guid.NewGuid().ToString("N");
        credentials.Save(id, new("test", "test"));
        var profiles = new[] { CreatePortalProfile("主网", 1, id), CreatePortalProfile("备用", 2, id) };
        var auth = new FakePortalAuthenticator();
        var tester = new PortalAwareTester();
        tester.NextStateBySsid["备用"] = (NetworkState.Healthy, PortalEvidence.None, null);
        tester.NextStateBySsid["主网"] = (NetworkState.InternetIssue, PortalEvidence.Redirect, new("https://portal.campus.invalid/login"));
        using var engine = new MonitoringEngine(wifi, tester, new FakeCommandRunner(), () => policy, () => profiles,
            portalAuthenticator: auth, portalCredentials: credentials);
        var events = new List<EngineEventKind>();
        var reports = new List<ConnectivityReport>();
        engine.EngineEvent += (_, e) =>
        {
            events.Add(e.Kind);
            if (e.Kind != EngineEventKind.RecoveryPortalAuthStarted) return;
            if (change == "暂停") policy.PauseRecoveryUntilUtc = DateTimeOffset.UtcNow.AddMinutes(5);
            else policy.EnablePrimaryFailback = false;
        };
        engine.CheckCompleted += (_, e) => reports.Add(e.Report);
        engine.Start();
        await engine.CheckNowAsync();
        Assert.Contains(EngineEventKind.RecoveryPortalAuthStarted, events);
        Assert.Equal(0, auth.AuthCalls);
        Assert.Equal(["主网", "备用"], wifi.ConnectAttempts);
        Assert.Contains(EngineEventKind.PrimaryFailbackRolledBack, events);
        Assert.Equal(2, reports.Count);
        Assert.True(reports[^1].Ok);
        Assert.Equal("备用", reports[^1].CurrentSsid);
        Assert.Equal(0, engine.FailureStreak);
    }

    private sealed class PortalAwareTester : IConnectivityTester
    {
        public Dictionary<string, (NetworkState State, PortalEvidence Evidence, Uri? EntryUri)> NextStateBySsid { get; } = new(StringComparer.Ordinal);

        public Task<ConnectivityReport> RunFullCheckAsync(
            MonitorPolicy policy, string? currentSsid, WifiAdapterDiagnostics? wifiDiagnostics = null,
            CancellationToken cancellationToken = default)
        {
            var info = currentSsid is not null && NextStateBySsid.TryGetValue(currentSsid, out var entry)
                ? entry
                : (NetworkState.InternetIssue, PortalEvidence.None, (Uri?)null);

            var probes = info.Item1 == NetworkState.Healthy
                ? new List<ConnectivityProbe> { new("HTTPS www.microsoft.com", true, 12, "HTTP 200") }
                : new List<ConnectivityProbe> { new("HTTPS www.microsoft.com", false, 12, "HTTP 503") };

            return Task.FromResult(new ConnectivityReport
            {
                State = info.Item1,
                PortalEvidence = info.Item2,
                PortalEntryUri = info.Item3,
                PortalSanitizedOrigin = PortalDiscoveryResult.SanitizeUri(info.Item3),
                CurrentSsid = currentSsid,
                Ipv4 = "192.0.2.10",
                WifiInterfaceIndex = 12,
                Probes = probes,
                Summary = info.Item1.ToString()
            });
        }
    }

    private sealed class FakePortalAuthenticator : IPortalAuthenticator
    {
        public int AuthCalls { get; private set; }
        public Func<PortalAuthRequest, Task<PortalAuthResult>> OnAuthenticate { get; set; }
            = _ => Task.FromResult(new PortalAuthResult(PortalAuthOutcome.Failed, "未配置"));

        public Task<PortalAuthResult> AuthenticateAsync(PortalAuthRequest request, PortalCredential? credential, CancellationToken cancellationToken)
        {
            AuthCalls++;
            return OnAuthenticate(request);
        }

        public Task<PortalInspectionResult> InspectEntryAsync(Uri entryUri, IPAddress? wifiAddress, int? interfaceIndex, bool allowInsecureHttp, CancellationToken cancellationToken)
            => Task.FromResult(new PortalInspectionResult(false, "stub", null, null, null, null, true, [], [], [], []));
    }
}
