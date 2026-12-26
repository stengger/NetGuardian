using System;
using System.Threading;
using System.Threading.Tasks;
using NetGuardian.Core.Settings;

namespace NetGuardian.App.Updates;

internal readonly record struct AutoUpdateSchedule(DateTimeOffset? Last, int Failures, bool RecoveryUsed)
{
    // 串行等待，保留 WPF 上下文。每分钟仅判断是否到期，不额外发起联网探测。
    public static async Task RunAsync(Func<Task> tick, CancellationToken lifetime,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        delay ??= Task.Delay;
        try
        {
            await delay(TimeSpan.FromSeconds(5), lifetime);
            while (!lifetime.IsCancellationRequested)
            {
                await tick();
                if (lifetime.IsCancellationRequested) break;
                await delay(TimeSpan.FromMinutes(1), lifetime);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    }

    public static AutoUpdateSchedule Read(AppSettings settings) =>
        new(settings.LastAutoUpdateCheckUtc, settings.AutoUpdateNetworkFailures, settings.AutoUpdateRecoveryUsed);

    public void Commit(SettingsStore store, AppSettings draft, AutoUpdateSchedule previous, Action<AppSettings> publish)
    {
        // 冷却和退避是同一笔预留。即使时间戳相同也不能重复占用，或拼接两次检查的状态。
        Apply(draft);
        try { store.Save(draft, current => current.AutoDownloadUpdates && Read(current) == previous); }
        catch (Exception ex) when (ex is SettingsConflictException or OperationCanceledException)
        {
            if (store.TryLoadPrimary(out var latest)) publish(latest);
            throw;
        }
        publish(draft);
    }

    public void Apply(AppSettings settings)
    {
        settings.LastAutoUpdateCheckUtc = Last;
        settings.AutoUpdateNetworkFailures = Failures;
        settings.AutoUpdateRecoveryUsed = RecoveryUsed;
    }

    // 先计算本次若再次遇到网络错误应保存的进度。提前补查不消耗原有的定时重试次数。
    public AutoUpdateSchedule? Plan(DateTimeOffset now, TimeSpan cooldown, bool networkRestored)
    {
        if (Last is not { } last || now < last || now - last >= cooldown)
            return new(now, 1, false);

        var interval = Failures switch
        {
            1 => TimeSpan.FromMinutes(5),
            2 => TimeSpan.FromMinutes(30),
            3 => TimeSpan.FromMinutes(120),
            _ => cooldown
        };
        if (now - last >= interval) return new(now, Failures + 1, RecoveryUsed);
        if (networkRestored && !RecoveryUsed && Failures is >= 1 and <= 4 && now - last >= TimeSpan.FromMinutes(1))
            return new(now, Failures, true);
        return null;
    }
}
