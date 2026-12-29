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
    Func<IPEndPoint, bool>? directConnectFilter = null,
    Action<string>? diagnosticLog = null)
{
    private readonly Func<string[]> _localAddresses = localAddresses ?? DefaultLocalAddresses;
    private readonly Func<int?> _directListenPort = directListenPort ?? (() => directPort);
    private readonly Func<IPEndPoint, bool>? _directConnectFilter = directConnectFilter;
    private readonly Action<string>? _diagnosticLog = diagnosticLog;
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
    private PeerObservation? _observation;
    public Func<PeerProgress?>? Progress { get; init; }
    public PeerMarkChannel Marks { get; } = new();
    private volatile PeerStopReport? _lastStop;
    public PeerStopReport? LastStop => _lastStop;
    private long _lastDirectPulse;
    private long _directConnectedTick;
    private DirectDiagnosticDetail? _directDetail;
    private IPEndPoint? _lastSucceededEndpoint;
    private Reading? _summaryReading;
    private long _lastSummaryAt;
    private DateTimeOffset? _lastSummaryReceivedUtc;
    private long _lastSyncSuccessTick;
    private int _consecutiveSyncFailures;
    private CoordinatorFailureKind _lastSyncFailureKind = CoordinatorFailureKind.Unknown;
    private int _currentLeaseSeconds = 20;
    private long _lastSummaryDropLogTick;
    private long _lastDirectHostLogTick;
    private long _lastDirectCallerLogTick;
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
    /// <summary>配对阶段单次请求总超时（默认 10 秒，TCP 建连上限 6 秒）。</summary>
    public TimeSpan RequestTimeout { get; init; } = CoordinatorHttpClient.DefaultRequestTimeout;
    /// <summary>持续同步阶段单次请求总超时（默认 7 秒，TCP 建连上限 4.5 秒，短于摘要保鲜窗与授权租约）。</summary>
    public TimeSpan? SyncRequestTimeout { get; init; }
    /// <summary>可选覆盖摘要保鲜窗口；默认按 SyncInterval * 6 钳制在 8～12 秒。</summary>
    public TimeSpan? SummaryFreshnessWindow { get; init; }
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
            var leaseValid = HasValidAuthLease;

            lock (_stateGate)
            {
                var failures = _consecutiveSyncFailures;
                var failureKind = _lastSyncFailureKind;
                var lastSummaryUtc = _lastSummaryReceivedUtc;
                var lastSummaryReading = _summaryReading;

                if (!leaseValid)
                {
                    if (current.Phase == PeerPhase.Connecting && _lastSyncSuccessTick == 0 && failures == 0)
                        return current;
                    return new(PeerPhase.Retrying, CoordinatorHost: _coordinatorHost,
                        Sync: new(PeerSyncHealth.LeaseExpired, false, failures, failureKind, lastSummaryUtc, null),
                        DirectDetail: _directDetail);
                }

                if (_directActive && _directLink != null && now - _lastDirectPulse <= 3000)
                {
                    var health = failures > 0 ? PeerSyncHealth.SyncDelayed : PeerSyncHealth.Healthy;
                    var udpSilent = _directLink.Rtt == null && _directConnectedTick > 0 && now - _directConnectedTick >= 4000;
                    var liveDetail = new DirectDiagnosticDetail(
                        udpSilent ? DirectStage.UdpSilent : DirectStage.Exchanging,
                        UdpEchoReceived: _directLink.Rtt != null,
                        CandidateCount: _peerEndpoints.Length);
                    return new(PeerPhase.Connected, Link: _directLink, CoordinatorHost: _coordinatorHost,
                        Sync: new(health, true, failures, failureKind, lastSummaryUtc, lastSummaryReading),
                        DirectDetail: liveDetail, Observation: _observation);
                }

                var summaryWindowMs = SummaryFreshnessWindow is { } customWindow
                    ? Math.Max(100, (long)customWindow.TotalMilliseconds)
                    : (long)Math.Clamp(SyncInterval.TotalMilliseconds * 6, 8000, 12000);
                if (lastSummaryReading != null && now - _lastSummaryAt <= summaryWindowMs)
                {
                    var health = failures > 0 ? PeerSyncHealth.SyncDelayed : PeerSyncHealth.Healthy;
                    return new(PeerPhase.SummaryOnly,
                        Link: new(lastSummaryReading, null, null, null, false, LinkMode.SummaryOnly),
                        CoordinatorHost: _coordinatorHost,
                        Sync: new(health, true, failures, failureKind, lastSummaryUtc, lastSummaryReading),
                        DirectDetail: _directDetail);
                }

                var staleHealth = failures > 0 ? PeerSyncHealth.SyncDelayed : PeerSyncHealth.WaitingPeer;
                return new(PeerPhase.Retrying, CoordinatorHost: _coordinatorHost,
                    Sync: new(staleHealth, true, failures, failureKind, lastSummaryUtc, lastSummaryReading),
                    DirectDetail: _directDetail);
            }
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
            lock (_stateGate)
            {
                _directActive = false;
                _directLink = null;
                _observation = null;
                _summaryReading = null;
                _lastSummaryAt = 0;
                _lastSummaryReceivedUtc = null;
                _consecutiveSyncFailures = 0;
                _lastSyncFailureKind = CoordinatorFailureKind.Unknown;
            }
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
        var syncTimeout = SyncRequestTimeout ?? (RequestTimeout < CoordinatorHttpClient.DefaultSyncRequestTimeout
            ? RequestTimeout
            : CoordinatorHttpClient.DefaultSyncRequestTimeout);
        var syncConnectTimeout = syncTimeout < CoordinatorHttpClient.MaxSyncConnectTimeout
            ? syncTimeout
            : CoordinatorHttpClient.MaxSyncConnectTimeout;
        using var client = new CoordinatorHttpClient(binding.ServerUrl, binding.ServerCertPin, syncTimeout, connectTimeout: syncConnectTimeout);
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
        long outageStartTick = 0;
        long lastDegradedLogTick = 0;
        long rateLimitUntilTick = 0;
        var leaseExpiredLogged = false;

        while (!token.IsCancellationRequested)
        {
            // 每次同步前核对本地信任未被撤销。
            _ = store.Get(trust.Device.Id);

            var attemptStartTick = Environment.TickCount64;
            DateTimeOffset? candidateReadingAt = null;
            int? retryAfterHint = null;
            CoordinatorFailureInfo? attemptFailure = null;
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
                        candidateReadingAt = localSample.At;
                    }
                }

                // 单次合并同步：上报加密候选端点 + 上报/拉取加密诊断摘要 + 刷新当前授权租约。
                var response = await client.SyncPairAsync(
                    binding.PairId,
                    binding.CoordinatorToken,
                    new SyncPairRequest(endpointEnvelope, summaryEnvelope, _directActive),
                    token).ConfigureAwait(false);

                // 仅在请求成功后推进已发送样本标记，避免失败时误跳过当前有效采样。
                if (candidateReadingAt.HasValue)
                    lastSentReadingAt = candidateReadingAt.Value;

                var nowTick = Environment.TickCount64;
                ApplyLeaseAndEndpoints(binding, response, nowTick, endpointSignal, authSignal);
                if (!_directActive)
                    ProcessIncomingSummaries(binding, response.Envelopes);

                if (syncFailures > 0)
                    LogDiagnostic(CoordinatorLogEvents.SyncRecovered(syncFailures, nowTick - outageStartTick, nowTick - attemptStartTick));

                syncFailures = 0;
                outageStartTick = 0;
                lastDegradedLogTick = 0;
                leaseExpiredLogged = false;
                lock (_stateGate)
                {
                    _lastSyncSuccessTick = nowTick;
                    _consecutiveSyncFailures = 0;
                    _lastSyncFailureKind = CoordinatorFailureKind.Unknown;
                }
            }
            catch (CoordinatorApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized &&
                string.Equals(ex.ErrorCode, "clock_skew", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Exchange(ref _authLeaseExpiresAtTick, 0);
                ClearDirectLink();
                sessionCts.Cancel();
                throw new AuthenticationException("本机系统时间与协调节点偏差过大，请校准系统时间后重试。", ex);
            }
            catch (CoordinatorApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized &&
                string.Equals(ex.ErrorCode, "replay_detected", StringComparison.OrdinalIgnoreCase))
            {
                syncFailures++;
                attemptFailure = CoordinatorFailureClassifier.Classify(ex);
            }
            catch (CoordinatorApiException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                Interlocked.Exchange(ref _authLeaseExpiresAtTick, 0);
                ClearDirectLink();
                sessionCts.Cancel();
                throw new UnauthorizedAccessException($"协调节点已撤销或拒绝该设备信任（{CoordinatorFailureClassifier.SanitizeApiCode(ex.ErrorCode)}）。", ex);
            }
            catch (CoordinatorApiException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
            {
                syncFailures++;
                attemptFailure = CoordinatorFailureClassifier.Classify(ex);
                retryAfterHint = Math.Clamp(ex.RetryAfterSeconds ?? Math.Min(15, 2 * syncFailures), 1, 60);
                var floorTick = Environment.TickCount64 + retryAfterHint.Value * 1000L;
                if (floorTick > rateLimitUntilTick) rateLimitUntilTick = floorTick;
            }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                ex is HttpRequestException or CoordinatorApiException or TaskCanceledException or IOException or InvalidDataException or System.Text.Json.JsonException)
            {
                syncFailures++;
                attemptFailure = CoordinatorFailureClassifier.Classify(ex);
            }

            if (attemptFailure != null)
            {
                var failTick = Environment.TickCount64;
                long? lastOkAgeMs;
                lock (_stateGate)
                {
                    _consecutiveSyncFailures = syncFailures;
                    _lastSyncFailureKind = attemptFailure.Kind;
                    lastOkAgeMs = _lastSyncSuccessTick > 0 ? failTick - _lastSyncSuccessTick : null;
                }
                if (syncFailures == 1)
                {
                    outageStartTick = failTick;
                    lastDegradedLogTick = failTick;
                    LogDiagnostic(CoordinatorLogEvents.SyncDegraded(attemptFailure, syncFailures, failTick - attemptStartTick, lastOkAgeMs, retryAfterHint));
                }
                else if (failTick - lastDegradedLogTick >= 30_000)
                {
                    lastDegradedLogTick = failTick;
                    LogDiagnostic(CoordinatorLogEvents.SyncStillDegraded(attemptFailure, syncFailures, failTick - outageStartTick, lastOkAgeMs, retryAfterHint));
                }
            }

            // 租约过期时立即清除过期候选与直连标记。
            if (!HasValidAuthLease)
            {
                long? lastOkAgeMs;
                bool hadSync;
                lock (_stateGate)
                {
                    _peerEndpoints = [];
                    _peerEndpointsExpiresAtUtc = default;
                    hadSync = _lastSyncSuccessTick > 0;
                    lastOkAgeMs = hadSync ? Environment.TickCount64 - _lastSyncSuccessTick : null;
                }
                if (hadSync && !leaseExpiredLogged)
                {
                    leaseExpiredLogged = true;
                    LogDiagnostic(CoordinatorLogEvents.LeaseExpired(syncFailures, lastOkAgeMs));
                }
            }

            var afterTick = Environment.TickCount64;
            if (rateLimitUntilTick > afterTick)
            {
                // 429 限流冷却期间不得被网络变化或直连事件提前唤醒，避免加剧限流。
                await Task.Delay(TimeSpan.FromMilliseconds(rateLimitUntilTick - afterTick), token).ConfigureAwait(false);
                DrainSignal(syncSignal);
                continue;
            }

            TimeSpan wait;
            if (syncFailures > 0)
            {
                var isFastTransient = attemptFailure?.Kind is CoordinatorFailureKind.Timeout or CoordinatorFailureKind.NetworkUnreachable
                    || string.Equals(attemptFailure?.ApiErrorCode, "replay_detected", StringComparison.OrdinalIgnoreCase);
                if (syncFailures == 1 && isFastTransient)
                {
                    var fastBaseMs = Math.Min(400, Math.Max(80, (int)(SyncInterval.TotalMilliseconds / 3)));
                    var jitterMs = RandomNumberGenerator.GetInt32(0, Math.Min(150, Math.Max(1, fastBaseMs / 3)));
                    wait = TimeSpan.FromMilliseconds(fastBaseMs + jitterMs);
                }
                else
                {
                    var expStep = Math.Min(3, Math.Max(0, syncFailures - (isFastTransient ? 2 : 1)));
                    var baseMs = attemptFailure?.Kind is CoordinatorFailureKind.TlsFailure or CoordinatorFailureKind.ProxyError
                        ? 2000 * (1 << Math.Min(2, expStep))
                        : 1000 * (1 << expStep);
                    var cappedMs = Math.Min(8000, baseMs);
                    var jitterMs = RandomNumberGenerator.GetInt32(0, 250);
                    wait = TimeSpan.FromMilliseconds(Math.Min(8000, cappedMs + jitterMs));
                }
            }
            else
            {
                var baseInterval = _directActive ? DirectSyncInterval : SyncInterval;
                var targetMs = baseInterval.TotalMilliseconds;
                if (_directActive)
                {
                    var maxDirectMs = Math.Max(1000, Volatile.Read(ref _currentLeaseSeconds) * 1000.0 / 3.0);
                    if (targetMs > maxDirectMs) targetMs = maxDirectMs;
                }
                var elapsedMs = afterTick - attemptStartTick;
                var minFloorMs = Math.Min(250, Math.Max(50, targetMs / 2));
                var remainingMs = Math.Max(minFloorMs, targetMs - elapsedMs);
                wait = TimeSpan.FromMilliseconds(remainingMs);
            }

            try { await syncSignal.WaitAsync(wait, token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        }
    }

    internal void ApplyLeaseAndEndpoints(
        DeviceStore.CoordinatorBinding binding,
        SyncPairResponse response,
        long nowTick,
        SemaphoreSlim endpointSignal,
        SemaphoreSlim authSignal)
    {
        var wasAuthorized = HasValidAuthLease;
        var leaseSeconds = Math.Clamp(response.LeaseSeconds > 0 ? response.LeaseSeconds : 20, 10, 45);
        Interlocked.Exchange(ref _authLeaseExpiresAtTick, nowTick + leaseSeconds * 1000L);
        Volatile.Write(ref _currentLeaseSeconds, leaseSeconds);
        if (!wasAuthorized) ReleaseOnce(authSignal);

        ProcessIncomingEndpoints(binding, response, endpointSignal);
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

        lock (_stateGate)
        {
            var hadValid = _peerEndpoints.Length > 0 && _peerEndpointsExpiresAtUtc > nowUtc;
            var changed = !EndpointsEqual(_peerEndpoints, nextEndpoints) || (!hadValid && nextEndpoints.Length > 0);
            _peerEndpoints = nextEndpoints;
            _peerEndpointsVersion = response.PeerEndpointsVersion;
            _peerEndpointsExpiresAtUtc = nextExpires;
            if (changed) ReleaseOnce(endpointSignal);
        }
    }

    private void ProcessIncomingSummaries(DeviceStore.CoordinatorBinding binding, EncryptedSummaryEnvelope[] envelopes)
    {
        if (envelopes.Length == 0) return;
        var now = DateTimeOffset.UtcNow;
        Reading? newest = null;
        DateTimeOffset newestSentAt = default;
        long newestSeq = 0;
        var validCount = 0;
        var rejectedCount = 0;
        var replayedCount = 0;

        // 按 (SessionId, Sequence) 升序做逐会话防重放，再从通过校验的候选中按样本与发送时间选最新，
        // 避免对端重启后新会话低序号被旧会话高序号覆盖。
        foreach (var env in envelopes.OrderBy(e => e.SessionId).ThenBy(e => e.Sequence))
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
                if (!_summaryReplay.TryAccept(env.SessionId, env.Sequence))
                {
                    replayedCount++;
                    continue;
                }
                validCount++;
                if (newest == null ||
                    reading.At > newest.At ||
                    (reading.At == newest.At && (env.SentAtUtc > newestSentAt || (env.SentAtUtc == newestSentAt && env.Sequence > newestSeq))))
                {
                    newest = reading;
                    newestSentAt = env.SentAtUtc;
                    newestSeq = env.Sequence;
                }
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException or InvalidDataException or System.Text.Json.JsonException)
            {
                // 忽略损坏、过期、篡改或重放的密文摘要。
                rejectedCount++;
            }
        }

        if (rejectedCount > 0 || replayedCount > 0)
        {
            var nowTick = Environment.TickCount64;
            var lastDropLog = Interlocked.Read(ref _lastSummaryDropLogTick);
            if (lastDropLog == 0 || nowTick - lastDropLog >= 30_000)
            {
                Interlocked.Exchange(ref _lastSummaryDropLogTick, nowTick);
                LogDiagnostic(CoordinatorLogEvents.SummaryDropped(envelopes.Length, validCount, rejectedCount, replayedCount));
            }
        }

        if (newest != null)
        {
            var receivedAt = DateTimeOffset.UtcNow;
            var applied = false;
            lock (_stateGate)
            {
                if (_summaryReading == null || newest.At >= _summaryReading.At)
                {
                    _summaryReading = newest;
                    _lastSummaryAt = Environment.TickCount64;
                    _lastSummaryReceivedUtc = receivedAt;
                    applied = true;
                }
            }
            if (applied && !_directActive && HasValidAuthLease)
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
                SetDirectDetail(new(DirectStage.Listening));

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
                var kind = DirectSession.ClassifyDirectFailure(DirectStage.Listening, ex, false);
                SetDirectDetail(new(DirectStage.Failed, kind, DirectSession.FindSocketError(ex)));
                LogDirectFailureRateLimited(host: true, ex);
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

        var stage = DirectStage.TlsHandshaking;
        try
        {
            tcp.NoDelay = true;
            SetDirectDetail(new(stage));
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
            stage = DirectStage.Authenticating;
            SetDirectDetail(new(stage));
            await DirectSession.AuthenticateKnownAsync(tls, host: true, trust.Device.Id, trust.Token, handshakeCts.Token).ConfigureAwait(false);

            stage = DirectStage.Exchanging;
            lock (_stateGate) { _directConnectedTick = Environment.TickCount64; }
            var boundPort = ((IPEndPoint)tcp.Client.LocalEndPoint!).Port;
            await DirectSession.RunDirectExchangeAsync(tls, tcp, host: true, boundPort, latest, OnDirectLink, connCts.Token, Progress, marks: Marks).ConfigureAwait(false);
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is IOException or SocketException or AuthenticationException or UnauthorizedAccessException or OperationCanceledException or InvalidDataException or FormatException or System.Text.Json.JsonException)
        {
            // 直连失败、租约过期或对端畸形报文后安全退出当前连接，由外层继续按租约状态处理。
            if (!connCts.IsCancellationRequested)
            {
                var kind = DirectSession.ClassifyDirectFailure(stage, ex, false);
                SetDirectDetail(new(DirectStage.Failed, kind, DirectSession.FindSocketError(ex)));
                LogDirectFailureRateLimited(host: true, ex);
            }
        }
        finally
        {
            ClearDirectLink();
            ReleaseOnce(syncSignal);
            connCts.Cancel();
            try { await watchTask.ConfigureAwait(false); } catch { }
        }
    }

    internal async Task CallerDirectLoopAsync(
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
            IPEndPoint? lastOk;
            lock (_stateGate)
            {
                candidates = _peerEndpointsExpiresAtUtc > DateTimeOffset.UtcNow ? _peerEndpoints.ToArray() : [];
                lastOk = _lastSucceededEndpoint;
                // 与地址发布共用同一把锁，只消费当前快照已包含的通知，保留连接期间的新变化。
                endpointSignal.Wait(0);
            }
            if (candidates.Length > 1)
                candidates = LocalAddressInspector.SortCandidates(candidates, lastOk);
            if (candidates.Length == 0)
                SetDirectDetail(new(DirectStage.None, CandidateCount: 0));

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

                var stage = DirectStage.TcpConnecting;
                try
                {
                    SetDirectDetail(new(stage, CandidateCount: candidates.Length));
                    using var tcp = new TcpClient(AddressFamily.InterNetwork);
                    using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(connCts.Token);
                    connectCts.CancelAfter(DirectConnectTimeout);
                    await tcp.ConnectAsync(endpoint.Address, endpoint.Port, connectCts.Token).ConfigureAwait(false);
                    tcp.NoDelay = true;

                    stage = DirectStage.TlsHandshaking;
                    SetDirectDetail(new(stage, CandidateCount: candidates.Length));
                    using var tls = new SslStream(tcp.GetStream(), false, (_, cert, _, _) =>
                        cert != null && string.Equals(DirectSession.Pin(cert), trust.Pin, StringComparison.OrdinalIgnoreCase));
                    await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                    {
                        TargetHost = "NetGuardian-Peer",
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        AllowRenegotiation = false,
                        AllowTlsResume = false
                    }, connectCts.Token).ConfigureAwait(false);

                    stage = DirectStage.Authenticating;
                    SetDirectDetail(new(stage, CandidateCount: candidates.Length));
                    await DirectSession.AuthenticateKnownAsync(tls, host: false, trust.Device.Id, trust.Token, connectCts.Token).ConfigureAwait(false);

                    connectedAny = true;
                    failures = 0;
                    stage = DirectStage.Exchanging;
                    lock (_stateGate)
                    {
                        _lastSucceededEndpoint = endpoint;
                        _directConnectedTick = Environment.TickCount64;
                    }
                    await DirectSession.RunDirectExchangeAsync(tls, tcp, host: false, endpoint.Port, latest, OnDirectLink, connCts.Token, Progress, marks: Marks).ConfigureAwait(false);
                }
                catch (Exception ex) when (!token.IsCancellationRequested &&
                    ex is IOException or SocketException or AuthenticationException or OperationCanceledException or InvalidDataException or FormatException or System.Text.Json.JsonException)
                {
                    ClearDirectLink();
                    if (!connCts.IsCancellationRequested)
                    {
                        var kind = DirectSession.ClassifyDirectFailure(stage, ex, false);
                        SetDirectDetail(new(DirectStage.Failed, kind, DirectSession.FindSocketError(ex), CandidateCount: candidates.Length));
                        LogDirectFailureRateLimited(host: false, ex);
                    }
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

    private void OnDirectLink(Link link, PeerObservation? observation)
    {
        if (!HasValidAuthLease) return;
        lock (_stateGate)
        {
            _directLink = link;
            _lastStop = PeerStopReport.From(observation);
            _observation = observation;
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
            _observation = null;
            _directConnectedTick = 0;
        }
    }

    private void SetDirectDetail(DirectDiagnosticDetail detail)
    {
        lock (_stateGate) { _directDetail = detail; }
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

    private static void DrainSignal(SemaphoreSlim signal)
    {
        try
        {
            while (signal.CurrentCount > 0) signal.Wait(0);
        }
        catch (ObjectDisposedException) { }
    }

    private void LogDirectFailureRateLimited(bool host, Exception ex)
    {
        var nowTick = Environment.TickCount64;
        var lastTick = host ? Interlocked.Read(ref _lastDirectHostLogTick) : Interlocked.Read(ref _lastDirectCallerLogTick);
        if (lastTick != 0 && nowTick - lastTick < 30_000) return;
        if (host) Interlocked.Exchange(ref _lastDirectHostLogTick, nowTick);
        else Interlocked.Exchange(ref _lastDirectCallerLogTick, nowTick);
        LogDiagnostic(CoordinatorLogEvents.DirectAttemptFailed(host, CoordinatorFailureClassifier.Classify(ex)));
    }

    private void LogDiagnostic(string line)
    {
        try { _diagnosticLog?.Invoke(line); }
        catch { }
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
