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
    private const string Label = @"(?:ssid|wi-?fi|RecoverySwitchWifi|RecoveryReconnectCurrent|RecoveryWifiConnected|" +
        @"RecoveryPortalAuth(?:Started|Completed|Paused)|PrimaryFailback(?:Started|Succeeded)|候选(?:网络)?)";
    private const string LogPrefix = @"^(?:\d{4}-\d\d-\d\d[ T]\d\d:\d\d:\d\d(?: [+-]\d\d:\d\d)?[ \t]+)?(?:\[[^\]\r\n]+\][ \t]+)?";
    private const string Verification = @"[ \t]+(?:密码验证失败|密码已验证|password verification failed|password was verified)";
    private const string Priority = @"[ \t]*[(（][ \t]*(?:优先级|priority)\b";
    private const string Connected = @"(?:已通过|Internet access verified through)[ \t]+";
    private const string Metadata = @"[ \t]+(?:[\w-]+[:=：]|v?\d+\.\d+\.\d+\b|\d{4}-\d\d-\d\d|\d+%|\d+ ms\b)";
    // 日志中的名称可含空格。遇到下一字段、句末、参数分隔符或诊断数字即止，不跨行。
    private static readonly Regex SsidLabel = new(
        @"(?<![a-z])" + Label + @"[ \t]*(?:[:=：·][ \t]*|(?=[“""']))" +
        @"(?:""(?<name>[^""\r\n]+)""|“(?<name>[^”\r\n]+)”|'(?<name>[^'\r\n]+)'|" +
        @"(?<name>[^\r\n,;，。；·|]+?)(?=[ \t]*(?:\.?\r?$|[,;，。；·|])|" + Metadata + "|" + Priority + "))",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant, Timeout);
    private static readonly Regex WifiMessage = new(
        LogPrefix + @"(?<name>[^\r\n]{1,64}?)(?=" + Verification + ")|" +
        Connected + @"(?<name>[^\r\n]{1,64}?)(?= 验证公网连接|\.\r?$)|" +
        "(?:" + LogPrefix + @"|[；;。|][ \t]*|ms left\. [ \t]*)(?:" + Label + @"[ \t]*[:=：·][ \t]*)?" +
        @"(?<name>[^；;。|\r\n]{1,64}?)(?=" + Priority + ")",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant, Timeout);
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
    private readonly Dictionary<string, string> _vpn = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _users = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _interfaces = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _adapters = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _snapshots = new(StringComparer.Ordinal);
    private Regex? _identifiers;

    public DiagnosticBundleRedactor(AppSettings settings, DiagnosticExportMode mode)
    {
        _privacy = mode == DiagnosticExportMode.Privacy;
        foreach (var profile in settings.Profiles)
        {
            if (_privacy)
            {
                RegisterWifi(profile.Ssid);
                RegisterOrigin(profile.PortalAuth?.AllowedOrigin);
            }
            if (profile.PortalAuth?.CredentialId is { Length: > 0 } id) _secrets.Add(id);
        }
        if (_privacy)
        {
            foreach (var ssid in settings.ExcludedWifiSsids) RegisterWifi(ssid);
            foreach (var target in settings.CustomDiagnosticTargets ?? [])
            {
                if (!string.IsNullOrWhiteSpace(target)) _ = RedactTargetToken(target);
            }
        }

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
            var recordStart = output.Position;
            try
            {
                using var doc = JsonDocument.Parse(record);
                using var writer = discover ? null : new Utf8JsonWriter(output, new() { Indented = !lines });
                Visit(doc.RootElement, "", writer);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                // 残缺的转义字符可能在读取属性名或值时才报错，丢弃该条已经写出的片段。
                if (!discover)
                {
                    output.SetLength(recordStart);
                    output.Write("""{"redacted":"invalid-json"}"""u8);
                }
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
                    && kind.ValueKind == JsonValueKind.String ? kind.GetString() : null;
                var vpn = field.Equals("ActiveVpnInterfaces", StringComparison.OrdinalIgnoreCase);
                foreach (var property in element.EnumerateObject())
                {
                    // 内部配置对照值与跨包关联无关，两种导出模式均不保留。
                    if (property.Name.Equals("ConfigurationStamp", StringComparison.OrdinalIgnoreCase)) continue;
                    writer?.WritePropertyName(property.Name);
                    if (DiagnosticTextRedactor.IsSensitiveKey(property.Name))
                        writer?.WriteStringValue("[已脱敏]");
                    else if (_privacy && vpn && property.Name is "Name" or "name" or "Description" or "description"
                        && property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() is { Length: > 0 } name)
                    {
                        if (!_vpn.ContainsKey(name)) _identifiers = null;
                        var alias = Map(_vpn, name, "VPN");
                        writer?.WriteStringValue(alias);
                    }
                    else
                    {
                        var target = property.Name.Equals("Target", StringComparison.OrdinalIgnoreCase)
                            && property.Value.ValueKind == JsonValueKind.String && incident switch
                            {
                                "Failure" or "PublicVerified" or "Inconclusive" or "SwitchAttempt" or "ReconnectAttempt"
                                    or "WifiAssociated" or "RecoverySwitchWifi" => true,
                                "ActionStarted" or "ActionResult" => property.Value.GetString() is not ("DNS" or "WlanService" or "Adapter"),
                                _ => false
                            };
                        Visit(property.Value, target ? "ssid" : property.Name, writer);
                    }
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
                if (_privacy && field.Equals("allowedOrigin", StringComparison.OrdinalIgnoreCase)) RegisterOrigin(value);
                if (_privacy && field.Equals("activeVpnInterfaces", StringComparison.OrdinalIgnoreCase) && value.Length != 0)
                {
                    if (!_vpn.ContainsKey(value)) _identifiers = null;
                    var alias = Map(_vpn, value, "VPN");
                    writer?.WriteStringValue(alias);
                    break;
                }
                if (_privacy && (field.Equals("adapterName", StringComparison.OrdinalIgnoreCase)
                    || field.Equals("defaultRouteAdapterName", StringComparison.OrdinalIgnoreCase)) && value.Length != 0)
                {
                    var alias = Map(_adapters, value, "Adapter");
                    writer?.WriteStringValue(alias);
                    break;
                }
                if (_privacy && field.Equals("label", StringComparison.OrdinalIgnoreCase) && value.Length != 0)
                {
                    var alias = Map(_snapshots, value, "Snapshot");
                    writer?.WriteStringValue(alias);
                    break;
                }
                if (_privacy && field.Equals("hostname", StringComparison.OrdinalIgnoreCase) && value.Length != 0)
                {
                    var mapped = IPAddress.TryParse(value.Trim('[', ']'), out var hostIp)
                        ? Address(hostIp)
                        : RegisterAndMapHost(value);
                    writer?.WriteStringValue(mapped);
                    break;
                }
                if (_privacy && field.Equals("customDiagnosticTargets", StringComparison.OrdinalIgnoreCase) && value.Length != 0)
                {
                    var mapped = RedactTargetToken(value);
                    writer?.WriteStringValue(mapped);
                    break;
                }
                var ssid = field.Equals("excludedWifiSsids", StringComparison.OrdinalIgnoreCase)
                    || (field.EndsWith("ssid", StringComparison.OrdinalIgnoreCase) && !field.EndsWith("bssid", StringComparison.OrdinalIgnoreCase));
                if (_privacy && ssid && value.Length != 0)
                {
                    RegisterWifi(value);
                    writer?.WriteStringValue(_wifi[value]);
                }
                else
                {
                    if (_privacy) DiscoverLabels(value);
                    writer?.WriteStringValue(Clean(value, field));
                }
                break;
            default:
                if (writer is not null) element.WriteTo(writer);
                break;
        }
    }

    private void DiscoverLabels(string text)
    {
        foreach (Match match in SsidLabel.Matches(text)) RegisterWifi(match.Groups["name"].Value);
        foreach (Match match in WifiMessage.Matches(text)) RegisterWifi(match.Groups["name"].Value);
    }

    private void RegisterOrigin(string? origin)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Host.Length == 0
            || IPAddress.TryParse(uri.Host.Trim('[', ']'), out _) || _hosts.ContainsKey(uri.Host)) return;
        Map(_hosts, uri.Host, "Host");
        _identifiers = null;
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
        // 数字、日期和版本形式的名称仅在明确的网络语境中替换。
        const string labeled = @"(?<=(?i:" + Label + @"[ \t]*[:=：·][ \t]*|" + Connected + @")|[""“'])";
        var names = _wifiSpellings.Keys.OrderByDescending(n => n.Length).Select(n =>
        {
            var escaped = Regex.Escape(n);
            return n.All(c => char.IsDigit(c) || c is '.' or ':' or '-')
                ? "(?:" + labeled + escaped + "|" + escaped + "(?=(?i:" + Verification + "|" + Priority + ")))"
                : escaped;
        });
        var wifi = _wifi.Count == 0 ? "" : @"(?<wifi>(?<![a-zA-Z0-9_])(?:" + string.Join("|", names) + @")(?![a-zA-Z0-9_]))|";
        var hosts = _hosts.Keys.OrderByDescending(n => n.Length).Select(Regex.Escape);
        var host = _hosts.Count == 0 ? "" : @"(?<host>(?i:(?<![a-z0-9_-])(?:" + string.Join("|", hosts) + @")(?![a-z0-9_-])))|";
        var vpnNames = _vpn.Keys.OrderByDescending(n => n.Length).Select(Regex.Escape);
        var vpn = _vpn.Count == 0 ? "" : @"(?<vpn>(?i:(?<![a-z0-9_-])(?:" + string.Join("|", vpnNames) + @")(?![a-z0-9_-])))|";
        return new Regex(host + vpn + wifi + DiagnosticTextRedactor.ProfilePath + $"|(?<guid>{DiagnosticTextRedactor.InterfaceGuid})|" +
            $"(?<device>{Device})|(?<mac>(?i:{DiagnosticTextRedactor.MacToken}))|(?<ip>{IPv4}|{IPv6})",
            RegexOptions.CultureInvariant, Timeout);
    }

    private string Clean(string text, string field = "")
    {
        text = DiagnosticTextRedactor.Redact(text, _secrets);
        if (field.Equals("SystemProxyServer", StringComparison.OrdinalIgnoreCase)
            || field.Equals("SystemProxyOverride", StringComparison.OrdinalIgnoreCase)
            || field.Equals("AutoConfigUrl", StringComparison.OrdinalIgnoreCase)
            || field.Equals("LocalProxyEndpoint", StringComparison.OrdinalIgnoreCase)
            || field.Equals("RedactedValue", StringComparison.OrdinalIgnoreCase))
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
        if (field is "Detail" or "detail" or "Details" or "details" && _wifi.TryGetValue(text, out var exact)) return exact;
        return (_identifiers ??= Identifiers()).Replace(text, m =>
        {
            if (m.Groups["user"].Success) return m.Groups["root"].Value + Map(_users, Uri.UnescapeDataString(m.Groups["user"].Value), "User");
            if (m.Groups["guid"].Success) return Map(_interfaces, m.Value, "Interface");
            if (m.Groups["vpn"].Success) return _vpn[m.Value];
            if (m.Groups["wifi"].Success) return _wifiSpellings[m.Value];
            if (m.Groups["host"].Success) return _hosts[m.Value];
            if (m.Groups["device"].Success) return Map(_devices, m.Value.Replace(@"\\", @"\"), "Device");
            if (m.Groups["mac"].Success) return Map(_macs, m.Value.Replace('-', ':'), "MAC");
            return IPAddress.TryParse(m.Value, out var address) ? Address(address) : m.Value;
        });
    }

    private string Address(IPAddress address) => address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
        ? Map(_ipv4, address.ToString(), "IP") : Map(_ipv6, address.ToString(), "IPv6");

    private string RedactTargetToken(string value)
    {
        var trimmed = value.Trim();
        if (IPAddress.TryParse(trimmed.Trim('[', ']'), out var ip)) return Address(ip);
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && uri.Scheme is "http" or "https"
            && !string.IsNullOrWhiteSpace(uri.Host))
        {
            var host = IPAddress.TryParse(uri.Host.Trim('[', ']'), out var uriIp)
                ? Address(uriIp)
                : RegisterAndMapHost(uri.Host);
            var port = uri.IsDefaultPort ? "" : $":{uri.Port}";
            return $"{uri.Scheme.ToLowerInvariant()}://{host}{port}";
        }
        if (Uri.CheckHostName(trimmed) == UriHostNameType.Dns)
        {
            return RegisterAndMapHost(trimmed);
        }
        return Clean(trimmed);
    }

    private string RegisterAndMapHost(string host)
    {
        if (!_hosts.ContainsKey(host)) _identifiers = null;
        return Map(_hosts, host, "Host");
    }

    private static string Map(Dictionary<string, string> map, string value, string prefix)
    {
        if (!map.TryGetValue(value, out var alias)) map[value] = alias = $"{prefix}-{map.Count + 1:D2}";
        return alias;
    }
}
