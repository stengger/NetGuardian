using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using NetGuardian.Core.PeerDiagnostics;

namespace NetGuardian.App.Presentation;

// 热路径只读固定大小值，不分配地址对象。IPv4 映射地址和原地址按同一键比较。
internal readonly record struct TrafficAddress(UInt128 Bits, int Width)
{
    public bool Loopback => Width == 32 ? (Bits >> 24) == 127 : Bits == 1;
    public bool Unicast => Bits != 0 && (Width == 32 ? (Bits >> 28) < 14 : (Bits >> 120) != 255);
    public static TrafficAddress From(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return bytes.Length == 4 ? new(BinaryPrimitives.ReadUInt32BigEndian(bytes),32)
            : V6(BinaryPrimitives.ReadUInt128BigEndian(bytes));
    }
    private static TrafficAddress V6(UInt128 value) => value >> 32 == 0xffff
        ? new((uint)value,32) : new(value,128);
    public static TrafficAddress Read(nint data, int width)
    {
        if (width == 4) return new(BinaryPrimitives.ReverseEndianness((uint)Marshal.ReadInt32(data)),32);
        var hi = BinaryPrimitives.ReverseEndianness((ulong)Marshal.ReadInt64(data));
        var lo = BinaryPrimitives.ReverseEndianness((ulong)Marshal.ReadInt64(data,8));
        return V6(((UInt128)hi << 64) | lo);
    }
}

internal sealed record TrafficBinding(IPAddress Address,int Prefix,TrafficInterface Interface);
internal sealed record ProxyConnection(int Pid, IPAddress Local, int LocalPort, IPAddress Remote, int RemotePort);

internal sealed class TrafficMap
{
    private readonly Dictionary<TrafficAddress,TrafficBinding?> _bindings = [];
    private readonly HashSet<(int,TrafficAddress,int,TrafficAddress,int)> _proxy = [];
    private readonly bool _tunnel;
    public DateTimeOffset At { get; }

    public TrafficMap(DateTimeOffset at, IEnumerable<TrafficBinding> bindings, IEnumerable<ProxyConnection> connections)
    {
        At = at;
        foreach (var binding in bindings)
        {
            var address = TrafficAddress.From(binding.Address);
            if (!_bindings.TryAdd(address,binding)) _bindings[address] = null;
            if (binding.Interface is TrafficInterface.VirtualOrTunnel or TrafficInterface.Unknown) _tunnel = true;
        }
        foreach (var flow in connections)
            _proxy.Add((flow.Pid,TrafficAddress.From(flow.Local),flow.LocalPort,
                TrafficAddress.From(flow.Remote),flow.RemotePort));
    }

    public static TrafficPath Resolve(TrafficMap? map, DateTimeOffset at, int pid, bool tcp,
        TrafficAddress local, int localPort, TrafficAddress remote, int remotePort)
    {
        if (local.Width != remote.Width || !local.Unicast || !remote.Unicast) return default;
        bool fresh = map != null && at >= map.At && at - map.At < TimeSpan.FromMilliseconds(1500);
        bool loop = local.Loopback && remote.Loopback;
        if (loop)
        {
            bool proxy = tcp && fresh && pid > 0 && localPort > 0 && remotePort > 0 &&
                map!._proxy.Contains((pid,local,localPort,remote,remotePort));
            return new(TrafficScope.Loopback,Proxy:proxy);
        }
        if (!fresh || remote.Loopback || local.Loopback || !map!._bindings.TryGetValue(local,out var binding))
            return default;
        if (map._bindings.ContainsKey(remote)) return new(TrafficScope.SameHost);
        if (binding == null || binding.Prefix <= 0 || binding.Prefix > local.Width) return default;
        bool onLink = ((local.Bits ^ remote.Bits) >> (local.Width - binding.Prefix)) == 0;
        return new(TrafficScopeRules.Classify(false,false,onLink,map._tunnel),binding.Interface);
    }
}
