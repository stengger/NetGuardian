using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using NetGuardian.Core.Network;
using NetGuardian.Core.Optimization;
using NetGuardian.Core.Settings;

namespace NetGuardian.Core.Diagnostics;

/// <summary>
/// 多目标网络质量诊断服务：复用 GatewayBurstPingService 对网关、DNS、公网参照及自定义目标并发采样，
/// 输出分层故障定位结论。所有结果仅用于人工排障，不接入自动切网或设备重启判定。
/// </summary>
public sealed class MultiTargetDiagnosticService
{
    public const int MaxCustomTargets = 6;
    private const int MaxConcurrency = 6;

    private static readonly (string Label, string Host)[] BuiltInPublicReferences =
    [
        ("Alibaba DNS", "223.5.5.5"),
        ("Cloudflare", "1.1.1.1")
    ];

    private readonly IGatewayBurstPingService _pingService;
    private readonly Func<MultiTargetNetworkContext> _networkContextReader;
    private readonly Func<string, CancellationToken, Task<(string? Address, double? LatencyMs)>> _dnsResolver;
    private readonly Func<string, CancellationToken, Task<MultiTargetHttpProbeResult>> _httpProber;

    public MultiTargetDiagnosticService(
        IGatewayBurstPingService? pingService = null,
        Func<MultiTargetNetworkContext>? networkContextReader = null,
        Func<string, CancellationToken, Task<(string? Address, double? LatencyMs)>>? dnsResolver = null,
        Func<string, CancellationToken, Task<MultiTargetHttpProbeResult>>? httpProber = null)
    {
        _pingService = pingService ?? new GatewayBurstPingService();
        _networkContextReader = networkContextReader ?? ReadActiveNetworkContext;
        _dnsResolver = dnsResolver ?? ResolveHostAsync;
        _httpProber = httpProber ?? ProbeHttpAsync;
    }

    public static bool TryParseCustomTarget(string? raw, out DiagnosticTargetSpec? spec, out string? errorKey)
    {
        spec = null;
        errorKey = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            errorKey = "MultiTargetInvalidEmpty";
            return false;
        }

        var trimmed = raw.Trim();
        if (trimmed.Length > 253 || trimmed.Any(char.IsControl) || trimmed.Any(char.IsWhiteSpace))
        {
            errorKey = "MultiTargetInvalidFormat";
            return false;
        }

        if (IPAddress.TryParse(trimmed, out var ip))
        {
            var normalizedIp = ip.ToString();
            spec = new DiagnosticTargetSpec(normalizedIp, normalizedIp, normalizedIp, DiagnosticTargetKind.CustomHost);
            return true;
        }

        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
                || string.IsNullOrWhiteSpace(uri.Host)
                || uri.Scheme is not ("http" or "https"))
            {
                errorKey = "MultiTargetInvalidFormat";
                return false;
            }

            spec = new DiagnosticTargetSpec(uri.Host, uri.ToString(), uri.Host, DiagnosticTargetKind.LabService, uri.ToString());
            return true;
        }

        if (Uri.CheckHostName(trimmed) == UriHostNameType.Dns && trimmed.Contains('.'))
        {
            spec = new DiagnosticTargetSpec(trimmed, trimmed, trimmed, DiagnosticTargetKind.CustomHost);
            return true;
        }

        errorKey = "MultiTargetInvalidFormat";
        return false;
    }

    public IReadOnlyList<DiagnosticTargetSpec> BuildTargetList(AppSettings? settings, MultiTargetNetworkContext context)
    {
        var specs = new List<DiagnosticTargetSpec>();
        var seenHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(context.DefaultGateway))
        {
            specs.Add(new DiagnosticTargetSpec("Gateway", context.DefaultGateway, context.DefaultGateway, DiagnosticTargetKind.Gateway));
            seenHosts.Add(context.DefaultGateway);
        }

        foreach (var dns in context.DnsServers.Take(1))
        {
            if (seenHosts.Add(dns))
            {
                specs.Add(new DiagnosticTargetSpec($"DNS ({dns})", dns, dns, DiagnosticTargetKind.DnsServer));
            }
        }

        foreach (var (label, host) in BuiltInPublicReferences)
        {
            if (seenHosts.Add(host))
            {
                specs.Add(new DiagnosticTargetSpec(label, host, host, DiagnosticTargetKind.PublicProbe));
            }
        }

        if (settings?.CustomDiagnosticTargets is { Count: > 0 } customTargets)
        {
            foreach (var raw in customTargets.Take(MaxCustomTargets))
            {
                if (TryParseCustomTarget(raw, out var parsed, out _) && parsed is not null && seenHosts.Add(parsed.RawTarget))
                {
                    specs.Add(parsed);
                }
            }
        }

        return specs;
    }

    public async Task<MultiTargetDiagnosticReport> RunAsync(
        AppSettings? settings = null,
        BurstPingOptions? pingOptions = null,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var startedAt = DateTimeOffset.UtcNow;
        var context = _networkContextReader();
        var targets = BuildTargetList(settings, context);
        var options = pingOptions ?? new BurstPingOptions(Count: 15, IntervalMs: 200, TimeoutMs: 1000);

        using var gate = new SemaphoreSlim(MaxConcurrency, MaxConcurrency);
        var tasks = targets.Select(async spec =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                progress?.Report(spec.Label);
                return await ProbeTargetAsync(spec, options, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }).ToArray();

        var outcomes = await Task.WhenAll(tasks).ConfigureAwait(false);
        var (conclusion, hints) = ClassifyFaultLayer(outcomes);
        return new MultiTargetDiagnosticReport(
            StartedAtUtc: startedAt,
            CompletedAtUtc: DateTimeOffset.UtcNow,
            AdapterName: context.AdapterName,
            DefaultGateway: context.DefaultGateway,
            Outcomes: outcomes,
            Conclusion: conclusion,
            HintKeys: hints);
    }

    private async Task<TargetDiagnosticOutcome> ProbeTargetAsync(
        DiagnosticTargetSpec spec,
        BurstPingOptions options,
        CancellationToken cancellationToken)
    {
        string? resolvedAddress = null;
        double? dnsLatencyMs = null;

        if (IPAddress.TryParse(spec.PingHost, out var literalIp))
        {
            resolvedAddress = literalIp.ToString();
        }
        else
        {
            (resolvedAddress, dnsLatencyMs) = await _dnsResolver(spec.PingHost, cancellationToken).ConfigureAwait(false);
        }

        BurstPingResult pingResult;
        if (!string.IsNullOrWhiteSpace(resolvedAddress))
        {
            pingResult = await _pingService.SampleAsync(resolvedAddress, options, progress: null, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            pingResult = new BurstPingResult(
                spec.PingHost,
                DateTimeOffset.UtcNow,
                Sent: options.Count,
                Received: 0,
                PacketLossPercent: 100,
                MinMs: null,
                AvgMs: null,
                P95Ms: null,
                MaxMs: null,
                StdDevMs: null,
                SpikesOver20Ms: 0,
                SpikesOver50Ms: 0,
                SuspectedPeriodicSpikes: false,
                EstimatedSpikePeriodSeconds: null,
                Rating: BurstPingRating.Poor,
                Samples: []);
        }

        bool? httpReachable = null;
        int? httpStatusCode = null;
        string? httpError = null;
        if (!string.IsNullOrWhiteSpace(spec.HttpUrl))
        {
            var http = await _httpProber(spec.HttpUrl, cancellationToken).ConfigureAwait(false);
            httpReachable = http.Reachable;
            httpStatusCode = http.StatusCode;
            httpError = http.Error;
        }

        return new TargetDiagnosticOutcome(
            Spec: spec,
            ResolvedAddress: resolvedAddress,
            DnsLatencyMs: dnsLatencyMs,
            Ping: pingResult,
            HttpReachable: httpReachable,
            HttpStatusCode: httpStatusCode,
            HttpError: httpError);
    }

    public static (FaultLayerConclusion Conclusion, IReadOnlyList<string> HintKeys) ClassifyFaultLayer(
        IReadOnlyList<TargetDiagnosticOutcome> outcomes)
    {
        if (outcomes.Count == 0)
        {
            return (FaultLayerConclusion.MixedOrInconclusive, ["MultiTargetHintNoTargets"]);
        }

        var gateway = outcomes.FirstOrDefault(item => item.Spec.Kind == DiagnosticTargetKind.Gateway);
        var publicTargets = outcomes.Where(item => item.Spec.Kind == DiagnosticTargetKind.PublicProbe).ToArray();
        var customTargets = outcomes.Where(item => item.Spec.Kind is DiagnosticTargetKind.CustomHost or DiagnosticTargetKind.LabService).ToArray();
        var domainTargets = outcomes.Where(item => item.IsDomainTarget).ToArray();

        static bool IsSeverelyDegraded(TargetDiagnosticOutcome outcome) =>
            outcome.Ping.Received == 0 || outcome.Ping.PacketLossPercent >= 10 || outcome.Ping.Rating == BurstPingRating.Poor;

        static bool IsHealthy(TargetDiagnosticOutcome outcome) =>
            outcome.Ping.Received > 0 && outcome.Ping.PacketLossPercent < 5 && outcome.Ping.Rating is BurstPingRating.Excellent or BurstPingRating.Good;

        var hints = new List<string>();

        if (gateway is not null && IsSeverelyDegraded(gateway))
        {
            hints.Add("MultiTargetHintGatewayIssue");
            if (gateway.Ping.SuspectedPeriodicSpikes)
            {
                hints.Add("MultiTargetHintPeriodicSpikes");
            }
            return (FaultLayerConclusion.LocalLinkOrGateway, hints);
        }

        var gatewayReachable = gateway is null || gateway.Ping.Received > 0;
        var anyIpTargetReachable = outcomes.Any(item => !item.IsDomainTarget && item.Ping.Received > 0);
        if (gatewayReachable && anyIpTargetReachable && domainTargets.Length > 0 && domainTargets.All(item => item.DnsFailed))
        {
            hints.Add("MultiTargetHintDnsIssue");
            return (FaultLayerConclusion.DnsResolution, hints);
        }

        if (gatewayReachable && publicTargets.Length > 0 && publicTargets.All(IsSeverelyDegraded))
        {
            hints.Add("MultiTargetHintUpstreamIssue");
            return (FaultLayerConclusion.UpstreamOrIsp, hints);
        }

        var publicHealthy = publicTargets.Length == 0 || publicTargets.Any(IsHealthy);
        var degradedCustom = customTargets.Where(IsSeverelyDegraded).ToArray();
        if (gatewayReachable && publicHealthy && degradedCustom.Length > 0)
        {
            hints.Add("MultiTargetHintSpecificTarget");
            if (degradedCustom.Any(item => item.HttpReachable == true))
            {
                hints.Add("MultiTargetHintIcmpBlocked");
            }
            return (FaultLayerConclusion.SpecificTargetOnly, hints);
        }

        if (outcomes.All(item => !item.DnsFailed && !IsSeverelyDegraded(item) && item.Ping.PacketLossPercent == 0))
        {
            hints.Add("MultiTargetHintHealthy");
            return (FaultLayerConclusion.Healthy, hints);
        }

        hints.Add("MultiTargetHintMixed");
        if (outcomes.Any(item => item.Ping.SuspectedPeriodicSpikes))
        {
            hints.Add("MultiTargetHintPeriodicSpikes");
        }
        return (FaultLayerConclusion.MixedOrInconclusive, hints);
    }

    private static MultiTargetNetworkContext ReadActiveNetworkContext()
    {
        try
        {
            var defaultIdx = NetworkEnvironmentInspector.GetDefaultIpv4RouteInterfaceIndex();
            var candidates = NetworkInterface.GetAllNetworkInterfaces()
                .Where(nic => nic.OperationalStatus == OperationalStatus.Up && nic.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .ToArray();

            NetworkInterface? chosen = null;
            if (defaultIdx is { } idx)
            {
                chosen = candidates.FirstOrDefault(nic =>
                {
                    try { return nic.GetIPProperties().GetIPv4Properties()?.Index == idx; }
                    catch { return false; }
                });
            }

            chosen ??= candidates.FirstOrDefault(nic =>
                nic.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.Any.Equals(g.Address)));

            if (chosen is null)
            {
                return new MultiTargetNetworkContext(null, null, []);
            }

            var props = chosen.GetIPProperties();
            var gateway = props.GatewayAddresses
                .Select(item => item.Address)
                .FirstOrDefault(ip => ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.Any.Equals(ip))
                ?.ToString();
            var dns = props.DnsAddresses
                .Where(ip => ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.Any.Equals(ip))
                .Select(ip => ip.ToString())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return new MultiTargetNetworkContext(chosen.Name, gateway, dns);
        }
        catch
        {
            return new MultiTargetNetworkContext(null, null, []);
        }
    }

    private static async Task<(string? Address, double? LatencyMs)> ResolveHostAsync(string host, CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            var addresses = await Dns.GetHostAddressesAsync(host, timeout.Token).ConfigureAwait(false);
            sw.Stop();
            var preferred = addresses.FirstOrDefault(ip => ip.AddressFamily == AddressFamily.InterNetwork)
                ?? addresses.FirstOrDefault();
            return (preferred?.ToString(), Math.Round(sw.Elapsed.TotalMilliseconds, 1));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return (null, null);
        }
    }

    private static async Task<MultiTargetHttpProbeResult> ProbeHttpAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            using var handler = new SocketsHttpHandler { AllowAutoRedirect = true, ConnectTimeout = TimeSpan.FromSeconds(3) };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(4) };
            using var request = new HttpRequestMessage(HttpMethod.Head, url);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            var code = (int)response.StatusCode;
            return new MultiTargetHttpProbeResult(code is >= 200 and < 500, code);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new MultiTargetHttpProbeResult(false, null, ex.Message);
        }
    }
}
