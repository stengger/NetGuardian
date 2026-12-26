using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Web;
using Microsoft.Win32.SafeHandles;
using NetGuardian.Core.Connectivity;
using NetGuardian.Core.Models;
using NetGuardian.Core.Monitoring;
using NetGuardian.Core.Portal;
using NetGuardian.Core.Settings;
using NetGuardian.Core.Wifi;
using Xunit;

namespace NetGuardian.Tests;

public sealed class EdgeCdpPortalAuthenticatorTests : IAsyncLifetime
{
    private const string FakeOrigin = "https://portal-prototype.invalid";
    private const string TestUser = "fixture-student";
    private const string TestPassword = "test-value&+😃";

    private readonly LoopbackPortalServer _server = new();
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "NetGuardian-EdgeProof-" + Guid.NewGuid().ToString("N"));
    private string _scenario = "";
    private bool _pass;
    private int _session;
    private int _forbiddenHits;
    private readonly List<string?> _submissions = [];

    public EdgeCdpPortalAuthenticatorTests()
    {
        Directory.CreateDirectory(_tempRoot);
        _server.Handler = HandleRequestAsync;
    }

    private EdgeCdpPortalAuthenticator CreateAuthenticator(string? edgePath = null, Action<Uri>? beforeForward = null) => new(
        edgePath ?? EdgeCdpPortalAuthenticator.FindEdgeExecutable(),
        _tempRoot,
        (_, _, cookies) => new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            CookieContainer = cookies
        }),
        uri =>
        {
            beforeForward?.Invoke(uri);
            var builder = new UriBuilder(uri)
            {
                Scheme = "http",
                Host = "127.0.0.1",
                Port = _server.Port
            };
            return builder.Uri;
        });

    private static PortalAuthConfig CreateConfig(
        PortalAuthMode mode = PortalAuthMode.CredentialsForm,
        PortalFillStrategy strategy = PortalFillStrategy.PlaceholderSubstitution,
        bool includeSelect = true) => new()
        {
            Enabled = true,
            Ready = true,
            CredentialId = Guid.NewGuid().ToString("N"),
            Mode = mode,
            FillStrategy = strategy,
            AllowedOrigin = FakeOrigin,
            AllowedLoginPath = "/portal",
            AllowedSubmitPath = "/sign-in",
            UsernameSelector = mode == PortalAuthMode.CredentialsForm ? "input[autocomplete=username]" : null,
            PasswordSelector = mode == PortalAuthMode.CredentialsForm ? "input[type=password]" : null,
            SubmitSelector = "button",
            FixedSelectValues = includeSelect ? [new PortalFieldSelection { Selector = "select", Value = "campus" }] : []
        };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 浏览器无法启动或握手前退出时认证和探测均明确失败且不提交(bool failsToStart)
    {
        if (!OperatingSystem.IsWindows()) return;

        // timeout.exe 不接受浏览器参数，会立即退出并关闭继承的管道，无需让真实浏览器崩溃。
        var stub = Path.Combine(Environment.SystemDirectory, "timeout.exe");
        if (failsToStart)
        {
            stub = Path.Combine(_tempRoot, "invalid.exe");
            File.WriteAllBytes(stub, []);
        }
        Assert.True(File.Exists(stub));
        var authenticator = CreateAuthenticator(stub);
        var entry = new Uri($"{FakeOrigin}/portal?s=private-session");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var result = await authenticator.AuthenticateAsync(
            new PortalAuthRequest("CampusNet", CreateConfig(), entry, IPAddress.Loopback, 1),
            new PortalCredential(TestUser, TestPassword), cts.Token);
        Assert.Equal(PortalAuthOutcome.BrowserUnavailable, result.Outcome);
        Assert.False(result.ShouldPause);
        Assert.Contains("Edge", result.Detail);
        Assert.DoesNotContain("private-session", result.Detail);
        Assert.DoesNotContain(TestPassword, result.Detail);

        var inspection = await authenticator.InspectEntryAsync(entry, IPAddress.Loopback, 1, false, cts.Token);
        Assert.False(inspection.Success);
        Assert.Contains("Edge", inspection.Detail);
        Assert.DoesNotContain("private-session", inspection.Detail);
        Assert.False(cts.IsCancellationRequested);
        Assert.Empty(_submissions);
        Assert.Empty(Directory.GetDirectories(_tempRoot));
    }

    [Fact]
    public async Task 浏览器退出后配置文件延迟解锁仍能清理临时目录()
    {
        if (!OperatingSystem.IsWindows()) return;

        var profile = Path.Combine(_tempRoot, "临时 配置");
        var stub = Path.Combine(Environment.SystemDirectory, "timeout.exe");
        await using var edge = EdgePipeProcess.Start(stub, profile);
        var marker = Path.Combine(profile, "first.tmp");
        File.WriteAllText(marker, "");
        using var held = File.Open(Path.Combine(profile, "locked.tmp"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var cleanup = edge.DisposeAsync().AsTask();
        try
        {
            // 等待实际删除开始，然后模拟子进程在主进程结束后仍短暂持有文件句柄。
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (File.Exists(marker))
                await Task.Delay(10, timeout.Token);
            await Task.Delay(600, timeout.Token);
        }
        finally
        {
            held.Dispose();
            await cleanup.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.False(Directory.Exists(profile));
    }

    [Fact]
    public async Task 真实Edge仅继承本次管道且系统宿主使用低权限浏览器()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = EdgeCdpPortalAuthenticator.FindEdgeExecutable();
        Assert.NotNull(path);
        using var host = WindowsIdentity.GetCurrent();
        var marker = Path.Combine(_tempRoot, "宿主独占.tmp");
        using var unrelated = File.Open(marker, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Inheritable);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var profile = Path.Combine(_tempRoot, "隔离 会话");
        await using var edge = EdgePipeProcess.Start(path, profile);
        if (host.IsSystem) AssertServiceAccess(new DirectoryInfo(profile).GetAccessControl());
        using var process = Process.GetProcessById(edge.ProcessId);
        await edge.CallAsync("Browser.getVersion", cancellationToken: cts.Token);

        using var current = Process.GetCurrentProcess();
        Assert.Equal(current.SessionId, process.SessionId);
        Assert.True(OpenProcessToken(process.SafeHandle, TokenAccessLevels.Query, out var token));
        using (token)
        using (var browser = new WindowsIdentity(token.DangerousGetHandle()))
        {
            var expected = host.IsSystem ? new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null) : host.User;
            Assert.Equal(expected, browser.User);
        }

        // 浏览器仍在运行时，宿主关闭自己的副本后，文件应可立即独占打开。
        unrelated.Dispose();
        using var exclusive = File.Open(marker, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        await edge.CallAsync("Browser.getVersion", cancellationToken: cts.Token);
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, TokenAccessLevels access, out SafeAccessTokenHandle token);

    [Fact]
    public void 服务浏览器只获得临时目录内的读写权限()
    {
        if (OperatingSystem.IsWindows()) AssertServiceAccess(EdgeBrowserLauncher.ServiceProfileSecurity());
    }

    [SupportedOSPlatform("windows")]
    private static void AssertServiceAccess(DirectorySecurity acl)
    {
        Assert.True(acl.AreAccessRulesProtected);
        var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
        Assert.All(rules, rule => Assert.Equal(AccessControlType.Allow, rule.AccessControlType));
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var service = new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null);
        Assert.Equal(3, rules.Length);
        var owner = Assert.Single(rules, rule => system.Equals(rule.IdentityReference));
        Assert.Equal(FileSystemRights.FullControl, owner.FileSystemRights);
        var grants = rules.Where(rule => service.Equals(rule.IdentityReference)).ToArray();
        Assert.Equal(2, grants.Length);
        var root = Assert.Single(grants, rule => rule.PropagationFlags == PropagationFlags.None);
        Assert.Equal(InheritanceFlags.None, root.InheritanceFlags);
        const FileSystemRights forbidden = FileSystemRights.Delete | FileSystemRights.ChangePermissions |
            FileSystemRights.TakeOwnership | FileSystemRights.DeleteSubdirectoriesAndFiles;
        Assert.Equal(0, (int)(root.FileSystemRights & forbidden));
        var children = Assert.Single(grants, rule => rule.PropagationFlags == PropagationFlags.InheritOnly);
        Assert.Equal(InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, children.InheritanceFlags);
        Assert.Equal(FileSystemRights.Modify | FileSystemRights.Synchronize, children.FileSystemRights);
    }

    [Fact]
    public void 不复用也不删除已存在的浏览器配置目录()
    {
        if (!OperatingSystem.IsWindows()) return;
        var existing = Directory.CreateDirectory(Path.Combine(_tempRoot, "已有目录")).FullName;
        var marker = Path.Combine(existing, "existing.txt");
        File.WriteAllText(marker, "原有内容");
        var stub = Path.Combine(Environment.SystemDirectory, "timeout.exe");
        try
        {
            using var unexpected = EdgePipeProcess.Start(stub, existing);
            Assert.Fail("浏览器不应接管已有配置目录。");
        }
        catch (Win32Exception error)
        {
            Assert.Equal(183, error.NativeErrorCode);
        }
        Assert.Equal("原有内容", File.ReadAllText(marker));
    }

    [Fact]
    public async Task 临时配置不可写时报告浏览器不可用且不泄露路径或暂停认证()
    {
        if (!OperatingSystem.IsWindows()) return;
        var blocked = Path.Combine(_tempRoot, "private-marker");
        File.WriteAllText(blocked, "占用");
        var authenticator = new EdgeCdpPortalAuthenticator(tempRoot: blocked);
        var entry = new Uri($"{FakeOrigin}/portal");
        var request = new PortalAuthRequest("CampusNet", CreateConfig(), entry, IPAddress.Loopback, 1);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var result = await authenticator.AuthenticateAsync(request, new PortalCredential(TestUser, TestPassword), deadline.Token);
        var inspection = await authenticator.InspectEntryAsync(entry, IPAddress.Loopback, 1, false, deadline.Token);
        Assert.Equal(PortalAuthOutcome.BrowserUnavailable, result.Outcome);
        Assert.False(result.ShouldPause);
        Assert.False(inspection.Success);
        Assert.DoesNotContain("private-marker", result.Detail);
        Assert.DoesNotContain("private-marker", inspection.Detail);
        Assert.Equal("占用", File.ReadAllText(blocked));
    }

    [Fact]
    public async Task 真实Edge使用机器级凭据和实际回环接口完成认证后重新探测()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = deadline.Token;
        var origin = $"http://127.0.0.1:{_server.Port}";
        var endpoint = new Uri(origin + "/probe");
        var index = NetworkInterface.LoopbackInterfaceIndex;
        using var client = WifiSocketConnector.CreateHttpClient(IPAddress.Loopback, index);
        _scenario = "首次认证";
        _server.Handler = async (method, path, kind, body) =>
        {
            var response = await HandleRequestAsync(method, path, kind, body);
            response.Location = response.Location?.Replace(FakeOrigin, origin, StringComparison.Ordinal);
            return response;
        };
        var config = CreateConfig();
        config.AllowedOrigin = origin;
        config.AllowInsecureHttp = true;
        var store = new DpapiPortalCredentialStore(_tempRoot, useMachineScope: true);
        store.Save(config.CredentialId!, new PortalCredential(TestUser, TestPassword));
        Assert.True(store.TryLoad(config.CredentialId!, out var credential));
        var discovery = await PortalProbe.DiscoverAsync(client, token, endpoint);
        Assert.Equal(PortalEvidence.Redirect, discovery.Evidence);

        var authenticator = new EdgeCdpPortalAuthenticator(tempRoot: _tempRoot);
        var request = new PortalAuthRequest("CampusNet", config, discovery.EntryUri, IPAddress.Loopback, index);
        var result = await authenticator.AuthenticateAsync(request, credential, token);
        Assert.Equal(PortalAuthOutcome.Submitted, result.Outcome);
        Assert.False(result.ShouldPause);
        Assert.Single(_submissions);
        Assert.Equal(0, _forbiddenHits);
        Assert.Equal("expected", await client.GetStringAsync(endpoint, token));
        Assert.Empty(Directory.GetDirectories(_tempRoot, "NetGuardian-Portal-*"));
    }

    [Fact]
    public async Task 真实Edge退出后后续调用立即报告私有管道关闭()
    {
        if (!OperatingSystem.IsWindows()) return;

        var path = EdgeCdpPortalAuthenticator.FindEdgeExecutable();
        Assert.NotNull(path);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using (var edge = EdgePipeProcess.Start(path, Path.Combine(_tempRoot, "closed")))
        {
            using var process = Process.GetProcessById(edge.ProcessId);
            await edge.CallAsync("Browser.getVersion", cancellationToken: cts.Token);
            await edge.CallAsync("Browser.close", cancellationToken: cts.Token);
            await process.WaitForExitAsync(cts.Token);
            var afterExit = edge.CallAsync("Browser.getVersion", cancellationToken: cts.Token);
            await Assert.ThrowsAsync<EndOfStreamException>(() => afterExit);
            Assert.True(edge.Closed.IsCancellationRequested, "管道关闭时仍允许在途的转发继续。");
        }
        Assert.Empty(Directory.GetDirectories(_tempRoot));
    }

    [Fact]
    public async Task 真实Edge无头私有管道覆盖全套门户认证场景()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.NotNull(EdgeCdpPortalAuthenticator.FindEdgeExecutable());

        var authenticator = CreateAuthenticator();
        var cred = new PortalCredential(TestUser, TestPassword);

        // 1. 首次表单认证成功 + 2. JSON 表单 + 3. 过期后新会话 + 4. 受限直填（前端加密密码场景）+ 5. 含静态提示文案的 AJAX 表单
        foreach (var (name, strategy) in new[]
        {
            ("首次认证", PortalFillStrategy.PlaceholderSubstitution),
            ("JSON 表单", PortalFillStrategy.PlaceholderSubstitution),
            ("过期后新会话", PortalFillStrategy.PlaceholderSubstitution),
            ("凭据在页面被变换", PortalFillStrategy.ScopedBrowserFill),
            ("静态提示文案", PortalFillStrategy.PlaceholderSubstitution)
        })
        {
            _scenario = name;
            _pass = false;
            var discovery = await DiscoverAsync();
            Assert.Equal(PortalEvidence.Redirect, discovery.Evidence);
            Assert.NotNull(discovery.EntryUri);

            var config = CreateConfig(strategy: strategy);
            var result = await authenticator.AuthenticateAsync(
                new PortalAuthRequest("CampusNet", config, discovery.EntryUri, IPAddress.Loopback, 1),
                cred,
                CancellationToken.None);

            Assert.True(result.Outcome == PortalAuthOutcome.Submitted, $"{name}：{result}");
            Assert.Equal(PortalAuthOutcome.Submitted, result.Outcome);
            Assert.False(result.ShouldPause);
            Assert.True(_pass, name);
        }

        // 5. 单按钮放行（无凭据）
        _scenario = "单按钮放行";
        _pass = false;
        var consentDiscovery = await DiscoverAsync();
        var consentResult = await authenticator.AuthenticateAsync(
            new PortalAuthRequest("GuestNet", CreateConfig(PortalAuthMode.OneClickConsent, includeSelect: false), consentDiscovery.EntryUri, IPAddress.Loopback, 1),
            null,
            CancellationToken.None);
        Assert.Equal(PortalAuthOutcome.Submitted, consentResult.Outcome);
        Assert.True(_pass);

        // 6. 登录拒绝 -> ShouldPause
        _scenario = "登录拒绝";
        _pass = false;
        var rejectedDiscovery = await DiscoverAsync();
        var rejectedResult = await authenticator.AuthenticateAsync(
            new PortalAuthRequest("CampusNet", CreateConfig(), rejectedDiscovery.EntryUri, IPAddress.Loopback, 1),
            cred,
            CancellationToken.None);
        Assert.Equal(PortalAuthOutcome.CredentialsRejected, rejectedResult.Outcome);
        Assert.True(rejectedResult.ShouldPause);

        // 7. 套餐到期 -> ShouldPause
        _scenario = "套餐到期";
        _pass = false;
        var expiredDiscovery = await DiscoverAsync();
        var expiredResult = await authenticator.AuthenticateAsync(
            new PortalAuthRequest("CampusNet", CreateConfig(), expiredDiscovery.EntryUri, IPAddress.Loopback, 1),
            cred,
            CancellationToken.None);
        Assert.Equal(PortalAuthOutcome.AccountExpired, expiredResult.Outcome);
        Assert.True(expiredResult.ShouldPause);

        // 8. 提交目标不匹配 -> 不得命中 /unapproved
        _scenario = "目标不匹配";
        _pass = false;
        var mismatchDiscovery = await DiscoverAsync();
        var mismatchResult = await authenticator.AuthenticateAsync(
            new PortalAuthRequest("CampusNet", CreateConfig(), mismatchDiscovery.EntryUri, IPAddress.Loopback, 1),
            cred,
            CancellationToken.None);
        Assert.Equal(PortalAuthOutcome.SubmitTargetMismatch, mismatchResult.Outcome);

        // 9. 控件歧义 -> 停止填表
        _scenario = "控件歧义";
        _pass = false;
        var ambiguousDiscovery = await DiscoverAsync();
        var ambiguousResult = await authenticator.AuthenticateAsync(
            new PortalAuthRequest("CampusNet", CreateConfig(), ambiguousDiscovery.EntryUri, IPAddress.Loopback, 1),
            cred,
            CancellationToken.None);
        Assert.Equal(PortalAuthOutcome.ControlAmbiguous, ambiguousResult.Outcome);

        // 10. 入口未知 -> 不启动填表
        _scenario = "入口未知";
        _pass = false;
        var unknownDiscovery = await DiscoverAsync();
        var unknownResult = await authenticator.AuthenticateAsync(
            new PortalAuthRequest("CampusNet", CreateConfig(), unknownDiscovery.EntryUri, IPAddress.Loopback, 1),
            cred,
            CancellationToken.None);
        Assert.Equal(PortalAuthOutcome.EntryOriginMismatch, unknownResult.Outcome);

        // 11. 页面尝试额外上传 -> 主请求完成，但 /unapproved 被转发器阻断
        _scenario = "页面尝试额外上传";
        _pass = false;
        var extraDiscovery = await DiscoverAsync();
        var extraResult = await authenticator.AuthenticateAsync(
            new PortalAuthRequest("CampusNet", CreateConfig(), extraDiscovery.EntryUri, IPAddress.Loopback, 1),
            cred,
            CancellationToken.None);
        Assert.Equal(PortalAuthOutcome.Submitted, extraResult.Outcome);
        Assert.False(_pass);

        // 12. 占位替换模式下脚本篡改凭据 -> PayloadTransformed
        _scenario = "凭据在页面被变换";
        _pass = false;
        var transformDiscovery = await DiscoverAsync();
        var transformResult = await authenticator.AuthenticateAsync(
            new PortalAuthRequest("CampusNet", CreateConfig(strategy: PortalFillStrategy.PlaceholderSubstitution), transformDiscovery.EntryUri, IPAddress.Loopback, 1),
            cred,
            CancellationToken.None);
        Assert.Equal(PortalAuthOutcome.PayloadTransformed, transformResult.Outcome);

        // 13. 登录无响应超时
        _scenario = "登录无响应";
        _pass = false;
        var timeoutDiscovery = await DiscoverAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var timeoutResult = await authenticator.AuthenticateAsync(
            new PortalAuthRequest("CampusNet", CreateConfig(), timeoutDiscovery.EntryUri, IPAddress.Loopback, 1),
            cred,
            cts.Token);
        Assert.True(timeoutResult.Outcome is PortalAuthOutcome.Cancelled or PortalAuthOutcome.TimedOut);

        Assert.Equal(0, _forbiddenHits);
        Assert.Equal(_submissions.Distinct().Count(), _submissions.Count);

        // 14. 配置向导控件探测（只读）
        _scenario = "首次认证";
        var inspectDiscovery = await DiscoverAsync();
        var inspection = await authenticator.InspectEntryAsync(inspectDiscovery.EntryUri!, IPAddress.Loopback, 1, allowInsecureHttp: false, CancellationToken.None);
        Assert.True(inspection.Success);
        Assert.NotEmpty(inspection.UsernameCandidates);
        Assert.NotEmpty(inspection.PasswordCandidates);
        Assert.NotEmpty(inspection.SelectCandidates);
        Assert.NotEmpty(inspection.SubmitCandidates);

        // 确认所有临时 Edge 用户数据目录已被清理。
        Assert.Empty(Directory.GetDirectories(_tempRoot));
    }

    [Theory]
    [InlineData("加载期间暂停")]
    [InlineData("转发前暂停")]
    [InlineData("转发前切网")]
    [InlineData("转发前换配置")]
    [InlineData("转发前地址改变")]
    [InlineData("热加载前已换凭据")]
    [InlineData("正常")]
    public async Task 自动认证在填表和转发前均复核许可与原出口(string scenario)
    {
        if (!OperatingSystem.IsWindows()) return;
        var config = CreateConfig(strategy: PortalFillStrategy.ScopedBrowserFill);
        var profile = new WifiProfile { Ssid = "CampusNet", CredentialSaved = true, PortalAuth = config };
        var wifi = new FakeWifiClient { CurrentSsid = profile.Ssid };
        var policy = new MonitorPolicy
        {
            ConsecutiveFailuresBeforeRecovery = 1, EnableAutoSwitch = false, EnableCurrentWifiReconnect = false
        };
        var store = new SettingsStore(Path.Combine(_tempRoot, "settings.json"));
        store.Save(new AppSettings { Policy = policy, Profiles = [profile] }.CreateSnapshot());
        var credentialChanged = false;
        var credentials = new InMemoryPortalCredentialStore();
        credentials.Save(config.CredentialId!, new(TestUser, TestPassword));
        var entry = (await DiscoverAsync()).EntryUri;
        var page = 0;
        var form = 0;
        var auth = CreateAuthenticator(beforeForward: uri =>
        {
            if (uri.AbsolutePath == "/portal")
            {
                Interlocked.Increment(ref page);
                if (scenario == "加载期间暂停") policy.PauseRecoveryUntilUtc = DateTimeOffset.UtcNow.AddHours(1);
            }
            if (uri.AbsolutePath != "/sign-in") return;
            Interlocked.Increment(ref form);
            if (scenario == "转发前暂停") policy.PauseRecoveryUntilUtc = DateTimeOffset.UtcNow.AddHours(1);
            if (scenario == "转发前切网") wifi.CurrentSsid = "other";
            if (scenario == "转发前换配置")
                wifi.ReadConnection = () => new(true, true, profile.Ssid, "Wi-Fi") { WindowsProfileName = "manual" };
            if (scenario == "转发前地址改变")
                wifi.ReadConnection = () => new(true, true, profile.Ssid, "Wi-Fi", Ipv4: "192.0.2.30");
            if (scenario == "热加载前已换凭据")
                credentialChanged = new SettingsStore(store.Path).TryUpdatePrimary(settings =>
                {
                    settings.Profiles.Single().PortalAuth!.CredentialId = Guid.NewGuid().ToString("N");
                    return true;
                }, out _);
        });
        var tester = new ScriptedTester((ssid, _) => Task.FromResult(new ConnectivityReport
        {
            CurrentSsid = ssid, Ipv4 = "127.0.0.1", WifiInterfaceIndex = 1, PortalEntryUri = entry,
            State = _pass ? NetworkState.Healthy : NetworkState.InternetIssue,
            PortalEvidence = _pass ? PortalEvidence.None : PortalEvidence.Redirect
        }));
        using var engine = new MonitoringEngine(wifi, tester, new FakeCommandRunner(), () => policy, () => [profile],
            portalAuthenticator: auth, portalCredentials: credentials,
            recoverySettings: () => store.TryLoadPrimary(out var latest) ? latest : null);
        var rounds = new List<RecoveryCompletedEventArgs>();
        engine.RecoveryCompleted += (_, result) => rounds.Add(result);
        engine.Start();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await engine.CheckNowAsync(limit.Token);
        Assert.Equal(1, page);
        Assert.Equal(scenario == "热加载前已换凭据", credentialChanged);
        Assert.Equal(scenario == "加载期间暂停" ? 0 : 1, form);
        var allowed = scenario == "正常";
        Assert.Equal(allowed ? 1 : 0, _submissions.Count);
        var round = Assert.Single(rounds);
        Assert.Equal(allowed, round.Issued);
        Assert.Equal(allowed, round.ReportSuccess);
        Assert.False(round.ReportFailure);
        var expected = scenario switch
        {
            "正常" => RecoveryOutcome.Recovered,
            "转发前切网" or "转发前换配置" or "转发前地址改变" => RecoveryOutcome.Inconclusive,
            _ => RecoveryOutcome.Suppressed
        };
        Assert.Equal(expected, round.Outcome);
        if (!allowed) Assert.Null(engine.RecoveryCooldownUntilUtc);
        Assert.Empty(Directory.GetDirectories(_tempRoot));
    }

    private async Task<PortalDiscoveryResult> DiscoverAsync()
    {
        using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });
        var result = await PortalProbe.DiscoverAsync(client, CancellationToken.None, new Uri($"http://127.0.0.1:{_server.Port}/probe"));
        if (result.EntryUri is not null && result.EntryUri.Host == "127.0.0.1")
        {
            var mapped = new UriBuilder(result.EntryUri) { Scheme = "https", Host = "portal-prototype.invalid", Port = 443 }.Uri;
            return new PortalDiscoveryResult(result.Evidence, mapped, PortalDiscoveryResult.SanitizeUri(mapped));
        }
        return result;
    }

    private async Task<(int Status, string ContentType, string Body, string? Location)> HandleRequestAsync(
        string method, string pathAndQuery, string? contentType, string body)
    {
        var uri = new Uri("http://127.0.0.1" + pathAndQuery);
        if (uri.AbsolutePath == "/probe")
        {
            if (_pass) return (200, "text/plain; charset=utf-8", "expected", null);
            _session++;
            if (_scenario == "入口未知")
                return (302, "text/plain", "", "https://unknown-prototype.invalid/portal");
            return (302, "text/plain", "", $"{FakeOrigin}/portal?s={_session}");
        }

        if (uri.AbsolutePath == "/unapproved")
        {
            _forbiddenHits++;
            return (404, "text/plain", "forbidden", null);
        }

        if (uri.AbsolutePath == "/portal")
        {
            var action = _scenario == "目标不匹配" ? "/unapproved" : "/sign-in";
            if (_scenario == "单按钮放行")
            {
                return (200, "text/html; charset=utf-8", $$"""
                    <!doctype html><meta charset="utf-8"><main>
                    <form data-submit="{{action}}"><button type="submit">同意并连接</button></form>
                    </main>
                    <script>
                    const session = new URLSearchParams(location.search).get('s');
                    document.querySelector('form').addEventListener('submit', async e => {
                        e.preventDefault();
                        const res = await fetch(e.currentTarget.dataset.submit, { method: 'POST', body: new URLSearchParams({ session, consent: '1' }) });
                        document.querySelector('main').textContent = await res.text();
                    });
                    </script>
                    """, null);
            }

            var count = _scenario == "控件歧义" ? 2 : 1;
            var userFields = string.Concat(Enumerable.Repeat("<label>学号<input autocomplete=\"username\"></label>", count));
            var jsonFlag = _scenario == "JSON 表单" ? "true" : "false";
            var transformFlag = _scenario == "凭据在页面被变换" ? "true" : "false";
            var extraFlag = _scenario == "页面尝试额外上传" ? "true" : "false";
            var staticHint = _scenario == "静态提示文案"
                ? "<p>请输入用户名或密码，忘记账号或密码或遇密码错误请联系信息中心。</p>"
                : "";
            var keepFormFlag = _scenario == "静态提示文案" ? "true" : "false";
            var htmlBody = $$"""
                <!doctype html><meta charset="utf-8"><main></main>
                <script>
                const session = new URLSearchParams(location.search).get('s');
                document.querySelector('main').innerHTML = '{{staticHint}}<form data-submit="{{action}}">{{userFields}}<label>密码<input autocomplete="current-password" type="password"></label><label>运营商<select><option value="campus">校园网</option><option value="other">其他</option></select></label><button type="submit">连接 Login</button></form><div id="msg"></div>';
                document.querySelector('form').addEventListener('submit', async e => {
                    e.preventDefault();
                    const form = e.currentTarget;
                    const payload = new URLSearchParams({
                        session,
                        username: form.querySelector('[autocomplete=username]').value,
                        password: form.querySelector('[type=password]').value,
                        provider: form.querySelector('select').value
                    });
                    if ({{transformFlag}}) payload.set('password', 'transformed-' + payload.get('password'));
                    const response = await fetch(form.dataset.submit, {{jsonFlag}}
                        ? { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(Object.fromEntries(payload)) }
                        : { method: 'POST', body: payload });
                    const text = await response.text();
                    if ({{keepFormFlag}}) document.querySelector('#msg').textContent = text;
                    else document.querySelector('main').textContent = text;
                    if ({{extraFlag}}) { try { await fetch('/unapproved', { method: 'POST', body: payload }); } catch {} }
                });
                </script>
                """;
            return (200, "text/html; charset=utf-8", htmlBody, null);
        }

        if (uri.AbsolutePath == "/sign-in" && method == "POST")
        {
            Dictionary<string, string> fields;
            if (contentType?.Contains("application/json", StringComparison.OrdinalIgnoreCase) == true)
            {
                fields = JsonSerializer.Deserialize<Dictionary<string, string>>(body) ?? [];
            }
            else
            {
                var parsed = HttpUtility.ParseQueryString(body);
                fields = parsed.AllKeys.Where(k => k is not null).ToDictionary(k => k!, k => parsed[k!] ?? "");
            }

            fields.TryGetValue("session", out var sess);
            _submissions.Add(sess);

            if (_scenario == "登录无响应")
            {
                await Task.Delay(6000);
                return (503, "text/plain; charset=utf-8", "unavailable", null);
            }

            if (_scenario == "套餐到期")
                return (200, "text/plain; charset=utf-8", "套餐到期，请先续费", null);

            if (_scenario == "登录拒绝")
                return (403, "text/plain; charset=utf-8", "rejected", null);

            if (_scenario == "单按钮放行")
            {
                if (sess == _session.ToString(CultureInfo.InvariantCulture)) _pass = true;
                return (200, "text/plain; charset=utf-8", "accepted", null);
            }

            var expectedPass = _scenario == "凭据在页面被变换" ? "transformed-" + TestPassword : TestPassword;
            var ok = fields.GetValueOrDefault("username") == TestUser
                && fields.GetValueOrDefault("password") == expectedPass
                && fields.GetValueOrDefault("provider") == "campus"
                && sess == _session.ToString(CultureInfo.InvariantCulture);

            if (!ok) return (403, "text/plain; charset=utf-8", "rejected", null);
            if (_scenario != "页面尝试额外上传") _pass = true;
            return (200, "text/plain; charset=utf-8", "accepted", null);
        }

        return (404, "text/plain", "not found", null);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        if (Directory.Exists(_tempRoot))
            Directory.Delete(_tempRoot, recursive: true);
    }

    private sealed class LoopbackPortalServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentBag<Task> _tasks = [];
        private readonly Task _acceptLoop;

        public LoopbackPortalServer()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptLoop = AcceptAsync();
        }

        public int Port { get; }
        public Func<string, string, string?, string, Task<(int Status, string ContentType, string Body, string? Location)>> Handler { get; set; }
            = (_, _, _, _) => Task.FromResult((404, "text/plain", "", (string?)null));

        private async Task AcceptAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    _tasks.Add(ServeAsync(client));
                }
            }
            catch (OperationCanceledException) { }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    using var stream = client.GetStream();
                    var headerBytes = new List<byte>(1024);
                    var single = new byte[1];
                    while (true)
                    {
                        var read = await stream.ReadAsync(single, _stop.Token);
                        if (read == 0) return;
                        headerBytes.Add(single[0]);
                        var count = headerBytes.Count;
                        if (count >= 4 && headerBytes[count - 4] == '\r' && headerBytes[count - 3] == '\n'
                            && headerBytes[count - 2] == '\r' && headerBytes[count - 1] == '\n')
                            break;
                    }

                    var headerText = Encoding.ASCII.GetString(headerBytes.ToArray());
                    var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                    if (lines.Length == 0) return;
                    var parts = lines[0].Split(' ');
                    if (parts.Length < 2) return;
                    var method = parts[0];
                    var path = parts[1];

                    var contentLength = 0;
                    string? contentType = null;
                    foreach (var line in lines.Skip(1))
                    {
                        var colon = line.IndexOf(':');
                        if (colon <= 0) continue;
                        var name = line[..colon].Trim();
                        var val = line[(colon + 1)..].Trim();
                        if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                            int.TryParse(val, out contentLength);
                        else if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                            contentType = val;
                    }

                    var bodyBytes = new byte[contentLength];
                    var offset = 0;
                    while (offset < contentLength)
                    {
                        var read = await stream.ReadAsync(bodyBytes.AsMemory(offset, contentLength - offset), _stop.Token);
                        if (read == 0) break;
                        offset += read;
                    }

                    var bodyText = Encoding.UTF8.GetString(bodyBytes, 0, offset);
                    var (status, respType, respBody, location) = await Handler(method, path, contentType, bodyText);
                    var payload = Encoding.UTF8.GetBytes(respBody);
                    var sb = new StringBuilder();
                    sb.Append($"HTTP/1.1 {status} OK\r\n");
                    sb.Append($"Content-Type: {respType}\r\n");
                    sb.Append($"Content-Length: {payload.Length}\r\n");
                    if (!string.IsNullOrEmpty(location)) sb.Append($"Location: {location}\r\n");
                    sb.Append("Connection: close\r\n\r\n");

                    var respHeader = Encoding.ASCII.GetBytes(sb.ToString());
                    await stream.WriteAsync(respHeader, _stop.Token);
                    await stream.WriteAsync(payload, _stop.Token);
                    await stream.FlushAsync(_stop.Token);
                }
                catch { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            try { await _acceptLoop; } catch { }
            try { await Task.WhenAll(_tasks); } catch { }
            _stop.Dispose();
        }
    }
}
