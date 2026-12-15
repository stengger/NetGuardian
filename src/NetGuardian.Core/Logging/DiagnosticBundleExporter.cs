using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;
using NetGuardian.Core.Network;
using NetGuardian.Core.Notifications;
using NetGuardian.Core.Optimization;
using NetGuardian.Core.Runtime;
using NetGuardian.Core.Settings;

namespace NetGuardian.Core.Logging;

/// <summary>详细模式保留网络标识，两种模式都清除凭据。</summary>
public enum DiagnosticExportMode { Privacy, Detailed }

/// <summary>诊断包导出结果。</summary>
public sealed record DiagnosticBundleResult(
    string OutputZipPath,
    int FileCount,
    long TotalBytes);

/// <summary>导出用于排查故障的脱敏诊断压缩包，严格排除门户凭据与敏感密钥。</summary>
public static class DiagnosticBundleExporter
{
    private const int DefaultRecentDays = 7;
    private const long MaxSingleLogFileBytes = 5L * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    /// <summary>将脱敏配置、代理/VPN 快照、运行状态和最近 N 天日志/事件/基线打包为 zip 文件。</summary>
    public static DiagnosticBundleResult Export(
        string outputZipPath,
        AppSettings settings,
        string? dataDirectory = null,
        ProxyAndVpnSnapshot? proxySnapshotOverride = null,
        int recentDays = DefaultRecentDays,
        DiagnosticExportMode mode = DiagnosticExportMode.Privacy)
    {
        if (string.IsNullOrWhiteSpace(outputZipPath))
        {
            throw new ArgumentException("Output zip path cannot be empty.", nameof(outputZipPath));
        }

        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        var baseDir = string.IsNullOrWhiteSpace(dataDirectory) ? GuardianPaths.DefaultDirectory : dataDirectory;
        var days = Math.Clamp(recentDays, 1, 30);
        var nowUtc = DateTimeOffset.UtcNow;
        var cutoffLocalDate = DateOnly.FromDateTime(nowUtc.ToLocalTime().DateTime.AddDays(-(days - 1)));
        var cutoffMonth = new DateOnly(cutoffLocalDate.Year, cutoffLocalDate.Month, 1);

        var outputDir = Path.GetDirectoryName(outputZipPath);
        if (!string.IsNullOrWhiteSpace(outputDir))
        {
            Directory.CreateDirectory(outputDir);
        }

        var tempZip = outputZipPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var includedEntries = new List<string>();
        var redactor = new DiagnosticBundleRedactor(settings, mode);
        var settingsJson = JsonSerializer.Serialize(BuildRedactedSettingsPayload(settings), JsonOptions);
        var proxyJson = JsonSerializer.Serialize(proxySnapshotOverride ?? ProxyAndVpnInspector.Inspect(), JsonOptions);
        var files = new List<(string Source, string Entry)>
        {
            (Path.Combine(baseDir, "guardian-status.json"), "runtime/guardian-status.json"),
            (Path.Combine(baseDir, "recovery-budget.json"), "runtime/recovery-budget.json"),
            (Path.Combine(baseDir, "alerts", "pending-notifications.json"), "alerts/pending-notifications.json")
        };
        foreach (var name in new[] { OptimizationComparisonStore.FileName, AdapterTuningBackupStore.FileName })
            files.Add((Path.Combine(baseDir, name), $"optimization/{name}"));

        var logsDir = Path.Combine(baseDir, "logs");
        if (Directory.Exists(logsDir))
        {
            foreach (var file in Directory.GetFiles(logsDir).OrderBy(Path.GetFileName, StringComparer.Ordinal))
            {
                var name = Path.GetFileName(file);
                if (ShouldIncludeLogFile(name, cutoffLocalDate, cutoffMonth))
                    files.Add((file, $"logs/{name}"));
            }
        }

        // 先从结构化事件及有标签的日志识别名称，避免较早的文件中出现未关联的明文。
        // 逐文件读取，两遍之间只保留映射，避免在内存或临时目录中堆积原始日志。
        if (mode == DiagnosticExportMode.Privacy)
        {
            foreach (var (source, entry) in files)
                if (ReadOptionalFile(source, entry) is { } text)
                    redactor.Discover(entry, text);
        }
        try
        {
            using (var archive = ZipFile.Open(tempZip, ZipArchiveMode.Create, Encoding.UTF8))
            {
                void Write(string entry, string content)
                {
                    WriteTextEntry(archive, entry, redactor.Redact(entry, content));
                    includedEntries.Add(entry);
                }

                Write("settings.redacted.json", settingsJson);
                Write("environment/proxy-vpn.json", proxyJson);
                foreach (var (source, entry) in files)
                    if (ReadOptionalFile(source, entry) is { } text)
                        Write(entry, text);

                var manifest = new
                {
                    exportMode = mode == DiagnosticExportMode.Privacy ? "privacy" : "detailed",
                    networkIdentifiers = mode == DiagnosticExportMode.Privacy ? "包内一致匿名化，不含映射表" : "保留真实网络标识",
                    secretsRedacted = true,
                    exportedAtUtc = nowUtc,
                    appVersion = typeof(DiagnosticBundleExporter).Assembly
                        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                        ?? typeof(DiagnosticBundleExporter).Assembly.GetName().Version?.ToString()
                        ?? "unknown",
                    osDescription = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
                    recentDays = days,
                    excludedSensitiveDirectories = new[] { "portal-credentials" },
                    files = includedEntries
                };
                WriteTextEntry(archive, "manifest.json", JsonSerializer.Serialize(manifest, JsonOptions));
                includedEntries.Add("manifest.json");
            }

            File.Move(tempZip, outputZipPath, overwrite: true);
            var info = new FileInfo(outputZipPath);
            return new DiagnosticBundleResult(outputZipPath, includedEntries.Count, info.Length);
        }
        finally
        {
            if (File.Exists(tempZip))
            {
                File.Delete(tempZip);
            }
        }
    }

    private static object BuildRedactedSettingsPayload(AppSettings settings)
    {
        return new
        {
            schemaVersion = settings.SchemaVersion,
            language = settings.Language,
            closeBehavior = settings.CloseBehavior,
            theme = settings.Theme,
            startMonitoringOnLaunch = settings.StartMonitoringOnLaunch,
            startMinimizedToTray = settings.StartMinimizedToTray,
            autoDownloadUpdates = settings.AutoDownloadUpdates,
            showReleaseNotesAfterUpdate = settings.ShowReleaseNotesAfterUpdate,
            lastSeenReleaseNotesVersion = settings.LastSeenReleaseNotesVersion,
            logRetentionDays = settings.LogRetentionDays,
            enableComputerRestart = settings.EnableComputerRestart,
            deviceFailureMinutesBeforeRestart = settings.DeviceFailureMinutesBeforeRestart,
            policy = settings.Policy,
            notifications = new
            {
                settings.Notifications.Enabled,
                channel = settings.Notifications.Channel.ToString(),
                webhookUrl = string.IsNullOrWhiteSpace(settings.Notifications.WebhookUrl) ? "" : "[已脱敏]",
                settings.Notifications.NotifyOnOffline,
                settings.Notifications.NotifyOnRecovered,
                settings.Notifications.NotifyOnRecoveryFailed,
                settings.Notifications.NotifyOnHighRisk,
                settings.Notifications.TimeoutSeconds,
                settings.Notifications.MaxQueuedItems
            },
            profiles = settings.Profiles.Select(p => new
            {
                p.Ssid,
                p.Priority,
                p.Enabled,
                p.AutoConnect,
                portalAuth = p.PortalAuth is null
                    ? null
                    : new
                    {
                        p.PortalAuth.Enabled,
                        p.PortalAuth.Ready,
                        p.PortalAuth.Paused,
                        mode = p.PortalAuth.Mode.ToString(),
                        allowedOrigin = NotificationSettings.RedactWebhookUrl(p.PortalAuth.AllowedOrigin),
                        allowedLoginPath = p.PortalAuth.AllowedLoginPath,
                        hasCredentialId = !string.IsNullOrWhiteSpace(p.PortalAuth.CredentialId),
                        p.PortalAuth.LastAuthenticatedAt,
                        p.PortalAuth.LastFailureSummary
                    }
            }),
            excludedWifiSsids = settings.ExcludedWifiSsids
        };
    }

    private static bool ShouldIncludeLogFile(string fileName, DateOnly cutoffDate, DateOnly cutoffMonth)
    {
        if (fileName.StartsWith("app-", StringComparison.OrdinalIgnoreCase)
            && fileName.EndsWith(".log", StringComparison.OrdinalIgnoreCase)
            && fileName.Length == "app-yyyyMMdd.log".Length
            && DateOnly.TryParseExact(fileName.AsSpan(4, 8), "yyyyMMdd", out var logDate))
        {
            return logDate >= cutoffDate;
        }

        if (fileName.StartsWith("events-", StringComparison.OrdinalIgnoreCase)
            && fileName.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
            && fileName.Length == "events-yyyyMM.jsonl".Length
            && DateOnly.TryParseExact(fileName.AsSpan(7, 6), "yyyyMM", out var eventMonth))
        {
            return eventMonth >= cutoffMonth;
        }

        if (fileName.StartsWith("quality-baseline-", StringComparison.OrdinalIgnoreCase)
            && fileName.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
            && fileName.Length == "quality-baseline-yyyyMM.jsonl".Length
            && DateOnly.TryParseExact(fileName.AsSpan(17, 6), "yyyyMM", out var baselineMonth))
        {
            return baselineMonth >= cutoffMonth;
        }

        return false;
    }

    private static string? ReadOptionalFile(string path, string entry)
    {
        if (!File.Exists(path)) return null;
        try
        {
            // 固定清单内的文件也可能是指向凭据目录的符号链接。
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
                (File.GetAttributes(Path.GetDirectoryName(Path.GetFullPath(path))!) & FileAttributes.ReparsePoint) != 0)
                return null;
            using var fs = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var truncated = entry.StartsWith("logs/", StringComparison.Ordinal) && fs.Length > MaxSingleLogFileBytes;
            if (truncated)
            {
                fs.Seek(-MaxSingleLogFileBytes, SeekOrigin.End);
                // 丢弃首个残缺行，也避免从 UTF-8 多字节字符中间解码。
                while (fs.ReadByte() is var b && b != -1 && b != '\n') { }
            }
            using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var content = reader.ReadToEnd();
            return truncated && entry.EndsWith(".log", StringComparison.OrdinalIgnoreCase)
                ? "[NetGuardian] 已截断日志头部，仅保留末尾完整行。\n" + content : content;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 并发替换或独占锁定时跳过该文件，写入压缩包失败仍向上报告。
            return null;
        }
    }

    private static void WriteTextEntry(ZipArchive archive, string entryName, string content)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }
}
