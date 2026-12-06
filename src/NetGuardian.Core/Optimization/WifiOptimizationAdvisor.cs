using System.Globalization;
using System.Net;
using NetGuardian.Core.Wifi;
using static NetGuardian.Core.Wifi.WifiInformationElementParser;

namespace NetGuardian.Core.Optimization;

public sealed class WifiOptimizationAdvisor
{
    public OptimizationAssessment Assess(WifiConnectionInfo? connection, SpectrumAnalysisResult? spectrum,
        BurstPingResult? gateway, DnsBenchmarkResult? dns, IReadOnlyList<SavedVisibleWifi>? savedVisibleWifi = null,
        string? gatewayAddress = null)
    {
        var recommendations = new List<OptimizationRecommendation>();
        var address = IPAddress.TryParse(gatewayAddress ?? gateway?.Target, out var gatewayIp) ? gatewayIp.ToString() : null;
        var currentBss = spectrum?.CurrentBss;
        if (connection is { ReadSucceeded: true, Connected: false })
        {
            recommendations.Add(new(OptimizationSeverity.Warning, OptimizationCategory.LocalAction,
                new("当前未连接 Wi-Fi，连接后可检查无线信号与网关延迟。",
                    "Wi-Fi is disconnected. Connect to measure signal and gateway latency.")));
        }

        if (currentBss is not null && spectrum is { Health: SpectrumHealth.Congested or SpectrumHealth.Moderate })
        {
            var channel = spectrum.Recommendation;
            if (currentBss.RssiDbm < -67)
            {
                recommendations.Add(new(OptimizationSeverity.Warning, OptimizationCategory.LocalAction,
                    new($"当前信号为 {currentBss.RssiDbm} dBm，可移近路由器后复测。",
                        $"Signal is {currentBss.RssiDbm} dBm. Move closer to the router and measure again.")));
            }

            if (spectrum.StrongInterferers.Count > 0 && channel is not null &&
                (channel.PrimaryChannel != currentBss.PrimaryChannel || channel.ChannelWidthMhz != currentBss.ChannelWidthMhz))
            {
                var overlap = spectrum.Has160MhzInterference
                    ? new LocalizedOptimizationText("检测到信号较强的 160 MHz 邻居与当前信道重叠。",
                        "A strong 160 MHz neighbor overlaps the current channel.")
                    : new LocalizedOptimizationText("检测到和当前信道重叠的强邻居。",
                        "Strong neighboring networks overlap the current channel.");
                recommendations.Add(new(OptimizationSeverity.Warning, OptimizationCategory.RouterGuidance,
                    new($"{overlap.Zh}建议在路由器尝试信道 {channel.PrimaryChannel}、{channel.ChannelWidthMhz} MHz。{channel.Reason.Zh}",
                        $"{overlap.En} Try channel {channel.PrimaryChannel} at {channel.ChannelWidthMhz} MHz in the router. {channel.Reason.En}"),
                    address is null ? OptimizationActionKind.None : OptimizationActionKind.OpenGateway,
                    address is null ? null : new(GatewayAddress: address)));
            }
        }

        if (gateway is not null)
        {
            if (gateway.PacketLossPercent >= 10 || gateway.Rating == BurstPingRating.Poor)
                recommendations.Add(new(gateway.Received == 0 ? OptimizationSeverity.Critical : OptimizationSeverity.Warning,
                    OptimizationCategory.LocalAction,
                    new("网关采样存在明显丢包或高延迟，建议靠近路由器或改用有线连接后复测。",
                        "Gateway sampling found significant packet loss or high latency. Retest closer to the router or over Ethernet.")));

            if (gateway.SuspectedPeriodicSpikes && gateway.EstimatedSpikePeriodSeconds is double period)
            {
                var seconds = period.ToString("0.##", CultureInfo.InvariantCulture);
                recommendations.Add(new(OptimizationSeverity.Warning, OptimizationCategory.LocalAction,
                    new($"网关延迟约每 {seconds} 秒出现尖峰。可暂停本机同步或上传后复测。",
                        $"Gateway latency spikes about every {seconds} seconds. Pause local syncing or uploads and retest.")));
            }
            else if (gateway.Rating == BurstPingRating.Degraded)
            {
                recommendations.Add(new(OptimizationSeverity.Warning, OptimizationCategory.LocalAction,
                    new("网关延迟或丢包已有波动，建议暂停网络负载后复测。",
                        "Gateway latency or loss is elevated. Pause network-heavy activity and retest.")));
            }
        }

        if (dns?.RecommendedServer is { } server)
        {
            recommendations.Add(new(OptimizationSeverity.Info, OptimizationCategory.LocalAction,
                new($"测速建议试用 DNS {server.Address}，更改后可再次测速对比。",
                    $"The benchmark favors DNS {server.Address}. Run it again after changing DNS."),
                OptimizationActionKind.ApplyDns, new(DnsAddress: server.Address, AdapterName: connection?.AdapterName)));
        }

        if (currentBss is not null && spectrum is not null)
        {
            var merged = spectrum.MergedSsids.FirstOrDefault(item => item.Ssid == currentBss.Ssid);
            if (merged is not null)
            {
                var oui = merged.SameOui
                    ? new LocalizedOptimizationText("两频段 BSSID 的 OUI 相同。", "The BSSIDs have matching OUI prefixes.")
                    : new LocalizedOptimizationText("两频段 BSSID 的 OUI 不同。", "The BSSIDs have different OUI prefixes.");
                recommendations.Add(new(OptimizationSeverity.Info, OptimizationCategory.RouterGuidance,
                    new($"当前 SSID 在 2.4 GHz 和 5 GHz 均可见，信号相差 {merged.RssiDifferenceDb} dB。{oui.Zh}",
                        $"The current SSID appears on both 2.4 GHz and 5 GHz with a {merged.RssiDifferenceDb} dB signal difference. {oui.En}")));
            }

            if (savedVisibleWifi is not null && spectrum.Health is SpectrumHealth.Moderate or SpectrumHealth.Congested)
            {
                var saved = savedVisibleWifi.FirstOrDefault(profile => !string.IsNullOrWhiteSpace(profile.ProfileName) &&
                    profile.Ssid != currentBss.Ssid && spectrum.Entries.Any(entry => entry.Ssid == profile.Ssid &&
                        entry.RssiDbm >= Math.Max(-67, currentBss.RssiDbm + 5) &&
                        (currentBss.Band != Band24 || entry.Band is Band5 or Band6)));

                if (saved is not null)
                    recommendations.Add(new(OptimizationSeverity.Info, OptimizationCategory.LocalAction,
                        new($"可试用信号更强的已保存网络 {saved.Ssid}，再对比网关延迟。",
                            $"Try the stronger saved network {saved.Ssid} and compare gateway latency."),
                        OptimizationActionKind.SwitchWifi, new(WifiProfileName: saved.ProfileName)));
            }
        }

        if (recommendations.Count == 0 &&
            (spectrum?.Health == SpectrumHealth.Good || gateway?.Rating is BurstPingRating.Excellent or BurstPingRating.Good))
            recommendations.Add(new(OptimizationSeverity.Good, OptimizationCategory.LocalAction,
                new("已完成的检测未发现明显异常。", "The completed checks found no significant issues.")));

        return new(connection, spectrum, gateway, dns,
            recommendations.OrderBy(recommendation => recommendation.Severity).ToArray());
    }
}
