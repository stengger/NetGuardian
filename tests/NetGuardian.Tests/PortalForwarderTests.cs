using System.Net;
using System.Text;
using NetGuardian.Core.Models;
using NetGuardian.Core.Portal;
using Xunit;

namespace NetGuardian.Tests;

public sealed class PortalForwarderTests
{
    private static PortalAuthConfig CreateConfig(bool allowHttp = false) => new()
    {
        Enabled = true,
        Ready = true,
        CredentialId = Guid.NewGuid().ToString("N"),
        AllowInsecureHttp = allowHttp,
        AllowedOrigin = "https://portal.example.edu",
        AllowedLoginPath = "/portal",
        AllowedSubmitPath = "/sign-in",
        UsernameSelector = "#user",
        PasswordSelector = "#pass",
        SubmitSelector = "#btn"
    };

    [Fact]
    public async Task 放行同源页面并拦截跨站和非法协议请求()
    {
        var handler = new RecordingHandler((req, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html>ok</html>", Encoding.UTF8, "text/html")
        });
        using var client = new HttpClient(handler);
        var forwarder = new PortalHttpForwarder(CreateConfig(), client);

        var allowed = await forwarder.ForwardAsync(
            new PortalForwardedRequest("GET", new Uri("https://portal.example.edu/portal?s=1"), new Dictionary<string, string>(), null),
            CancellationToken.None);
        Assert.True(allowed.Allowed);
        Assert.Equal(200, allowed.StatusCode);

        var crossOrigin = await forwarder.ForwardAsync(
            new PortalForwardedRequest("GET", new Uri("https://evil.example/tracker.js"), new Dictionary<string, string>(), null),
            CancellationToken.None);
        Assert.False(crossOrigin.Allowed);

        var insecureHttp = await forwarder.ForwardAsync(
            new PortalForwardedRequest("GET", new Uri("http://portal.example.edu/portal"), new Dictionary<string, string>(), null),
            CancellationToken.None);
        Assert.False(insecureHttp.Allowed);

        var unapprovedPost = await forwarder.ForwardAsync(
            new PortalForwardedRequest("POST", new Uri("https://portal.example.edu/unapproved"), new Dictionary<string, string>(), "a=1"),
            CancellationToken.None);
        Assert.False(unapprovedPost.Allowed);
        Assert.True(forwarder.SubmitTargetBlocked);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task 表单占位符精确替换为含特殊字符和Unicode的真实凭据()
    {
        string? capturedBody = null;
        var handler = new RecordingHandler((req, body) =>
        {
            capturedBody = body;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("accepted", Encoding.UTF8, "text/plain") };
        });
        using var client = new HttpClient(handler);
        var markers = new Dictionary<string, string>
        {
            ["ng-user-111"] = "student@campus",
            ["ng-password-222"] = "p@ss&=+%中文😃"
        };
        var forwarder = new PortalHttpForwarder(CreateConfig(), client, markers);

        var response = await forwarder.ForwardAsync(
            new PortalForwardedRequest(
                "POST",
                new Uri("https://portal.example.edu/sign-in"),
                new Dictionary<string, string> { ["Content-Type"] = "application/x-www-form-urlencoded" },
                "session=99&username=ng-user-111&password=ng-password-222&provider=campus"),
            CancellationToken.None);

        Assert.True(response.Allowed);
        Assert.True(forwarder.SubmitCompleted);
        Assert.False(forwarder.PayloadTransformed);
        Assert.NotNull(capturedBody);
        Assert.DoesNotContain("ng-password-222", capturedBody, StringComparison.Ordinal);
        Assert.Contains(Uri.EscapeDataString("p@ss&=+%中文😃"), capturedBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Json占位符被页面脚本变换时立即拒绝转发()
    {
        var handler = new RecordingHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK));
        using var client = new HttpClient(handler);
        var markers = new Dictionary<string, string>
        {
            ["ng-user-111"] = "student",
            ["ng-password-222"] = "secret"
        };
        var forwarder = new PortalHttpForwarder(CreateConfig(), client, markers);

        var blocked = await forwarder.ForwardAsync(
            new PortalForwardedRequest(
                "POST",
                new Uri("https://portal.example.edu/sign-in"),
                new Dictionary<string, string> { ["Content-Type"] = "application/json" },
                "{\"username\":\"ng-user-111\",\"password\":\"transformed-ng-password-222\"}"),
            CancellationToken.None);

        Assert.False(blocked.Allowed);
        Assert.True(forwarder.PayloadTransformed);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task 拒绝二次提交并识别密码错误与套餐到期特征()
    {
        var handler = new RecordingHandler((_, _) => new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("{\"msg\":\"套餐到期，请续费\"}", Encoding.UTF8, "application/json")
        });
        using var client = new HttpClient(handler);
        var forwarder = new PortalHttpForwarder(CreateConfig(), client);

        var first = await forwarder.ForwardAsync(
            new PortalForwardedRequest("POST", new Uri("https://portal.example.edu/sign-in"), new Dictionary<string, string>(), "a=1"),
            CancellationToken.None);
        Assert.True(first.Allowed);
        Assert.Equal(PortalAuthOutcome.AccountExpired, forwarder.RejectionOutcome);

        var second = await forwarder.ForwardAsync(
            new PortalForwardedRequest("POST", new Uri("https://portal.example.edu/sign-in"), new Dictionary<string, string>(), "a=1"),
            CancellationToken.None);
        Assert.False(second.Allowed);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 授权复核等待期间撤权或取消时不得发送也不得重复占用名额(bool cancel)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var sends = 0;
        using var client = new HttpClient(new RecordingHandler((_, _) =>
        {
            Interlocked.Increment(ref sends);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        var forwarder = new PortalHttpForwarder(CreateConfig(), client)
        {
            AuthorizeSubmission = _ => { entered.TrySetResult(); return release.Task; },
            SubmissionStarted = () => Interlocked.Increment(ref attempts)
        };
        using var token = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var request = new PortalForwardedRequest("POST", new Uri("https://portal.example.edu/sign-in"),
            new Dictionary<string, string>(), "consent=1");
        var first = forwarder.ForwardAsync(request, token.Token);
        await entered.Task.WaitAsync(token.Token);
        Assert.False(forwarder.SubmitAttempted);
        Assert.False((await forwarder.ForwardAsync(request, token.Token)).Allowed);
        if (cancel) token.Cancel();
        release.SetResult(cancel);
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        else Assert.False((await first).Allowed);
        Assert.Equal(!cancel, forwarder.AuthorizationChanged);
        Assert.False((await forwarder.ForwardAsync(request, CancellationToken.None)).Allowed);
        Assert.False(forwarder.SubmitAttempted);
        Assert.False(forwarder.SubmitCompleted);
        Assert.Equal(0, attempts);
        Assert.Equal(0, sends);
    }

    [Fact]
    public async Task 并发双提交仅放行一次且提交完成时拒绝结论已发布()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sendCount = 0;
        var handler = new AsyncRecordingHandler(async (req, _, ct) =>
        {
            Interlocked.Increment(ref sendCount);
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("用户名或密码错误", Encoding.UTF8, "text/plain")
            };
        });
        using var client = new HttpClient(handler);
        var forwarder = new PortalHttpForwarder(CreateConfig(), client);

        var firstTask = forwarder.ForwardAsync(
            new PortalForwardedRequest("POST", new Uri("https://portal.example.edu/sign-in"), new Dictionary<string, string>(), "a=1"),
            CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 第一个提交尚在传输期间，第二个并发提交必须被原子门拒绝。
        var second = await forwarder.ForwardAsync(
            new PortalForwardedRequest("POST", new Uri("https://portal.example.edu/sign-in"), new Dictionary<string, string>(), "a=2"),
            CancellationToken.None);
        Assert.False(second.Allowed);
        Assert.False(forwarder.SubmitCompleted);
        Assert.Equal(1, Volatile.Read(ref sendCount));

        release.SetResult();
        var first = await firstTask;
        Assert.True(first.Allowed);
        Assert.True(forwarder.SubmitCompleted);
        Assert.Equal(PortalAuthOutcome.CredentialsRejected, forwarder.RejectionOutcome);
        Assert.Equal(1, Volatile.Read(ref sendCount));
    }

    [Fact]
    public async Task 静态提示文案不误判为密码拒绝且GBK错误响应可准确识别()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var gbk = Encoding.GetEncoding("GB18030");

        // 1. 登录页静态文案包含“请输入用户名或密码 / 忘记账号或密码”不应触发拒绝暂停。
        var staticPromptHandler = new RecordingHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html><body>请输入用户名或密码，忘记账号或密码请联系信息中心。登录成功</body></html>", Encoding.UTF8, "text/html")
        });
        using (var client = new HttpClient(staticPromptHandler))
        {
            var forwarder = new PortalHttpForwarder(CreateConfig(), client);
            var res = await forwarder.ForwardAsync(
                new PortalForwardedRequest("POST", new Uri("https://portal.example.edu/sign-in"), new Dictionary<string, string>(), "a=1"),
                CancellationToken.None);
            Assert.True(res.Allowed);
            Assert.Null(forwarder.RejectionOutcome);
        }

        // 2. 提交前页面原本存在的静态帮助文本（含“密码错误”）在提交后未新增时不误判。
        Assert.Null(PortalResponseClassifier.ClassifyText(
            "请输入用户名或密码。如遇密码错误请联系网管。登录成功",
            baselineText: "请输入用户名或密码。如遇密码错误请联系网管。"));
        Assert.Equal(PortalAuthOutcome.CredentialsRejected, PortalResponseClassifier.ClassifyText(
            "请输入用户名或密码。用户名或密码错误，请重试",
            baselineText: "请输入用户名或密码。"));

        // 3. GBK 编码响应（显式 charset=gbk 与无 charset）均能准确识别密码错误与套餐到期。
        foreach (var contentType in new[] { "text/html; charset=gbk", "text/plain" })
        {
            var gbkRejectBytes = gbk.GetBytes("认证失败：用户名或密码错误");
            var rejectHandler = new RecordingHandler((_, _) =>
            {
                var content = new ByteArrayContent(gbkRejectBytes);
                content.Headers.TryAddWithoutValidation("Content-Type", contentType);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            });
            using var client = new HttpClient(rejectHandler);
            var forwarder = new PortalHttpForwarder(CreateConfig(), client);
            var res = await forwarder.ForwardAsync(
                new PortalForwardedRequest("POST", new Uri("https://portal.example.edu/sign-in"), new Dictionary<string, string>(), "a=1"),
                CancellationToken.None);
            Assert.True(res.Allowed);
            Assert.Equal(PortalAuthOutcome.CredentialsRejected, forwarder.RejectionOutcome);
        }

        var gbkExpiredBytes = gbk.GetBytes("您的账号已欠费，请续费后使用");
        var expiredHandler = new RecordingHandler((_, _) =>
        {
            var content = new ByteArrayContent(gbkExpiredBytes);
            content.Headers.TryAddWithoutValidation("Content-Type", "text/html; charset=gb2312");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });
        using (var client = new HttpClient(expiredHandler))
        {
            var forwarder = new PortalHttpForwarder(CreateConfig(), client);
            var res = await forwarder.ForwardAsync(
                new PortalForwardedRequest("POST", new Uri("https://portal.example.edu/sign-in"), new Dictionary<string, string>(), "a=1"),
                CancellationToken.None);
            Assert.True(res.Allowed);
            Assert.Equal(PortalAuthOutcome.AccountExpired, forwarder.RejectionOutcome);
        }
    }

    [Fact]
    public async Task 门户向导在已联网或复测切换出口时不得标记为就绪()
    {
        var policy = new MonitorPolicy();
        var creds = new InMemoryPortalCredentialStore();
        var config = CreateConfig();
        config.Ready = false;
        var credential = new PortalCredential("student", "secret");

        // 场景 1：已可直接联网 -> 不得跳过实际提交并标记就绪。
        var wifiOnline = new VerificationWifiStub("CampusNet", "WLAN");
        var testerOnline = new VerificationTesterStub([new ConnectivityReport { State = NetworkState.Healthy, CurrentSsid = "CampusNet" }]);
        var authCalls = 0;
        var authStub = new VerificationAuthStub(() =>
        {
            authCalls++;
            return new PortalAuthResult(PortalAuthOutcome.Submitted, "ok");
        });
        var onlineResult = await PortalAuthVerification.VerifyAsync(
            wifiOnline, testerOnline, authStub, creds, policy, "CampusNet", config, credential, null, CancellationToken.None);
        Assert.False(onlineResult.Verified);
        Assert.Equal(PortalVerificationStatus.AlreadyOnlineNotVerified, onlineResult.Status);
        Assert.Equal(0, authCalls);
        Assert.Null(config.LastAuthenticatedAt);

        // 场景 2：真实提交后公网通了但无线出口已切换到另一 SSID -> 拒绝就绪。
        var wifiSwitched = new VerificationWifiStub("CampusNet", "WLAN");
        var testerSwitched = new VerificationTesterStub([
            new ConnectivityReport
            {
                State = NetworkState.InternetIssue,
                CurrentSsid = "CampusNet",
                Ipv4 = "10.0.0.2",
                WifiInterfaceIndex = 5,
                PortalEvidence = PortalEvidence.Redirect,
                PortalEntryUri = new Uri("https://portal.example.edu/portal")
            },
            new ConnectivityReport { State = NetworkState.Healthy, CurrentSsid = "CampusNet" }
        ]);
        var authSwitch = new VerificationAuthStub(() =>
        {
            wifiSwitched.CurrentSsid = "OtherHotspot";
            return new PortalAuthResult(PortalAuthOutcome.Submitted, "ok");
        });
        var switchedResult = await PortalAuthVerification.VerifyAsync(
            wifiSwitched, testerSwitched, authSwitch, creds, policy, "CampusNet", config, credential, null, CancellationToken.None);
        Assert.False(switchedResult.Verified);
        Assert.Equal(PortalVerificationStatus.RouteChanged, switchedResult.Status);

        // 场景 3：真实提交且同 SSID 同网卡公网复测通过 -> 允许标记就绪。
        var wifiOk = new VerificationWifiStub("CampusNet", "WLAN");
        var testerOk = new VerificationTesterStub([
            new ConnectivityReport
            {
                State = NetworkState.InternetIssue,
                CurrentSsid = "CampusNet",
                Ipv4 = "10.0.0.2",
                WifiInterfaceIndex = 5,
                PortalEvidence = PortalEvidence.Redirect,
                PortalEntryUri = new Uri("https://portal.example.edu/portal")
            },
            new ConnectivityReport { State = NetworkState.Healthy, CurrentSsid = "CampusNet" }
        ]);
        var authOk = new VerificationAuthStub(() => new PortalAuthResult(PortalAuthOutcome.Submitted, "ok"));
        var okResult = await PortalAuthVerification.VerifyAsync(
            wifiOk, testerOk, authOk, creds, policy, "CampusNet", config, credential, null, CancellationToken.None);
        Assert.True(okResult.Verified);
        Assert.Equal(PortalVerificationStatus.Verified, okResult.Status);
        Assert.NotNull(config.LastAuthenticatedAt);
    }

    private sealed class AsyncRecordingHandler(Func<HttpRequestMessage, string?, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return await responder(request, body, cancellationToken);
        }
    }

    private sealed class VerificationWifiStub(string ssid, string adapterName) : NetGuardian.Core.Wifi.IWifiClient
    {
        public string? CurrentSsid { get; set; } = ssid;
        public string AdapterName { get; set; } = adapterName;
        public string? LastConnectionFailure => null;
        public string? LastAdapterEnableFailure => null;
        public Task<NetGuardian.Core.Wifi.WifiConnectionInfo> GetConnectionInfoAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new NetGuardian.Core.Wifi.WifiConnectionInfo(true, CurrentSsid is not null, CurrentSsid, AdapterName, 80));
        public Task<NetGuardian.Core.Wifi.WifiAdapterDiagnostics> GetAdapterDiagnosticsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new NetGuardian.Core.Wifi.WifiAdapterDiagnostics(AdapterName, true, true, true, true, "connected", ""));
        public Task<string?> GetCurrentSsidAsync(CancellationToken cancellationToken = default) => Task.FromResult(CurrentSsid);
        public Task<IReadOnlyList<WifiNetwork>> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<WifiNetwork>>([]);
        public Task<bool> ConnectAsync(string s, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> ConnectProfileAsync(string profileName, string s, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> DisconnectAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<IReadOnlyList<string>> GetProfileNamesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<bool> TryEnableWifiAdapterAsync(string? a = null, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<string?> GetSavedPasswordAsync(string s, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<NetGuardian.Core.Wifi.WifiSavedProfileHandle?> SaveTemporaryProfileAsync(string profileName, string s, string? p, string a, Guid? preferredInterfaceGuid = null, CancellationToken cancellationToken = default) => Task.FromResult<NetGuardian.Core.Wifi.WifiSavedProfileHandle?>(new(preferredInterfaceGuid ?? Guid.Empty, profileName, s, CreatedNew: true));
        public Task<NetGuardian.Core.Wifi.WifiSavedProfileHandle?> SaveFinalProfileAsync(string profileName, string s, string? p, string a, bool automatic, bool allowOverwrite, Guid? preferredInterfaceGuid = null, CancellationToken cancellationToken = default) => Task.FromResult<NetGuardian.Core.Wifi.WifiSavedProfileHandle?>(new(preferredInterfaceGuid ?? Guid.Empty, profileName, s, CreatedNew: !allowOverwrite));
        public Task<NetGuardian.Core.Wifi.WifiProfileDeleteResult> DeleteExactProfileAsync(NetGuardian.Core.Wifi.WifiSavedProfileHandle handle, CancellationToken cancellationToken = default) => Task.FromResult(new NetGuardian.Core.Wifi.WifiProfileDeleteResult(true));
    }

    private sealed class VerificationTesterStub(IEnumerable<ConnectivityReport> reports) : NetGuardian.Core.Connectivity.IConnectivityTester
    {
        private readonly Queue<ConnectivityReport> _reports = new(reports);
        public Task<ConnectivityReport> RunFullCheckAsync(MonitorPolicy policy, string? currentSsid, NetGuardian.Core.Wifi.WifiAdapterDiagnostics? wifiDiagnostics = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(_reports.Dequeue());
        public Task<ConnectivityReport> RunLightweightCheckAsync(MonitorPolicy policy, CancellationToken cancellationToken = default) =>
            Task.FromResult(_reports.Dequeue());
    }

    private sealed class VerificationAuthStub(Func<PortalAuthResult> onAuth) : IPortalAuthenticator
    {
        public Task<PortalAuthResult> AuthenticateAsync(PortalAuthRequest request, PortalCredential? credential, CancellationToken cancellationToken) =>
            Task.FromResult(onAuth());
        public Task<PortalInspectionResult> InspectEntryAsync(Uri entryUri, IPAddress? wifiAddress, int? interfaceIndex, bool allowInsecureHttp, CancellationToken cancellationToken) =>
            Task.FromResult(new PortalInspectionResult(false, "", null, null, null, null, true, [], [], [], []));
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<Uri?> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri);
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return responder(request, body);
        }
    }
}
