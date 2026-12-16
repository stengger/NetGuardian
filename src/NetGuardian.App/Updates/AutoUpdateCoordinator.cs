using System;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using NetGuardian.Core.Settings;
using NetGuardian.Core.Updates;

namespace NetGuardian.App.Updates;

internal sealed class AutoUpdateCoordinator(
    AppSettings settings,
    Func<bool> isInstalledDirectory,
    Func<bool> isActive,
    Func<UpdatePhase> getPhase,
    Func<bool> isBusy,
    Action saveSettings,
    Func<Task<UpdatePhase?>> checkAsync,
    Func<Task<UpdatePhase?>> downloadAsync,
    Func<Exception?> getError,
    Action<Exception> log,
    TimeProvider? timeProvider = null,
    TimeSpan? cooldown = null,
    Func<bool>? stillEnabled = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly TimeSpan _cooldown = cooldown ?? TimeSpan.FromHours(6);
    private int _running;

    public async Task<bool> TryRunAsync(bool networkRestored = false)
    {
        if (Interlocked.Exchange(ref _running, 1) != 0) return false;
        try
        {
            if (!settings.AutoDownloadUpdates || !isActive() || isBusy()
                || getPhase() is UpdatePhase.Ready or UpdatePhase.Installing or UpdatePhase.WaitingForExit)
                return false;

            var now = _clock.GetUtcNow();
            var previous = AutoUpdateSchedule.Read(settings);
            if (previous.Plan(now, _cooldown, networkRestored) is not { } retry
                || !isInstalledDirectory() || stillEnabled?.Invoke() == false) return false;

            // 先占用正常冷却，只有明确的网络失败才缩短下一次等待。
            var reserved = new AutoUpdateSchedule(now, 0, false);
            Save(reserved, previous);

            UpdatePhase? phase;
            bool downloading = false;
            Exception? error;
            try
            {
                phase = await checkAsync();
                if (!isActive()) return false;
                if (phase == UpdatePhase.Available && getPhase() == UpdatePhase.Available
                    && settings.AutoDownloadUpdates && !isBusy() && stillEnabled?.Invoke() != false)
                {
                    downloading = true;
                    phase = await downloadAsync();
                    if (!isActive()) return false;
                }
                // 主动取消会使 UpdateSession 代数失效并返回 null，不能借用后续手动会话的错误。
                error = phase switch
                {
                    null => new OperationCanceledException(),
                    UpdatePhase.Cancelled => getError() ?? new OperationCanceledException(),
                    UpdatePhase.Failed => getError(),
                    _ => null
                };
            }
            catch (Exception ex)
            {
                if (!isActive()) return false;
                phase = UpdatePhase.Failed;
                error = ex;
            }
            if (error is not null)
            {
                var timeout = phase == UpdatePhase.Cancelled && !downloading && error is OperationCanceledException;
                log(timeout ? new TimeoutException() : error);
                if (settings.AutoDownloadUpdates && AutoUpdateSchedule.Read(settings) == reserved &&
                    (timeout || error is UpdateException { Error: UpdateError.Network or UpdateError.RateLimited }
                        or HttpRequestException or SocketException or TimeoutException))
                {
                    Save(retry with { Last = _clock.GetUtcNow() }, reserved);
                }
            }
            return downloading && phase == UpdatePhase.Ready && settings.AutoDownloadUpdates && isActive();
        }
        catch (Exception ex)
        {
            if (isActive()) log(ex);
            return false;
        }
        finally { Volatile.Write(ref _running, 0); }
    }

    private void Save(AutoUpdateSchedule next, AutoUpdateSchedule previous)
    {
        next.Apply(settings);
        try { saveSettings(); }
        catch
        {
            previous.Apply(settings);
            throw;
        }
    }

    internal static string DescribeFailure(Exception error, UpdateRouteStatus? status)
    {
        // 异常和线路原因可能含临时令牌、代理或本机路径，只允许固定类别及三位 HTTP 状态码。
        var category = error is UpdateException update ? update.Error.ToString() : error.GetType().Name;
        if (status is null) return category;
        var failures = status.Failures.Take(3).Select(f => $"{f.Route}/{f.Step} {SafeReason(f.Reason)}");
        return string.Join(" | ", failures.Prepend($"{category} {status.Route}/{status.Step}"));

        static string SafeReason(string reason) => reason switch
        {
            "请求超时。" => "Timeout",
            "无法建立连接或连接中断。" => "Connection",
            { Length: 8 } when reason.StartsWith("HTTP ", StringComparison.Ordinal)
                && reason.AsSpan(5).IndexOfAnyExceptInRange('0', '9') < 0 => reason,
            _ => "Failed"
        };
    }
}
