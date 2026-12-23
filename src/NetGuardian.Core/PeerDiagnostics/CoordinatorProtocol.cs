using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace NetGuardian.Core.PeerDiagnostics;

/// <summary>协调节点短效邀请（NG2）：仅包含 HTTPS 节点地址、可选证书指纹与一次性授权。</summary>
public sealed record CoordinatorInvitation(string ServerUrl, string? ServerCertPin, Guid InviteId, string InviteSecret)
{
    public const string Prefix = "NG2/";
    public string ServerHost => new Uri(ServerUrl, UriKind.Absolute).Authority;

    public string Format()
    {
        var normalized = NormalizeServerUrl(ServerUrl);
        var pin = NormalizeOptionalPin(ServerCertPin) ?? "-";
        var secret = NormalizeHex(InviteSecret, 64, nameof(InviteSecret));
        if (InviteId == Guid.Empty) throw new FormatException("邀请编号无效。");
        var encodedUrl = Base64UrlEncode(Encoding.UTF8.GetBytes(normalized));
        return $"NG2/{encodedUrl}/{pin}/{InviteId:N}/{secret}";
    }

    public static CoordinatorInvitation Parse(string input)
    {
        if (string.IsNullOrWhiteSpace(input) || input.Length > 512)
            throw new FormatException("协调节点邀请格式无效。");
        var parts = input.Trim().Split('/');
        if (parts.Length != 5 || parts[0] != "NG2")
            throw new FormatException("协调节点邀请前缀无效。");
        var urlBytes = Base64UrlDecode(parts[1]);
        if (urlBytes.Length is < 8 or > 256)
            throw new FormatException("协调节点地址长度无效。");
        var url = NormalizeServerUrl(Encoding.UTF8.GetString(urlBytes));
        var pin = parts[2] == "-" ? null : NormalizeHex(parts[2], 64, "pin");
        if (parts[3].Length != 32 || !Guid.TryParseExact(parts[3], "N", out var inviteId) || inviteId == Guid.Empty)
            throw new FormatException("邀请编号无效。");
        var secret = NormalizeHex(parts[4], 64, "secret");
        return new(url, pin, inviteId, secret);
    }

    public static string NormalizeServerUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Length > 256 || url.Any(char.IsControl))
            throw new FormatException("协调节点地址无效。");
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
            !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(uri.Host) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment) ||
            uri.AbsolutePath is not ("/" or ""))
            throw new FormatException("协调节点必须使用不含凭据与路径参数的 HTTPS 地址。");
        var builder = new UriBuilder(uri) { Path = string.Empty, Query = string.Empty, Fragment = string.Empty };
        return builder.Uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
    }

    public static string? NormalizeOptionalPin(string? pin) =>
        string.IsNullOrWhiteSpace(pin) || pin == "-" ? null : NormalizeHex(pin.Trim(), 64, nameof(pin));

    public static string NormalizeHex(string? value, int expectedLength, string name)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length != expectedLength || !value.All(Uri.IsHexDigit))
            throw new FormatException($"{name} 格式无效。");
        _ = Convert.FromHexString(value);
        return value.ToUpperInvariant();
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Base64UrlDecode(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 384) throw new FormatException();
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded = (padded.Length % 4) switch
        {
            0 => padded,
            2 => padded + "==",
            3 => padded + "=",
            _ => throw new FormatException()
        };
        return Convert.FromBase64String(padded);
    }
}

/// <summary>协调节点与客户端共享的受限协议模型，不含任意自由文本或远控载荷。</summary>
public static class CoordinatorProtocol
{
    public const int Version = 2;
    public const int DefaultDirectPort = 48736;
    public const int MaxEndpoints = 8;
    public const int MaxSummaryCiphertextBytes = 768;
    public const int MaxSummaryPlaintextBytes = 512;
    public const int MaxEndpointsCiphertextBytes = 768;
    public const int MaxEndpointsPlaintextBytes = 512;
    public const int MaxRequestBodyBytes = 8192;
    public const int MaxResponseBodyBytes = 65536;
    public const int ReplayWindowSeconds = 60;
    public const int MinInviteTtlSeconds = 60;
    public const int DefaultInviteTtlSeconds = 300;
    public const int MaxInviteTtlSeconds = 900;
    public const int MaxEndpointTtlSeconds = 60;
    public const int DefaultPairsPageLimit = 50;
    public const int MaxPairsPageLimit = 100;

    public static readonly JsonSerializerOptions StrictJson = new()
    {
        PropertyNameCaseInsensitive = true,
        MaxDepth = 8,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static IPEndPoint ParseEndpoint(string endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint) || endpoint.Length > 24) throw new FormatException("端点格式无效。");
        var colon = endpoint.LastIndexOf(':');
        if (colon <= 0 || colon >= endpoint.Length - 1) throw new FormatException("端点缺少端口。");
        var ip = DirectSession.ParseAddress(endpoint[..colon]);
        if (!int.TryParse(endpoint[(colon + 1)..], out var port) || port is < 1024 or > 65535)
            throw new FormatException("端点端口超出范围。");
        return new(ip, port);
    }

    public static bool IsLinkLocal(IPAddress ip)
    {
        var bytes = ip.GetAddressBytes();
        return bytes.Length == 4 && bytes[0] == 169 && bytes[1] == 254;
    }

    public static IPEndPoint[] ValidateClientCandidates(
        IEnumerable<string>? raw,
        int expectedDirectPort,
        bool allowLoopback = false,
        bool allowAnyPort = false)
    {
        if (raw == null) return [];
        var result = new List<IPEndPoint>(MaxEndpoints);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in raw)
        {
            if (result.Count >= MaxEndpoints) break;
            IPEndPoint ep;
            try { ep = ParseEndpoint(item); }
            catch (FormatException) { continue; }

            if (!allowLoopback && IPAddress.IsLoopback(ep.Address)) continue;
            if (IsLinkLocal(ep.Address)) continue;
            if (!allowAnyPort && ep.Port != expectedDirectPort) continue;

            var key = $"{ep.Address}:{ep.Port}";
            if (seen.Add(key)) result.Add(ep);
        }
        return result.ToArray();
    }

    public static string[] NormalizeEndpoints(IEnumerable<string>? raw)
    {
        if (raw == null) return [];
        var normalized = new List<string>(MaxEndpoints);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in raw)
        {
            var ep = ParseEndpoint(item);
            var text = $"{ep.Address}:{ep.Port}";
            if (seen.Add(text))
            {
                normalized.Add(text);
                if (normalized.Count >= MaxEndpoints) break;
            }
        }
        return normalized.ToArray();
    }

    public static string HashSecretHex(string secret) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    public static bool FixedTimeHashEquals(string expectedHex, string providedSecret)
    {
        if (expectedHex.Length != 64 || !expectedHex.All(Uri.IsHexDigit) || string.IsNullOrEmpty(providedSecret)) return false;
        var providedHash = SHA256.HashData(Encoding.UTF8.GetBytes(providedSecret));
        return CryptographicOperations.FixedTimeEquals(Convert.FromHexString(expectedHex), providedHash);
    }
}

public sealed record HealthResponse(string Status, int Protocol, string Version);
public sealed record CreateInviteRequest(int TtlSeconds = CoordinatorProtocol.DefaultInviteTtlSeconds);
public sealed record CreateInviteResponse(Guid InviteId, string Invitation, DateTimeOffset ExpiresAtUtc);
public sealed record PairSummaryInfo(Guid PairId, DateTimeOffset CreatedAtUtc, bool Revoked, DateTimeOffset? RevokedAtUtc, DateTimeOffset? LastSeenUtc);
public sealed record ListPairsResponse(PairSummaryInfo[] Pairs, int Total = 0, int Offset = 0, int Limit = CoordinatorProtocol.DefaultPairsPageLimit, bool HasMore = false);

public sealed record JoinPairingRequest(
    Guid InviteId,
    string InviteSecret,
    string CertPin,
    string EcdhPublicKeyBase64,
    string[] Endpoints);

public sealed record JoinPairingResponse(
    string SlotToken,
    int SlotIndex,
    Guid PairId,
    Guid DeviceId,
    DateTimeOffset ExpiresAtUtc);

public sealed record PairingStatusResponse(
    string State,
    string? PeerCertPin,
    string? PeerEcdhPublicKeyBase64,
    Guid? PeerDeviceId,
    string? CoordinatorToken);

public sealed record ConfirmPairingRequest(bool Accept, string? SasCommitmentHex);
public sealed record ConfirmPairingResponse(string State, string? CoordinatorToken);

/// <summary>端到端加密并绑定配对/方向/有效期的候选直连端点信封，防协调节点伪造或 SSRF 注入。</summary>
public sealed record EncryptedEndpointsEnvelope(
    Guid SessionId,
    long Sequence,
    DateTimeOffset IssuedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    string NonceBase64,
    string CiphertextBase64,
    string TagBase64);

public sealed record EncryptedSummaryEnvelope(
    Guid SessionId,
    long Sequence,
    DateTimeOffset SentAtUtc,
    string NonceBase64,
    string CiphertextBase64,
    string TagBase64);

/// <summary>单次合并同步请求：将端点上报、摘要发送与对端拉取合并为单次 HTTPS 往返。</summary>
public sealed record SyncPairRequest(
    EncryptedEndpointsEnvelope? Endpoints,
    EncryptedSummaryEnvelope? Summary,
    bool DirectConnected);

public sealed record SyncPairResponse(
    EncryptedEndpointsEnvelope? PeerEndpoints,
    long PeerEndpointsVersion,
    DateTimeOffset? PeerUpdatedAtUtc,
    EncryptedSummaryEnvelope[] Envelopes,
    int LeaseSeconds);

public sealed record SummaryListResponse(EncryptedSummaryEnvelope[] Envelopes);
public sealed record RevokeResponse(bool Revoked);

/// <summary>端到端 ECDH P-256 协商：在不向协调节点暴露秘密的前提下派生 6 位核对码、直连令牌与摘要加密密钥。</summary>
public sealed record DerivedPairSecrets(string SasCode, string SasCommitmentHex, string DirectTokenHex, string E2eeKeyHex);

public static class PeerKeyAgreement
{
    public static ECDiffieHellman CreateEphemeral() => ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);

    public static string ExportPublicKeyBase64(ECDiffieHellman ecdh) =>
        Convert.ToBase64String(ecdh.PublicKey.ExportSubjectPublicKeyInfo());

    public static DerivedPairSecrets Derive(
        ECDiffieHellman localEcdh,
        string localCertPin,
        string peerCertPin,
        string peerPublicKeyBase64,
        Guid inviteId)
    {
        if (inviteId == Guid.Empty) throw new FormatException("邀请编号无效。");
        var normLocalPin = CoordinatorInvitation.NormalizeHex(localCertPin, 64, nameof(localCertPin));
        var normPeerPin = CoordinatorInvitation.NormalizeHex(peerCertPin, 64, nameof(peerCertPin));
        var localPub = ExportPublicKeyBase64(localEcdh);
        var peerPubBytes = Convert.FromBase64String(peerPublicKeyBase64);
        if (peerPubBytes.Length is < 64 or > 160) throw new CryptographicException("对端公钥长度无效。");

        using var peerKey = ECDiffieHellman.Create();
        peerKey.ImportSubjectPublicKeyInfo(peerPubBytes, out var read);
        if (read != peerPubBytes.Length || peerKey.KeySize != 256)
            throw new CryptographicException("对端公钥不是有效的 P-256 密钥。");
        var normPeerPub = Convert.ToBase64String(peerKey.PublicKey.ExportSubjectPublicKeyInfo());

        var shared = localEcdh.DeriveRawSecretAgreement(peerKey.PublicKey);
        try
        {
            var left = $"{normLocalPin}|{localPub}";
            var right = $"{normPeerPin}|{normPeerPub}";
            var ordered = string.CompareOrdinal(left, right) <= 0 ? $"{left}||{right}" : $"{right}||{left}";
            var salt = SHA256.HashData(Encoding.UTF8.GetBytes($"{inviteId:N}||{ordered}"));

            var sasBytes = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 4, salt, "NG2-SAS-v1"u8.ToArray());
            var sasCode = (BinaryPrimitives.ReadUInt32BigEndian(sasBytes) % 1_000_000u).ToString("D6");
            var commitment = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"NG2-CONFIRM-v1|{inviteId:N}|{sasCode}")));
            var directToken = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, salt, "NG2-DIRECT-v1"u8.ToArray());
            var e2eeKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, salt, "NG2-E2EE-v1"u8.ToArray());
            try
            {
                return new(sasCode, commitment, Convert.ToHexString(directToken), Convert.ToHexString(e2eeKey));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(directToken);
                CryptographicOperations.ZeroMemory(e2eeKey);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(shared);
        }
    }
}

/// <summary>端到端 AES-256-GCM 诊断摘要与候选端点加密器：仅封装受限固定字段，绑定配对、方向与有效期。</summary>
public static class PeerSummaryCrypto
{
    private sealed record SummaryPayload(int Schema, DateTimeOffset SentAtUtc, Reading Reading);
    private sealed record EndpointsPayload(int Schema, DateTimeOffset IssuedAtUtc, DateTimeOffset ExpiresAtUtc, string[] Endpoints);

    public static EncryptedSummaryEnvelope Encrypt(
        string e2eeKeyHex,
        Guid pairId,
        Guid senderDeviceId,
        Guid receiverDeviceId,
        Guid sessionId,
        long sequence,
        Reading reading,
        DateTimeOffset nowUtc)
    {
        if (!reading.Valid || sequence <= 0 || sessionId == Guid.Empty)
            throw new InvalidDataException("诊断摘要无效。");
        if ((nowUtc - reading.At).Duration() > TimeSpan.FromSeconds(5))
            throw new InvalidDataException("诊断样本已过期，禁止当作新样本封装。");

        var key = Convert.FromHexString(CoordinatorInvitation.NormalizeHex(e2eeKeyHex, 64, nameof(e2eeKeyHex)));
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(new SummaryPayload(1, nowUtc, reading), CoordinatorProtocol.StrictJson);
        if (plaintext.Length is < 2 or > CoordinatorProtocol.MaxSummaryPlaintextBytes)
            throw new InvalidDataException("诊断摘要大小超限。");

        var nonce = RandomNumberGenerator.GetBytes(12);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];
        var aad = BuildSummaryAad(pairId, senderDeviceId, receiverDeviceId, sessionId, sequence, nowUtc);
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(nonce, plaintext, ciphertext, tag, aad);
            return new(sessionId, sequence, nowUtc,
                Convert.ToBase64String(nonce),
                Convert.ToBase64String(ciphertext),
                Convert.ToBase64String(tag));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public static Reading Decrypt(
        string e2eeKeyHex,
        Guid pairId,
        Guid expectedSenderDeviceId,
        Guid localDeviceId,
        EncryptedSummaryEnvelope envelope,
        DateTimeOffset nowUtc,
        TimeSpan maxAge)
    {
        if (envelope.Sequence <= 0 || envelope.SessionId == Guid.Empty)
            throw new CryptographicException("摘要序号无效。");
        if ((nowUtc - envelope.SentAtUtc).Duration() > maxAge)
            throw new CryptographicException("摘要已过期。");

        var nonce = Convert.FromBase64String(envelope.NonceBase64);
        var ciphertext = Convert.FromBase64String(envelope.CiphertextBase64);
        var tag = Convert.FromBase64String(envelope.TagBase64);
        if (nonce.Length != 12 || tag.Length != 16 || ciphertext.Length is < 2 or > CoordinatorProtocol.MaxSummaryCiphertextBytes)
            throw new CryptographicException("摘要密文结构无效。");

        var key = Convert.FromHexString(CoordinatorInvitation.NormalizeHex(e2eeKeyHex, 64, nameof(e2eeKeyHex)));
        var plaintext = new byte[ciphertext.Length];
        var aad = BuildSummaryAad(pairId, expectedSenderDeviceId, localDeviceId, envelope.SessionId, envelope.Sequence, envelope.SentAtUtc);
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, aad);
            var payload = JsonSerializer.Deserialize<SummaryPayload>(plaintext, CoordinatorProtocol.StrictJson)
                ?? throw new CryptographicException("摘要内容为空。");
            if (payload.Schema != 1 || payload.Reading is not { Valid: true } ||
                (payload.SentAtUtc - envelope.SentAtUtc).Duration() > TimeSpan.FromSeconds(5) ||
                (envelope.SentAtUtc - payload.Reading.At).Duration() > TimeSpan.FromSeconds(5) ||
                (nowUtc - payload.Reading.At).Duration() > maxAge)
                throw new CryptographicException("摘要字段或样本时间戳未通过校验。");
            return payload.Reading;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public static EncryptedEndpointsEnvelope EncryptEndpoints(
        string e2eeKeyHex,
        Guid pairId,
        Guid senderDeviceId,
        Guid receiverDeviceId,
        Guid sessionId,
        long sequence,
        string[] endpoints,
        DateTimeOffset nowUtc,
        TimeSpan ttl)
    {
        if (sequence <= 0 || sessionId == Guid.Empty) throw new InvalidDataException("端点序号无效。");
        if (ttl <= TimeSpan.Zero || ttl > TimeSpan.FromSeconds(CoordinatorProtocol.MaxEndpointTtlSeconds))
            throw new InvalidDataException("端点有效期超出上限。");
        var normalized = CoordinatorProtocol.NormalizeEndpoints(endpoints);
        var expiresAt = nowUtc.Add(ttl);
        var key = Convert.FromHexString(CoordinatorInvitation.NormalizeHex(e2eeKeyHex, 64, nameof(e2eeKeyHex)));
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(new EndpointsPayload(1, nowUtc, expiresAt, normalized), CoordinatorProtocol.StrictJson);
        if (plaintext.Length is < 2 or > CoordinatorProtocol.MaxEndpointsPlaintextBytes)
            throw new InvalidDataException("端点载荷大小超限。");

        var nonce = RandomNumberGenerator.GetBytes(12);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];
        var aad = BuildEndpointsAad(pairId, senderDeviceId, receiverDeviceId, sessionId, sequence, nowUtc, expiresAt);
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(nonce, plaintext, ciphertext, tag, aad);
            return new(sessionId, sequence, nowUtc, expiresAt,
                Convert.ToBase64String(nonce),
                Convert.ToBase64String(ciphertext),
                Convert.ToBase64String(tag));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public static (IPEndPoint[] Endpoints, DateTimeOffset ExpiresAtUtc) DecryptEndpoints(
        string e2eeKeyHex,
        Guid pairId,
        Guid expectedSenderDeviceId,
        Guid localDeviceId,
        EncryptedEndpointsEnvelope envelope,
        DateTimeOffset nowUtc,
        int expectedDirectPort,
        bool allowLoopback = false,
        bool allowAnyPort = false)
    {
        if (envelope.Sequence <= 0 || envelope.SessionId == Guid.Empty)
            throw new CryptographicException("端点序号无效。");
        if (envelope.ExpiresAtUtc <= envelope.IssuedAtUtc ||
            envelope.ExpiresAtUtc - envelope.IssuedAtUtc > TimeSpan.FromSeconds(CoordinatorProtocol.MaxEndpointTtlSeconds) ||
            nowUtc >= envelope.ExpiresAtUtc ||
            envelope.IssuedAtUtc > nowUtc.AddSeconds(15))
            throw new CryptographicException("候选端点已过期或时间无效。");

        var nonce = Convert.FromBase64String(envelope.NonceBase64);
        var ciphertext = Convert.FromBase64String(envelope.CiphertextBase64);
        var tag = Convert.FromBase64String(envelope.TagBase64);
        if (nonce.Length != 12 || tag.Length != 16 || ciphertext.Length is < 2 or > CoordinatorProtocol.MaxEndpointsCiphertextBytes)
            throw new CryptographicException("端点密文结构无效。");

        var key = Convert.FromHexString(CoordinatorInvitation.NormalizeHex(e2eeKeyHex, 64, nameof(e2eeKeyHex)));
        var plaintext = new byte[ciphertext.Length];
        var aad = BuildEndpointsAad(pairId, expectedSenderDeviceId, localDeviceId, envelope.SessionId, envelope.Sequence, envelope.IssuedAtUtc, envelope.ExpiresAtUtc);
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, aad);
            var payload = JsonSerializer.Deserialize<EndpointsPayload>(plaintext, CoordinatorProtocol.StrictJson)
                ?? throw new CryptographicException("端点载荷为空。");
            if (payload.Schema != 1 || payload.IssuedAtUtc != envelope.IssuedAtUtc || payload.ExpiresAtUtc != envelope.ExpiresAtUtc)
                throw new CryptographicException("端点元数据与外层不一致。");
            var validated = CoordinatorProtocol.ValidateClientCandidates(payload.Endpoints, expectedDirectPort, allowLoopback, allowAnyPort);
            return (validated, payload.ExpiresAtUtc);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static byte[] BuildSummaryAad(Guid pairId, Guid senderId, Guid receiverId, Guid sessionId, long sequence, DateTimeOffset sentAtUtc) =>
        Encoding.UTF8.GetBytes($"NG2-SUMMARY-v1|{pairId:N}|{senderId:N}|{receiverId:N}|{sessionId:N}|{sequence}|{sentAtUtc.ToUnixTimeMilliseconds()}");

    private static byte[] BuildEndpointsAad(Guid pairId, Guid senderId, Guid receiverId, Guid sessionId, long sequence, DateTimeOffset issuedAtUtc, DateTimeOffset expiresAtUtc) =>
        Encoding.UTF8.GetBytes($"NG2-ENDPOINTS-v1|{pairId:N}|{senderId:N}|{receiverId:N}|{sessionId:N}|{sequence}|{issuedAtUtc.ToUnixTimeMilliseconds()}|{expiresAtUtc.ToUnixTimeMilliseconds()}");
}

/// <summary>有界端到端序号防重放窗口。</summary>
internal sealed class SummaryReplayGuard
{
    private readonly Dictionary<Guid, long> _highest = [];
    private readonly Queue<Guid> _order = new();

    public bool TryAccept(Guid sessionId, long sequence)
    {
        if (sessionId == Guid.Empty || sequence <= 0) return false;
        if (_highest.TryGetValue(sessionId, out var seen))
        {
            if (sequence <= seen) return false;
            _highest[sessionId] = sequence;
            return true;
        }
        if (_order.Count >= 16)
        {
            var oldest = _order.Dequeue();
            _highest.Remove(oldest);
        }
        _order.Enqueue(sessionId);
        _highest[sessionId] = sequence;
        return true;
    }
}

/// <summary>协调节点日志与异常脱敏工具：屏蔽邀请串、令牌与长十六进制凭据。</summary>
public static class CoordinatorRedaction
{
    private static readonly Regex SecretPattern = new(
        @"(NG[12]/[^\s""']+|Bearer\s+[^\s""']+|[0-9a-fA-F]{48,})",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public static string MaskId(Guid id) => id == Guid.Empty ? "00000000" : id.ToString("N")[..8];

    public static string Sanitize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return SecretPattern.Replace(text, "[REDACTED]");
    }
}
