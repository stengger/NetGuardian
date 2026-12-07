using System;
using System.Threading;
using System.Threading.Tasks;
using NetGuardian.Core.Settings;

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
    TimeSpan? cooldown = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly TimeSpan _cooldown = cooldown ?? TimeSpan.FromHours(6);
    private int _running;

    public async Task<bool> TryRunAsync()
    {
        if (Interlocked.Exchange(ref _running, 1) != 0) return false;
        try
        {
            if (!settings.AutoDownloadUpdates || !isActive() || !isInstalledDirectory() || isBusy()
                || getPhase() is UpdatePhase.Ready or UpdatePhase.Installing or UpdatePhase.WaitingForExit)
                return false;

            var now = _clock.GetUtcNow();
            var previous = settings.LastAutoUpdateCheckUtc;
            if (previous is { } last && now - last < _cooldown) return false;

            settings.LastAutoUpdateCheckUtc = now;
            try { saveSettings(); }
            catch
            {
                settings.LastAutoUpdateCheckUtc = previous;
                throw;
            }

            var checkedPhase = await checkAsync();
            RecordOutcome(checkedPhase);
            if (checkedPhase != UpdatePhase.Available || getPhase() != UpdatePhase.Available
                || !settings.AutoDownloadUpdates || !isActive() || isBusy())
                return false;

            var downloadedPhase = await downloadAsync();
            RecordOutcome(downloadedPhase);
            return downloadedPhase == UpdatePhase.Ready && isActive();
        }
        catch (Exception ex)
        {
            if (isActive()) log(ex);
            return false;
        }
        finally { Volatile.Write(ref _running, 0); }
    }

    private void RecordOutcome(UpdatePhase? phase)
    {
        if (!isActive()) return;
        if (phase == UpdatePhase.Failed && getError() is { } error) log(error);
        if (phase is null or UpdatePhase.Cancelled)
            log((phase == UpdatePhase.Cancelled ? getError() : null) ?? new OperationCanceledException());
    }
}
