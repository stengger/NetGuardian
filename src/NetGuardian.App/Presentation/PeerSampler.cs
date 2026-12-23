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

    public async Task RunAsync(Func<Reading, Task> publish, CancellationToken token)
    {
        using var app = OpenProcess();
        var due = Environment.TickCount64;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var start = Environment.TickCount64;
            var delay = (int)Math.Clamp(start - due, 0, int.MaxValue);
            due = start + 1000;
            var reading = await MeasureAsync(delay, app, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            await publish(reading).ConfigureAwait(false);
            await Task.Delay((int)Math.Max(0, due - Environment.TickCount64), token).ConfigureAwait(false);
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

    private async Task<Reading> MeasureAsync(int delay, Process? app, CancellationToken token)
    {
        var at = DateTimeOffset.UtcNow;
        IPAddress? gateway = null;
        var exit = ExitKind.Unknown;
        NetworkTrafficRate? rate = null;
        string? adapter = null;
        try
        {
            // 让系统选路，不发送 UDP 业务数据，不用网卡枚举顺序猜出口。
            using var route = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            route.Connect(FirstTarget, 53);
            var local = ((IPEndPoint)route.LocalEndPoint!).Address;
            var nic = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n =>
                n.OperationalStatus == OperationalStatus.Up && n.GetIPProperties().UnicastAddresses.Any(a => a.Address.Equals(local)));
            if (nic != null)
            {
                adapter = nic.Name;
                gateway = nic.GetIPProperties().GatewayAddresses.Select(g => g.Address)
                    .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any));
                exit = nic.NetworkInterfaceType switch
                {
                    NetworkInterfaceType.Wireless80211 => ExitKind.Wireless,
                    NetworkInterfaceType.Ethernet => ExitKind.Ethernet,
                    NetworkInterfaceType.Ppp or NetworkInterfaceType.Tunnel => ExitKind.Tunnel,
                    _ => ExitKind.Other
                };
                var key = $"{nic.Id}/{local}/{gateway}";
                if (_route != key)
                {
                    _route = key;
                    _routeNumber++;
                    _signal = null;
                    _lastWifi = 0;
                }
                var stats = nic.GetIPStatistics();
                var now = Environment.TickCount64;
                rate = _traffic.Sample([new(key, stats.BytesReceived, stats.BytesSent)], TimeSpan.FromMilliseconds(now - _lastCounter));
                _lastCounter = now;
            }
        }
        catch (Exception e) when (e is NetworkInformationException or SocketException or InvalidOperationException) { }

        var a = PingAsync(FirstTarget, token);
        var b = PingAsync(SecondTarget, token);
        var g = PingAsync(gateway, token);
        if (exit == ExitKind.Wireless && wifi != null && (_lastWifi == 0 || Environment.TickCount64 - _lastWifi >= 5000))
        {
            _lastWifi = Environment.TickCount64;
            _signal = null;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(750);
            try
            {
                var info = await wifi.GetConnectionInfoAsync(deadline.Token).ConfigureAwait(false);
                if (info is { Connected: true, ReadSucceeded: true } && info.AdapterName == adapter)
                    _signal = info.SignalPercent;
            }
            catch (Exception e) when (e is OperationCanceledException or Win32Exception or InvalidOperationException) { }
        }
        await Task.WhenAll(a, b, g).ConfigureAwait(false);
        return new(at, exit, exit == ExitKind.Unknown ? 0 : _routeNumber, g.Result, a.Result, b.Result,
            exit == ExitKind.Wireless ? _signal : null, (long?)rate?.DownloadBytesPerSecond,
            (long?)rate?.UploadBytesPerSecond, Cpu(), delay, Observe(app));
    }

    private static async Task<int?> PingAsync(IPAddress? target, CancellationToken token)
    {
        if (target == null) return null;
        using var ping = new Ping();
        try
        {
            var result = await ping.SendPingAsync(target, TimeSpan.FromMilliseconds(750), cancellationToken: token).ConfigureAwait(false);
            return result.Status == IPStatus.Success ? (int)result.RoundtripTime : -1;
        }
        catch (Exception e) when (e is PingException or SocketException or UnauthorizedAccessException) { return null; }
    }
}
