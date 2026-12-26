using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using NetGuardian.Core.Runtime;

namespace NetGuardian.Core.Settings;

public sealed class SettingsStore
{
    private readonly object _syncRoot = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public SettingsStore(string? path = null)
    {
        Path = path ?? GetDefaultPath();
    }

    public string Path { get; }
    private string BackupPath => Path + ".bak";

    /// <summary>授权复核只读取主文件，失败时既不回退也不修复。</summary>
    public bool TryLoadPrimary(out AppSettings settings)
    {
        lock (_syncRoot) return TryRead(Path, out settings, out _);
    }

    // 热加载遇到占用或权限异常时保留内存中的有效配置。
    public bool TryLoad(out AppSettings settings)
    {
        lock (_syncRoot)
            return TryRead(Path, out settings, out var unavailable)
                || (unavailable is null && TryReadBackup(out settings));
    }

    private bool TryReadBackup(out AppSettings settings)
    {
        if (!TryRead(BackupPath, out settings, out _)) return false;
        // 备份无法证明主文件最近一次授权或暂停状态。普通偏好和无线配置仍可恢复。
        settings.Source = new(null, ReadOnly: true);
        settings.EnableComputerRestart = false;
        settings.Policy.EnableHighRiskRecovery = false;
        foreach (var profile in settings.Profiles)
            if (profile.PortalAuth is { } portal) portal.Ready = false;
        return true;
    }

    public AppSettings Load()
    {
        lock (_syncRoot)
        {
            if (TryRead(Path, out var settings, out var unavailable)) return settings;
            if (!TryReadBackup(out var backup))
            {
                settings.Source = new(null, ReadOnly: unavailable is not null || File.Exists(Path) || File.Exists(BackupPath));
                return settings;
            }
            if (unavailable is not null) return backup;

            try
            {
                using var lease = AtomicStateFile.Acquire(Path);
                // 等待写锁期间另一实例可能已保存了新配置。
                if (TryRead(Path, out settings, out unavailable)) return settings;
                if (unavailable is null && TryReadBackup(out var latest))
                {
                    backup = latest;
                    WriteAndConfirm(backup, keepBackup: false);
                }
            }
            catch (Exception ex) when (AtomicStateFile.IsStorageError(ex))
            {
                // 只读目录也可以使用已验证的备份，不覆盖无法读取的主文件。
                return TryLoadPrimary(out settings) ? settings : backup;
            }
            return backup;
        }
    }

    /// <summary>仅为首次加载时确实不存在主文件和备份的实例建立默认基线。已有配置绝不在启动监控时重建。</summary>
    public AppSettings? InitializePrimaryIfNew(AppSettings loaded)
    {
        lock (_syncRoot)
        {
            if (loaded.Source is not { Document: null, ReadOnly: false }) return null;
            using var lease = AtomicStateFile.Acquire(Path);
            if (TryRead(Path, out var latest, out var unavailable)) return latest;
            if (unavailable is not null) throw unavailable;
            if (File.Exists(Path) || File.Exists(BackupPath) || Directory.Exists(BackupPath))
                throw new SettingsConflictException();

            // 界面可能已经有未保存的编辑，首次监控只能持久化程序默认值。
            var defaults = new AppSettings();
            Normalize(defaults);
            WriteAndConfirm(defaults, keepBackup: false, createOnly: true);
            return defaults;
        }
    }

    public void Save(AppSettings settings) => Save(settings, null);

    /// <summary>写锁内复核业务条件，再把本次编辑合并到最新主配置。未读过文件的新实例表示显式完整写入。</summary>
    public void Save(AppSettings settings, Func<AppSettings, bool>? allow)
    {
        lock (_syncRoot)
        {
            var draft = settings.CreateSnapshot();
            Normalize(draft);
            try
            {
                using var lease = AtomicStateFile.Acquire(Path);
                var valid = TryRead(Path, out var current, out var unavailable);
                if (unavailable is not null) throw unavailable;
                if (draft.Source is { } source)
                {
                    if (source.ReadOnly || !valid && (source.Document is not null || File.Exists(Path) || File.Exists(BackupPath)))
                        throw new SettingsConflictException();
                    if (valid && source.Document != current.Source!.Document)
                    {
                        var original = source.Document is null ? new AppSettings() : DeserializeFromStorage(source.Document)!;
                        Normalize(original);
                        SettingsMerge.Merge(original, draft, current);
                        Normalize(draft);
                    }
                }
                if (allow is not null && !allow(current)) throw new OperationCanceledException();
                WriteAndConfirm(draft, valid, createOnly: !valid && draft.Source is { Document: null });
                settings.AcceptSavedSnapshot(draft, acceptWifiModes: false);
            }
            catch (Exception ex) when (ex is not SettingsConflictException && AtomicStateFile.IsStorageError(ex))
            {
                throw AtomicStateFile.WriteError(Path, ex);
            }
        }
    }

    private void WriteAndConfirm(AppSettings draft, bool keepBackup, bool createOnly = false)
    {
        var json = SerializeForStorage(draft);
        AtomicStateFile.Write(Path, json, keepBackup ? BackupPath : null, createOnly);
        if (AtomicStateFile.Read(Path) != json) throw new IOException("无法确认已保存的配置。");
        draft.Source = new(json);
    }

    /// <summary>
    /// 在跨进程写锁保护下执行主配置文件的读-改-写，避免后台局部更新覆盖界面并发保存的新配置。
    /// 仅操作有效主文件；主文件缺失、损坏或不可读时不回退备份，也不写入。
    /// </summary>
    public bool TryUpdatePrimary(Func<AppSettings, bool> mutator, out AppSettings? updatedSettings)
    {
        ArgumentNullException.ThrowIfNull(mutator);
        updatedSettings = null;
        lock (_syncRoot)
        {
            try
            {
                using var lease = AtomicStateFile.Acquire(Path);
                if (!TryRead(Path, out var current, out var unavailable) || unavailable is not null)
                    return false;
                if (!mutator(current))
                    return false;
                Normalize(current);
                WriteAndConfirm(current, keepBackup: true);
                updatedSettings = current;
                return true;
            }
            catch (Exception ex) when (AtomicStateFile.IsStorageError(ex))
            {
                return false;
            }
        }
    }

    private static void Normalize(AppSettings settings)
    {
        settings.ExcludedWifiSsids ??= [];
        settings.CustomDiagnosticTargets = (settings.CustomDiagnosticTargets ?? [])
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => item.Trim())
            .Where(item => item.Length <= 253)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(6)
            .ToList();
        settings.WatchedRemoteApps = (settings.WatchedRemoteApps ?? [])
            .Where(app => app is not null && !string.IsNullOrWhiteSpace(app.DisplayName)
                && (!string.IsNullOrWhiteSpace(app.ServiceName) || !string.IsNullOrWhiteSpace(app.ProcessName)))
            .Select(app => new WatchedRemoteAppConfig
            {
                Id = string.IsNullOrWhiteSpace(app.Id) ? app.DisplayName.Trim().ToLowerInvariant() : app.Id.Trim(),
                DisplayName = app.DisplayName.Trim(),
                ServiceName = string.IsNullOrWhiteSpace(app.ServiceName) ? null : app.ServiceName.Trim(),
                ProcessName = string.IsNullOrWhiteSpace(app.ProcessName) ? null : app.ProcessName.Trim(),
                Enabled = app.Enabled
            })
            .GroupBy(app => app.Id, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .Take(16)
            .ToList();
        settings.Policy.Normalize();
        settings.Notifications ??= new();
        settings.Notifications.Normalize();
        settings.LogRetentionDays = Math.Clamp(settings.LogRetentionDays, 1, 90);
        settings.DeviceFailureMinutesBeforeRestart = Math.Clamp(settings.DeviceFailureMinutesBeforeRestart, 10, 24 * 60);
        settings.Profiles = settings.Profiles
            .Where(profile => !string.IsNullOrWhiteSpace(profile.Ssid))
            .OrderBy(profile => profile.Priority)
            .ToList();
        foreach (var profile in settings.Profiles)
            profile.PortalAuth?.Normalize();
    }

    private static bool TryRead(string path, out AppSettings settings, out Exception? unavailable)
    {
        settings = new AppSettings();
        unavailable = null;
        try
        {
            var json = AtomicStateFile.Read(path);
            var loaded = DeserializeFromStorage(json);
            if (loaded?.Policy is null || loaded.Profiles is null || loaded.Profiles.Any(profile => profile is null)) return false;
            Normalize(loaded);
            loaded.Source = new(json);
            settings = loaded;
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException or InvalidOperationException or CryptographicException)
        {
            return false;
        }
        catch (Exception ex) when (AtomicStateFile.IsStorageError(ex))
        {
            unavailable = ex;
            return false;
        }
    }

    private static string GetDefaultPath()
    {
        return System.IO.Path.Combine(GuardianPaths.DefaultDirectory, "settings.json");
    }

    private static string SerializeForStorage(AppSettings settings)
    {
        var node = JsonNode.Parse(JsonSerializer.Serialize(settings, JsonOptions)) as JsonObject
            ?? throw new JsonException("无法序列化应用配置。");
        if (node["notifications"] is JsonObject notifications)
        {
            var storedWebhook = settings.Notifications is { WebhookSecretUnreadable: true, WebhookUrl.Length: 0, PreservedProtectedWebhookUrl.Length: > 0 }
                ? settings.Notifications.PreservedProtectedWebhookUrl
                : DpapiSecretProtection.Protect(settings.Notifications?.WebhookUrl ?? string.Empty);
            notifications["webhookUrl"] = storedWebhook;
        }

        return node.ToJsonString(JsonOptions);
    }

    private static AppSettings? DeserializeFromStorage(string json)
    {
        if (JsonNode.Parse(json) is not JsonObject node) return null;
        string? preservedProtectedWebhook = null;
        var webhookSecretUnreadable = false;

        if (node.TryGetPropertyValue("notifications", out var notificationsNode) && notificationsNode is not null)
        {
            if (notificationsNode is not JsonObject notifications)
                throw new JsonException("notifications 字段必须为 JSON 对象。");
            if (notifications.TryGetPropertyValue("webhookUrl", out var webhookNode) && webhookNode is not null)
            {
                if (webhookNode is not JsonValue value || !value.TryGetValue<string>(out var storedWebhook))
                    throw new JsonException("notifications.webhookUrl 必须为字符串。");

                try
                {
                    notifications["webhookUrl"] = DpapiSecretProtection.Unprotect(storedWebhook);
                }
                catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException)
                {
                    // 单字段密文不可解密时隔离处理，避免整份配置判定损坏或回退旧备份恢复已撤销的授权。
                    notifications["webhookUrl"] = string.Empty;
                    webhookSecretUnreadable = true;
                    preservedProtectedWebhook = storedWebhook;
                }
            }
        }

        var loaded = node.Deserialize<AppSettings>(JsonOptions);
        if (loaded is not null && webhookSecretUnreadable)
        {
            loaded.Notifications ??= new();
            loaded.Notifications.WebhookUrl = string.Empty;
            loaded.Notifications.WebhookSecretUnreadable = true;
            loaded.Notifications.PreservedProtectedWebhookUrl = preservedProtectedWebhook;
        }

        return loaded;
    }
}
