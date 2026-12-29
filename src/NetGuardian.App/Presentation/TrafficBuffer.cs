using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using NetGuardian.Core.PeerDiagnostics;

namespace NetGuardian.App.Presentation;

internal sealed record TrafficOwner(AppInstance Instance, string? Name)
{
    // 两次查询使用同一个进程句柄，避免在读取名字时混入已复用同一 PID 的实例。
    public static TrafficOwner? Find(int pid)
    {
        if (pid <= 0) return null;
        using var handle = OpenProcess(0x1000, false, pid);
        if (handle.IsInvalid || !GetProcessTimes(handle, out var created, out _, out _, out _)) return null;
        var instance = new AppInstance(pid, DateTime.FromFileTimeUtc(created).Ticks);
        var path = new char[1024];
        int size = path.Length;
        var name = QueryFullProcessImageNameW(handle, 0, path, ref size) ?
            Path.GetFileNameWithoutExtension(path.AsSpan(0, size)).ToString() : null;
        return new(instance, name is { Length: > 0 and <= 256 } ? name : null);
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int id);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool GetProcessTimes(SafeProcessHandle handle, out long creation, out long exit,
        out long kernel, out long user);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle handle, uint flags,
        [Out] char[] name, ref int length);
}

// 回调只累加固定数量的数值。单一后台消费者在锁外核对进程实例，按 UTC 整秒结算。
// ETW 按缓冲区交付，留出三秒等待乱序事件。超过窗口的事件使这轮结果失效。
internal sealed class TrafficBuffer
{
    internal const int CapacitySeconds = 8;
    private sealed class Bytes
    {
        public long TcpUp, TcpDown, UdpUp, UdpDown;
    }
    private sealed class ProcessBucket
    {
        public long First = long.MaxValue;
        public readonly Dictionary<TrafficPath,Bytes> Paths = [];
    }

    private readonly object _gate = new();
    private readonly Dictionary<long, Dictionary<int,ProcessBucket>> _seconds = [];
    private readonly Dictionary<long,PhysicalTraffic> _physical = [];

    internal void RecordPhysical(PhysicalTraffic window)
    {
        long second = (window.From.UtcTicks + (window.Until.UtcTicks - window.From.UtcTicks) / 2)
            / TimeSpan.TicksPerSecond;
        lock (_gate)
            if (second >= _next && second < _until && second - _next < CapacitySeconds)
                _physical.TryAdd(second,window);
    }
    private readonly Func<int, TrafficOwner?> _lookup;
    private readonly AppTrafficCapture _capture;
    private readonly long _first, _until;
    private long _next;
    private volatile bool _lost;
    public bool Lost => _lost;
    public Dictionary<int, string> Names { get; } = [];

    public TrafficBuffer(DateTimeOffset start, int seconds, Func<int, TrafficOwner?> lookup)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(seconds, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(seconds, 3600);
        _lookup = lookup;
        _first = _next = (start.UtcTicks + TimeSpan.TicksPerSecond - 1) / TimeSpan.TicksPerSecond;
        _until = start.AddSeconds(seconds).UtcTicks / TimeSpan.TicksPerSecond;
        _capture = new(new DateTimeOffset(_first * TimeSpan.TicksPerSecond, TimeSpan.Zero), seconds);
    }

    internal void Receive(NetworkSendReceive item)
    {
        if (_lost || item.Bytes == 0) return;
        var second = item.At.UtcTicks / TimeSpan.TicksPerSecond;
        if (second < _first || second >= _until) return;
        lock (_gate)
        {
            if (second < _next || second - _next >= CapacitySeconds) { _lost = true; return; }
            if (!_seconds.TryGetValue(second, out var bucket)) _seconds.Add(second, bucket = []);
            if (!bucket.TryGetValue(item.Pid, out var process))
            {
                if (bucket.Count >= 256) { _lost = true; return; }
                bucket.Add(item.Pid, process = new());
            }
            process.First = Math.Min(process.First, item.At.UtcTicks);
            if (!process.Paths.TryGetValue(item.Path, out var bytes))
                process.Paths.Add(item.Path, bytes = new());
            checked
            {
                switch (item.Id)
                {
                    case 10 or 26: bytes.TcpUp += item.Bytes; break;
                    case 11 or 27: bytes.TcpDown += item.Bytes; break;
                    case 42 or 58: bytes.UdpUp += item.Bytes; break;
                    case 43 or 59: bytes.UdpDown += item.Bytes; break;
                    default: _lost = true; break;
                }
            }
        }
    }

    internal AppTrafficSecond[] Advance(DateTimeOffset through, bool final = false)
    {
        var end = Math.Min(_until, through.UtcTicks / TimeSpan.TicksPerSecond - (final ? 0 : 3));
        var result = new List<AppTrafficSecond>();
        while (!_lost && _next < end)
        {
            var at = new DateTimeOffset(_next * TimeSpan.TicksPerSecond, TimeSpan.Zero);
            Dictionary<int, ProcessBucket>? bucket;
            PhysicalTraffic? physical;
            lock (_gate)
            {
                _physical.Remove(_next,out physical);
                _seconds.Remove(_next++, out bucket);
            }
            var parts = new List<TrafficPart>();
            if (bucket != null)
            {
                foreach (var (pid, amount) in bucket)
                {
                    var owner = pid > 0 ? _lookup(pid) : null;
                    AppInstance? app = owner?.Instance is { } key && key.Pid == pid &&
                        key.CreatedUtcTicks > 0 && key.CreatedUtcTicks <= amount.First ? key : null;
                    // 同一秒里无法拆开的旧 PID 事件整组归入未知。无接口依据，不与出口网卡相减。
                    void Count(int id, long n)
                    {
                        if (n > 0) _capture.Add(id, 0, app, null, n);
                    }
                    foreach (var (path, bytes) in amount.Paths)
                    {
                        Count(10, bytes.TcpUp);
                        Count(11, bytes.TcpDown);
                        Count(42, bytes.UdpUp);
                        Count(43, bytes.UdpDown);
                        var numberForPath = app is { } identity ? _capture.Number(identity) : 0;
                        parts.Add(new(app == null ? path with { Proxy = false } : path,
                            new(numberForPath,0,bytes.TcpUp,bytes.TcpDown,bytes.UdpUp,bytes.UdpDown)));
                    }
                    if (app is { } instance && owner?.Name is { Length: > 0 } name &&
                        _capture.Number(instance) is > 0 and var number) Names.TryAdd(number, name);
                }
            }
            var row = _capture.FinishSecond(at);
            if (row.Quality != TrafficQuality.Measured) _lost = true;
            // 未归属进程可以有多项，合并相同路径。罕见的超限只舍弃分类，保留合法原计数。
            var combined = parts.GroupBy(p => (p.Path,p.Bytes.App),p => p.Bytes)
                .Select(g => new TrafficPart(g.Key.Path,TrafficScopeRules.Sum(g.Key.App,g))).ToArray();
            result.Add(row with { Parts = combined.Length <= TrafficScopeRules.MaxParts ? combined : null,
                Physical = physical });
        }
        return _lost ? [] : result.ToArray();
    }
}
