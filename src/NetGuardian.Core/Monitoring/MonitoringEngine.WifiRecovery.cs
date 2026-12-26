using NetGuardian.Core.Models;
using NetGuardian.Core.Wifi;

namespace NetGuardian.Core.Monitoring;

public sealed partial class MonitoringEngine
{
    private const int MaxWifiSwitchRequests = 6;
    private static readonly TimeSpan FastRejectionLimit = TimeSpan.FromSeconds(2);
    private readonly HashSet<string> _handledBackupSsids = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pendingBackupSsids = new(StringComparer.Ordinal);
    private DateTimeOffset? _lastBackupSwitchAt;
    internal TimeSpan BackupSwitchRetryInterval { get; set; } = TimeSpan.FromSeconds(30);
    private const int MaxWifiSwitchAttempts = 3;
    private static readonly TimeSpan RecentWifiLifetime = TimeSpan.FromMinutes(15);
    private readonly Dictionary<string, DateTimeOffset> _recentVerifiedWifi = new(StringComparer.Ordinal);
    private readonly HashSet<string> _previousSwitchFailures = new(StringComparer.Ordinal);
    internal TimeSpan WifiSwitchBudget { get; set; } = TimeSpan.FromSeconds(45);
    internal TimeSpan RecoveryScanAttemptTimeout { get; set; } = TimeSpan.FromSeconds(5);

    private void RememberVerifiedWifi(string? ssid)
    {
        if (string.IsNullOrWhiteSpace(ssid)) return;
        var now = _time.GetUtcNow();
        foreach (var expired in _recentVerifiedWifi.Where(item => now - item.Value > RecentWifiLifetime).ToArray())
            _recentVerifiedWifi.Remove(expired.Key);
        _recentVerifiedWifi[ssid] = now;
    }

    private async Task<WifiRecoveryScan> ScanRecoveryWifiAsync(CancellationToken token)
    {
        var scan = new WifiRecoveryScan(WifiScanStatus.Failed, []);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            token.ThrowIfCancellationRequested();
            using var deadline = new CancellationTokenSource(RecoveryScanAttemptTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
            try
            {
                scan = await _wifi.ScanForRecoveryAsync(linked.Token).WaitAsync(linked.Token);
                if (scan.Status == WifiScanStatus.Completed) return scan;
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
            {
                scan = new(WifiScanStatus.TimedOut, []);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                scan = new(WifiScanStatus.Failed, []);
                Raise(EngineEventKind.CheckError, $"恢复扫描失败：{ex.Message}");
            }
        }
        return scan;
    }

    private void ResetBackupRetry()
    {
        _handledBackupSsids.Clear();
        _pendingBackupSsids.Clear();
        _lastBackupSwitchAt = null;
    }

    private sealed class SwitchAttempt
    {
        public string Stage { get; set; } = "连接请求";
        public bool Issued { get; set; }
        public bool Rejected { get; set; }
        public bool BudgetExpired { get; set; }
        public bool PortalReported { get; set; }
        public string? Error { get; set; }
        public string Probe { get; set; } = "未执行";
    }

    private static string Brief(string value, int limit = 120)
    {
        var line = value.ReplaceLineEndings(" ").Replace('|', '｜');
        return line.Length <= limit ? line : line[..limit] + "…";
    }

    private async Task<(bool Attempted, bool Connected, bool NearbyNetworks)> TrySwitchWifiAsync(
        RecoveryRound round, MonitorPolicy policy, string? currentSsid, CancellationToken token, HashSet<string> portalAttempted,
        DateTimeOffset roundDeadline, bool retry = false)
    {
        var started = _time.GetUtcNow();
        var switchDeadline = started.Add(WifiSwitchBudget);
        if (roundDeadline < switchDeadline) switchDeadline = roundDeadline;
        TimeSpan Remaining() => switchDeadline - _time.GetUtcNow();
        var budget = switchDeadline - started;
        using var window = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (budget <= TimeSpan.Zero) window.Cancel();
        else window.CancelAfter(budget);
        var profiles = _profilesProvider().Select(p => new WifiProfile
        {
            Ssid = p.Ssid, WindowsProfileName = p.WindowsProfileName, Priority = p.Priority,
            Enabled = p.Enabled, AutoConnect = p.AutoConnect, CredentialSaved = p.CredentialSaved
        }).ToArray();
        var scanResult = "扫描未完成";
        var nearbyNetworks = false;
        var visible = 0;
        var fallback = 0;
        var cooling = 0;
        var deferred = 0;
        var excluded = profiles.Length;
        var validations = 0;
        var requests = 0;
        var limited = false;
        var reason = "候选耗尽";
        var connected = false;
        var failed = new HashSet<string>(StringComparer.Ordinal);
        var details = new List<string>();
        var pending = new Queue<WifiProfile>();
        var signals = new Dictionary<string, int>(StringComparer.Ordinal);
        void Detail(WifiProfile profile, string status)
        {
            var signal = signals.TryGetValue(profile.Ssid, out var strength) ? $"{strength}%" : "未知";
            details.Add($"{Brief(profile.Ssid, 32)}(优先级 {profile.Priority}，信号 {signal}) {status}");
        }

        try
        {
            window.Token.ThrowIfCancellationRequested();
            var scan = await ScanRecoveryWifiAsync(window.Token);
            scanResult = scan.Status switch
            {
                WifiScanStatus.Completed => "扫描完成",
                WifiScanStatus.TimedOut => "扫描超时",
                _ => "扫描失败"
            };
            var completed = scan.Status == WifiScanStatus.Completed;
            if (completed)
            {
                nearbyNetworks = scan.Networks.Count > 0;
                foreach (var network in scan.Networks.Where(n => n.IsConnectable))
                    signals[network.Ssid] = Math.Max(network.SignalPercent, signals.GetValueOrDefault(network.Ssid));
            }
            // 原网络可能已被上一候选替换，不能把它当作新出现的备用热点。
            if (!string.IsNullOrWhiteSpace(currentSsid)) _handledBackupSsids.Add(currentSsid);
            var candidates = RecoveryPlanner.OrderSwitchCandidates(profiles, currentSsid,
                    completed ? signals.Keys.ToHashSet(StringComparer.Ordinal) : null)
                .Where(p => _isExcluded?.Invoke(p.Ssid) != true)
                .DistinctBy(p => p.Ssid, StringComparer.Ordinal);
            // 复扫失败不能证明有新热点。续试时只允许上次可见且未试的近期成功项回退。
            if (!completed)
                candidates = candidates.Where(p => WasRecentlyVerified(p.Ssid) && !IsSsidCoolingDown(p.Ssid)
                    && !_handledBackupSsids.Contains(p.Ssid) && (!retry || _pendingBackupSsids.Contains(p.Ssid))).Take(1);
            var ready = candidates.ToArray();
            if (completed) visible = ready.Length;
            else fallback = ready.Length;
            excluded -= ready.Length;
            var defer = !retry && ready.Any(p => !_previousSwitchFailures.Contains(p.Ssid) && !IsSsidCoolingDown(p.Ssid));
            foreach (var profile in ready)
            {
                if (IsSsidCoolingDown(profile.Ssid))
                {
                    cooling++;
                    if (details.Count < 4) Detail(profile, "冷却");
                }
                else if (_handledBackupSsids.Contains(profile.Ssid) || (defer && _previousSwitchFailures.Contains(profile.Ssid)))
                {
                    deferred++;
                    if (details.Count < 4) Detail(profile, "上轮已处理");
                }
                else pending.Enqueue(profile);
            }
            if (completed)
            {
                _pendingBackupSsids.Clear();
                _pendingBackupSsids.UnionWith(pending.Select(p => p.Ssid));
            }
            if (pending.Count == 0) reason = completed ? "无可尝试候选" : "无可用近期验证记录";

            while (pending.TryPeek(out var profile))
            {
                window.Token.ThrowIfCancellationRequested();
                if (Remaining() <= TimeSpan.Zero || requests >= MaxWifiSwitchRequests || validations >= MaxWifiSwitchAttempts)
                {
                    limited = true;
                    reason = Remaining() <= TimeSpan.Zero ? "切换预算耗尽"
                        : requests >= MaxWifiSwitchRequests ? "已达单轮请求上限" : "已达单轮验证上限";
                    break;
                }
                var ssid = profile.Ssid;
                var target = WifiTarget.From(profile);
                if (!ActionAllowed(round, window.Token, p => p.EnableAutoSwitch, target))
                {
                    reason = "监控、自动切换或候选已变更";
                    break;
                }
                Raise(EngineEventKind.RecoverySwitchWifi, ssid);
                if (!await ConfirmRouteAsync(round, window.Token)
                    || !ActionAllowed(round, window.Token, p => p.EnableAutoSwitch, target))
                {
                    reason = "出口、策略或候选已变更";
                    break;
                }
                policy = _policyProvider();
                var remaining = Remaining();
                if (remaining <= TimeSpan.Zero) { limited = true; reason = "切换预算耗尽"; break; }
                var timeout = remaining < WifiValidationTimeout ? remaining : WifiValidationTimeout;
                var attempt = new SwitchAttempt();
                var before = _time.GetUtcNow();
                pending.Dequeue();
                try
                {
                    connected = await ConnectAndValidateAsync(round, policy, target, timeout, window.Token, portalAttempted,
                        switchDeadline, attempt);
                }
                catch (OperationCanceledException) when (window.IsCancellationRequested && !token.IsCancellationRequested)
                {
                    attempt.Error = _wifi.LastConnectionFailure ?? "切换预算耗尽";
                }
                catch (OperationCanceledException)
                {
                    attempt.Error = _wifi.LastConnectionFailure ?? "取消或超时";
                    throw;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    attempt.Error = ex.Message;
                    Raise(EngineEventKind.CheckError, ex.Message);
                }
                finally
                {
                    if (attempt.Issued)
                    {
                        requests++;
                        _pendingBackupSsids.Remove(ssid);
                        _handledBackupSsids.Add(ssid);
                        var elapsed = _time.GetUtcNow() - before;
                        if (!attempt.Rejected || elapsed >= FastRejectionLimit) validations++;
                        var error = attempt.Error is null ? "" : $"，{Brief(attempt.Error)}";
                        Detail(profile, $"{attempt.Stage}{(connected ? "成功" : "失败")}，{elapsed.TotalMilliseconds:F0} ms，公网 {attempt.Probe}{error}");
                    }
                    else Detail(profile, "未发出连接请求");
                }
                if (round.Stopped) { reason = "出口、策略或候选已变更"; break; }
                if (!attempt.Issued)
                {
                    reason = "未发出连接请求";
                    if (attempt.BudgetExpired || window.IsCancellationRequested) { limited = true; break; }
                    continue;
                }
                // 门户复测通过时认证流程已通知订阅者，避免重复累计成功。
                if (!attempt.PortalReported)
                {
                    RecordProfileResult(policy, ssid, connected);
                    ProfileRecoveryResult?.Invoke(this, new ProfileRecoveryResultEventArgs(ssid, connected));
                }
                if (connected)
                {
                    reason = "已验证公网恢复";
                    _failureStreak = _failedRecoveryRounds = 0;
                    ResetBackupRetry();
                    _previousSwitchFailures.Clear();
                    RecordSwitchedAwayFromWifi(currentSsid);
                    if (!attempt.PortalReported) Raise(EngineEventKind.RecoveryWifiConnected, ssid);
                    return (true, true, nearbyNetworks);
                }
                failed.Add(ssid);
                token.ThrowIfCancellationRequested();
                if (attempt.BudgetExpired || window.IsCancellationRequested || Remaining() <= TimeSpan.Zero)
                {
                    limited = true;
                    reason = "切换预算耗尽";
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (window.IsCancellationRequested && !token.IsCancellationRequested)
        {
            limited = true;
            reason = "切换预算耗尽";
        }
        catch (OperationCanceledException)
        {
            reason = "本轮取消或达到总时限";
            throw;
        }
        finally
        {
            if (!connected && (!round.Stopped || requests > 0))
            {
                _lastBackupSwitchAt = _time.GetLocalNow();
                if (!retry) _previousSwitchFailures.Clear();
                _previousSwitchFailures.UnionWith(failed);
            }
            var truncated = limited ? pending.Count : 0;
            foreach (var profile in pending.Take(3)) Detail(profile, $"未试（{reason}）");
            if (details.Count < visible + fallback) details.Add($"另 {visible + fallback - details.Count} 条");
            var other = profiles.Length - excluded - cooling - deferred - requests - truncated;
            var summary = new WifiSwitchSummary(retry, scanResult, profiles.Length, visible, fallback, requests,
                cooling, deferred, excluded, truncated, other, reason, (long)(_time.GetUtcNow() - started).TotalMilliseconds,
                Math.Max(0, (long)Remaining().TotalMilliseconds), string.Join("；", details));
            // 保留历史六个位置参数，新增结构化摘要供日志与界面使用。
            Raise(EngineEventKind.RecoveryWifiSwitchSummary, scanResult, profiles.Length, visible + fallback,
                summary.Skipped, requests, reason, summary);
        }
        return (requests > 0, false, nearbyNetworks);
    }

    private bool WasRecentlyVerified(string ssid) => _recentVerifiedWifi.TryGetValue(ssid, out var verifiedAt)
        && _time.GetUtcNow() - verifiedAt is var age && age >= TimeSpan.Zero && age <= RecentWifiLifetime;
}
