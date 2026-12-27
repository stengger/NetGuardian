using System.Text.Json;
using NetGuardian.Core.Runtime;
using NetGuardian.Core.SystemCommands;

namespace NetGuardian.Core.Recovery;

public enum RecoveryBudgetDecision { Reserved, CoolingDown, Unavailable }

public sealed record RecoveryBudgetReservation(RecoveryBudgetDecision Decision, TimeSpan Remaining = default, string? Reason = null)
{
    public bool Granted => Decision == RecoveryBudgetDecision.Reserved;
    internal DateTimeOffset? Previous { get; init; }
}

/// <summary>
/// 动作执行前持久化预算，进程重启不能绕过冷却。
/// 记录损坏时另存原文件并重建，一个冷却期内仍拒绝破坏性恢复，之后自动恢复。
/// </summary>
public sealed class RecoveryBudget(string directory)
{
    private const string FileName = "recovery-budget.json";
    // 损坏后无法得知上次执行时间，按“所有动作在重建时刻刚执行过”处理。
    internal const string RecordResetKey = "RecordReset";
    private readonly object _sync = new();

    public bool TryReserve(string action, DateTimeOffset now, TimeSpan cooldown) => Reserve(action, now, cooldown).Granted;

    public RecoveryBudgetReservation Reserve(string action, DateTimeOffset now, TimeSpan cooldown)
    {
        lock (_sync)
        {
            var path = Path.Combine(directory, FileName);
            try
            {
                using var lease = AtomicStateFile.Acquire(path);
                var history = Load(path);
                if (history is null) return ResetCorruptRecord(path, now);
                var last = LastRun(history, action);
                if (last is { } previous && now - previous < cooldown)
                    return new(RecoveryBudgetDecision.CoolingDown, cooldown - (now - previous));
                history[action] = now;
                Save(path, history);
                return new(RecoveryBudgetDecision.Reserved) { Previous = last };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new(RecoveryBudgetDecision.Unavailable, Reason: $"无法读写恢复预算记录 {AtomicStateFile.Describe(path, ex)}");
            }
        }
    }

    private static Dictionary<string, DateTimeOffset>? Load(string path)
    {
        // 不用 File.Exists 把权限错误视为首次运行。
        try { return ParseHistory(File.ReadAllText(path)); }
        catch (FileNotFoundException) { return new(StringComparer.OrdinalIgnoreCase); }
    }

    internal static Dictionary<string, DateTimeOffset>? ParseHistory(string text)
    {
        try
        {
            // 诊断与预留拒绝相同的歧义记录，重复键不能由末项覆盖较新的预算。
            using var json = JsonDocument.Parse(text);
            if (json.RootElement.ValueKind != JsonValueKind.Object) return null;
            var history = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in json.RootElement.EnumerateObject())
            {
                var name = StateJson.PropertyName(property);
                if (string.IsNullOrWhiteSpace(name) || property.Value.ValueKind != JsonValueKind.String
                    || !property.Value.TryGetDateTimeOffset(out var timestamp) || timestamp == default
                    || !history.TryAdd(name, timestamp)) return null;
            }
            // 首次运行没有预算文件。正常预留和损坏重建都至少写一项，空对象无法证明冷却已过。
            return history.Count == 0 ? null : history;
        }
        catch (JsonException) { return null; }
    }

    internal static DateTimeOffset? LastRun(Dictionary<string, DateTimeOffset> history, string action)
    {
        DateTimeOffset? last = history.TryGetValue(action, out var previous) ? previous : null;
        if (history.TryGetValue(RecordResetKey, out var reset) && (last is null || reset > last)) last = reset;
        return last;
    }

    private static RecoveryBudgetReservation ResetCorruptRecord(string path, DateTimeOffset now)
    {
        // 先保留原文件再重建；任一步失败时原文件保持不变，下次重试。
        File.Copy(path, path + ".corrupt", overwrite: true);
        Save(path, new Dictionary<string, DateTimeOffset> { [RecordResetKey] = now });
        return new(RecoveryBudgetDecision.Unavailable,
            Reason: $"恢复预算记录损坏，原文件已另存为 {FileName}.corrupt 并重建；为安全起见，一个冷却期内不执行高风险动作。");
    }

    private static void Save(string path, Dictionary<string, DateTimeOffset> history)
    {
        AtomicStateFile.Write(path, JsonSerializer.Serialize(history));
    }
}

/// <summary>持久化预算拒绝执行。动作没有发出，调用方不得按“已执行”处理。</summary>
public sealed class RecoveryBudgetDeniedException(string action, RecoveryBudgetReservation reservation)
    : InvalidOperationException(reservation.Reason ?? $"动作 {action} 仍在持久化冷却期，剩余 {reservation.Remaining}。")
{
    public string Action { get; } = action;
    public RecoveryBudgetReservation Reservation { get; } = reservation;
}

public sealed class BudgetedRecoveryService(IHighRiskRecoveryService inner, RecoveryBudget budget, Func<TimeSpan> cooldown,
    Action<string>? recoveryAttemptCompleted = null, Func<string, bool>? authorized = null,
    TimeProvider? timeProvider = null) : IHighRiskRecoveryService
{
    public Task<SystemCommandResult> RestartWlanServiceAsync(CancellationToken cancellationToken = default) =>
        RunAsync("WlanService", (token, _) => inner.RestartWlanServiceAsync(token), cancellationToken);

    public Task<SystemCommandResult> RestartAdapterAsync(string adapterName, CancellationToken cancellationToken = default) =>
        RunAsync("Adapter", (token, _) => inner.RestartAdapterAsync(adapterName, token), cancellationToken);

    public Task<SystemCommandResult> RestartVerifiedAsync(string action, string? target, TimeSpan minimumCooldown,
        Func<CancellationToken, DateTimeOffset?, Task> verify, CancellationToken cancellationToken, Action? dispatched = null) =>
        RunAsync(action, (token, last) => inner.RestartVerifiedAsync(action, target, minimumCooldown,
            (ct, _) => verify(ct, last), token, dispatched), cancellationToken, minimumCooldown);

    private async Task<SystemCommandResult> RunAsync(string action,
        Func<CancellationToken, DateTimeOffset?, Task<SystemCommandResult>> run,
        CancellationToken token, TimeSpan minimumCooldown = default)
    {
        token.ThrowIfCancellationRequested();
        var duration = cooldown();
        var reservation = budget.Reserve(action, (timeProvider ?? TimeProvider.System).GetUtcNow(),
            duration < minimumCooldown ? minimumCooldown : duration);
        // 未取得预算时动作没有发出，不能伪装成一次普通的命令失败。
        if (!reservation.Granted) throw new RecoveryBudgetDeniedException(action, reservation);
        token.ThrowIfCancellationRequested();
        if (authorized?.Invoke(action) == false)
            throw new RecoveryBudgetDeniedException(action, new(RecoveryBudgetDecision.Unavailable,
                Reason: "预算预留后授权已失效，本次未执行。"));
        var result = await run(token, reservation.Previous);
        // 未启动、异常、超时或失败均不作为升级至整机重启的完成证据。
        if (result.Ok && !token.IsCancellationRequested) recoveryAttemptCompleted?.Invoke(action);
        return result;
    }
}

public static class ComputerRestartPlanner
{
    public static bool ShouldRestart(NetGuardian.Core.Settings.AppSettings settings, NetGuardian.Core.Models.NetworkState state,
        DateTimeOffset? failedSince, DateTimeOffset now, bool recoveryAttemptsCompleted)
    {
        var policy = settings.Policy;
        // 旧配置两项均为 false 时，引擎兼容执行两种动作；单项开启则严格遵循细分授权。
        var bothActionsEnabled = policy.EnableWlanServiceRestart == policy.EnableAdapterRestart;
        return !policy.IsRecoverySuppressed(now.ToLocalTime(), out _)
            && policy.EnableHighRiskRecovery && bothActionsEnabled
            && ShouldRestart(settings.EnableComputerRestart, state, failedSince, now,
                settings.DeviceFailureMinutesBeforeRestart, recoveryAttemptsCompleted);
    }

    public static bool ShouldRestart(bool enabled, NetGuardian.Core.Models.NetworkState state,
        DateTimeOffset? failedSince, DateTimeOffset now, int minimumMinutes, bool recoveryAttemptsCompleted = false) =>
        enabled && recoveryAttemptsCompleted && state == NetGuardian.Core.Models.NetworkState.AdapterFault && failedSince is { } since
        && now - since >= TimeSpan.FromMinutes(Math.Max(10, minimumMinutes));
}
