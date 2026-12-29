using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using NetGuardian.Core.PeerDiagnostics;

namespace NetGuardian.App.Presentation;

internal sealed class PeerPerformanceSource : IAsyncDisposable
{
    private sealed record Snapshot(long Started, AppPerformance Value);
    private volatile Snapshot? _snapshot;
    private readonly Func<long> _tick;
    private readonly CancellationTokenSource _stop;
    private readonly Task _worker;

    internal PeerPerformanceSource(Func<long> tick, Func<CancellationToken, Task<AppPerformance>> measure,
        CancellationToken token, IDisposable? owned = null)
    {
        _tick = tick;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        _worker = Task.Run(async () =>
        {
            using var resource = owned;
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var started = tick();
                    AppPerformance result;
                    try { result = await measure(_stop.Token).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or Win32Exception { NativeErrorCode: 5 })
                    { result = AppPerformance.Missing(PerformanceState.Denied); }
                    catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
                    { result = AppPerformance.Missing(PerformanceState.Unavailable); }
                    _stop.Token.ThrowIfCancellationRequested();
                    _snapshot = new(started, result);
                    await Task.Delay(3000, _stop.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        });
    }

    internal AppPerformance? Latest()
    {
        if (_snapshot is not { } item || _stop.IsCancellationRequested) return null;
        var age = _tick() - item.Started;
        return age is < 0 or > 6000 ? AppPerformance.Missing(PerformanceState.Stale, Math.Max(age, 0)) :
            item.Value with { AgeMs = age };
    }

    [DllImport("user32.dll")]
    private static extern bool IsHungAppWindow(IntPtr window);

    private sealed class ProcessResources(int pid) : IDisposable
    {
        public ProcessGpu Gpu { get; } = new(pid);
        public Process? App;
        public void Dispose()
        {
            App?.Dispose();
            Gpu.Dispose();
        }
    }

    internal static PeerPerformanceSource ForProcess(AppInstance key, CancellationToken token)
    {
        var resources = new ProcessResources(key.Pid);
        (long At, TimeSpan Cpu)? last = null;
        return new(PeerSampler.TimestampMs, _ => Task.FromResult(Read()), token, resources);

        AppPerformance Read()
        {
            if (resources.App == null)
            {
                try { resources.App = Process.GetProcessById(key.Pid); }
                catch (ArgumentException) { return AppPerformance.Missing(PerformanceState.Exited, 0, AppState.Exited); }
            }
            var app = resources.App;
            app.Refresh();
            if (app.HasExited)
                return AppPerformance.Missing(PerformanceState.Exited, 0,
                    app.ExitCode == 0 ? AppState.Exited : AppState.AbnormalExit);
            {
                if (app.StartTime.ToUniversalTime().Ticks != key.CreatedUtcTicks)
                    return AppPerformance.Missing(PerformanceState.Exited, 0, AppState.Exited);
                var window = app.MainWindowHandle;
                var state = window == IntPtr.Zero ? AppState.Unknown :
                    IsHungAppWindow(window) ? AppState.Hung : AppState.Responsive;
                var memory = app.WorkingSet64;
                var total = app.TotalProcessorTime;
                long now = Stopwatch.GetTimestamp();
                double? cpu = null;
                if (last is { } prev && total >= prev.Cpu && now > prev.At)
                    cpu = Math.Clamp((total - prev.Cpu).TotalSeconds * 100 / Stopwatch.GetElapsedTime(prev.At, now).TotalSeconds /
                        Environment.ProcessorCount, 0, 100);
                last = (now, total);
                ProcessGpu.Load load;
                try { load = resources.Gpu.Read(); }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or Win32Exception)
                { load = default; }
                if (app.HasExited) return AppPerformance.Missing(PerformanceState.Exited, 0,
                    app.ExitCode == 0 ? AppState.Exited : AppState.AbnormalExit);
                return new(PerformanceState.Running, state, cpu, memory, load.Peak, load.Encode, load.Decode, 0)
                    { Codec = load.Codec };
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        try { await _worker.ConfigureAwait(false); }
        finally { _stop.Dispose(); }
    }
}
