using System.Text.RegularExpressions;

namespace NetGuardian.Core.Logging;

/// <summary>仅清洗导出副本，保留排查网络问题所需的地址与普通路径。</summary>
public static class DiagnosticTextRedactor
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);
    private static readonly Regex MacPattern = new(
        @"(?<![0-9a-f])([0-9a-f]{2}(?<separator>[:-])[0-9a-f]{2}\k<separator>[0-9a-f]{2})(?:\k<separator>[0-9a-f]{2}){3}(?![0-9a-f])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);
    private const string SensitiveKey = @"(?:password|passwd|pwd|token|access[_-]?token|refresh[_-]?token|api[_-]?key|secret|client[_-]?secret|key|signature|authorization|cookie|credential)";

    internal static string MaskMacSuffixes(string text, string octetMask) =>
        MacPattern.Replace(text, "${1}${separator}" + octetMask + "${separator}" + octetMask + "${separator}" + octetMask);

    public static string Redact(string text, IReadOnlyCollection<string> knownSecrets)
    {
        // JSON 中的 & 可能以 Unicode 转义保存，查询参数名称也可能经过 URL 编码。
        text = Regex.Replace(text, @"(?i)(https?://)[^\s/""<>]+@", "$1[已脱敏]@", RegexOptions.None, MatchTimeout);
        text = Regex.Replace(text, @"(?i)([?&;]|\\u0026|%26|%3f)([^\s=&#;""<>\\]+)=([^\s&#;""<>\\]*)", match =>
        {
            var key = Uri.UnescapeDataString(match.Groups[2].Value);
            return Regex.IsMatch(key, "^" + SensitiveKey + "$", RegexOptions.IgnoreCase, MatchTimeout)
                ? match.Groups[1].Value + match.Groups[2].Value + "=[已脱敏]" : match.Value;
        }, RegexOptions.None, MatchTimeout);
        text = Regex.Replace(text, @"(?i)([""']?\b" + SensitiveKey + @"[""']?\s*[:=]\s*)(?:""(?:\\.|[^""\\])*""|'[^']*'|[^\s,;}&""']+)",
            match => match.Groups[1].Value + (match.Value[match.Groups[1].Length] == '"' ? "\"[已脱敏]\"" : "[已脱敏]"), RegexOptions.None, MatchTimeout);
        foreach (var secret in knownSecrets.Where(value => !string.IsNullOrWhiteSpace(value)).OrderByDescending(value => value.Length))
        {
            text = text.Replace(secret, "[已脱敏]", StringComparison.Ordinal);
            text = text.Replace(Uri.EscapeDataString(secret), "[已脱敏]", StringComparison.OrdinalIgnoreCase);
        }
        return text;
    }
}
