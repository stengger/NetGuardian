using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NetGuardian.Core.Models;
using NetGuardian.Core.Wifi;

namespace NetGuardian.App.Presentation;

internal static class WifiProfileEditTransaction
{
    internal static async Task SetModeAsync(ISavedWifiEditor editor, WifiProfile profile, bool automatic,
        Action save, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var original = (profile.Enabled, profile.AutoConnect);
        var previous = await editor.SetAutoConnectAsync(profile.ConnectionProfileName, profile.Ssid, automatic, token);
        profile.WindowsAutoConnect = automatic;
        profile.ParticipatesInRecovery = automatic;
        try { save(); }
        catch
        {
            (profile.Enabled, profile.AutoConnect) = original;
            if (previous != automatic)
                await editor.SetAutoConnectAsync(profile.ConnectionProfileName, profile.Ssid, previous, CancellationToken.None);
            profile.WindowsAutoConnect = previous;
            throw;
        }
    }

    internal static async Task ForgetAsync(ISavedWifiEditor editor, IList<WifiProfile> profiles, WifiProfile profile,
        Action save, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var index = profiles.IndexOf(profile);
        if (index < 0 || !profile.CredentialSaved) throw new InvalidOperationException("网络配置已变化，请重新扫描。");
        // 本地无法保存时不执行不可撤销的系统删除。操作期间已取得独占控制权。
        var savedLocally = false;
        profiles.RemoveAt(index);
        try
        {
            save();
            savedLocally = true;
            await editor.ForgetAsync(profile.ConnectionProfileName, profile.Ssid, token);
        }
        catch
        {
            profiles.Insert(Math.Min(index, profiles.Count), profile);
            if (savedLocally) save();
            throw;
        }
    }
}
