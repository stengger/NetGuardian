using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace NetGuardian.Core.PeerDiagnostics;

/// <summary>
/// 经用户自建单协调节点配对与重连的会话：
/// - 配对阶段通过 ECDH P-256 端到端协商 6 位核对码、直连令牌与摘要密钥，双方确认后保存信任；
/// - 必须先获得协调节点当前有效授权租约，才允许开放直连监听、接受直连或发起新直连；失联过期后自动停止新直连；
/// - 候选端点经端到端 AES-256-GCM 认证并绑定配对、方向与有效期，正式默认仅允许诊断端口且排除回环/链路本地地址；
/// - 直连不可达时仅通过合并同步交换端到端加密的固定字段诊断摘要，绝不用节点延迟代替直连 RTT。
/// </summary>
public sealed class CoordinatedSession(
    DeviceStore store,
    Func<Reading?> latest,
    int directPort = CoordinatorProtocol.DefaultDirectPort,
    Func<string[]>? localAddresses = null,
    Func<int?>? directListenPort = null,
    Func<IPEndPoint, bool>? directConnectFilter = null)
{
    private readonly Func<string[]> _localAddresses = localAddresses ?? DefaultLocalAddresses;
    private readonly Func<int?> _directListenPort = directListenPort ?? (() => directPort);
    private readonly Func<IPEndPoint, bool>? _directConnectFilter = directConnectFilter;
    private readonly SummaryReplayGuard _summaryReplay = new();
    private readonly SummaryReplayGuard _endpointReplay = new();
    private readonly Guid _summarySessionId = Guid.NewGuid();
    private readonly Guid _endpointSessionId = Guid.NewGuid();
    private readonly object _stateGate = new();
    private volatile PeerStatus _status = new(PeerPhase.Idle);
    private volatile TaskCompletionSource<bool>? _decision;
    private volatile string? _coordinatorHost;
    private volatile bool _directActive;
    private Link? _directLink;
    private long _lastDirectPulse;
    private Reading? _summaryReading;
    private long _lastSummaryAt;
    private IPEndPoint[] _peerEndpoints = [];
    private DateTimeOffset _peerEndpointsExpiresAtUtc;
    private long _peerEndpointsVersion;
    private long _authLeaseExpiresAtTick;
    private int _boundListenPort;
    private int _started;

    /// <summary>仅摘要模式下的单次合并同步间隔（默认 2 秒，单端 30 次/分，同 IP 双端 60 次/分）。</summary>
    public TimeSpan SyncInterval { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>已直连模式下的租约续期与端点保活间隔。</summary>
    public TimeSpan DirectSyncInterval { get; init; } = TimeSpan.FromSeconds(6);
    /// <summary>配对等待轮询间隔。</summary>
    public TimeSpan PairingPollInterval { get; init; } = TimeSpan.FromSeconds(1);
    /// <summary>直连重试基础间隔。</summary>
    public TimeSpan DirectRetryInterval { get; init; } = TimeSpan.FromSeconds(4);
    public TimeSpan DirectConnectTimeout { get; init; } = TimeSpan.FromMilliseconds(2200);
    public TimeSpan RequestTimeout { get; init; } = CoordinatorHttpClient.DefaultRequestTimeout;
    /// <summary>配对阶段遇到瞬时超时或网络波动时的最大重试次数（不含首次请求；证书错误与业务拒绝绝不重试）。</summary>
    public int PairingTransientRetries { get; init; } = 2;
    /// <summary>配对阶段瞬时重试的基础退避间隔。</summary>
    public TimeSpan PairingRetryDelay { get; init; } = TimeSpan.FromSeconds(1);
    /// <summary>默认禁止回环直连候选；仅在受控回环测试中显式启用。</summary>
    public bool AllowLoopbackDirectEndpoints { get; init; }
    /// <summary>默认仅允许诊断端口（48736）；仅在受控测试中允许临时动态端口。</summary>
    public bool AllowAnyDirectPort { get; init; }

    private bool HasValidAuthLease => Environment.TickCount64 < Interlocked.Read(ref _authLeaseExpiresAtTick);

    public PeerStatus Status
    {
        get
        {
            var current = _status;
            if (current.Phase is PeerPhase.Idle or PeerPhase.Confirm or PeerPhase.Waiting or PeerPhase.Ended)
                return current;

            var now = Environment.TickCount64;
            if (!HasValidAuthLease)
            {
                return current.Phase is PeerPhase.Connected or PeerPhase.SummaryOnly
                    ? new(PeerPhase.Retrying, CoordinatorHost: _coordinatorHost)
                    : current;
            }

            lock (_stateGate)
            {
                if (_directActive && _directLink != null && now - _lastDirectPulse <= 3000)
                    return new(PeerPhase.Connected, Link: _directLink, CoordinatorHost: _coordinatorHost);

                var summaryWindowMs = (long)Math.Clamp(SyncInterval.TotalMilliseconds * 4.5, 6000, 15000);
                if (_summaryReading != null && now - _lastSummaryAt <= summaryWindowMs)
                    return new(PeerPhase.SummaryOnly,
                        Link: new(_summaryReading, null, null, null, false, LinkMode.SummaryOnly),
                        CoordinatorHost: _coordinatorHost);
            }

            return current.Phase is PeerPhase.Connected or PeerPhase.SummaryOnly
                ? new(PeerPhase.Retrying, CoordinatorHost: _coordinatorHost)
                : current;
        }
    }

    public bool Confirm(string code, bool accept) =>
        _status is { Phase: PeerPhase.Confirm } status && status.Code == code && _decision?.TrySetResult(accept) == true;

    /// <summary>先可靠完成本机 DPAPI 撤销，再返回限时通知协调节点的回调；本机写盘失败时抛出异常且不误报。</summary>
    public static Func<CancellationToken, Task<bool>>? RevokeLocalAndPrepareRemote(DeviceStore store, Guid deviceId)
    {
        var binding = store.TryGetCoordinatorBinding(deviceId);
        store.Revoke(deviceId);
        return binding == null ? null : ct => TryRevokeBindingAsync(binding, ct);
    }

    public static async Task<bool> TryRevokeRemoteAsync(DeviceStore store, Guid deviceId, CancellationToken token)
    {
        var binding = store.TryGetCoordinatorBinding(deviceId);
        return binding != null && await TryRevokeBindingAsync(binding, token).ConfigureAwait(false);
    }

    internal static async Task<bool> TryRevokeBindingAsync(DeviceStore.CoordinatorBinding binding, CancellationToken token)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(4.5));
            using var client = new CoordinatorHttpClient(binding.ServerUrl, binding.ServerCertPin, TimeSpan.FromSeconds(4));
            await client.RevokePairAsync(binding.PairId, binding.CoordinatorToken, timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or CoordinatorApiException or OperationCanceledException or IOException or AuthenticationException or FormatException)
        {
            return false;
        }
    }

    public async Task RunAsync(string? invitation, Guid? knownDeviceId, CancellationToken token)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) throw new InvalidOperationException();
        try
        {
            DeviceStore.Trust trust;
            if (knownDeviceId.HasValue)
            {
                trust = store.Get(knownDeviceId.Value);
                if (trust.Coordinator == null)
                    throw new InvalidOperationException("所选设备不是协调节点配对设备。");
                _coordinatorHost = new Uri(trust.Coordinator.ServerUrl, UriKind.Absolute).Authority;
            }
            else
            {
                var parsed = CoordinatorInvitation.Parse(invitation ?? "");
                _coordinatorHost = parsed.ServerHost;
                trust = await PairAsync(parsed, token).ConfigureAwait(false);
            }

            await RunCoordinatedAsync(trust, token).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Exchange(ref _authLeaseExpiresAtTick, 0);
            _decision = null;
            _directActive = false;
            _status = new(PeerPhase.Ended, CoordinatorHost: _coordinatorHost);
        }
    }

    private async Task<DeviceStore.Trust> PairAsync(CoordinatorInvitation invitation, CancellationToken token)
    {
        using var cert = store.Identity();
        var myCertPin = DirectSession.Pin(cert);
        using var ecdh = PeerKeyAgreement.CreateEphemeral();
        var myPub = PeerKeyAgreement.ExportPublicKeyBase64(ecdh);
        using var client = new CoordinatorHttpClient(invitation.ServerUrl, invitation.ServerCertPin, RequestTimeout);

        _status = new(PeerPhase.Connecting, CoordinatorHost: invitation.ServerHost);
        var joined = await RunPairingRequestAsync(
            ct => client.JoinPairingAsync(new JoinPairingRequest(
                invitation.InviteId,
                invitation.InviteSecret,
                myCertPin,
                myPub,
                []), ct),
            token,
            Math.Max(0, PairingTransientRetries),
            "协调节点拒绝邀请").ConfigureAwait(false);

        if (joined.SlotIndex is not (0 or 1) || joined.PairId == Guid.Empty || joined.DeviceId == Guid.Empty ||
            string.IsNullOrWhiteSpace(joined.SlotToken))
            throw new AuthenticationException("协调节点返回无效配对信息。");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        var remaining = joined.ExpiresAtUtc - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
            throw CreateInviteExpiredException();
        deadline.CancelAfter(remaining > TimeSpan.FromMinutes(15) ? TimeSpan.FromMinutes(15) : remaining);
        var ct = deadline.Token;

        try
        {
            // 等待对端加入同一邀请（默认每秒轮询，避免等待阶段触发限流）。
            PairingStatusResponse peerReady;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                peerReady = await PollStatusSafeAsync(client, invitation.InviteId, joined.SlotToken, ct).ConfigureAwait(false);
                if (peerReady.State == "ready_to_confirm") break;
                if (peerReady.State == "expired") throw CreateInviteExpiredException();
                if (peerReady.State == "rejected") throw CreatePairingRejectedException("对端已取消配对。");
                _status = new(PeerPhase.Waiting, CoordinatorHost: invitation.ServerHost);
                await Task.Delay(PairingPollInterval, ct).ConfigureAwait(false);
            }

            if (string.IsNullOrWhiteSpace(peerReady.PeerCertPin) ||
                string.IsNullOrWhiteSpace(peerReady.PeerEcdhPublicKeyBase64) ||
                peerReady.PeerDeviceId is not { } peerDeviceId || peerDeviceId == Guid.Empty)
                throw new AuthenticationException("对端配对信息不完整。");

            var derived = PeerKeyAgreement.Derive(ecdh, myCertPin, peerReady.PeerCertPin, peerReady.PeerEcdhPublicKeyBase64, invitation.InviteId);
            _decision = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _status = new(PeerPhase.Confirm, derived.SasCode, CoordinatorHost: invitation.ServerHost);

            using var watchPeerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var peerWatch = WatchRemoteAbortAsync(client, invitation.InviteId, joined.SlotToken, watchPeerCts.Token);
            var localDecision = _decision.Task.WaitAsync(ct);
            var first = await Task.WhenAny(localDecision, peerWatch).ConfigureAwait(false);
            if (first == peerWatch)
            {
                _decision = null;
                await peerWatch.ConfigureAwait(false);
                throw CreatePairingRejectedException("对端已拒绝或邀请已过期。");
            }

            watchPeerCts.Cancel();
            try { await peerWatch.ConfigureAwait(false); } catch (OperationCanceledException) { }

            var accepted = await localDecision.ConfigureAwait(false);
            _decision = null;
            _status = new(PeerPhase.Waiting, CoordinatorHost: invitation.ServerHost);

            var confirmResponse = await RunPairingRequestAsync(
                reqCt => client.ConfirmPairingAsync(invitation.InviteId, joined.SlotToken,
                    new ConfirmPairingRequest(accepted, accepted ? derived.SasCommitmentHex : null), reqCt),
                ct,
                accepted ? Math.Max(0, PairingTransientRetries) : Math.Min(1, Math.Max(0, PairingTransientRetries)),
                "配对确认未通过").ConfigureAwait(false);

            if (confirmResponse.State == "expired")
                throw CreateInviteExpiredException();
            if (!accepted || confirmResponse.State == "rejected")
                throw CreatePairingRejectedException("双方未完成确认，未保存设备信任。");

            var coordinatorToken = confirmResponse.CoordinatorToken;
            while (string.IsNullOrWhiteSpace(coordinatorToken))
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(PairingPollInterval, ct).ConfigureAwait(false);
                var status = await PollStatusSafeAsync(client, invitation.InviteId, joined.SlotToken, ct).ConfigureAwait(false);
                if (status.State == "confirmed")
                {
                    if (!string.IsNullOrWhiteSpace(status.CoordinatorToken))
                    {
                        coordinatorToken = status.CoordinatorToken;
                        break;
                    }
                    throw new AuthenticationException("配对确认凭证在传输中丢失，请重新生成邀请并配对。",
                        new CoordinatorApiException(HttpStatusCode.Gone, "token_lost", "配对确认凭证在传输中丢失。"));
                }
                if (status.State == "expired") throw CreateInviteExpiredException();
                if (status.State == "rejected") throw CreatePairingRejectedException("对端未确认。");
            }

            var isHost = joined.SlotIndex == 0;
            var binding = new DeviceStore.CoordinatorBinding(
                invitation.ServerUrl,
                invitation.ServerCertPin,
                joined.PairId,
                joined.DeviceId,
                peerDeviceId,
                coordinatorToken,
                derived.E2eeKeyHex);
            var device = new Device(joined.PairId, joined.PairId.ToString("N")[..8], "", isHost, invitation.ServerHost);
            var trust = new DeviceStore.Trust(device, CoordinatorInvitation.NormalizeHex(peerReady.PeerCertPin, 64, "peerCertPin"),
                derived.DirectTokenHex, binding);
            token.ThrowIfCancellationRequested();
            store.Add(trust);
            return trust;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw CreateInviteExpiredException();
        }
    }

    private Task<PairingStatusResponse> PollStatusSafeAsync(
        CoordinatorHttpClient client, Guid inviteId, string slotToken, CancellationToken token) =>
        RunPairingRequestAsync(
            ct => client.GetPairingStatusAsync(inviteId, slotToken, ct),
            token,
            Math.Max(3, Math.Max(0, PairingTransientRetries)),
            "协调节点配对状态异常");

    private async Task<T> RunPairingRequestAsync<T>(
        Func<CancellationToken, Task<T>> action,
        CancellationToken token,
        int maxTransientRetries,
        string apiFailurePrefix)
    {
        var rateLimitRetries = 0;
        var transportRetries = 0;
        while (true)
        {
            try
            {
                return await action(token).ConfigureAwait(false);
            }
            catch (CoordinatorApiException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests && rateLimitRetries++ < 4)
            {
                await Task.Delay(TimeSpan.FromSeconds(ex.RetryAfterSeconds ?? 2), token).ConfigureAwait(false);
            }
            catch (CoordinatorApiException ex)
            {
                throw new AuthenticationException($"{apiFailurePrefix}（{ex.ErrorCode}）。", ex);
            }
            catch (Exception ex) when (transportRetries < maxTransientRetries &&
                CoordinatorFailureClassifier.IsTransientPairingTransportError(ex, token))
            {
                transportRetries++;
                var baseMs = Math.Max(10, PairingRetryDelay.TotalMilliseconds);
                var delayMs = Math.Min(3000, baseMs * transportRetries);
                await Task.Delay(TimeSpan.FromMilliseconds(delayMs), token).ConfigureAwait(false);
            }
        }
    }

    private static AuthenticationException CreateInviteExpiredException() =>
        new("配对邀请已过期。", new CoordinatorApiException(HttpStatusCode.Gone, "invite_expired", "配对邀请已过期。"));

    private static AuthenticationException CreatePairingRejectedException(string message) =>
        new(message, new CoordinatorApiException(HttpStatusCode.Conflict, "pairing_rejected", message));

    private async Task WatchRemoteAbortAsync(CoordinatorHttpClient client, Guid inviteId, string slotToken, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            await Task.Delay(PairingPollInterval, token).ConfigureAwait(false);
            var status = await PollStatusSafeAsync(client, inviteId, slotToken, token).ConfigureAwait(false);
            if (status.State == "expired")
                throw CreateInviteExpiredException();
            if (status.State == "rejected")
                throw CreatePairingRejectedException("对端已拒绝或取消配对。");
        }
    }

    private async Task RunCoordinatedAsync(DeviceStore.Trust trust, CancellationToken token)
    {
        var binding = trust.Coordinator!;
        var isHost = trust.Device.Host;
        using var cert = isHost ? store.Identity() : null;
        using var client = new CoordinatorHttpClient(binding.ServerUrl, binding.ServerCertPin, RequestTimeout);
        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var endpointSignal = new SemaphoreSlim(0, 1);
        using var syncSignal = new SemaphoreSlim(0, 1);
        using var authSignal = new SemaphoreSlim(0, 1);

        void OnNetworkChanged(object? sender, EventArgs e) => ReleaseOnce(syncSignal);
        var subscribedNetworkChange = false;
        try
        {
            NetworkChange.NetworkAddressChanged += OnNetworkChanged;
            subscribedNetworkChange = true;
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException) { }

        _status = new(PeerPhase.Connecting, CoordinatorHost: _coordinatorHost);

        try
        {
            var syncTask = CoordinatorSyncLoopAsync(client, trust, binding, endpointSignal, syncSignal, authSignal, sessionCts);
            var directTask = isHost
                ? HostDirectLoopAsync(trust, cert!, syncSignal, authSignal, sessionCts.Token)
                : CallerDirectLoopAsync(trust, endpointSignal, syncSignal, authSignal, sessionCts.Token);

            var finished = await Task.WhenAny(syncTask, directTask).ConfigureAwait(false);
            sessionCts.Cancel();
            try { await Task.WhenAll(syncTask, directTask).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (OperationCanceledException) when (finished.IsFaulted)
            {
                await finished.ConfigureAwait(false);
            }
            if (finished.IsFaulted) await finished.ConfigureAwait(false);
        }
        finally
        {
            if (subscribedNetworkChange)
            {
                try { NetworkChange.NetworkAddressChanged -= OnNetworkChanged; }
                catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException) { }
            }
        }
    }

    private async Task CoordinatorSyncLoopAsync(
        CoordinatorHttpClient client,
        DeviceStore.Trust trust,
        DeviceStore.CoordinatorBinding binding,
        SemaphoreSlim endpointSignal,
        SemaphoreSlim syncSignal,
        SemaphoreSlim authSignal,
        CancellationTokenSource sessionCts)
    {
        var token = sessionCts.Token;
        long summarySequence = 0;
        long endpointSequence = 0;
        DateTimeOffset lastSentReadingAt = default;
        var syncFailures = 0;

        while (!token.IsCancellationRequested)
        {
            // 每次同步前核对本地信任未被撤销。
            _ = store.Get(trust.Device.Id);

            int? retryAfterHint = null;
            try
            {
                var nowUtc = DateTimeOffset.UtcNow;
                EncryptedEndpointsEnvelope? endpointEnvelope = null;
                if (trust.Device.Host && HasValidAuthLease)
                {
                    var endpoints = BuildPublishedEndpoints();
                    endpointEnvelope = PeerSummaryCrypto.EncryptEndpoints(
                        binding.E2eeKeyHex,
                        binding.PairId,
                        binding.LocalDeviceId,
                        binding.PeerDeviceId,
                        _endpointSessionId,
                        ++endpointSequence,
                        endpoints,
                        nowUtc,
                        TimeSpan.FromSeconds(30));
                }

                EncryptedSummaryEnvelope? summaryEnvelope = null;
                if (!_directActive)
                {
                    var localSample = latest();
                    if (localSample is { Valid: true } &&
                        localSample.At != lastSentReadingAt &&
                        (nowUtc - localSample.At).Duration() <= TimeSpan.FromSeconds(5))
                    {
                        summaryEnvelope = PeerSummaryCrypto.Encrypt(
                            binding.E2eeKeyHex,
                            binding.PairId,
                            binding.LocalDeviceId,
                            binding.PeerDeviceId,
                            _summarySessionId,
                            ++summarySequence,
                            localSample,
                            nowUtc);
                        lastSentReadingAt = localSample.At;
                    }
                }

                // 单次合并同步：上报加密候选端点 + 上报/拉取加密诊断摘要 + 刷新当前授权租约。
                var response = await client.SyncPairAsync(
                    binding.PairId,
                    binding.CoordinatorToken,
                    new SyncPairRequest(endpointEnvelope, summaryEnvelope, _directActive),
                    token).ConfigureAwait(false);

                var wasAuthorized = HasValidAuthLease;
                var leaseSeconds = Math.Clamp(response.LeaseSeconds > 0 ? response.LeaseSeconds : 20, 10, 45);
                Interlocked.Exchange(ref _authLeaseExpiresAtTick, Environment.TickCount64 + leaseSeconds * 1000L);
                if (!wasAuthorized) ReleaseOnce(authSignal);

                ProcessIncomingEndpoints(binding, response, endpointSignal);
                if (!_directActive)
                    ProcessIncomingSummaries(binding, response.Envelopes);

                // 仅在整轮同步全部成功后才清零失败计数。
                syncFailures = 0;
            }
            catch (CoordinatorApiException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                Interlocked.Exchange(ref _authLeaseExpiresAtTick, 0);
                ClearDirectLink();
                sessionCts.Cancel();
                throw new UnauthorizedAccessException($"协调节点已撤销或拒绝该设备信任（{ex.ErrorCode}）。", ex);
            }
            catch (CoordinatorApiException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
            {
                syncFailures++;
                retryAfterHint = ex.RetryAfterSeconds ?? Math.Min(15, 2 * syncFailures);
            }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                ex is HttpRequestException or CoordinatorApiException or TaskCanceledException or IOException or InvalidDataException)
            {
                syncFailures++;
            }

            // 租约过期时立即清除过期候选与直连标记。
            if (!HasValidAuthLease)
            {
                lock (_stateGate)
                {
                    _peerEndpoints = [];
                    _peerEndpointsExpiresAtUtc = default;
                }
            }

            TimeSpan wait;
            if (retryAfterHint.HasValue)
            {
                wait = TimeSpan.FromSeconds(Math.Clamp(retryAfterHint.Value, 1, 30));
            }
            else if (syncFailures > 0)
            {
                wait = TimeSpan.FromMilliseconds(Math.Min(12000, 1500 * Math.Min(8, syncFailures)));
            }
            else
            {
                wait = _directActive ? DirectSyncInterval : SyncInterval;
            }

            try { await syncSignal.WaitAsync(wait, token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        }
    }

    private void ProcessIncomingEndpoints(
        DeviceStore.CoordinatorBinding binding,
        SyncPairResponse response,
        SemaphoreSlim endpointSignal)
    {
        var nowUtc = DateTimeOffset.UtcNow;
        IPEndPoint[] nextEndpoints = [];
        DateTimeOffset nextExpires = default;

        if (response.PeerEndpoints != null)
        {
            var isNewerVersion = response.PeerEndpointsVersion != _peerEndpointsVersion;
            try
            {
                var (decrypted, expiresAt) = PeerSummaryCrypto.DecryptEndpoints(
                    binding.E2eeKeyHex,
                    binding.PairId,
                    binding.PeerDeviceId,
                    binding.LocalDeviceId,
                    response.PeerEndpoints,
                    nowUtc,
                    directPort,
                    AllowLoopbackDirectEndpoints,
                    AllowAnyDirectPort);

                if (isNewerVersion && !_endpointReplay.TryAccept(response.PeerEndpoints.SessionId, response.PeerEndpoints.Sequence))
                    return;

                nextEndpoints = decrypted;
                nextExpires = expiresAt;
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException or InvalidDataException or System.Text.Json.JsonException)
            {
                // 丢弃被协调节点篡改、过期、错向或伪造的候选端点信封。
                nextEndpoints = [];
                nextExpires = default;
            }
        }

        var changed = false;
        lock (_stateGate)
        {
            if (response.PeerEndpointsVersion != _peerEndpointsVersion || !EndpointsEqual(_peerEndpoints, nextEndpoints))
            {
                _peerEndpoints = nextEndpoints;
                _peerEndpointsVersion = response.PeerEndpointsVersion;
                changed = true;
            }
            _peerEndpointsExpiresAtUtc = nextExpires;
        }
        if (changed) ReleaseOnce(endpointSignal);
    }

    private void ProcessIncomingSummaries(DeviceStore.CoordinatorBinding binding, EncryptedSummaryEnvelope[] envelopes)
    {
        if (envelopes.Length == 0) return;
        var now = DateTimeOffset.UtcNow;
        Reading? newest = null;
        foreach (var env in envelopes.OrderBy(e => e.Sequence))
        {
            try
            {
                var reading = PeerSummaryCrypto.Decrypt(
                    binding.E2eeKeyHex,
                    binding.PairId,
                    binding.PeerDeviceId,
                    binding.LocalDeviceId,
                    env,
                    now,
                    TimeSpan.FromSeconds(15));
                if (_summaryReplay.TryAccept(env.SessionId, env.Sequence))
                    newest = reading;
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException or InvalidDataException or System.Text.Json.JsonException)
            {
                // 忽略损坏、过期、篡改或重放的密文摘要。
            }
        }

        if (newest != null)
        {
            lock (_stateGate)
            {
                _summaryReading = newest;
                _lastSummaryAt = Environment.TickCount64;
            }
            if (!_directActive && HasValidAuthLease)
            {
                _status = new(PeerPhase.SummaryOnly,
                    Link: new(newest, null, null, null, false, LinkMode.SummaryOnly),
                    CoordinatorHost: _coordinatorHost);
            }
        }
    }

    private async Task HostDirectLoopAsync(
        DeviceStore.Trust trust,
        X509Certificate2 certificate,
        SemaphoreSlim syncSignal,
        SemaphoreSlim authSignal,
        CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            // 在收到协调节点当前有效授权租约前，绝不监听或接受任何直连。
            if (!HasValidAuthLease)
            {
                SetBoundPort(0, syncSignal);
                try { await authSignal.WaitAsync(TimeSpan.FromMilliseconds(400), token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                continue;
            }

            var desiredPort = _directListenPort();
            if (desiredPort is null or < 0)
            {
                SetBoundPort(0, syncSignal);
                await Task.Delay(350, token).ConfigureAwait(false);
                continue;
            }

            var addresses = SafeLocalAddresses();
            var bindAddress = addresses.Length > 0 && addresses.All(a => IPAddress.TryParse(a, out var ip) && IPAddress.IsLoopback(ip))
                ? IPAddress.Loopback
                : IPAddress.Any;
            TcpListener? listener = null;
            try
            {
                listener = new TcpListener(bindAddress, desiredPort.Value);
                listener.Start(4);
                var actualPort = ((IPEndPoint)listener.LocalEndpoint).Port;
                SetBoundPort(actualPort, syncSignal);

                while (!token.IsCancellationRequested && HasValidAuthLease)
                {
                    if (_directListenPort() != desiredPort) break;

                    using var pollCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    pollCts.CancelAfter(TimeSpan.FromMilliseconds(400));
                    TcpClient tcp;
                    try { tcp = await listener.AcceptTcpClientAsync(pollCts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested) { continue; }

                    using (tcp)
                    {
                        if (!HasValidAuthLease) break;
                        await HandleHostConnectionAsync(tcp, trust, certificate, desiredPort, syncSignal, token).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is SocketException or IOException)
            {
                SetBoundPort(0, syncSignal);
                await Task.Delay(500, token).ConfigureAwait(false);
            }
            finally
            {
                listener?.Stop();
                SetBoundPort(0, syncSignal);
            }
        }
    }

    private async Task HandleHostConnectionAsync(
        TcpClient tcp,
        DeviceStore.Trust trust,
        X509Certificate2 certificate,
        int? desiredPort,
        SemaphoreSlim syncSignal,
        CancellationToken token)
    {
        using var connCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var monitorTimer = new PeriodicTimer(TimeSpan.FromMilliseconds(350));
        var watchTask = Task.Run(async () =>
        {
            try
            {
                while (await monitorTimer.WaitForNextTickAsync(connCts.Token).ConfigureAwait(false))
                {
                    if (!HasValidAuthLease || _directListenPort() != desiredPort)
                    {
                        connCts.Cancel();
                        break;
                    }
                }
            }
            catch (OperationCanceledException) { }
        });

        try
        {
            tcp.NoDelay = true;
            using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(connCts.Token);
            handshakeCts.CancelAfter(TimeSpan.FromSeconds(6));
            using var tls = new SslStream(tcp.GetStream());
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                AllowRenegotiation = false,
                AllowTlsResume = false
            }, handshakeCts.Token).ConfigureAwait(false);

            if (!HasValidAuthLease) throw new UnauthorizedAccessException("协调节点授权租约已过期。");
            await DirectSession.AuthenticateKnownAsync(tls, host: true, trust.Device.Id, trust.Token, handshakeCts.Token).ConfigureAwait(false);

            var boundPort = ((IPEndPoint)tcp.Client.LocalEndPoint!).Port;
            await DirectSession.RunDirectExchangeAsync(tls, tcp, host: true, boundPort, latest, OnDirectLink, connCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is IOException or SocketException or AuthenticationException or UnauthorizedAccessException or OperationCanceledException or InvalidDataException or FormatException or System.Text.Json.JsonException)
        {
            // 直连失败、租约过期或对端畸形报文后安全退出当前连接，由外层继续按租约状态处理。
        }
        finally
        {
            ClearDirectLink();
            ReleaseOnce(syncSignal);
            connCts.Cancel();
            try { await watchTask.ConfigureAwait(false); } catch { }
        }
    }

    private async Task CallerDirectLoopAsync(
        DeviceStore.Trust trust,
        SemaphoreSlim endpointSignal,
        SemaphoreSlim syncSignal,
        SemaphoreSlim authSignal,
        CancellationToken token)
    {
        var failures = 0;
        while (!token.IsCancellationRequested)
        {
            if (!HasValidAuthLease)
            {
                try { await authSignal.WaitAsync(TimeSpan.FromMilliseconds(400), token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                continue;
            }

            IPEndPoint[] candidates;
            lock (_stateGate)
            {
                candidates = _peerEndpointsExpiresAtUtc > DateTimeOffset.UtcNow ? _peerEndpoints.ToArray() : [];
            }

            var connectedAny = false;
            foreach (var endpoint in candidates)
            {
                if (token.IsCancellationRequested || !HasValidAuthLease) break;
                if (_directConnectFilter != null && !_directConnectFilter(endpoint)) continue;

                using var connCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                using var leaseTimer = new PeriodicTimer(TimeSpan.FromMilliseconds(400));
                var leaseWatch = Task.Run(async () =>
                {
                    try
                    {
                        while (await leaseTimer.WaitForNextTickAsync(connCts.Token).ConfigureAwait(false))
                        {
                            if (!HasValidAuthLease)
                            {
                                connCts.Cancel();
                                break;
                            }
                        }
                    }
                    catch (OperationCanceledException) { }
                });

                try
                {
                    using var tcp = new TcpClient(AddressFamily.InterNetwork);
                    using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(connCts.Token);
                    connectCts.CancelAfter(DirectConnectTimeout);
                    await tcp.ConnectAsync(endpoint.Address, endpoint.Port, connectCts.Token).ConfigureAwait(false);
                    tcp.NoDelay = true;

                    using var tls = new SslStream(tcp.GetStream(), false, (_, cert, _, _) =>
                        cert != null && string.Equals(DirectSession.Pin(cert), trust.Pin, StringComparison.OrdinalIgnoreCase));
                    await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                    {
                        TargetHost = "NetGuardian-Peer",
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        AllowRenegotiation = false,
                        AllowTlsResume = false
                    }, connectCts.Token).ConfigureAwait(false);

                    await DirectSession.AuthenticateKnownAsync(tls, host: false, trust.Device.Id, trust.Token, connectCts.Token).ConfigureAwait(false);

                    connectedAny = true;
                    failures = 0;
                    await DirectSession.RunDirectExchangeAsync(tls, tcp, host: false, endpoint.Port, latest, OnDirectLink, connCts.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (!token.IsCancellationRequested &&
                    ex is IOException or SocketException or AuthenticationException or OperationCanceledException or InvalidDataException or FormatException or System.Text.Json.JsonException)
                {
                    ClearDirectLink();
                }
                finally
                {
                    ClearDirectLink();
                    if (connectedAny) ReleaseOnce(syncSignal);
                    connCts.Cancel();
                    try { await leaseWatch.ConfigureAwait(false); } catch { }
                }
            }

            if (token.IsCancellationRequested) break;
            var delay = connectedAny
                ? TimeSpan.FromMilliseconds(500)
                : TimeSpan.FromMilliseconds(Math.Min(15000, DirectRetryInterval.TotalMilliseconds * Math.Min(4, ++failures)));
            try { await endpointSignal.WaitAsync(delay, token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        }
    }

    private void OnDirectLink(Link link)
    {
        if (!HasValidAuthLease) return;
        lock (_stateGate)
        {
            _directLink = link;
            _lastDirectPulse = Environment.TickCount64;
            _directActive = true;
        }
        _status = new(PeerPhase.Connected, Link: link, CoordinatorHost: _coordinatorHost);
    }

    private void ClearDirectLink()
    {
        lock (_stateGate)
        {
            _directActive = false;
            _directLink = null;
        }
    }

    private void SetBoundPort(int port, SemaphoreSlim syncSignal)
    {
        if (Interlocked.Exchange(ref _boundListenPort, port) != port)
            ReleaseOnce(syncSignal);
    }

    private string[] BuildPublishedEndpoints()
    {
        var port = Volatile.Read(ref _boundListenPort);
        if (port is < 1024 or > 65535) return [];
        var raw = SafeLocalAddresses().Select(ip => $"{ip}:{port}");
        var validated = CoordinatorProtocol.ValidateClientCandidates(raw, directPort, AllowLoopbackDirectEndpoints, AllowAnyDirectPort);
        return validated.Select(ep => $"{ep.Address}:{ep.Port}").ToArray();
    }

    private string[] SafeLocalAddresses()
    {
        try { return _localAddresses() ?? []; }
        catch { return []; }
    }

    private static bool EndpointsEqual(IPEndPoint[] a, IPEndPoint[] b) =>
        a.Length == b.Length && a.SequenceEqual(b);

    private static void ReleaseOnce(SemaphoreSlim signal)
    {
        try
        {
            if (signal.CurrentCount == 0) signal.Release();
        }
        catch (ObjectDisposedException) { }
        catch (SemaphoreFullException) { }
    }

    private static string[] DefaultLocalAddresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .Select(n => n.GetIPProperties())
                .OrderByDescending(p => p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork))
                .SelectMany(p => p.UnicastAddresses)
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                .Select(a => a.Address.ToString())
                .Distinct()
                .ToArray();
        }
        catch { return []; }
    }
}
