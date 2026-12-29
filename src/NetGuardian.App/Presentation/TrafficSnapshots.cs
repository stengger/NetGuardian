using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using NetGuardian.Core.Network;
using NetGuardian.Core.PeerDiagnostics;

namespace NetGuardian.App.Presentation;

// 限时跟踪独享的本地快照。任何一项缺失只降低分类覆盖，不影响 ETW 字节核算。
internal static class TrafficSnapshots
{
    internal sealed record Adapter(string Key, long Sent, long Received);
    internal sealed record Snapshot(TrafficMap Map, Adapter[] Adapters);
    internal sealed record TcpRow(int State,int Pid,IPAddress Local,int Port,IPAddress Remote,int PeerPort);

    internal static PhysicalTraffic? Between(Snapshot? previous,Snapshot current)
    {
        if (previous == null || current.Adapters.Length is 0 or > 64 ||
            current.Adapters.Length != previous.Adapters.Length || current.Map.At <= previous.Map.At ||
            current.Map.At - previous.Map.At > TimeSpan.FromSeconds(3)) return null;
        long sent = 0, received = 0;
        for (int i=0; i<current.Adapters.Length; i++)
        {
            var a = previous.Adapters[i];
            var b = current.Adapters[i];
            if (a.Key != b.Key || a.Sent < 0 || a.Received < 0 || b.Sent < a.Sent || b.Received < a.Received ||
                b.Sent - a.Sent > (1L << 40) - sent || b.Received - a.Received > (1L << 40) - received) return null;
            sent += b.Sent - a.Sent;
            received += b.Received - a.Received;
        }
        return new(previous.Map.At,current.Map.At,sent,received,current.Adapters.Length);
    }

    internal static async Task ObserveAsync(NetworkEventTrace trace, TrafficBuffer buffer,
        CancellationToken stop, Func<CancellationToken,Snapshot>? read = null)
    {
        Snapshot? previous = null;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var started = Stopwatch.GetTimestamp();
                Snapshot? next = null;
                try
                {
                    var observed = (read ?? Read)(stop);
                    if (Stopwatch.GetElapsedTime(started).TotalMilliseconds <= 250) next = observed;
                }
                catch (Exception ex) when (Unavailable(ex)) { }
                stop.ThrowIfCancellationRequested();
                trace.Maps = new(next?.Map, next == null ? null : previous?.Map);
                if (next != null && Between(previous,next) is { } delta) buffer.RecordPhysical(delta);
                previous = next;
                await Task.Delay(1000,stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { trace.Maps = null; }
    }

    private static bool Unavailable(Exception e) => e is Win32Exception or InvalidOperationException or
        UnauthorizedAccessException or NotSupportedException or IOException or System.Security.SecurityException
        or EntryPointNotFoundException or DllNotFoundException or ArgumentException or InvalidDataException;

    private static Snapshot Read(CancellationToken token)
    {
        var bindings = new List<TrafficBinding>();
        var totals = new List<Adapter>();
        var adapters = NetworkInterface.GetAllNetworkInterfaces();
        if (adapters.Length > 64) throw new InvalidDataException();
        foreach (var nic in adapters)
        {
            token.ThrowIfCancellationRequested();
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            var props = nic.GetIPProperties();
            var kind = Kind(nic,props);
            foreach (var a in props.UnicastAddresses)
            {
                if (bindings.Count >= 256) throw new InvalidDataException();
                bindings.Add(new(a.Address,a.PrefixLength,kind));
            }
            if (kind == TrafficInterface.Physical)
            {
                var stats = nic.GetIPStatistics();
                totals.Add(new(nic.Id,stats.BytesSent,stats.BytesReceived));
            }
        }
        var at = DateTimeOffset.UtcNow;
        ProxyConnection[] proxy = [];
        try { proxy = Connections(token); }
        catch (Exception ex) when (Unavailable(ex)) { }
        return new(new(at,bindings,proxy),totals.OrderBy(a => a.Key,StringComparer.Ordinal).ToArray());
    }

    // Windows SDK netioapi.h 的 MIB_IF_ROW2。仅查询已匹配的接口，拒绝虚拟以太网冒充硬件。
    [StructLayout(LayoutKind.Explicit, Size = 1352)]
    private struct InterfaceRow
    {
        [FieldOffset(8)] public uint Index;
        [FieldOffset(12)] public Guid Id;
        [FieldOffset(1152)] public byte Flags;
        [FieldOffset(1156)] public int Status;
    }
    [DllImport("iphlpapi.dll")]
    private static extern uint GetIfEntry2(ref InterfaceRow row);

    private static TrafficInterface Kind(NetworkInterface nic, IPInterfaceProperties props)
    {
        if (nic.NetworkInterfaceType is NetworkInterfaceType.Ppp or NetworkInterfaceType.Tunnel)
            return TrafficInterface.VirtualOrTunnel;
        int index = nic.Supports(NetworkInterfaceComponent.IPv4)
            ? props.GetIPv4Properties().Index : props.GetIPv6Properties().Index;
        var row = new InterfaceRow { Index = (uint)index };
        if (!Guid.TryParse(nic.Id,out var id) || index <= 0 || GetIfEntry2(ref row) != 0 ||
            row.Id != id || row.Status != 1) return TrafficInterface.Unknown;
        return (row.Flags & 3) switch
        {
            1 => TrafficInterface.Physical,
            0 => TrafficInterface.VirtualOrTunnel,
            _ => TrafficInterface.Other
        };
    }

    // 只认明确的本机代理设置、唯一监听者和双向四元组。没有做任何主动代理请求。
    internal static ProxyConnection[] Match(IEnumerable<TcpRow> rows,IPAddress address,int port)
    {
        if (!IPAddress.IsLoopback(address) || port is < 1 or > 65535) return [];
        var table = rows.Take(4097).ToArray();
        if (table.Length > 4096) return [];
        var any = address.AddressFamily == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any;
        var owners = table.Where(r => r.State == 2 && r.Port == port &&
            (r.Local.Equals(address) || r.Local.Equals(any))).Select(r => r.Pid).Distinct().ToArray();
        if (owners.Length != 1 || owners[0] <= 0) return [];
        var accepted = table.Where(r => r.State == 5 && r.Pid == owners[0] &&
            r.Local.Equals(address) && r.Port == port).Select(r => (r.Remote,r.PeerPort)).ToHashSet();
        return table.Where(r => r.State == 5 && r.Pid > 0 && r.Pid != owners[0] &&
            r.Remote.Equals(address) && r.PeerPort == port && IPAddress.IsLoopback(r.Local) &&
            accepted.Contains((r.Local,r.Port))).Select(r =>
                new ProxyConnection(r.Pid,r.Local,r.Port,r.Remote,r.PeerPort)).Take(512).ToArray();
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable([Out] byte[]? table,ref int length,bool order,
        int family,int tableClass,uint reserved);

    private static ProxyConnection[] Connections(CancellationToken token)
    {
        using var settings = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings");
        if (settings?.GetValue("ProxyEnable") is not 1 ||
            ProxyAndVpnInspector.TryExtractLocalProxyEndpoint(settings.GetValue("ProxyServer") as string)
                is not { } endpoint || !IPAddress.TryParse(endpoint.Host,out var ip) || !IPAddress.IsLoopback(ip)) return [];
        bool v6 = ip.AddressFamily == AddressFamily.InterNetworkV6;
        int length = 0, size = v6 ? 56 : 24, family = (int)ip.AddressFamily;
        if (GetExtendedTcpTable(null,ref length,false,family,5,0) != 122 || length < 4 || length > 4 + 4096*size)
            return [];
        token.ThrowIfCancellationRequested();
        var buffer = new byte[length];
        if (GetExtendedTcpTable(buffer,ref length,false,family,5,0) != 0) return [];
        int count = BitConverter.ToInt32(buffer);
        if (count is < 0 or > 4096 || 4 + count * size > buffer.Length) return [];
        var rows = new List<TcpRow>();
        for (int i=0; i<count; i++)
        {
            token.ThrowIfCancellationRequested();
            var row = buffer.AsSpan(4 + i * size,size);
            int localPort = BinaryPrimitives.ReadUInt16BigEndian(row[(v6 ? 20 : 8)..]);
            int remotePort = BinaryPrimitives.ReadUInt16BigEndian(row[(v6 ? 44 : 16)..]);
            if (localPort != endpoint.Port && remotePort != endpoint.Port) continue;
            rows.Add(new(BitConverter.ToInt32(row[(v6 ? 48 : 0)..]),BitConverter.ToInt32(row[^4..]),
                new IPAddress(v6 ? row[..16] : row[4..8]),localPort,
                new IPAddress(v6 ? row[24..40] : row[12..16]),remotePort));
        }
        return Match(rows,ip,endpoint.Port);
    }
}
