using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;

namespace NetGuardian.Core.PeerDiagnostics;

public sealed class CoordinatorApiException(
    HttpStatusCode statusCode,
    string errorCode,
    string message,
    int? retryAfterSeconds = null) : Exception(message)
{
    public HttpStatusCode StatusCode { get; } = statusCode;
    public string ErrorCode { get; } = errorCode;
    public int? RetryAfterSeconds { get; } = retryAfterSeconds;
}

/// <summary>协调节点 HTTPS 客户端：强制 TLS 1.2/1.3、禁止重定向、总超时覆盖正文读取并附带防重放头。</summary>
public sealed class CoordinatorHttpClient : IDisposable
{
    private sealed record ErrorBody(string? Error);
    private readonly HttpClient _http;
    private readonly SocketsHttpHandler _handler;
    private readonly TimeSpan _requestTimeout;
    internal Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.UtcNow;
    public string ServerUrl { get; }
    public string ServerHost { get; }

    public static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan MaxConnectTimeout = TimeSpan.FromSeconds(6);
    public static readonly TimeSpan DefaultSyncRequestTimeout = TimeSpan.FromSeconds(7);
    public static readonly TimeSpan MaxSyncConnectTimeout = TimeSpan.FromSeconds(4.5);
    public static readonly TimeSpan DefaultPooledConnectionIdleTimeout = TimeSpan.FromSeconds(20);

    public CoordinatorHttpClient(
        string serverUrl,
        string? serverCertPin = null,
        TimeSpan? timeout = null,
        IPEndPoint? connectOverride = null,
        TimeSpan? connectTimeout = null)
    {
        ServerUrl = CoordinatorInvitation.NormalizeServerUrl(serverUrl);
        ServerHost = new Uri(ServerUrl, UriKind.Absolute).Authority;
        var pin = CoordinatorInvitation.NormalizeOptionalPin(serverCertPin);
        _requestTimeout = timeout ?? DefaultRequestTimeout;
        var effectiveConnectTimeout = connectTimeout ?? (_requestTimeout < MaxConnectTimeout ? _requestTimeout : MaxConnectTimeout);
        if (effectiveConnectTimeout > _requestTimeout) effectiveConnectTimeout = _requestTimeout;

        _handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = effectiveConnectTimeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = DefaultPooledConnectionIdleTimeout,
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                AllowRenegotiation = false,
                RemoteCertificateValidationCallback = (_, cert, _, errors) =>
                {
                    if (cert == null) return false;
                    if (pin != null)
                        return string.Equals(DirectSession.Pin(cert), pin, StringComparison.OrdinalIgnoreCase);
                    return errors == SslPolicyErrors.None;
                }
            }
        };
        if (connectOverride != null)
        {
            _handler.UseProxy = false;
            _handler.ConnectCallback = async (_, ct) =>
            {
                var socket = new Socket(connectOverride.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(connectOverride, ct).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            };
        }

        _http = new HttpClient(_handler, disposeHandler: true)
        {
            BaseAddress = new Uri(ServerUrl + "/", UriKind.Absolute),
            Timeout = Timeout.InfiniteTimeSpan // 由每次请求的联合 CTS 统一控制头+正文总超时
        };
    }

    public Task<HealthResponse> GetHealthAsync(CancellationToken token) =>
        SendAsync<HealthResponse>(HttpMethod.Get, "healthz", null, null, attachReplayHeaders: false, token);

    public Task<CreateInviteResponse> CreateInvitationAsync(string adminToken, int ttlSeconds, CancellationToken token) =>
        SendAsync<CreateInviteResponse>(HttpMethod.Post, "api/v1/admin/invitations",
            new CreateInviteRequest(ttlSeconds), adminToken, attachReplayHeaders: true, token);

    public Task<ListPairsResponse> ListPairsAsync(
        string adminToken,
        CancellationToken token,
        int offset = 0,
        int limit = CoordinatorProtocol.DefaultPairsPageLimit) =>
        SendAsync<ListPairsResponse>(HttpMethod.Get, $"api/v1/admin/pairs?offset={Math.Max(0, offset)}&limit={Math.Clamp(limit, 1, CoordinatorProtocol.MaxPairsPageLimit)}",
            null, adminToken, attachReplayHeaders: true, token);

    public Task<RevokeResponse> AdminRevokePairAsync(string adminToken, Guid pairId, CancellationToken token) =>
        SendAsync<RevokeResponse>(HttpMethod.Post, $"api/v1/admin/pairs/{pairId:N}/revoke",
            new { }, adminToken, attachReplayHeaders: true, token);

    public Task<RevokeResponse> AdminCancelInvitationAsync(string adminToken, Guid inviteId, CancellationToken token) =>
        SendAsync<RevokeResponse>(HttpMethod.Delete, $"api/v1/admin/invitations/{inviteId:N}",
            null, adminToken, attachReplayHeaders: true, token);

    public Task<JoinPairingResponse> JoinPairingAsync(JoinPairingRequest request, CancellationToken token) =>
        SendAsync<JoinPairingResponse>(HttpMethod.Post, "api/v1/pairings/join", request, null, attachReplayHeaders: true, token);

    public Task<PairingStatusResponse> GetPairingStatusAsync(Guid inviteId, string slotToken, CancellationToken token) =>
        SendAsync<PairingStatusResponse>(HttpMethod.Get, $"api/v1/pairings/{inviteId:N}/status",
            null, slotToken, attachReplayHeaders: true, token);

    public Task<ConfirmPairingResponse> ConfirmPairingAsync(Guid inviteId, string slotToken, ConfirmPairingRequest request, CancellationToken token) =>
        SendAsync<ConfirmPairingResponse>(HttpMethod.Post, $"api/v1/pairings/{inviteId:N}/confirm",
            request, slotToken, attachReplayHeaders: true, token);

    public Task<SyncPairResponse> SyncPairAsync(Guid pairId, string deviceToken, SyncPairRequest request, CancellationToken token) =>
        SendAsync<SyncPairResponse>(HttpMethod.Post, $"api/v1/pairs/{pairId:N}/sync",
            request, deviceToken, attachReplayHeaders: true, token);

    public Task PostSummaryAsync(Guid pairId, string deviceToken, EncryptedSummaryEnvelope envelope, CancellationToken token) =>
        SendAsync<RevokeResponse>(HttpMethod.Post, $"api/v1/pairs/{pairId:N}/summaries",
            envelope, deviceToken, attachReplayHeaders: true, token);

    public Task<SummaryListResponse> GetSummariesAsync(Guid pairId, string deviceToken, CancellationToken token) =>
        SendAsync<SummaryListResponse>(HttpMethod.Get, $"api/v1/pairs/{pairId:N}/summaries",
            null, deviceToken, attachReplayHeaders: true, token);

    public Task<RevokeResponse> RevokePairAsync(Guid pairId, string deviceToken, CancellationToken token) =>
        SendAsync<RevokeResponse>(HttpMethod.Post, $"api/v1/pairs/{pairId:N}/revoke",
            new { }, deviceToken, attachReplayHeaders: true, token);

    private async Task<T> SendAsync<T>(
        HttpMethod method,
        string path,
        object? payload,
        string? bearerToken,
        bool attachReplayHeaders,
        CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(_requestTimeout);
        var ct = deadline.Token;

        using var request = new HttpRequestMessage(method, path);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrEmpty(bearerToken))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        if (attachReplayHeaders)
        {
            request.Headers.Add("X-NG-Timestamp", Clock().ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));
            request.Headers.Add("X-NG-Nonce", Convert.ToHexString(RandomNumberGenerator.GetBytes(16)));
        }
        if (payload != null)
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(payload, CoordinatorProtocol.StrictJson);
            if (json.Length > CoordinatorProtocol.MaxRequestBodyBytes)
                throw new InvalidDataException("请求体超出限制。");
            request.Content = new ByteArrayContent(json);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        }

        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var body = await ReadBoundedAsync(response.Content, CoordinatorProtocol.MaxResponseBodyBytes, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var errorCode = TryReadErrorCode(body) ?? response.StatusCode.ToString();
                int? retryAfter = null;
                if (response.Headers.RetryAfter?.Delta is { } delta)
                    retryAfter = (int)Math.Clamp(Math.Ceiling(delta.TotalSeconds), 1, 60);
                else if (response.Headers.TryGetValues("Retry-After", out var vals) &&
                         int.TryParse(vals.FirstOrDefault(), out var secs))
                    retryAfter = Math.Clamp(secs, 1, 60);

                throw new CoordinatorApiException(response.StatusCode, errorCode,
                    $"协调节点拒绝请求（{(int)response.StatusCode}: {errorCode}）。", retryAfter);
            }
            try
            {
                return JsonSerializer.Deserialize<T>(body, CoordinatorProtocol.StrictJson)
                    ?? throw new InvalidDataException("协调节点返回空响应。");
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException("协调节点返回了无效的 JSON 响应。", ex);
            }
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
        {
            throw new TaskCanceledException(
                $"协调节点请求超时（>{_requestTimeout.TotalSeconds:0.#} 秒）。",
                new TimeoutException($"Coordinator request timed out after {_requestTimeout.TotalSeconds:0.#}s.", ex));
        }
        catch (IOException ex) when (!token.IsCancellationRequested)
        {
            throw new HttpRequestException("与协调节点通信中断。", ex);
        }
    }

    private static string? TryReadErrorCode(byte[] body)
    {
        if (body.Length == 0) return null;
        try { return JsonSerializer.Deserialize<ErrorBody>(body, CoordinatorProtocol.StrictJson)?.Error; }
        catch { return null; }
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, int limit, CancellationToken token)
    {
        if (content.Headers.ContentLength is > 0 and var declared && declared > limit)
            throw new InvalidDataException("协调节点响应超出大小上限。");
        await using var stream = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        var total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(chunk, token).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > limit) throw new InvalidDataException("协调节点响应超出大小上限。");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    public void Dispose() => _http.Dispose();
}

/// <summary>实现 IPeerCoordinator，按已保存信任从自建协调节点拉取并端到端验签对端候选直连端点。</summary>
public sealed class CoordinatorEndpointResolver(
    DeviceStore store,
    int expectedDirectPort = CoordinatorProtocol.DefaultDirectPort,
    bool allowLoopback = false,
    bool allowAnyPort = false) : IPeerCoordinator
{
    public async Task<IReadOnlyList<IPEndPoint>> ResolveAsync(Guid device, CancellationToken token)
    {
        var trust = store.Get(device);
        var binding = trust.Coordinator ?? throw new InvalidOperationException("该设备未绑定协调节点。");
        using var client = new CoordinatorHttpClient(binding.ServerUrl, binding.ServerCertPin);
        var response = await client.SyncPairAsync(binding.PairId, binding.CoordinatorToken,
            new SyncPairRequest(null, null, false), token).ConfigureAwait(false);
        if (response.PeerEndpoints == null) return [];
        try
        {
            var (endpoints, _) = PeerSummaryCrypto.DecryptEndpoints(
                binding.E2eeKeyHex,
                binding.PairId,
                binding.PeerDeviceId,
                binding.LocalDeviceId,
                response.PeerEndpoints,
                DateTimeOffset.UtcNow,
                expectedDirectPort,
                allowLoopback,
                allowAnyPort);
            return endpoints;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or InvalidDataException or JsonException)
        {
            return [];
        }
    }
}
