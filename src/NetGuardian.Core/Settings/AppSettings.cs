using System.Text.Json;
using System.Text.Json.Serialization;
using NetGuardian.Core.Models;
using NetGuardian.Core.Notifications;

namespace NetGuardian.Core.Settings;

public sealed class AppSettings
{
    private static readonly JsonSerializerOptions SnapshotJsonOptions = new();
    internal SettingsSource? Source { get; set; }
    [JsonIgnore]
    public bool IsReadOnlySnapshot => Source?.ReadOnly == true;

    public int SchemaVersion { get; set; } = 1;
    public string Language { get; set; } = "zh-CN";
    private string _homeViewMode = "standard";
    public string HomeViewMode
    {
        get => _homeViewMode;
        set => _homeViewMode = string.Equals(value, "minimal", StringComparison.OrdinalIgnoreCase) ? "minimal" : "standard";
    }
    public string CloseBehavior { get; set; } = "ask";
    public bool StartMonitoringOnLaunch { get; set; }
    public bool StartMinimizedToTray { get; set; }
    public bool AutoDownloadUpdates { get; set; } = true;
    public bool ShowReleaseNotesAfterUpdate { get; set; } = true;
    public bool AutoQueryPublicIpOnOpen { get; set; } = true;
    public bool AutoRunMultiTargetOnOpen { get; set; } = true;
    public bool AutoScanWifiOnOpen { get; set; } = true;
    public string? LastSeenReleaseNotesVersion { get; set; }
    public DateTimeOffset? LastAutoUpdateCheckUtc { get; set; }
    public int AutoUpdateNetworkFailures { get; set; }
    public bool AutoUpdateRecoveryUsed { get; set; }
    public int LogRetentionDays { get; set; } = 14;
    // 整机重启只能作为设备故障的最后兜底，默认关闭。
    public bool EnableComputerRestart { get; set; }
    public int DeviceFailureMinutesBeforeRestart { get; set; } = 30;
    /// <summary>Theme mode: "auto" (follow OS), "light" or "dark".</summary>
    public string Theme { get; set; } = "auto";
    public MonitorPolicy Policy { get; set; } = new();
    public NotificationSettings Notifications { get; set; } = new();
    public List<WifiProfile> Profiles { get; set; } = [];
    public List<string> ExcludedWifiSsids { get; set; } = [];
    public List<string> CustomDiagnosticTargets { get; set; } = [];
    public List<WatchedRemoteAppConfig> WatchedRemoteApps { get; set; } = [];

    /// <summary>创建供后台任务与持久化事务使用的独立配置副本，保留必要的非序列化保护与运行时模式字段。</summary>
    public AppSettings CreateSnapshot(IEnumerable<WifiProfile>? overrideProfiles = null)
    {
        var json = JsonSerializer.Serialize(this, SnapshotJsonOptions);
        var snapshot = JsonSerializer.Deserialize<AppSettings>(json, SnapshotJsonOptions)
            ?? throw new JsonException("无法创建应用配置快照。");
        snapshot.Source = Source;
        if (Notifications is not null && snapshot.Notifications is not null)
        {
            snapshot.Notifications.WebhookSecretUnreadable = Notifications.WebhookSecretUnreadable;
            snapshot.Notifications.PreservedProtectedWebhookUrl = Notifications.PreservedProtectedWebhookUrl;
        }
        var sourceProfiles = (overrideProfiles ?? Profiles).ToList();
        if (overrideProfiles is not null)
        {
            snapshot.Profiles = JsonSerializer.Deserialize<List<WifiProfile>>(
                JsonSerializer.Serialize(sourceProfiles, SnapshotJsonOptions), SnapshotJsonOptions) ?? [];
        }
        for (var i = 0; i < Math.Min(sourceProfiles.Count, snapshot.Profiles.Count); i++)
        {
            snapshot.Profiles[i].WindowsAutoConnect = sourceProfiles[i].WindowsAutoConnect;
        }
        return snapshot;
    }

    /// <summary>在独立编辑快照保存成功后，一并接收锁内合并的最新设置和下次编辑基线。</summary>
    public void AcceptSavedSnapshot(AppSettings saved, bool acceptWifiModes = true) =>
        SettingsMerge.Publish(this, saved, acceptWifiModes);
}

public sealed class WatchedRemoteAppConfig
{
    public string Id { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string? ServiceName { get; set; }
    public string? ProcessName { get; set; }
    public bool Enabled { get; set; } = true;
}
