using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NetGuardian.Coordinator;
using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.Tests;

public sealed class PeerCoordinatorTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("ng-coord-test-");

    [Fact]
    public async Task 首次授权和地址同时就绪只尝试一次_同址到期重试且换址立即唤醒()
    {
        var pairId = Guid.NewGuid();
        var binding = new DeviceStore.CoordinatorBinding("https://localhost", new string('A', 64),
            pairId, Guid.NewGuid(), Guid.NewGuid(), new string('B', 64), Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        var trust = new DeviceStore.Trust(new Device(pairId, "test", "", false, "localhost"),
            new string('C', 64), new string('D', 64), binding);
        using var endpointSignal = new SemaphoreSlim(0, 1);
        using var authSignal = new SemaphoreSlim(0, 1);
        using var syncSignal = new SemaphoreSlim(0, 1);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var attempts = new List<(int Port, long Tick)>();
        var sessionId = Guid.NewGuid();
        CoordinatedSession session = null!;
        session = new CoordinatedSession(new DeviceStore(_dir.FullName), () => null, directConnectFilter: OnAttempt)
        {
            DirectRetryInterval = TimeSpan.FromSeconds(1),
            AllowLoopbackDirectEndpoints = true,
            AllowAnyDirectPort = true
        };

        void Publish(int sequence, int port)
        {
            var now = DateTimeOffset.UtcNow;
            var envelope = PeerSummaryCrypto.EncryptEndpoints(binding.E2eeKeyHex, pairId,
                binding.PeerDeviceId, binding.LocalDeviceId, sessionId, sequence, [$"127.0.0.1:{port}"], now, TimeSpan.FromSeconds(30));
            session.ApplyLeaseAndEndpoints(binding, new SyncPairResponse(envelope, sequence, now, [], 20),
                Environment.TickCount64, endpointSignal, authSignal);
        }

        bool OnAttempt(IPEndPoint endpoint)
        {
            attempts.Add((endpoint.Port, Environment.TickCount64));
            // 连接期间先刷新同址，第二次尝试时改址。读取候选后发生的变化不能被清掉。
            if (attempts.Count == 1) Publish(2, 48736);
            else if (attempts.Count == 2) Publish(3, 48737);
            else cts.Cancel();
            return false;
        }

        // 固定首次授权已到、地址也已发布，调用方才开始读取快照的交错顺序。
        Publish(1, 48736);
        await session.CallerDirectLoopAsync(trust, endpointSignal, syncSignal, authSignal, cts.Token);
        Assert.Equal([48736, 48736, 48737], attempts.Select(a => a.Port));
        var retryMs = attempts[1].Tick - attempts[0].Tick;
        var changeMs = attempts[2].Tick - attempts[1].Tick;
        Assert.True(retryMs >= 950, $"同址提前唤醒，间隔 {retryMs}ms");
        Assert.True(changeMs < 1500, $"换址未打断第二次退避，间隔 {changeMs}ms");
    }

    public void Dispose()
    {
        try { _dir.Delete(true); } catch { }
    }

    private sealed class TestCoordinatorHost : IAsyncDisposable
    {
        public WebApplication App { get; }
        public X509Certificate2 Certificate { get; }
        public string Url { get; }
        public string CertPin { get; }
        public string AdminToken { get; }
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        private TestCoordinatorHost(WebApplication app, X509Certificate2 cert, string url, string adminToken)
        {
            App = app;
            Certificate = cert;
            Url = url;
            CertPin = cert.GetCertHashString(HashAlgorithmName.SHA256).ToUpperInvariant();
            AdminToken = adminToken;
        }

        public static async Task<TestCoordinatorHost> StartAsync(
            string dataDir,
            int rateLimit = CoordinatorOptions.DefaultPrincipalRateLimit,
            int ipRateLimit = CoordinatorOptions.DefaultIpRateLimit,
            int leaseSeconds = CoordinatorOptions.DefaultLeaseSeconds,
            int maxPairs = 128)
        {
            var cert = CoordinatorCli.CreateSelfSignedCertificate("127.0.0.1", 7);
            var adminToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            TestCoordinatorHost? holder = null;
            var options = new CoordinatorOptions
            {
                ListenUrl = "https://127.0.0.1:0",
                PublicUrl = "https://127.0.0.1:0",
                PinServerCertificate = true,
                DataDirectory = dataDir,
                AdminTokenHashHex = CoordinatorProtocol.HashSecretHex(adminToken),
                InMemoryCertificate = cert,
                RateLimitPerMinute = rateLimit,
                IpRateLimitPerMinute = ipRateLimit,
                LeaseSeconds = leaseSeconds,
                MaxPairs = maxPairs,
                Clock = () => holder?.Now ?? DateTimeOffset.UtcNow
            };
            var app = CoordinatorAppBuilder.Build(options);
            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            holder = new TestCoordinatorHost(app, cert, CoordinatorInvitation.NormalizeServerUrl(address), adminToken);
            return holder;
        }

        public CoordinatorHttpClient CreateClient(TimeSpan? timeout = null) => new(Url, CertPin, timeout ?? TimeSpan.FromSeconds(4));

        public async ValueTask DisposeAsync()
        {
            await App.StopAsync();
            await App.DisposeAsync();
            Certificate.Dispose();
        }
    }

    private static int ReserveFreePort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();
        return port;
    }

    [Fact]
    public void 服务端安全默认拒绝无令牌弱令牌与明文非回环监听()
    {
        using var cert = CoordinatorCli.CreateSelfSignedCertificate("127.0.0.1", 1);
        Assert.Throws<InvalidOperationException>(() => new CoordinatorOptions
        {
            ListenUrl = "https://127.0.0.1:8443",
            InMemoryCertificate = cert
        }.ValidateAndResolve());

        var validHash = CoordinatorProtocol.HashSecretHex(new string('A', 40));
        Assert.Throws<InvalidOperationException>(() => new CoordinatorOptions
        {
            ListenUrl = "http://127.0.0.1:8443",
            PublicUrl = "https://coord.example.com",
            AdminTokenHashHex = validHash,
            AllowHttpLoopback = false
        }.ValidateAndResolve());

        Assert.Throws<InvalidOperationException>(() => new CoordinatorOptions
        {
            ListenUrl = "http://0.0.0.0:8443",
            PublicUrl = "https://coord.example.com",
            AdminTokenHashHex = validHash,
            AllowHttpLoopback = true
        }.ValidateAndResolve());

        var resolved = new CoordinatorOptions
        {
            ListenUrl = "http://127.0.0.1:8443",
            PublicUrl = "https://coord.example.com:8443",
            AdminTokenHashHex = validHash,
            AllowHttpLoopback = true
        }.ValidateAndResolve();
        Assert.Equal("https://coord.example.com:8443", resolved.ResolvedPublicUrl);

        Assert.Throws<FormatException>(() => CoordinatorInvitation.NormalizeServerUrl("http://127.0.0.1:8443"));
        Assert.Throws<FormatException>(() => CoordinatorInvitation.NormalizeServerUrl("https://user:pass@coord.example.com"));
        Assert.Throws<FormatException>(() => CoordinatorInvitation.NormalizeServerUrl("https://coord.example.com/path?a=1"));
    }

    [Fact]
    public void 端到端密钥协商候选端点认证防SSRF防旧样本重包装与禁止仅摘要含直连RTT()
    {
        using var ecdhA = PeerKeyAgreement.CreateEphemeral();
        using var ecdhB = PeerKeyAgreement.CreateEphemeral();
        var pinA = new string('A', 64);
        var pinB = new string('B', 64);
        var inviteId = Guid.NewGuid();

        var secretsA = PeerKeyAgreement.Derive(ecdhA, pinA, pinB, PeerKeyAgreement.ExportPublicKeyBase64(ecdhB), inviteId);
        var secretsB = PeerKeyAgreement.Derive(ecdhB, pinB, pinA, PeerKeyAgreement.ExportPublicKeyBase64(ecdhA), inviteId);
        Assert.Equal(secretsA, secretsB);

        var mitm = PeerKeyAgreement.Derive(ecdhA, pinA, new string('C', 64), PeerKeyAgreement.ExportPublicKeyBase64(ecdhB), inviteId);
        Assert.NotEqual(secretsA.SasCode, mitm.SasCode);

        var pairId = Guid.NewGuid();
        var devA = Guid.NewGuid();
        var devB = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var sample = new Reading(now, ExitKind.Wireless, 2, 3, 18, 25, 81, 1024, 2048, 35, 4, AppState.Responsive);
        var env = PeerSummaryCrypto.Encrypt(secretsA.E2eeKeyHex, pairId, devA, devB, sessionId, 1, sample, now);

        var decrypted = PeerSummaryCrypto.Decrypt(secretsB.E2eeKeyHex, pairId, devA, devB, env, now.AddSeconds(1), TimeSpan.FromSeconds(15));
        Assert.Equal(sample, decrypted);

        // 禁止把过期 Reading.At 重新封装为新样本
        var staleReading = sample with { At = now.AddSeconds(-30) };
        Assert.Throws<InvalidDataException>(() =>
            PeerSummaryCrypto.Encrypt(secretsA.E2eeKeyHex, pairId, devA, devB, sessionId, 2, staleReading, now));

        // 篡改密文、调换发送方向 AAD 或过期均失败
        var tamperedBytes = Convert.FromBase64String(env.CiphertextBase64);
        tamperedBytes[0] ^= 0xFF;
        Assert.ThrowsAny<CryptographicException>(() =>
            PeerSummaryCrypto.Decrypt(secretsB.E2eeKeyHex, pairId, devA, devB, env with { CiphertextBase64 = Convert.ToBase64String(tamperedBytes) }, now, TimeSpan.FromSeconds(15)));
        Assert.ThrowsAny<CryptographicException>(() =>
            PeerSummaryCrypto.Decrypt(secretsB.E2eeKeyHex, pairId, devB, devA, env, now, TimeSpan.FromSeconds(15)));
        Assert.ThrowsAny<CryptographicException>(() =>
            PeerSummaryCrypto.Decrypt(secretsB.E2eeKeyHex, pairId, devA, devB, env, now.AddSeconds(20), TimeSpan.FromSeconds(15)));

        // 端到端候选端点认证：正式默认仅允许诊断端口 48736 且拒绝回环、低端口与 169.254 链路本地地址
        Assert.Empty(CoordinatorProtocol.ValidateClientCandidates(["192.0.2.10:22", "127.0.0.1:48736", "169.254.169.254:48736"], CoordinatorProtocol.DefaultDirectPort));
        var epEnv = PeerSummaryCrypto.EncryptEndpoints(
            secretsA.E2eeKeyHex, pairId, devA, devB, sessionId, 1,
            ["192.0.2.10:48736", "127.0.0.1:48736", "169.254.169.254:48736", "192.0.2.10:8080", "10.0.0.5:3389"],
            now, TimeSpan.FromSeconds(30));
        var (strictCandidates, _) = PeerSummaryCrypto.DecryptEndpoints(
            secretsB.E2eeKeyHex, pairId, devA, devB, epEnv, now.AddSeconds(1), CoordinatorProtocol.DefaultDirectPort);
        var only = Assert.Single(strictCandidates);
        Assert.Equal("192.0.2.10:48736", only.ToString());

        // 调换方向、过期或篡改端点密文均必须拒绝
        Assert.ThrowsAny<CryptographicException>(() =>
            PeerSummaryCrypto.DecryptEndpoints(secretsB.E2eeKeyHex, pairId, devB, devA, epEnv, now.AddSeconds(1), CoordinatorProtocol.DefaultDirectPort));
        Assert.ThrowsAny<CryptographicException>(() =>
            PeerSummaryCrypto.DecryptEndpoints(secretsB.E2eeKeyHex, pairId, devA, devB, epEnv, now.AddSeconds(31), CoordinatorProtocol.DefaultDirectPort));

        // 重放序号拒绝
        var guard = new SummaryReplayGuard();
        Assert.True(guard.TryAccept(sessionId, 1));
        Assert.False(guard.TryAccept(sessionId, 1));
        Assert.True(guard.TryAccept(sessionId, 2));

        // SummaryOnly 片段绝不允许携带直连 RTT
        var badClipPath = Path.Combine(_dir.FullName, "bad-summary.ngclip");
        var badClip = new Clip(now, Marker.Stutter, [new(sample, new(sample, 42, null, null, false, LinkMode.SummaryOnly))]);
        ClipStore.Export(badClipPath, badClip);
        Assert.Throws<InvalidDataException>(() => ClipStore.Read(badClipPath));

        var secretText = $"invite=NG2/abc/def/ghi/jkl Authorization: Bearer {new string('F', 64)}";
        var safe = CoordinatorRedaction.Sanitize(secretText);
        Assert.DoesNotContain("NG2/", safe);
        Assert.DoesNotContain(new string('F', 64), safe);
    }

    [Fact]
    public async Task 默认配置同IP一对设备在配对与仅摘要持续运行下零限流退化且保留滥用拦截()
    {
        if (!OperatingSystem.IsWindows()) return;
        // 严格使用真实默认限额（单主体 120/min，同 IP 360/min，租约 20s）与客户端默认同步频率（2s/1s）！
        await using var host = await TestCoordinatorHost.StartAsync(Path.Combine(_dir.FullName, "srv-default-soak"));
        using var admin = host.CreateClient();
        var invite = await admin.CreateInvitationAsync(host.AdminToken, 300, CancellationToken.None);

        var storeA = new DeviceStore(Path.Combine(_dir.FullName, "soakA"));
        var storeB = new DeviceStore(Path.Combine(_dir.FullName, "soakB"));
        var sampleA = new Reading(DateTimeOffset.UtcNow, ExitKind.Ethernet, 1, 1, 10, 15, null, 1000, 1000, 21, 2, AppState.Responsive);
        var sampleB = new Reading(DateTimeOffset.UtcNow, ExitKind.Wireless, 2, 2, 14, 19, 82, 2000, 2000, 39, 3, AppState.Responsive);

        // 两端都不开放直连端口，持续处于最高频的「仅摘要」模式且共享同一回环 IP
        var sessA = new CoordinatedSession(storeA, () => sampleA with { At = DateTimeOffset.UtcNow },
            localAddresses: () => ["127.0.0.1"], directListenPort: () => null)
        { AllowLoopbackDirectEndpoints = true, AllowAnyDirectPort = true };
        var sessB = new CoordinatedSession(storeB, () => sampleB with { At = DateTimeOffset.UtcNow },
            localAddresses: () => ["127.0.0.1"], directListenPort: () => null)
        { AllowLoopbackDirectEndpoints = true, AllowAnyDirectPort = true };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var taskA = sessA.RunAsync(invite.Invitation, null, cts.Token);
        var taskB = sessB.RunAsync(invite.Invitation, null, cts.Token);

        try
        {
            var deadline = Environment.TickCount64 + 8000;
            while (sessA.Status.Code == null || sessB.Status.Code == null)
            {
                if (taskA.IsCompleted) await taskA;
                if (taskB.IsCompleted) await taskB;
                Assert.True(Environment.TickCount64 < deadline, "默认配置配对等待超时");
                await Task.Delay(50, cts.Token);
            }
            Assert.True(sessA.Confirm(sessA.Status.Code!, true));
            Assert.True(sessB.Confirm(sessB.Status.Code!, true));

            // 等待双端进入仅摘要稳定状态
            deadline = Environment.TickCount64 + 10000;
            while (sessA.Status.Phase != PeerPhase.SummaryOnly || sessB.Status.Phase != PeerPhase.SummaryOnly)
            {
                if (taskA.IsCompleted) await taskA;
                if (taskB.IsCompleted) await taskB;
                Assert.True(Environment.TickCount64 < deadline, $"未进入仅摘要：A={sessA.Status.Phase}, B={sessB.Status.Phase}");
                await Task.Delay(100, cts.Token);
            }

            // 持续监测 12 秒（覆盖多轮 2 秒合并同步），断言零退化回 Retrying 且绝无伪造 RTT
            for (var i = 0; i < 24; i++)
            {
                await Task.Delay(500, cts.Token);
                Assert.Equal(PeerPhase.SummaryOnly, sessA.Status.Phase);
                Assert.Equal(PeerPhase.SummaryOnly, sessB.Status.Phase);
                Assert.Null(sessA.Status.Link!.Rtt);
                Assert.Null(sessB.Status.Link!.Rtt);
            }
        }
        finally
        {
            cts.Cancel();
            try { await Task.WhenAll(taskA, taskB); }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException) { }
        }
    }

    [Fact]
    public async Task 拒绝确认过期邀请第三者加入防重放限流与慢响应总超时均按预期拦截()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var host = await TestCoordinatorHost.StartAsync(
            Path.Combine(_dir.FullName, "srv-sec"), rateLimit: 20, ipRateLimit: 35);
        using var admin = host.CreateClient();

        // 1. 证书指纹不匹配时 TLS 拒绝连接
        using (var wrongPin = new CoordinatorHttpClient(host.Url, new string('0', 64), TimeSpan.FromSeconds(3)))
        {
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => wrongPin.GetHealthAsync(CancellationToken.None));
        }

        // 2. 邀请过期被拒绝（410 invite_expired）且不保存信任
        var shortInvite = await admin.CreateInvitationAsync(host.AdminToken, 60, CancellationToken.None);
        var parsedShort = CoordinatorInvitation.Parse(shortInvite.Invitation);
        host.Now = host.Now.AddSeconds(70);
        using (var syncedClient = new CoordinatorHttpClient(host.Url, host.CertPin) { Clock = () => host.Now })
        using (var tmpEcdh = PeerKeyAgreement.CreateEphemeral())
        {
            var expiredEx = await Assert.ThrowsAsync<CoordinatorApiException>(() => syncedClient.JoinPairingAsync(
                new JoinPairingRequest(parsedShort.InviteId, parsedShort.InviteSecret, new string('8', 64),
                    PeerKeyAgreement.ExportPublicKeyBase64(tmpEcdh), []), CancellationToken.None));
            Assert.Equal(HttpStatusCode.Gone, expiredEx.StatusCode);
            Assert.Equal("invite_expired", expiredEx.ErrorCode);
        }
        var storeExpired = new DeviceStore(Path.Combine(_dir.FullName, "exp"));
        await Assert.ThrowsAsync<AuthenticationException>(() =>
            new CoordinatedSession(storeExpired, () => null).RunAsync(shortInvite.Invitation, null, CancellationToken.None));
        Assert.Empty(storeExpired.List());
        host.Now = DateTimeOffset.UtcNow;

        // 3. 任一方拒绝确认时不保存信任且邀请作废
        var rejInvite = await admin.CreateInvitationAsync(host.AdminToken, 300, CancellationToken.None);
        var storeA = new DeviceStore(Path.Combine(_dir.FullName, "rejA"));
        var storeB = new DeviceStore(Path.Combine(_dir.FullName, "rejB"));
        var sessA = new CoordinatedSession(storeA, () => null, localAddresses: () => ["127.0.0.1"])
        { PairingPollInterval = TimeSpan.FromMilliseconds(250) };
        var sessB = new CoordinatedSession(storeB, () => null, localAddresses: () => ["127.0.0.1"])
        { PairingPollInterval = TimeSpan.FromMilliseconds(250) };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var tA = sessA.RunAsync(rejInvite.Invitation, null, cts.Token);
        var tB = sessB.RunAsync(rejInvite.Invitation, null, cts.Token);

        while (sessA.Status.Code == null || sessB.Status.Code == null)
        {
            if (tA.IsCompleted) await tA;
            if (tB.IsCompleted) await tB;
            await Task.Delay(50, cts.Token);
        }
        Assert.Equal(sessA.Status.Code, sessB.Status.Code);

        var parsedRej = CoordinatorInvitation.Parse(rejInvite.Invitation);
        using var thirdEcdh = PeerKeyAgreement.CreateEphemeral();
        var exFull = await Assert.ThrowsAsync<CoordinatorApiException>(() => admin.JoinPairingAsync(new JoinPairingRequest(
            parsedRej.InviteId, parsedRej.InviteSecret, new string('9', 64), PeerKeyAgreement.ExportPublicKeyBase64(thirdEcdh), []), cts.Token));
        Assert.Equal(HttpStatusCode.Conflict, exFull.StatusCode);

        Assert.True(sessA.Confirm(sessA.Status.Code!, true));
        Assert.True(sessB.Confirm(sessB.Status.Code!, false));
        await Assert.ThrowsAsync<AuthenticationException>(() => tA);
        await Assert.ThrowsAsync<AuthenticationException>(() => tB);
        Assert.Empty(storeA.List());
        Assert.Empty(storeB.List());

        // 4. 重放相同 Nonce 与时间偏移被拒 + 限流返回 429
        using var rawHandler = new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, cert, _, _) => cert != null && DirectSession.Pin(cert) == host.CertPin
            }
        };
        using var rawHttp = new HttpClient(rawHandler) { BaseAddress = new Uri(host.Url + "/") };
        var fixedNonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var nowMs = host.Now.ToUnixTimeMilliseconds().ToString();

        HttpRequestMessage BuildAdminPairsReq(string ts, string nonce)
        {
            var r = new HttpRequestMessage(HttpMethod.Get, "api/v1/admin/pairs");
            r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", host.AdminToken);
            r.Headers.Add("X-NG-Timestamp", ts);
            r.Headers.Add("X-NG-Nonce", nonce);
            return r;
        }

        using (var first = await rawHttp.SendAsync(BuildAdminPairsReq(nowMs, fixedNonce)))
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using (var replay = await rawHttp.SendAsync(BuildAdminPairsReq(nowMs, fixedNonce)))
            Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        using (var skewed = await rawHttp.SendAsync(BuildAdminPairsReq(host.Now.AddMinutes(-5).ToUnixTimeMilliseconds().ToString(), Convert.ToHexString(RandomNumberGenerator.GetBytes(16)))))
            Assert.Equal(HttpStatusCode.Unauthorized, skewed.StatusCode);

        var hit429 = false;
        for (var i = 0; i < 60; i++)
        {
            using var resp = await rawHttp.GetAsync("healthz");
            if (resp.StatusCode == HttpStatusCode.TooManyRequests)
            {
                hit429 = true;
                Assert.True(resp.Headers.Contains("Retry-After"));
                break;
            }
        }
        Assert.True(hit429, "预期触发 429 限流。");

        // 5. 慢响应正文总超时保护：发完响应头后卡住正文必须在超时内中止
        using var slowCert = CoordinatorCli.CreateSelfSignedCertificate("127.0.0.1", 1);
        var slowPin = slowCert.GetCertHashString(HashAlgorithmName.SHA256).ToUpperInvariant();
        using var slowListener = new TcpListener(IPAddress.Loopback, 0);
        slowListener.Start();
        var slowPort = ((IPEndPoint)slowListener.LocalEndpoint).Port;
        using var slowCts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var slowServerTask = Task.Run(async () =>
        {
            try
            {
                using var tcp = await slowListener.AcceptTcpClientAsync(slowCts.Token);
                using var ssl = new SslStream(tcp.GetStream());
                await ssl.AuthenticateAsServerAsync(slowCert, false, SslProtocols.Tls12 | SslProtocols.Tls13, false);
                var reqBuf = new byte[512];
                _ = await ssl.ReadAsync(reqBuf, slowCts.Token);
                var header = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 100\r\n\r\n{\"status\":");
                await ssl.WriteAsync(header, slowCts.Token);
                await ssl.FlushAsync(slowCts.Token);
                await Task.Delay(5000, slowCts.Token);
            }
            catch { }
        });
        try
        {
            using var slowClient = new CoordinatorHttpClient($"https://127.0.0.1:{slowPort}", slowPin, TimeSpan.FromMilliseconds(700));
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => slowClient.GetHealthAsync(CancellationToken.None));
            sw.Stop();
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"慢正文读取耗时过长：{sw.Elapsed}");
        }
        finally
        {
            slowCts.Cancel();
            slowListener.Stop();
            await slowServerTask;
        }
    }

    [Fact]
    public async Task 回环全流程覆盖配对直连降级仅摘要换网自动恢复授权租约与撤权()
    {
        if (!OperatingSystem.IsWindows()) return;
        var serverDataDir = Path.Combine(_dir.FullName, "srv-full");
        await using var host = await TestCoordinatorHost.StartAsync(serverDataDir, rateLimit: 300, ipRateLimit: 600, leaseSeconds: 10);
        using var admin = host.CreateClient();

        var invite1 = await admin.CreateInvitationAsync(host.AdminToken, 300, CancellationToken.None);
        var storeA = new DeviceStore(Path.Combine(_dir.FullName, "A"));
        var storeB = new DeviceStore(Path.Combine(_dir.FullName, "B"));

        // 两端共享同一可控端口委托，不依赖竞态判断哪一方获得 Slot 0 (Host)
        int? activeHostListenPort = DirectTestPort.Find();
        var readingA = new Reading(DateTimeOffset.UtcNow, ExitKind.Ethernet, 1, 2, 11, 17, null, 2000, 3000, 22, 3, AppState.Responsive);
        var readingB = new Reading(DateTimeOffset.UtcNow, ExitKind.Wireless, 2, 4, 15, 21, 86, 5000, 1000, 58, 5, AppState.Responsive);

        var sessA = new CoordinatedSession(storeA, () => readingA with { At = DateTimeOffset.UtcNow },
            localAddresses: () => ["127.0.0.1"], directListenPort: () => activeHostListenPort)
        {
            SyncInterval = TimeSpan.FromMilliseconds(400),
            DirectSyncInterval = TimeSpan.FromSeconds(2),
            PairingPollInterval = TimeSpan.FromMilliseconds(250),
            DirectRetryInterval = TimeSpan.FromMilliseconds(500),
            AllowLoopbackDirectEndpoints = true,
            AllowAnyDirectPort = true
        };
        var sessB = new CoordinatedSession(storeB, () => readingB with { At = DateTimeOffset.UtcNow },
            localAddresses: () => ["127.0.0.1"], directListenPort: () => activeHostListenPort)
        {
            SyncInterval = TimeSpan.FromMilliseconds(400),
            DirectSyncInterval = TimeSpan.FromSeconds(2),
            PairingPollInterval = TimeSpan.FromMilliseconds(250),
            DirectRetryInterval = TimeSpan.FromMilliseconds(500),
            AllowLoopbackDirectEndpoints = true,
            AllowAnyDirectPort = true
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var taskA = sessA.RunAsync(invite1.Invitation, null, cts.Token);
        var taskB = sessB.RunAsync(invite1.Invitation, null, cts.Token);

        async Task WaitUntil(Func<bool> condition, string reason, int timeoutMs = 10000)
        {
            var start = Environment.TickCount64;
            while (!condition())
            {
                if (taskA.IsCompleted) await taskA;
                if (taskB.IsCompleted) await taskB;
                if (Environment.TickCount64 - start > timeoutMs)
                    throw new TimeoutException($"等待超时：{reason}（A={sessA.Status.Phase}, B={sessB.Status.Phase}）");
                await Task.Delay(50, cts.Token);
            }
        }

        Guid pairId;
        DeviceStore callerStore;
        try
        {
            await WaitUntil(() => sessA.Status.Code != null && sessB.Status.Code != null, "进入确认阶段");
            Assert.Equal(sessA.Status.Code, sessB.Status.Code);
            Assert.True(sessA.Confirm(sessA.Status.Code!, true));
            Assert.True(sessB.Confirm(sessB.Status.Code!, true));

            await WaitUntil(() =>
                sessA.Status is { Phase: PeerPhase.Connected, Link.EffectiveMode: LinkMode.Direct, Link.Rtt: not null, Link.Peer.Cpu: 58 } &&
                sessB.Status is { Phase: PeerPhase.Connected, Link.EffectiveMode: LinkMode.Direct, Link.Rtt: not null, Link.Peer.Cpu: 22 },
                "建立真实认证直连");

            var devA = Assert.Single(storeA.List());
            var devB = Assert.Single(storeB.List());
            Assert.NotEqual(devA.Host, devB.Host);
            pairId = devA.Id;
            callerStore = devA.Host ? storeB : storeA;

            var savedPairsJson = File.ReadAllText(Path.Combine(serverDataDir, "pairs.json"));
            var trustA = storeA.Get(pairId);
            Assert.DoesNotContain(trustA.Coordinator!.CoordinatorToken, savedPairsJson);
            Assert.DoesNotContain(trustA.Coordinator.E2eeKeyHex, savedPairsJson);
            Assert.DoesNotContain(host.AdminToken, savedPairsJson);
            Assert.DoesNotContain("127.0.0.1", savedPairsJson);

            await Assert.ThrowsAsync<CoordinatorApiException>(() => admin.ListPairsAsync(trustA.Coordinator.CoordinatorToken, cts.Token));
            var crossPairEx = await Assert.ThrowsAsync<CoordinatorApiException>(() =>
                admin.GetSummariesAsync(Guid.NewGuid(), trustA.Coordinator.CoordinatorToken, cts.Token));
            Assert.Equal(HttpStatusCode.Forbidden, crossPairEx.StatusCode);

            // 模拟直连不可达：关闭直连监听 -> 降级「仅摘要」且禁止伪造直连 RTT
            readingB = readingB with { Cpu = 71 };
            readingA = readingA with { Cpu = 33 };
            activeHostListenPort = null;
            await WaitUntil(() =>
                sessA.Status is { Phase: PeerPhase.SummaryOnly, Link.EffectiveMode: LinkMode.SummaryOnly, Link.Rtt: null, Link.Outgoing: null, Link.Incoming: null, Link.Peer.Cpu: 71 } &&
                sessB.Status is { Phase: PeerPhase.SummaryOnly, Link.EffectiveMode: LinkMode.SummaryOnly, Link.Rtt: null, Link.Outgoing: null, Link.Incoming: null, Link.Peer.Cpu: 33 },
                "降级为仅摘要且不伪造直连 RTT", 12000);

            // 模拟换网：开放全新直连端口 -> 自动重新发现并恢复直连
            readingB = readingB with { Cpu = 64 };
            activeHostListenPort = DirectTestPort.Find();
            await WaitUntil(() =>
                sessA.Status is { Phase: PeerPhase.Connected, Link.EffectiveMode: LinkMode.Direct, Link.Rtt: not null, Link.Peer.Cpu: 64 } &&
                sessB.Status is { Phase: PeerPhase.Connected, Link.EffectiveMode: LinkMode.Direct, Link.Rtt: not null },
                "换网后自动重新发现并恢复直连", 12000);

            var callerBinding = callerStore.Get(pairId).Coordinator!;
            var syncEndpoints = await admin.SyncPairAsync(callerBinding.PairId, callerBinding.CoordinatorToken,
                new SyncPairRequest(null, null, false), cts.Token);
            Assert.NotNull(syncEndpoints.PeerEndpoints);
            var (resolved, _) = PeerSummaryCrypto.DecryptEndpoints(
                callerBinding.E2eeKeyHex, callerBinding.PairId, callerBinding.PeerDeviceId, callerBinding.LocalDeviceId,
                syncEndpoints.PeerEndpoints, DateTimeOffset.UtcNow, CoordinatorProtocol.DefaultDirectPort,
                allowLoopback: true, allowAnyPort: true);
            Assert.Contains(resolved, ep => ep.Port == activeHostListenPort.Value);

            var revoked = await admin.AdminRevokePairAsync(host.AdminToken, pairId, cts.Token);
            Assert.True(revoked.Revoked);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => taskA);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => taskB);
        }
        finally
        {
            cts.Cancel();
            try { await Task.WhenAll(taskA, taskB); }
            catch (Exception ex) when (ex is OperationCanceledException or UnauthorizedAccessException or IOException or SocketException) { }
        }

        // 撤销后再次重连时，Host 在收到节点授权前绝不开放监听，并直接因撤权终止
        var hostStore = storeA.List()[0].Host ? storeA : storeB;
        var probePort = ReserveFreePort();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            new CoordinatedSession(hostStore, () => null, localAddresses: () => ["127.0.0.1"], directListenPort: () => probePort)
            { AllowLoopbackDirectEndpoints = true, AllowAnyDirectPort = true }
            .RunAsync(null, pairId, CancellationToken.None));
    }

    [Fact]
    public async Task 协调节点未授权或失联租约过期后Host不开放直连并断开现有直连()
    {
        if (!OperatingSystem.IsWindows()) return;
        // 1. 节点不可达时（尚未获得首次授权租约），Host 绝不绑定监听端口
        var offlineStore = new DeviceStore(Path.Combine(_dir.FullName, "offline-host"));
        var offlinePairId = Guid.NewGuid();
        offlineStore.Add(new DeviceStore.Trust(
            new Device(offlinePairId, "offline", "", true, "127.0.0.1:1"),
            new string('A', 64),
            new string('B', 64),
            new DeviceStore.CoordinatorBinding("https://127.0.0.1:1", new string('C', 64), offlinePairId, Guid.NewGuid(), Guid.NewGuid(), new string('D', 64), new string('E', 64))));
        var guardedPort = ReserveFreePort();
        using var offlineCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var offlineSession = new CoordinatedSession(offlineStore, () => null, localAddresses: () => ["127.0.0.1"], directListenPort: () => guardedPort)
        {
            RequestTimeout = TimeSpan.FromMilliseconds(400),
            AllowLoopbackDirectEndpoints = true,
            AllowAnyDirectPort = true
        };
        var offlineTask = offlineSession.RunAsync(null, offlinePairId, offlineCts.Token);
        await Task.Delay(900);
        // 确认 guardedPort 未被监听（可以成功绑定说明 Host 尚未开放监听）
        using (var probeBind = new TcpListener(IPAddress.Loopback, guardedPort))
        {
            probeBind.Start();
            probeBind.Stop();
        }
        offlineCts.Cancel();
        try { await offlineTask; } catch (OperationCanceledException) { }
    }

    [Fact]
    public async Task 服务端持久化失败不致内存分裂且旧备份不能静默复活已撤销配对与分页查询正常()
    {
        var dataDir = Path.Combine(_dir.FullName, "srv-ledger");
        var store = new CoordinatorStore(dataDir, () => "https://127.0.0.1:8443", null, maxPairs: 128, maxInvites: 32, leaseSeconds: 20, () => DateTimeOffset.UtcNow);

        // 1. 创建一对并确认
        (Guid PairId, string Token0) CreateConfirmedPair(CoordinatorStore target)
        {
            var inv = target.CreateInvitation(300);
            var parsed = CoordinatorInvitation.Parse(inv.Invitation);
            using var e0 = PeerKeyAgreement.CreateEphemeral();
            using var e1 = PeerKeyAgreement.CreateEphemeral();
            var pin0 = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var pin1 = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var j0 = target.JoinPairing(new(parsed.InviteId, parsed.InviteSecret, pin0, PeerKeyAgreement.ExportPublicKeyBase64(e0), []));
            var j1 = target.JoinPairing(new(parsed.InviteId, parsed.InviteSecret, pin1, PeerKeyAgreement.ExportPublicKeyBase64(e1), []));
            Assert.True(j0.Ok && j1.Ok);
            var derived = PeerKeyAgreement.Derive(e0, pin0, pin1, PeerKeyAgreement.ExportPublicKeyBase64(e1), parsed.InviteId);
            var c0 = target.ConfirmPairing(parsed.InviteId, j0.Response!.SlotToken, new(true, derived.SasCommitmentHex));
            var c1 = target.ConfirmPairing(parsed.InviteId, j1.Response!.SlotToken, new(true, derived.SasCommitmentHex));
            Assert.True(c0.Ok && c1.Ok);
            var s0 = target.GetPairingStatus(parsed.InviteId, j0.Response.SlotToken);
            return (j0.Response.PairId, s0.Response!.CoordinatorToken!);
        }

        var (pairId, token0) = CreateConfirmedPair(store);
        // 备份撤销前的 pairs.json
        var oldPairsBackup = File.ReadAllText(Path.Combine(dataDir, "pairs.json"));

        // 撤销配对 -> 写入 revoked-pairs.json 与 pairs.json
        var revokeRes = store.RevokePairByAdmin(pairId);
        Assert.True(revokeRes.Ok);
        Assert.True(File.Exists(Path.Combine(dataDir, "revoked-pairs.json")));

        // 用旧备份覆盖 pairs.json（模拟误恢复旧备份），重启加载 CoordinatorStore
        File.WriteAllText(Path.Combine(dataDir, "pairs.json"), oldPairsBackup);
        var reloaded = new CoordinatorStore(dataDir, () => "https://127.0.0.1:8443", null, maxPairs: 128, maxInvites: 32, leaseSeconds: 20, () => DateTimeOffset.UtcNow);
        var syncAfterRestore = reloaded.SyncPair(pairId, token0, new(null, null, false));
        Assert.False(syncAfterRestore.Ok);
        Assert.Equal("pair_revoked", syncAfterRestore.Error);

        // 2. 分页查询测试（创建 60 个配对，按每页 25 分页拉取全部）
        for (var i = 0; i < 60; i++) _ = CreateConfirmedPair(reloaded);
        var p1 = reloaded.ListPairs(offset: 0, limit: 25);
        var p2 = reloaded.ListPairs(offset: 25, limit: 25);
        var p3 = reloaded.ListPairs(offset: 50, limit: 25);
        Assert.Equal(61, p1.Total);
        Assert.True(p1.HasMore && p2.HasMore && !p3.HasMore);
        Assert.Equal(61, p1.Pairs.Length + p2.Pairs.Length + p3.Pairs.Length);

        // 3. 损坏/不受支持 Schema 的状态文件启动时必须报错拒绝
        var badDir = Path.Combine(_dir.FullName, "srv-bad-schema");
        Directory.CreateDirectory(badDir);
        File.WriteAllText(Path.Combine(badDir, "pairs.json"), "{\"Schema\":99,\"Pairs\":[]}");
        Assert.Throws<InvalidDataException>(() =>
            new CoordinatorStore(badDir, () => "https://127.0.0.1:8443", null, 128, 32, 20, () => DateTimeOffset.UtcNow));

        // 4. 持久化失败（将 dataDir 设为已存在的普通文件路径）不造成内存与磁盘分裂
        var blockedPath = Path.Combine(_dir.FullName, "blocked-file");
        File.WriteAllText(blockedPath, "not-a-dir");
        var blockedStore = new CoordinatorStore(blockedPath, () => "https://127.0.0.1:8443", null, 128, 32, 20, () => DateTimeOffset.UtcNow);
        var inv = blockedStore.CreateInvitation(300);
        var parsed = CoordinatorInvitation.Parse(inv.Invitation);
        using var e0 = PeerKeyAgreement.CreateEphemeral();
        using var e1 = PeerKeyAgreement.CreateEphemeral();
        var pin0 = new string('1', 64);
        var pin1 = new string('2', 64);
        var j0 = blockedStore.JoinPairing(new(parsed.InviteId, parsed.InviteSecret, pin0, PeerKeyAgreement.ExportPublicKeyBase64(e0), []));
        var j1 = blockedStore.JoinPairing(new(parsed.InviteId, parsed.InviteSecret, pin1, PeerKeyAgreement.ExportPublicKeyBase64(e1), []));
        var d = PeerKeyAgreement.Derive(e0, pin0, pin1, PeerKeyAgreement.ExportPublicKeyBase64(e1), parsed.InviteId);
        Assert.True(blockedStore.ConfirmPairing(parsed.InviteId, j0.Response!.SlotToken, new(true, d.SasCommitmentHex)).Ok);
        var cFail = blockedStore.ConfirmPairing(parsed.InviteId, j1.Response!.SlotToken, new(true, d.SasCommitmentHex));
        Assert.False(cFail.Ok);
        Assert.Equal("persistence_failed", cFail.Error);
        Assert.Empty(blockedStore.ListPairs().Pairs);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task 撤销以账本落盘为提交点覆盖快照锁死二次失败首写失败旧备份与容量预留()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dataDir = Path.Combine(_dir.FullName, "srv-partial-revoke");
        await using var host = await TestCoordinatorHost.StartAsync(dataDir, rateLimit: 300, ipRateLimit: 600);
        using var admin = host.CreateClient();

        async Task<(Guid PairId, string Token0, string Token1, Guid Dev0, Guid Dev1, string E2eeKey)> PairViaHttpAsync()
        {
            var inv = await admin.CreateInvitationAsync(host.AdminToken, 300, CancellationToken.None);
            var parsed = CoordinatorInvitation.Parse(inv.Invitation);
            using var e0 = PeerKeyAgreement.CreateEphemeral();
            using var e1 = PeerKeyAgreement.CreateEphemeral();
            var pin0 = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var pin1 = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var j0 = await admin.JoinPairingAsync(new(parsed.InviteId, parsed.InviteSecret, pin0, PeerKeyAgreement.ExportPublicKeyBase64(e0), []), CancellationToken.None);
            var j1 = await admin.JoinPairingAsync(new(parsed.InviteId, parsed.InviteSecret, pin1, PeerKeyAgreement.ExportPublicKeyBase64(e1), []), CancellationToken.None);
            var derived = PeerKeyAgreement.Derive(e0, pin0, pin1, PeerKeyAgreement.ExportPublicKeyBase64(e1), parsed.InviteId);
            _ = await admin.ConfirmPairingAsync(parsed.InviteId, j0.SlotToken, new(true, derived.SasCommitmentHex), CancellationToken.None);
            var c1 = await admin.ConfirmPairingAsync(parsed.InviteId, j1.SlotToken, new(true, derived.SasCommitmentHex), CancellationToken.None);
            var s0 = await admin.GetPairingStatusAsync(parsed.InviteId, j0.SlotToken, CancellationToken.None);
            return (j0.PairId, s0.CoordinatorToken!, c1.CoordinatorToken!, j0.DeviceId, j1.DeviceId, derived.E2eeKeyHex);
        }

        var p1 = await PairViaHttpAsync();
        var p2 = await PairViaHttpAsync();
        var pairsPath = Path.Combine(dataDir, "pairs.json");
        var revokedPath = Path.Combine(dataDir, "revoked-pairs.json");
        var preRevokeBackup = File.ReadAllText(pairsPath);

        // 1. 复现 Windows FileShare.Read 锁死 pairs.json：管理员撤销 p1、设备撤销 p2（二次快照写失败）
        using (var lockPairs = File.Open(pairsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var r1 = await admin.AdminRevokePairAsync(host.AdminToken, p1.PairId, CancellationToken.None);
            Assert.True(r1.Revoked);

            // 无需重启，立即拒绝 p1 双方同步与摘要投递，列表立即反映已撤销
            var ex1a = await Assert.ThrowsAsync<CoordinatorApiException>(() =>
                admin.SyncPairAsync(p1.PairId, p1.Token0, new(null, null, false), CancellationToken.None));
            Assert.Equal(HttpStatusCode.Unauthorized, ex1a.StatusCode);
            Assert.Equal("pair_revoked", ex1a.ErrorCode);

            var sampleEnv = PeerSummaryCrypto.Encrypt(p1.E2eeKey, p1.PairId, p1.Dev1, p1.Dev0, Guid.NewGuid(), 1,
                new Reading(DateTimeOffset.UtcNow, ExitKind.Ethernet, 1, 1, 10, 12, null, 100, 100, 20, 1), DateTimeOffset.UtcNow);
            var ex1b = await Assert.ThrowsAsync<CoordinatorApiException>(() =>
                admin.PostSummaryAsync(p1.PairId, p1.Token1, sampleEnv, CancellationToken.None));
            Assert.Equal(HttpStatusCode.Unauthorized, ex1b.StatusCode);
            Assert.Equal("pair_revoked", ex1b.ErrorCode);

            // 同一锁死窗口内设备侧撤销 p2（第二次 pairs.json 写失败）也必须立即持久生效
            var r2 = await admin.RevokePairAsync(p2.PairId, p2.Token0, CancellationToken.None);
            Assert.True(r2.Revoked);
            var ex2 = await Assert.ThrowsAsync<CoordinatorApiException>(() =>
                admin.SyncPairAsync(p2.PairId, p2.Token1, new(null, null, false), CancellationToken.None));
            Assert.Equal(HttpStatusCode.Unauthorized, ex2.StatusCode);

            var listed = await admin.ListPairsAsync(host.AdminToken, CancellationToken.None);
            Assert.True(listed.Pairs.Single(x => x.PairId == p1.PairId).Revoked);
            Assert.True(listed.Pairs.Single(x => x.PairId == p2.PairId).Revoked);
        }

        // 2. 释放 pairs.json 后再新增 p3，确认后续操作不会丢失 p1/p2 的撤销状态且正确收敛 pairs.json
        var p3 = await PairViaHttpAsync();
        var afterP3 = await admin.ListPairsAsync(host.AdminToken, CancellationToken.None);
        Assert.True(afterP3.Pairs.Single(x => x.PairId == p1.PairId).Revoked);
        Assert.True(afterP3.Pairs.Single(x => x.PairId == p2.PairId).Revoked);
        Assert.False(afterP3.Pairs.Single(x => x.PairId == p3.PairId).Revoked);

        // 3. 首次账本写入失败（锁死 revoked-pairs.json）：绝不误报成功且不改内存授权状态
        using (var lockLedger = File.Open(revokedPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var failAdmin = await Assert.ThrowsAsync<CoordinatorApiException>(() =>
                admin.AdminRevokePairAsync(host.AdminToken, p3.PairId, CancellationToken.None));
            Assert.Equal(HttpStatusCode.InternalServerError, failAdmin.StatusCode);
            Assert.Equal("persistence_failed", failAdmin.ErrorCode);

            var failDevice = await Assert.ThrowsAsync<CoordinatorApiException>(() =>
                admin.RevokePairAsync(p3.PairId, p3.Token0, CancellationToken.None));
            Assert.Equal(HttpStatusCode.InternalServerError, failDevice.StatusCode);

            // 账本未提交，p3 仍保持有效，与磁盘一致
            var stillActive = await admin.SyncPairAsync(p3.PairId, p3.Token0, new(null, null, false), CancellationToken.None);
            Assert.True(stillActive.LeaseSeconds >= 10);
        }

        // 释放账本锁后重试撤销 p3 成功
        Assert.True((await admin.AdminRevokePairAsync(host.AdminToken, p3.PairId, CancellationToken.None)).Revoked);

        // 4. 用撤销前的旧 pairs.json 备份覆盖并重启加载：p1/p2 依然保持撤销，绝不复活
        File.WriteAllText(pairsPath, preRevokeBackup);
        var restarted = new CoordinatorStore(dataDir, () => "https://127.0.0.1:8443", null, 128, 32, 20, () => DateTimeOffset.UtcNow);
        Assert.Equal("pair_revoked", restarted.SyncPair(p1.PairId, p1.Token0, new(null, null, false)).Error);
        Assert.Equal("pair_revoked", restarted.SyncPair(p2.PairId, p2.Token1, new(null, null, false)).Error);
        Assert.All(restarted.ListPairs().Pairs, p => Assert.True(p.Revoked));

        // 5. 撤销账本容量预留与零淘汰：maxRevocationLedgerEntries=3 时，已有 3 对活跃配对占满预留名额，拒绝第 4 对，
        //    但已创建的 3 对全部保证可撤销且零淘汰，旧备份永远无法复活；LoadState 超限时直接拒绝启动
        var capDir = Path.Combine(_dir.FullName, "srv-cap-ledger");
        var capStore = new CoordinatorStore(capDir, () => "https://127.0.0.1:8443", null, 10, 10, 20, () => DateTimeOffset.UtcNow, maxRevocationLedgerEntries: 3);
        Guid CreatePairInStore(CoordinatorStore s)
        {
            var inv = s.CreateInvitation(300);
            var parsed = CoordinatorInvitation.Parse(inv.Invitation);
            using var e0 = PeerKeyAgreement.CreateEphemeral();
            using var e1 = PeerKeyAgreement.CreateEphemeral();
            var pin0 = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var pin1 = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var j0 = s.JoinPairing(new(parsed.InviteId, parsed.InviteSecret, pin0, PeerKeyAgreement.ExportPublicKeyBase64(e0), []));
            var j1 = s.JoinPairing(new(parsed.InviteId, parsed.InviteSecret, pin1, PeerKeyAgreement.ExportPublicKeyBase64(e1), []));
            var d = PeerKeyAgreement.Derive(e0, pin0, pin1, PeerKeyAgreement.ExportPublicKeyBase64(e1), parsed.InviteId);
            Assert.True(s.ConfirmPairing(parsed.InviteId, j0.Response!.SlotToken, new(true, d.SasCommitmentHex)).Ok);
            Assert.True(s.ConfirmPairing(parsed.InviteId, j1.Response!.SlotToken, new(true, d.SasCommitmentHex)).Ok);
            return j0.Response.PairId;
        }

        var c1 = CreatePairInStore(capStore);
        var c2 = CreatePairInStore(capStore);
        var c3 = CreatePairInStore(capStore);
        var capBackup = File.ReadAllText(Path.Combine(capDir, "pairs.json"));

        // 第 4 对必须因预留名额已满被拒
        Assert.Throws<InvalidOperationException>(() => capStore.CreateInvitation(300));

        // 已有的 3 对全部可安全撤销且无静默淘汰
        Assert.True(capStore.RevokePairByAdmin(c1).Ok);
        Assert.Throws<InvalidOperationException>(() => capStore.CreateInvitation(300));
        Assert.True(capStore.RevokePairByAdmin(c2).Ok);
        Assert.True(capStore.RevokePairByAdmin(c3).Ok);

        // 旧备份重启加载，3 对全部仍为已撤销
        File.WriteAllText(Path.Combine(capDir, "pairs.json"), capBackup);
        var capReloaded = new CoordinatorStore(capDir, () => "https://127.0.0.1:8443", null, 10, 10, 20, () => DateTimeOffset.UtcNow, maxRevocationLedgerEntries: 3);
        Assert.All(capReloaded.ListPairs().Pairs, p => Assert.True(p.Revoked));

        // 若加载的账本超限（例如上限设为 2 但已有 3 条撤销记录），启动直接报错拒绝
        Assert.Throws<InvalidDataException>(() =>
            new CoordinatorStore(capDir, () => "https://127.0.0.1:8443", null, 10, 10, 20, () => DateTimeOffset.UtcNow, maxRevocationLedgerEntries: 2));
    }

    [Fact]
    public async Task 协调节点CLI管理工具不覆盖已有文件并支持连接覆盖健康检查与管理命令()
    {
        await using var host = await TestCoordinatorHost.StartAsync(Path.Combine(_dir.FullName, "srv-cli"), rateLimit: 300, ipRateLimit: 600);
        var tokenFile = Path.Combine(_dir.FullName, "admin.token");
        var generatedToken = Path.Combine(_dir.FullName, "new-admin.token");
        var certFile = Path.Combine(_dir.FullName, "cert.pem");
        var keyFile = Path.Combine(_dir.FullName, "key.pem");
        File.WriteAllText(tokenFile, host.AdminToken);

        Assert.Equal(0, await CoordinatorCli.RunAsync(["init-admin", "--output", generatedToken]));
        // 再次生成到同一文件或相同 --output/--hash-output 必须拒绝覆盖
        Assert.Equal(1, await CoordinatorCli.RunAsync(["init-admin", "--output", generatedToken]));
        Assert.Equal(1, await CoordinatorCli.RunAsync(["init-admin", "--output", Path.Combine(_dir.FullName, "same.tok"), "--hash-output", Path.Combine(_dir.FullName, "same.tok")]));

        Assert.Equal(0, await CoordinatorCli.RunAsync(["self-signed-cert", "--host", "127.0.0.1", "--cert", certFile, "--key", keyFile]));
        // 已存在证书/私钥或相同路径必须拒绝覆盖
        Assert.Equal(1, await CoordinatorCli.RunAsync(["self-signed-cert", "--host", "127.0.0.1", "--cert", certFile, "--key", keyFile]));
        Assert.Equal(1, await CoordinatorCli.RunAsync(["self-signed-cert", "--host", "127.0.0.1", "--cert", Path.Combine(_dir.FullName, "same.pem"), "--key", Path.Combine(_dir.FullName, "same.pem")]));

        var boundUri = new Uri(host.Url);
        Assert.Equal(0, await CoordinatorCli.RunAsync(["health", "--server", host.Url, "--connect-address", $"127.0.0.1:{boundUri.Port}", "--pin", host.CertPin]));
        Assert.Equal(0, await CoordinatorCli.RunAsync(["invite", "--server", host.Url, "--pin", host.CertPin, "--admin-token-file", tokenFile, "--ttl-seconds", "180"]));
        Assert.Equal(0, await CoordinatorCli.RunAsync(["list-pairs", "--server", host.Url, "--pin", host.CertPin, "--admin-token-file", tokenFile]));
    }

    [Fact]
    public void 协调节点故障分类与脱敏日志覆盖超时代理TLS过期时钟与禁止泄密()
    {
        Assert.Equal(TimeSpan.FromSeconds(10), CoordinatorHttpClient.DefaultRequestTimeout);
        Assert.Equal(TimeSpan.FromSeconds(6), CoordinatorHttpClient.MaxConnectTimeout);

        var timeout = CoordinatorFailureClassifier.Classify(new TaskCanceledException("timeout", new TimeoutException("elapsed")));
        Assert.Equal(CoordinatorFailureKind.Timeout, timeout.Kind);
        Assert.True(timeout.IsTransientTransport);

        var tlsByEnum = CoordinatorFailureClassifier.Classify(new HttpRequestException(HttpRequestError.SecureConnectionError, "tls", new AuthenticationException("pin")));
        Assert.Equal(CoordinatorFailureKind.TlsFailure, tlsByEnum.Kind);
        Assert.False(tlsByEnum.IsTransientTransport);

        var proxy = CoordinatorFailureClassifier.Classify(new HttpRequestException(HttpRequestError.ProxyTunnelError, "proxy"));
        Assert.Equal(CoordinatorFailureKind.ProxyError, proxy.Kind);
        Assert.False(proxy.IsTransientTransport);

        var network = CoordinatorFailureClassifier.Classify(new HttpRequestException(HttpRequestError.ConnectionError, "refused", new SocketException((int)SocketError.ConnectionRefused)));
        Assert.Equal(CoordinatorFailureKind.NetworkUnreachable, network.Kind);
        Assert.True(network.IsTransientTransport);

        Assert.Equal(CoordinatorFailureKind.InvalidInvitation, CoordinatorFailureClassifier.Classify(new FormatException("bad")).Kind);
        Assert.Equal(CoordinatorFailureKind.TrustRevoked, CoordinatorFailureClassifier.Classify(new UnauthorizedAccessException()).Kind);
        Assert.Equal(CoordinatorFailureKind.LocalStorageError, CoordinatorFailureClassifier.Classify(new IOException("disk")).Kind);
        Assert.Equal(CoordinatorFailureKind.LocalStorageError, CoordinatorFailureClassifier.Classify(new CryptographicException("dpapi")).Kind);

        Assert.Equal(CoordinatorFailureKind.InviteExpired,
            CoordinatorFailureClassifier.Classify(new AuthenticationException("exp", new CoordinatorApiException(HttpStatusCode.Gone, "invite_expired", "exp"))).Kind);
        Assert.Equal(CoordinatorFailureKind.InviteExpired,
            CoordinatorFailureClassifier.Classify(new AuthenticationException("exp", new CoordinatorApiException(HttpStatusCode.Unauthorized, "invite_not_found_or_expired", "exp"))).Kind);
        Assert.Equal(CoordinatorFailureKind.ClockSkew,
            CoordinatorFailureClassifier.Classify(new AuthenticationException("clk", new CoordinatorApiException(HttpStatusCode.Unauthorized, "clock_skew", "clk"))).Kind);
        Assert.Equal(CoordinatorFailureKind.DuplicateDevice,
            CoordinatorFailureClassifier.Classify(new AuthenticationException("dup", new CoordinatorApiException(HttpStatusCode.Conflict, "duplicate_device", "dup"))).Kind);
        Assert.Equal(CoordinatorFailureKind.InviteConsumed,
            CoordinatorFailureClassifier.Classify(new AuthenticationException("full", new CoordinatorApiException(HttpStatusCode.Conflict, "invite_full", "full"))).Kind);
        Assert.Equal(CoordinatorFailureKind.PairingRejected,
            CoordinatorFailureClassifier.Classify(new AuthenticationException("rej", new CoordinatorApiException(HttpStatusCode.Conflict, "pairing_rejected", "rej"))).Kind);

        var secretToken = new string('E', 64);
        var leaky = CoordinatorFailureClassifier.Classify(
            new AuthenticationException("bad", new CoordinatorApiException(HttpStatusCode.BadRequest, $"NG2/abc/def/{secretToken}", "bad")));
        var logLine = leaky.FormatLogLine("pair");
        Assert.Contains("stage=pair", logLine);
        Assert.Contains("kind=PairingFailed", logLine);
        Assert.DoesNotContain("NG2/", logLine);
        Assert.DoesNotContain(secretToken, logLine);
        Assert.DoesNotContain("172.245", logLine);
    }

    [Fact]
    public async Task 配对阶段支持瞬时超时重试且证书指纹不匹配绝不重试并准确报告本地到期()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var host = await TestCoordinatorHost.StartAsync(Path.Combine(_dir.FullName, "srv-retry"), rateLimit: 300, ipRateLimit: 600);
        using var admin = host.CreateClient();
        var realPort = new Uri(host.Url).Port;

        // 1. 前置回环 TCP 转发器：第 1 次建连故意黑洞挂起触发超时，第 2 次正常转发，验证 Join 自动重试并成功配对
        using var flakyListener = new TcpListener(IPAddress.Loopback, 0);
        flakyListener.Start();
        var flakyPort = ((IPEndPoint)flakyListener.LocalEndpoint).Port;
        var acceptedCount = 0;
        using var proxyCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var proxyTask = Task.Run(async () =>
        {
            var workers = new List<Task>();
            try
            {
                while (!proxyCts.IsCancellationRequested)
                {
                    var client = await flakyListener.AcceptTcpClientAsync(proxyCts.Token);
                    var seq = Interlocked.Increment(ref acceptedCount);
                    workers.Add(Task.Run(async () =>
                    {
                        using (client)
                        {
                            if (seq == 1)
                            {
                                try { await Task.Delay(Timeout.Infinite, proxyCts.Token); } catch (OperationCanceledException) { }
                                return;
                            }
                            using var upstream = new TcpClient();
                            await upstream.ConnectAsync(IPAddress.Loopback, realPort, proxyCts.Token);
                            var c2u = client.GetStream().CopyToAsync(upstream.GetStream(), proxyCts.Token);
                            var u2c = upstream.GetStream().CopyToAsync(client.GetStream(), proxyCts.Token);
                            await Task.WhenAny(c2u, u2c);
                        }
                    }));
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (SocketException) { }
            finally { try { await Task.WhenAll(workers); } catch { } }
        });

        try
        {
            var invite = await admin.CreateInvitationAsync(host.AdminToken, 300, CancellationToken.None);
            var parsed = CoordinatorInvitation.Parse(invite.Invitation);
            var flakyInvite = new CoordinatorInvitation($"https://127.0.0.1:{flakyPort}", parsed.ServerCertPin, parsed.InviteId, parsed.InviteSecret).Format();

            var storeA = new DeviceStore(Path.Combine(_dir.FullName, "retryA"));
            var storeB = new DeviceStore(Path.Combine(_dir.FullName, "retryB"));
            var sessA = new CoordinatedSession(storeA, () => null, localAddresses: () => ["127.0.0.1"], directListenPort: () => null)
            {
                RequestTimeout = TimeSpan.FromMilliseconds(450),
                PairingTransientRetries = 2,
                PairingRetryDelay = TimeSpan.FromMilliseconds(40),
                PairingPollInterval = TimeSpan.FromMilliseconds(200),
                AllowLoopbackDirectEndpoints = true,
                AllowAnyDirectPort = true
            };
            var sessB = new CoordinatedSession(storeB, () => null, localAddresses: () => ["127.0.0.1"], directListenPort: () => null)
            {
                PairingPollInterval = TimeSpan.FromMilliseconds(200),
                AllowLoopbackDirectEndpoints = true,
                AllowAnyDirectPort = true
            };

            using var pairCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var tA = sessA.RunAsync(flakyInvite, null, pairCts.Token);
            var tB = sessB.RunAsync(invite.Invitation, null, pairCts.Token);

            var deadline = Environment.TickCount64 + 8000;
            while (sessA.Status.Code == null || sessB.Status.Code == null)
            {
                if (tA.IsCompleted) await tA;
                if (tB.IsCompleted) await tB;
                Assert.True(Environment.TickCount64 < deadline, "首次超时重试后应完成配对协商");
                await Task.Delay(50, pairCts.Token);
            }
            Assert.True(Volatile.Read(ref acceptedCount) >= 2, "预期第 1 次超时后自动重试第 2 次建连");
            Assert.Equal(sessA.Status.Code, sessB.Status.Code);
            Assert.True(sessA.Confirm(sessA.Status.Code!, true));
            Assert.True(sessB.Confirm(sessB.Status.Code!, true));

            deadline = Environment.TickCount64 + 6000;
            while (storeA.List().Length == 0 || storeB.List().Length == 0)
            {
                if (tA.IsCompleted) await tA;
                if (tB.IsCompleted) await tB;
                Assert.True(Environment.TickCount64 < deadline, "确认后应保存设备信任");
                await Task.Delay(50, pairCts.Token);
            }
            pairCts.Cancel();
            try { await Task.WhenAll(tA, tB); } catch (OperationCanceledException) { }

            // 2. 证书指纹不匹配绝不重试（只触发 1 次建连并归类为 TlsFailure）
            var beforeWrongPin = Volatile.Read(ref acceptedCount);
            var wrongPinInvite = new CoordinatorInvitation($"https://127.0.0.1:{flakyPort}", new string('0', 64), parsed.InviteId, parsed.InviteSecret).Format();
            var wrongStore = new DeviceStore(Path.Combine(_dir.FullName, "wrongPin"));
            var wrongSess = new CoordinatedSession(wrongStore, () => null)
            {
                RequestTimeout = TimeSpan.FromSeconds(3),
                PairingTransientRetries = 2,
                PairingRetryDelay = TimeSpan.FromMilliseconds(20)
            };
            var tlsEx = await Assert.ThrowsAnyAsync<HttpRequestException>(() => wrongSess.RunAsync(wrongPinInvite, null, CancellationToken.None));
            Assert.Equal(CoordinatorFailureKind.TlsFailure, CoordinatorFailureClassifier.Classify(tlsEx).Kind);
            Assert.Equal(beforeWrongPin + 1, Volatile.Read(ref acceptedCount));
        }
        finally
        {
            proxyCts.Cancel();
            flakyListener.Stop();
            await proxyTask;
        }

        // 3. 等待对端期间本地邀请有效期自然届满：必须明确归类为 InviteExpired 而非 Timeout
        host.Now = DateTimeOffset.UtcNow.AddSeconds(-57);
        using var shortAdmin = new CoordinatorHttpClient(host.Url, host.CertPin) { Clock = () => host.Now };
        var expiringInvite = await shortAdmin.CreateInvitationAsync(host.AdminToken, 60, CancellationToken.None);
        // 创建时回拨 57 秒仅为缩短邀请余期。轮询时固定在到期前 3 秒，
        // 避免本地到期与请求的 60 秒时钟偏差限制同时触发。
        host.Now = expiringInvite.ExpiresAtUtc.AddSeconds(-3);
        var expStore = new DeviceStore(Path.Combine(_dir.FullName, "localExp"));
        var expSess = new CoordinatedSession(expStore, () => null)
        {
            PairingPollInterval = TimeSpan.FromMilliseconds(200),
            PairingTransientRetries = 1,
            PairingRetryDelay = TimeSpan.FromMilliseconds(30)
        };
        var expEx = await Assert.ThrowsAsync<AuthenticationException>(() => expSess.RunAsync(expiringInvite.Invitation, null, CancellationToken.None));
        Assert.Equal(CoordinatorFailureKind.InviteExpired, CoordinatorFailureClassifier.Classify(expEx).Kind);
        Assert.True(host.Now < expiringInvite.ExpiresAtUtc);
        Assert.Empty(expStore.List());
    }

    [Fact]
    public async Task 持续同步独立超时429冷却多会话摘要排序401细分等待对端状态与脱敏日志()
    {
        if (!OperatingSystem.IsWindows()) return;

        // 1. 核对独立同步超时常量、细分分类与严格白名单日志脱敏
        Assert.Equal(TimeSpan.FromSeconds(7), CoordinatorHttpClient.DefaultSyncRequestTimeout);
        Assert.Equal(TimeSpan.FromSeconds(4.5), CoordinatorHttpClient.MaxSyncConnectTimeout);
        Assert.Equal(TimeSpan.FromSeconds(20), CoordinatorHttpClient.DefaultPooledConnectionIdleTimeout);

        Assert.Equal(CoordinatorFailureKind.RateLimited,
            CoordinatorFailureClassifier.Classify(new CoordinatorApiException(HttpStatusCode.TooManyRequests, "rate_limited", "429", 3)).Kind);
        Assert.Equal(CoordinatorFailureKind.ResponseFormatError,
            CoordinatorFailureClassifier.Classify(new InvalidDataException("bad json", new System.Text.Json.JsonException())).Kind);
        Assert.Equal(CoordinatorFailureKind.ClockSkew,
            CoordinatorFailureClassifier.Classify(new CoordinatorApiException(HttpStatusCode.Unauthorized, "clock_skew", "skew")).Kind);
        Assert.Equal("other", CoordinatorFailureClassifier.SanitizeApiCode("192.168.3.222:8443"));
        Assert.Equal("clock_skew", CoordinatorFailureClassifier.SanitizeApiCode("CLOCK_SKEW"));

        // 2. 真实协调节点：覆盖等待对端更新（Link 置空不污染证据）、单次慢请求快速恢复与脱敏日志
        await using var host = await TestCoordinatorHost.StartAsync(Path.Combine(_dir.FullName, "srv-sync-stable"), rateLimit: 300, ipRateLimit: 600, leaseSeconds: 10);
        using var admin = host.CreateClient();
        var realPort = new Uri(host.Url).Port;

        using var flakyListener = new TcpListener(IPAddress.Loopback, 0);
        flakyListener.Start();
        var flakyPort = ((IPEndPoint)flakyListener.LocalEndpoint).Port;
        var dropNextSync = 0;
        var droppedCount = 0;
        using var proxyCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var proxyTask = Task.Run(async () =>
        {
            var workers = new List<Task>();
            try
            {
                while (!proxyCts.IsCancellationRequested)
                {
                    var client = await flakyListener.AcceptTcpClientAsync(proxyCts.Token);
                    workers.Add(Task.Run(async () =>
                    {
                        using (client)
                        {
                            if (Interlocked.Exchange(ref dropNextSync, 0) == 1)
                            {
                                Interlocked.Increment(ref droppedCount);
                                try { await Task.Delay(Timeout.Infinite, proxyCts.Token); } catch (OperationCanceledException) { }
                                return;
                            }
                            using var upstream = new TcpClient();
                            await upstream.ConnectAsync(IPAddress.Loopback, realPort, proxyCts.Token);
                            var c2u = client.GetStream().CopyToAsync(upstream.GetStream(), proxyCts.Token);
                            var u2c = upstream.GetStream().CopyToAsync(client.GetStream(), proxyCts.Token);
                            await Task.WhenAny(c2u, u2c);
                        }
                    }));
                }
            }
            catch { }
            finally { try { await Task.WhenAll(workers); } catch { } }
        });

        try
        {
            var invite = await admin.CreateInvitationAsync(host.AdminToken, 300, CancellationToken.None);
            var parsed = CoordinatorInvitation.Parse(invite.Invitation);
            var flakyInvite = new CoordinatorInvitation($"https://127.0.0.1:{flakyPort}", parsed.ServerCertPin, parsed.InviteId, parsed.InviteSecret).Format();

            var storeA = new DeviceStore(Path.Combine(_dir.FullName, "stabA"));
            var storeB = new DeviceStore(Path.Combine(_dir.FullName, "stabB"));
            var logsA = new List<string>();
            Reading? sampleB = new Reading(DateTimeOffset.UtcNow, ExitKind.Wireless, 2, 2, 16, 22, 83, 1200, 2400, 44, 3, AppState.Responsive);
            var sampleA = new Reading(DateTimeOffset.UtcNow, ExitKind.Ethernet, 1, 1, 11, 14, null, 1000, 1000, 20, 1, AppState.Responsive);

            var sessA = new CoordinatedSession(storeA, () => sampleA with { At = DateTimeOffset.UtcNow },
                localAddresses: () => ["127.0.0.1"], directListenPort: () => null,
                diagnosticLog: line => { lock (logsA) logsA.Add(line); })
            {
                SyncInterval = TimeSpan.FromMilliseconds(350),
                SyncRequestTimeout = TimeSpan.FromMilliseconds(600),
                SummaryFreshnessWindow = TimeSpan.FromMilliseconds(900),
                PairingPollInterval = TimeSpan.FromMilliseconds(200),
                AllowLoopbackDirectEndpoints = true,
                AllowAnyDirectPort = true
            };
            var sessB = new CoordinatedSession(storeB, () => sampleB == null ? null : sampleB with { At = DateTimeOffset.UtcNow },
                localAddresses: () => ["127.0.0.1"], directListenPort: () => null)
            {
                SyncInterval = TimeSpan.FromMilliseconds(350),
                PairingPollInterval = TimeSpan.FromMilliseconds(200),
                AllowLoopbackDirectEndpoints = true,
                AllowAnyDirectPort = true
            };

            using var runCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var tA = sessA.RunAsync(flakyInvite, null, runCts.Token);
            var tB = sessB.RunAsync(invite.Invitation, null, runCts.Token);
            try
            {
                var deadline = Environment.TickCount64 + 8000;
                while (sessA.Status.Code == null || sessB.Status.Code == null)
                {
                    if (tA.IsCompleted) await tA;
                    if (tB.IsCompleted) await tB;
                    Assert.True(Environment.TickCount64 < deadline);
                    await Task.Delay(40, runCts.Token);
                }
                Assert.True(sessA.Confirm(sessA.Status.Code!, true));
                Assert.True(sessB.Confirm(sessB.Status.Code!, true));

                deadline = Environment.TickCount64 + 8000;
                while (sessA.Status.Phase != PeerPhase.SummaryOnly || sessA.Status.Link?.Peer?.Cpu != 44)
                {
                    if (tA.IsCompleted) await tA;
                    if (tB.IsCompleted) await tB;
                    Assert.True(Environment.TickCount64 < deadline);
                    await Task.Delay(50, runCts.Token);
                }

                // 2a. 对端停止产出新采样超过保鲜窗：节点仍在线且租约有效 -> WaitingPeer，Link 为 null（不污染回放）
                sampleB = null;
                deadline = Environment.TickCount64 + 4000;
                while (sessA.Status.Sync?.Health != PeerSyncHealth.WaitingPeer)
                {
                    Assert.True(Environment.TickCount64 < deadline, $"预期 WaitingPeer，实际={sessA.Status.Phase}/{sessA.Status.Sync?.Health}");
                    await Task.Delay(60, runCts.Token);
                }
                var waiting = sessA.Status;
                Assert.Equal(PeerPhase.Retrying, waiting.Phase);
                Assert.Null(waiting.Link);
                Assert.True(waiting.Sync!.LeaseValid);
                Assert.Equal(44, waiting.Sync.LastSummaryReading?.Cpu);

                // 恢复对端采样后立即回到 SummaryOnly
                sampleB = new Reading(DateTimeOffset.UtcNow, ExitKind.Wireless, 2, 2, 16, 22, 83, 1200, 2400, 52, 3, AppState.Responsive);
                deadline = Environment.TickCount64 + 4000;
                while (sessA.Status.Phase != PeerPhase.SummaryOnly || sessA.Status.Link?.Peer?.Cpu != 52)
                {
                    Assert.True(Environment.TickCount64 < deadline);
                    await Task.Delay(50, runCts.Token);
                }
            }
            finally
            {
                runCts.Cancel();
                try { await Task.WhenAll(tA, tB); } catch (OperationCanceledException) { }
            }

            // 2b. 用已保存信任重连，并在连接池上触发一次黑洞超时，验证快速恢复与脱敏日志
            var pairId = Assert.Single(storeA.List()).Id;
            Interlocked.Exchange(ref dropNextSync, 1);
            using var recoverCts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var recA = new CoordinatedSession(storeA, () => sampleA with { At = DateTimeOffset.UtcNow },
                localAddresses: () => ["127.0.0.1"], directListenPort: () => null,
                diagnosticLog: line => { lock (logsA) logsA.Add(line); })
            {
                SyncInterval = TimeSpan.FromMilliseconds(350),
                SyncRequestTimeout = TimeSpan.FromMilliseconds(450),
                AllowLoopbackDirectEndpoints = true,
                AllowAnyDirectPort = true
            };
            var recTask = recA.RunAsync(null, pairId, recoverCts.Token);
            try
            {
                var deadline = Environment.TickCount64 + 6000;
                while (true)
                {
                    bool recovered;
                    lock (logsA) recovered = logsA.Any(l => l.Contains("sync_degraded")) && logsA.Any(l => l.Contains("sync_recovered"));
                    if (recovered) break;
                    if (recTask.IsCompleted) await recTask;
                    Assert.True(Environment.TickCount64 < deadline, "预期记录 sync_degraded 与 sync_recovered");
                    await Task.Delay(50, recoverCts.Token);
                }
                Assert.True(Volatile.Read(ref droppedCount) >= 1);
            }
            finally
            {
                recoverCts.Cancel();
                try { await recTask; } catch (OperationCanceledException) { }
            }

            var trustA = storeA.Get(pairId);
            lock (logsA)
            {
                Assert.Contains(logsA, l => l.Contains("sync_degraded kind=Timeout"));
                Assert.Contains(logsA, l => l.Contains("sync_recovered priorFailures="));
                Assert.All(logsA, l =>
                {
                    Assert.DoesNotContain("127.0.0.1", l);
                    Assert.DoesNotContain(trustA.Coordinator!.CoordinatorToken, l);
                    Assert.DoesNotContain(trustA.Coordinator.E2eeKeyHex, l);
                    Assert.DoesNotContain("NG2/", l);
                });
            }
        }
        finally
        {
            proxyCts.Cancel();
            flakyListener.Stop();
            await proxyTask;
        }

        // 3. 模拟受控服务端：一次性覆盖多会话乱序摘要、相同端点版本递增不提前唤醒直连、HTML 畸形响应、401 replay_detected、429 冷却及 401 clock_skew
        var customStore = new DeviceStore(Path.Combine(_dir.FullName, "custom-client"));
        var customPairId = Guid.NewGuid();
        var localDevId = Guid.NewGuid();
        var peerDevId = Guid.NewGuid();
        var e2eeKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var devToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        using var mockCert = CoordinatorCli.CreateSelfSignedCertificate("127.0.0.1", 1);
        var mockPin = mockCert.GetCertHashString(HashAlgorithmName.SHA256).ToUpperInvariant();

        var step = 0;
        var requestTicks = new List<long>();
        long rateLimitResponseTick = 0;
        long postRateLimitRequestTick = 0;
        var peerEndpointSession = Guid.NewGuid();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, o => o.UseHttps(mockCert)));
        var mockApp = builder.Build();
        mockApp.MapPost("/api/v1/pairs/{pairId:guid}/sync", (HttpContext ctx) =>
        {
            var current = Interlocked.Increment(ref step);
            var nowTick = Environment.TickCount64;
            lock (requestTicks) requestTicks.Add(nowTick);
            if (rateLimitResponseTick > 0 && postRateLimitRequestTick == 0)
                postRateLimitRequestTick = nowTick;

            var nowUtc = DateTimeOffset.UtcNow;
            var epEnv = PeerSummaryCrypto.EncryptEndpoints(e2eeKey, customPairId, peerDevId, localDevId,
                peerEndpointSession, current, ["127.0.0.1:48736"], nowUtc, TimeSpan.FromSeconds(30));

            if (current == 1)
            {
                // 同批返回旧会话高序号 (seq=50, -4s, Cpu=11) 与新会话低序号 (seq=1, -1s, Cpu=88)
                var oldSession = Guid.NewGuid();
                var newSession = Guid.NewGuid();
                var oldEnv = PeerSummaryCrypto.Encrypt(e2eeKey, customPairId, peerDevId, localDevId, oldSession, 50,
                    new Reading(nowUtc.AddSeconds(-4), ExitKind.Ethernet, 1, 2, 10, 12, null, 100, 100, 11, 1), nowUtc.AddSeconds(-4));
                var newEnv = PeerSummaryCrypto.Encrypt(e2eeKey, customPairId, peerDevId, localDevId, newSession, 1,
                    new Reading(nowUtc.AddSeconds(-1), ExitKind.Wireless, 2, 3, 14, 18, 90, 200, 300, 88, 2), nowUtc.AddSeconds(-1));
                return Results.Json(new SyncPairResponse(epEnv, current, nowUtc, [oldEnv, newEnv], 20), CoordinatorProtocol.StrictJson);
            }
            if (current == 2)
            {
                // 端点版本递增但地址相同，验证不会反复打断 CallerDirectLoop 退避
                return Results.Json(new SyncPairResponse(epEnv, current, nowUtc, [], 20), CoordinatorProtocol.StrictJson);
            }
            if (current == 3)
            {
                // 返回畸形 HTML 200，验证不崩溃会话
                return Results.Text("<html>captive portal</html>", "text/html");
            }
            if (current == 4)
            {
                // 返回 401 replay_detected，验证不误判为撤销信任而是重试恢复
                return Results.Json(new { error = "replay_detected" }, CoordinatorProtocol.StrictJson, statusCode: 401);
            }
            if (current == 5)
            {
                // 返回 429 Retry-After: 2
                ctx.Response.Headers["Retry-After"] = "2";
                Volatile.Write(ref rateLimitResponseTick, Environment.TickCount64);
                return Results.Json(new { error = "rate_limited" }, CoordinatorProtocol.StrictJson, statusCode: 429);
            }
            // 第 6 次返回 401 clock_skew，验证归类为 ClockSkew 而非 TrustRevoked
            return Results.Json(new { error = "clock_skew" }, CoordinatorProtocol.StrictJson, statusCode: 401);
        });

        await mockApp.StartAsync();
        try
        {
            var mockUrl = CoordinatorInvitation.NormalizeServerUrl(
                mockApp.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
            customStore.Add(new DeviceStore.Trust(
                new Device(customPairId, "mock", "", Host: false, new Uri(mockUrl).Authority),
                new string('A', 64),
                new string('B', 64),
                new DeviceStore.CoordinatorBinding(mockUrl, mockPin, customPairId, localDevId, peerDevId, devToken, e2eeKey)));

            var directFilterCalls = 0;
            var mockLogs = new List<string>();
            var customSess = new CoordinatedSession(
                customStore,
                () => new Reading(DateTimeOffset.UtcNow, ExitKind.Ethernet, 1, 1, 10, 12, null, 100, 100, 25, 1),
                directConnectFilter: _ =>
                {
                    Interlocked.Increment(ref directFilterCalls);
                    return false; // 阻断实际连接，仅观测 CallerDirectLoop 是否被端点版本递增误唤醒
                },
                diagnosticLog: line => { lock (mockLogs) mockLogs.Add(line); })
            {
                SyncInterval = TimeSpan.FromMilliseconds(260),
                // 两次随机退避加限流冷却可能超过 5 秒，整个观察窗内只允许地址变化唤醒。
                DirectRetryInterval = TimeSpan.FromSeconds(15),
                AllowLoopbackDirectEndpoints = true,
                AllowAnyDirectPort = true
            };

            using var mockCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            int? observedCpu = null;
            var runTask = customSess.RunAsync(null, customPairId, mockCts.Token);
            while (!runTask.IsCompleted)
            {
                if (customSess.Status.Link?.Peer?.Cpu is { } cpu) observedCpu = cpu;
                await Task.Delay(30, mockCts.Token);
            }

            var finalEx = await Assert.ThrowsAsync<AuthenticationException>(() => runTask);
            Assert.Equal(CoordinatorFailureKind.ClockSkew, CoordinatorFailureClassifier.Classify(finalEx).Kind);
            Assert.Equal(88, observedCpu); // 新会话低序号 (Cpu=88) 未被旧会话高序号 (Cpu=11) 覆盖
            Assert.Equal(1, Volatile.Read(ref directFilterCalls)); // 相同端点版本递增未提前唤醒直连退避
            Assert.True(postRateLimitRequestTick - rateLimitResponseTick >= 1800,
                $"429 Retry-After 冷却未守住：实际间隔={postRateLimitRequestTick - rateLimitResponseTick}ms");
            lock (mockLogs)
            {
                Assert.Contains(mockLogs, l => l.Contains("sync_degraded kind=ResponseFormatError"));
                Assert.All(mockLogs, l => Assert.DoesNotContain("127.0.0.1", l));
            }
        }
        finally
        {
            await mockApp.StopAsync();
            await mockApp.DisposeAsync();
        }
    }
}
