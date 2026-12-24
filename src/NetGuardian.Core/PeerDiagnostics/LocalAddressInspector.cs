using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using NetGuardian.Core.Network;

namespace NetGuardian.Core.PeerDiagnostics;

/// <summary>本机可用于双端直连的 IPv4 候选信息（含网卡名、类型、子网前缀与默认出口标识）。</summary>
public sealed record LocalAddressChoice(
    string Ip,
    string AdapterName,
    string KindZh,
    string KindEn,
    int PrefixLength,
    bool IsDefaultRoute,
    bool HasGateway,
    bool IsVirtual)
{
    public string FormatLabel(bool english)
    {
        var kind = english ? KindEn : KindZh;
        var exitTag = IsDefaultRoute ? (english ? " · Active exit" : " · 当前出口") : "";
        var prefix = PrefixLength is > 0 and <= 32 ? $"/{PrefixLength}" : "";
        return $"{Ip}  ·  {AdapterName} ({kind}{prefix}{exitTag})";
    }
}

/// <summary>枚举与排序本机 IPv4 候选地址，并按本机实际子网掩码优先排列对端直连候选。</summary>
public static class LocalAddressInspector
{
    private static readonly string[] VirtualKeywords =
    [
        "vethernet", "hyper-v", "wsl", "vmware", "virtualbox", "vbox", "loopback",
        "tailscale", "zerotier", "wireguard", "wintun", "openvpn", "tap-", "tun", "clash",
        "meta", "sing-box", "mihomo", "radmin", "hamachi", "nordlynx", "cscotun", "anyconnect",
        "virtual", "pseudo"
    ];

    public static LocalAddressChoice[] Inspect()
    {
        try
        {
            var defaultIdx = NetworkEnvironmentInspector.GetDefaultIpv4RouteInterfaceIndex();
            var list = new List<LocalAddressChoice>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;
                IPInterfaceProperties props;
                try { props = nic.GetIPProperties(); }
                catch { continue; }

                var isDefault = false;
                if (defaultIdx.HasValue && nic.Supports(NetworkInterfaceComponent.IPv4))
                {
                    try
                    {
                        var v4 = props.GetIPv4Properties();
                        isDefault = v4 != null && v4.Index == defaultIdx.Value;
                    }
                    catch { }
                }

                var hasGateway = props.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.Any.Equals(g.Address));
                var isVirtual = IsVirtualAdapter(nic);
                var (kindZh, kindEn) = DescribeKind(nic, isVirtual);

                foreach (var unicast in props.UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var ip = unicast.Address;
                    var bytes = ip.GetAddressBytes();
                    if (bytes[0] is 0 or 127 or >= 224) continue;
                    var ipText = ip.ToString();
                    if (!seen.Add(ipText)) continue;
                    list.Add(new(ipText, nic.Name, kindZh, kindEn, unicast.PrefixLength, isDefault, hasGateway, isVirtual));
                }
            }

            // 若存在非 169.254 链路本地地址，则优先排除链路本地地址。
            var nonLinkLocal = list.Where(c => !IPAddress.TryParse(c.Ip, out var ip) || !CoordinatorProtocol.IsLinkLocal(ip)).ToList();
            var effective = nonLinkLocal.Count > 0 ? nonLinkLocal : list;

            return effective
                .OrderByDescending(c => c.IsDefaultRoute && !c.IsVirtual)
                .ThenByDescending(c => !c.IsVirtual && c.HasGateway)
                .ThenByDescending(c => c.IsDefaultRoute)
                .ThenByDescending(c => c.HasGateway)
                .ThenBy(c => c.IsVirtual)
                .ThenBy(c => c.AdapterName, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch
        {
            return [];
        }
    }

    /// <summary>从带网卡说明的选项文本或手填地址中提取首段 IPv4 文本。</summary>
    public static string ExtractAddress(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var trimmed = raw.Trim();
        var sep = trimmed.IndexOf(' ');
        return sep > 0 ? trimmed[..sep].Trim() : trimmed;
    }

    /// <summary>结合本机实际接口子网掩码，优先排列与本机同子网的对端候选与上次成功端点。</summary>
    public static IPEndPoint[] SortCandidates(
        IReadOnlyList<IPEndPoint> candidates,
        IPEndPoint? lastSucceeded = null,
        IReadOnlyList<(IPAddress Address, int PrefixLength)>? localSubnets = null)
    {
        if (candidates.Count <= 1) return candidates.ToArray();
        var subnets = localSubnets ?? ReadLocalIpv4Subnets();
        return candidates
            .Select((ep, idx) => (
                Endpoint: ep,
                Index: idx,
                SameSubnet: IsInAnySubnet(ep.Address, subnets),
                IsLastSucceeded: lastSucceeded != null && ep.Equals(lastSucceeded),
                IsPrivate: IsPrivateIpv4(ep.Address)))
            .OrderByDescending(x => x.SameSubnet)
            .ThenByDescending(x => x.IsLastSucceeded)
            .ThenByDescending(x => x.IsPrivate)
            .ThenBy(x => x.Index)
            .Select(x => x.Endpoint)
            .ToArray();
    }

    internal static bool IsVirtualAdapter(NetworkInterface nic)
    {
        if (nic.NetworkInterfaceType is NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp)
            return true;
        var combined = $"{nic.Name} {nic.Description}";
        return VirtualKeywords.Any(k => combined.Contains(k, StringComparison.OrdinalIgnoreCase));
    }

    internal static (string Zh, string En) DescribeKind(NetworkInterface nic, bool isVirtual)
    {
        if (nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel || isVirtual)
            return ("虚拟/VPN", "Virtual/VPN");
        if (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
            return ("Wi-Fi", "Wi-Fi");
        if (nic.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT)
            return ("以太网", "Ethernet");
        return ("其他", "Other");
    }

    internal static bool IsInAnySubnet(IPAddress candidate, IReadOnlyList<(IPAddress Address, int PrefixLength)> subnets)
    {
        if (candidate.AddressFamily != AddressFamily.InterNetwork || subnets.Count == 0) return false;
        var candValue = ToUInt32(candidate);
        foreach (var (addr, prefix) in subnets)
        {
            if (addr.AddressFamily != AddressFamily.InterNetwork || prefix is <= 0 or > 32) continue;
            var mask = prefix == 32 ? uint.MaxValue : unchecked(uint.MaxValue << (32 - prefix));
            if ((candValue & mask) == (ToUInt32(addr) & mask))
                return true;
        }
        return false;
    }

    private static (IPAddress Address, int PrefixLength)[] ReadLocalIpv4Subnets()
    {
        try
        {
            var result = new List<(IPAddress, int)>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;
                try
                {
                    foreach (var u in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (u.Address.AddressFamily == AddressFamily.InterNetwork && u.PrefixLength is > 0 and <= 32)
                            result.Add((u.Address, u.PrefixLength));
                    }
                }
                catch { }
            }
            return result.ToArray();
        }
        catch { return []; }
    }

    private static uint ToUInt32(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
    }

    private static bool IsPrivateIpv4(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        return b[0] == 10
            || (b[0] == 172 && b[1] is >= 16 and <= 31)
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 100 && b[1] is >= 64 and <= 127);
    }
}
