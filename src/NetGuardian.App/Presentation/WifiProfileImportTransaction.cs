using System;
using System.Collections.Generic;
using System.Text.Json;
using NetGuardian.Core.Models;
using NetGuardian.Core.Settings;
using NetGuardian.Core.Wifi;

namespace NetGuardian.App.Presentation;

internal static class WifiProfileImportTransaction
{
    public static (AppSettings Snapshot, WifiProfileImportResult Result) PrepareAndSave(
        AppSettings settings, IEnumerable<WifiProfile> profiles, SavedWifiProfileInventory inventory,
        string? currentSsid, Action<AppSettings> save)
    {
        // 使用保留非序列化保护字段的快照，避免自动导入保存时覆盖无法解密的告警密文。
        var snapshot = settings.CreateSnapshot(profiles);
        var result = SavedWifiProfileImporter.Apply(snapshot, inventory, currentSsid);
        if (result.Changed) save(snapshot);
        return (snapshot, result);
    }
}
