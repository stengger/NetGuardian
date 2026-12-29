using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using NetGuardian.Core.PeerDiagnostics;
using NetGuardian.Core.Wifi;

namespace NetGuardian.App.Presentation;

internal sealed class PeerSampler(IWifiClient? wifi, int? processId)
{
    internal IPAddress FirstTarget { get; init; } = IPAddress.Parse("223.5.5.5");
    internal IPAddress SecondTarget { get; init; } = IPAddress.Parse("119.29.29.29");
    internal sealed record ExitCounter(string Key, long Down, long Up, IPAddress? Gateway, ExitKind Exit, string? Adapter);
    internal Func<ExitCounter?>? Counter { get; init; }
    internal Func<IPAddress, CancellationToken, Task<(IPStatus Status, int Rtt)>> Probe { get; init; } = SendAsync;
    internal Func<long> Milliseconds { get; init; } = () => (long)Stopwatch.GetElapsedTime(0).TotalMilliseconds;
    internal Func<int, CancellationToken, Task> Wait { get; init; } = Task.Delay;
    private long _origin;
    private long Now => Milliseconds() - _origin;
    private readonly NetworkTrafficSampler _traffic = new();
    private (ulong Idle, ulong Total)? _cpu;
    private string? _route;
    private int _routeNumber;
    private int? _signal;
    private long _lastWifi;
    private long _lastCounter;

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);

    private int? Cpu()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user)) return null;
        var previous = _cpu;
        var total = kernel + user;
        _cpu = (idle, total);
        if (previous is not { } old || total <= old.Total || idle < old.Idle) return null;
        return (int)Math.Clamp(100 - 100d * (idle - old.Idle) / (total - old.Total), 0, 100);
    }

    public Task RunAsync(Func<Reading, Task> publish, CancellationToken token) =>
        RunTimedAsync(sample => publish(sample.Reading), token);

    public async Task RunTimedAsync(Func<TimedSample, Task> publish, CancellationToken token)
    {
        _origin = Milliseconds();
        _traffic.Sample([], TimeSpan.Zero);
        _route = null;
        _cpu = null;
        using var app = OpenProcess();
        long due = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var start = Now;
            var delay = (int)Math.Clamp(start - due, 0, int.MaxValue);
            due = start + 1000;
            var reading = await MeasureAsync(start, delay, app, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            await publish(reading).ConfigureAwait(false);
            await Wait((int)Math.Max(0, due - Now), token).ConfigureAwait(false);
        }
    }

    private Process? OpenProcess()
    {
        if (!processId.HasValue) return null;
        Process? process = null;
        try
        {
            process = Process.GetProcessById(processId.Value);
            _ = process.Handle;
            return process;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception)
        {
            process?.Dispose();
            return null;
        }
    }

    [DllImport("user32.dll")]
    private static extern bool IsHungAppWindow(IntPtr window);

    private static AppState Observe(Process? app)
    {
        if (app == null) return AppState.Unknown;
        try
        {
            app.Refresh();
            if (app.HasExited) return app.ExitCode == 0 ? AppState.Exited : AppState.AbnormalExit;
            var window = app.MainWindowHandle;
            if (window == IntPtr.Zero) return AppState.Unknown;
            return IsHungAppWindow(window) ? AppState.Hung : AppState.Responsive;
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException) { return AppState.Unknown; }
    }

    private ExitCounter? ReadExit()
    {
        // 让系统选路，不发送 UDP 业务数据，不用网卡枚举顺序猜出口。
        using var route = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        route.Connect(FirstTarget, 53);
        var local = ((IPEndPoint)route.LocalEndPoint!).Address;
        var nic = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n =>
            n.OperationalStatus == OperationalStatus.Up && n.GetIPProperties().UnicastAddresses.Any(a => a.Address.Equals(local)));
        if (nic == null) return null;
        var gateway = nic.GetIPProperties().GatewayAddresses.Select(g => g.Address)
            .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any));
        var exit = nic.NetworkInterfaceType switch
        {
            NetworkInterfaceType.Wireless80211 => ExitKind.Wireless,
            NetworkInterfaceType.Ethernet => ExitKind.Ethernet,
            NetworkInterfaceType.Ppp or NetworkInterfaceType.Tunnel => ExitKind.Tunnel,
            _ => ExitKind.Other
        };
        var stats = nic.GetIPStatistics();
        return new($"{nic.Id}/{local}/{gateway}", stats.BytesReceived, stats.BytesSent, gateway, exit, nic.Name);
    }

    private async Task<TimedSample> MeasureAsync(long start, int delay, Process? app, CancellationToken token)
    {
        var at = DateTimeOffset.UtcNow;
        ExitCounter? counter = null;
        try { counter = Counter == null ? ReadExit() : Counter(); }
        catch (Exception e) when (e is NetworkInformationException or SocketException or InvalidOperationException
            or UnauthorizedAccessException) { }
        var end = Now;
        if (_route != counter?.Key)
        {
            _route = counter?.Key;
            if (_route != null) _routeNumber++;
            _signal = null;
            _lastWifi = 0;
        }
        var exit = counter?.Exit ?? ExitKind.Unknown;
        var rate = _traffic.Sample(counter == null ? [] : [new(counter.Key, counter.Down, counter.Up)],
            TimeSpan.FromMilliseconds(end - _lastCounter));
        SampleWindow? traffic = rate == null ? null : new(_lastCounter, end);
        _lastCounter = end;

        var a = PingAsync(FirstTarget, token);
        var b = PingAsync(SecondTarget, token);
        var g = PingAsync(counter?.Gateway, token);
        if (exit == ExitKind.Wireless && wifi != null && (_lastWifi == 0 || Environment.TickCount64 - _lastWifi >= 5000))
        {
            _lastWifi = Environment.TickCount64;
            _signal = null;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(750);
            try
            {
                var info = await wifi.GetConnectionInfoAsync(deadline.Token).ConfigureAwait(false);
                if (info is { Connected: true, ReadSucceeded: true } && info.AdapterName == counter?.Adapter)
                    _signal = info.SignalPercent;
            }
            catch (Exception e) when (e is OperationCanceledException or Win32Exception or InvalidOperationException) { }
        }
        await Task.WhenAll(a, b, g).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var reading = new Reading(at, exit, exit == ExitKind.Unknown ? 0 : _routeNumber,
            g.Result.Legacy, a.Result.Legacy, b.Result.Legacy, exit == ExitKind.Wireless ? _signal : null,
            (long?)rate?.DownloadBytesPerSecond, (long?)rate?.UploadBytesPerSecond, Cpu(), delay, Observe(app));
        return new(reading, traffic, g.Result, a.Result, b.Result, start);
    }

    private static async Task<(IPStatus, int)> SendAsync(IPAddress target, CancellationToken token)
    {
        using var ping = new Ping();
        var result = await ping.SendPingAsync(target, TimeSpan.FromMilliseconds(750), cancellationToken: token)
            .ConfigureAwait(false);
        return (result.Status, (int)result.RoundtripTime);
    }

    private async Task<TimedProbe> PingAsync(IPAddress? target, CancellationToken token)
    {
        if (target == null) return new(null, ProbeOutcome.NotSent, null);
        token.ThrowIfCancellationRequested();
        var start = Now;
        try
        {
            var result = await Probe(target, token).ConfigureAwait(false);
            var end = Now;
            var outcome = result.Status switch
            {
                IPStatus.Success => ProbeOutcome.Reply,
                IPStatus.TimedOut => ProbeOutcome.TimedOut,
                IPStatus.DestinationHostUnreachable or IPStatus.DestinationNetworkUnreachable or
                    IPStatus.DestinationPortUnreachable or IPStatus.DestinationProtocolUnreachable or
                    IPStatus.DestinationUnreachable => ProbeOutcome.Unreachable,
                _ => ProbeOutcome.OtherStatus
            };
            return new(new(start, end), outcome, outcome == ProbeOutcome.Reply ? result.Rtt : null);
        }
        catch (Exception e) when (e is PingException or SocketException or UnauthorizedAccessException or InvalidOperationException)
        {
            token.ThrowIfCancellationRequested();
            return new(new(start, Now), ProbeOutcome.Failed, null);
        }
    }
}
