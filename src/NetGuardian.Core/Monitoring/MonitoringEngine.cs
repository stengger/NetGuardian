using System.Net;
using NetGuardian.Core.Connectivity;
using NetGuardian.Core.Recovery;
using NetGuardian.Core.Models;
using NetGuardian.Core.Portal;
using NetGuardian.Core.SystemCommands;
using NetGuardian.Core.Settings;
using System.Text.Json;
using NetGuardian.Core.Wifi;

namespace NetGuardian.Core.Monitoring;

/// <summary>
/// UI-agnostic monitoring and recovery state machine.
/// Owns the periodic check loop, the failure streak, the recovery cooldown and the
/// graduated recovery execution. The UI subscribes to events and forwards commands.
/// Events are raised on background threads — subscribers must marshal to their own context.
/// </summary>
public sealed partial class MonitoringEngine : IDisposable
{
    private readonly IWifiClient _wifi;
    private readonly IConnectivityTester _tester;
    private readonly ISystemCommandRunner _commands;
    private readonly IHighRiskRecoveryService _highRisk;
    private readonly ComputerRestartCoordinator? _computerRestart;
    private readonly Func<MonitorPolicy> _policyProvider;
    private readonly Func<MonitorPolicy?> _highRiskPolicy;
    private readonly Func<IEnumerable<WifiProfile>> _profilesProvider;
    private readonly Func<string, bool>? _isExcluded;
    private readonly TimeProvider _time;
    private readonly INetworkChangeSource? _networkChanges;
    private readonly IPortalAuthenticator? _portalAuthenticator;
    private readonly IPortalCredentialStore? _portalCredentials;
    private IDisposable? _networkSubscription;
    private long _generation;
    private DateTimeOffset? _networkChangeDue;
    private DateTimeOffset? _resumeNotBefore;
    private bool _lastCheckHealthy;
    private readonly SemaphoreSlim _checkLock = new(1, 1);
    private readonly object _lifecycle = new();
    private readonly Dictionary<string, DateTimeOffset> _failedSsids = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string? CredentialId, DateTimeOffset Since)> _pausedPortalSince = new(StringComparer.Ordinal);
    private CancellationTokenSource? _activeCheck;
    private ITimer? _timer;
    private int _failureStreak;
    private DateTimeOffset? _lastRecoveryAttemptAt;
    private DateTimeOffset? _lastAdapterEnableAttemptAt;
    private int _failedRecoveryRounds;
    private DateTimeOffset? _lastHighRiskAt;
    private bool _disposed;

    public MonitoringEngine(
        IWifiClient wifi,
        IConnectivityTester tester,
        ISystemCommandRunner commands,
        Func<MonitorPolicy> policyProvider,
        Func<IEnumerable<WifiProfile>> profilesProvider,
        TimeProvider? timeProvider = null,
        IHighRiskRecoveryService? highRiskService = null,
        INetworkChangeSource? networkChanges = null,
        IPortalAuthenticator? portalAuthenticator = null,
        IPortalCredentialStore? portalCredentials = null,
        Func<MonitorPolicy, CancellationToken, Task<(bool Healthy, string? AdapterName)>>? wiredInternetProbe = null,
        Func<string, bool>? isExcluded = null,
        Func<MonitorPolicy?>? highRiskPolicy = null,
        Func<AppSettings?>? recoverySettings = null,
        ComputerRestartCoordinator? computerRestart = null)
    {
        _wifi = wifi;
        _tester = tester;
        _commands = commands;
        _highRisk = highRiskService ?? new HighRiskRecoveryService(commands);
        _policyProvider = policyProvider;
        _highRiskPolicy = highRiskPolicy ?? policyProvider;
        _recoverySettings = recoverySettings;
        _computerRestart = computerRestart;
        _profilesProvider = profilesProvider;
        _isExcluded = isExcluded;
        _time = timeProvider ?? TimeProvider.System;
        _networkChanges = networkChanges;
        _portalAuthenticator = portalAuthenticator;
        _portalCredentials = portalCredentials;
        _wiredInternetProbe = wiredInternetProbe;
    }

    public bool IsMonitoring { get; private set; }
    public bool IsChecking { get; private set; }
    public int FailureStreak => _failureStreak;
    public int FailedRecoveryRounds => Volatile.Read(ref _failedRecoveryRounds);
    public DateTimeOffset? NextCheckAt { get; private set; }

    public DateTimeOffset? RecoveryCooldownUntilUtc
    {
        get
        {
            DateTimeOffset? last;
            lock (_lifecycle) last = _lastRecoveryAttemptAt;
            if (last is null) return null;
            var until = last.Value.AddSeconds(Math.Max(0, _policyProvider().RecoveryCooldownSeconds)).ToUniversalTime();
            return until > _time.GetUtcNow() ? until : null;
        }
    }

    public DateTimeOffset? HighRiskCooldownUntilUtc
    {
        get
        {
            DateTimeOffset? last;
            lock (_lifecycle) last = _lastHighRiskAt;
            if (last is null) return null;
            var until = last.Value.AddMinutes(Math.Max(0, _policyProvider().HighRiskCooldownMinutes)).ToUniversalTime();
            return until > _time.GetUtcNow() ? until : null;
        }
    }

    /// <summary>How long to wait for a switched profile to actually connect.</summary>
    public TimeSpan WifiValidationTimeout { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>How long to wait for the current Wi-Fi to reconnect.</summary>
    public TimeSpan WifiRestoreTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Polling interval while waiting for an SSID to appear.</summary>
    public TimeSpan SsidPollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>自动启用尝试的独立冷却，不占用常规恢复轮次。</summary>
    public TimeSpan AdapterEnableCooldown { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>等待设备状态稳定后复核启用结果。</summary>
    public TimeSpan AdapterEnableSettleDelay { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Pause after a high-risk action before probing connectivity again.</summary>
    public TimeSpan HighRiskSettleDelay { get; set; } = TimeSpan.FromSeconds(8);

    /// <summary>单轮检测与恢复的总截止时间。</summary>
    public TimeSpan CheckTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>单次完整探测的时限，为候选网络恢复保留时间。</summary>
    public TimeSpan FullProbeTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>单次网页自动认证与复测的子时限。</summary>
    public TimeSpan PortalAuthTimeout { get; set; } = TimeSpan.FromSeconds(25);

    /// <summary>当存在可尝试的备用 Wi-Fi 时，原地认证必须保留的备用切换预算。</summary>
    public TimeSpan BackupSwitchReserveBudget { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>用户更新凭据或重新验证后，清除引擎内存中的门户暂停标记。</summary>
    public void ClearPortalAuthPause(string ssid)
    {
        if (string.IsNullOrWhiteSpace(ssid)) return;
        lock (_lifecycle) _pausedPortalSince.Remove(ssid);
    }

    public event EventHandler<EngineEventArgs>? EngineEvent;
    public event EventHandler<CheckCompletedEventArgs>? CheckCompleted;
    public event EventHandler<ProfileRecoveryResultEventArgs>? ProfileRecoveryResult;

    /// <summary>Raised whenever IsMonitoring / IsChecking / NextCheckAt change.</summary>
    public event EventHandler? StateChanged;

    /// <summary>Starts periodic monitoring. Does not run an immediate check — call <see cref="CheckNowAsync"/>.</summary>
    public void Start(TimeSpan? initialDelay = null)
    {
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (IsMonitoring) return;
            IsMonitoring = true;
            _resumeNotBefore = initialDelay is { } delay && delay > TimeSpan.Zero ? _time.GetLocalNow().Add(delay) : null;
            _lastCheckHealthy = false;
            var generation = ++_generation;
            _timer = _time.CreateTimer(_ => OnTimerTick(generation), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            try { _networkSubscription = _networkChanges?.Subscribe(() => OnNetworkChanged(generation)); }
            catch (Exception ex) { Raise(EngineEventKind.CheckError, $"网络事件订阅失败，继续定时检测：{ex.Message}"); }
            UpdateSchedule();
        }
        Raise(EngineEventKind.MonitorStarted);
    }

    /// <summary>配置更新后重新安排下一轮；每轮完成时也读取最新周期。</summary>
    public void UpdateSchedule()
    {
        lock (_lifecycle)
        {
            if (_disposed || !IsMonitoring || IsChecking) return;
            var seconds = Math.Max(1, _policyProvider().CheckIntervalSeconds);
            var interval = TimeSpan.FromSeconds(_lastCheckHealthy ? seconds : Math.Min(seconds, 10));
            if (_networkChangeDue is { } due)
                interval = due > _time.GetLocalNow() ? due - _time.GetLocalNow() : TimeSpan.FromMilliseconds(1);
            if (_resumeNotBefore is { } notBefore && notBefore - _time.GetLocalNow() > interval)
                interval = notBefore - _time.GetLocalNow();
            NextCheckAt = _time.GetLocalNow().Add(interval);
            _timer?.Change(interval, Timeout.InfiniteTimeSpan);
        }
        OnStateChanged();
    }

    public void Stop()
    {
        lock (_lifecycle)
        {
            if (_disposed) return;
            StopCore();
        }
        Raise(EngineEventKind.MonitorStopped);
        OnStateChanged();
    }

    private void StopCore()
    {
        IsMonitoring = false;
        _generation++;
        _networkSubscription?.Dispose();
        _networkSubscription = null;
        _networkChangeDue = null;
        _resumeNotBefore = null;
        _lastPrimaryFailbackCheckAt = null;
        _timer?.Dispose();
        _timer = null;
        NextCheckAt = null;
        _activeCheck?.Cancel();
        _computerRestart?.Clear();
    }

    private void OnNetworkChanged(long generation)
    {
        lock (_lifecycle)
        {
            if (_disposed || !IsMonitoring || generation != _generation) return;
            _networkChangeDue ??= _time.GetLocalNow().AddSeconds(1);
            UpdateSchedule();
        }
    }

    private void OnTimerTick(long generation) => _ = RunTimerCheckAsync(generation);

    private async Task RunTimerCheckAsync(long generation)
    {
        try
        {
            Task check;
            lock (_lifecycle)
            {
                if (_disposed || !IsMonitoring || generation != _generation || IsChecking || NextCheckAt is null) return;
                var now = _time.GetLocalNow();
                if (NextCheckAt > now)
                {
                    // 单次定时回调可能提前或遇到时钟回拨，必须保留剩余等待。
                    var remaining = NextCheckAt.Value - now;
                    _timer?.Change(remaining < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : remaining, Timeout.InfiniteTimeSpan);
                    return;
                }
                check = RunCheckAsync(_lastCheckHealthy && _networkChangeDue is null);
            }
            await check;
        }
        catch (Exception ex)
        {
            // 定时回调必须观察异常，停止/销毁与回调交错也不能产生未观察任务。
            try { Raise(EngineEventKind.CheckError, ex.Message); } catch { }
        }
    }

    /// <summary>运行一轮检测与恢复；并发请求直接返回。</summary>
    public Task CheckNowAsync(CancellationToken cancellationToken = default) => RunCheckAsync(false, cancellationToken);

    private async Task RunCheckAsync(bool lightweight, CancellationToken cancellationToken = default)
    {
        CancellationTokenSource active;
        long generation;
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            if (!_checkLock.Wait(0)) return;
            active = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _activeCheck = active;
            generation = _generation;
            IsChecking = true;
            _networkChangeDue = null;
            _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            NextCheckAt = null;
        }
        var roundDeadline = _time.GetUtcNow().Add(CheckTimeout);
        using var deadline = new CancellationTokenSource(CheckTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(active.Token, deadline.Token);
        var token = linked.Token;
        var reportRecorded = false;
        try
        {
            OnStateChanged();
            var policy = _policyProvider();
            ConnectivityReport? report = lightweight ? await TryLightweightCheckAsync(policy, token) : null;
            string? adapterName = null;
            var round = CaptureRound(null);
            WifiAdapterDiagnostics? wifiDiagnostics = null;
            using var probeDeadline = new CancellationTokenSource(FullProbeTimeout);
            using var probeCancellation = CancellationTokenSource.CreateLinkedTokenSource(token, probeDeadline.Token);
            var probeToken = probeCancellation.Token;
            try
            {
                if (report?.Ok != true)
                {
                    wifiDiagnostics = await _wifi.GetAdapterDiagnosticsAsync(probeToken).WaitAsync(probeToken);
                    policy = _policyProvider();
                    // 续试轮只读设备状态，不能借助初始诊断绕过完整恢复冷却。
                    if (_lastBackupSwitchAt is null || !policy.EnableAutoSwitch ||
                        RecoveryPlanner.Evaluate(policy, false, IsMonitoring, _failureStreak,
                        _lastRecoveryAttemptAt, _time.GetLocalNow()).Kind != RecoveryDecisionKind.CooldownActive)
                        wifiDiagnostics = await EnableWifiIfNeededAsync(wifiDiagnostics, probeToken);
                    adapterName = wifiDiagnostics.AdapterName;
                    var connection = await ReadConnectionAsync(probeToken);
                    round = CaptureRound(connection);
                    report = await CheckWifiAsync(wifiDiagnostics, probeToken, connection);
                }
            }
            catch (OperationCanceledException) when (probeDeadline.IsCancellationRequested && !token.IsCancellationRequested)
            {
                Raise(EngineEventKind.CheckError, "完整网络探测超过时限");
                report = new ConnectivityReport { State = NetworkState.Failed, Summary = "完整网络探测超过时限" };
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                // 探针自身异常仍累计失败，允许后续轻恢复，不能据此推断设备损坏。
                Raise(EngineEventKind.CheckError, ex.Message);
                report = new ConnectivityReport { State = NetworkState.Failed, Summary = ex.Message };
            }
            lock (_lifecycle)
            {
                token.ThrowIfCancellationRequested();
                if (generation != _generation) throw new OperationCanceledException("监控生命周期已改变。", token);
                _lastCheckHealthy = report.Ok;
                _failureStreak = report.Ok || report.WifiQueryFailed ? 0 : _failureStreak + 1;
                if (report.Ok) _failedRecoveryRounds = 0;
                if (IsMonitoring) _computerRestart?.Observe(report.State, wifiDiagnostics, _time.GetUtcNow());
                reportRecorded = true;
            }
            if (report.Ok)
            {
                ResetBackupRetry();
                _previousSwitchFailures.Clear();
                if (!report.IsLightweight) RememberVerifiedWifi(report.CurrentSsid);
            }
            ObserveReport(report);
            CheckCompleted?.Invoke(this, new CheckCompletedEventArgs(report, _failureStreak));
            token.ThrowIfCancellationRequested();
            if (report.WifiQueryFailed) return;
            policy = _policyProvider();
            try
            {
                await TryRecoverIfNeededAsync(round, policy, report, adapterName, wifiDiagnostics, roundDeadline, token);
                if (round.BlockedWifiFailurePolicy is { } blockedPolicy)
                    await VerifyBlockedWifiFailureAsync(round, blockedPolicy, token);
            }
            catch (OperationCanceledException)
            {
                round.Outcome = deadline.IsCancellationRequested && !active.IsCancellationRequested
                    ? RecoveryOutcome.TimedOut : RecoveryOutcome.Cancelled;
                throw;
            }
            catch (Exception ex)
            {
                round.Outcome = ex is TimeoutException ? RecoveryOutcome.TimedOut : RecoveryOutcome.Inconclusive;
                throw;
            }
            finally
            {
                if (round.Started) CompleteRecovery(round, report);
            }
            if (_computerRestart is not null && IsMonitoring)
            {
                var final = round.Latest ?? report;
                if (final.State != NetworkState.AdapterFault || round.Outcome is RecoveryOutcome.Inconclusive
                    or RecoveryOutcome.Cancelled or RecoveryOutcome.TimedOut)
                    _computerRestart.Clear();
                else
                    await _computerRestart.EvaluateAsync(_wifi, _commands, _time, _failureStreak,
                        CheckWiredInternetHealthyAsync, token, active.Token);
            }
            if (report.Ok && IsMonitoring && !policy.IsRecoverySuppressed(_time.GetLocalNow(), out _))
            {
                await TryPrimaryWifiFailbackIfDueAsync(round, policy, report.CurrentSsid, token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _computerRestart?.Clear();
            if (deadline.IsCancellationRequested && !active.IsCancellationRequested)
            {
                lock (_lifecycle)
                {
                    if (generation == _generation)
                    {
                        _lastCheckHealthy = false;
                        if (!reportRecorded) _failureStreak++;
                    }
                }
                Raise(EngineEventKind.CheckError, "本轮检测与恢复超过总时限");
            }
        }
        catch (OperationCanceledException)
        {
            _computerRestart?.Clear();
            throw;
        }
        catch (Exception ex)
        {
            _computerRestart?.Clear();
            lock (_lifecycle)
            {
                if (generation == _generation && !active.IsCancellationRequested)
                {
                    _lastCheckHealthy = false;
                    if (!reportRecorded) _failureStreak++;
                }
            }
            Raise(EngineEventKind.CheckError, ex.Message);
        }
        finally
        {
            lock (_lifecycle)
            {
                _activeCheck = null;
                active.Dispose();
                IsChecking = false;
                _checkLock.Release();
            }
            UpdateSchedule();
            OnStateChanged();
        }
    }

    private async Task<ConnectivityReport?> TryLightweightCheckAsync(MonitorPolicy policy, CancellationToken token)
    {
        // 轻量超时后完整诊断仍有独立预算，不依据轻量失败直接执行恢复。
        using var deadline = new CancellationTokenSource(FullProbeTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
        try
        {
            return await _tester.RunLightweightCheckAsync(policy, linked.Token).WaitAsync(linked.Token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Raise(EngineEventKind.CheckError, $"轻量检测异常或超时，转为完整诊断：{ex.Message}");
            return null;
        }
    }

    private async Task TryRecoverIfNeededAsync(RecoveryRound round, MonitorPolicy policy, ConnectivityReport report, string? adapterName,
        WifiAdapterDiagnostics? wifiDiagnostics, DateTimeOffset roundDeadline, CancellationToken cancellationToken)
    {
        var decision = RecoveryPlanner.Evaluate(
            policy, report.Ok, IsMonitoring, _failureStreak, _lastRecoveryAttemptAt, _time.GetLocalNow());
        var explicitPnpFault = RecoveryPlanner.IsExplicitPnpDeviceFault(report.State, wifiDiagnostics);

        if (decision.Kind == RecoveryDecisionKind.CooldownActive)
        {
            var latest = _policyProvider();
            var targetRounds = explicitPnpFault ? 1 : latest.HighRiskAfterFailedRounds;
            var willEscalate = latest.EnableHighRiskRecovery && RecoveryPlanner.IsDeviceLayerFailure(report.State);
            Raise(EngineEventKind.RecoveryCooldownActive, decision.CooldownRemaining, _failedRecoveryRounds, targetRounds, willEscalate);
            latest = _policyProvider();
            decision = RecoveryPlanner.Evaluate(latest, false, IsMonitoring, _failureStreak, _lastRecoveryAttemptAt, _time.GetLocalNow());
            if (RecoveryPlanner.ShouldRetryBackupSwitch(decision, latest, _lastBackupSwitchAt,
                _time.GetLocalNow(), BackupSwitchRetryInterval, explicitPnpFault))
            {
                round.Started = true;
                round.Retry = true;
                await TrySwitchWifiAsync(round, report.CurrentSsid, cancellationToken, new(StringComparer.Ordinal),
                    roundDeadline, retry: true);
            }
            return;
        }

        if (decision.Kind != RecoveryDecisionKind.Proceed)
        {
            return;
        }

        round.Started = true;
        if (policy.IsRecoverySuppressed(_time.GetLocalNow(), out var suppressReason))
        {
            round.Outcome = RecoveryOutcome.Suppressed;
            Raise(EngineEventKind.RecoverySuppressedByMaintenanceOrPause, suppressReason);
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        await AttemptRecoveryAsync(round, report, adapterName, wifiDiagnostics, roundDeadline, cancellationToken);
    }

    private async Task AttemptRecoveryAsync(RecoveryRound round, ConnectivityReport report, string? adapterName,
        WifiAdapterDiagnostics? wifiDiagnostics, DateTimeOffset roundDeadline, CancellationToken cancellationToken)
    {
        var currentSsid = report.CurrentSsid;
        var attempted = false;
        var portalAttempted = new HashSet<string>(StringComparer.Ordinal);
        var skipCurrentReconnect = false;
        var explicitPnpFault = RecoveryPlanner.IsExplicitPnpDeviceFault(report.State, wifiDiagnostics);
        Raise(EngineEventKind.RecoveryStarted, _failureStreak);
        if (!ActionAllowed(round, cancellationToken)) return;
        var policy = _policyProvider();
        ResetBackupRetry();

        var dnsRetested = false;
        if (policy.EnableDnsFlush && report.State == NetworkState.DnsIssue)
        {
            attempted = true;
            Raise(EngineEventKind.RecoveryDnsFlush);
            if (!await ConfirmRouteAsync(round, cancellationToken)
                || !ActionAllowed(round, cancellationToken, p => p.EnableDnsFlush)) return;
            var queryFailed = false;
            var dnsRecovered = await TryRecoveryStepAsync(round, async () =>
            {
                Task<SystemCommandResult> command;
                MarkAction(round);
                try { command = _commands.RunAsync("ipconfig.exe", ["/flushdns"], cancellationToken); }
                finally { RecordIssued(round, IncidentStepKind.ActionStarted, "DNS", "刷新 DNS 缓存"); }
                var result = await command.WaitAsync(cancellationToken);
                Raise(EngineEventKind.RecoveryDnsFlushCompleted, result.Ok, result.ExitCode, result.Output);
                if (!result.Ok) return false;
                var diagnostics = await _wifi.GetAdapterDiagnosticsAsync(cancellationToken).WaitAsync(cancellationToken);
                var before = await ReadConnectionAsync(cancellationToken);
                var retest = await ProbeAsync(diagnostics, cancellationToken, before);
                if (!SameRoute(round.Route, before) || !await ConfirmRouteAsync(round, cancellationToken))
                {
                    Observe(IncidentStepKind.Inconclusive, currentSsid, "刷新 DNS 后出口已改变或未知", retest);
                    round.Stopped = true;
                    round.Outcome = RecoveryOutcome.Inconclusive;
                    return false;
                }
                dnsRetested = true;
                queryFailed = retest.WifiQueryFailed;
                AcceptSample(round, retest, afterAction: true);
                return retest.Ok;
            }, cancellationToken);
            if (dnsRecovered || queryFailed || round.Stopped) return;
        }

        if (!dnsRetested && report.State == NetworkState.DnsIssue && !string.IsNullOrWhiteSpace(currentSsid) &&
            report.Probes.Any(probe => probe.Name == "Gateway ping" && probe.Ok))
        {
            var connectionUnknown = false;
            var dnsRecheckRecovered = await TryRecoveryStepAsync(round, async () =>
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
                var token = linked.Token;
                try
                {
                    connectionUnknown = true;
                    var before = await _wifi.GetConnectionInfoAsync(token).WaitAsync(token);
                    connectionUnknown = !SameRoute(round.Route, before) || !RecoveryPlanner.SsidEquals(before.Ssid, currentSsid);
                    if (connectionUnknown)
                    {
                        StopRecovery(round, "DNS 复测前出口发生变化或未知。");
                        return false;
                    }
                    var diagnostics = await _wifi.GetAdapterDiagnosticsAsync(token).WaitAsync(token);
                    var retest = await CheckWifiAsync(diagnostics, token, before);
                    connectionUnknown = true;
                    var after = await _wifi.GetConnectionInfoAsync(token).WaitAsync(token);
                    connectionUnknown = !SameRoute(before, after);
                    if (connectionUnknown)
                    {
                        Observe(IncidentStepKind.Inconclusive, currentSsid, "DNS 复测期间出口变化", retest);
                        StopRecovery(round, "DNS 复测期间出口发生变化或未知。");
                        return false;
                    }
                    // 未刷新或刷新命令失败后自愈不能记作命令修复。
                    AcceptSample(round, retest, afterAction: false);
                    return retest.Ok;
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    round.Outcome = RecoveryOutcome.TimedOut;
                    Raise(EngineEventKind.CheckError, "原 Wi-Fi DNS 与公网复测超时。");
                    return false;
                }
            }, cancellationToken);
            if (dnsRecheckRecovered) return;
            if (connectionUnknown)
            {
                Raise(EngineEventKind.CheckError, "DNS 复测时无法确认无线连接，暂缓切换。");
                return;
            }
        }

        if (_portalAuthenticator is not null
            && !string.IsNullOrWhiteSpace(currentSsid)
            && report.PortalEvidence != PortalEvidence.None
            && !IsSsidCoolingDown(currentSsid))
        {
            var currentProfile = _profilesProvider().FirstOrDefault(p => RecoveryPlanner.SsidEquals(p.Ssid, currentSsid));
            if (currentProfile is { IsRecoveryCandidate: true } && AllowsAutomaticConnection(currentSsid)
                && CanAttemptPortalAuth(currentProfile) && portalAttempted.Add(currentSsid))
            {
                var hasBackup = _policyProvider().EnableAutoSwitch
                    && RecoveryPlanner.OrderSwitchCandidates(_profilesProvider(), currentSsid).Any(p => !IsSsidCoolingDown(p.Ssid));
                var remaining = roundDeadline - _time.GetUtcNow();
                var reserved = hasBackup ? BackupSwitchReserveBudget : TimeSpan.Zero;
                var available = remaining - reserved;
                var subTimeout = available < PortalAuthTimeout ? available : PortalAuthTimeout;

                if (subTimeout > TimeSpan.Zero)
                {
                    attempted = true;
                    var (portalRecovered, pauseOrStopCurrent) = await TryPortalAuthenticateAndVerifyAsync(
                        round, currentProfile, report, subTimeout, cancellationToken, round.Route);
                    if (portalRecovered || round.Stopped) return;
                    skipCurrentReconnect = pauseOrStopCurrent || _policyProvider().EnableAutoSwitch;
                }
                else
                {
                    Raise(EngineEventKind.CheckError, $"跳过“{currentSsid}”原地认证：需为备用 Wi-Fi 切换保留恢复预算。");
                }
            }
        }

        if (!skipCurrentReconnect && _policyProvider().EnableCurrentWifiReconnect && !string.IsNullOrWhiteSpace(currentSsid)
            && round.Origin is { Eligible: true } origin && NetshWifiClient.IsExactName(origin.ProfileName)
            && AllowsAutomaticConnection(currentSsid) && !IsSsidCoolingDown(currentSsid))
        {
            attempted = true;
            Raise(EngineEventKind.RecoveryReconnectCurrent, currentSsid);
            var reconnected = await TryRecoveryStepAsync(round,
                () => ReconnectCurrentAsync(round, portalAttempted, roundDeadline, cancellationToken), cancellationToken);
            if (round.Stopped || !round.Issued) return;
            if (reconnected) return;
            PublishProfileResult(currentSsid, false);
        }

        bool? nearbyNetworks = null;
        if (_policyProvider().EnableAutoSwitch && !explicitPnpFault)
        {
            var switched = await TrySwitchWifiAsync(round, currentSsid, cancellationToken, portalAttempted, roundDeadline);
            nearbyNetworks = switched.NearbyNetworks;
            attempted |= switched.Attempted;
            if (switched.Connected || round.Stopped) return;
        }

        if (!ActionAllowed(round, cancellationToken)) return;
        // 已正常完成的空扫描仍需节流，动作前因撤权或换网中止则不占冷却。
        if (!round.Issued) lock (_lifecycle) _lastRecoveryAttemptAt = _time.GetLocalNow();
        policy = _policyProvider();
        var fastTrackHighRisk = RecoveryPlanner.ShouldFastTrackHighRisk(policy, report.State, wifiDiagnostics, attempted);
        if (fastTrackHighRisk)
        {
            Observe(IncidentStepKind.ActionResult, adapterName,
                $"检测到明确无线设备故障（PnP 代码 {wifiDiagnostics?.ProblemCode}），跳过低风险切网并立即评估高风险设备恢复。");
        }
        else if (!attempted && (!policy.EnableHighRiskRecovery || !RecoveryPlanner.IsDeviceLayerFailure(report.State)))
        {
            var noActionReason = explicitPnpFault
                ? $"无线设备存在 PnP 代码 {wifiDiagnostics?.ProblemCode} 故障，且未开启高风险设备恢复"
                : null;
            if (noActionReason is not null) Raise(EngineEventKind.RecoveryNoActionsEnabled, noActionReason);
            else Raise(EngineEventKind.RecoveryNoActionsEnabled);
        }

        if (report.State == NetworkState.WifiDisconnected && policy.EnableHighRiskRecovery)
        {
            // 手动管理连接时也只读扫描，避免普通的热点离开范围触发设备重启。
            if (nearbyNetworks is null)
            {
                var scan = await ScanRecoveryWifiAsync(cancellationToken);
                nearbyNetworks = scan.Status == WifiScanStatus.Completed && scan.Networks.Count > 0;
            }
            if (nearbyNetworks == true)
            {
                _failedRecoveryRounds = 0;
                var wired = await CheckWiredInternetHealthyAsync(_policyProvider(), cancellationToken);
                if (wired.Healthy || !round.Issued) round.Outcome ??= RecoveryOutcome.Suppressed;
                if (wired.Healthy) Raise(EngineEventKind.RecoverySuppressedByHealthyEthernet, wired.AdapterName ?? "Ethernet");
                Observe(IncidentStepKind.ActionResult, null, "无线扫描正常且附近仍有热点，暂缓设备重启。");
                return;
            }
        }
        // 门槛判断包含当前这轮。被拦截的动作不能先行增加失败计数。
        await TryHighRiskRecoveryAsync(round, report, wifiDiagnostics, fastTrackHighRisk, cancellationToken);
        if (round.Outcome is not (RecoveryOutcome.Recovered or RecoveryOutcome.Suppressed)
            && (round.Issued || round.AwaitingDeviceThreshold))
            _failedRecoveryRounds++;
    }

    private async Task TryHighRiskRecoveryAsync(RecoveryRound round, ConnectivityReport report, WifiAdapterDiagnostics? original,
        bool fastTrackExplicitFault, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!RecoveryPlanner.IsDeviceLayerFailure(report.State)) return;
        // 代码 22 仅走显式允许的设备启用流程，不能借通用设备恢复绕过用户禁用。
        if (original?.ProblemCode == 22)
        {
            StopRecovery(round, "设备处于管理禁用状态，未执行高风险重启。", RecoveryOutcome.Suppressed);
            return;
        }
        MonitorPolicy? ReadPolicy()
        {
            var current = _highRiskPolicy();
            if (current is not null && !current.IsRecoverySuppressed(_time.GetLocalNow(), out _)) return current;
            if (!round.Issued) round.Outcome ??= RecoveryOutcome.Suppressed;
            return null;
        }
        var policy = ReadPolicy();
        if (policy is null) return;
        if (policy.PreferEthernetWhenHealthy)
        {
            var wired = await CheckWiredInternetHealthyAsync(policy, cancellationToken);
            if (wired.Healthy)
            {
                round.Outcome ??= RecoveryOutcome.Suppressed;
                Raise(EngineEventKind.RecoverySuppressedByHealthyEthernet, wired.AdapterName ?? "Ethernet");
                return;
            }
            policy = ReadPolicy();
            if (policy is null) return;
        }
        var decision = RecoveryPlanner.EvaluateHighRisk(policy, _failedRecoveryRounds + 1, _lastHighRiskAt, _time.GetLocalNow(),
            isExplicitDeviceFault: fastTrackExplicitFault, activePolicy: _policyProvider());
        if (decision.Kind == HighRiskDecisionKind.CooldownActive)
        {
            if (!round.Issued) round.Outcome = RecoveryOutcome.BudgetDenied;
            Raise(EngineEventKind.HighRiskCooldownActive, decision.CooldownRemaining);
            return;
        }

        if (decision.Kind != HighRiskDecisionKind.Proceed)
        {
            round.AwaitingDeviceThreshold = decision.Kind == HighRiskDecisionKind.BelowRounds;
            return;
        }

        // 轻恢复可能已经改变关联状态；升级必须依据此刻的完整探测。
        // 验证异常直接终止本轮，不能把未知结果当成设备故障。
        var diagnostics = await _wifi.GetAdapterDiagnosticsAsync(cancellationToken).WaitAsync(cancellationToken);
        var retest = await ProbeDeviceAsync(round, diagnostics, round.Issued, cancellationToken);
        if (retest is null || !RecoveryPlanner.IsDeviceLayerFailure(retest.State)) return;
        report = retest;
        var freshExplicitPnpFault = RecoveryPlanner.IsExplicitPnpDeviceFault(report.State, diagnostics);
        if (diagnostics.ProblemCode == 22 || fastTrackExplicitFault && !freshExplicitPnpFault)
        {
            StopRecovery(round, "设备故障状态已变化，等待下一次完整检测。");
            return;
        }
        var fault = freshExplicitPnpFault ? DeviceFaultIdentity.From(diagnostics) : null;
        if (freshExplicitPnpFault && (fault is null || !fault.Matches(original)))
        {
            StopRecovery(round, "明确设备故障的实例或错误码已变化，等待下一次完整检测。");
            return;
        }
        if (diagnostics.HardwareRadioOn == false || await DeferRestartForNearbyWifiAsync(report, cancellationToken)) return;
        var previousAttempt = _lastHighRiskAt;
        var target = fault?.InstanceId ?? diagnostics.AdapterName;

        // 明确 PnP 故障优先处理实例。先固定候选范围，每项准备时、回调后和发令前均复核最新策略。
        policy = ReadPolicy();
        if (policy is null) return;
        var now = _time.GetLocalNow();
        string[] order = fault is null ? ["WlanService", "Adapter"] : ["Adapter", "WlanService"];
        var active = _policyProvider();
        var planned = order.Where(action => RecoveryPlanner.AllowsHighRiskAction(policy, action, now)
            && RecoveryPlanner.AllowsHighRiskAction(active, action, now)).ToArray();
        if (planned.Length == 0) round.Outcome = round.BlockedOutcome;
        foreach (var action in planned)
        {
            if (action == "Adapter" && string.IsNullOrWhiteSpace(target)) continue;
            if (await RunHighRiskActionAsync(round, previousAttempt, report, target, action, fault, cancellationToken))
                return;
        }
    }

    private async Task<bool> DeferRestartForNearbyWifiAsync(ConnectivityReport report, CancellationToken token)
    {
        if (report.State != NetworkState.WifiDisconnected) return false;
        var scan = await ScanRecoveryWifiAsync(token);
        if (scan.Status != WifiScanStatus.Completed || scan.Networks.Count == 0) return false;
        _failedRecoveryRounds = 0;
        Observe(IncidentStepKind.ActionResult, null, "复测时已发现附近热点，暂缓设备重启。");
        return true;
    }

    /// <summary>执行高风险动作后重新检测；网络恢复或已只剩上游故障时终止设备升级。</summary>
    private sealed class RecoveryGuardChangedException : Exception;

    private async Task<bool> RunHighRiskActionAsync(
        RecoveryRound round,
        DateTimeOffset? previousAttempt,
        ConnectivityReport reportBefore,
        string? targetAdapter,
        string action,
        DeviceFaultIdentity? fault,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var isExplicitDeviceFault = fault is not null;
        bool Allowed(MonitorPolicy? current, DateTimeOffset? persisted = null)
        {
            var now = _time.GetLocalNow();
            var active = _policyProvider();
            var last = previousAttempt is null || persisted > previousAttempt ? persisted : previousAttempt;
            return IsMonitoring && RecoveryPlanner.AllowsHighRiskAction(active, action, now)
                && RecoveryPlanner.AllowsHighRiskAction(current, action, now)
                && RecoveryPlanner.EvaluateHighRisk(current!, _failedRecoveryRounds + 1, last, now,
                    isExplicitDeviceFault, active).Kind == HighRiskDecisionKind.Proceed;
        }
        var policy = _highRiskPolicy();
        if (policy is null || !Allowed(policy))
        {
            round.Outcome = round.BlockedOutcome;
            return true;
        }
        Raise(EngineEventKind.HighRiskActionStarted, action);
        cancellationToken.ThrowIfCancellationRequested();
        policy = _highRiskPolicy();
        if (policy is null || !Allowed(policy))
        {
            round.Outcome = round.BlockedOutcome;
            Observe(IncidentStepKind.ActionResult, action, "未执行：恢复策略或授权已变更。");
            return true;
        }
        async Task VerifyDeviceAsync(CancellationToken token)
        {
            WifiAdapterDiagnostics? current;
            try { current = await _wifi.GetAdapterDiagnosticsAsync(token).WaitAsync(token); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is not OutOfMemoryException) { current = null; }
            var unchanged = fault?.Matches(current) ?? (current is not null && current.HardwareRadioOn != false
                && current.ProblemCode is null or 0 && string.Equals(current.AdapterName, targetAdapter, StringComparison.OrdinalIgnoreCase));
            if (unchanged) return;
            StopRecovery(round, "执行前无法确认同一设备仍报告原故障，停止本轮升级。");
            throw new RecoveryGuardChangedException();
        }

        async Task VerifyBeforeCommand(CancellationToken token, DateTimeOffset? persisted)
        {
            // 设备查询和有线探测都可能耗时。探测前后均须确认设备未更换、未禁用且原故障仍在。
            await VerifyDeviceAsync(token);
            var latest = _highRiskPolicy();
            var ethernet = latest?.PreferEthernetWhenHealthy == true ? latest : _policyProvider();
            var checkedWired = ethernet.PreferEthernetWhenHealthy;
            if (checkedWired)
            {
                var wired = await CheckWiredInternetHealthyAsync(ethernet, token).WaitAsync(token);
                if (wired.Healthy)
                {
                    Raise(EngineEventKind.RecoverySuppressedByHealthyEthernet, wired.AdapterName ?? "Ethernet");
                    // 已知有线可以上网，不能根据无线复测发送“公网尚未恢复”的告警。
                    StopRecovery(round, "执行前发现健康有线出口。", round.Outcome ?? RecoveryOutcome.Suppressed);
                    throw new RecoveryGuardChangedException();
                }
                await VerifyDeviceAsync(token);
            }
            // 无线接口完全消失时，仍可依据独立的 PnP 实例和故障码恢复。其余情形要求确认尚未关联。
            var connection = await ReadConnectionAsync(token);
            if (connection.Connected || fault is null && !connection.ReadSucceeded)
            {
                StopRecovery(round, "执行前无线接口已连接或无法确认，停止本轮升级。");
                throw new RecoveryGuardChangedException();
            }
            var final = _highRiskPolicy();
            var blocked = round.BlockedOutcome;
            if (!Allowed(final, persisted) || !ActionAllowed(round, token, deniedOutcome: blocked)
                || !checkedWired && (final!.PreferEthernetWhenHealthy || _policyProvider().PreferEthernetWhenHealthy))
            {
                StopRecovery(round, "执行前恢复授权发生变化。", blocked);
                throw new RecoveryGuardChangedException();
            }
            token.ThrowIfCancellationRequested();
            _computerRestart?.BeginAttempt(action);
        }
        var issued = false;
        void Dispatched()
        {
            issued = true;
            MarkAction(round);
            lock (_lifecycle) _lastHighRiskAt = _time.GetLocalNow();
            RecordIssued(round, IncidentStepKind.ActionStarted, action, "已请求重启网络组件");
        }
        void PublishAction(bool? commandOk, ConnectivityReport? after) =>
            Raise(EngineEventKind.HighRiskActionCompleted,
                action, commandOk, after?.Ok, reportBefore.State.ToString(), after?.State.ToString(), after?.CurrentSsid);
        SystemCommandResult commandResult;
        try
        {
            // 服务内部会在取消后执行有独立时限的必要收尾；完成前继续持有检查锁。
            commandResult = await _highRisk.RestartVerifiedAsync(action, targetAdapter,
                RecoveryPlanner.HighRiskCooldown(policy, _policyProvider()), VerifyBeforeCommand, cancellationToken, Dispatched);
        }
        catch (OperationCanceledException)
        {
            if (issued) PublishAction(null, null);
            throw;
        }
        catch (RecoveryGuardChangedException) { return true; }
        catch (RecoveryBudgetDeniedException denied)
        {
            // 动作没有发出：不等待、不复测，也不能发出“已执行”事件；下一项动作由各自的预算决定。
            if (!round.Issued) round.Outcome = RecoveryOutcome.BudgetDenied;
            ReportBudgetDenied(action, denied.Reservation);
            return false;
        }
        catch (Exception ex)
        {
            Raise(EngineEventKind.CheckError, ex.Message);
            if (!issued)
            {
                StopRecovery(round, "设备恢复前的复核异常，未发出命令。",
                    ex is TimeoutException ? RecoveryOutcome.TimedOut : RecoveryOutcome.Inconclusive);
                // 本轮已经停止，不得继续预留下一个动作的预算。
                return true;
            }
            Observe(IncidentStepKind.ActionResult, action, "系统命令未确认执行，未记入恢复完成次数。");
            WifiAdapterDiagnostics fresh;
            ConnectivityReport? check = null;
            try
            {
                fresh = await _wifi.GetAdapterDiagnosticsAsync(cancellationToken).WaitAsync(cancellationToken);
                check = await ProbeDeviceAsync(round, fresh, false, cancellationToken);
            }
            finally { PublishAction(null, check); }
            if (check is null || !check.Ok) round.Outcome = ex is TimeoutException ? RecoveryOutcome.TimedOut : RecoveryOutcome.Inconclusive;
            return check is null || !RecoveryPlanner.IsDeviceLayerFailure(check.State) || fresh.HardwareRadioOn == false
                || (fault is null ? !string.Equals(targetAdapter, fresh.AdapterName, StringComparison.OrdinalIgnoreCase) : !fault.Matches(fresh))
                || (action == "WlanService" || isExplicitDeviceFault) && await DeferRestartForNearbyWifiAsync(check, cancellationToken);
        }
        Observe(IncidentStepKind.ActionResult, action, commandResult.Ok ? "系统命令执行成功" : $"系统命令退出码 {commandResult.ExitCode}");
        ConnectivityReport? reportAfter = null;
        WifiAdapterDiagnostics diagnostics;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await DelayAsync(HighRiskSettleDelay, cancellationToken);
            diagnostics = await _wifi.GetAdapterDiagnosticsAsync(cancellationToken).WaitAsync(cancellationToken);
            reportAfter = await ProbeDeviceAsync(round, diagnostics, commandResult.Ok, cancellationToken,
                commandResult.Ok && fault?.Matches(diagnostics) == true ? action : null);
        }
        finally
        {
            // 命令已返回。即使复测中断，也必须保留独立的设备动作记录和告警。
            PublishAction(commandResult.Ok, reportAfter);
        }
        if (reportAfter is null) return true;
        if (!reportAfter.Ok && commandResult.ExitCode == 124) round.Outcome = RecoveryOutcome.TimedOut;
        return reportAfter.Ok || !RecoveryPlanner.IsDeviceLayerFailure(reportAfter.State)
            || diagnostics.HardwareRadioOn == false
            || (fault is null ? !string.Equals(diagnostics.AdapterName, targetAdapter, StringComparison.OrdinalIgnoreCase) : !fault.Matches(diagnostics))
            || (action == "WlanService" || isExplicitDeviceFault) && await DeferRestartForNearbyWifiAsync(reportAfter, cancellationToken);
    }

    private void ReportBudgetDenied(string action, RecoveryBudgetReservation reservation)
    {
        if (reservation.Decision == RecoveryBudgetDecision.CoolingDown)
        {
            Observe(IncidentStepKind.ActionResult, action, "未执行：仍在持久化冷却期");
            Raise(EngineEventKind.HighRiskCooldownActive, reservation.Remaining);
            return;
        }
        var reason = reservation.Reason ?? "恢复预算不可用。";
        Observe(IncidentStepKind.ActionResult, action, $"未执行：{reason}");
        Raise(EngineEventKind.CheckError, reason);
    }

    private bool IsSsidCoolingDown(string ssid) =>
        _failedSsids.TryGetValue(ssid, out var until) && _time.GetUtcNow() < until;

    private void RecordProfileResult(string ssid, bool succeeded)
    {
        if (succeeded) _failedSsids.Remove(ssid);
        else _failedSsids[ssid] = _time.GetUtcNow().AddSeconds(Math.Max(0, _policyProvider().RecoveryCooldownSeconds));
    }

    private bool AllowsAutomaticConnection(string ssid)
    {
        if (_isExcluded?.Invoke(ssid) == true) return false;
        var profiles = _profilesProvider().ToArray();
        return !profiles.Any(p => p.Ssid == ssid)
            || WifiProfileAvailability.ConfiguredForRecovery(profiles).Any(p => p.Ssid == ssid);
    }

    private async Task<bool> ConnectAndValidateAsync(
        RecoveryRound round,
        WifiTarget target,
        TimeSpan timeout,
        CancellationToken token,
        HashSet<string>? portalAttempted = null,
        DateTimeOffset? roundDeadline = null,
        SwitchAttempt? attempt = null,
        bool alreadyRequested = false,
        Func<bool>? confirmPrimary = null)
    {
        token.ThrowIfCancellationRequested();
        var ssid = target.Ssid;
        if (round.Failback) round.Latest = null;
        if (!AllowsAutomaticConnection(ssid)) return StopRecovery(round, "自动连接资格已撤销。");
        // 已启动的连接操作必须收尾后才释放检查控制权，避免停止后延迟切网。
        var profile = _profilesProvider().FirstOrDefault(item => RecoveryPlanner.SsidEquals(item.Ssid, ssid));
        using var deadline = new CancellationTokenSource(timeout);
        using var validation = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
        var validationToken = validation.Token;
        try
        {
            var accepted = alreadyRequested;
            if (!alreadyRequested)
            {
                var adapter = round.Route?.AdapterName;
                if (!NetshWifiClient.IsExactName(adapter) || !WifiClient.IsRecoveryProfileName(target.ProfileName))
                    return StopRecovery(round, "无法确认原无线接口或系统配置，未切换网络。");
                var issued = false;
                bool BeforeWrite()
                {
                    validationToken.ThrowIfCancellationRequested();
                    if (confirmPrimary is not null ? !confirmPrimary()
                        : !ActionAllowed(round, validationToken, p => round.Failback ? p.EnablePrimaryFailback : p.EnableAutoSwitch, target))
                        return StopRecovery(round, "连接请求前策略或候选已变化。");
                    validationToken.ThrowIfCancellationRequested();
                    issued = true;
                    MarkAction(round);
                    round.Requested = target;
                    if (attempt is not null) attempt.Issued = true;
                    return true;
                }
                async Task<bool> ConfirmConnection(CancellationToken ct)
                {
                    // 没有被原生接口接受的请求不能作为出口已变化的依据。
                    round.Requested = null;
                    return await ConfirmRouteAsync(round, ct);
                }
                try
                {
                    accepted = await _wifi.ConnectForRecoveryAsync(adapter!, target.ProfileName, ssid, BeforeWrite,
                        ConfirmConnection, validationToken);
                }
                finally
                {
                    if (issued) RecordIssued(round, IncidentStepKind.SwitchAttempt, ssid,
                        round.Failback ? "回切主网络或回滚" : "尝试切换 Wi-Fi");
                }
                if (!accepted) round.Requested = null;
                if (round.Stopped) return false;
            }
            validationToken.ThrowIfCancellationRequested();
            if (!accepted)
            {
                var reason = _wifi.LastConnectionFailure ?? "系统未提供原因。";
                if (attempt is not null)
                {
                    attempt.Rejected = true;
                    attempt.Error = reason;
                }
                Observe(IncidentStepKind.ActionResult, ssid, $"连接请求失败：{reason}");
                Raise(EngineEventKind.CheckError, $"连接网络“{ssid}”的请求失败：{reason}");
                return false;
            }
            var associationRecorded = false;
            while (true)
            {
                if (attempt is not null) attempt.Stage = "等待关联";
                var connection = await WaitForSsidAsync(ssid, timeout, validationToken);
                if (connection is null) return false;
                if (!target.MatchesConnection(connection)
                    || round.Route is { AdapterName: not null } expected && !SameInterface(expected, connection))
                    return StopRecovery(round, "关联接口或 Windows 配置与请求的目标不同。");
                round.Route = connection;
                round.Requested = null;
                if (!associationRecorded)
                {
                    Observe(IncidentStepKind.WifiAssociated, ssid, connection.AdapterName);
                    associationRecorded = true;
                }
                if (attempt is not null) attempt.Stage = "接口诊断";
                var diagnostics = await _wifi.GetAdapterDiagnosticsAsync(validationToken).WaitAsync(validationToken);
                // 公网探测独立限时，仍受外层切换和整轮截止时间约束。
                if (attempt is not null) attempt.Stage = "公网复测";
                if (attempt is not null && roundDeadline <= _time.GetUtcNow())
                    throw new TimeoutException("切换预算耗尽，未开始公网复测。");
                var report = await ProbeAsync(diagnostics, token, connection);
                if (attempt is not null) attempt.Probe = report.State.ToString();
                token.ThrowIfCancellationRequested();
                if (report.Ok)
                {
                    if (attempt is not null) attempt.Stage = "出口复核";
                    var confirmed = await ReadConnectionAsync(token);
                    token.ThrowIfCancellationRequested();
                    if (attempt is not null && roundDeadline <= _time.GetUtcNow())
                        throw new TimeoutException("出口复核超过切换预算。");
                    var sameRoute = SameRoute(connection, confirmed);
                    if (sameRoute)
                    {
                        RememberVerifiedWifi(ssid);
                        AcceptSample(round, report, afterAction: true, ssid);
                    }
                    else
                    {
                        Observe(IncidentStepKind.Inconclusive, ssid, "复测后出口已改变或未知", report);
                        round.Stopped = true;
                        round.Outcome = RecoveryOutcome.Inconclusive;
                    }
                    return sameRoute;
                }
                AcceptSample(round, report, afterAction: false);

                if (report.PortalEvidence != PortalEvidence.None
                    && _portalAuthenticator is not null
                    && profile is not null
                    && CanAttemptPortalAuth(profile)
                    && (portalAttempted is null || portalAttempted.Add(ssid)))
                {
                    var subTimeout = PortalAuthTimeout;
                    if (roundDeadline is { } rd)
                    {
                        var remaining = rd - _time.GetUtcNow();
                        if (remaining < subTimeout) subTimeout = remaining;
                    }
                    if (subTimeout > TimeSpan.Zero)
                    {
                        if (attempt is not null) attempt.Stage = "门户认证与复测";
                        var (portalRecovered, _) = await TryPortalAuthenticateAndVerifyAsync(
                            round, profile, report, subTimeout, token, connection);
                        if (attempt is not null && portalRecovered)
                        {
                            attempt.Probe = NetworkState.Healthy.ToString();
                        }
                        return portalRecovered;
                    }
                    return false;
                }

                // 连接建立期间接口状态及 SSID 可能短暂回落，明确的关闭或设备故障不等待。
                var canWaitForConnection = (report.State is NetworkState.Disconnected or NetworkState.WifiDisabled or NetworkState.WifiDisconnected)
                    && diagnostics.AdapterPresent && (diagnostics.ProblemCode is null or 0)
                    && diagnostics.HardwareRadioOn != false && diagnostics.SoftwareRadioOn != false;
                if (!canWaitForConnection)
                {
                    Observe(IncidentStepKind.ActionResult, ssid, $"已关联，公网验证失败：{report.State}，{report.Summary}");
                    Raise(EngineEventKind.CheckError, $"网络“{ssid}”连接后校验失败：{report.State}，{report.Summary}");
                    return false;
                }
                await DelayAsync(SsidPollInterval > TimeSpan.Zero ? SsidPollInterval : TimeSpan.FromMilliseconds(1), validationToken);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
        {
            round.Outcome = RecoveryOutcome.TimedOut;
            if (attempt is not null)
            {
                // 当候选超时已被剩余切换预算截短（timeout < WifiValidationTimeout）时，子定时器触发即代表整轮预算耗尽，避免与外层 window 定时器微小竞态导致多发下一条请求。
                attempt.BudgetExpired = roundDeadline is { } deadlineAt
                    && (_time.GetUtcNow() >= deadlineAt || timeout < WifiValidationTimeout);
                attempt.Error = _wifi.LastConnectionFailure ?? (attempt.BudgetExpired ? "切换预算耗尽" : "超时");
            }
            Observe(IncidentStepKind.ActionResult, ssid, "连接或公网验证超时");
            Raise(EngineEventKind.CheckError, $"网络“{ssid}”在 {timeout.TotalSeconds:g} 秒内未完成连接或公网验证。");
            return false;
        }
    }

    private bool CanAttemptPortalAuth(WifiProfile profile)
    {
        if (profile.PortalAuth is not { CanAutoAuthenticate: true } config) return false;
        lock (_lifecycle)
        {
            if (_pausedPortalSince.TryGetValue(profile.Ssid, out var paused))
            {
                if (config.CredentialId != paused.CredentialId || config.LastAuthenticatedAt is { } authAt && authAt > paused.Since)
                    _pausedPortalSince.Remove(profile.Ssid);
                else
                    return false;
            }
        }
        return true;
    }

    private async Task<(bool Recovered, bool ShouldSkipCurrentReconnect)> TryPortalAuthenticateAndVerifyAsync(
        RecoveryRound round,
        WifiProfile profile,
        ConnectivityReport report,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        WifiConnectionInfo? initialConnection = null)
    {
        var identity = WifiTarget.From(profile);
        var config = JsonSerializer.Deserialize<PortalAuthConfig>(JsonSerializer.Serialize(profile.PortalAuth!))!;
        static string Authorization(PortalAuthConfig value)
        {
            // 运行时统计可能还未持久化，不参与许可比较；配置新增字段默认参与。
            var node = JsonSerializer.SerializeToNode(value)!.AsObject();
            node.Remove(nameof(value.LastAuthenticatedAt));
            node.Remove(nameof(value.LastAttemptAt));
            node.Remove(nameof(value.LastFailureSummary));
            return node.ToJsonString();
        }
        var authorization = Authorization(config);
        bool SamePortal(IEnumerable<WifiProfile> profiles) =>
            profiles.Any(p => p.Ssid == identity.Ssid && p.PortalAuth is { CanAutoAuthenticate: true } portal
                && Authorization(portal) == authorization);
        var sanitizedOrigin = report.PortalSanitizedOrigin ?? config.AllowedOrigin;
        PortalCredential? credential = null;
        if (config.Mode == PortalAuthMode.CredentialsForm)
        {
            if (_portalCredentials is null
                || string.IsNullOrWhiteSpace(config.CredentialId)
                || !_portalCredentials.TryLoad(config.CredentialId, out credential)
                || credential is null)
            {
                Raise(EngineEventKind.RecoveryPortalAuthCompleted, profile.Ssid, PortalAuthOutcome.CredentialMissing.ToString(), "未能读取已保存的网页认证凭据。");
                return (false, true);
            }
        }

        var beforeConnection = initialConnection ?? await _wifi.GetConnectionInfoAsync(cancellationToken).WaitAsync(cancellationToken);
        if (!beforeConnection.ReadSucceeded || !beforeConnection.Connected || !RecoveryPlanner.SsidEquals(beforeConnection.Ssid, profile.Ssid))
        {
            Observe(IncidentStepKind.Inconclusive, profile.Ssid, "网页认证前无线连接已变化", report);
            return (false, true);
        }

        IPAddress.TryParse(report.Ipv4, out var wifiAddress);
        Raise(EngineEventKind.RecoveryPortalAuthStarted, identity.Ssid, sanitizedOrigin);
        async Task<bool> AuthorizeAsync(CancellationToken token)
        {
            var current = await ReadConnectionAsync(token);
            token.ThrowIfCancellationRequested();
            if (!SameRoute(beforeConnection, current) || !identity.MatchesConnection(current)
                || beforeConnection.Ipv4 is not null && current.Ipv4 != beforeConnection.Ipv4
                || current.Ipv4 is not null && wifiAddress is not null && current.Ipv4 != wifiAddress.ToString())
                return StopRecovery(round, "网页登录出口变化，未提交凭据。");
            if (!CanAttemptPortalAuth(profile))
                return StopRecovery(round, "网页自动认证已暂停。", RecoveryOutcome.Suppressed);
            return ActionAllowed(round, token, p => !round.Failback || p.EnablePrimaryFailback, identity, SamePortal,
                deniedOutcome: RecoveryOutcome.Suppressed);
        }
        if (!await AuthorizeAsync(cancellationToken)) return (false, true);

        using var authCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        authCts.CancelAfter(timeout);

        var submitted = 0;
        PortalAuthResult authResult;
        try
        {
            var request = new PortalAuthRequest(identity.Ssid, config, report.PortalEntryUri, wifiAddress, report.WifiInterfaceIndex)
            {
                AuthorizeSubmission = AuthorizeAsync,
                SubmissionStarted = () => Interlocked.Exchange(ref submitted, 1)
            };
            authResult = await _portalAuthenticator!.AuthenticateAsync(request, credential, authCts.Token);
            // 兼容只返回结果的认证器。打开页面、等待和受阻都不能算成已发出认证请求。
            if (authResult.Outcome is PortalAuthOutcome.Submitted or PortalAuthOutcome.CredentialsRejected or PortalAuthOutcome.AccountExpired)
                Interlocked.Exchange(ref submitted, 1);
            cancellationToken.ThrowIfCancellationRequested();
            if (authCts.IsCancellationRequested && authResult.Outcome == PortalAuthOutcome.Cancelled)
                authResult = new PortalAuthResult(PortalAuthOutcome.TimedOut, $"网页认证超过 {timeout.TotalSeconds:F0} 秒时限。", sanitizedOrigin);
            if (authResult.Outcome == PortalAuthOutcome.TimedOut) round.Outcome = RecoveryOutcome.TimedOut;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && authCts.IsCancellationRequested)
        {
            round.Outcome = RecoveryOutcome.TimedOut;
            authResult = new PortalAuthResult(PortalAuthOutcome.TimedOut, $"网页认证超过 {timeout.TotalSeconds:F0} 秒时限。", sanitizedOrigin);
        }
        finally
        {
            authCts.Cancel();
            if (Volatile.Read(ref submitted) != 0)
            {
                MarkAction(round);
                RecordIssued(round, IncidentStepKind.ActionStarted, identity.Ssid, "尝试 Wi-Fi 网页认证");
            }
        }

        Raise(EngineEventKind.RecoveryPortalAuthCompleted, identity.Ssid, authResult.Outcome.ToString(), authResult.Detail);
        if (authResult.Outcome == PortalAuthOutcome.AuthorizationChanged)
        {
            StopRecovery(round, "网页认证许可已变更。", RecoveryOutcome.Suppressed);
            return (false, true);
        }
        if (!SamePortal(_profilesProvider()))
        {
            StopRecovery(round, "网页认证期间配置发生变化，未将结果写入新配置。");
            return (false, true);
        }

        if (authResult.ShouldPause)
        {
            lock (_lifecycle) _pausedPortalSince[identity.Ssid] = (config.CredentialId, _time.GetUtcNow());
            Raise(EngineEventKind.RecoveryPortalAuthPaused, profile.Ssid, authResult.Detail, config.CredentialId);
            return (false, true);
        }

        if (authResult.Outcome is not (PortalAuthOutcome.Submitted or PortalAuthOutcome.AlreadyOnline))
        {
            return (false, true);
        }

        var diagnostics = await _wifi.GetAdapterDiagnosticsAsync(cancellationToken).WaitAsync(cancellationToken);
        var retest = await ProbeAsync(diagnostics, cancellationToken, beforeConnection);
        cancellationToken.ThrowIfCancellationRequested();

        var afterConnection = await ReadConnectionAsync(cancellationToken);
        var sameRoute = SameRoute(beforeConnection, afterConnection);

        if (!sameRoute)
        {
            Observe(IncidentStepKind.Inconclusive, identity.Ssid, "网页认证复测时无线出口已改变或断开", retest);
            round.Stopped = true;
            round.Outcome = RecoveryOutcome.Inconclusive;
            return (false, true);
        }

        if (!retest.Ok)
        {
            AcceptSample(round, retest, afterAction: false);
            Raise(EngineEventKind.CheckError, $"网络“{profile.Ssid}”网页认证后公网复测未通过：{retest.State}，{retest.Summary}");
            return (false, true);
        }

        cancellationToken.ThrowIfCancellationRequested();
        AcceptSample(round, retest, afterAction: round.Issued, round.Issued ? identity.Ssid : null);
        if (authResult.Outcome == PortalAuthOutcome.Submitted && SamePortal([profile]))
        {
            profile.PortalAuth!.LastAuthenticatedAt = _time.GetLocalNow();
            profile.PortalAuth.LastFailureSummary = null;
        }
        return (true, false);
    }

    private async Task<WifiAdapterDiagnostics> EnableWifiIfNeededAsync(WifiAdapterDiagnostics before, CancellationToken token)
    {
        var target = before.DeviceInstanceId ?? before.AdapterName;
        if (!IsMonitoring || string.IsNullOrWhiteSpace(target)) return before;
        bool Allowed()
        {
            bool Enabled(MonitorPolicy policy) => RecoveryPlanner.ShouldTryEnableWifi(policy, before)
                && !policy.IsRecoverySuppressed(_time.GetLocalNow(), out _);
            return Enabled(_policyProvider()) && (_recoverySettings is null
                || _recoverySettings() is { } saved && Enabled(saved.Policy));
        }

        if ((_lastAdapterEnableAttemptAt is { } last && _time.GetLocalNow() - last < AdapterEnableCooldown)
            || !Allowed()) return before;
        Raise(EngineEventKind.TryingEnableWifiAdapter, target);
        token.ThrowIfCancellationRequested();
        // 通知订阅方期间可能暂停恢复或撤销授权，跳过时不占用冷却。
        if (!IsMonitoring || !Allowed()) return before;
        token.ThrowIfCancellationRequested();
        var issued = false;
        var denied = false;
        bool BeforeWrite()
        {
            token.ThrowIfCancellationRequested();
            if (!IsMonitoring || !Allowed())
            {
                denied = true;
                return false;
            }
            token.ThrowIfCancellationRequested();
            if (!issued) _lastAdapterEnableAttemptAt = _time.GetLocalNow();
            issued = true;
            return true;
        }
        string? failure;
        WifiAdapterDiagnostics after;
        try
        {
            var accepted = await _wifi.TryEnableWifiAdapterAsync(target, BeforeWrite, token);
            if (issued) Observe(IncidentStepKind.ActionStarted, target, "尝试启用无线网卡");
            token.ThrowIfCancellationRequested();
            if (denied && !issued)
            {
                Observe(IncidentStepKind.Inconclusive, null, "启用无线接口前授权已变化，未发出命令。");
                return before;
            }
            failure = denied ? "启用过程中授权变化，已停止后续操作。" :
                accepted ? null : _wifi.LastAdapterEnableFailure ?? "启用命令未成功。";
            if (issued) await DelayAsync(AdapterEnableSettleDelay, token);
            after = await _wifi.GetAdapterDiagnosticsAsync(before.DeviceInstanceId, token).WaitAsync(token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            Raise(EngineEventKind.WifiAdapterEnableFailed, target, $"启用或复核异常，{ex.Message}");
            throw;
        }
        token.ThrowIfCancellationRequested();
        var verification = VerifyAdapterEnable(before, after);
        if (failure is null && verification is null)
        {
            Raise(EngineEventKind.WifiAdapterEnabled, target);
        }
        else
        {
            var reason = string.Join(" ", new[] { failure, verification }.OfType<string>());
            Raise(EngineEventKind.WifiAdapterEnableFailed, target, reason);
            Raise(EngineEventKind.CheckError, failure ?? verification);
        }
        return after;
    }

    private static string? VerifyAdapterEnable(WifiAdapterDiagnostics before, WifiAdapterDiagnostics after)
    {
        if (!after.AdapterPresent) return "复核未找到无线网卡。";
        if (after.ProblemCode is > 0) return $"复核仍有 PnP 代码 {after.ProblemCode}。";
        var sameTarget = before.DeviceInstanceId is { } instanceId
            ? string.Equals(instanceId, after.DeviceInstanceId, StringComparison.OrdinalIgnoreCase)
            : string.Equals(before.AdapterName, after.AdapterName, StringComparison.OrdinalIgnoreCase);
        if (!sameTarget)
            return "复核的无线接口与启用目标不一致。";
        if (after.AdapterEnabled == false) return "复核时接口管理状态仍为禁用。";
        if (after.AdapterEnabled is null) return $"复核时接口管理状态未知。{after.Detail}";
        if (after.HardwareRadioOn == false) return "复核时硬件无线电关闭。";
        if (after.SoftwareRadioOn == false) return "复核时软件无线电仍关闭。";
        if (before.SoftwareRadioOn == false && after.SoftwareRadioOn is null) return "复核时软件无线电状态未知。";
        return null;
    }

    private async Task<ConnectivityReport> CheckWifiAsync(WifiAdapterDiagnostics diagnostics,
        CancellationToken token, WifiConnectionInfo? connection = null)
    {
        connection ??= await ReadConnectionAsync(token);
        var policy = _policyProvider();
        if (connection.ReadSucceeded && connection.Connected && !string.IsNullOrWhiteSpace(connection.AdapterName)
            && !string.Equals(connection.AdapterName, diagnostics.AdapterName, StringComparison.OrdinalIgnoreCase))
        {
            // 两次读取间活动接口可能变化，不能把原接口的故障码或无线电状态套到新接口。
            diagnostics = new(connection.AdapterName, true, true, null, null, "已连接",
                "活动接口已变化，原接口的无线电及设备状态不适用。", AdapterEnabled: true);
        }
        // 明确的设备故障独立于关联查询。其余查询失败不能作为已断开或切换出口的证据。
        if (!connection.ReadSucceeded && diagnostics.ProblemCode is not > 0
            && diagnostics.AdapterEnabled != false && diagnostics.HardwareRadioOn != false && diagnostics.SoftwareRadioOn != false)
        {
            Raise(EngineEventKind.CheckError, "读取 Wi-Fi 连接状态失败，独立核验公网，暂停本次切换。");
            var independent = await TryLightweightCheckAsync(policy, token);
            return new ConnectivityReport
            {
                WifiQueryFailed = true, IsLightweight = true,
                State = independent?.Ok == true ? NetworkState.Healthy : NetworkState.Failed,
                Summary = independent?.Ok == true ? "无线连接状态未知，公网验证通过。" : "无线连接状态未知，无法确认公网状态。",
                Probes = independent?.Probes ?? [], Ipv4 = independent?.Ipv4, Gateway = independent?.Gateway,
                NetworkContext = independent?.NetworkContext, SampleStartedAt = independent?.SampleStartedAt
            };
        }
        var ssid = connection.ReadSucceeded && connection.Connected ? connection.Ssid : null;
        return await _tester.RunFullCheckAsync(policy, ssid, diagnostics, token).WaitAsync(token);
    }

    private async Task<ConnectivityReport> ProbeAsync(WifiAdapterDiagnostics diagnostics, CancellationToken token, WifiConnectionInfo? connection = null)
    {
        long generation;
        lock (_lifecycle)
        {
            token.ThrowIfCancellationRequested();
            generation = _generation;
        }
        using var deadline = new CancellationTokenSource(FullProbeTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
        try
        {
            var report = await CheckWifiAsync(diagnostics, linked.Token, connection);
            lock (_lifecycle)
            {
                token.ThrowIfCancellationRequested();
                if (generation != _generation) throw new OperationCanceledException("监控生命周期已改变。", token);
            }
            return report;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new TimeoutException("完整网络探测超过时限");
        }
    }

    private async Task<bool> TryRecoveryStepAsync(RecoveryRound round, Func<Task<bool>> action, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try { return await action(); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            round.Outcome = ex is TimeoutException ? RecoveryOutcome.TimedOut : RecoveryOutcome.Inconclusive;
            Raise(EngineEventKind.CheckError, ex.Message);
            return false;
        }
    }

    private async Task<WifiConnectionInfo?> WaitForSsidAsync(string ssid, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = _time.GetLocalNow().Add(timeout);
        while (_time.GetLocalNow() < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var connection = await _wifi.GetConnectionInfoAsync(cancellationToken).WaitAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (connection.ReadSucceeded && connection.Connected && RecoveryPlanner.SsidEquals(connection.Ssid, ssid))
                return connection;

            await DelayAsync(SsidPollInterval, cancellationToken);
        }

        return null;
    }

    private Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        return delay <= TimeSpan.Zero
            ? Task.CompletedTask
            : Task.Delay(delay, _time, cancellationToken);
    }

    private void Raise(EngineEventKind kind, params object?[] args)
    {
        EngineEvent?.Invoke(this, new EngineEventArgs(kind, args));
    }

    private void OnStateChanged()
    {
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        lock (_lifecycle)
        {
            if (_disposed) return;
            StopCore();
            _disposed = true;
            // 活跃检查仍需在 finally 释放信号量；不销毁其正在使用的锁。
        }
    }
}
