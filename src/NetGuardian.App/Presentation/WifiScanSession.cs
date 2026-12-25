using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NetGuardian.Core.Models;
using NetGuardian.Core.Wifi;

namespace NetGuardian.App.Presentation;

internal enum WifiScanPhase { Idle, Running, Cancelling, Complete, Cancelled, Failed }

internal sealed class WifiScanSession
{
    private CancellationTokenSource? _cancellation;
    public WifiScanPhase Phase { get; private set; }
    public WifiLiveScanSource? LastSource { get; private set; }
    public IReadOnlyList<WifiNetwork>? Networks { get; private set; }
    public string? Error { get; private set; }
    public bool IsBusy => _cancellation is not null;

    public void Cancel()
    {
        if (_cancellation is null) return;
        Phase = WifiScanPhase.Cancelling;
        _cancellation.Cancel();
    }

    public Task RunAsync(Func<CancellationToken, Task<IReadOnlyList<WifiNetwork>>> scan, Action changed) =>
        RunLiveAsync(async token => new WifiLiveScanResult(WifiLiveScanSource.Fresh, await scan(token)), changed);

    public async Task RunLiveAsync(Func<CancellationToken, Task<WifiLiveScanResult>> scan, Action changed)
    {
        if (IsBusy) return;
        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        Phase = WifiScanPhase.Running;
        LastSource = null;
        Networks = null;
        Error = null;
        try
        {
            changed();
            var result = await scan(cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            LastSource = result.Source;
            if (result.Source == WifiLiveScanSource.Fresh)
            {
                Networks = result.Networks;
                Phase = WifiScanPhase.Complete;
            }
            else
            {
                Networks = result.Networks.Count > 0 ? result.Networks : null;
                Error = result.Error ?? "实时扫描未能确认完成。";
                Phase = WifiScanPhase.Failed;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Phase = WifiScanPhase.Cancelled;
        }
        catch (Exception ex)
        {
            if (cancellation.IsCancellationRequested) Phase = WifiScanPhase.Cancelled;
            else { LastSource = WifiLiveScanSource.Failed; Error = ex.Message; Phase = WifiScanPhase.Failed; }
        }
        finally
        {
            _cancellation = null;
            changed();
        }
    }
}
