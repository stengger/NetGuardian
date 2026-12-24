using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace NetGuardian.Core.PeerDiagnostics;

public enum PeerPhase { Idle, Listening, Connecting, Confirm, Waiting, Connected, SummaryOnly, Retrying, Ended }
public enum PeerSyncHealth { None, Healthy, WaitingPeer, SyncDelayed, LeaseExpired }
public sealed record PeerSyncInfo(
    PeerSyncHealth Health,
    bool LeaseValid,
    int ConsecutiveFailures,
    CoordinatorFailureKind LastFailureKind,
    DateTimeOffset? LastSummaryReceivedUtc,
    Reading? LastSummaryReading);
public sealed record PeerStatus(
    PeerPhase Phase,
    string? Code = null,
    Link? Link = null,
    string? CoordinatorHost = null,
    PeerSyncInfo? Sync = null);

public sealed class DirectSession(DeviceStore store, Func<Reading?> latest, int port = 48736)
{
    private sealed record Hello(Guid Id, string Token);
    private sealed record Grant(Guid Id, string Token, string Code);
    private sealed record ChannelKeys(byte[] Keys, int Port);
    private sealed record Pulse(long Sent, Delivery? Received, Reading? Reading, DateTimeOffset Time);
    private volatile PeerStatus _status = new(PeerPhase.Idle);
    private volatile TaskCompletionSource<bool>? _decision;
    private DeviceStore.Trust? _trust;
    private string? _secret;
    private long _expiry;
    private long _lastPulse;
    private int _started;
    public PeerStatus Status
    {
        get
        {
            var current = _status;
            return current.Phase == PeerPhase.Connected && Environment.TickCount64 - Interlocked.Read(ref _lastPulse) > 3000
                ? new(PeerPhase.Retrying) : current;
        }
    }
    public string? Invitation { get; private set; }

    public static IPAddress ParseAddress(string address)
    {
        if (!IPAddress.TryParse(address, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork ||
            ip.ToString() != address || ip.GetAddressBytes()[0] is 0 or >= 224) throw new FormatException();
        return ip;
    }

    public bool Confirm(string code, bool accept) =>
        _status is { Phase: PeerPhase.Confirm } status && status.Code == code && _decision?.TrySetResult(accept) == true;

    internal static string Pin(X509Certificate certificate) => certificate.GetCertHashString(HashAlgorithmName.SHA256);
    internal static string Secret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    internal static bool Match(string value, string? input)
    {
        if (input is not { Length: 64 } || !input.All(Uri.IsHexDigit)) return false;
        try { return CryptographicOperations.FixedTimeEquals(Convert.FromHexString(value), Convert.FromHexString(input)); }
        catch (FormatException) { return false; }
    }

    public async Task RunAsync(bool host, string addressOrInvite, Guid? known, CancellationToken token)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) throw new InvalidOperationException();
        try
        {
            _trust = known.HasValue ? store.Get(known.Value) : null;
            if (_trust != null && host != _trust.Device.Host) throw new UnauthorizedAccessException();
            using var certificate = host ? store.Identity() : null;
            var pin = host ? Pin(certificate!) : _trust?.Pin;
            var address = _trust?.Device.Address ?? addressOrInvite;
            if (_trust == null)
            {
                _expiry = Environment.TickCount64 + 300000;
                if (host)
                {
                    _secret = Secret();
                    Invitation = $"NG1/{ParseAddress(address)}/{pin}/{_secret}";
                }
                else
                {
                    var parts = addressOrInvite.Split('/');
                    if (parts.Length != 4 || parts[0] != "NG1" || parts[2].Length != 64 || parts[3].Length != 64)
                        throw new FormatException();
                    address = parts[1];
                    pin = parts[2];
                    _secret = parts[3];
                    _ = Convert.FromHexString(pin);
                    _ = Convert.FromHexString(_secret);
                }
            }
            var ip = ParseAddress(address);
            using var listener = host ? new TcpListener(IPAddress.IsLoopback(ip) ? ip : IPAddress.Any, port) : null;
            listener?.Start(4);
            var failures = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (_trust != null) _trust = store.Get(_trust.Device.Id);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                if (_trust == null) deadline.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(0, _expiry - Environment.TickCount64)));
                try
                {
                    _status = new(host ? PeerPhase.Listening : PeerPhase.Connecting);
                    using var tcp = listener != null ? await listener.AcceptTcpClientAsync(deadline.Token) : new TcpClient(AddressFamily.InterNetwork);
                    deadline.CancelAfter(8000);
                    if (!host) await tcp.ConnectAsync(ip, port, deadline.Token);
                    tcp.NoDelay = true;
                    using var tls = host ? new SslStream(tcp.GetStream()) :
                        new SslStream(tcp.GetStream(), false, (_, cert, _, _) => cert != null && Pin(cert) == pin);
                    if (host)
                        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                        {
                            ServerCertificate = certificate, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                            AllowRenegotiation = false, AllowTlsResume = false
                        }, deadline.Token);
                    else
                        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                        {
                            TargetHost = "NetGuardian-Peer", EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                            AllowRenegotiation = false, AllowTlsResume = false
                        }, deadline.Token);
                    await Authenticate(tls, host, pin!, ip, deadline);
                    failures = 0;
                    await Exchange(tls, tcp, host, token);
                }
                catch (Exception e) when (!token.IsCancellationRequested && e is IOException or SocketException
                    or AuthenticationException or OperationCanceledException or JsonException or FormatException or InvalidDataException)
                {
                    if (_trust == null && (_secret == null || !host || Environment.TickCount64 >= _expiry))
                        throw new AuthenticationException("配对未完成", e);
                    if (!host && failures >= 8) throw new IOException("重连次数已用尽", e);
                    _status = new(PeerPhase.Retrying);
                    await Task.Delay(host ? 300 : Math.Min(15000, 1000 << Math.Min(4, failures++)), token);
                }
            }
        }
        finally
        {
            _decision = null;
            _status = new(PeerPhase.Ended);
            _secret = Invitation = null;
        }
    }

    private async Task Authenticate(SslStream tls, bool host, string pin, IPAddress address, CancellationTokenSource deadline)
    {
        var ct = deadline.Token;
        if (host)
        {
            var request = await Read<Hello>(tls, ct);
            if (request.Id != (_trust?.Device.Id ?? Guid.Empty) || !Match(_trust?.Token ?? _secret!, request.Token))
                throw new AuthenticationException();
        }
        else await Write(tls, new Hello(_trust?.Device.Id ?? Guid.Empty, _trust?.Token ?? _secret!), ct);

        if (_trust != null)
        {
            if (store.Get(_trust.Device.Id) != _trust) throw new UnauthorizedAccessException();
            if (host) await Write(tls, true, ct);
            else if (!await Read<bool>(tls, ct)) throw new AuthenticationException();
            return;
        }

        // 邀请一经验证即作废。新的长期凭据只在固定证书的 TLS 通道中下发。
        _secret = Invitation = null;
        if (_expiry <= Environment.TickCount64) throw new AuthenticationException();
        deadline.CancelAfter(TimeSpan.FromMilliseconds(Math.Clamp(_expiry - Environment.TickCount64, 1, 90000)));
        var grant = host ? new Grant(Guid.NewGuid(), Secret(), RandomNumberGenerator.GetInt32(1000000).ToString("D6"))
            : await Read<Grant>(tls, ct);
        if (host) await Write(tls, grant, ct);
        if (grant.Code?.Length != 6 || !grant.Code.All(char.IsAsciiDigit) || grant.Token?.Length != 64 ||
            grant.Id == Guid.Empty) throw new AuthenticationException();
        _ = Convert.FromHexString(grant.Token);
        _decision = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _status = new(PeerPhase.Confirm, grant.Code);
        var local = _decision.Task.WaitAsync(ct);
        var remote = Read<bool>(tls, ct);
        if (await Task.WhenAny(local, remote) == remote && !await remote) throw new AuthenticationException();
        var accepted = await local;
        _decision = null;
        _status = new(PeerPhase.Waiting);
        await Write(tls, accepted, ct);
        if (!accepted)
        {
            deadline.Cancel();
            try { await remote; } catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
            throw new AuthenticationException();
        }
        if (!await remote) throw new AuthenticationException();

        var trust = new DeviceStore.Trust(new(grant.Id, grant.Id.ToString("N")[..8], address.ToString(), host), pin, grant.Token);
        ct.ThrowIfCancellationRequested();
        store.Add(trust);
        _trust = trust;
    }

    private Task Exchange(SslStream tls, TcpClient tcp, bool host, CancellationToken token) =>
        RunDirectExchangeAsync(tls, tcp, host, port, latest, link =>
        {
            Interlocked.Exchange(ref _lastPulse, Environment.TickCount64);
            _status = new(PeerPhase.Connected, Link: link);
        }, token);

    internal static async Task AuthenticateKnownAsync(SslStream tls, bool host, Guid expectedId, string expectedToken, CancellationToken token)
    {
        if (host)
        {
            var request = await Read<Hello>(tls, token);
            if (request.Id != expectedId || !Match(expectedToken, request.Token))
                throw new AuthenticationException();
            await Write(tls, true, token);
        }
        else
        {
            await Write(tls, new Hello(expectedId, expectedToken), token);
            if (!await Read<bool>(tls, token)) throw new AuthenticationException();
        }
    }

    internal static async Task RunDirectExchangeAsync(
        SslStream tls,
        TcpClient tcp,
        bool host,
        int hostUdpPort,
        Func<Reading?> latest,
        Action<Link> onLink,
        CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        lifetime.CancelAfter(7000);
        var ct = lifetime.Token;
        var local = ((IPEndPoint)tcp.Client.LocalEndPoint!).Address;
        var remote = ((IPEndPoint)tcp.Client.RemoteEndPoint!).Address;
        var keys = host ? new ChannelKeys(RandomNumberGenerator.GetBytes(64), hostUdpPort) : await Read<ChannelKeys>(tls, ct);
        if (keys.Keys?.Length != 64 || keys.Port is < 1024 or > 65535 || (!host && keys.Port != hostUdpPort && hostUdpPort != 0))
            throw new InvalidDataException();
        var remoteUdpPort = host ? 0 : keys.Port;
        using var udp = new DatagramProbe(new(local, host ? hostUdpPort : 0), new(remote, remoteUdpPort), keys.Keys, host);
        if (host)
        {
            await Write(tls, keys, ct);
            var peerPort = await Read<int>(tls, ct);
            if (peerPort is < 1024 or > 65535) throw new InvalidDataException();
            udp.SetPort(peerPort);
        }
        else await Write(tls, udp.Port, ct);
        var receiver = udp.ReceiveAsync(ct);
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            long announced = 0;
            do
            {
                if (receiver.IsCompleted) await receiver;
                lifetime.CancelAfter(6000);
                await udp.SendAsync(ct);
                var info = udp.Snapshot(announced);
                var start = Environment.TickCount64;
                var now = DateTimeOffset.UtcNow;
                await Write(tls, new Pulse(info.Sent, info.Received, latest(), now), ct);
                var peer = await Read<Pulse>(tls, ct);
                if (peer.Reading is { Valid: false } || peer.Received is { Valid: false } or { Sent: > 30 } ||
                    peer.Received?.Sent > info.Sent) throw new InvalidDataException();
                announced = peer.Sent;
                var elapsed = Environment.TickCount64 - start;
                var aligned = elapsed < 500 && (peer.Time - now).Duration().TotalMilliseconds < 500;
                var reading = peer.Reading != null && (peer.Time - peer.Reading.At).Duration().TotalSeconds <= 3 ? peer.Reading : null;
                onLink(new(reading, info.Rtt, peer.Received, info.Received, aligned, LinkMode.Direct));
            } while (await timer.WaitForNextTickAsync(ct));
        }
        finally
        {
            lifetime.Cancel();
            try { await receiver; } catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }
    }

    private static async Task Write<T>(SslStream tls, T item, CancellationToken token)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(item);
        var buffer = new byte[4 + data.Length];
        BinaryPrimitives.WriteInt32BigEndian(buffer, data.Length);
        data.CopyTo(buffer, 4);
        await tls.WriteAsync(buffer, token);
    }

    private static async Task<T> Read<T>(SslStream tls, CancellationToken token)
    {
        var header = new byte[4];
        await tls.ReadExactlyAsync(header, token);
        var size = BinaryPrimitives.ReadInt32BigEndian(header);
        if (size is < 1 or > 4096) throw new InvalidDataException();
        var payload = new byte[size];
        await tls.ReadExactlyAsync(payload, token);
        return JsonSerializer.Deserialize<T>(payload) ?? throw new InvalidDataException();
    }
}
