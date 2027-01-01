using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Logging;
using NetGuardian.Core.PeerDiagnostics;
using NetGuardian.Core.Wifi;
using Frame = NetGuardian.Core.PeerDiagnostics.Frame;

namespace NetGuardian.App.Views;

public partial class PeerDiagnosticsView : UserControl
{
    private sealed record Choice<T>(string Label, T Value);
    private static readonly Func<string[]> DefaultLocalAddressesFunc = AvailableAddresses;
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly DispatcherTimer _play = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _addressDebounce = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly PeerClipWriter _unsaved;
    private Task _clipDrain = Task.CompletedTask;
    private int _samplingGeneration;
    private int _historyGeneration;
    private int _writeFailures;
    internal Func<string[]> LocalAddresses { get; set; } = DefaultLocalAddressesFunc;
    private LocalAddressChoice[] _localChoices = [];
    private DirectDiagnosticDetail? _lastDirectFailureDetail;
    private bool _networkSubscribed;
    internal SpeedTimeline SpeedTests { get; } = new();
    internal Func<Func<Reading, Task>, CancellationToken, Task>? SampleSource { get; set; }
    internal int DirectPort { get; set; } = 48736;
    internal Func<int?>? CoordinatedListenPort { get; set; }
    internal Func<System.Net.IPEndPoint, bool>? CoordinatedConnectFilter { get; set; }
    internal TimeSpan? CoordinatedSyncInterval { get; set; }
    internal TimeSpan? CoordinatedDirectRetryInterval { get; set; }
    internal TimeSpan? CoordinatedPairingPollInterval { get; set; }
    internal TimeSpan? CoordinatedRequestTimeout { get; set; }
    internal TimeSpan? CoordinatedSyncRequestTimeout { get; set; }
    internal TimeSpan? CoordinatedSummaryFreshnessWindow { get; set; }
    internal int? CoordinatedPairingRetries { get; set; }
    internal TimeSpan? CoordinatedPairingRetryDelay { get; set; }
    internal bool AllowLoopbackCoordinatedEndpoints { get; set; }
    internal bool AllowAnyCoordinatedDirectPort { get; set; }
    private IWifiClient? _wifi;
    private ILogSink? _log;
    private DeviceStore? _devices;
    private ClipStore? _history;
    private DiagnosticJournal? _journal;
    private TrafficJournal? _traffic;
    private TrafficMinuteStore? _trafficMinutes;
    private ExperimentStore? _experiments;
    private JournalWriter? _writer;
    private Task _drained = Task.CompletedTask;
    internal Task JournalDrained => _drained;
    private Recorder _recorder = new();
    private DirectSession? _session;
    private CoordinatedSession? _coordinatedSession;
    private CancellationTokenSource? _monitor, _connection;
    private readonly CancellationTokenSource _shutdown = new();
    private volatile Reading? _latest;
    private volatile PeerProgress? _progress;

    private void PublishProgress()
    {
        if (_writer is not { } writer) { _progress = null; return; }
        var saved = writer.Saved;
        _progress = new(IsSamplingActive, writer.Sequence, saved?.Session == writer.Session ? saved.Sequence : null);
    }
    private PeerMiniWindow? _mini;
    internal Action<PeerMiniWindow> ShowMini { get; set; } = window => window.Show();
    private Clip? _clip;
    private bool _english, _closed, _compared, _revoking;
    internal bool IsRevoking => _revoking;
    public bool IsSamplingActive => _monitor is not null && !_closed;
    private string T(string zh, string en) => _english ? en : zh;
    private static Visibility Show(bool yes) => yes ? Visibility.Visible : Visibility.Collapsed;
    private Device? Selected => (Trusted.SelectedItem as Choice<Device>)?.Value;
    private string? SelectedFile => (History.SelectedItem as Choice<string>)?.Value;
    private PeerStopReport? LastPeerStop => _coordinatedSession?.LastStop ?? _session?.LastStop;
    private PeerStatus ActiveStatus => _coordinatedSession?.Status ?? _session?.Status ?? new(PeerPhase.Idle);

    public PeerDiagnosticsView()
    {
        _unsaved = new((clip, generation, verified) =>
        {
            if (!Dispatcher.HasShutdownStarted)
                Dispatcher.InvokeAsync(() =>
                {
                    if (!_closed && generation == _samplingGeneration) ClipWritten(clip, verified);
                });
        });
        InitializeComponent();
        Apps.SelectionChanged += (_, _) => DescribeSampling();
        SetLanguage(false);
        _markClock.Tick += (_, _) => UpdateMarkButtons();
        _followTimer.Tick += async (_, _) => await PollFollowAsync();
        _refresh.Tick += (_, _) =>
        {
            if (StopExpiredFollow()) return;
            ReceiveLinkedMark();
            Render();
        };
        _play.Tick += (_, _) =>
        {
            if (Seek.Value < Seek.Maximum) Seek.Value++;
            if (Seek.Value >= Seek.Maximum) Pause();
        };
        _addressDebounce.Tick += (_, _) =>
        {
            _addressDebounce.Stop();
            if (_closed || !IsVisible) return;
            Try(LoadAddresses);
            CheckActiveInviteAddressStillValid();
            Render();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                _queryGeneration++;
                ClearWitness();
                _markClock.Stop();
                Pause();
                _addressDebounce.Stop();
                SetNetworkChangeSubscription(false);
                return;
            }
            SetNetworkChangeSubscription(true);
            if (JournalPanel.IsExpanded) _ = LoadSessionsAsync();
            if (_devices != null)
            {
                Try(LoadDevices);
                Try(LoadHistory);
                Try(LoadAddresses);
            }
            Render();
        };
    }

    private void SetNetworkChangeSubscription(bool subscribe)
    {
        if (subscribe == _networkSubscribed) return;
        try
        {
            if (subscribe) NetworkChange.NetworkAddressChanged += OnPeerNetworkAddressChanged;
            else NetworkChange.NetworkAddressChanged -= OnPeerNetworkAddressChanged;
            _networkSubscribed = subscribe;
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException) { }
    }

    private void OnPeerNetworkAddressChanged(object? sender, EventArgs e)
    {
        if (_closed || Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_closed || !IsVisible) return;
            _addressDebounce.Stop();
            _addressDebounce.Start();
        }, DispatcherPriority.Background);
    }

    private void CheckActiveInviteAddressStillValid()
    {
        if (_session?.Invitation is not { } invite) return;
        var parts = invite.Split('/');
        if (parts.Length < 2) return;
        var invitedIp = parts[1];
        if (System.Net.IPAddress.TryParse(invitedIp, out var ip) && System.Net.IPAddress.IsLoopback(ip)) return;
        var current = CurrentLocalIps();
        if (current.Length > 0 && !current.Contains(invitedIp, StringComparer.Ordinal))
        {
            Notice.Text = T(
                "当前邀请对应的本机地址已变更或离线，建议断开后重新生成邀请。",
                "The local IPv4 in the active invitation is no longer available. Disconnect and create a new invite.");
        }
    }

    internal void Initialize(string path, IWifiClient? wifi, ILogSink? log = null)
    {
        _wifi = wifi;
        _log = log;
        _devices = new(path);
        _history = new(Path.Combine(path, "clips"));
        _journal = new(Path.Combine(path, "journal"));
        _traffic = new(Path.Combine(path, "traffic"));
        _trafficMinutes = new(Path.Combine(path, "traffic"));
        Traffic.Bind(_traffic,_trafficMinutes);
        _experiments = new(Path.Combine(path, "experiments"));
        BindInsights();
    }

    public void Shutdown()
    {
        _closed = true;
        ClearWitness();
        McpRead.IsChecked = false;
        _followTimer.Stop();
        _followGeneration++;
        ReleaseShortcut();
        _shutdown.Cancel();
        _markClock.Stop();
        SetNetworkChangeSubscription(false);
        _addressDebounce.Stop();
        StopMonitoring();
        _refresh.Stop();
        _play.Stop();
        _mini?.Close();
        // 关窗后调度器即将退出。仅限时等待独立写入线程，超时按未正常结束的会话恢复。
        var trafficDone = Traffic.CloseAsync();
        Task.WhenAll(_drained, _clipDrain, trafficDone).Wait(TimeSpan.FromSeconds(trafficDone.IsCompleted ? 2 : 4));
    }

    private void Try(Action action)
    {
        Notice.Text = "";
        try { action(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException
            or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException or System.Runtime.InteropServices.COMException
            or ArgumentException or InvalidOperationException or FormatException or NetworkInformationException)
        {
            Notice.Text = T("操作未完成。请检查地址、文件格式或当前用户的读写权限。", "Action failed. Check the address, file format and user permissions.");
        }
    }

    private void GoToPairClick(object sender, RoutedEventArgs e)
    {
        Connection.BringIntoView();
        if (Setup.IsVisible) FocusReplayField(Connection, Connection, Addresses);
        else if (Accept.IsVisible) Accept.Focus();
        else if (Output.IsVisible) Output.Focus();
        else Disconnect.Focus();
    }

    private void GoToFollowClick(object sender, RoutedEventArgs e)
    {
        FollowApp.BringIntoView();
        FollowApp.Focus();
    }

    private void GoToClipsClick(object sender, RoutedEventArgs e)
    {
        HistoryTitle.BringIntoView();
        if (Rolling.IsEnabled) Rolling.Focus();
        else History.Focus();
    }

    private void MonitorClick(object sender, RoutedEventArgs e)
    {
        if (_monitor == null) StartMonitoring();
        else StopMonitoring(announce: true);
    }

    private AppInstance? _samplingApp;
    private string? _samplingLabel;

    private async void StartMonitoring(AppInstance? automatic = null)
    {
        if (_monitor != null || _closed) return;
        Notice.Text = "";
        _samplingGeneration++;
        WriteOutcome.Text = "";
        ClearLinkedMarks();
        _applicationOwned = automatic.HasValue;
        _recorder = new();
        _liveRow = null;
        _peerAt = null;
        _latest = null;
        if (!automatic.HasValue || _replayRows == null) ShowClip(null);
        using var lifetime = new CancellationTokenSource();
        _monitor = lifetime;
        if (JournalPanel.IsExpanded && IsVisible) _ = LoadSessionsAsync();
        var token = lifetime.Token;
        _writer = _journal == null ? null : new JournalWriter(_journal);
        PublishProgress();
        var app = automatic ?? (Apps.SelectedItem as Choice<AppInstance?>)?.Value;
        _samplingApp = app;
        _samplingLabel = app is { } instance
            ? Apps.Items.Cast<Choice<AppInstance?>>().FirstOrDefault(item => item.Value == instance)?.Label
                ?? $"{Path.GetFileName(_targetPath)} · PID {instance.Pid}"
            : null;
        var sampler = new PeerSampler(_wifi, app) { SpeedTests = SpeedTests, Protocols = new() };
        _refresh.Start();
        Render();
        try
        {
            var source = SampleSource;
            Task Publish(TimedSample timed) => Dispatcher.InvokeAsync(() =>
            {
                if (_monitor != lifetime || _closed) return;
                var status = ActiveStatus;
                var link = _connection != null && status.Phase is PeerPhase.Connected or PeerPhase.SummaryOnly
                    ? status.Link : null;
                ObservePeer(link?.Peer);
                _liveRow = _writer?.Add(timed, link, status.Observation);
                Traffic.CheckSession(_writer?.Session);
                PublishProgress();
                var frame = _liveRow?.Frame ?? new Frame(timed.Reading, link);
                _latest = frame.Local;
                _localSeen = Environment.TickCount64;
                var completed = _recorder.Add(frame, CaptureAnomalies.IsChecked == true && _unsaved.Count == 0,
                    timed.SpeedTest != null, queuedWrites: true);
                if (completed.Length > 0) Persist(completed);
            }, DispatcherPriority.Background, token).Task;
            await Task.Run(() => source == null ? sampler.RunTimedAsync(Publish, token) :
                source(sample => Publish(TimedSample.Untimed(sample)), token));
            if (_monitor == lifetime) StopMonitoring(reason: StopReason.Interrupted);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception)
        {
            if (_monitor != lifetime) return;
            StopMonitoring(reason: StopReason.Interrupted);
            Notice.Text = T("本机采样中断，请检查系统权限后重试。", "Sampling stopped. Check system permissions and retry.");
        }
    }

    private void StopMonitoring(bool announce = false, StopReason reason = StopReason.Manual)
    {
        Traffic.Refresh(null);
        StopFollowing(reason);
        _applicationOwned = false;
        ShareMark.IsChecked = false;
        ReleaseMcpOwnership();
        // 手动停止时，仅向已协商的直连端在下一次例行心跳报告停止。撤权和退出立即断开。
        if (announce && ActiveStatus is { Phase: PeerPhase.Connected, Observation: not null })
            _connection?.CancelAfter(1200);
        else _connection?.Cancel();
        if (_monitor != null && _writer != null)
            _drained = Task.WhenAll(_drained, _writer.StopAsync());
        _monitor?.Cancel();
        _monitor = null;
        _samplingApp = null;
        _samplingLabel = null;
        PublishProgress();
        _latest = null;
        _refresh.Stop();
        Persist(_recorder.Finish(), retry: true);
        _remoteMarks.Clear();
        if (_shortcutMarks.Count > 0) KeyNotice.Text = T("已停止采样，本机片段待核对。", "Stopped. Local clip awaiting verification.");
        if (!_closed) _ = RenderAfterDrainAsync(_drained);
        Render();
    }

    private async Task RenderAfterDrainAsync(Task drain)
    {
        await drain;
        if (_closed || drain != _drained || IsSamplingActive) return;
        PublishProgress();
        if (JournalPanel.IsExpanded && IsVisible) await LoadSessionsAsync();
        Render();
    }

    private void RetryClipsClick(object sender, RoutedEventArgs e)
    {
        if (_closed || !_unsaved.Failed) return;
        _writeFailures = 0;
        Persist([], retry: true);
        Render();
    }

    private void Persist(IEnumerable<Clip> clips, bool retry = false)
    {
        if (_history == null) return;
        var task = _unsaved.Write(_history, clips, _samplingGeneration, retry);
        if (task == _clipDrain) return;
        _clipDrain = task;
        _ = RefreshAfterWriteAsync(task, _history);
    }

    private async Task RefreshAfterWriteAsync(Task task, ClipStore history)
    {
        await task;
        if (_closed || task != _clipDrain || history != _history) return;
        if (_unsaved.Failed)
        {
            if (_shortcutMarks.Count > 0) KeyNotice.Text = T("本机片段写入失败，尚未确认保存。", "Local clip write failed. Save unconfirmed.");
            // 联动最多在回执期内补试两次。新标记只排队，不绕过退避或自动重启重试。
            if (++_writeFailures < 3 && IsSamplingActive)
                _ = RetryWriteAsync(task, _remoteMarks.Count + _shortcutMarks.Count > 0 ? 2 : 30);
        }
        else _writeFailures = 0;
        Render();
        var stamp = ++_historyGeneration;
        try
        {
            var files = await Task.Run(history.ReadOnlyHistory);
            if (!_closed && history == _history && stamp == _historyGeneration && task == _clipDrain)
                SetHistory(files, _clip != null || History.IsDropDownOpen);
        }
        catch (Exception ex) when (HistoryError(ex))
        {
            if (!_closed && stamp == _historyGeneration)
                Notice.Text = T("无法读取片段列表。", "Cannot refresh saved clips.");
        }
    }

    private async Task RetryWriteAsync(Task failed, int seconds)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(seconds), _shutdown.Token); }
        catch (OperationCanceledException) { return; }
        if (!_closed && failed == _clipDrain && _unsaved.Failed && IsSamplingActive)
            Persist([], retry: true);
    }

    private void MarkClick(object sender, RoutedEventArgs e) =>
        MarkNow(sender == Stutter ? Marker.Stutter : (Marker)(OtherEvent.SelectedIndex + 1));

    private bool MarkNow(Marker kind, DateTimeOffset? at = null)
    {
        if (_monitor == null || _recorder.Latest == null) return false;
        if (_unsaved.Count + _recorder.Pending >= 12)
        {
            Notice.Text = T("待保存记录已满，请等待写入或检查目录权限。", "Pending queue full. Wait for writes or check folder permissions.");
            return false;
        }
        _recorder.Mark(at ?? DateTimeOffset.UtcNow, kind);
        Render();
        return true;
    }

    private void RefreshClick(object sender, RoutedEventArgs e) => Try(() =>
    {
        var choices = new List<(string Label, AppInstance Key)>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.MainWindowHandle != IntPtr.Zero && process.Id != Environment.ProcessId)
                        choices.Add(($"{process.ProcessName} · PID {process.Id}", new AppInstance(process.Id, process.StartTime.ToUniversalTime().Ticks)));
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }
        SetApplicationChoices(choices);
    });

    private static string[] AvailableAddresses() =>
        LocalAddressInspector.Inspect().Select(c => c.Ip).ToArray();

    private string[] CurrentLocalIps() =>
        ReferenceEquals(LocalAddresses, DefaultLocalAddressesFunc)
            ? _localChoices.Select(c => c.Ip).ToArray()
            : LocalAddresses();

    private void LoadAddresses()
    {
        var previousIp = LocalAddressInspector.ExtractAddress(Addresses.Text);
        if (ReferenceEquals(LocalAddresses, DefaultLocalAddressesFunc))
        {
            _localChoices = LocalAddressInspector.Inspect();
            var labels = _localChoices.Select(c => c.FormatLabel(_english)).ToArray();
            Addresses.ItemsSource = labels;
            var matched = Array.FindIndex(_localChoices, c => string.Equals(c.Ip, previousIp, StringComparison.Ordinal));
            if (matched >= 0) Addresses.Text = labels[matched];
            else Addresses.Text = labels.FirstOrDefault() ?? "";
        }
        else
        {
            _localChoices = [];
            var addresses = LocalAddresses();
            Addresses.ItemsSource = addresses;
            Addresses.Text = addresses.Contains(previousIp) ? previousIp : addresses.FirstOrDefault() ?? "";
        }
    }

    private void LoadDevices()
    {
        var id = Selected?.Id;
        var devices = _devices!.List();
        Trusted.ItemsSource = devices.Select(d => new Choice<Device>(
            d.UsesCoordinator
                ? T("节点 · ", "Node · ") + d.Name + $" ({d.CoordinatorHost})"
                : (d.Host ? T("接收 · ", "Listen · ") : T("连接 · ", "Call · ")) + d.Name,
            d));
        Trusted.SelectedIndex = devices.Length == 0 ? -1 : Math.Max(0, Array.FindIndex(devices, d => d.Id == id));
        Devices.Header = T("已信任设备", "Trusted devices") + $"  ·  {devices.Length}";
        DeviceChanged(null!, null!);
    }

    private void DeviceChanged(object sender, SelectionChangedEventArgs e)
    {
        Alias.Text = Selected?.Name ?? "";
        Address.Text = Selected?.Address ?? "";
        var editableAddress = Selected is { Host: false, UsesCoordinator: false };
        Address.Visibility = Show(editableAddress);
        Rename.Content = editableAddress
            ? T("保存名称和地址", "Save name and address")
            : T("保存名称", "Save name");
        Edit.Visibility = Show(Selected != null);
        Reconnect.IsEnabled = Selected != null && !_revoking;
        Forget.IsEnabled = Selected != null && !_revoking;
    }

    private void RenameClick(object sender, RoutedEventArgs e) => Try(() =>
    {
        if (Selected == null || _connection != null || _revoking) return;
        _devices!.Update(Selected.Id, Alias.Text, Address.Text.Trim());
        LoadDevices();
    });

    private async void ForgetClick(object sender, RoutedEventArgs e)
    {
        if (Selected == null || _connection != null || _revoking || _devices == null || _closed) return;
        var target = Selected;
        _revoking = true;
        Notice.Text = "";
        DeviceChanged(null!, null!);
        try
        {
            Func<CancellationToken, Task<bool>>? notifyRemote;
            // 先可靠完成本机撤销与刷盘；若本机写入失败则绝不误报已撤销。
            try
            {
                notifyRemote = CoordinatedSession.RevokeLocalAndPrepareRemote(_devices, target.Id);
                LoadDevices();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException
                or ArgumentException or InvalidOperationException)
            {
                Notice.Text = T("撤销失败，未能更新本机信任文件。请检查当前用户读写权限。",
                    "Revocation failed. Could not update local trust file; check user permissions.");
                return;
            }

            if (notifyRemote == null) return;

            // 本机已可靠撤销后再限时通知协调节点（自带 4 秒超时，不因关闭窗口中断远端撤销，且关闭后不再触碰界面）。
            bool remoteRevoked;
            try
            {
                remoteRevoked = await Task.Run(() => notifyRemote(CancellationToken.None));
            }
            catch (Exception)
            {
                remoteRevoked = false;
            }

            if (!_closed && !remoteRevoked)
            {
                Notice.Text = T("已撤销本机信任；未能联系协调节点，待节点可达时可由管理员撤销。",
                    "Revoked locally; coordinator unreachable. An admin can also revoke on the node.");
            }
        }
        finally
        {
            _revoking = false;
            if (!_closed) DeviceChanged(null!, null!);
        }
    }

    private void ReconnectClick(object sender, RoutedEventArgs e)
    {
        if (Selected == null) return;
        if (Selected.UsesCoordinator) ConnectCoordinated(null, Selected.Id);
        else Connect(Selected.Host, "", Selected.Id);
    }

    private void InviteClick(object sender, RoutedEventArgs e)
    {
        var rawText = Addresses.Text;
        var extracted = LocalAddressInspector.ExtractAddress(rawText);
        Try(LoadAddresses);
        if (!string.IsNullOrWhiteSpace(extracted) && !string.Equals(LocalAddressInspector.ExtractAddress(Addresses.Text), extracted, StringComparison.Ordinal))
            Addresses.Text = extracted;
        Connect(true, extracted);
    }

    private void JoinClick(object sender, RoutedEventArgs e)
    {
        var invitation = Input.Text.Trim();
        Input.Clear();
        if (invitation.StartsWith(CoordinatorInvitation.Prefix, StringComparison.Ordinal))
            ConnectCoordinated(invitation, null);
        else
            Connect(false, invitation);
    }

    private async void Connect(bool host, string input, Guid? id = null)
    {
        if (_connection != null || _devices == null || _closed) return;
        if (id == null && (host ? !System.Net.IPAddress.TryParse(input, out _) : !input.StartsWith("NG1/", StringComparison.Ordinal)))
        {
            Notice.Text = T("请检查本机 IPv4、直连邀请 (NG1) 或协调节点邀请 (NG2)。",
                "Check the local IPv4 address, direct invite (NG1), or coordinator invite (NG2).");
            return;
        }
        string? nonLocalHint = null;
        if (id == null && host && System.Net.IPAddress.TryParse(input, out var parsedHostIp) && !System.Net.IPAddress.IsLoopback(parsedHostIp))
        {
            var localIps = CurrentLocalIps();
            if (localIps.Length > 0 && !localIps.Contains(input, StringComparer.Ordinal))
            {
                nonLocalHint = T(
                    "提示：所填地址不在当前已识别网卡列表中；如使用端口映射或虚拟组网，请确认对端可直接访问该地址与端口 48736。",
                    "Note: This address is not on an active local adapter. If using port forwarding or overlay VPN, ensure port 48736 is reachable.");
            }
        }
        _applicationOwned = false;
        ReleaseMcpOwnership();
        if (_monitor == null) StartMonitoring();
        else ShowClip(null);
        Notice.Text = nonLocalHint ?? "";
        _lastDirectFailureDetail = null;
        using var lifetime = new CancellationTokenSource();
        _peerAt = null;
        _connection = lifetime;
        _session = new DirectSession(_devices, () => _latest, DirectPort, _log is null ? null : _log.Write) { Progress = () => _progress };
        var session = _session;
        Render();
        try { await Task.Run(() => session.RunAsync(host, input, id, lifetime.Token)); }
        catch (Exception) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _lastDirectFailureDetail = session.LastDetail;
            Notice.Text = FormatDirectFailure(ex, session.LastDetail);
        }
        finally
        {
            _connection = null;
            _remoteMarks.Clear();
            _session = null;
            if (!_closed)
            {
                var message = Notice.Text;
                Try(LoadDevices);
                if (message.Length > 0) Notice.Text = message;
                Render();
            }
        }
    }

    private async void ConnectCoordinated(string? invitation, Guid? id)
    {
        if (_connection != null || _devices == null || _closed) return;
        if (id == null)
        {
            try { _ = CoordinatorInvitation.Parse(invitation ?? ""); }
            catch (FormatException ex)
            {
                var parsedInfo = CoordinatorFailureClassifier.Classify(ex);
                _log?.Write(parsedInfo.FormatLogLine("parse"));
                Notice.Text = FormatCoordinatorFailure(parsedInfo);
                return;
            }
        }
        _applicationOwned = false;
        ReleaseMcpOwnership();
        if (_monitor == null) StartMonitoring();
        else ShowClip(null);
        Notice.Text = "";
        _lastDirectFailureDetail = null;
        using var lifetime = new CancellationTokenSource();
        _peerAt = null;
        _connection = lifetime;
        var session = new CoordinatedSession(
            _devices,
            () => _latest,
            DirectPort,
            LocalAddresses,
            CoordinatedListenPort,
            CoordinatedConnectFilter,
            _log is null ? null : _log.Write)
        {
            Progress = () => _progress,
            SyncInterval = CoordinatedSyncInterval ?? TimeSpan.FromSeconds(2),
            DirectRetryInterval = CoordinatedDirectRetryInterval ?? TimeSpan.FromSeconds(4),
            PairingPollInterval = CoordinatedPairingPollInterval ?? TimeSpan.FromSeconds(1),
            RequestTimeout = CoordinatedRequestTimeout ?? CoordinatorHttpClient.DefaultRequestTimeout,
            SyncRequestTimeout = CoordinatedSyncRequestTimeout,
            SummaryFreshnessWindow = CoordinatedSummaryFreshnessWindow,
            PairingTransientRetries = CoordinatedPairingRetries ?? 2,
            PairingRetryDelay = CoordinatedPairingRetryDelay ?? TimeSpan.FromSeconds(1),
            AllowLoopbackDirectEndpoints = AllowLoopbackCoordinatedEndpoints,
            AllowAnyDirectPort = AllowAnyCoordinatedDirectPort
        };
        _coordinatedSession = session;
        Render();
        try { await Task.Run(() => session.RunAsync(invitation, id, lifetime.Token)); }
        catch (Exception) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            var failure = CoordinatorFailureClassifier.Classify(ex);
            _log?.Write(failure.FormatLogLine(id.HasValue ? "reconnect" : "pair"));
            Notice.Text = FormatCoordinatorFailure(failure);
        }
        finally
        {
            _connection = null;
            _remoteMarks.Clear();
            _coordinatedSession = null;
            if (!_closed)
            {
                var message = Notice.Text;
                Try(LoadDevices);
                if (message.Length > 0) Notice.Text = message;
                Render();
            }
        }
    }

    private void DecisionClick(object sender, RoutedEventArgs e)
    {
        var accept = sender == Accept;
        if (_coordinatedSession != null) _coordinatedSession.Confirm(CheckCode.Text, accept);
        else _session?.Confirm(CheckCode.Text, accept);
        Accept.IsEnabled = Reject.IsEnabled = false;
    }

    private void DisconnectClick(object sender, RoutedEventArgs e) => _connection?.Cancel();
    private void CopyClick(object sender, RoutedEventArgs e) => Try(() =>
    {
        if (_session?.Invitation is { } invite) Clipboard.SetText(invite);
    });

    private void LoadHistory() => LoadHistory(preserveSelection: true);

    private void LoadHistory(bool preserveSelection)
    {
        _historyGeneration++;
        SetHistory(_unsaved.Count == 0 ? _history!.History() : _history!.ReadOnlyHistory(), preserveSelection);
    }

    private void SetHistory(FileInfo[] files, bool preserveSelection)
    {
        var selected = preserveSelection ? SelectedFile : null;
        History.ItemsSource = files.Select(f =>
        {
            var at = long.TryParse(f.Name.Split('-').ElementAtOrDefault(1), out var ticks) && ticks > 0 && ticks <= DateTime.MaxValue.Ticks
                ? new DateTime(ticks, DateTimeKind.Utc).ToLocalTime() : f.LastWriteTime;
            var suffix = ClipStore.IsAutomatic(f) ? T(" · 自动", " · Auto") : "";
            return new Choice<string>($"{at:yyyy-MM-dd HH:mm:ss}{suffix}", f.FullName);
        }).ToArray();
        History.SelectedItem = History.Items.Cast<Choice<string>>().FirstOrDefault(c => c.Value == selected)
            ?? History.Items.Cast<Choice<string>>().FirstOrDefault();
        Open.IsEnabled = Export.IsEnabled = History.Items.Count > 0;
    }

    private void OpenClick(object sender, RoutedEventArgs e) => Try(() => ShowClip(ClipStore.Read(SelectedFile!)));
    private void RollingClick(object sender, RoutedEventArgs e) => ShowClip(_recorder.Snapshot());
    private void LiveClick(object sender, RoutedEventArgs e) => ShowClip(null);

    private void ExportClick(object sender, RoutedEventArgs e) => Try(() =>
    {
        var clip = ClipStore.Read(SelectedFile!);
        var dialog = new SaveFileDialog { FileName = $"NetGuardian-{clip.At:yyyyMMdd-HHmmss}.ngclip", Filter = "NetGuardian|*.ngclip" };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) ClipStore.Export(dialog.FileName, clip);
    });

    private void ImportClick(object sender, RoutedEventArgs e) => Try(() =>
    {
        var dialog = new OpenFileDialog { Filter = "NetGuardian|*.ngclip" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        var other = ClipStore.Read(dialog.FileName);
        if (SelectedFile != null) ShowClip(ClipStore.Read(SelectedFile).Compare(other), true);
        else ShowClip(other);
    });

    internal void ShowClip(Clip? clip, bool compared = false, JournalEntry[]? journalRows = null)
    {
        Pause();
        ClearWitness(resetRole: true);
        ReplayFeedback.Text = "";
        _clip = clip;
        _replayRows = journalRows;
        _enteringTime = false;
        Traffic.SetPeak(journalRows == null ? null : TrafficPeak.Find(journalRows));
        BindInsights();
        _compared = compared;
        WitnessPanel.Visibility = Show(clip is { Kind: not Marker.Rolling, Frames.Length: > 0 } && !compared && journalRows == null);
        if (clip != null)
        {
            Seek.Maximum = Math.Max(0, clip.Frames.Length - 1);
            var index = Array.FindIndex(clip.Frames, f => f.Local.At >= clip.At);
            Seek.Value = index >= 0 ? index : Seek.Maximum;
        }
        Scroll.ScrollToTop();
        Render();
    }

    private void BindInsights() => Insights.Bind(_replayRows, _experiments, _journal, _history,
        _events?.Events.Select(e => e.At).ToArray() ?? [], _english, _traffic);

    private void SeekChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        ReplayFeedback.Text = "";
        if (_clip != null) Render();
    }

    private void Pause()
    {
        _play.Stop();
        Play.Content = T("播放", "Play");
    }

    private void PlayClick(object sender, RoutedEventArgs e)
    {
        if (_play.IsEnabled) { Pause(); return; }
        if (Seek.Value >= Seek.Maximum) Seek.Value = 0;
        Play.Content = T("暂停", "Pause");
        _play.Start();
    }

    private void MiniClick(object sender, RoutedEventArgs e)
    {
        if (_mini != null) { _mini.Activate(); return; }
        _mini = new PeerMiniWindow(() => MarkNow(Marker.Stutter));
        _mini.Closed += (_, _) => _mini = null;
        Render();
        ShowMini(_mini);
    }
}

internal sealed class PeerMiniWindow : FluentDialogWindow
{
    internal readonly TextBlock Details = new() { TextWrapping = TextWrapping.Wrap };
    internal readonly Wpf.Ui.Controls.Button Mark = new();

    public PeerMiniWindow(Action mark)
    {
        Width = 440;
        Topmost = true;
        Body.Content = Details;
        Mark.SetResourceReference(StyleProperty, "PrimaryButtonStyle");
        Mark.Click += (_, _) => mark();
        Actions.Children.Add(Mark);
    }
}
