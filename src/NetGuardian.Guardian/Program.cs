using System.Diagnostics;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Security.Principal;
using NetGuardian.Core.Connectivity;
using NetGuardian.Core.Logging;
using NetGuardian.Core.Models;
using NetGuardian.Core.Monitoring;
using NetGuardian.Core.Notifications;
using NetGuardian.Core.Portal;
using NetGuardian.Core.Recovery;
using NetGuardian.Core.Runtime;
using NetGuardian.Core.Settings;
using NetGuardian.Core.SystemCommands;
using NetGuardian.Core.Wifi;

// 验证模式不探测或修改网络，供发布和安装前检查。
var settingsIndex = Array.IndexOf(args, "--settings");
var settingsPath = settingsIndex >= 0 && settingsIndex + 1 < args.Length
    ? Path.GetFullPath(args[settingsIndex + 1]) : GuardianPaths.MachineSettingsPath;
var directory = GuardianPaths.GetDirectoryForSettingsPath(settingsPath);
var store = new SettingsStore(settingsPath);
if (!store.TryLoad(out var initialSettings))
{
    Console.Error.WriteLine($"守护配置缺失或损坏：{settingsPath}");
    return 78;
}
if (args.Contains("--validate"))
{
    var eligible = initialSettings.Profiles.Count(profile => profile.ParticipatesInRecovery);
    if (eligible < 2) { Console.Error.WriteLine("无人值守切换至少需要两个启用且允许自动连接的 Wi-Fi 配置；请另用 --diagnose 检查 Windows 中的实际可用性。"); return 78; }
    Console.WriteLine(JsonSerializer.Serialize(new { 配置 = settingsPath, 网络数量 = initialSettings.Profiles.Count, 已配置候选数量 = eligible, 检测间隔秒 = initialSettings.Policy.CheckIntervalSeconds }));
    return 0;
}

if (args.Contains("--diagnose"))
{
    using var diagnosticDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
    var diagnostic = await GuardianDiagnostics.RunAsync(initialSettings, new WifiClient(), new ConnectivityTesterService(), diagnosticDeadline.Token);
    object? scanDiagnostic = null;
    if (args.Contains("--scan"))
    {
        var scanner = new NativeWifiScanner();
        var nativeNetworks = await scanner.ScanAsync(diagnosticDeadline.Token);
        var netshNetworks = await new NetshWifiClient().ScanAsync(diagnosticDeadline.Token);
        var nativeError = scanner.LastNativeError;
        var recovery = await scanner.ScanForRecoveryAsync(diagnosticDeadline.Token);
        scanDiagnostic = new { NativeError = nativeError, NativeNetworks = nativeNetworks, NetshNetworks = netshNetworks,
            RecoveryStatus = recovery.Status.ToString(), RecoveryNetworks = recovery.Networks };
    }
    var result = JsonSerializer.Serialize(new
    {
        Timestamp = DateTimeOffset.UtcNow,
        ProcessId = Environment.ProcessId,
        Account = WindowsIdentity.GetCurrent().Name,
        Sid = WindowsIdentity.GetCurrent().User?.Value,
        Diagnostic = diagnostic,
        Scan = scanDiagnostic
    }, new JsonSerializerOptions { WriteIndented = true });
    var outputIndex = Array.IndexOf(args, "--output");
    if (outputIndex >= 0 && outputIndex + 1 < args.Length)
    {
        var outputPath = Path.GetFullPath(args[outputIndex + 1]);
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        File.WriteAllText(outputPath + ".tmp", result);
        File.Move(outputPath + ".tmp", outputPath, overwrite: true);
    }
    Console.WriteLine(result);
    return diagnostic.ReadyForUnattendedRecovery ? 0 : 2;
}

var lease = MonitoringLease.TryAcquire(directory);
if (lease is null) { Console.Error.WriteLine("已有监控控制者或无权获取机器级控制锁。"); return 73; }
using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
using var log = new FileLogSink(Path.Combine(directory, "logs"), initialSettings.LogRetentionDays);
var journal = new EventJournal(Path.Combine(directory, "logs"));
var baselineStore = new QualityBaselineStore(Path.Combine(directory, "logs"));
var notifier = new AlertNotificationService(directory, log);
var offlineAlertSentInEpisode = 0;
var flushInFlight = 0;
var notificationClosing = 0;
long nextNotificationId = 0;
var notificationCancellation = new CancellationTokenSource();
var notificationTasks = new ConcurrentDictionary<long, Task>();
bool QueueNotification(Func<CancellationToken, Task> operation)
{
    if (Volatile.Read(ref notificationClosing) != 0) return false;

    var id = Interlocked.Increment(ref nextNotificationId);
    var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    notificationTasks[id] = completion.Task;
    _ = Task.Run(async () =>
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(notificationCancellation.Token, timeout.Token);
            await operation(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            log.Write("通知任务在有限等待后取消。");
        }
        catch (Exception ex)
        {
            log.Write($"通知任务异常：{ex.GetType().Name}，{ex.Message}");
        }
        finally
        {
            completion.TrySetResult();
            notificationTasks.TryRemove(id, out _);
        }
    });
    return true;
}
async Task DrainNotificationsAsync()
{
    Volatile.Write(ref notificationClosing, 1);
    var deadline = DateTimeOffset.UtcNow.AddSeconds(12);
    while (notificationTasks.Count > 0)
    {
        var remaining = deadline - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero) break;
        var pending = notificationTasks.Values.ToArray();
        if (pending.Length == 0) break;
        try
        {
            await Task.WhenAll(pending).WaitAsync(remaining).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            break;
        }
    }

    if (notificationTasks.Count > 0)
    {
        notificationCancellation.Cancel();
        try { await Task.WhenAll(notificationTasks.Values.ToArray()).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch (TimeoutException) { }
        log.Write($"仍有 {notificationTasks.Count} 个通知任务未完成，已取消并交由离线队列保留失败消息。");
    }
    notificationCancellation.Dispose();
}
var commands = ProcessCommandRunner.CreateWindowsDefault();
var settings = initialSettings;
var budget = new RecoveryBudget(directory);
var deviceFailures = new DeviceFailureTracker();
var state = "Starting";
var operation = "启动守护";
ConnectivityReport? lastReport = null;
var progressTicks = DateTimeOffset.UtcNow.UtcTicks;
var processStartedAt = new DateTimeOffset(Process.GetCurrentProcess().StartTime);
static string ResolveRunAccountKind()
{
    try
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (identity.IsSystem) return "SYSTEM";
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)
            ? "ElevatedAdmin"
            : "StandardUser";
    }
    catch
    {
        return "Unknown";
    }
}
var runAccountKind = ResolveRunAccountKind();
var wifi = new WifiClient();
var profileInventory = new WifiProfileInventory(false, []);
var nextInventoryCheck = DateTimeOffset.MinValue;
var useMachineCredentials = string.Equals(
    Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
    Path.GetFullPath(GuardianPaths.MachineDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
    StringComparison.OrdinalIgnoreCase);
var portalCredentials = new DpapiPortalCredentialStore(directory, useMachineCredentials);
var portalAuthenticator = new EdgeCdpPortalAuthenticator();
AppSettings? ReadRecoverySettings()
{
    var blocked = ManualControlRequestStore.Read(directory, DateTimeOffset.UtcNow) is not null
        || File.Exists(Path.Combine(directory, "stop.request"));
    if (blocked || !store.TryLoadPrimary(out var current)) return null;
    WifiProfileAvailability.Apply(current.Profiles, Volatile.Read(ref profileInventory));
    return current;
}

MonitorPolicy? ReadHighRiskPolicy() => ReadRecoverySettings()?.Policy;
using var engine = new MonitoringEngine(wifi, new ConnectivityTesterService(), commands,
    () => Volatile.Read(ref settings).Policy,
    () => Volatile.Read(ref settings).Profiles,
    highRiskService: new BudgetedRecoveryService(new HighRiskRecoveryService(commands), budget,
        () => TimeSpan.FromMinutes(Volatile.Read(ref settings).Policy.HighRiskCooldownMinutes),
        deviceFailures.RecordRecoveryAttempt,
        action => RecoveryPlanner.AllowsHighRiskAction(ReadHighRiskPolicy(), action, DateTimeOffset.Now)),
    highRiskPolicy: ReadHighRiskPolicy,
    networkChanges: new NetworkChangeSource(),
    portalAuthenticator: portalAuthenticator,
    portalCredentials: portalCredentials,
    isExcluded: ssid => Volatile.Read(ref settings).ExcludedWifiSsids.Contains(ssid, StringComparer.Ordinal),
    recoverySettings: ReadRecoverySettings);
journal.ObserveIncidents(engine, "后台守护");
engine.CheckCompleted += (_, e) =>
{
    Volatile.Write(ref state, e.Report.State.ToString());
    Volatile.Write(ref lastReport, e.Report);
    Interlocked.Exchange(ref progressTicks, DateTimeOffset.UtcNow.UtcTicks);
    deviceFailures.Record(e.Report.State, DateTimeOffset.UtcNow);
    journal.RecordCheck(e.Report.State, e.Report.Ok);
    baselineStore.TryRecord(e.Report, null);
    log.Write($"{(e.Report.IsLightweight ? "轻量检测" : "完整诊断")}：{e.Report.State}，{e.Report.Summary}");

    var currentCfg = Volatile.Read(ref settings);
    if (e.Report.Ok)
    {
        Interlocked.Exchange(ref offlineAlertSentInEpisode, 0);
        if (currentCfg.Notifications.IsConfigured()
            && notifier.GetPendingSnapshot().Count > 0
            && Interlocked.CompareExchange(ref flushInFlight, 1, 0) == 0)
        {
            if (!QueueNotification(async notificationToken =>
            {
                try { await notifier.FlushPendingAsync(currentCfg.Notifications, notificationToken); }
                finally { Interlocked.Exchange(ref flushInFlight, 0); }
            }))
            {
                Interlocked.Exchange(ref flushInFlight, 0);
            }
        }
    }
    else if (Volatile.Read(ref offlineAlertSentInEpisode) == 0
        && e.FailureStreak >= currentCfg.Policy.ConsecutiveFailuresBeforeRecovery
        && currentCfg.Notifications.ShouldNotify(AlertEventKind.OfflineDetected))
    {
        if (Interlocked.CompareExchange(ref offlineAlertSentInEpisode, 1, 0) == 0)
        {
            var alertMsg = new AlertNotificationMessage(
                Guid.NewGuid().ToString("N"),
                AlertEventKind.OfflineDetected,
                "NetGuardian 断网告警",
                $"连续 {e.FailureStreak} 次探测异常（{e.Report.State}）：{e.Report.Summary}",
                e.Report.CurrentSsid,
                DateTimeOffset.UtcNow);
            QueueNotification(notificationToken => notifier.NotifyAsync(currentCfg.Notifications, alertMsg, notificationToken));
        }
    }
};
engine.EngineEvent += (_, e) =>
{
    log.Write($"{e.Kind}：{string.Join(" | ", e.Args.Select(value => value?.ToString()))}");
    var currentNotifyCfg = Volatile.Read(ref settings).Notifications;
    if (e.Kind == EngineEventKind.RecoveryStarted) journal.RecordRecoveryStarted(engine.FailureStreak);
    if (e.Kind == EngineEventKind.RecoveryWifiConnected)
    {
        Interlocked.Exchange(ref offlineAlertSentInEpisode, 0);
        var ssid = e.Args[0]?.ToString();
        journal.RecordRecoveryResult(true, ssid);
        deviceFailures.Record(NetworkState.Healthy, DateTimeOffset.UtcNow);
        Volatile.Write(ref state, NetworkState.Healthy.ToString());
        Volatile.Write(ref lastReport, new ConnectivityReport { State = NetworkState.Healthy, CurrentSsid = ssid, Summary = "恢复后的互联网连接已验证。" });
        if (currentNotifyCfg.ShouldNotify(AlertEventKind.RecoverySucceeded))
        {
            var msg = new AlertNotificationMessage(Guid.NewGuid().ToString("N"), AlertEventKind.RecoverySucceeded,
                "NetGuardian 网络已恢复", $"已自动恢复连接并验证公网可达（{ssid ?? "-"}）。", ssid, DateTimeOffset.UtcNow);
            QueueNotification(notificationToken => notifier.NotifyAsync(currentNotifyCfg, msg, notificationToken));
        }
    }
    if (e.Kind == EngineEventKind.RecoveryFailed)
    {
        journal.RecordRecoveryResult(false, null);
        if (currentNotifyCfg.ShouldNotify(AlertEventKind.RecoveryFailed))
        {
            var reportNow = Volatile.Read(ref lastReport);
            var msg = new AlertNotificationMessage(Guid.NewGuid().ToString("N"), AlertEventKind.RecoveryFailed,
                "NetGuardian 自动恢复失败", $"本轮恢复结束但公网尚未恢复（当前状态：{reportNow?.State}）。", reportNow?.CurrentSsid, DateTimeOffset.UtcNow);
            QueueNotification(notificationToken => notifier.NotifyAsync(currentNotifyCfg, msg, notificationToken));
        }
    }
    if (e.Kind == EngineEventKind.PrimaryFailbackSucceeded && currentNotifyCfg.ShouldNotify(AlertEventKind.PrimaryFailbackSucceeded))
    {
        var ssid = e.Args[0]?.ToString();
        var msg = new AlertNotificationMessage(Guid.NewGuid().ToString("N"), AlertEventKind.PrimaryFailbackSucceeded,
            "NetGuardian 已回切主 Wi-Fi", $"已自动切回主网络 {ssid ?? "-"} 并验证公网可达。", ssid, DateTimeOffset.UtcNow);
        QueueNotification(notificationToken => notifier.NotifyAsync(currentNotifyCfg, msg, notificationToken));
    }
    if (e.Kind == EngineEventKind.RecoveryPortalAuthPaused && e.Args.Count >= 2 && e.Args[0] is string pausedSsid)
    {
        var pauseReason = e.Args[1]?.ToString();
        var pausedCredentialId = e.Args.Count >= 3 ? e.Args[2]?.ToString() : null;
        var saved = store.TryUpdatePrimary(currentSettings =>
        {
            var targetProfile = currentSettings.Profiles.FirstOrDefault(p => RecoveryPlanner.SsidEquals(p.Ssid, pausedSsid));
            if (targetProfile?.PortalAuth is null) return false;
            // 若另一进程已更换门户凭据，不能用旧凭据的失败暂停新配置。
            if (!string.IsNullOrEmpty(pausedCredentialId)
                && !string.Equals(targetProfile.PortalAuth.CredentialId, pausedCredentialId, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            targetProfile.PortalAuth.Paused = true;
            targetProfile.PortalAuth.PauseReason = pauseReason;
            targetProfile.PortalAuth.LastFailureSummary = pauseReason;
            return true;
        }, out var updatedSettings);

        if (saved && updatedSettings is not null)
        {
            WifiProfileAvailability.Apply(updatedSettings.Profiles, profileInventory);
            Volatile.Write(ref settings, updatedSettings);
        }
        else
        {
            log.Write("未写回自动认证暂停状态：主配置不可用或门户配置已变更，仅保留当前会话内存暂停。");
        }
    }
    if (e.Kind == EngineEventKind.HighRiskActionCompleted)
    {
        var commandOk = e.Args[1] is true;
        var networkOk = e.Args[2] is true;
        if (Enum.TryParse<NetworkState>(e.Args[4]?.ToString(), out var finalState))
        {
            deviceFailures.Record(finalState, DateTimeOffset.UtcNow);
            Volatile.Write(ref state, finalState.ToString());
            Volatile.Write(ref lastReport, new ConnectivityReport { State = finalState, Summary = "设备恢复动作后的检测结果。" });
        }
        journal.RecordHighRisk(e.Args[0]?.ToString() ?? "", commandOk, networkOk);
        HighRiskAlertWriter.Write(new HighRiskAlert(DateTimeOffset.Now, e.Args[0]?.ToString() ?? "", commandOk,
            networkOk, e.Args[3]?.ToString(), e.Args[4]?.ToString()), Path.Combine(directory, "alerts"));
        if (currentNotifyCfg.ShouldNotify(AlertEventKind.HighRiskActionTriggered))
        {
            var actionName = e.Args[0]?.ToString() ?? "Unknown";
            var msg = new AlertNotificationMessage(Guid.NewGuid().ToString("N"), AlertEventKind.HighRiskActionTriggered,
                "NetGuardian 已执行高风险设备恢复", $"动作：{actionName}，命令执行：{commandOk}，公网恢复：{networkOk}。", Volatile.Read(ref lastReport)?.CurrentSsid, DateTimeOffset.UtcNow);
            QueueNotification(notificationToken => notifier.NotifyAsync(currentNotifyCfg, msg, notificationToken));
        }
    }
};
engine.StateChanged += (_, _) => Interlocked.Exchange(ref progressTicks, DateTimeOffset.UtcNow.UtcTicks);
using var control = new GuardianControlSession(directory, lease,
    engine.Stop, () => engine.IsChecking, () => { engine.Start(TimeSpan.FromSeconds(30)); Volatile.Write(ref state, "Running"); });

try
{
    log.Write($"后台守护启动，进程 {Environment.ProcessId}，版本 {typeof(MonitoringEngine).Assembly.GetName().Version}，配置 {Path.GetFileName(settingsPath)}，机器配置={useMachineCredentials}，运行身份={runAccountKind}");
    var webhookUnreadableLogged = false;
    if (settings.Notifications.WebhookSecretUnreadable)
    {
        webhookUnreadableLogged = true;
        log.Write("配置中的远程告警 Webhook 密文无法在本机解密，已暂时停用远程通知并保留其余配置，请重新保存告警地址。");
    }
    profileInventory = await wifi.GetProfileInventoryAsync(cancellation.Token);
    WifiProfileAvailability.Apply(settings.Profiles, profileInventory);
    nextInventoryCheck = DateTimeOffset.UtcNow.AddMinutes(1);
    engine.Start();
    // 不阻塞心跳；引擎负责单轮超时，监督负责最终发现假死。
    var firstCheck = engine.CheckNowAsync(cancellation.Token);
    var statusWriteFailing = false;
    while (!cancellation.IsCancellationRequested)
    {
        operation = "检查 stop.request";
        var stopRequest = Path.Combine(directory, "stop.request");
        if (File.Exists(stopRequest))
        {
            File.Delete(stopRequest);
            cancellation.Cancel();
            break;
        }
        operation = "手动控制 manual-control.json";
        control.Poll(DateTimeOffset.UtcNow);
        operation = "热加载 settings.json";
        if (store.TryLoad(out var loaded))
        {
            if (DateTimeOffset.UtcNow >= nextInventoryCheck)
            {
                operation = "刷新 Windows 无线配置";
                var inventory = await wifi.GetProfileInventoryAsync(cancellation.Token);
                if (inventory.Success) Volatile.Write(ref profileInventory, inventory);
                else log.Write($"Windows 无线配置暂不可读取，保留最近有效候选：{inventory.Error}");
                nextInventoryCheck = DateTimeOffset.UtcNow.AddMinutes(1);
            }
            WifiProfileAvailability.Apply(loaded.Profiles, profileInventory);
            var previousInterval = settings.Policy.CheckIntervalSeconds;
            Volatile.Write(ref settings, loaded);
            if (loaded.Notifications.WebhookSecretUnreadable && !webhookUnreadableLogged)
            {
                webhookUnreadableLogged = true;
                log.Write("配置中的远程告警 Webhook 密文无法在本机解密，已暂时停用远程通知并保留其余配置，请重新保存告警地址。");
            }
            else if (!loaded.Notifications.WebhookSecretUnreadable)
            {
                webhookUnreadableLogged = false;
            }
            if (previousInterval != loaded.Policy.CheckIntervalSeconds) engine.UpdateSchedule();
        }
        if (engine.IsChecking && DateTimeOffset.UtcNow.UtcTicks - Interlocked.Read(ref progressTicks) > TimeSpan.FromMinutes(10).Ticks)
            throw new TimeoutException("监控引擎十分钟没有进展，退出供计划任务重新启动。");
        // 心跳写入失败不能结束守护进程，否则内存中的恢复冷却与失败计数会随重启丢失。
        operation = "写入 guardian-status.json";
        var statusWritten = GuardianStatusStore.TryWrite(directory, new GuardianStatus(Environment.ProcessId, processStartedAt,
            DateTimeOffset.UtcNow, control.IsManualControl ? "ManualControl" : Volatile.Read(ref state), engine.IsChecking,
            Volatile.Read(ref lastReport), engine.FailureStreak, engine.NextCheckAt, ManualControlRequestStore.ProtocolVersion,
            runAccountKind, engine.FailedRecoveryRounds, deviceFailures.FailedSince,
            engine.RecoveryCooldownUntilUtc, engine.HighRiskCooldownUntilUtc),
            out var statusWriteError);
        if (!statusWritten && !statusWriteFailing) log.Write($"后台状态文件暂时无法写入，下一轮继续重试：{statusWriteError}");
        else if (statusWritten && statusWriteFailing) log.Write("后台状态文件已恢复写入。");
        statusWriteFailing = !statusWritten;
        operation = "首次探测";
        if (firstCheck.IsCompleted) await firstCheck;
        operation = "复核设备与 recovery-budget.json";
        if (!control.IsManualControl && !engine.IsChecking && ComputerRestartPlanner.ShouldRestart(settings,
            Volatile.Read(ref lastReport)?.State ?? NetworkState.Healthy,
            deviceFailures.FailedSince, DateTimeOffset.UtcNow,
            deviceFailures.RecoveryAttemptsCompleted))
        {
            // 重启前重新核对设备层，禁止依据恢复前的陈旧报告重启电脑。
            var fresh = await wifi.GetAdapterDiagnosticsAsync(cancellation.Token);
            // 设备复核可能耗时，发出重启命令前重新读取磁盘上的最新授权。
            if (store.TryLoadPrimary(out var restartSettings) && fresh.ProblemCode is > 0 and not 22 && !engine.IsChecking
                && ComputerRestartPlanner.ShouldRestart(restartSettings, NetworkState.AdapterFault,
                    deviceFailures.FailedSince, DateTimeOffset.UtcNow, deviceFailures.RecoveryAttemptsCompleted)
                && budget.TryReserve("ComputerRestart", DateTimeOffset.UtcNow, TimeSpan.FromHours(24)))
            {
                // 持久化预算也可能耗时，命令前再次核对当前授权与维护时段。
                if (control.IsManualControl || engine.IsChecking || !store.TryLoadPrimary(out var finalSettings)
                    || !ComputerRestartPlanner.ShouldRestart(finalSettings, NetworkState.AdapterFault,
                        deviceFailures.FailedSince, DateTimeOffset.UtcNow, deviceFailures.RecoveryAttemptsCompleted))
                    continue;
                log.Write("设备故障持续超过门槛，已预留24小时重启预算；将在60秒后重启电脑。");
                await commands.RunAsync("shutdown.exe", ["/r", "/t", "60", "/c", "NetGuardian：持续无线设备故障，执行已授权的恢复重启"], cancellation.Token);
            }
            else if (fresh.ProblemCode is null or 0 or 22) deviceFailures.Record(NetworkState.Healthy, DateTimeOffset.UtcNow);
        }
        await Task.Delay(control.IsManualControl ? TimeSpan.FromMilliseconds(250) : TimeSpan.FromSeconds(5), cancellation.Token);
    }
}
catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
catch (Exception ex)
{
    log.Write($"后台异常退出：版本 {typeof(MonitoringEngine).Assembly.GetName().Version}，进程 {Environment.ProcessId}，阶段 {operation}，HRESULT 0x{ex.HResult:X8}，{ex.GetType().FullName}，{ex.StackTrace}");
    Console.Error.WriteLine(ex);
    return 1;
}
finally
{
    // 等待已经发出的网络恢复完成收尾，再释放跨进程控制锁。
    if (!await MonitoringShutdown.StopAndWaitAsync(
        engine.Stop,
        () => engine.IsChecking,
        TimeSpan.FromSeconds(90)))
    {
        log.Write("后台停止等待超过90秒，放弃等待并释放进程锁，由计划任务负责后续恢复。");
    }
    await DrainNotificationsAsync();
    try { GuardianStatusStore.Write(directory, new GuardianStatus(Environment.ProcessId, processStartedAt, DateTimeOffset.UtcNow, "Stopped", false, RunAccountKind: runAccountKind)); }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log.Write($"无法记录停止状态：{ex.Message}"); }
}
return 0;
