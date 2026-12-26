using NetGuardian.Core.Models;

namespace NetGuardian.Core.Wifi;

public sealed record WifiProfileInventory(bool Success, IReadOnlyList<string> Names, string? Error = null);

public static class WifiProfileAvailability
{
    // WLAN 和 netsh 均按配置名连接。先检查全部映射，隐藏或手动管理的冲突项也可能被同名请求选中。
    // 是否存在凭据由各运行身份另行核对，不能依赖配置文件中的旧标记。
    internal static IEnumerable<WifiProfile> ConfiguredForRecovery(IEnumerable<WifiProfile> profiles)
    {
        var all = profiles as WifiProfile[] ?? profiles.ToArray();
        var ssids = all.ToLookup(p => p.Ssid, StringComparer.Ordinal);
        var names = all.ToLookup(p => p.ConnectionProfileName, StringComparer.Ordinal);
        return all.Where(p => p.ParticipatesInRecovery && !string.IsNullOrWhiteSpace(p.Ssid)
            && WifiClient.IsRecoveryProfileName(p.ConnectionProfileName)
            && ssids[p.Ssid].Count() == 1 && names[p.ConnectionProfileName].Count() == 1);
    }

    /// <summary>Windows 的现有配置是凭据可用性的依据；服务故障时不清空最近有效标记。</summary>
    public static void Apply(IEnumerable<WifiProfile> profiles, WifiProfileInventory inventory)
    {
        if (!inventory.Success) return;
        var saved = inventory.Names.ToHashSet(StringComparer.Ordinal);
        foreach (var profile in profiles) profile.CredentialSaved = saved.Contains(profile.ConnectionProfileName);
    }
}
