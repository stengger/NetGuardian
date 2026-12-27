using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;
using NetGuardian.Core.Diagnostics;
using NetGuardian.Core.Models;
using NetGuardian.Core.Network;
using NetGuardian.Core.Notifications;
using NetGuardian.Core.Optimization;
using NetGuardian.Core.Recovery;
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
    private const int MaxSingleLogFileBytes = 5 * 1024 * 1024;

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
        DiagnosticExportMode mode = DiagnosticExportMode.Privacy) =>
        ExportCore(outputZipPath, settings, dataDirectory, proxySnapshotOverride, recentDays, mode, static () => DateTimeOffset.UtcNow);

    internal static DiagnosticBundleResult ExportAt(
        string outputZipPath, AppSettings settings, string? dataDirectory, ProxyAndVpnSnapshot? proxySnapshotOverride,
        int recentDays, DiagnosticExportMode mode, DateTimeOffset nowUtc,
        IUnattendedHealthEnvironment? machineEnvironment = null) =>
        ExportCore(outputZipPath, settings, dataDirectory, proxySnapshotOverride, recentDays, mode, () => nowUtc, machineEnvironment);

    internal static DiagnosticBundleResult ExportCore(
        string outputZipPath, AppSettings settings, string? dataDirectory, ProxyAndVpnSnapshot? proxySnapshotOverride,
        int recentDays, DiagnosticExportMode mode, Func<DateTimeOffset> clock,
        IUnattendedHealthEnvironment? machineEnvironment = null)
    {
        if (string.IsNullOrWhiteSpace(outputZipPath))
        {
            throw new ArgumentException("Output zip path cannot be empty.", nameof(outputZipPath));
        }

        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        var baseDir = string.IsNullOrWhiteSpace(dataDirectory) ? GuardianPaths.DefaultDirectory : dataDirectory;
        var days = Math.Clamp(recentDays, 1, 30);

        var outputDir = Path.GetDirectoryName(outputZipPath);
        if (!string.IsNullOrWhiteSpace(outputDir))
        {
            Directory.CreateDirectory(outputDir);
        }

        var tempZip = outputZipPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var includedEntries = new List<string>();
        var details = new List<FileDetail>();
        var redactor = new DiagnosticBundleRedactor(settings, mode);
        var settingsJson = JsonSerializer.Serialize(BuildRedactedSettingsPayload(settings), JsonOptions);
        var proxyJson = JsonSerializer.Serialize(proxySnapshotOverride ?? ProxyAndVpnInspector.Inspect(), JsonOptions);
        // 心跳和预算随时会被替换，各自的摘要与脱敏原文必须来自同一次读取。
        var statusDetail = new FileDetail("runtime/guardian-status.json");
        var statusText = ReadOptionalFile(Path.Combine(baseDir, "guardian-status.json"), statusDetail);
        if (statusDetail.ReadFailed) details.Add(statusDetail);
        if (statusText is not null && mode == DiagnosticExportMode.Privacy) redactor.Discover(statusDetail.Entry, statusText);
        var budgetPath = Path.Combine(baseDir, "recovery-budget.json");
        var budgetDetail = new FileDetail("runtime/recovery-budget.json");
        var budgetText = ReadOptionalFile(budgetPath, budgetDetail);
        var corruptBackupExists = File.Exists(budgetPath + ".corrupt");
        if (budgetDetail.ReadFailed) details.Add(budgetDetail);
        if (budgetText is not null && mode == DiagnosticExportMode.Privacy) redactor.Discover(budgetDetail.Entry, budgetText);
        if (machineEnvironment is null && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDir)),
                GuardianPaths.MachineDirectory, StringComparison.OrdinalIgnoreCase))
            machineEnvironment = new WindowsUnattendedHealthEnvironment();
        var machine = machineEnvironment?.ReadMachineSettings() ?? new MachineSettingsReadResult(false, false, null);
        // 和体检一样先读取证据再取时，避免把代理探测期间正常刷新的心跳判为未来时间。
        var nowUtc = clock();
        var today = DateOnly.FromDateTime(nowUtc.LocalDateTime);
        var cutoffLocalDate = today.AddDays(1 - days);

        var files = new List<(string Source, string Entry)>
        {
            (Path.Combine(baseDir, "alerts", "last-high-risk.json"), "alerts/last-high-risk.json"),
            (Path.Combine(baseDir, "alerts", "pending-notifications.json"), "alerts/pending-notifications.json")
        };
        foreach (var name in new[] { OptimizationComparisonStore.FileName, AdapterTuningBackupStore.FileName })
            files.Add((Path.Combine(baseDir, name), $"optimization/{name}"));
        files.Add((Path.Combine(baseDir, NetworkConfigSnapshotStore.FileName), $"diagnostics/{NetworkConfigSnapshotStore.FileName}"));

        var logsDir = Path.Combine(baseDir, "logs");
        try
        {
            foreach (var file in Directory.GetFiles(logsDir).OrderBy(Path.GetFileName, StringComparer.Ordinal))
            {
                var name = Path.GetFileName(file);
                if (ShouldIncludeLogFile(name, cutoffLocalDate, today))
                    files.Add((file, $"logs/{name}"));
            }
        }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            details.Add(new FileDetail("logs/") { ReadFailed = true, ReadError = ex.GetType().Name });
        }

        // 先从结构化事件及有标签的日志识别名称，避免较早的文件中出现未关联的明文。
        // 逐文件读取，两遍之间只保留映射，避免在内存或临时目录中堆积原始日志。
        var sources = files.Select(file => (file.Source, Detail: new FileDetail(file.Entry))).ToList();
        if (mode == DiagnosticExportMode.Privacy)
        {
            foreach (var (source, detail) in sources)
                if (ReadOptionalFile(source, detail) is { } text)
                    redactor.Discover(detail.Entry, text);
        }
        try
        {
            using (var archive = ZipFile.Open(tempZip, ZipArchiveMode.Create, Encoding.UTF8))
            {
                void Write(FileDetail detail, string content)
                {
                    var entry = detail.Entry;
                    var text = PrepareEntry(detail, content, redactor, cutoffLocalDate, today);
                    details.Add(detail);
                    if (text is null) return;
                    WriteTextEntry(archive, entry, text);
                    detail.ExportedBytes = Encoding.UTF8.GetByteCount(text);
                    includedEntries.Add(entry);
                }

                Write(new FileDetail("settings.redacted.json"), settingsJson);
                Write(new FileDetail("environment/proxy-vpn.json"), proxyJson);
                var recoverySummaryJson = JsonSerializer.Serialize(
                    BuildRecoverySummaryPayload(settings, baseDir, nowUtc, statusText, machineEnvironment, machine,
                        BuildBudgetSummary(settings.Policy, nowUtc, budgetText, budgetDetail.ReadError, corruptBackupExists)),
                    new JsonSerializerOptions(JsonOptions) { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
                Write(new FileDetail("runtime/recovery-summary.json"), recoverySummaryJson);
                if (statusText is not null) Write(statusDetail, statusText);
                if (budgetText is not null) Write(budgetDetail, budgetText);
                foreach (var (source, detail) in sources)
                {
                    if (mode == DiagnosticExportMode.Privacy && (detail.ReadFailed || detail.OriginalBytes is null))
                    {
                        if (detail.ReadFailed) details.Add(detail);
                        continue;
                    }
                    if (ReadOptionalFile(source, detail) is { } text) Write(detail, text);
                    else if (detail.ReadFailed) details.Add(detail);
                }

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
                    startLocalDate = cutoffLocalDate,
                    endLocalDate = today,
                    maxLogBytes = MaxSingleLogFileBytes,
                    fileDetails = details,
                    excludedSensitiveDirectories = new[] { "portal-credentials" },
                    files = includedEntries
                };
                WriteTextEntry(archive, "manifest.json", JsonSerializer.Serialize(manifest,
                    new JsonSerializerOptions(JsonOptions) { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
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

    private static object BuildBudgetSummary(MonitorPolicy policy, DateTimeOffset nowUtc, string? text,
        string? readError, bool corruptBackupExists)
    {
        var entries = new Dictionary<string, object>(StringComparer.Ordinal);
        var history = text is null ? null : RecoveryBudget.ParseHistory(text);
        if (text is not null && history is null) readError = "InvalidJson";
        if (history is not null)
        {
            var deviceCooldown = TimeSpan.FromMinutes(Math.Max(1, policy.HighRiskCooldownMinutes));
            var restartCooldown = ComputerRestartCoordinator.RestartCooldown;
            long Remaining(DateTimeOffset last, TimeSpan duration) =>
                Math.Max(0L, (long)Math.Ceiling((duration - (nowUtc - last)).TotalSeconds));

            foreach (var pair in history.OrderBy(item => item.Key, StringComparer.Ordinal))
            {
                if (pair.Key.Equals(RecoveryBudget.RecordResetKey, StringComparison.OrdinalIgnoreCase))
                {
                    // 重建标记对两种预算均生效。旧字段仍表示设备冷却，单项预留另按较晚的时间计算。
                    var device = Remaining(pair.Value, deviceCooldown);
                    entries[pair.Key] = new
                    {
                        lastRunUtc = pair.Value,
                        cooldownRemainingSeconds = device,
                        deviceCooldownRemainingSeconds = device,
                        computerRestartCooldownRemainingSeconds = Remaining(pair.Value, restartCooldown)
                    };
                    continue;
                }
                var cooldown = pair.Key.Equals("ComputerRestart", StringComparison.OrdinalIgnoreCase)
                    ? restartCooldown : deviceCooldown;
                entries[pair.Key] = new
                {
                    lastRunUtc = pair.Value,
                    cooldownRemainingSeconds = Remaining(RecoveryBudget.LastRun(history, pair.Key) ?? pair.Value, cooldown)
                };
            }
        }
        return new { fileExists = text is not null, corruptBackupExists, readError, entries };
    }

    private static object BuildRecoverySummaryPayload(AppSettings settings, string baseDir, DateTimeOffset nowUtc,
        string? statusText, IUnattendedHealthEnvironment? machineEnvironment, MachineSettingsReadResult machine, object highRiskBudget)
    {
        var alertPath = Path.Combine(baseDir, "alerts", "last-high-risk.json");

        GuardianStatus? guardian = null;
        if (statusText is not null)
        {
            try { guardian = StateJson.DeserializeObject<GuardianStatus>(statusText); }
            catch (JsonException) { }
        }
        var verified = machineEnvironment is not null && UnattendedHealthCheckService.EvaluateGuardianHeartbeat(
            nowUtc, machine.FileExists, new(guardian, true, statusText is not null), machineEnvironment).Severity == HealthCheckSeverity.Healthy;
        var wifi = SystemWifiAssessment.Evaluate(machine, verified ? guardian : null, nowUtc);

        object? lastHighRiskAlert = null;
        if (ReadOptionalFile(alertPath, new FileDetail("alerts/last-high-risk.json")) is { } alertText)
        {
            try
            {
                using var doc = JsonDocument.Parse(alertText);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    bool? ReadFlag(string key) => root.TryGetProperty(key, out var flag)
                        && flag.ValueKind is JsonValueKind.True or JsonValueKind.False ? flag.GetBoolean() : null;
                    lastHighRiskAlert = new
                    {
                        timestamp = root.TryGetProperty("Timestamp", out var ts) ? ts.GetString() : null,
                        action = root.TryGetProperty("Action", out var act) ? act.GetString() : null,
                        commandOk = ReadFlag("CommandOk"),
                        networkOkAfter = ReadFlag("NetworkOkAfter"),
                        stateBefore = root.TryGetProperty("StateBefore", out var sb) ? sb.GetString() : null,
                        stateAfter = root.TryGetProperty("StateAfter", out var sa) ? sa.GetString() : null
                    };
                }
            }
            catch (JsonException) { }
        }

        var suppressed = settings.Policy.IsRecoverySuppressed(nowUtc.ToLocalTime(), out var suppressReason);
        return new
        {
            capturedAtUtc = nowUtc,
            guardian = new
            {
                statusPresent = guardian is not null,
                processId = guardian?.ProcessId,
                runAccountKind = SystemWifiAssessment.Account(guardian?.RunAccountKind),
                state = guardian is null ? null : SystemWifiAssessment.State(guardian.State),
                machineHeartbeatVerified = verified,
                systemWifi = new
                {
                    severity = wifi.Severity.ToString(),
                    reason = machineEnvironment is null ? "OutsideMachineDirectory"
                        : !machine.FileExists && machine.ReadSucceeded ? "MachineSettingsMissing" : wifi.UnverifiedReason,
                    configuredCandidates = wifi.Configured,
                    lastAttemptUtc = guardian?.WifiInventory?.CheckedAtUtc,
                    lastAttemptSucceeded = guardian?.WifiInventory?.Success,
                    evidenceVerified = wifi.Inventory is not null,
                    readableProfiles = wifi.Inventory?.ReadableProfiles,
                    candidates = wifi.Inventory?.Candidates,
                    switchingSuppressed = wifi.Inventory is null ? (bool?)null : wifi.SwitchingSuppressed,
                    missingCredentials = wifi.Inventory?.MissingCredentials,
                    unavailableCredentials = wifi.Inventory?.UnavailableCredentials,
                    unverifiedCredentials = wifi.Inventory?.UnverifiedCredentials,
                    inactivePortals = wifi.Inventory?.InactivePortals,
                    individualInternetAccessVerified = false
                },
                isChecking = guardian?.IsChecking ?? false,
                heartbeatAtUtc = guardian?.HeartbeatAt,
                failureStreak = guardian?.FailureStreak ?? 0,
                failedRecoveryRounds = guardian?.FailedRecoveryRounds ?? 0,
                deviceFaultSinceUtc = guardian?.DeviceFaultSinceUtc,
                computerRestart = guardian?.ComputerRestart,
                recoveryCooldownUntilUtc = guardian?.RecoveryCooldownUntilUtc,
                highRiskCooldownUntilUtc = guardian?.HighRiskCooldownUntilUtc
            },
            policySnapshot = new
            {
                settings.Policy.CheckIntervalSeconds,
                settings.Policy.ConsecutiveFailuresBeforeRecovery,
                settings.Policy.RecoveryCooldownSeconds,
                settings.Policy.EnableHighRiskRecovery,
                settings.Policy.EnableWlanServiceRestart,
                settings.Policy.EnableAdapterRestart,
                settings.Policy.HighRiskAfterFailedRounds,
                settings.Policy.HighRiskCooldownMinutes,
                settings.Policy.PreferEthernetWhenHealthy,
                settings.EnableComputerRestart,
                settings.DeviceFailureMinutesBeforeRestart,
                settings.Policy.PauseRecoveryUntilUtc,
                settings.Policy.EnableMaintenanceWindow,
                recoverySuppressedNow = suppressed,
                recoverySuppressReason = suppressed ? suppressReason : null
            },
            highRiskBudget,
            lastHighRiskAlert
        };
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
            excludedWifiSsids = settings.ExcludedWifiSsids,
            customDiagnosticTargets = (settings.CustomDiagnosticTargets ?? [])
                .Select(SanitizeDiagnosticTarget)
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .ToArray()
        };
    }

    private static string SanitizeDiagnosticTarget(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var trimmed = raw.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && uri.Scheme is "http" or "https"
            && !string.IsNullOrWhiteSpace(uri.Host))
        {
            var host = uri.HostNameType == UriHostNameType.IPv6 ? $"[{uri.Host.Trim('[', ']')}]" : uri.Host;
            var port = uri.IsDefaultPort ? "" : $":{uri.Port}";
            return $"{uri.Scheme.ToLowerInvariant()}://{host}{port}";
        }
        return trimmed;
    }

    private sealed class FileDetail(string entry)
    {
        public string Entry { get; } = entry;
        public long? OriginalBytes { get; set; }
        public int ExportedBytes { get; set; }
        public int? OriginalCount { get; set; }
        public int ScannedCount { get; set; }
        public int ExportedCount { get; set; }
        public int InvalidCount { get; set; }
        public int OutOfRangeCount { get; set; }
        public DateOnly? StartLocalDate { get; set; }
        public DateOnly? EndLocalDate { get; set; }
        public bool Truncated { get; set; }
        public bool ReadFailed { get; set; }
        public string? ReadError { get; set; }
    }

    private static bool ShouldIncludeLogFile(string fileName, DateOnly cutoffDate, DateOnly today)
    {
        if (fileName.StartsWith("app-", StringComparison.OrdinalIgnoreCase)
            && fileName.EndsWith(".log", StringComparison.OrdinalIgnoreCase)
            && fileName.Length == "app-yyyyMMdd.log".Length
            && DateOnly.TryParseExact(fileName.AsSpan(4, 8), "yyyyMMdd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var logDate))
        {
            return logDate >= cutoffDate && logDate <= today;
        }

        // 月卷按写入时的偏移量命名，换算本地日期最多跨两天（±14 小时）。
        var earliest = cutoffDate.AddDays(-2);
        var prefix = fileName.StartsWith("events-", StringComparison.OrdinalIgnoreCase) ? "events-" : "quality-baseline-";
        return fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && fileName.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
            && fileName.Length == prefix.Length + "yyyyMM.jsonl".Length
            && DateOnly.TryParseExact(fileName.AsSpan(prefix.Length, 6), "yyyyMM", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var month)
            && month >= earliest.AddDays(1 - earliest.Day) && month <= today.AddDays(2);
    }

    private static string? PrepareEntry(FileDetail detail, string content, DiagnosticBundleRedactor redactor,
        DateOnly cutoff, DateOnly today)
    {
        var entry = detail.Entry;
        detail.OriginalBytes ??= Encoding.UTF8.GetByteCount(content);
        if (!entry.StartsWith("logs/", StringComparison.Ordinal))
        {
            detail.OriginalCount = detail.ScannedCount = detail.ExportedCount = 1;
            return redactor.Redact(entry, content);
        }

        var jsonLines = entry.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase);
        var dates = new List<DateOnly>();
        if (jsonLines)
        {
            var field = entry.StartsWith("logs/events-", StringComparison.OrdinalIgnoreCase) ? "ts" : "Timestamp";
            using var reader = new StringReader(content);
            var filtered = new StringBuilder();
            while (reader.ReadLine() is { } line)
            {
                detail.ScannedCount++;
                if (ReadLocalDate(line, field) is not { } date) detail.InvalidCount++;
                else if (date < cutoff || date > today) detail.OutOfRangeCount++;
                else
                {
                    dates.Add(date);
                    filtered.Append(line).Append('\n');
                }
            }
            content = filtered.ToString();
        }
        else detail.ScannedCount = CountLines(content);
        // 截断时没有读取整个源文件，不能把尾段行数当作原始总行数。
        if (!detail.Truncated) detail.OriginalCount = detail.ScannedCount;
        var result = redactor.Redact(entry, content);
        const string marker = "[NetGuardian] 已截断日志头部，仅保留末尾完整行。\n";
        if (Encoding.UTF8.GetByteCount(result) > MaxSingleLogFileBytes) detail.Truncated = true;
        var header = detail.Truncated && !jsonLines ? marker : "";
        if (detail.Truncated)
        {
            // JSON 转义和替换标识可能增加字节数，输出同样按完整行限制。
            var bytes = Encoding.UTF8.GetBytes(result);
            var start = bytes.Length - MaxSingleLogFileBytes + Encoding.UTF8.GetByteCount(header);
            if (start > 0)
            {
                while (start < bytes.Length && bytes[start - 1] != '\n') start++;
                result = Encoding.UTF8.GetString(bytes, start, bytes.Length - start);
            }
        }
        detail.ExportedCount = CountLines(result);
        if (detail.ExportedCount == 0 && jsonLines) return null;
        if (jsonLines)
        {
            var exported = dates.TakeLast(detail.ExportedCount);
            detail.StartLocalDate = exported.Min();
            detail.EndLocalDate = exported.Max();
        }
        else if (detail.ExportedCount > 0)
            detail.StartLocalDate = detail.EndLocalDate = DateOnly.ParseExact(Path.GetFileName(entry).AsSpan(4, 8),
                "yyyyMMdd", CultureInfo.InvariantCulture);
        return header + result;
    }

    private static int CountLines(string text) =>
        text.AsSpan().Count('\n') + (text.Length > 0 && !text.EndsWith('\n') ? 1 : 0);

    private static DateOnly? ReadLocalDate(string line, string field)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            // 兼容月卷中带 Time 的状态快照。普通事件缺失或损坏 ts 时不猜测日期。
            if (!root.TryGetProperty(field, out var value) &&
                !(field == "ts" && root.TryGetProperty("CurrentSsid", out _) && root.TryGetProperty("Time", out value)))
                return null;
            return value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out var stamp)
                ? DateOnly.FromDateTime(stamp.LocalDateTime) : null;
        }
        catch (JsonException) { return null; }
    }

    private static string? ReadOptionalFile(string path, FileDetail detail)
    {
        var log = detail.Entry.StartsWith("logs/", StringComparison.Ordinal);
        try
        {
            // 固定清单内的文件也可能是指向凭据目录的符号链接。
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
                (File.GetAttributes(Path.GetDirectoryName(Path.GetFullPath(path))!) & FileAttributes.ReparsePoint) != 0)
            {
                detail.ReadFailed = true;
                detail.ReadError = "ReparsePoint";
                return null;
            }
            using var fs = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            // 固定第一遍看到的长度，避免第二遍混入未经发现的追加数据。
            detail.OriginalBytes ??= fs.Length;
            var length = detail.OriginalBytes.Value;
            if (log)
            {
                detail.Truncated = length > MaxSingleLogFileBytes;
                var partial = false;
                if (detail.Truncated)
                {
                    fs.Position = length - MaxSingleLogFileBytes - 1;
                    partial = fs.ReadByte() != '\n';
                }
                var bytes = new byte[Math.Min(length, MaxSingleLogFileBytes)];
                fs.ReadExactly(bytes);
                var start = partial ? Array.IndexOf(bytes, (byte)'\n') + 1 : 0;
                if (partial && start == 0) return "";
                return Encoding.UTF8.GetString(bytes, start, bytes.Length - start).TrimStart('\uFEFF');
            }
            using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }
        catch (Exception ex) when (!log && detail.OriginalBytes is null && ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 并发替换或独占锁定时跳过该文件，写入压缩包失败仍向上报告。
            detail.ReadFailed = true;
            detail.ReadError = $"{ex.GetType().Name} 0x{ex.HResult:X8}";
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
