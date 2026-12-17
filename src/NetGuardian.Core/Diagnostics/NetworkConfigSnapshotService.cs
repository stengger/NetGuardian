using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NetGuardian.Core.Network;
using NetGuardian.Core.Optimization;
using NetGuardian.Core.Settings;
using NetGuardian.Core.SystemCommands;

namespace NetGuardian.Core.Diagnostics;

/// <summary>只读采集当前网络关键配置快照（路由、DNS、代理/VPN、网卡与驱动、无线高级属性、HOSTS、电源策略与核心服务）。</summary>
public sealed class NetworkConfigSnapshotService
{
    private readonly IUnattendedHealthEnvironment _healthEnv;
    private readonly IWifiAdapterTuningService _wifiTuning;
    private readonly ISystemCommandRunner _commands;
    private readonly Func<ProxyAndVpnSnapshot> _proxyReader;
    private readonly Func<AppSettings?, HostsInspectionReport> _hostsReader;
    private readonly Func<DateTimeOffset> _clock;

    public NetworkConfigSnapshotService(
        IUnattendedHealthEnvironment? healthEnv = null,
        IWifiAdapterTuningService? wifiTuning = null,
        ISystemCommandRunner? commands = null,
        Func<ProxyAndVpnSnapshot>? proxyReader = null,
        Func<AppSettings?, HostsInspectionReport>? hostsReader = null,
        Func<DateTimeOffset>? clock = null)
    {
        _commands = commands ?? ProcessCommandRunner.CreateWindowsDefault();
        _healthEnv = healthEnv ?? new WindowsUnattendedHealthEnvironment(_commands);
        _wifiTuning = wifiTuning ?? new WifiAdapterTuningService(_commands, new AdapterTuningBackupStore());
        _proxyReader = proxyReader ?? (() => ProxyAndVpnInspector.Inspect());
        _hostsReader = hostsReader ?? (settings => HostsInspector.Inspect(settings: settings));
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public async Task<NetworkConfigSnapshot> CaptureAsync(
        AppSettings? settings,
        string label,
        bool isPinnedBaseline = false,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var capturedAt = _clock();

        var driverMapTask = QueryAdapterDriversAsync(cancellationToken);
        var powerTask = _healthEnv.InspectPowerPolicyAsync(cancellationToken);
        var servicesTask = _healthEnv.InspectServicesAsync(UnattendedHealthCheckService.CriticalNetworkServices, cancellationToken);
        var proxyTask = Task.Run(() => _proxyReader(), cancellationToken);
        var hostsTask = Task.Run(() => _hostsReader(settings), cancellationToken);

        await Task.WhenAll(driverMapTask, powerTask, servicesTask, proxyTask, hostsTask).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var driverMap = await driverMapTask;
        var (defaultAdapter, defaultGateway, primaryWifiAdapterName, adapters) = ReadAdapters(driverMap);

        var wifiProps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(primaryWifiAdapterName))
        {
            var tuning = await _wifiTuning.InspectAsync(primaryWifiAdapterName, cancellationToken).ConfigureAwait(false);
            if (tuning.Succeeded)
            {
                foreach (var prop in tuning.Properties)
                {
                    if (!string.IsNullOrWhiteSpace(prop.RegistryKeyword))
                    {
                        wifiProps[prop.RegistryKeyword] = prop.DisplayValue ?? prop.RegistryValue ?? "-";
                    }
                }
            }
        }

        var proxySnap = await proxyTask;
        var envFingerprints = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in proxySnap.EnvironmentProxies)
        {
            if (string.IsNullOrWhiteSpace(entry.VariableName)) continue;
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(entry.RedactedValue ?? "")))[..8].ToLowerInvariant();
            envFingerprints[entry.VariableName] = hash;
        }
        var proxySummary = new ProxyVpnSummaryRecord(
            proxySnap.SystemProxyEnabled,
            proxySnap.SystemProxyServer,
            proxySnap.AutoConfigUrl,
            proxySnap.EnvironmentProxies.Select(e => e.VariableName).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray(),
            proxySnap.ActiveVpnInterfaces.Select(v => v.Name).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray(),
            envFingerprints);

        var hostsReport = await hostsTask;
        var customMappingsAll = hostsReport.ActiveEntries
            .Where(e => !e.IsBuiltInDefault)
            .Select(e => new HostsMappingRecord(e.Hostname.ToLowerInvariant(), e.IpAddress))
            .Distinct()
            .OrderBy(e => e.Hostname, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var hostsTruncated = hostsReport.Truncated || customMappingsAll.Length > 200;
        var hostsSummary = new HostsSnapshotRecord(
            hostsReport.ReadSucceeded,
            hostsReport.CustomActiveCount,
            hostsReport.EffectiveSha256,
            customMappingsAll.Take(200).ToArray(),
            hostsTruncated);

        var power = await powerTask;
        var services = await servicesTask;
        var powerAndServices = new PowerAndServicesRecord(
            power.AcSleepTimeoutSeconds,
            power.AcWifiPowerSavingMode,
            power.WifiAllowPowerOffToSavePower,
            services.Select(s => new ServiceStateRecord(s.ServiceName, s.State ?? "Missing", s.StartMode ?? "-"))
                .OrderBy(s => s.ServiceName, StringComparer.OrdinalIgnoreCase)
                .ToArray());

        return new NetworkConfigSnapshot(
            SchemaVersion: 1,
            SnapshotId: Guid.NewGuid().ToString("N")[..12],
            CapturedAtUtc: capturedAt,
            Label: string.IsNullOrWhiteSpace(label) ? capturedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : label.Trim(),
            IsPinnedBaseline: isPinnedBaseline,
            DefaultRouteAdapterName: defaultAdapter,
            DefaultGateway: defaultGateway,
            Adapters: adapters,
            ProxyAndVpn: proxySummary,
            WifiTuningProperties: wifiProps,
            Hosts: hostsSummary,
            PowerAndServices: powerAndServices);
    }

    private static (string? DefaultAdapter, string? DefaultGateway, string? PrimaryWifiAdapter, IReadOnlyList<AdapterConfigRecord> Adapters) ReadAdapters(
        IReadOnlyDictionary<string, (string? Version, string? Date)> driverMap)
    {
        var defaultIdx = NetworkEnvironmentInspector.GetDefaultIpv4RouteInterfaceIndex();
        string? defaultAdapter = null;
        string? defaultGateway = null;
        string? defaultWifiAdapter = null;
        string? upWifiAdapter = null;
        string? anyWifiAdapter = null;
        var list = new List<AdapterConfigRecord>();

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces()
                .Where(item => item.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase))
            {
                var detail = NetworkEnvironmentInspector.ReadAdapterDetail(nic, defaultIdx);
                var props = nic.GetIPProperties();
                var gateway = props.GatewayAddresses
                    .Select(g => g.Address)
                    .FirstOrDefault(ip => ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.Any.Equals(ip))
                    ?.ToString();
                var dns = props.DnsAddresses
                    .Where(ip => ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.Any.Equals(ip))
                    .Select(ip => ip.ToString())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                if (detail.IsDefaultIpv4Route)
                {
                    defaultAdapter = nic.Name;
                    defaultGateway = gateway;
                }

                if (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
                {
                    anyWifiAdapter ??= nic.Name;
                    if (nic.OperationalStatus == OperationalStatus.Up) upWifiAdapter ??= nic.Name;
                    if (detail.IsDefaultIpv4Route) defaultWifiAdapter = nic.Name;
                }

                if (nic.OperationalStatus != OperationalStatus.Up && dns.Length == 0 && !detail.IsDefaultIpv4Route)
                {
                    continue;
                }

                driverMap.TryGetValue(nic.Name, out var drv);
                list.Add(new AdapterConfigRecord(
                    AdapterName: nic.Name,
                    Status: nic.OperationalStatus.ToString(),
                    Gateway: gateway,
                    DnsServers: dns,
                    DhcpEnabled: detail.DhcpEnabled,
                    Mtu: detail.Mtu,
                    Ipv4Metric: detail.Ipv4Metric,
                    DriverVersion: drv.Version,
                    DriverDate: drv.Date));
            }
        }
        catch
        {
            // 忽略接口瞬态枚举错误，保留已采集部分。
        }

        var primaryWifi = defaultWifiAdapter ?? upWifiAdapter ?? anyWifiAdapter;
        return (defaultAdapter, defaultGateway, primaryWifi, list);
    }

    private async Task<IReadOnlyDictionary<string, (string? Version, string? Date)>> QueryAdapterDriversAsync(CancellationToken cancellationToken)
    {
        var map = new Dictionary<string, (string? Version, string? Date)>(StringComparer.OrdinalIgnoreCase);
        if (!OperatingSystem.IsWindows()) return map;

        const string script = """
            [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
            $ErrorActionPreference='SilentlyContinue'
            Get-NetAdapter | Select-Object Name,DriverVersion,DriverDate | ConvertTo-Json -Compress
            """;
        var result = await _commands.RunAsync("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", script], cancellationToken).ConfigureAwait(false);
        if (!result.Ok || string.IsNullOrWhiteSpace(result.Output)) return map;

        try
        {
            using var doc = JsonDocument.Parse(result.Output);
            var elems = doc.RootElement.ValueKind == JsonValueKind.Array
                ? doc.RootElement.EnumerateArray().ToArray()
                : [doc.RootElement];
            foreach (var elem in elems)
            {
                var name = elem.TryGetProperty("Name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                var ver = elem.TryGetProperty("DriverVersion", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                var date = elem.TryGetProperty("DriverDate", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                if (!string.IsNullOrWhiteSpace(name))
                {
                    map[name] = (ver, date);
                }
            }
        }
        catch (JsonException) { }

        return map;
    }
}
