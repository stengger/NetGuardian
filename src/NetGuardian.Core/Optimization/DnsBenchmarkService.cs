using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace NetGuardian.Core.Optimization;

public sealed record DnsServerBenchmark(string Address, string Name, bool IsCurrent, int Sent, int Received,
    double PacketLossPercent, double? AvgMs, double? MinMs, double? MaxMs);

public sealed record DnsBenchmarkResult(DateTimeOffset SampledAt, string QueryName,
    IReadOnlyList<DnsServerBenchmark> Servers, DnsServerBenchmark? RecommendedServer)
{
    public DnsServerBenchmark? CurrentPrimary => Servers.FirstOrDefault(server => server.IsCurrent);
}

public interface IDnsBenchmarkService
{
    Task<DnsBenchmarkResult> BenchmarkAsync(IReadOnlyList<IPAddress>? currentServers = null, string? adapterName = null,
        string queryName = "example.com", int timeoutMs = 1000, CancellationToken cancellationToken = default);
}

public sealed class DnsBenchmarkService : IDnsBenchmarkService
{
    private const int QueryCount = 3;
    private const int HeaderSize = 12;
    private static readonly (IPAddress Address, string Name)[] PublicServers =
    [
        (IPAddress.Parse("223.5.5.5"), "阿里 DNS / Alibaba DNS"),
        (IPAddress.Parse("119.29.29.29"), "腾讯 DNSPod / Tencent DNSPod"),
        (IPAddress.Parse("114.114.114.114"), "114DNS"),
        (IPAddress.Parse("1.1.1.1"), "Cloudflare"),
        (IPAddress.Parse("8.8.8.8"), "Google")
    ];

    private readonly Func<IPAddress, string, int, CancellationToken, Task<double?>> _probe;

    public DnsBenchmarkService(Func<IPAddress, string, int, CancellationToken, Task<double?>>? probe = null)
    {
        _probe = probe ?? QueryAsync;
    }

    public async Task<DnsBenchmarkResult> BenchmarkAsync(IReadOnlyList<IPAddress>? currentServers = null, string? adapterName = null,
        string queryName = "example.com", int timeoutMs = 1000, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timeoutMs);
        _ = BuildQuery(queryName, 0);

        var sampledAt = DateTimeOffset.UtcNow;
        var current = (currentServers ?? GetAdapterDns(adapterName)).Distinct().ToArray();
        var targets = current.Select((address, index) => (Address: address, Name: index == 0 ? "当前主 DNS / Current primary DNS"
            : "当前备用 DNS / Current secondary DNS", IsCurrent: true))
            .Concat(PublicServers.Where(server => !current.Contains(server.Address))
                .Select(server => (Address: server.Address, Name: server.Name, IsCurrent: false)));

        var results = await Task.WhenAll(targets.Select(server =>
            BenchmarkServerAsync(server.Address, server.Name, server.IsCurrent, queryName, timeoutMs, cancellationToken))).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var primary = results.FirstOrDefault(server => server.IsCurrent);
        var alternative = results.Where(server => !server.IsCurrent && server.PacketLossPercent == 0).MinBy(server => server.AvgMs);
        var recommended = primary is not null && alternative?.AvgMs is double newAverage &&
            (primary.PacketLossPercent > 0 || primary.AvgMs is double oldAverage &&
                oldAverage - newAverage >= 15 && newAverage <= oldAverage * 0.75) ? alternative : null;

        return new(sampledAt, queryName, results, recommended);
    }

    private async Task<DnsServerBenchmark> BenchmarkServerAsync(IPAddress address, string name, bool isCurrent,
        string queryName, int timeoutMs, CancellationToken cancellationToken)
    {
        var replies = new List<double>(QueryCount);
        for (var index = 0; index < QueryCount; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(timeoutMs);
            try
            {
                var value = await _probe(address, queryName, timeoutMs, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
                if (value is >= 0 && double.IsFinite(value.Value)) replies.Add(value.Value);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested) { }
            catch (Exception exception) when (exception is SocketException or TimeoutException) { }
        }

        return new(address.ToString(), name, isCurrent, QueryCount, replies.Count, (QueryCount - replies.Count) * 100d / QueryCount,
            replies.Count == 0 ? null : replies.Average(), replies.Count == 0 ? null : replies.Min(), replies.Count == 0 ? null : replies.Max());
    }

    private static IPAddress[] GetAdapterDns(string? adapterName)
    {
        var active = NetworkInterface.GetAllNetworkInterfaces().Where(adapter => adapter.OperationalStatus == OperationalStatus.Up);
        if (!string.IsNullOrWhiteSpace(adapterName))
            return active.FirstOrDefault(adapter => string.Equals(adapter.Name, adapterName, StringComparison.OrdinalIgnoreCase))
                ?.GetIPProperties().DnsAddresses.ToArray() ?? [];

        var routed = active.Where(adapter => adapter.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .Select(adapter => (Adapter: adapter, Properties: adapter.GetIPProperties()))
            .Where(item => item.Properties.GatewayAddresses.Any(gateway =>
                !gateway.Address.Equals(IPAddress.Any) && !gateway.Address.Equals(IPAddress.IPv6Any))).ToArray();
        var wifi = routed.Where(item => item.Adapter.NetworkInterfaceType == NetworkInterfaceType.Wireless80211).ToArray();
        if (wifi.Length == 1) return wifi[0].Properties.DnsAddresses.ToArray();
        return routed.Length == 1 ? routed[0].Properties.DnsAddresses.ToArray() : [];
    }

    private static async Task<double?> QueryAsync(IPAddress address, string queryName, int timeoutMs, CancellationToken cancellationToken)
    {
        using var client = new UdpClient(address.AddressFamily);
        client.Connect(address, 53);
        var request = BuildQuery(queryName, (ushort)RandomNumberGenerator.GetInt32(ushort.MaxValue + 1));
        var start = Stopwatch.GetTimestamp();
        await client.SendAsync(request.AsMemory(), cancellationToken).ConfigureAwait(false);
        while (true)
        {
            var response = await client.ReceiveAsync(cancellationToken).ConfigureAwait(false);
            var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (IsValidResponse(response.Buffer, request)) return elapsed;
        }
    }

    internal static byte[] BuildQuery(string domain, ushort id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(domain);
        var name = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(domain);
        if (name.EndsWith('.')) name = name[..^1];
        var labels = name.Split('.');
        if (name.Length > 253 || labels.Any(label => label.Length is < 1 or > 63))
            throw new ArgumentException("DNS 查询域名无效。", nameof(domain));

        byte[] header = [(byte)(id >> 8), (byte)id, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0];
        var query = new List<byte>(HeaderSize + name.Length + 6);
        query.AddRange(header);
        foreach (var label in labels)
        {
            query.Add((byte)label.Length);
            query.AddRange(Encoding.ASCII.GetBytes(label));
        }

        query.AddRange([0, 0, 1, 0, 1]);
        return query.ToArray();
    }

    internal static bool IsValidResponse(ReadOnlySpan<byte> response, ReadOnlySpan<byte> request)
    {
        if (request.Length < HeaderSize || response.Length < HeaderSize || Read16(response, 0) != Read16(request, 0) ||
            // 要求收到标准查询的完整成功响应。
            (Read16(response, 2) & 0xFA0F) != 0x8000 || Read16(response, 4) != 1) return false;

        var questionStart = HeaderSize;
        var offset = HeaderSize;
        if (!TryReadName(request, ref questionStart, out var expectedName) ||
            !TryReadName(response, ref offset, out var questionName) ||
            !string.Equals(expectedName, questionName, StringComparison.OrdinalIgnoreCase) ||
            response.Length - offset < 4 || Read16(response, offset) != 1 || Read16(response, offset + 2) != 1)
            return false;
        offset += 4;

        var answers = Read16(response, 6);
        var records = answers + Read16(response, 8) + Read16(response, 10);
        var addresses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < records; index++)
        {
            if (!TryReadName(response, ref offset, out var owner) || response.Length - offset < 10) return false;
            var type = Read16(response, offset);
            var dnsClass = Read16(response, offset + 2);
            var length = Read16(response, offset + 8);
            offset += 10;
            if (length > response.Length - offset) return false;

            if (index < answers && dnsClass == 1)
            {
                if (type == 1)
                {
                    if (length != 4) return false;
                    addresses.Add(owner);
                }
                else if (type == 5)
                {
                    var cnameOffset = offset;
                    if (!TryReadName(response, ref cnameOffset, out var canonical) || cnameOffset != offset + length)
                        return false;
                    aliases.TryAdd(owner, canonical);
                }
            }

            offset += length;
        }

        for (var hop = 0; hop <= aliases.Count; hop++)
        {
            if (addresses.Contains(questionName)) return true;
            if (!aliases.TryGetValue(questionName, out var canonical)) return false;
            questionName = canonical;
        }

        return false;
    }

    private static bool TryReadName(ReadOnlySpan<byte> packet, ref int offset, out string name)
    {
        name = string.Empty;
        var builder = new StringBuilder();
        var position = offset;
        var jumped = false;
        var previousPointer = position;
        for (var octets = 1; octets <= 255 && position < packet.Length;)
        {
            var length = packet[position++];
            if (length == 0)
            {
                if (!jumped) offset = position;
                name = builder.ToString();
                return true;
            }

            if ((length & 0xC0) == 0xC0)
            {
                if (position >= packet.Length) return false;
                var pointer = ((length & 0x3F) << 8) | packet[position++];
                if (pointer < HeaderSize || pointer >= position - 2 || pointer >= previousPointer) return false;
                if (!jumped) offset = position;
                jumped = true;
                previousPointer = pointer;
                position = pointer;
                continue;
            }

            if (length > 63 || length > packet.Length - position) return false;
            octets += length + 1;
            if (octets > 255) return false;
            if (builder.Length > 0) builder.Append('.');
            foreach (var value in packet.Slice(position, length))
            {
                // 转义标签中的点以保留边界，避免把单个带点标签当成多个标签。
                if (value is (byte)'.' or (byte)'\\') builder.Append('\\');
                builder.Append((char)value);
            }
            position += length;
        }

        return false;
    }

    private static ushort Read16(ReadOnlySpan<byte> packet, int offset) => BinaryPrimitives.ReadUInt16BigEndian(packet[offset..]);
}
