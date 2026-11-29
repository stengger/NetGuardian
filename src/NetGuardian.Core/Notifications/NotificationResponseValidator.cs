using System.Text.Json;

namespace NetGuardian.Core.Notifications;

/// <summary>已知渠道必须明确确认业务成功，错误摘要不包含响应原文。</summary>
public static class NotificationResponseValidator
{
    public static (bool Ok, string? Error) Validate(NotificationChannelType channel, string body)
    {
        if (channel == NotificationChannelType.GenericWebhook) return (true, null);
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (false, "通知渠道响应格式无效。");
            var keys = channel == NotificationChannelType.Feishu ? new[] { "code", "StatusCode" } : new[] { "errcode" };
            var found = false;
            foreach (var key in keys)
            {
                foreach (var property in root.EnumerateObject().Where(p => p.Name == key))
                {
                    found = true;
                    if (!property.Value.TryGetInt32(out var code)) return (false, "通知渠道业务码格式无效。");
                    if (code != 0) return (false, $"通知渠道拒绝发送，业务码 {code}。");
                }
            }
            return found ? (true, null) : (false, "通知渠道未确认业务成功。");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return (false, "通知渠道响应不是有效的业务确认。");
        }
    }
}
