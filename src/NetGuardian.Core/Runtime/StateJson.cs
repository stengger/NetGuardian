using System.Text.Json;

namespace NetGuardian.Core.Runtime;

/// <summary>配置、接管请求和心跳都需要唯一的字段值，不能通过读取顺序裁决冲突。</summary>
internal static class StateJson
{
    public static T? DeserializeObject<T>(string json, JsonSerializerOptions? options = null) where T : class
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        return root.ValueKind == JsonValueKind.Object && !HasDuplicateProperties(root)
            ? root.Deserialize<T>(options) : null;
    }

    public static string PropertyName(JsonProperty property)
    {
        // JsonDocument 在读取属性名时才解码字符。残缺的代理对也按 JSON 损坏处理。
        try { return property.Name; }
        catch (InvalidOperationException ex) { throw new JsonException("状态文件的字段名无效。", ex); }
    }

    // 按解码后的属性名在当前对象内判重，与现有区分大小写的读取规则一致。
    private static bool HasDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
                if (!names.Add(PropertyName(property)) || HasDuplicateProperties(property.Value)) return true;
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                if (HasDuplicateProperties(item)) return true;
        }
        return false;
    }
}
