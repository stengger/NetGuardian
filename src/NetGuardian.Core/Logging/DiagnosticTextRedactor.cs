using System.Text.RegularExpressions;

namespace NetGuardian.Core.Logging;

/// <summary>仅清洗导出副本，保留排查网络问题所需的地址与普通路径。</summary>
public static class DiagnosticTextRedactor
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);
    // 覆盖普通 Windows 路径、日志内嵌 JSON 的双反斜杠及 file URI。
    internal const string ProfilePath = @"(?i:(?<root>[a-z]:[\\/]+Users[\\/]+|/home/|/Users/)(?<user>[^\\/:*?""<>|\r\n]+))";
    internal const string InterfaceGuid = @"(?i:(?<![0-9a-f])[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}(?![0-9a-f]))";
    internal const string MacToken =
        @"(?<![0-9a-f])(?<!\b[0-9a-f]{1,4}:)([0-9a-f]{2}(?<separator>[:-])[0-9a-f]{2}\k<separator>[0-9a-f]{2})(?:\k<separator>[0-9a-f]{2}){3}(?![0-9a-f:]|\.[0-9])";
    private static readonly Regex MacPattern = new(MacToken,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);
    private const string SensitiveKey = @"(?:(?:wi-?fi|portal|webhook|access|refresh|auth|api|client|proxy|set|session|id|x-api)[_-]?)?(?:password|passwd|pwd|passphrase|psk|keyMaterial|token|secret|key|signature|authorization|cookie|credential(?:[_-]?id)?|密码)";
    private static readonly Regex SecretName = new("^" + SensitiveKey + "$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);

    internal static bool IsSensitiveKey(string name) => SecretName.IsMatch(name);

    internal static string MaskMacSuffixes(string text, string octetMask) =>
        MacPattern.Replace(text, "${1}${separator}" + octetMask + "${separator}" + octetMask + "${separator}" + octetMask);

    public static string Redact(string text, IReadOnlyCollection<string> knownSecrets)
    {
        // JSON 中的 & 可能以 Unicode 转义保存，查询参数名称也可能经过 URL 编码。
        text = Regex.Replace(text, @"(?i)(://)[^\s/?#""<>]+@", "$1[已脱敏]@", RegexOptions.None, MatchTimeout);
        text = Regex.Replace(text, @"(?i)(/hooks?/|/webhooks?/)[^\s?#""<>]+", "$1[已脱敏]", RegexOptions.None, MatchTimeout);
        // 请求头可包含多个 Cookie，Authorization 也可能同时包含方案和令牌。
        text = Regex.Replace(text, @"(?i)((?<![?&])\b(?:authorization|cookie)[ \t]*[:=][ \t]*)[^\r\n]+",
            "$1[已脱敏]", RegexOptions.None, MatchTimeout);
        text = Regex.Replace(text, @"(?i)([?&;]|\\u0026|%26|%3f)([^\s=&#;""<>\\]+)=([^\s&#;""<>\\]*)", match =>
        {
            var key = Uri.UnescapeDataString(match.Groups[2].Value);
            return IsSensitiveKey(key)
                ? match.Groups[1].Value + match.Groups[2].Value + "=[已脱敏]" : match.Value;
        }, RegexOptions.None, MatchTimeout);
        text = Regex.Replace(text, @"(?i)([""']?\b" + SensitiveKey + @"[""']?\s*[:=：]\s*)(?:""(?:\\.|[^""\\])*""|'[^']*'|[^\s,;}&""']+)",
            match => match.Groups[1].Value + (match.Value[match.Groups[1].Length] == '"' ? "\"[已脱敏]\"" : "[已脱敏]"), RegexOptions.None, MatchTimeout);
        foreach (var secret in knownSecrets.Where(value => !string.IsNullOrWhiteSpace(value)).OrderByDescending(value => value.Length))
        {
            text = text.Replace(secret, "[已脱敏]", StringComparison.Ordinal);
            text = text.Replace(Uri.EscapeDataString(secret), "[已脱敏]", StringComparison.OrdinalIgnoreCase);
        }
        return text;
    }
}
