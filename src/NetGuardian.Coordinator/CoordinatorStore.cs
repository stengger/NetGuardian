using System.Security.Cryptography;
using System.Text.Json;
using NetGuardian.Core.PeerDiagnostics;

namespace NetGuardian.Coordinator;

internal sealed class CoordinatorStore
{
    private sealed class InviteSlot
    {
        public Guid DeviceId { get; init; }
        public string SlotTokenHash { get; init; } = "";
        public string CertPin { get; init; } = "";
        public string EcdhPublicKeyBase64 { get; init; } = "";
        public bool? Accepted { get; set; }
        public string? SasCommitmentHex { get; set; }
        public string? PendingCoordinatorToken { get; set; }
    }

    private sealed class InviteRecord
    {
        public Guid InviteId { get; init; }
        public Guid PairId { get; init; }
        public string SecretHash { get; init; } = "";
        public DateTimeOffset CreatedAtUtc { get; init; }
        public DateTimeOffset ExpiresAtUtc { get; init; }
        public bool Cancelled { get; set; }
        public bool Rejected { get; set; }
        public bool Confirmed { get; set; }
        public InviteSlot? Slot0 { get; set; }
        public InviteSlot? Slot1 { get; set; }
    }

    private sealed class PersistedPair
    {
        public Guid PairId { get; set; }
        public Guid Device0Id { get; set; }
        public string Device0TokenHash { get; set; } = "";
        public Guid Device1Id { get; set; }
        public string Device1TokenHash { get; set; } = "";
        public DateTimeOffset CreatedAtUtc { get; set; }
        public bool Revoked { get; set; }
        public DateTimeOffset? RevokedAtUtc { get; set; }
        public DateTimeOffset? LastSeenUtc { get; set; }

        public PersistedPair Clone() => new()
        {
            PairId = PairId,
            Device0Id = Device0Id,
            Device0TokenHash = Device0TokenHash,
            Device1Id = Device1Id,
            Device1TokenHash = Device1TokenHash,
            CreatedAtUtc = CreatedAtUtc,
            Revoked = Revoked,
            RevokedAtUtc = RevokedAtUtc,
            LastSeenUtc = LastSeenUtc
        };
    }

    private sealed class PersistedState
    {
        public int Schema { get; set; } = 1;
        public List<PersistedPair> Pairs { get; set; } = [];
    }

    private sealed class RevokedEntry
    {
        public Guid PairId { get; set; }
        public DateTimeOffset RevokedAtUtc { get; set; }
    }

    private sealed class RevocationLedger
    {
        public int Schema { get; set; } = 1;
        public List<RevokedEntry> Revoked { get; set; } = [];
    }

    private sealed class EndpointEntry
    {
        public EncryptedEndpointsEnvelope? Envelope { get; set; }
        public long Version { get; set; }
        public DateTimeOffset UpdatedAtUtc { get; set; }
    }

    private sealed class SummaryInbox
    {
        public List<(EncryptedSummaryEnvelope Envelope, DateTimeOffset ReceivedAtUtc)> Items { get; } = [];
    }

    private static readonly TimeSpan EndpointTtl = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan SummaryTtl = TimeSpan.FromSeconds(15);
    private const int MaxInboxPerDevice = 4;
    private const int MaxPersistedFileBytes = 512 * 1024;
    private const int MaxRevocationLedgerEntries = 4096;

    private readonly object _gate = new();
    private readonly string _dataDir;
    private readonly string _stateFile;
    private readonly string _revocationFile;
    private readonly Func<string> _publicUrlProvider;
    private readonly string? _publicCertPin;
    private readonly int _maxPairs;
    private readonly int _maxInvites;
    private readonly int _leaseSeconds;
    private readonly int _maxRevocationLedgerEntries;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Dictionary<Guid, InviteRecord> _invites = [];
    private readonly Dictionary<Guid, PersistedPair> _pairs = [];
    private readonly Dictionary<Guid, DateTimeOffset> _revokedLedger = [];
    private readonly Dictionary<(Guid PairId, int Slot), EndpointEntry> _endpoints = [];
    private readonly Dictionary<(Guid PairId, int TargetSlot), SummaryInbox> _inboxes = [];
    private bool _pairsSnapshotDirty;

    public CoordinatorStore(
        string dataDirectory,
        Func<string> publicUrlProvider,
        string? publicCertPin,
        int maxPairs,
        int maxInvites,
        int leaseSeconds,
        Func<DateTimeOffset> clock,
        int maxRevocationLedgerEntries = MaxRevocationLedgerEntries)
    {
        _dataDir = dataDirectory;
        _stateFile = Path.Combine(dataDirectory, "pairs.json");
        _revocationFile = Path.Combine(dataDirectory, "revoked-pairs.json");
        _publicUrlProvider = publicUrlProvider;
        _publicCertPin = publicCertPin;
        _maxPairs = maxPairs;
        _maxInvites = maxInvites;
        _leaseSeconds = leaseSeconds;
        _maxRevocationLedgerEntries = Math.Clamp(maxRevocationLedgerEntries, 1, MaxRevocationLedgerEntries);
        _clock = clock;
        LoadState();
    }

    public CreateInviteResponse CreateInvitation(int ttlSeconds)
    {
        var clampedTtl = Math.Clamp(ttlSeconds, CoordinatorProtocol.MinInviteTtlSeconds, CoordinatorProtocol.MaxInviteTtlSeconds);
        lock (_gate)
        {
            var now = _clock();
            PruneInvitesLocked(now);
            if (_invites.Count >= _maxInvites)
                throw new InvalidOperationException("invite_capacity_reached");
            var activeCount = CountActivePairsLocked();
            if (activeCount >= _maxPairs)
                throw new InvalidOperationException("pair_capacity_reached");
            // 为每个在用配对预留撤销账本名额，确保现有配对随时可撤销且绝不静默淘汰历史撤销记录。
            if (_revokedLedger.Count + activeCount >= _maxRevocationLedgerEntries)
                throw new InvalidOperationException("revocation_ledger_full");

            var inviteId = Guid.NewGuid();
            var secret = RandomTokenHex();
            var record = new InviteRecord
            {
                InviteId = inviteId,
                PairId = Guid.NewGuid(),
                SecretHash = CoordinatorProtocol.HashSecretHex(secret),
                CreatedAtUtc = now,
                ExpiresAtUtc = now.AddSeconds(clampedTtl)
            };
            _invites[inviteId] = record;
            var invitation = new CoordinatorInvitation(_publicUrlProvider(), _publicCertPin, inviteId, secret).Format();
            return new(inviteId, invitation, record.ExpiresAtUtc);
        }
    }

    public bool CancelInvitation(Guid inviteId)
    {
        lock (_gate)
        {
            PruneInvitesLocked(_clock());
            if (!_invites.TryGetValue(inviteId, out var invite)) return false;
            invite.Cancelled = true;
            ClearInviteResourcesLocked(invite);
            _invites.Remove(inviteId);
            return true;
        }
    }

    public ListPairsResponse ListPairs(int offset = 0, int limit = CoordinatorProtocol.DefaultPairsPageLimit)
    {
        var safeOffset = Math.Max(0, offset);
        var safeLimit = Math.Clamp(limit, 1, CoordinatorProtocol.MaxPairsPageLimit);
        lock (_gate)
        {
            if (_pairsSnapshotDirty)
            {
                try
                {
                    var snapshot = BuildPrunedPairsSnapshotLocked();
                    PersistPairsSnapshot(snapshot);
                    ApplyPairsSnapshotLocked(snapshot);
                    _pairsSnapshotDirty = false;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            var ordered = _pairs.Values
                .OrderByDescending(p => p.CreatedAtUtc)
                .ToArray();
            var page = ordered
                .Skip(safeOffset)
                .Take(safeLimit)
                .Select(p => new PairSummaryInfo(p.PairId, p.CreatedAtUtc, p.Revoked, p.RevokedAtUtc, p.LastSeenUtc))
                .ToArray();
            return new(page, ordered.Length, safeOffset, safeLimit, safeOffset + page.Length < ordered.Length);
        }
    }

    public (bool Ok, string? Error, int StatusCode, JoinPairingResponse? Response) JoinPairing(JoinPairingRequest request)
    {
        string certPin;
        try
        {
            certPin = CoordinatorInvitation.NormalizeHex(request.CertPin, 64, nameof(request.CertPin));
            var pubBytes = Convert.FromBase64String(request.EcdhPublicKeyBase64 ?? "");
            if (pubBytes.Length is < 64 or > 160) return (false, "invalid_public_key", 400, null);
        }
        catch (FormatException)
        {
            return (false, "invalid_payload", 400, null);
        }

        lock (_gate)
        {
            var now = _clock();
            PruneInvitesLocked(now);
            if (!_invites.TryGetValue(request.InviteId, out var invite))
                return (false, "invite_not_found_or_expired", 401, null);
            if (invite.Cancelled || invite.Rejected || invite.Confirmed)
                return (false, "invite_consumed", 401, null);
            if (now >= invite.ExpiresAtUtc)
            {
                ClearInviteResourcesLocked(invite);
                _invites.Remove(request.InviteId);
                return (false, "invite_expired", 410, null);
            }
            if (!CoordinatorProtocol.FixedTimeHashEquals(invite.SecretHash, request.InviteSecret ?? ""))
                return (false, "invite_invalid", 401, null);

            int slotIndex;
            if (invite.Slot0 == null) slotIndex = 0;
            else if (invite.Slot1 == null) slotIndex = 1;
            else return (false, "invite_full", 409, null);

            if (slotIndex == 1 && string.Equals(invite.Slot0!.CertPin, certPin, StringComparison.OrdinalIgnoreCase))
                return (false, "duplicate_device", 409, null);

            var slotToken = RandomTokenHex();
            var deviceId = Guid.NewGuid();
            var slot = new InviteSlot
            {
                DeviceId = deviceId,
                SlotTokenHash = CoordinatorProtocol.HashSecretHex(slotToken),
                CertPin = certPin,
                EcdhPublicKeyBase64 = request.EcdhPublicKeyBase64!
            };
            if (slotIndex == 0) invite.Slot0 = slot;
            else invite.Slot1 = slot;

            // 不在未完成配对时写入 _endpoints，杜绝过期/取消邀请造成的内存残留。
            return (true, null, 200, new JoinPairingResponse(slotToken, slotIndex, invite.PairId, deviceId, invite.ExpiresAtUtc));
        }
    }

    public (bool Ok, string? Error, int StatusCode, PairingStatusResponse? Response) GetPairingStatus(Guid inviteId, string slotToken)
    {
        lock (_gate)
        {
            var now = _clock();
            PruneInvitesLocked(now);
            if (!_invites.TryGetValue(inviteId, out var invite))
                return (false, "invite_expired", 410, null);
            var match = FindSlotLocked(invite, slotToken);
            if (match == null) return (false, "unauthorized", 401, null);

            var (mine, peer) = match.Value;
            if (invite.Cancelled || invite.Rejected)
                return (true, null, 200, new PairingStatusResponse("rejected", null, null, null, null));
            if (now >= invite.ExpiresAtUtc)
                return (true, null, 200, new PairingStatusResponse("expired", null, null, null, null));
            if (invite.Confirmed)
            {
                var token = mine.PendingCoordinatorToken;
                mine.PendingCoordinatorToken = null;
                if (invite.Slot0?.PendingCoordinatorToken == null && invite.Slot1?.PendingCoordinatorToken == null)
                    _invites.Remove(inviteId);
                return (true, null, 200, new PairingStatusResponse("confirmed", peer?.CertPin, peer?.EcdhPublicKeyBase64, peer?.DeviceId, token));
            }
            if (peer == null)
                return (true, null, 200, new PairingStatusResponse("waiting_peer", null, null, null, null));

            return (true, null, 200, new PairingStatusResponse("ready_to_confirm", peer.CertPin, peer.EcdhPublicKeyBase64, peer.DeviceId, null));
        }
    }

    public (bool Ok, string? Error, int StatusCode, ConfirmPairingResponse? Response) ConfirmPairing(
        Guid inviteId, string slotToken, ConfirmPairingRequest request)
    {
        lock (_gate)
        {
            var now = _clock();
            PruneInvitesLocked(now);
            if (!_invites.TryGetValue(inviteId, out var invite))
                return (false, "invite_expired", 410, null);
            var match = FindSlotLocked(invite, slotToken);
            if (match == null) return (false, "unauthorized", 401, null);

            var (mine, peer) = match.Value;
            if (invite.Cancelled || invite.Rejected)
                return (true, null, 200, new ConfirmPairingResponse("rejected", null));
            if (now >= invite.ExpiresAtUtc)
            {
                ClearInviteResourcesLocked(invite);
                _invites.Remove(inviteId);
                return (false, "invite_expired", 410, null);
            }
            if (peer == null)
                return (false, "peer_not_joined", 409, null);

            if (!request.Accept)
            {
                mine.Accepted = false;
                invite.Rejected = true;
                ClearInviteResourcesLocked(invite);
                return (true, null, 200, new ConfirmPairingResponse("rejected", null));
            }

            string commitment;
            try { commitment = CoordinatorInvitation.NormalizeHex(request.SasCommitmentHex, 64, "sasCommitmentHex"); }
            catch (FormatException) { return (false, "invalid_sas_commitment", 400, null); }

            if (peer.Accepted != true)
            {
                mine.Accepted = true;
                mine.SasCommitmentHex = commitment;
                return (true, null, 200, new ConfirmPairingResponse("waiting_peer_confirm", null));
            }

            if (!string.Equals(commitment, peer.SasCommitmentHex, StringComparison.Ordinal))
            {
                invite.Rejected = true;
                ClearInviteResourcesLocked(invite);
                return (false, "sas_mismatch", 409, null);
            }

            if (!invite.Confirmed)
            {
                var activeCount = CountActivePairsLocked();
                if (activeCount >= _maxPairs)
                    return (false, "pair_capacity_reached", 503, null);
                if (_revokedLedger.Count + activeCount >= _maxRevocationLedgerEntries)
                    return (false, "revocation_ledger_full", 503, null);

                var token0 = RandomTokenHex();
                var token1 = RandomTokenHex();
                var newPair = new PersistedPair
                {
                    PairId = invite.PairId,
                    Device0Id = invite.Slot0!.DeviceId,
                    Device0TokenHash = CoordinatorProtocol.HashSecretHex(token0),
                    Device1Id = invite.Slot1!.DeviceId,
                    Device1TokenHash = CoordinatorProtocol.HashSecretHex(token1),
                    CreatedAtUtc = now,
                    LastSeenUtc = now
                };

                // 先构建持久化候选快照（强制保留全部已提交撤销状态）并原子落盘，成功后才提交内存状态。
                var candidatePairs = BuildPrunedPairsSnapshotLocked(added: newPair);
                try
                {
                    PersistPairsSnapshot(candidatePairs);
                    _pairsSnapshotDirty = false;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return (false, "persistence_failed", 500, null);
                }

                ApplyPairsSnapshotLocked(candidatePairs);
                mine.Accepted = true;
                mine.SasCommitmentHex = commitment;
                invite.Slot0.PendingCoordinatorToken = token0;
                invite.Slot1.PendingCoordinatorToken = token1;
                invite.Confirmed = true;
            }

            var myToken = mine.PendingCoordinatorToken;
            mine.PendingCoordinatorToken = null;
            if (invite.Slot0?.PendingCoordinatorToken == null && invite.Slot1?.PendingCoordinatorToken == null)
                _invites.Remove(inviteId);
            return (true, null, 200, new ConfirmPairingResponse("confirmed", myToken));
        }
    }

    public (bool Ok, string? Error, int StatusCode, SyncPairResponse? Response, string PrincipalScope) SyncPair(
        Guid pairId, string deviceToken, SyncPairRequest request)
    {
        if (request.Endpoints != null && !IsValidEndpointsEnvelope(request.Endpoints, _clock()))
            return (false, "invalid_endpoints_envelope", 400, null, "anon");
        if (request.Summary != null && !IsValidSummaryEnvelope(request.Summary))
            return (false, "invalid_summary_envelope", 400, null, "anon");

        lock (_gate)
        {
            var auth = AuthenticatePairLocked(pairId, deviceToken);
            if (!auth.Ok) return (false, auth.Error, auth.StatusCode, null, "anon");

            var now = _clock();
            var (pair, slot) = (auth.Pair!, auth.Slot);
            pair.LastSeenUtc = now;

            if (request.Endpoints != null)
            {
                var myKey = (pairId, slot);
                if (!_endpoints.TryGetValue(myKey, out var mine))
                {
                    mine = new EndpointEntry();
                    _endpoints[myKey] = mine;
                }
                if (mine.Envelope == null ||
                    mine.Envelope.SessionId != request.Endpoints.SessionId ||
                    mine.Envelope.Sequence != request.Endpoints.Sequence ||
                    mine.Envelope.CiphertextBase64 != request.Endpoints.CiphertextBase64)
                {
                    mine.Envelope = request.Endpoints;
                    mine.Version++;
                }
                mine.UpdatedAtUtc = now;
            }

            if (request.Summary != null)
            {
                var targetKey = (pairId, 1 - slot);
                if (!_inboxes.TryGetValue(targetKey, out var outbox))
                {
                    outbox = new SummaryInbox();
                    _inboxes[targetKey] = outbox;
                }
                outbox.Items.RemoveAll(i => now - i.ReceivedAtUtc > SummaryTtl);
                outbox.Items.Add((request.Summary, now));
                while (outbox.Items.Count > MaxInboxPerDevice) outbox.Items.RemoveAt(0);
            }

            EncryptedEndpointsEnvelope? peerEndpoints = null;
            long peerVersion = 0;
            DateTimeOffset? peerUpdated = null;
            var peerKey = (pairId, 1 - slot);
            if (_endpoints.TryGetValue(peerKey, out var peerEntry))
            {
                peerVersion = peerEntry.Version;
                if (now - peerEntry.UpdatedAtUtc <= EndpointTtl &&
                    peerEntry.Envelope != null &&
                    now < peerEntry.Envelope.ExpiresAtUtc)
                {
                    peerEndpoints = peerEntry.Envelope;
                    peerUpdated = peerEntry.UpdatedAtUtc;
                }
                else if (now - peerEntry.UpdatedAtUtc > EndpointTtl)
                {
                    _endpoints.Remove(peerKey);
                }
            }

            EncryptedSummaryEnvelope[] incoming = [];
            var myInboxKey = (pairId, slot);
            if (_inboxes.TryGetValue(myInboxKey, out var inbox))
            {
                inbox.Items.RemoveAll(i => now - i.ReceivedAtUtc > SummaryTtl);
                incoming = inbox.Items.Select(i => i.Envelope).ToArray();
                inbox.Items.Clear();
            }

            return (true, null, 200,
                new SyncPairResponse(peerEndpoints, peerVersion, peerUpdated, incoming, _leaseSeconds),
                auth.Scope);
        }
    }

    public (bool Ok, string? Error, int StatusCode, string PrincipalScope) PostSummary(
        Guid pairId, string deviceToken, EncryptedSummaryEnvelope envelope)
    {
        if (!IsValidSummaryEnvelope(envelope))
            return (false, "invalid_summary_envelope", 400, "anon");

        lock (_gate)
        {
            var auth = AuthenticatePairLocked(pairId, deviceToken);
            if (!auth.Ok) return (false, auth.Error, auth.StatusCode, "anon");

            var now = _clock();
            auth.Pair!.LastSeenUtc = now;
            var targetKey = (pairId, 1 - auth.Slot);
            if (!_inboxes.TryGetValue(targetKey, out var inbox))
            {
                inbox = new SummaryInbox();
                _inboxes[targetKey] = inbox;
            }
            inbox.Items.RemoveAll(i => now - i.ReceivedAtUtc > SummaryTtl);
            inbox.Items.Add((envelope, now));
            while (inbox.Items.Count > MaxInboxPerDevice) inbox.Items.RemoveAt(0);
            return (true, null, 200, auth.Scope);
        }
    }

    public (bool Ok, string? Error, int StatusCode, SummaryListResponse? Response, string PrincipalScope) GetSummaries(
        Guid pairId, string deviceToken)
    {
        lock (_gate)
        {
            var auth = AuthenticatePairLocked(pairId, deviceToken);
            if (!auth.Ok) return (false, auth.Error, auth.StatusCode, null, "anon");

            var now = _clock();
            auth.Pair!.LastSeenUtc = now;
            var myKey = (pairId, auth.Slot);
            if (!_inboxes.TryGetValue(myKey, out var inbox))
                return (true, null, 200, new SummaryListResponse([]), auth.Scope);

            inbox.Items.RemoveAll(i => now - i.ReceivedAtUtc > SummaryTtl);
            var list = inbox.Items.Select(i => i.Envelope).ToArray();
            inbox.Items.Clear();
            return (true, null, 200, new SummaryListResponse(list), auth.Scope);
        }
    }

    public (bool Ok, string? Error, int StatusCode, bool SnapshotSyncDeferred) RevokePairByDevice(Guid pairId, string deviceToken)
    {
        lock (_gate)
        {
            var auth = AuthenticatePairLocked(pairId, deviceToken);
            if (!auth.Ok) return (false, auth.Error, auth.StatusCode, false);
            return RevokePairAtomicallyLocked(auth.Pair!);
        }
    }

    public (bool Ok, string? Error, int StatusCode, bool SnapshotSyncDeferred) RevokePairByAdmin(Guid pairId)
    {
        lock (_gate)
        {
            if (!_pairs.TryGetValue(pairId, out var pair))
                return (false, "pair_not_found", 404, false);
            return RevokePairAtomicallyLocked(pair);
        }
    }

    public (bool Ok, string Scope) IdentifyDeviceScope(Guid pairId, string? bearerToken)
    {
        if (string.IsNullOrEmpty(bearerToken)) return (false, "anon");
        lock (_gate)
        {
            var auth = AuthenticatePairLocked(pairId, bearerToken);
            return auth.Ok ? (true, auth.Scope) : (false, "anon");
        }
    }

    private (bool Ok, string? Error, int StatusCode, PersistedPair? Pair, int Slot, string Scope) AuthenticatePairLocked(Guid pairId, string bearerToken)
    {
        if (string.IsNullOrWhiteSpace(bearerToken))
            return (false, "unauthorized", 401, null, -1, "anon");
        if (!_pairs.TryGetValue(pairId, out var pair))
            return (false, "pair_not_found", 403, null, -1, "anon");

        var slot = CoordinatorProtocol.FixedTimeHashEquals(pair.Device0TokenHash, bearerToken) ? 0
            : CoordinatorProtocol.FixedTimeHashEquals(pair.Device1TokenHash, bearerToken) ? 1
            : -1;
        if (slot < 0) return (false, "unauthorized", 403, null, -1, "anon");
        if (pair.Revoked || _revokedLedger.ContainsKey(pairId))
            return (false, "pair_revoked", 401, null, -1, "anon");
        return (true, null, 200, pair, slot, $"pair:{pairId:N}:s{slot}");
    }

    private (bool Ok, string? Error, int StatusCode, bool SnapshotSyncDeferred) RevokePairAtomicallyLocked(PersistedPair pair)
    {
        var revokedAt = _revokedLedger.TryGetValue(pair.PairId, out var existingAt)
            ? existingAt
            : (pair.RevokedAtUtc ?? _clock());

        var alreadyInLedger = _revokedLedger.ContainsKey(pair.PairId);
        if (!alreadyInLedger && _revokedLedger.Count >= _maxRevocationLedgerEntries)
            return (false, "revocation_ledger_full", 500, false);

        // 1. 持久撤销账本 revoked-pairs.json 是撤销的权威提交点：首次账本落盘失败绝不误报、不改内存。
        if (!alreadyInLedger)
        {
            var nextLedger = new Dictionary<Guid, DateTimeOffset>(_revokedLedger)
            {
                [pair.PairId] = revokedAt
            };
            try
            {
                PersistRevocationLedger(nextLedger);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return (false, "persistence_failed", 500, false);
            }
            _revokedLedger[pair.PairId] = revokedAt;
        }

        // 2. 账本落盘成功后立即生效：更新内存、拒绝后续授权、清理端点与摘要缓冲，列表立即反映已撤销。
        pair.Revoked = true;
        pair.RevokedAtUtc = revokedAt;
        _endpoints.Remove((pair.PairId, 0));
        _endpoints.Remove((pair.PairId, 1));
        _inboxes.Remove((pair.PairId, 0));
        _inboxes.Remove((pair.PairId, 1));

        // 3. 同步辅助快照 pairs.json；即使 pairs.json 因锁文件或瞬时 IO 替换失败，撤销已持久生效且绝不回退。
        var candidatePairs = BuildPrunedPairsSnapshotLocked(replaced: pair);
        try
        {
            PersistPairsSnapshot(candidatePairs);
            ApplyPairsSnapshotLocked(candidatePairs);
            _pairsSnapshotDirty = false;
            return (true, null, 200, false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _pairsSnapshotDirty = true;
            return (true, null, 200, true);
        }
    }

    private int CountActivePairsLocked() =>
        _pairs.Values.Count(p => !p.Revoked && !_revokedLedger.ContainsKey(p.PairId));

    private List<PersistedPair> BuildPrunedPairsSnapshotLocked(PersistedPair? added = null, PersistedPair? replaced = null)
    {
        var list = _pairs.Values.Select(p =>
        {
            var copy = replaced != null && p.PairId == replaced.PairId ? replaced.Clone() : p.Clone();
            if (_revokedLedger.TryGetValue(copy.PairId, out var ledgerAt))
            {
                copy.Revoked = true;
                copy.RevokedAtUtc ??= ledgerAt;
            }
            return copy;
        }).ToList();
        if (added != null) list.Add(added.Clone());

        // 控制已撤销配对在 pairs.json 中的保留上限，防长期运行内存和文件无限增长；
        // 已移出 pairs.json 的配对永久保留在单调撤销账本 revoked-pairs.json 中，不会被旧备份复活。
        var maxTotal = Math.Min(512, _maxPairs + 64);
        if (list.Count > maxTotal)
        {
            var excess = list.Count - maxTotal;
            var toDrop = list.Where(p => p.Revoked)
                .OrderBy(p => p.RevokedAtUtc ?? p.CreatedAtUtc)
                .Take(excess)
                .Select(p => p.PairId)
                .ToHashSet();
            list.RemoveAll(p => toDrop.Contains(p.PairId));
        }
        return list;
    }

    private void ApplyPairsSnapshotLocked(List<PersistedPair> snapshot)
    {
        _pairs.Clear();
        foreach (var p in snapshot) _pairs[p.PairId] = p;
    }

    private static (InviteSlot Mine, InviteSlot? Peer)? FindSlotLocked(InviteRecord invite, string slotToken)
    {
        if (string.IsNullOrWhiteSpace(slotToken)) return null;
        if (invite.Slot0 != null && CoordinatorProtocol.FixedTimeHashEquals(invite.Slot0.SlotTokenHash, slotToken))
            return (invite.Slot0, invite.Slot1);
        if (invite.Slot1 != null && CoordinatorProtocol.FixedTimeHashEquals(invite.Slot1.SlotTokenHash, slotToken))
            return (invite.Slot1, invite.Slot0);
        return null;
    }

    private void PruneInvitesLocked(DateTimeOffset now)
    {
        var expired = _invites.Where(kv => now >= kv.Value.ExpiresAtUtc.AddSeconds(30) || kv.Value.Cancelled).Select(kv => kv.Key).ToArray();
        foreach (var id in expired)
        {
            ClearInviteResourcesLocked(_invites[id]);
            _invites.Remove(id);
        }
    }

    private void ClearInviteResourcesLocked(InviteRecord invite)
    {
        if (invite.Slot0 != null) invite.Slot0.PendingCoordinatorToken = null;
        if (invite.Slot1 != null) invite.Slot1.PendingCoordinatorToken = null;
        if (!invite.Confirmed)
        {
            _endpoints.Remove((invite.PairId, 0));
            _endpoints.Remove((invite.PairId, 1));
            _inboxes.Remove((invite.PairId, 0));
            _inboxes.Remove((invite.PairId, 1));
        }
    }

    private static bool IsValidSummaryEnvelope(EncryptedSummaryEnvelope envelope)
    {
        if (envelope.SessionId == Guid.Empty || envelope.Sequence <= 0) return false;
        try
        {
            var nonce = Convert.FromBase64String(envelope.NonceBase64 ?? "");
            var cipher = Convert.FromBase64String(envelope.CiphertextBase64 ?? "");
            var tag = Convert.FromBase64String(envelope.TagBase64 ?? "");
            return nonce.Length == 12 && tag.Length == 16 && cipher.Length is >= 2 and <= CoordinatorProtocol.MaxSummaryCiphertextBytes;
        }
        catch (FormatException) { return false; }
    }

    private static bool IsValidEndpointsEnvelope(EncryptedEndpointsEnvelope envelope, DateTimeOffset nowUtc)
    {
        if (envelope.SessionId == Guid.Empty || envelope.Sequence <= 0) return false;
        if (envelope.ExpiresAtUtc <= envelope.IssuedAtUtc ||
            envelope.ExpiresAtUtc - envelope.IssuedAtUtc > TimeSpan.FromSeconds(CoordinatorProtocol.MaxEndpointTtlSeconds) ||
            envelope.ExpiresAtUtc <= nowUtc)
            return false;
        try
        {
            var nonce = Convert.FromBase64String(envelope.NonceBase64 ?? "");
            var cipher = Convert.FromBase64String(envelope.CiphertextBase64 ?? "");
            var tag = Convert.FromBase64String(envelope.TagBase64 ?? "");
            return nonce.Length == 12 && tag.Length == 16 && cipher.Length is >= 2 and <= CoordinatorProtocol.MaxEndpointsCiphertextBytes;
        }
        catch (FormatException) { return false; }
    }

    private void LoadState()
    {
        LoadRevocationLedger();
        if (!File.Exists(_stateFile)) return;
        var raw = ReadBoundedFile(_stateFile);
        var state = JsonSerializer.Deserialize<PersistedState>(raw, CoordinatorProtocol.StrictJson)
            ?? throw new InvalidDataException("pairs.json 内容为空。");
        if (state.Schema != 1 || state.Pairs == null || state.Pairs.Count > 1024)
            throw new InvalidDataException("pairs.json 版本不受支持或条目数超出限制。");

        var ledgerExpanded = false;
        foreach (var pair in state.Pairs)
        {
            ValidatePersistedPair(pair);
            if (_pairs.ContainsKey(pair.PairId))
                throw new InvalidDataException("pairs.json 包含重复的 PairId。");

            // 合并单调撤销账本：即使 pairs.json 被旧备份覆盖，凡在撤销账本中登记过的配对一律保持撤销状态。
            if (_revokedLedger.TryGetValue(pair.PairId, out var ledgerAt))
            {
                pair.Revoked = true;
                pair.RevokedAtUtc ??= ledgerAt;
            }
            else if (pair.Revoked)
            {
                if (_revokedLedger.Count >= _maxRevocationLedgerEntries)
                    throw new InvalidDataException("合并撤销记录后超出撤销账本容量上限。");
                _revokedLedger[pair.PairId] = pair.RevokedAtUtc ?? _clock();
                ledgerExpanded = true;
            }
            _pairs[pair.PairId] = pair;
        }
        if (_revokedLedger.Count + CountActivePairsLocked() > _maxRevocationLedgerEntries)
            throw new InvalidDataException("已有活跃配对与撤销账本总数超出安全容量上限。");
        if (ledgerExpanded) PersistRevocationLedger(_revokedLedger);
    }

    private void LoadRevocationLedger()
    {
        if (!File.Exists(_revocationFile)) return;
        var raw = ReadBoundedFile(_revocationFile);
        var ledger = JsonSerializer.Deserialize<RevocationLedger>(raw, CoordinatorProtocol.StrictJson)
            ?? throw new InvalidDataException("revoked-pairs.json 内容为空。");
        if (ledger.Schema != 1 || ledger.Revoked == null || ledger.Revoked.Count > _maxRevocationLedgerEntries)
            throw new InvalidDataException("revoked-pairs.json 版本不受支持或条目数超出限制。");
        foreach (var entry in ledger.Revoked)
        {
            if (entry.PairId == Guid.Empty) throw new InvalidDataException("revoked-pairs.json 含无效 PairId。");
            if (_revokedLedger.ContainsKey(entry.PairId)) continue;
            if (_revokedLedger.Count >= _maxRevocationLedgerEntries)
                throw new InvalidDataException("revoked-pairs.json 条目数超出上限。");
            _revokedLedger[entry.PairId] = entry.RevokedAtUtc;
        }
    }

    private static void ValidatePersistedPair(PersistedPair pair)
    {
        if (pair == null || pair.PairId == Guid.Empty || pair.Device0Id == Guid.Empty || pair.Device1Id == Guid.Empty ||
            pair.Device0Id == pair.Device1Id)
            throw new InvalidDataException("pairs.json 中存在无效的设备标识。");
        _ = CoordinatorInvitation.NormalizeHex(pair.Device0TokenHash, 64, "Device0TokenHash");
        _ = CoordinatorInvitation.NormalizeHex(pair.Device1TokenHash, 64, "Device1TokenHash");
    }

    private static string ReadBoundedFile(string path)
    {
        var info = new FileInfo(path);
        if (info.Length > MaxPersistedFileBytes)
            throw new InvalidDataException($"持久化文件超出大小上限：{Path.GetFileName(path)}");
        return File.ReadAllText(path);
    }

    private void PersistPairsSnapshot(List<PersistedPair> pairs)
    {
        var state = new PersistedState { Schema = 1, Pairs = pairs };
        WriteAtomicRestricted(_stateFile, JsonSerializer.Serialize(state));
    }

    private void PersistRevocationLedger(Dictionary<Guid, DateTimeOffset> ledger)
    {
        var model = new RevocationLedger
        {
            Schema = 1,
            Revoked = ledger.Select(kv => new RevokedEntry { PairId = kv.Key, RevokedAtUtc = kv.Value }).ToList()
        };
        WriteAtomicRestricted(_revocationFile, JsonSerializer.Serialize(model));
    }

    private void WriteAtomicRestricted(string targetPath, string data)
    {
        Directory.CreateDirectory(_dataDir);
        var temp = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

            using (var fs = new FileStream(temp, options))
            using (var writer = new StreamWriter(fs))
            {
                writer.Write(data);
                writer.Flush();
                fs.Flush(flushToDisk: true);
            }
            if (File.ReadAllText(temp) != data) throw new IOException("写入回读校验失败。");
            File.Move(temp, targetPath, true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static string RandomTokenHex() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
}
