using System.Net.NetworkInformation;
using System.Net.Sockets;
using NetGuardian.Core.Connectivity;
using NetGuardian.Core.Models;
using NetGuardian.Core.Wifi;

namespace NetGuardian.Core.Monitoring;

public sealed partial class MonitoringEngine
{
    private DateTimeOffset? _lastPrimaryFailbackAttemptAt;
    private DateTimeOffset? _lastPrimaryFailbackCheckAt;
    private readonly Func<MonitorPolicy, CancellationToken, Task<(bool Healthy, string? AdapterName)>>? _wiredInternetProbe;

    /// <summary>因主 Wi-Fi 故障切换离开时刷新回切冷却，避免网络变化后立即回切到刚失败的主网。</summary>
    private void RecordSwitchedAwayFromWifi(string? previousSsid)
    {
        if (string.IsNullOrWhiteSpace(previousSsid)) return;
        var primary = RecoveryPlanner.OrderSwitchCandidates(_profilesProvider(), currentSsid: null).FirstOrDefault();
        if (primary is not null && RecoveryPlanner.SsidEquals(primary.Ssid, previousSsid))
        {
            var now = _time.GetLocalNow();
            _lastPrimaryFailbackAttemptAt = now;
            _lastPrimaryFailbackCheckAt = now;
        }
    }

    private Task<(bool Healthy, string? AdapterName)> CheckWiredInternetHealthyAsync(
        MonitorPolicy policy,
        CancellationToken cancellationToken)
    {
        if (!policy.PreferEthernetWhenHealthy)
        {
            return Task.FromResult((false, (string?)null));
        }

        if (_wiredInternetProbe is not null)
        {
            return _wiredInternetProbe(policy, cancellationToken);
        }

        return ProbeActiveEthernetInternetAsync(policy, cancellationToken,
            NetworkInterface.GetAllNetworkInterfaces, ProbeEthernetAdapterAsync);
    }

    internal static async Task<(bool Healthy, string? AdapterName)> ProbeActiveEthernetInternetAsync(
        MonitorPolicy policy, CancellationToken cancellationToken, Func<NetworkInterface[]> getInterfaces,
        Func<NetworkInterface, Uri, TimeSpan, CancellationToken, Task<bool>> probe)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var host = policy.HttpsProbeHosts.FirstOrDefault() ?? MonitorPolicy.DefaultHttpsProbeHosts[0];
        var uri = new Uri($"https://{host}/");
        var timeout = TimeSpan.FromSeconds(Math.Clamp(policy.ProbeTimeoutSeconds, 1.0, 10.0));
        var timedOut = false;
        foreach (var nic in getInterfaces())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType is not
                    (NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet
                    or NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.FastEthernetFx)) continue;

                var healthy = await probe(nic, uri, timeout, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (healthy) return (true, nic.Name);
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                timedOut = true;
            }
            catch (Exception ex) when (ex is NetworkInformationException or HttpRequestException or SocketException
                or IOException or InvalidOperationException or UnauthorizedAccessException or NotSupportedException)
            {
                // 单接口查询失败或中途移除，仍须核实其余有线出口。
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        // 单项超时不能冒充整轮取消，也不能因改为继续遍历就放行原先被超时拦截的动作。
        if (timedOut) throw new TimeoutException("有线网络探测超时，未确认其他健康出口。");
        return (false, null);
    }

    private static async Task<bool> ProbeEthernetAdapterAsync(NetworkInterface nic, Uri uri, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var props = nic.GetIPProperties();
        if (!props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork
            && !System.Net.IPAddress.IsLoopback(g.Address))) return false;
        var ipv4Props = props.GetIPv4Properties();
        var unicast = props.UnicastAddresses.FirstOrDefault(u => u.Address.AddressFamily == AddressFamily.InterNetwork);
        if (ipv4Props is null || unicast is null) return false;

        using var client = WifiSocketConnector.CreateHttpClient(unicast.Address, ipv4Props.Index, allowAutoRedirect: false);
        client.Timeout = timeout;
        using var request = new HttpRequestMessage(HttpMethod.Head, uri);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        return (int)response.StatusCode is >= 200 and < 400;
    }

    private async Task TryPrimaryWifiFailbackIfDueAsync(
        RecoveryRound round, MonitorPolicy policy,
        string? currentSsid,
        CancellationToken cancellationToken)
    {
        if (!policy.EnablePrimaryFailback || !IsMonitoring)
        {
            return;
        }

        var now = _time.GetLocalNow();
        var interval = TimeSpan.FromMinutes(Math.Clamp(policy.PrimaryFailbackIntervalMinutes, 5, 24 * 60));
        if (_lastPrimaryFailbackAttemptAt is { } lastAttempt && now - lastAttempt < interval)
        {
            return;
        }
        if (_lastPrimaryFailbackCheckAt is { } lastCheck && now - lastCheck < interval)
        {
            return;
        }

        var profiles = _profilesProvider().ToArray();
        if (!profiles.Any(profile => profile.IsRecoveryCandidate))
        {
            return;
        }

        var effectiveSsid = currentSsid;
        if (string.IsNullOrWhiteSpace(effectiveSsid))
        {
            // 稳态健康轮询走轻量检测时不带 SSID；仅在回切检查到期时单独查询一次当前连接。
            var connection = await ReadConnectionAsync(cancellationToken);
            if (!connection.ReadSucceeded || !connection.Connected || string.IsNullOrWhiteSpace(connection.Ssid))
            {
                _lastPrimaryFailbackCheckAt = now;
                return;
            }
            effectiveSsid = connection.Ssid;
            round = CaptureRound(connection);
        }

        round.Failback = true;
        if (round.Origin is not { } origin || origin.Ssid != effectiveSsid || !AllowsAutomaticConnection(effectiveSsid)
            || round.Route is not { } originalRoute || !origin.MatchesConnection(originalRoute)
            || !WifiClient.IsRecoveryProfileName(origin.ProfileName))
        {
            return;
        }

        var primary = RecoveryPlanner.SelectPrimaryProfileForFailback(profiles, effectiveSsid);
        if (primary is null)
        {
            _lastPrimaryFailbackCheckAt = now;
            return;
        }

        if (IsSsidCoolingDown(primary.Ssid) || _previousSwitchFailures.Contains(primary.Ssid))
        {
            _lastPrimaryFailbackCheckAt = now;
            return;
        }

        var target = WifiTarget.From(primary);
        var previousCheck = _lastPrimaryFailbackCheckAt;
        // 先记录可见性检查时间，防止主网长期不可见时每轮健康检测都额外触发全量扫描。
        _lastPrimaryFailbackCheckAt = now;

        // 先扫描确认目标主 Wi-Fi 在当前环境中可见，再消耗回切窗口避免盲切掉线。
        var scan = await ScanRecoveryWifiAsync(cancellationToken);
        var visible = scan.Networks.Where(n => n.IsConnectable).Select(n => n.Ssid).ToHashSet(StringComparer.Ordinal);
        if (scan.Status != WifiScanStatus.Completed || !visible.Contains(primary.Ssid))
        {
            return;
        }

        bool Enabled(MonitorPolicy latest)
        {
            var required = TimeSpan.FromMinutes(Math.Clamp(latest.PrimaryFailbackIntervalMinutes, 5, 24 * 60));
            var current = _time.GetLocalNow();
            return latest.EnablePrimaryFailback && (_lastPrimaryFailbackAttemptAt is not { } last || current - last >= required)
                && (previousCheck is not { } check || current - check >= required);
        }
        bool SamePrimary(IEnumerable<WifiProfile> saved) =>
            RecoveryPlanner.SelectPrimaryProfileForFailback(saved, effectiveSsid)?.Ssid == target.Ssid;
        bool Allowed() => !IsSsidCoolingDown(target.Ssid) && !_previousSwitchFailures.Contains(target.Ssid)
            && ActionAllowed(round, cancellationToken, Enabled, target, SamePrimary, origin);

        if (!Allowed() || !await ConfirmRouteAsync(round, cancellationToken)) return;
        Raise(EngineEventKind.PrimaryFailbackStarted, target.Ssid);
        if (!await ConfirmRouteAsync(round, cancellationToken) || !Allowed())
        {
            _lastPrimaryFailbackCheckAt = previousCheck;
            return;
        }

        var budget = WifiValidationTimeout > TimeSpan.Zero ? WifiValidationTimeout : TimeSpan.FromSeconds(20);
        var switched = false;
        var restored = false;
        try
        {
            switched = await TryRecoveryStepAsync(round,
                () => ConnectAndValidateAsync(round, target, budget, cancellationToken, confirmPrimary: Allowed),
                cancellationToken);
        }
        finally
        {
            if (round.Issued)
            {
                _lastPrimaryFailbackAttemptAt = _time.GetLocalNow();
                if (!switched)
                    restored = await RestoreFailbackOriginAsync(round, originalRoute, origin, target);
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (!round.Issued)
        {
            _lastPrimaryFailbackCheckAt = previousCheck;
            return;
        }

        if (switched)
        {
            RememberVerifiedWifi(target.Ssid);
            PublishFailbackReport(round, target.Ssid, true);
            Raise(EngineEventKind.PrimaryFailbackSucceeded, target.Ssid);
            return;
        }

        // 收尾只恢复关联。未取消的轮次还需正常复测，门户提交继续按当前策略独立授权。
        var rolledBack = restored && await TryRecoveryStepAsync(round,
            () => ConnectAndValidateAsync(round, origin, budget, cancellationToken, alreadyRequested: true),
            cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (!rolledBack && !round.Stopped && round.Latest is { Ok: false })
            await ConfirmRouteAsync(round, cancellationToken);
        PublishFailbackReport(round, effectiveSsid, rolledBack);
        Raise(rolledBack ? EngineEventKind.PrimaryFailbackRolledBack : EngineEventKind.PrimaryFailbackRollbackFailed,
            target.Ssid, effectiveSsid);
    }

    private async Task<bool> RestoreFailbackOriginAsync(RecoveryRound round, WifiConnectionInfo originalRoute,
        WifiTarget origin, WifiTarget target)
    {
        round.Latest = null;
        if (round.Stopped && round.Outcome != RecoveryOutcome.Suppressed) return false;
        using var cleanup = new CancellationTokenSource(WifiRestoreTimeout);
        var adapter = originalRoute.AdapterName!;
        var issued = false;
        try
        {
            var current = await ReadConnectionAsync(cleanup.Token, adapter);
            if (!current.ReadSucceeded || !SameInterface(originalRoute, current)) return false;
            round.Route = current;
            if (origin.MatchesConnection(current)) return true;
            if (current.Connected && !target.MatchesConnection(current)) return false;

            // 原生请求排队或回退到命令行时，还需确认期间没有换网或人工接管。
            async Task<bool> Confirm(CancellationToken ct) =>
                SameRoute(current, await ReadConnectionAsync(ct, adapter));
            bool BeforeWrite()
            {
                if (!CanRestore(origin)) return false;
                cleanup.Token.ThrowIfCancellationRequested();
                issued = true;
                return true;
            }
            return await _wifi.ConnectForRecoveryAsync(adapter, origin.ProfileName, origin.Ssid,
                BeforeWrite, Confirm, cleanup.Token);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Observe(IncidentStepKind.Inconclusive, origin.Ssid, $"原无线接口回滚未确认（{ex.GetType().Name}）。");
            return false;
        }
        finally
        {
            if (issued) RecordIssued(round, IncidentStepKind.SwitchAttempt, origin.Ssid, "回滚至原无线配置");
        }
    }

    private void PublishFailbackReport(RecoveryRound round, string ssid, bool healthy)
    {
        // 只发布最后一条可信样本。命令被拒或出口改变时不能沿用回切前的健康状态。
        var report = round.Latest;
        if (report is null || report.Ok != healthy || !healthy && round.Stopped)
            report = new ConnectivityReport { State = NetworkState.Failed,
                Summary = "主网回切与备用网回滚均未确认联网" };
        healthy = report.Ok;
        if (healthy) PublishProfileResult(ssid, true);
        else ObserveReport(report);
        lock (_lifecycle)
        {
            _lastCheckHealthy = healthy;
            _failureStreak = healthy ? 0 : Math.Max(1, _failureStreak);
        }
        CheckCompleted?.Invoke(this, new CheckCompletedEventArgs(report, _failureStreak));
    }
}
