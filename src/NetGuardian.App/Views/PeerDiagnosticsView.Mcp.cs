using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using NetGuardian.App.Mcp;
using NetGuardian.Core.PeerDiagnostics;

namespace NetGuardian.App.Views;

public partial class PeerDiagnosticsView
{
    private CancellationTokenSource? _mcp;
    private Guid? _mcpOwner;
    private DispatcherTimer? _mcpDeadline;
    private long? _lastMcpMark;

    private void CopyMcpConfig(object sender, RoutedEventArgs args)
    {
        try
        {
            var command = Path.Combine(AppContext.BaseDirectory, "NetGuardian.Mcp.exe");
            Clipboard.SetText(JsonSerializer.Serialize(new
            {
                mcpServers = new { netguardian = new { command, args = Array.Empty<string>() } }
            }, new JsonSerializerOptions { WriteIndented = true }));
            McpNotice.Text = T("已复制本机启动配置，不含配对信息。", "Local launch config copied without pairing data.");
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            McpNotice.Text = T("剪贴板正忙，请重试。", "Clipboard busy. Try again.");
        }
    }

    private async void McpAccessChanged(object sender, RoutedEventArgs args)
    {
        var previous = _mcp;
        _mcp = null;
        previous?.Cancel();
        McpControl.IsChecked = false;
        McpControl.IsEnabled = !_closed && McpRead.IsChecked == true;
        McpNotice.Text = "";
        if (!McpControl.IsEnabled) return;

        using var access = new CancellationTokenSource();
        _mcp = access;
        try
        {
            await LocalMcpPipe.ListenAsync(HandleMcpAsync, owner =>
            {
                if (access.IsCancellationRequested || Dispatcher.HasShutdownStarted) return Task.CompletedTask;
                return Dispatcher.InvokeAsync(() => StopMcpSampling(owner)).Task;
            }, access.Token);
        }
        catch (OperationCanceledException) when (access.IsCancellationRequested || _closed) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException
            or System.ComponentModel.Win32Exception or System.Security.SecurityException or OperationCanceledException)
        {
            if (_mcp != access) return;
            McpRead.IsChecked = false;
            McpNotice.Text = T("本机 MCP 不可用，请重新授权后连接。", "Local MCP unavailable. Enable access and reconnect.");
        }
        finally
        {
            if (_mcp == access) _mcp = null;
        }
    }

    private void McpControlRevoked(object sender, RoutedEventArgs args)
    {
        if (_mcpOwner is { } owner) StopMcpSampling(owner);
    }

    private void ReleaseMcpOwnership()
    {
        _mcpDeadline?.Stop();
        _mcpDeadline = null;
        _mcpOwner = null;
    }

    private bool StopMcpSampling(Guid owner)
    {
        if (_mcpOwner != owner || _connection != null || _monitor == null) return false;
        StopMonitoring();
        return true;
    }

    private async Task<McpReply> HandleMcpAsync(Guid owner, McpCall call, CancellationToken token)
    {
        try
        {
            // 调用排队期间可能撤销权限或切换配对。所有变更只在桌面线程内复核后执行。
            var reply = await Dispatcher.InvokeAsync(() => PrepareMcpCall(owner, call, token),
                DispatcherPriority.Background, token).Task.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var result = await Task.Run(reply, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return await Dispatcher.InvokeAsync(() =>
                _closed || _mcp == null || McpRead.IsChecked != true ? McpReply.Fail("access_disabled") :
                !call.ReadOnly && McpControl.IsChecked != true ? McpReply.Fail("control_disabled") : result,
                DispatcherPriority.Background, token).Task.ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException
            or InvalidOperationException or ArgumentException or OverflowException)
        {
            return McpReply.Fail("diagnostics_unavailable");
        }
    }

    private Func<McpReply> PrepareMcpCall(Guid owner, McpCall call, CancellationToken token)
    {
        static Func<McpReply> Done(McpReply value) => () => value;
        if (_closed || token.IsCancellationRequested || _mcp == null || McpRead.IsChecked != true || _history is not { } history)
            return Done(McpReply.Fail("access_disabled"));
        if (!call.ReadOnly && McpControl.IsChecked != true) return Done(McpReply.Fail("control_disabled"));

        switch (call.Name)
        {
            case "get_status":
                var status = ActiveStatus;
                var latest = _recorder.Latest;
                var live = IsSamplingActive && latest != null
                    ? PeerReport.Describe(latest with { Direct = _connection == null ? null : status.Link }) : null;
                return Done(new(new
                {
                    sampling = IsSamplingActive, samplingOwner = Owner.ToString(), canControl = McpControl.IsChecked == true, ownedByCaller = _mcpOwner == owner,
                    autoCaptureEnabled = CaptureAnomalies.IsChecked == true, autoCaptureBlocked = _unsaved.Count > 0,
                    phase = status.Phase.ToString(), pending = _recorder.Pending, unsaved = _unsaved.Count,
                    now = DateTimeOffset.UtcNow, current = live, lastRecordedAt = latest?.Local.At,
                    localSession = _writer?.Session.ToString("N"), lastSequence = _writer?.Sequence,
                    savedSequence = _writer?.Saved is { } saved && saved.Session == _writer.Session ? (int?)saved.Sequence : null,
                    writeFailed = _writer?.Failed, dropped = _writer?.Dropped, lastUniquePeerAt = _peerAt,
                    peerSamplingConfirmed = status.Observation?.Progress?.Sampling,
                    peerSavingConfirmed = status.Observation?.Progress?.Saved is > 0 ? true : (bool?)null,
                    peerObservation = status.Observation, lastPeerStopReport = LastPeerStop,
                    limits = PeerReport.Limits
                }));
            case "rank_traffic":
                if (_journal is not { } source || _traffic is not { } traffic || _trafficMinutes is not { } minutes)
                    return Done(McpReply.Fail("diagnostics_unavailable"));
                return () => TrafficQueries.Read(call,source,traffic,minutes,token);
            case "list_experiments":
            case "compare_experiments":
            case "analyze_history":
                if (_journal is not { } local || _experiments is not { } stored)
                    return Done(McpReply.Fail("diagnostics_unavailable"));
                var processHistory = _traffic;
                var english = _english;
                return () => ExperimentQueries.Read(call, local, stored, token, processHistory, english);
            case "read_system_events":
            case "list_sessions":
            case "read_samples":
                if (_journal is not { } journal || call.Pages is not { } pages)
                    return Done(McpReply.Fail("diagnostics_unavailable"));
                var active = IsSamplingActive ? _writer?.Session : null;
                var system = SystemEvents;
                return () => pages.Read(call, journal, active, token, system);
            case "list_clips":
            case "read_clip":
                return () => PeerReport.History(call, history);
            case "analyze_window":
            case "compare_windows":
                var snapshot = _recorder.Snapshot();
                var speedSamples = _recorder.SpeedSamples();
                return () => PeerReport.Analyze(call, snapshot.Frames, speedSamples);
            case "start_sampling":
                if (_monitor != null || _connection != null || _revoking) return Done(McpReply.Fail("already_active"));
                if (_recorder.Latest != null && (!call.Arguments.TryGetProperty("replacePrevious", out var replace) || !replace.GetBoolean()))
                    return Done(McpReply.Fail("previous_samples_would_be_replaced"));
                var seconds = call.Number("seconds", 600);
                StartMonitoring();
                if (_monitor == null) return Done(McpReply.Fail("start_failed"));
                _mcpOwner = owner;
                var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
                _mcpDeadline = timer;
                timer.Tick += (_, _) => { if (_mcpDeadline == timer) StopMcpSampling(owner); };
                timer.Start();
                Render();
                return Done(new(new { started = true, seconds, independent = true }));
            case "stop_sampling":
                if (!StopMcpSampling(owner)) return Done(McpReply.Fail("not_owned"));
                var drain = _clipDrain;
                return () =>
                {
                    // 这是后台执行的查询闭包。只等此次停采产生的片段，超时如实报告余量。
                    drain.Wait(TimeSpan.FromSeconds(2), token);
                    return new(new { stopped = true, unsaved = _unsaved.Count });
                };
            case "mark_stutter":
                if (_lastMcpMark is { } last && Environment.TickCount64 - last < 10000)
                    return Done(McpReply.Fail("mark_rate_limited"));
                if (_recorder.Latest == null || (DateTimeOffset.UtcNow - _recorder.Latest.Local.At).Duration().TotalSeconds > 3 ||
                    !MarkNow(Marker.AiStutter)) return Done(McpReply.Fail("no_fresh_sample_or_queue_full"));
                _lastMcpMark = Environment.TickCount64;
                return Done(new(new { pending = true, afterSeconds = 10 }));
            default:
                return Done(McpReply.Fail("unknown_tool"));
        }
    }
}
