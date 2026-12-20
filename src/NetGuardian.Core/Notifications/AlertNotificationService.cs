using System.Net.Http;
using System.Text;
using System.Text.Json;
using NetGuardian.Core.Logging;
using NetGuardian.Core.Runtime;

namespace NetGuardian.Core.Notifications;

/// <summary>单次通知发送结果。</summary>
public sealed record NotificationDispatchResult(
    bool Succeeded,
    bool QueuedForRetry,
    string? ErrorMessage);

/// <summary>负责构建通知负载、发送远程 Webhook 以及维护磁盘离线重试队列。</summary>
public sealed class AlertNotificationService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    // 同一进程的短事务先排队，避免并发实例同时争抢跨进程锁耗尽重试次数。
    private static readonly object QueueWrites = new();
    private readonly string _queueFilePath;
    private readonly ILogSink? _log;
    private readonly Func<NotificationChannelType, string, string, int, CancellationToken, Task<(bool Ok, string? Error)>> _transport;

    public AlertNotificationService(
        string? dataDirectory = null,
        ILogSink? log = null,
        HttpMessageHandler? httpHandler = null,
        Func<string, string, int, CancellationToken, Task<(bool Ok, string? Error)>>? transport = null)
    {
        var baseDir = string.IsNullOrWhiteSpace(dataDirectory) ? GuardianPaths.DefaultDirectory : dataDirectory;
        _queueFilePath = Path.Combine(baseDir, "alerts", "pending-notifications.json");
        _log = log;
        _transport = transport is null
            ? (channel, url, json, timeoutSec, ct) => PostJsonAsync(channel, url, json, timeoutSec, httpHandler, ct)
            : (_, url, json, timeoutSec, ct) => transport(url, json, timeoutSec, ct);
    }

    public string QueueFilePath => _queueFilePath;

    /// <summary>读取当前持久化等待补发的通知队列快照。</summary>
    public IReadOnlyList<AlertNotificationMessage> GetPendingSnapshot()
    {
        try { return LoadQueueUnsafe(); }
        catch (Exception ex) when (IsQueueError(ex))
        {
            ReportQueueError("读取失败", ex);
            return [];
        }
    }

    /// <summary>构建符合各渠道约定的 JSON 负载文本。</summary>
    public static string BuildPayloadJson(NotificationChannelType channel, AlertNotificationMessage message)
    {
        var timeText = message.CreatedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz");
        var ssidLine = string.IsNullOrWhiteSpace(message.Ssid) ? "-" : message.Ssid;

        return channel switch
        {
            NotificationChannelType.WeCom => JsonSerializer.Serialize(new
            {
                msgtype = "markdown",
                markdown = new
                {
                    content = $"**{message.Title}**\n> 事件: {message.EventKind}\n> SSID: {ssidLine}\n> 时间: {timeText}\n\n{message.Body}"
                }
            }),
            NotificationChannelType.Feishu => JsonSerializer.Serialize(new
            {
                msg_type = "text",
                content = new
                {
                    text = $"[NetGuardian] {message.Title}\n事件: {message.EventKind}\nSSID: {ssidLine}\n时间: {timeText}\n{message.Body}"
                }
            }),
            NotificationChannelType.DingTalk => JsonSerializer.Serialize(new
            {
                msgtype = "text",
                text = new
                {
                    content = $"[NetGuardian] {message.Title}\n事件: {message.EventKind}\nSSID: {ssidLine}\n时间: {timeText}\n{message.Body}"
                }
            }),
            _ => JsonSerializer.Serialize(new
            {
                app = "NetGuardian",
                id = message.Id,
                @event = message.EventKind.ToString(),
                title = message.Title,
                message = message.Body,
                ssid = message.Ssid,
                timestampUtc = message.CreatedAtUtc
            })
        };
    }

    /// <summary>发送业务告警通知；如果发送失败且非测试消息，则持久化写入离线队列等待联网后补发。</summary>
    public async Task<NotificationDispatchResult> NotifyAsync(
        NotificationSettings settings,
        AlertNotificationMessage message,
        CancellationToken cancellationToken = default)
    {
        settings.Normalize();
        if (!settings.ShouldNotify(message.EventKind))
        {
            return new NotificationDispatchResult(false, false, "Notification rule disabled or unconfigured.");
        }

        if (!settings.IsConfigured())
        {
            return new NotificationDispatchResult(false, false, "Webhook URL is missing or invalid.");
        }

        var payload = BuildPayloadJson(settings.Channel, message);
        var (ok, error) = await _transport(settings.Channel, settings.WebhookUrl, payload, settings.TimeoutSeconds, cancellationToken);
        if (ok)
        {
            _log?.Write($"[Notify] Sent {message.EventKind} via {settings.Channel} ({NotificationSettings.RedactWebhookUrl(settings.WebhookUrl)}).");
            return new NotificationDispatchResult(true, false, null);
        }

        var safeError = SanitizeError(error, settings.WebhookUrl);
        if (message.EventKind != AlertEventKind.Test)
        {
            var boundMessage = message with
            {
                AttemptCount = message.AttemptCount + 1,
                TargetFingerprint = settings.ComputeTargetFingerprint()
            };
            try
            {
                EnqueueUnsafeWithLock(boundMessage, settings.MaxQueuedItems);
            }
            catch (Exception ex) when (IsQueueError(ex))
            {
                return new NotificationDispatchResult(false, false, ReportQueueError("发送失败且未入队", ex));
            }
            _log?.Write($"[Notify] Send failed ({safeError}); queued {message.EventKind} for retry.");
            return new NotificationDispatchResult(false, true, safeError);
        }

        return new NotificationDispatchResult(false, false, safeError);
    }

    /// <summary>专门用于 UI“测试发送”按钮：不限制 Enabled 开关，只校验 URL 有效性，不写入重试队列。</summary>
    public async Task<NotificationDispatchResult> SendTestAsync(
        NotificationSettings settings,
        string? currentSsid = null,
        CancellationToken cancellationToken = default)
    {
        settings.Normalize();
        if (!Uri.TryCreate(settings.WebhookUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return new NotificationDispatchResult(false, false, "Invalid http/https Webhook URL.");
        }

        var testMsg = new AlertNotificationMessage(
            Guid.NewGuid().ToString("N"),
            AlertEventKind.Test,
            "NetGuardian 测试告警 / Test Alert",
            "这是一条来自 NetGuardian 的远程告警连通性测试消息。",
            currentSsid,
            DateTimeOffset.UtcNow);

        var payload = BuildPayloadJson(settings.Channel, testMsg);
        var (ok, error) = await _transport(settings.Channel, settings.WebhookUrl, payload, settings.TimeoutSeconds, cancellationToken);
        return ok
            ? new NotificationDispatchResult(true, false, null)
            : new NotificationDispatchResult(false, false, SanitizeError(error, settings.WebhookUrl));
    }

    /// <summary>更换或停用推送目标时清理不属于当前目标的离线队列，防止告警跨目标补发。</summary>
    public int ClearPending(string? preserveTargetFingerprint = null)
    {
        try
        {
            int removed;
            lock (QueueWrites)
            {
                if (!File.Exists(_queueFilePath)) return 0;
                using var writeLease = AtomicStateFile.Acquire(_queueFilePath);
                var items = LoadQueueUnsafe();
                if (items.Count == 0) return 0;
                var kept = string.IsNullOrWhiteSpace(preserveTargetFingerprint)
                    ? []
                    : items.Where(item => string.Equals(item.TargetFingerprint, preserveTargetFingerprint, StringComparison.OrdinalIgnoreCase)).ToList();
                removed = items.Count - kept.Count;
                if (removed == 0) return 0;
                SaveQueueUnsafe(kept);
            }
            _log?.Write($"[Notify] 已清理 {removed} 条旧推送目标的离线待补发告警。");
            return removed;
        }
        catch (Exception ex) when (IsQueueError(ex))
        {
            ReportQueueError("清理旧目标队列失败", ex);
            return 0;
        }
    }

    /// <summary>在网络恢复在线后补发离线期间积压的告警；仅补发绑定当前目标且规则仍启用的消息。</summary>
    public async Task<int> FlushPendingAsync(
        NotificationSettings settings,
        CancellationToken cancellationToken = default)
    {
        settings.Normalize();
        if (!settings.IsConfigured())
        {
            return 0;
        }

        var currentTarget = settings.ComputeTargetFingerprint();
        if (string.IsNullOrEmpty(currentTarget))
        {
            return 0;
        }

        // 补发租约跨越网络请求，写锁仅覆盖本地读改写，期间其他实例仍可入队。
        FileStream flushLease;
        try
        {
            flushLease = File.Open(_queueFilePath + ".flush.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (DirectoryNotFoundException) { return 0; }
        catch (IOException ex) when (AtomicStateFile.IsBusy(ex)) { return 0; }
        catch (Exception ex) when (AtomicStateFile.IsStorageError(ex))
        {
            ReportQueueError("获取补发锁失败", ex);
            return 0;
        }
        using var lease = flushLease;
        var snapshot = GetPendingSnapshot();
        if (snapshot.Count == 0)
        {
            return 0;
        }

        var eligible = new List<AlertNotificationMessage>(snapshot.Count);
        var discarded = new List<AlertNotificationMessage>();
        foreach (var item in snapshot)
        {
            var sameTarget = !string.IsNullOrWhiteSpace(item.TargetFingerprint)
                && string.Equals(item.TargetFingerprint, currentTarget, StringComparison.OrdinalIgnoreCase);
            if (!sameTarget || !settings.ShouldNotify(item.EventKind))
            {
                discarded.Add(item);
            }
            else
            {
                eligible.Add(item);
            }
        }

        var delivered = new List<AlertNotificationMessage>();
        AlertNotificationMessage? failed = null;

        foreach (var item in eligible)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            var payload = BuildPayloadJson(settings.Channel, item);
            var (ok, _) = await _transport(settings.Channel, settings.WebhookUrl, payload, settings.TimeoutSeconds, cancellationToken);
            if (ok)
            {
                delivered.Add(item);
            }
            else
            {
                failed = item;
                // 如果刚刚首条补发即失败，说明链路尚未完全畅通，直接中止本次补发避免卡住主循环。
                break;
            }
        }

        if (delivered.Count == 0 && failed is null && discarded.Count == 0)
        {
            return 0;
        }

        try
        {
            lock (QueueWrites)
            {
                using var writeLease = AtomicStateFile.Acquire(_queueFilePath);
                var latest = LoadQueueUnsafe();
                // 一次确认仅移除一条匹配记录，不能连带删除同编号的未送达消息。
                foreach (var item in delivered) latest.Remove(item);
                foreach (var item in discarded) latest.Remove(item);
                if (failed is not null)
                {
                    var index = latest.IndexOf(failed);
                    if (index >= 0) latest[index] = failed with { AttemptCount = failed.AttemptCount + 1 };
                }
                SaveQueueUnsafe(latest);
            }
        }
        catch (Exception ex) when (IsQueueError(ex))
        {
            ReportQueueError($"补发已确认 {delivered.Count} 条，队列更新失败，后续可能重复发送", ex);
            return delivered.Count;
        }

        if (discarded.Count > 0)
        {
            _log?.Write($"[Notify] 已隔离并移除 {discarded.Count} 条目标不匹配、缺少目标标识或规则已关闭的离线告警。");
        }
        if (delivered.Count > 0)
        {
            _log?.Write($"[Notify] Flushed {delivered.Count} queued offline alert(s).");
        }
        return delivered.Count;
    }

    private void EnqueueUnsafeWithLock(AlertNotificationMessage message, int maxItems)
    {
        int dropped;
        lock (QueueWrites)
        using (AtomicStateFile.Acquire(_queueFilePath))
        {
            var items = LoadQueueUnsafe();
            items.Add(message);
            dropped = items.Count - maxItems;
            if (dropped > 0)
            {
                items.RemoveRange(0, dropped);
            }
            SaveQueueUnsafe(items);
        }
        if (dropped > 0) _log?.Write($"[Notify] 队列已满，已移除最早的 {dropped} 条通知。");
    }

    private List<AlertNotificationMessage> LoadQueueUnsafe()
    {
        try
        {
            var json = AtomicStateFile.Read(_queueFilePath);
            var items = JsonSerializer.Deserialize<List<AlertNotificationMessage>>(json, JsonOptions);
            if (items is null || items.Any(item => item is null || string.IsNullOrWhiteSpace(item.Id)
                || item.Title is null || item.Body is null || item.CreatedAtUtc == default))
                throw new JsonException();
            return items;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }
    }

    private void SaveQueueUnsafe(List<AlertNotificationMessage> items)
    {
        if (items.Count == 0) AtomicStateFile.Delete(_queueFilePath);
        else AtomicStateFile.Write(_queueFilePath, JsonSerializer.Serialize(items, JsonOptions));
    }

    private static bool IsQueueError(Exception ex) => AtomicStateFile.IsStorageError(ex) || ex is JsonException;

    private string ReportQueueError(string operation, Exception ex)
    {
        var message = $"{operation} {AtomicStateFile.Describe(_queueFilePath, ex)}";
        _log?.Write($"[Notify] {message}");
        return message;
    }

    private static string SanitizeError(string? error, string rawUrl)
    {
        if (string.IsNullOrWhiteSpace(error))
        {
            return "Unknown error";
        }
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return error;
        }
        var cleaned = DiagnosticTextRedactor.Redact(error.Replace(rawUrl, "[已脱敏地址]", StringComparison.OrdinalIgnoreCase), []);
        return cleaned.Length <= 256 ? cleaned : cleaned[..256];
    }

    private static async Task<(bool Ok, string? Error)> PostJsonAsync(
        NotificationChannelType channel,
        string url,
        string jsonPayload,
        int timeoutSeconds,
        HttpMessageHandler? handler,
        CancellationToken cancellationToken)
    {
        try
        {
            using var client = handler is null
                ? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
                : new HttpClient(handler, disposeHandler: false);
            client.Timeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 3, 30));
            using var content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(client.Timeout);
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode) return (false, $"HTTP {(int)response.StatusCode}");
            if (channel == NotificationChannelType.GenericWebhook)
            {
                if (string.Equals(response.Content.Headers.ContentType?.MediaType, "text/html", StringComparison.OrdinalIgnoreCase))
                    return (false, "通用 Webhook 返回了 HTML 页面，未确认通知送达。");
                return (true, null);
            }
            const int maxResponseBytes = 64 * 1024;
            if (response.Content.Headers.ContentLength > maxResponseBytes) return (false, "通知渠道响应超过64KiB限制。");
            using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var buffer = new MemoryStream();
            var chunk = new byte[4096];
            int read;
            while ((read = await stream.ReadAsync(chunk, timeout.Token)) > 0)
            {
                if (buffer.Length + read > maxResponseBytes) return (false, "通知渠道响应超过64KiB限制。");
                buffer.Write(chunk, 0, read);
            }
            return NotificationResponseValidator.Validate(channel, Encoding.UTF8.GetString(buffer.ToArray()));
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException or IOException)
        {
            return (false, ex.Message);
        }
    }
}
