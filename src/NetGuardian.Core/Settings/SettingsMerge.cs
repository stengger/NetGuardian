using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using NetGuardian.Core.Models;
using NetGuardian.Core.Notifications;

namespace NetGuardian.Core.Settings;

// 一个快照只携带读取时的源文档，保留磁盘上的密文，不把编辑基线序列化进配置。
internal sealed record SettingsSource(string? Document, bool ReadOnly = false);

public sealed class SettingsConflictException() : IOException("配置已变更或不可用，未覆盖原文件。请重新加载配置后再试。");

internal static class SettingsMerge
{
    // 与 JSON 使用同一套持久字段，排除 WindowsAutoConnect 等运行时属性。
    private static class Fields<T>
    {
        internal static readonly JsonPropertyInfo[] All = JsonSerializerOptions.Default.GetTypeInfo(typeof(T))
            .Properties.Where(p => p.Get is not null && p.Set is not null).ToArray();
    }

    public static void Merge(AppSettings baseline, AppSettings draft, AppSettings latest)
    {
        // 高风险总开关开启时，旧版用两个关闭的细分开关表示允许两项动作。维护起止相同则不限制恢复。
        // 这两组设置各自作为一个整体检查，不能拼出双方都未选择的授权或时间段。
        bool Conflicts(Func<AppSettings, object> group)
        {
            var original = group(baseline);
            var mine = group(draft);
            var theirs = group(latest);
            return !Equals(original, mine) && !Equals(original, theirs) && !Equals(mine, theirs);
        }

        if (Conflicts(static s => new
            {
                s.EnableComputerRestart, s.DeviceFailureMinutesBeforeRestart,
                s.Policy.EnableHighRiskRecovery, s.Policy.EnableWlanServiceRestart, s.Policy.EnableAdapterRestart
            }) || Conflicts(static s => new
            {
                s.Policy.EnableMaintenanceWindow, s.Policy.MaintenanceStartTime, s.Policy.MaintenanceEndTime
            }))
            throw new SettingsConflictException();

        MergeFields(baseline, draft, latest);
    }

    private static void MergeFields<T>(T baseline, T draft, T latest) where T : class
    {
        foreach (var property in Fields<T>.All)
        {
            var original = property.Get!(baseline);
            var mine = property.Get(draft);
            var theirs = property.Get(latest);
            if (Same(original, theirs) || Same(mine, theirs)) continue;
            if (Same(original, mine))
                property.Set!(draft, theirs);
            else if (original is MonitorPolicy a && mine is MonitorPolicy b && theirs is MonitorPolicy c)
                MergeFields(a, b, c);
            else if (original is List<WifiProfile> before && mine is List<WifiProfile> profiles && theirs is List<WifiProfile> current)
                MergeProfiles(before, profiles, current);
            else
                // 门户配置、告警目标及普通列表整体比较，不能用过期凭据的失败信息拼接新凭据。
                throw new SettingsConflictException();
        }
    }

    private static void MergeProfiles(List<WifiProfile> baseline, List<WifiProfile> draft, List<WifiProfile> latest)
    {
        static Dictionary<string, WifiProfile> Index(IEnumerable<WifiProfile> profiles)
        {
            var index = new Dictionary<string, WifiProfile>(StringComparer.Ordinal);
            foreach (var profile in profiles)
                if (!index.TryAdd(profile.Ssid, profile)) throw new SettingsConflictException();
            return index;
        }

        var original = Index(baseline);
        var mine = Index(draft);
        var theirs = Index(latest);
        // 同时有行增删时不猜测改名或排除关系。后台对原有网络的局部更新仍可与前台导入、调序合并。
        if (!original.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(theirs.Keys))
            throw new SettingsConflictException();
        foreach (var (ssid, previous) in original)
        {
            if (mine.TryGetValue(ssid, out var edited)) MergeFields(previous, edited, theirs[ssid]);
            else if (!Same(previous, theirs[ssid])) throw new SettingsConflictException();
        }
    }

    private static bool Same(object? left, object? right)
    {
        if (Equals(left, right)) return true;
        if (left is null || right is null || left is string || left.GetType().IsValueType) return false;
        if (left is NotificationSettings a && right is NotificationSettings b
            && (a.WebhookSecretUnreadable != b.WebhookSecretUnreadable
                || a.PreservedProtectedWebhookUrl != b.PreservedProtectedWebhookUrl)) return false;
        return JsonNode.DeepEquals(JsonSerializer.SerializeToNode(left), JsonSerializer.SerializeToNode(right));
    }

    // 主窗口、编辑弹窗和监控共用对象，保留仍在列表中的行及其非持久化模式。
    public static void Publish(AppSettings target, AppSettings saved, bool acceptWifiModes)
    {
        if (ReferenceEquals(target, saved)) return;
        var existing = target.Profiles.GroupBy(p => p.Ssid, StringComparer.Ordinal)
            .Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single(), StringComparer.Ordinal);
        var rows = new List<WifiProfile>(saved.Profiles.Count);
        foreach (var profile in saved.Profiles)
        {
            if (!existing.Remove(profile.Ssid, out var row))
            {
                rows.Add(profile);
                continue;
            }
            // 盘点返回的 null 表示模式未知。纯磁盘合并没有盘点信息，只有同一配置才能保留原值。
            if (acceptWifiModes || row.ConnectionProfileName != profile.ConnectionProfileName)
                row.WindowsAutoConnect = profile.WindowsAutoConnect;
            foreach (var field in Fields<WifiProfile>.All)
            {
                var value = field.Get!(profile);
                if (!Same(field.Get(row), value)) field.Set!(row, value);
            }
            rows.Add(row);
        }
        foreach (var field in Fields<AppSettings>.All)
        {
            if (field.Name == nameof(AppSettings.Profiles)) continue;
            var value = field.Get!(saved);
            if (!Same(field.Get(target), value)) field.Set!(target, value);
        }
        target.Profiles = rows;
        target.Source = saved.Source;
    }
}
