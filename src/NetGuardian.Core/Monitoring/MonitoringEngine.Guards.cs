using NetGuardian.Core.Models;
using NetGuardian.Core.Settings;
using NetGuardian.Core.Wifi;

namespace NetGuardian.Core.Monitoring;

public sealed partial class MonitoringEngine
{
    private readonly Func<AppSettings?>? _recoverySettings;

    // 监控和磁盘的候选需要分别满足条件。未入表的原连接可以软重连，但不能把刚移除的候选当成未入表。
    private sealed record WifiTarget(string Ssid, string ProfileName, bool Configured, bool Eligible)
    {
        public static WifiTarget From(WifiProfile profile) =>
            new(profile.Ssid, profile.ConnectionProfileName, true, profile.IsRecoveryCandidate);

        // Windows 有时不提供配置名。能读取时必须与目标一致，不能把手动选择的同名网络认作本次请求。
        public bool MatchesConnection(WifiConnectionInfo connection) =>
            connection is { ReadSucceeded: true, Connected: true } && connection.Ssid == Ssid
            && (connection.WindowsProfileName is null || connection.WindowsProfileName == ProfileName);

        public bool Matches(IEnumerable<WifiProfile> profiles) => Eligible && (Configured
            ? WifiProfileAvailability.ConfiguredForRecovery(profiles).Any(p => p.Ssid == Ssid && From(p) == this)
            : !profiles.Any(p => p.Ssid == Ssid));
    }

    private sealed class RecoveryRound(WifiConnectionInfo? connection, WifiTarget? origin, DateTimeOffset? previous)
    {
        public WifiConnectionInfo? Route { get; set; } = connection;
        public WifiTarget? Origin { get; } = origin;
        public DateTimeOffset? PreviousAttempt { get; } = previous;
        public bool Started { get; set; }
        public bool AwaitingDeviceThreshold { get; set; }
        public RecoveryOutcome? Outcome { get; set; }
        public ConnectivityReport? Latest { get; set; }
        public string? WifiSuccess { get; set; }
        public bool VerifiedAfterAction { get; set; }
        public bool Retry { get; set; }
        public bool Failback { get; set; }
        public bool Issued { get; set; }
        public bool Stopped { get; set; }
        public WifiTarget? Requested { get; set; }

        public MonitorPolicy? BlockedWifiFailurePolicy { get; set; }

        // 拦下后续命令不撤销已发动作的复测，也不能把超时或未知改写成普通抑制。
        public RecoveryOutcome BlockedOutcome => Outcome
            ?? (Issued && Latest is { Ok: false } ? RecoveryOutcome.Failed : RecoveryOutcome.Suppressed);
    }

    private RecoveryRound CaptureRound(WifiConnectionInfo? connection)
    {
        WifiTarget? target = null;
        if (connection is { ReadSucceeded: true, Connected: true, Ssid: { Length: > 0 } ssid })
        {
            var profile = _profilesProvider().FirstOrDefault(p => p.Ssid == ssid);
            target = profile is not null ? WifiTarget.From(profile)
                : new(ssid, connection.WindowsProfileName ?? ssid, false, true);
        }
        return new(connection, target, _lastRecoveryAttemptAt);
    }

    private async Task<WifiConnectionInfo> ReadConnectionAsync(CancellationToken token, string? disconnectedAdapter = null)
    {
        using var query = CancellationTokenSource.CreateLinkedTokenSource(token);
        query.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            query.Token.ThrowIfCancellationRequested();
            var result = disconnectedAdapter is null
                ? await _wifi.GetConnectionInfoAsync(query.Token).WaitAsync(query.Token)
                : await _wifi.GetConnectionAfterDisconnectAsync(disconnectedAdapter, query.Token).WaitAsync(query.Token);
            query.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new(false, false, Error: ex.GetType().Name);
        }
    }

    private static bool SameInterface(WifiConnectionInfo a, WifiConnectionInfo b) =>
        string.Equals(a.AdapterName, b.AdapterName, StringComparison.OrdinalIgnoreCase);

    private static bool SameRoute(WifiConnectionInfo? expected, WifiConnectionInfo current) =>
        expected is { ReadSucceeded: true } && current.ReadSucceeded && expected.Connected == current.Connected
        && SameInterface(expected, current)
        && (!expected.Connected || RecoveryPlanner.SsidEquals(expected.Ssid, current.Ssid)
            && expected.WindowsProfileName == current.WindowsProfileName);

    private bool StopRecovery(RecoveryRound round, string reason, RecoveryOutcome outcome = RecoveryOutcome.Inconclusive)
    {
        if (!round.Stopped) Observe(IncidentStepKind.Inconclusive, null, reason);
        if (!round.Stopped) round.Outcome = outcome;
        round.Stopped = true;
        return false;
    }

    // 失败后仅认可原出口或刚发出的请求造成的关联变化，拒绝覆盖新的人工连接。
    private async Task<bool> ConfirmRouteAsync(RecoveryRound round, CancellationToken token)
    {
        var current = await ReadConnectionAsync(token);
        var expected = round.Route;
        var requested = round.Requested;
        if (SameRoute(expected, current) ||
            requested is not null && current.ReadSucceeded && expected is not null && SameInterface(expected, current)
            && (!current.Connected || requested.MatchesConnection(current)))
        {
            round.Route = current;
            round.Requested = null;
            return true;
        }
        return StopRecovery(round, "无线出口已更换或无法确认，停止本轮恢复。");
    }

    private bool ActionAllowed(RecoveryRound round, CancellationToken token,
        Func<MonitorPolicy, bool>? enabled = null, WifiTarget? target = null,
        Func<IEnumerable<WifiProfile>, bool>? validateProfiles = null, WifiTarget? source = null,
        RecoveryOutcome? deniedOutcome = null)
    {
        token.ThrowIfCancellationRequested();
        if (round.Stopped) return false;

        bool Check(MonitorPolicy policy, IEnumerable<WifiProfile> profiles, Func<string, bool>? excluded)
        {
            var now = _time.GetLocalNow();
            if (!IsMonitoring || policy.IsRecoverySuppressed(now, out _) || enabled?.Invoke(policy) == false)
                return false;
            if (!round.Failback)
            {
                var decision = RecoveryPlanner.Evaluate(policy, false, IsMonitoring, _failureStreak, round.PreviousAttempt, now);
                if (decision.Kind != RecoveryDecisionKind.Proceed
                    && !(round.Retry && decision.Kind == RecoveryDecisionKind.CooldownActive && policy.EnableAutoSwitch))
                    return false;
            }
            if (target is not null && (excluded?.Invoke(target.Ssid) == true || !target.Matches(profiles))) return false;
            if (source is not null && (excluded?.Invoke(source.Ssid) == true || !source.Matches(profiles))) return false;
            return validateProfiles?.Invoke(profiles) != false;
        }

        // 读取磁盘只发生在动作边界。热加载间隙、只读备份、丢失主文件及人工接管都不能给新动作授权。
        var saved = _recoverySettings?.Invoke();
        var allowed = (_recoverySettings is null || saved is not null
                && Check(saved.Policy, saved.Profiles, ssid => saved.ExcludedWifiSsids.Contains(ssid, StringComparer.Ordinal)))
            && Check(_policyProvider(), _profilesProvider(), _isExcluded);
        token.ThrowIfCancellationRequested();
        if (allowed) return true;
        var outcome = deniedOutcome ?? (round.Failback ? RecoveryOutcome.Suppressed : round.BlockedOutcome);
        if (deniedOutcome is null && outcome == RecoveryOutcome.Failed)
        {
            // 接管期间或主配置不可读时，不能根据过期配置推断当前出口。
            if (_recoverySettings is not null && saved is null) outcome = RecoveryOutcome.Inconclusive;
            else round.BlockedWifiFailurePolicy = saved?.Policy.PreferEthernetWhenHealthy == true ? saved.Policy : _policyProvider();
        }
        return StopRecovery(round, "恢复策略、授权或网络配置已变化，未继续执行。", outcome);
    }

    // 轻恢复已复测，下一项被撤权。只读核对出口，避免把过时的无线样本当成当前公网故障。
    private async Task VerifyBlockedWifiFailureAsync(RecoveryRound round, MonitorPolicy policy, CancellationToken token)
    {
        var checkedWired = policy.PreferEthernetWhenHealthy;
        var wired = await CheckWiredInternetHealthyAsync(policy, token).WaitAsync(token);
        var current = await ReadConnectionAsync(token);
        var saved = _recoverySettings?.Invoke();
        token.ThrowIfCancellationRequested();
        if (!SameRoute(round.Route, current) || _recoverySettings is not null && saved is null
            || !checkedWired && (saved?.Policy.PreferEthernetWhenHealthy == true || _policyProvider().PreferEthernetWhenHealthy))
        {
            round.Outcome = RecoveryOutcome.Inconclusive;
            Observe(IncidentStepKind.Inconclusive, null, "恢复终止时出口或接管状态变化，无法确认公网故障。", round.Latest);
        }
        else if (wired.Healthy)
        {
            round.Outcome = RecoveryOutcome.Suppressed;
            Raise(EngineEventKind.RecoverySuppressedByHealthyEthernet, wired.AdapterName ?? "Ethernet");
        }
        // 确认单项失败只影响结论与告警。中途被拦下的轻恢复不算完整的设备升级轮次。
    }

    private void MarkAction(RecoveryRound round)
    {
        if (!round.Issued && !round.Retry && !round.Failback)
            lock (_lifecycle) _lastRecoveryAttemptAt = _time.GetLocalNow();
        // 上一动作的复测仍保存在故障回放，不再作为下一动作的结束报告。
        round.Latest = null;
        round.Issued = true;
    }

    // 断开或切离之后允许在暂停、停止期间完成补偿，但不能覆盖人工接管或恢复已撤销的原网。
    private bool CanRestore(WifiTarget origin)
    {
        var saved = _recoverySettings?.Invoke();
        return (_recoverySettings is null || saved is not null
                && !saved.ExcludedWifiSsids.Contains(origin.Ssid, StringComparer.Ordinal)
                && origin.Matches(saved.Profiles))
            && _isExcluded?.Invoke(origin.Ssid) != true && origin.Matches(_profilesProvider());
    }

    private async Task<bool> ReconnectCurrentAsync(RecoveryRound round, HashSet<string> portalAttempted,
        DateTimeOffset roundDeadline, CancellationToken token)
    {
        if (round.Origin is not { } target || !await ConfirmRouteAsync(round, token)) return false;
        var route = round.Route!;
        var adapter = route.AdapterName;
        if (!route.Connected || route.Ssid != target.Ssid || !NetshWifiClient.IsExactName(adapter)
            || !NetshWifiClient.IsExactName(target.ProfileName)
            || route.WindowsProfileName is not null && route.WindowsProfileName != target.ProfileName
            || SavedWifiProfileImporter.IsTemporaryVerifyProfileName(target.ProfileName)
            || IsSsidCoolingDown(target.Ssid))
            return StopRecovery(round, "无法确认原无线接口或系统配置，不执行断开。");
        if (!ActionAllowed(round, token, p => p.EnableCurrentWifiReconnect, target)) return false;

        // 一旦发出断开，原关联的收尾与新恢复动作分开。直到成对请求结束都持有检查锁。
        var accepted = false;
        using (var command = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            command.CancelAfter(WifiRestoreTimeout);
            token.ThrowIfCancellationRequested();
            MarkAction(round);
            try
            {
                accepted = await _wifi.DisconnectOnInterfaceAsync(adapter!, command.Token);
                if (accepted) await DelayAsync(SsidPollInterval, command.Token);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // 超时、取消或退出码读取异常都不能证明 Windows 未执行；仍以实际关联状态决定是否补偿。
                Observe(IncidentStepKind.Inconclusive, target.Ssid, $"断开命令或等待未确认（{ex.GetType().Name}），复核原接口。");
            }
            finally { RecordIssued(round, IncidentStepKind.ReconnectAttempt, target.Ssid, "尝试重连当前网络"); }
        }
        using var cleanup = new CancellationTokenSource(WifiRestoreTimeout);
        try
        {
            var after = await ReadConnectionAsync(cleanup.Token, adapter);
            if (!after.ReadSucceeded || !SameInterface(route, after) || after.Connected && !SameRoute(route, after))
            {
                token.ThrowIfCancellationRequested();
                return StopRecovery(round, "断开后原接口已被接管或状态不明，未发出新的连接请求。");
            }
            if (!after.Connected)
            {
                if (!CanRestore(target))
                {
                    token.ThrowIfCancellationRequested();
                    return StopRecovery(round, "原网络资格已变化或已由人工接管，未回连。", RecoveryOutcome.Suppressed);
                }
                cleanup.Token.ThrowIfCancellationRequested();
                round.Route = after;
                round.Requested = target;
                accepted = await _wifi.ConnectOnInterfaceAsync(adapter!, target.ProfileName, target.Ssid, cleanup.Token);
            }
            token.ThrowIfCancellationRequested();
            if (!ActionAllowed(round, token, p => p.EnableCurrentWifiReconnect, target)) return false;
            if (!accepted)
            {
                Raise(EngineEventKind.CheckError, "原无线接口未接受软重连请求。");
                return false;
            }
        }
        catch (OperationCanceledException) when (cleanup.IsCancellationRequested && !token.IsCancellationRequested)
        {
            return StopRecovery(round, "原无线接口收尾超时，当前关联未确认。");
        }

        return await ConnectAndValidateAsync(round, target, WifiRestoreTimeout, token,
            portalAttempted, roundDeadline, alreadyRequested: true);
    }
}
