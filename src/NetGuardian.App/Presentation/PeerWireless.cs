using System;
using System.ComponentModel;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using NetGuardian.Core.PeerDiagnostics;
using NetGuardian.Core.Wifi;

namespace NetGuardian.App.Presentation;

// 生命周期限于一次 RunTimedAsync。地址仅在本机比较，不进入采样结果或异常信息。
internal sealed class PeerWireless(Func<CancellationToken, Task<WifiConnectionInfo>>? read)
{
    private int _route;
    private long? _lastAttempt;
    private PhysicalAddress? _ap;
    private WifiObservation? _last;
    private int? _signal;

    internal async Task<(int? Signal, WifiObservation? Quality)> ReadAsync(ExitKind exit, int route,
        string? adapter, long anchor, Func<long> now, CancellationToken token)
    {
        if (exit != ExitKind.Wireless || route <= 0 || string.IsNullOrWhiteSpace(adapter) || read == null)
        {
            Clear();
            return default;
        }
        if (_route != route || _lastAttempt > anchor) Clear();
        _route = route;
        if (_lastAttempt is { } last && anchor - last < WifiObservation.LifetimeMs)
            return _last is { } cached && cached.ObservedMs < anchor && cached.AgeMs(anchor) < WifiObservation.LifetimeMs
                ? (_signal, cached with { AccessPointChanged = null }) : default;

        var previous = _last != null && anchor - _last.ObservedMs <= 7500 ? _ap : null;
        _lastAttempt = anchor;
        _last = null;
        _ap = null;
        _signal = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(750);
        try
        {
            var info = await read(deadline.Token).ConfigureAwait(false);
            var observed = now();
            if (deadline.IsCancellationRequested || info is not { ReadSucceeded:true, Connected:true } ||
                info.AdapterName != adapter || observed < anchor || observed - anchor > 1500)
                return default;

            _signal = info.SignalPercent is >= 0 and <= 100 ? info.SignalPercent : null;
            _ap = AccessPoint(info.Bssid);
            bool? changed = previous != null && _ap != null ? !previous.Equals(_ap) : null;
            static double? Rate(double? value) => value is > 0 and <= 1_000_000 ? value : null;
            var band = info.BandInferred ? WirelessBand.Unknown :
                info.Band?.Trim().Replace(" ", "").ToUpperInvariant() switch
                {
                    "2.4GHZ" => WirelessBand.Ghz24,
                    "5GHZ" => WirelessBand.Ghz5,
                    "6GHZ" => WirelessBand.Ghz6,
                    "60GHZ" => WirelessBand.Ghz60,
                    _ => WirelessBand.Unknown
                };
            _last = new(observed, Rate(info.ReceiveRateMbps), Rate(info.TransmitRateMbps), band,
                info.Channel is >= 1 and <= 253 ? info.Channel : null, changed);
            return (_signal, _last);
        }
        catch (Exception ex) when (ex is OperationCanceledException or Win32Exception or InvalidOperationException
            or UnauthorizedAccessException or System.Security.SecurityException or System.IO.IOException or NotSupportedException)
        {
            return default;
        }
    }

    private void Clear()
    {
        _lastAttempt = null;
        _last = null;
        _signal = null;
        _ap = null;
    }

    private static PhysicalAddress? AccessPoint(string? address)
    {
        if (string.IsNullOrWhiteSpace(address) || !PhysicalAddress.TryParse(address, out var parsed)) return null;
        var bytes = parsed.GetAddressBytes();
        return bytes.Length == 6 && (bytes[0] & 1) == 0 && Array.Exists(bytes, x => x != 0) ? parsed : null;
    }
}
