using System.Net;
using System.Security.Cryptography;
using System.Text;
using NetGuardian.Core.Settings;

namespace NetGuardian.Core.Network;

public enum HostsAnomalyKind
{
    DuplicateHostname,
    CriticalDomainOverride,
    LoopbackBlock,
    MalformedLine
}

public enum HostsAnomalySeverity
{
    Info,
    Warning,
    Critical
}

public sealed record HostsEntry(
    int LineNumber,
    string IpAddress,
    string Hostname,
    string? InlineComment,
    bool IsCommentedOut,
    bool IsLoopbackOrZero,
    bool IsBuiltInDefault);

public sealed record HostsAnomaly(
    HostsAnomalyKind Kind,
    HostsAnomalySeverity Severity,
    int LineNumber,
    string? Hostname,
    string? IpAddress,
    string Detail);

public sealed record HostsInspectionReport(
    string FilePath,
    bool ReadSucceeded,
    DateTimeOffset? LastModifiedUtc,
    long? FileSizeBytes,
    bool Truncated,
    string? EffectiveSha256,
    IReadOnlyList<HostsEntry> ActiveEntries,
    IReadOnlyList<HostsEntry> CommentedEntries,
    IReadOnlyList<HostsAnomaly> Anomalies,
    string? Error = null)
{
    public int CustomActiveCount => ActiveEntries.Count(entry => !entry.IsBuiltInDefault);
    public int CriticalAnomalyCount => Anomalies.Count(anomaly => anomaly.Severity == HostsAnomalySeverity.Critical);
    public int WarningAnomalyCount => Anomalies.Count(anomaly => anomaly.Severity == HostsAnomalySeverity.Warning);
}

/// <summary>系统 hosts 文件完整只读解析器与异常检查器。</summary>
public static class HostsInspector
{
    public const int MaxReadBytes = 2 * 1024 * 1024;

    private static readonly HashSet<string> BuiltInHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "localhost",
        "broadcasthost",
        "ip6-localhost",
        "ip6-loopback"
    };

    private static readonly string[] BuiltInCriticalDomains =
    [
        "github.com",
        "api.github.com",
        "objects.githubusercontent.com",
        "gh-proxy.org",
        "www.msftconnecttest.com",
        "msftconnecttest.com",
        "dns.msftncsi.com",
        "windowsupdate.microsoft.com",
        "update.microsoft.com"
    ];

    public static string DefaultHostsPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", "etc", "hosts");

    public static IReadOnlySet<string> BuildCriticalDomains(AppSettings? settings)
    {
        var set = new HashSet<string>(BuiltInCriticalDomains, StringComparer.OrdinalIgnoreCase);
        if (settings is null) return set;

        foreach (var host in settings.Policy.DnsProbeHosts)
        {
            if (TryExtractHost(host) is { } parsed) set.Add(parsed);
        }

        foreach (var host in settings.Policy.HttpsProbeHosts)
        {
            if (TryExtractHost(host) is { } parsed) set.Add(parsed);
        }

        if (TryExtractHost(settings.Notifications.WebhookUrl) is { } webhookHost)
        {
            set.Add(webhookHost);
        }

        foreach (var profile in settings.Profiles)
        {
            if (TryExtractHost(profile.PortalAuth?.AllowedOrigin) is { } portalHost)
            {
                set.Add(portalHost);
            }
        }

        return set;
    }

    public static HostsInspectionReport Inspect(
        string? hostsFilePath = null,
        AppSettings? settings = null,
        IReadOnlySet<string>? extraCriticalDomains = null)
    {
        var path = string.IsNullOrWhiteSpace(hostsFilePath) ? DefaultHostsPath : hostsFilePath;
        if (!File.Exists(path))
        {
            return new HostsInspectionReport(
                FilePath: path,
                ReadSucceeded: true,
                LastModifiedUtc: null,
                FileSizeBytes: 0,
                Truncated: false,
                EffectiveSha256: ComputeEffectiveSha256([]),
                ActiveEntries: [],
                CommentedEntries: [],
                Anomalies: []);
        }

        try
        {
            var fileInfo = new FileInfo(path);
            var sizeBytes = fileInfo.Length;
            var lastModifiedUtc = fileInfo.LastWriteTimeUtc == DateTime.MinValue
                ? (DateTimeOffset?)null
                : new DateTimeOffset(DateTime.SpecifyKind(fileInfo.LastWriteTimeUtc, DateTimeKind.Utc));
            var truncated = sizeBytes > MaxReadBytes;

            var content = ReadLimitedText(path, MaxReadBytes);
            var criticalDomains = new HashSet<string>(BuildCriticalDomains(settings), StringComparer.OrdinalIgnoreCase);
            if (extraCriticalDomains is not null)
            {
                foreach (var domain in extraCriticalDomains)
                {
                    if (TryExtractHost(domain) is { } normalized) criticalDomains.Add(normalized);
                }
            }

            return ParseContent(path, content, lastModifiedUtc, sizeBytes, truncated, criticalDomains);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new HostsInspectionReport(
                FilePath: path,
                ReadSucceeded: false,
                LastModifiedUtc: null,
                FileSizeBytes: null,
                Truncated: false,
                EffectiveSha256: null,
                ActiveEntries: [],
                CommentedEntries: [],
                Anomalies: [],
                Error: ex.Message);
        }
    }

    internal static HostsInspectionReport ParseContent(
        string path,
        string content,
        DateTimeOffset? lastModifiedUtc,
        long? fileSizeBytes,
        bool truncated,
        IReadOnlySet<string> criticalDomains)
    {
        var activeEntries = new List<HostsEntry>();
        var commentedEntries = new List<HostsEntry>();
        var anomalies = new List<HostsAnomaly>();
        var lineNumber = 0;

        using var reader = new StringReader(content);
        while (reader.ReadLine() is { } rawLine)
        {
            lineNumber++;
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0) continue;

            if (trimmed.StartsWith('#'))
            {
                TryParseCommentedEntries(trimmed, lineNumber, commentedEntries);
                continue;
            }

            var (effective, inlineComment) = SplitInlineComment(rawLine);
            if (effective.Length == 0) continue;

            var tokens = effective.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 2 || !TryNormalizeIp(tokens[0], out var normalizedIp, out var isLoopbackOrZero))
            {
                anomalies.Add(new HostsAnomaly(
                    HostsAnomalyKind.MalformedLine,
                    HostsAnomalySeverity.Warning,
                    lineNumber,
                    Hostname: null,
                    IpAddress: tokens.Length > 0 ? tokens[0] : null,
                    Detail: effective.Length > 120 ? effective[..120] + "..." : effective));
                continue;
            }

            for (var i = 1; i < tokens.Length; i++)
            {
                var host = tokens[i].Trim();
                if (host.Length == 0) continue;
                var builtIn = BuiltInHosts.Contains(host);
                activeEntries.Add(new HostsEntry(
                    LineNumber: lineNumber,
                    IpAddress: normalizedIp,
                    Hostname: host,
                    InlineComment: inlineComment,
                    IsCommentedOut: false,
                    IsLoopbackOrZero: isLoopbackOrZero,
                    IsBuiltInDefault: builtIn));
            }
        }

        DetectAnomalies(activeEntries, criticalDomains, anomalies);

        return new HostsInspectionReport(
            FilePath: path,
            ReadSucceeded: true,
            LastModifiedUtc: lastModifiedUtc,
            FileSizeBytes: fileSizeBytes,
            Truncated: truncated,
            EffectiveSha256: ComputeEffectiveSha256(activeEntries),
            ActiveEntries: activeEntries,
            CommentedEntries: commentedEntries,
            Anomalies: anomalies);
    }

    private static void DetectAnomalies(
        IReadOnlyList<HostsEntry> activeEntries,
        IReadOnlySet<string> criticalDomains,
        List<HostsAnomaly> anomalies)
    {
        var seenByHost = new Dictionary<string, List<HostsEntry>>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in activeEntries)
        {
            if (!seenByHost.TryGetValue(entry.Hostname, out var list))
            {
                list = [];
                seenByHost[entry.Hostname] = list;
            }
            list.Add(entry);

            if (!entry.IsBuiltInDefault && criticalDomains.Contains(entry.Hostname))
            {
                anomalies.Add(new HostsAnomaly(
                    HostsAnomalyKind.CriticalDomainOverride,
                    HostsAnomalySeverity.Critical,
                    entry.LineNumber,
                    entry.Hostname,
                    entry.IpAddress,
                    $"{entry.Hostname} -> {entry.IpAddress}"));
            }
            else if (!entry.IsBuiltInDefault && entry.IsLoopbackOrZero)
            {
                anomalies.Add(new HostsAnomaly(
                    HostsAnomalyKind.LoopbackBlock,
                    HostsAnomalySeverity.Warning,
                    entry.LineNumber,
                    entry.Hostname,
                    entry.IpAddress,
                    $"{entry.Hostname} -> {entry.IpAddress}"));
            }
        }

        foreach (var (hostname, entries) in seenByHost)
        {
            if (entries.Count <= 1 || BuiltInHosts.Contains(hostname)) continue;
            var distinctIps = entries.Select(item => item.IpAddress).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var severity = distinctIps.Length > 1 ? HostsAnomalySeverity.Critical : HostsAnomalySeverity.Warning;
            var lines = string.Join(", ", entries.Select(item => $"L{item.LineNumber}"));
            var ips = string.Join(" / ", distinctIps);
            anomalies.Add(new HostsAnomaly(
                HostsAnomalyKind.DuplicateHostname,
                severity,
                entries[^1].LineNumber,
                hostname,
                distinctIps[^1],
                $"{hostname} ({lines}): {ips}"));
        }
    }

    private static void TryParseCommentedEntries(string trimmedCommentLine, int lineNumber, List<HostsEntry> commentedEntries)
    {
        var body = trimmedCommentLine.TrimStart('#').Trim();
        if (body.Length == 0) return;
        var (effective, inlineComment) = SplitInlineComment(body);
        var tokens = effective.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 2 || !TryNormalizeIp(tokens[0], out var normalizedIp, out var isLoopbackOrZero))
        {
            return;
        }

        for (var i = 1; i < tokens.Length; i++)
        {
            var host = tokens[i].Trim();
            if (!LooksLikeHostname(host)) continue;
            commentedEntries.Add(new HostsEntry(
                LineNumber: lineNumber,
                IpAddress: normalizedIp,
                Hostname: host,
                InlineComment: inlineComment,
                IsCommentedOut: true,
                IsLoopbackOrZero: isLoopbackOrZero,
                IsBuiltInDefault: BuiltInHosts.Contains(host)));
        }
    }

    private static (string Effective, string? Comment) SplitInlineComment(string line)
    {
        var hashIndex = line.IndexOf('#');
        if (hashIndex < 0) return (line.Trim(), null);
        var effective = line[..hashIndex].Trim();
        var comment = line[(hashIndex + 1)..].Trim();
        return (effective, string.IsNullOrWhiteSpace(comment) ? null : comment);
    }

    private static bool TryNormalizeIp(string token, out string normalizedIp, out bool isLoopbackOrZero)
    {
        normalizedIp = "";
        isLoopbackOrZero = false;
        if (!IPAddress.TryParse(token, out var ip)) return false;
        normalizedIp = ip.ToString();
        isLoopbackOrZero = IPAddress.IsLoopback(ip)
            || ip.Equals(IPAddress.Any)
            || ip.Equals(IPAddress.IPv6Any);
        return true;
    }

    private static bool LooksLikeHostname(string token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 253) return false;
        if (token.StartsWith('.') || token.EndsWith('.')) return false;
        return token.All(ch => char.IsLetterOrDigit(ch) || ch is '-' or '.' or '_');
    }

    private static string? TryExtractHost(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var absolute) && !string.IsNullOrWhiteSpace(absolute.Host))
        {
            return absolute.Host;
        }
        if (Uri.TryCreate("https://" + trimmed, UriKind.Absolute, out var withScheme) && !string.IsNullOrWhiteSpace(withScheme.Host))
        {
            return withScheme.Host;
        }
        return null;
    }

    private static string ReadLimitedText(string path, int maxBytes)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var toRead = (int)Math.Min(fs.Length, maxBytes);
        var buffer = new byte[toRead];
        var offset = 0;
        while (offset < toRead)
        {
            var read = fs.Read(buffer, offset, toRead - offset);
            if (read == 0) break;
            offset += read;
        }
        return Encoding.UTF8.GetString(buffer, 0, offset);
    }

    private static string ComputeEffectiveSha256(IReadOnlyList<HostsEntry> activeEntries)
    {
        var canonical = string.Join(
            "\n",
            activeEntries
                .Select(entry => $"{entry.Hostname.ToLowerInvariant()}={entry.IpAddress.ToLowerInvariant()}")
                .OrderBy(item => item, StringComparer.Ordinal));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
