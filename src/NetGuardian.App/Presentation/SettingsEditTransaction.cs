using System;
using System.IO;
using NetGuardian.Core.Settings;

namespace NetGuardian.App.Presentation;

internal static class SettingsEditTransaction
{
    internal static bool TryPrepareMonitoring(SettingsStore store, AppSettings current,
        Action<AppSettings> publish, Action<Exception> report)
    {
        AppSettings? saved;
        try { saved = store.InitializePrimaryIfNew(current); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            report(ex);
            return false;
        }
        if (saved is not null) publish(saved);
        return true;
    }

    // 写入失败只丢弃草稿。冲突后重新读取基线，让用户可以在新配置上重新编辑。
    internal static bool TryCommit(SettingsStore store, AppSettings draft, Action<AppSettings> edit,
        Action<AppSettings> publish, Action<Exception> report)
    {
        edit(draft);
        try { store.Save(draft); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (ex is SettingsConflictException && store.TryLoadPrimary(out var latest)) publish(latest);
            report(ex);
            return false;
        }
        publish(draft);
        return true;
    }
}
