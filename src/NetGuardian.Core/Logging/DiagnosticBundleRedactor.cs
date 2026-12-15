using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using NetGuardian.Core.Settings;

namespace NetGuardian.Core.Logging;

/// <summary>每次导出单独创建，原始标识和映射只存在于内存中。</summary>
internal sealed class DiagnosticBundleRedactor
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);
    private static readonly Regex SsidLabel = new(
        @"(?i)(?<![a-z])(?:ssid|wi-?fi)\s*(?:[:=：·]\s*|(?=[“""]))(?:""(?<name>[^""\r\n]+)""|“(?<name>[^”\r\n]+)”|'(?<name>[^'\r\n]+)'|(?<name>[^\s,;，。；·""']+))",
        RegexOptions.CultureInvariant, Timeout);
    private static readonly Regex ProxyHost = new(
        @"(?i)(?<prefix>^|[;,\s])(?<scheme>(?:[a-z0-9]+=(?!/))?(?:[a-z0-9+.-]+://)?)(?:[^;,\s/@]+@)?(?<host>\[[^\]]+\]|" +
        IPv6 + @"|[^;,\s/:?]+)",
        RegexOptions.CultureInvariant, Timeout);
    private const string Device = @"(?i:\b(?:PCI|USB|ROOT|SWD|ACPI|BTH|HID|VMBUS)\\+[a-z0-9_&.{}#\\-]+)";
    private const string IPv4 = @"(?<![\d.])(?:[0-9]{1,3}\.){3}[0-9]{1,3}(?!\d|\.\d)";
    // 先筛选候选串，再交由 IPAddress 校验并规范化，避免把时间和版本号当作地址。
    private const string IPv6 = @"(?i:(?<![a-z0-9])(?=[a-f0-9]|::)(?:[a-f0-9]{0,4}:){2,8}[a-f0-9]{0,4}(?:\.[0-9]{1,3}){0,3}(?:%\d+)?(?![a-f0-9:]))";
    private readonly bool _privacy;
    private readonly List<string> _secrets = [];
    private readonly Dictionary<string, string> _wifi = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _wifiSpellings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _devices = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _macs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _ipv4 = [];
    private readonly Dictionary<string, string> _ipv6 = [];
    private readonly Dictionary<string, string> _hosts = new(StringComparer.OrdinalIgnoreCase);
    private Regex? _identifiers;

    public DiagnosticBundleRedactor(AppSettings settings, DiagnosticExportMode mode)
    {
        _privacy = mode == DiagnosticExportMode.Privacy;
        foreach (var profile in settings.Profiles)
        {
            if (_privacy) RegisterWifi(profile.Ssid);
            if (profile.PortalAuth?.CredentialId is { Length: > 0 } id) _secrets.Add(id);
        }
        if (_privacy)
            foreach (var ssid in settings.ExcludedWifiSsids) RegisterWifi(ssid);

        var url = settings.Notifications.WebhookUrl;
        if (string.IsNullOrWhiteSpace(url)) return;
        _secrets.Add(url);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var webhook)) return;
        if (webhook.UserInfo.Length > 0) _secrets.Add(Uri.UnescapeDataString(webhook.UserInfo));
        foreach (var parameter in webhook.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = parameter.Split('=', 2);
            if (pair.Length == 2 && pair[1].Length > 0) _secrets.Add(Uri.UnescapeDataString(pair[1]));
        }
        var last = webhook.Segments.LastOrDefault()?.Trim('/');
        if (!string.IsNullOrEmpty(last) && (last.Length >= 8 || webhook.AbsolutePath.Contains("/hook/", StringComparison.OrdinalIgnoreCase)))
            _secrets.Add(Uri.UnescapeDataString(last));
    }

    public void Discover(string entry, string content) => Process(entry, content, discover: true);
    public string Redact(string entry, string content) => Process(entry, content, discover: false);

    private string Process(string entry, string content, bool discover)
    {
        if (entry.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
        {
            if (_privacy) DiscoverLabels(content);
            return discover ? "" : Clean(content);
        }

        var lines = entry.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase);
        using var input = new StringReader(content);
        using var output = new MemoryStream();
        do
        {
            var record = lines ? input.ReadLine() : content;
            if (record is null) break;
            if (string.IsNullOrWhiteSpace(record)) continue;
            try
            {
                using var doc = JsonDocument.Parse(record);
                using var writer = discover ? null : new Utf8JsonWriter(output, new() { Indented = !lines });
                Visit(doc.RootElement, "", writer);
            }
            catch (JsonException)
            {
                // 并发写入时可能读到半行。无法可靠识别字段时禁止回退到原文。
                if (!discover) output.Write("""{"redacted":"invalid-json"}"""u8);
            }
            if (lines && !discover) output.WriteByte((byte)'\n');
        } while (lines);
        return discover ? "" : Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length);
    }

    private void Visit(JsonElement element, string field, Utf8JsonWriter? writer)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer?.WriteStartObject();
                var incident = (element.TryGetProperty("Kind", out var kind) || element.TryGetProperty("kind", out kind))
                    && kind.ValueKind == JsonValueKind.String && kind.GetString() is
                        "Failure" or "PublicVerified" or "Inconclusive" or "SwitchAttempt" or "ReconnectAttempt" or "WifiAssociated";
                foreach (var property in element.EnumerateObject())
                {
                    writer?.WritePropertyName(property.Name);
                    if (DiagnosticTextRedactor.IsSensitiveKey(property.Name))
                        writer?.WriteStringValue("[已脱敏]");
                    else
                        Visit(property.Value, incident && (property.NameEquals("Target") || property.NameEquals("target"))
                            ? "ssid" : property.Name, writer);
                }
                writer?.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer?.WriteStartArray();
                foreach (var item in element.EnumerateArray()) Visit(item, field, writer);
                writer?.WriteEndArray();
                break;
            case JsonValueKind.String:
                var value = element.GetString()!;
                var ssid = field.Equals("excludedWifiSsids", StringComparison.OrdinalIgnoreCase)
                    || (field.EndsWith("ssid", StringComparison.OrdinalIgnoreCase) && !field.EndsWith("bssid", StringComparison.OrdinalIgnoreCase));
                if (_privacy && ssid && value.Length != 0)
                {
                    RegisterWifi(value);
                    writer?.WriteStringValue(_wifi[value]);
                }
                else if (writer is null) DiscoverLabels(value);
                else writer.WriteStringValue(Clean(value, field));
                break;
            default:
                if (writer is not null) element.WriteTo(writer);
                break;
        }
    }

    private void DiscoverLabels(string text)
    {
        foreach (Match match in SsidLabel.Matches(text)) RegisterWifi(match.Groups["name"].Value);
    }

    private void RegisterWifi(string name)
    {
        if (string.IsNullOrEmpty(name) || _wifi.ContainsKey(name)) return;
        var alias = Map(_wifi, name, "WiFi");
        _wifiSpellings[name] = alias;
        // 纯文本日志可能内嵌序列化后的 JSON 片段。
        _wifiSpellings.TryAdd(JsonSerializer.Serialize(name)[1..^1], alias);
        _identifiers = null;
    }

    private Regex Identifiers()
    {
        // 一次匹配完成替换，防止短名称拆开长名称或二次替换刚生成的匿名标识。
        // 纯数字名称只在结构化字段、明确标签或引号中替换，保留日期、版本、信号及耗时。
        const string labeled = @"(?<=(?i:ssid|wi-?fi)[ \t]*[:=：·][ \t]*|[""“'])";
        var names = _wifiSpellings.Keys.OrderByDescending(n => n.Length)
            .Select(n => (n.All(char.IsDigit) ? labeled : "") + Regex.Escape(n));
        var wifi = _wifi.Count == 0 ? "" : @"(?<wifi>(?<![a-zA-Z0-9_])(?:" + string.Join("|", names) + @")(?![a-zA-Z0-9_]))|";
        var hosts = _hosts.Keys.OrderByDescending(n => n.Length).Select(Regex.Escape);
        var host = _hosts.Count == 0 ? "" : @"(?<host>(?i:(?<![a-z0-9_-])(?:" + string.Join("|", hosts) + @")(?![a-z0-9_-])))|";
        return new Regex(host + wifi + $"(?<device>{Device})|(?<mac>(?i:{DiagnosticTextRedactor.MacToken}))|(?<ip>{IPv4}|{IPv6})",
            RegexOptions.CultureInvariant, Timeout);
    }

    private string Clean(string text, string field = "")
    {
        text = DiagnosticTextRedactor.Redact(text, _secrets);
        if (field is "SystemProxyServer" or "SystemProxyOverride" or "AutoConfigUrl" or "LocalProxyEndpoint" or "RedactedValue")
        {
            return ProxyHost.Replace(text, m =>
            {
                var host = m.Groups["host"].Value;
                if (_privacy && host != "<local>")
                {
                    if (IPAddress.TryParse(host.Trim('[', ']'), out var address)) host = Address(address);
                    else
                    {
                        if (!_hosts.ContainsKey(host)) _identifiers = null;
                        host = Map(_hosts, host, "Host");
                    }
                }
                return m.Groups["prefix"].Value + m.Groups["scheme"].Value + host;
            });
        }
        if (!_privacy || field is "State" or "state" or "Type" or "type" or "Kind" or "kind" or "lastSeenReleaseNotesVersion")
            return text;
        return (_identifiers ??= Identifiers()).Replace(text, m =>
        {
            if (m.Groups["wifi"].Success) return _wifiSpellings[m.Value];
            if (m.Groups["host"].Success) return _hosts[m.Value];
            if (m.Groups["device"].Success) return Map(_devices, m.Value.Replace(@"\\", @"\"), "Device");
            if (m.Groups["mac"].Success) return Map(_macs, m.Value.Replace('-', ':'), "MAC");
            return IPAddress.TryParse(m.Value, out var address) ? Address(address) : m.Value;
        });
    }

    private string Address(IPAddress address) => address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
        ? Map(_ipv4, address.ToString(), "IP") : Map(_ipv6, address.ToString(), "IPv6");

    private static string Map(Dictionary<string, string> map, string value, string prefix)
    {
        if (!map.TryGetValue(value, out var alias)) map[value] = alias = $"{prefix}-{map.Count + 1:D2}";
        return alias;
    }
}
