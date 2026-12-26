using NetGuardian.Core.Models;
using NetGuardian.Core.Runtime;
using NetGuardian.Core.Settings;

namespace NetGuardian.Core.Portal;

public static class PortalSettingsTransaction
{
    public static AppSettings Commit(SettingsStore store, IPortalCredentialStore credentials, AppSettings original,
        string ssid, PortalAuthConfig? replacement, PortalCredential? credential)
    {
        var draft = original.CreateSnapshot();
        var profile = draft.Profiles.Single(p => p.Ssid == ssid);
        var previous = profile.PortalAuth?.CredentialId;
        var staged = credential is null ? null : replacement?.CredentialId;
        if (credential is not null && (!PortalAuthConfig.IsValidCredentialId(staged)
            || string.Equals(previous, staged, StringComparison.OrdinalIgnoreCase) || credentials.Exists(staged!)))
            throw new SettingsConflictException();

        try
        {
            if (staged is not null)
            {
                credentials.Save(staged, credential!);
                if (!credentials.TryLoad(staged, out var check) || check != credential)
                    throw new IOException("无法确认新门户凭据，原配置未更改。");
            }
            profile.PortalAuth = replacement;
            store.Save(draft);
        }
        catch
        {
            if (staged is not null) DeleteIfUnreferenced(store.Path, credentials, staged);
            throw;
        }
        if (previous is not null && !string.Equals(previous, replacement?.CredentialId, StringComparison.OrdinalIgnoreCase))
            DeleteIfUnreferenced(store.Path, credentials, previous);
        return draft;
    }

    // 清理时与配置写入共用同一把锁。主文件不可核实时保留密文，避免误删已提交或被其他网络共用的凭据。
    public static void DeleteIfUnreferenced(string path, IPortalCredentialStore credentials, string id)
    {
        try
        {
            using var lease = AtomicStateFile.Acquire(path);
            if (new SettingsStore(path).TryLoadPrimary(out var latest)
                && !latest.Profiles.Any(p => string.Equals(p.PortalAuth?.CredentialId, id, StringComparison.OrdinalIgnoreCase)))
                credentials.Delete(id);
        }
        catch (Exception ex) when (AtomicStateFile.IsStorageError(ex)) { }
    }
}
