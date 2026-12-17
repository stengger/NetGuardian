namespace NetGuardian.Core.Diagnostics;

/// <summary>对比两份网络配置快照，输出结构化变更项与排障提示。</summary>
public static class NetworkConfigDiffCalculator
{
    public static NetworkConfigDiffReport Compare(NetworkConfigSnapshot baseline, NetworkConfigSnapshot current)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(current);

        var diffs = new List<ConfigDiffItem>();

        CompareValue(
            diffs, "DiffCatRoute", "System", "DiffFieldDefaultRoute",
            baseline.DefaultRouteAdapterName, current.DefaultRouteAdapterName,
            ConfigDiffImpact.High, "DiffHintDefaultRoute");

        CompareValue(
            diffs, "DiffCatRoute", "System", "DiffFieldDefaultGateway",
            baseline.DefaultGateway, current.DefaultGateway,
            ConfigDiffImpact.High, "DiffHintDefaultGateway");

        CompareProxyAndVpn(diffs, baseline.ProxyAndVpn, current.ProxyAndVpn);
        CompareAdapters(diffs, baseline.Adapters, current.Adapters);
        CompareWifiTuning(diffs, baseline.WifiTuningProperties, current.WifiTuningProperties);
        CompareHosts(diffs, baseline.Hosts, current.Hosts);
        ComparePowerAndServices(diffs, baseline.PowerAndServices, current.PowerAndServices);

        var ordered = diffs
            .OrderByDescending(item => item.Impact)
            .ThenBy(item => item.CategoryKey, StringComparer.Ordinal)
            .ThenBy(item => item.Target, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new NetworkConfigDiffReport(baseline, current, ordered);
    }

    private static void CompareProxyAndVpn(List<ConfigDiffItem> diffs, ProxyVpnSummaryRecord before, ProxyVpnSummaryRecord after)
    {
        if (before.SystemProxyEnabled != after.SystemProxyEnabled)
        {
            diffs.Add(new ConfigDiffItem(
                "DiffCatProxyVpn", "System Proxy", "DiffFieldProxyEnabled",
                before.SystemProxyEnabled ? "On" : "Off",
                after.SystemProxyEnabled ? "On" : "Off",
                ConfigDiffImpact.High, "DiffHintProxyChanged"));
        }

        CompareValue(
            diffs, "DiffCatProxyVpn", "System Proxy", "DiffFieldProxyServer",
            before.SystemProxyServer, after.SystemProxyServer,
            ConfigDiffImpact.High, "DiffHintProxyChanged");

        CompareValue(
            diffs, "DiffCatProxyVpn", "System Proxy", "DiffFieldPacUrl",
            before.AutoConfigUrl, after.AutoConfigUrl,
            ConfigDiffImpact.Medium, "DiffHintProxyChanged");

        CompareList(
            diffs, "DiffCatProxyVpn", "VPN / TUN", "DiffFieldActiveVpns",
            before.ActiveVpnInterfaces, after.ActiveVpnInterfaces,
            ConfigDiffImpact.High, "DiffHintVpnChanged");

        var beforeEnv = FormatEnvProxies(before);
        var afterEnv = FormatEnvProxies(after);
        CompareList(
            diffs, "DiffCatProxyVpn", "Env Proxy", "DiffFieldEnvProxy",
            beforeEnv, afterEnv,
            ConfigDiffImpact.Medium, "DiffHintProxyChanged");
    }

    private static IReadOnlyList<string> FormatEnvProxies(ProxyVpnSummaryRecord record)
    {
        if (record.EnvProxyFingerprints is { Count: > 0 } fps)
        {
            return fps.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => $"{kv.Key}#{kv.Value}")
                .ToArray();
        }
        return record.EnvProxyVariables;
    }

    private static void CompareAdapters(
        List<ConfigDiffItem> diffs,
        IReadOnlyList<AdapterConfigRecord> beforeList,
        IReadOnlyList<AdapterConfigRecord> afterList)
    {
        var beforeMap = beforeList.ToDictionary(a => a.AdapterName, StringComparer.OrdinalIgnoreCase);
        var afterMap = afterList.ToDictionary(a => a.AdapterName, StringComparer.OrdinalIgnoreCase);

        foreach (var name in beforeMap.Keys.Union(afterMap.Keys, StringComparer.OrdinalIgnoreCase))
        {
            var hasBefore = beforeMap.TryGetValue(name, out var before);
            var hasAfter = afterMap.TryGetValue(name, out var after);
            if (!hasBefore || !hasAfter)
            {
                diffs.Add(new ConfigDiffItem(
                    "DiffCatAdapter", name, "DiffFieldAdapterPresence",
                    hasBefore ? before!.Status : "—",
                    hasAfter ? after!.Status : "—",
                    ConfigDiffImpact.Medium, "DiffHintAdapterChanged"));
                continue;
            }

            CompareList(diffs, "DiffCatDns", name, "DiffFieldDnsServers", before!.DnsServers, after!.DnsServers, ConfigDiffImpact.High, "DiffHintDnsChanged");
            CompareValue(diffs, "DiffCatAdapter", name, "DiffFieldDriverVersion", before.DriverVersion, after.DriverVersion, ConfigDiffImpact.High, "DiffHintDriverChanged");
            CompareValue(diffs, "DiffCatAdapter", name, "DiffFieldDhcp", before.DhcpEnabled?.ToString(), after.DhcpEnabled?.ToString(), ConfigDiffImpact.Medium, "DiffHintAdapterChanged");
            CompareValue(diffs, "DiffCatAdapter", name, "DiffFieldMtu", before.Mtu?.ToString(), after.Mtu?.ToString(), ConfigDiffImpact.Medium, "DiffHintAdapterChanged");
            CompareValue(diffs, "DiffCatAdapter", name, "DiffFieldMetric", before.Ipv4Metric?.ToString(), after.Ipv4Metric?.ToString(), ConfigDiffImpact.Low, "DiffHintAdapterChanged");
        }
    }

    private static void CompareWifiTuning(
        List<ConfigDiffItem> diffs,
        IReadOnlyDictionary<string, string> before,
        IReadOnlyDictionary<string, string> after)
    {
        foreach (var key in before.Keys.Union(after.Keys, StringComparer.OrdinalIgnoreCase))
        {
            before.TryGetValue(key, out var b);
            after.TryGetValue(key, out var a);
            CompareValue(diffs, "DiffCatWifiTuning", key, "DiffFieldWifiProperty", b, a, ConfigDiffImpact.Medium, "DiffHintWifiTuningChanged");
        }
    }

    private static void CompareHosts(List<ConfigDiffItem> diffs, HostsSnapshotRecord before, HostsSnapshotRecord after)
    {
        if (string.Equals(before.EffectiveSha256, after.EffectiveSha256, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var beforeSet = before.CustomMappings.Select(m => $"{m.Hostname}->{m.IpAddress}").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var afterSet = after.CustomMappings.Select(m => $"{m.Hostname}->{m.IpAddress}").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var allAdded = afterSet.Except(beforeSet, StringComparer.OrdinalIgnoreCase).ToArray();
        var allRemoved = beforeSet.Except(afterSet, StringComparer.OrdinalIgnoreCase).ToArray();
        var addedPreview = allAdded.Take(4).ToArray();
        var removedPreview = allRemoved.Take(4).ToArray();
        var beforeExtra = (allRemoved.Length > 4 ? $" +{allRemoved.Length - 4} more" : "") + (before.Truncated ? " (partial)" : "");
        var afterExtra = (allAdded.Length > 4 ? $" +{allAdded.Length - 4} more" : "") + (after.Truncated ? " (partial)" : "");

        diffs.Add(new ConfigDiffItem(
            "DiffCatHosts", "HOSTS", "DiffFieldHostsMappings",
            $"{before.CustomEntryCount} entries ({ShortHash(before.EffectiveSha256)})"
                + (removedPreview.Length > 0 ? $" [-{string.Join(", ", removedPreview)}{beforeExtra}]" : beforeExtra),
            $"{after.CustomEntryCount} entries ({ShortHash(after.EffectiveSha256)})"
                + (addedPreview.Length > 0 ? $" [+{string.Join(", ", addedPreview)}{afterExtra}]" : afterExtra),
            ConfigDiffImpact.High, "DiffHintHostsChanged"));
    }

    private static void ComparePowerAndServices(List<ConfigDiffItem> diffs, PowerAndServicesRecord before, PowerAndServicesRecord after)
    {
        CompareValue(
            diffs, "DiffCatPower", "Power Plan", "DiffFieldAcSleep",
            FormatSeconds(before.AcSleepTimeoutSeconds), FormatSeconds(after.AcSleepTimeoutSeconds),
            after.AcSleepTimeoutSeconds is > 0 ? ConfigDiffImpact.High : ConfigDiffImpact.Low,
            "DiffHintPowerChanged");

        CompareValue(
            diffs, "DiffCatPower", "Wi-Fi Power", "DiffFieldWifiPowerMode",
            before.AcWifiPowerSavingMode?.ToString(), after.AcWifiPowerSavingMode?.ToString(),
            ConfigDiffImpact.Medium, "DiffHintPowerChanged");

        CompareValue(
            diffs, "DiffCatPower", "Wi-Fi NIC", "DiffFieldNicPowerOff",
            before.WifiAllowPowerOffToSavePower?.ToString(), after.WifiAllowPowerOffToSavePower?.ToString(),
            after.WifiAllowPowerOffToSavePower == true ? ConfigDiffImpact.High : ConfigDiffImpact.Low,
            "DiffHintPowerChanged");

        var bSvc = before.Services.ToDictionary(s => s.ServiceName, StringComparer.OrdinalIgnoreCase);
        var aSvc = after.Services.ToDictionary(s => s.ServiceName, StringComparer.OrdinalIgnoreCase);
        foreach (var name in bSvc.Keys.Union(aSvc.Keys, StringComparer.OrdinalIgnoreCase))
        {
            bSvc.TryGetValue(name, out var b);
            aSvc.TryGetValue(name, out var a);
            var bText = b is null ? "—" : $"{b.State}/{b.StartMode}";
            var aText = a is null ? "—" : $"{a.State}/{a.StartMode}";
            if (!string.Equals(bText, aText, StringComparison.OrdinalIgnoreCase))
            {
                diffs.Add(new ConfigDiffItem(
                    "DiffCatServices", name, "DiffFieldServiceState",
                    bText, aText,
                    ConfigDiffImpact.High, "DiffHintServiceChanged"));
            }
        }
    }

    private static void CompareValue(
        List<ConfigDiffItem> diffs,
        string categoryKey,
        string target,
        string fieldKey,
        string? before,
        string? after,
        ConfigDiffImpact impact,
        string hintKey)
    {
        var b = string.IsNullOrWhiteSpace(before) ? "—" : before.Trim();
        var a = string.IsNullOrWhiteSpace(after) ? "—" : after.Trim();
        if (!string.Equals(b, a, StringComparison.OrdinalIgnoreCase))
        {
            diffs.Add(new ConfigDiffItem(categoryKey, target, fieldKey, b, a, impact, hintKey));
        }
    }

    private static void CompareList(
        List<ConfigDiffItem> diffs,
        string categoryKey,
        string target,
        string fieldKey,
        IReadOnlyList<string> before,
        IReadOnlyList<string> after,
        ConfigDiffImpact impact,
        string hintKey)
    {
        var b = before.Count == 0 ? "—" : string.Join(", ", before);
        var a = after.Count == 0 ? "—" : string.Join(", ", after);
        if (!string.Equals(b, a, StringComparison.OrdinalIgnoreCase))
        {
            diffs.Add(new ConfigDiffItem(categoryKey, target, fieldKey, b, a, impact, hintKey));
        }
    }

    private static string ShortHash(string? hash) =>
        string.IsNullOrWhiteSpace(hash) ? "-" : hash[..Math.Min(8, hash.Length)];

    private static string? FormatSeconds(int? seconds) => seconds switch
    {
        null => null,
        0 => "Never (0s)",
        int s => $"{s}s"
    };
}
