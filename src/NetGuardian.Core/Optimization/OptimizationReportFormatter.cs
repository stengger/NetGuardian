using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using NetGuardian.Core.Logging;

namespace NetGuardian.Core.Optimization;

public sealed record OptimizationReportOptions(bool English = false, bool HideBssidSuffix = true,
    IReadOnlyCollection<string>? KnownSecrets = null);

public static class OptimizationReportFormatter
{
    private static readonly Regex BssidPattern = new(
        @"(?<![0-9a-f])([0-9a-f]{2}(?<separator>[:-])[0-9a-f]{2}\k<separator>[0-9a-f]{2})(?:\k<separator>[0-9a-f]{2}){3}(?![0-9a-f])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    public static string FormatComparison(OptimizationComparison comparison, OptimizationReportOptions? options = null)
    {
        options ??= new();
        var report = new StringBuilder().AppendLine(Text(options, "# 网络优化前后对比", "# Network optimization comparison")).AppendLine();
        AppendSnapshot(report, Text(options, "优化前", "Before"), comparison.Baseline, options);
        AppendSnapshot(report, Text(options, "优化后", "After"), comparison.Current, options);
        report.AppendLine(Text(options, "| 指标 | 优化前 | 优化后 | 变化 | 变化百分比 |", "| Metric | Before | After | Change | Change (%) |"))
            .AppendLine("| --- | ---: | ---: | ---: | ---: |");
        foreach (var item in comparison.Metrics)
        {
            var unit = item.Metric == OptimizationMetric.PacketLossPercent ? "%" : string.Empty;
            var changeUnit = item.Metric == OptimizationMetric.PacketLossPercent ? Text(options, " 个百分点", " pp") : string.Empty;
            report.AppendLine($"| {MetricLabel(item.Metric).InLanguage(options.English)} | {Number(item.Before, unit)} | " +
                $"{Number(item.After, unit)} | {Number(item.Change, changeUnit, signed: true)} | {Number(item.PercentChange, "%", signed: true, precision: "0.0")} |");
        }

        return report.ToString();
    }

    public static string FormatAssessment(OptimizationAssessment assessment, OptimizationReportOptions? options = null)
    {
        options ??= new();
        var report = new StringBuilder().AppendLine(Text(options, "# 网络体检报告", "# Network health report")).AppendLine();
        var snapshot = assessment.CreateSnapshot(assessment.Gateway?.SampledAt ?? assessment.Dns?.SampledAt);
        AppendSnapshot(report, Text(options, "当前连接", "Current connection"), snapshot, options);

        if (assessment.Spectrum is { } spectrum)
        {
            report.AppendLine(Text(options, "## 无线频谱", "## Wi-Fi spectrum")).AppendLine();
            if (spectrum.Health is { } health)
                report.AppendLine($"- {Text(options, "健康等级", "Health")} · {HealthLabel(health).InLanguage(options.English)}");
            foreach (var band in new[] { spectrum.TwoPointFourGhz, spectrum.FiveGhz })
            {
                if (band.Recommendation is { } channel)
                    report.AppendLine($"- {band.Band} · Ch {channel.PrimaryChannel} · {channel.ChannelWidthMhz} MHz · {channel.Reason.InLanguage(options.English)}");
            }

            if (spectrum.StrongInterferers.Count > 0)
            {
                report.AppendLine().AppendLine(Text(options, "| 强邻居 | BSSID | 信号 | 信道 | 带宽 |", "| Strong neighbor | BSSID | Signal | Channel | Width |"))
                    .AppendLine("| --- | --- | ---: | ---: | ---: |");
                foreach (var neighbor in spectrum.StrongInterferers)
                    report.AppendLine($"| {Safe(neighbor.Ssid, options)} | {Safe(neighbor.Bssid, options)} | " +
                        $"{neighbor.RssiDbm} dBm | {neighbor.PrimaryChannel} | {neighbor.ChannelWidthMhz} MHz |");
            }
            report.AppendLine();
        }

        if (assessment.Gateway is { } gateway)
        {
            report.AppendLine(Text(options, "## 网关延迟", "## Gateway latency")).AppendLine()
                .AppendLine($"- {Text(options, "目标与收包", "Target and replies")} · {Safe(gateway.Target, options)} · {gateway.Received}/{gateway.Sent}")
                .AppendLine($"- {Text(options, "均值 / P95 / 峰值 / 抖动", "Mean / P95 / Max / Std. dev.")} · " +
                    $"{Number(gateway.AvgMs, " ms")} / {Number(gateway.P95Ms, " ms")} / {Number(gateway.MaxMs, " ms")} / {Number(gateway.StdDevMs, " ms")}")
                .AppendLine($"- {Text(options, "丢包率", "Packet loss")} · {Number(gateway.PacketLossPercent, "%")}");
            if (gateway.EstimatedSpikePeriodSeconds is double period)
                report.AppendLine($"- {Text(options, "疑似尖峰周期", "Suspected spike period")} · {Number(period, " s")}");
            report.AppendLine();
        }

        if (assessment.Dns is { } dns)
        {
            report.AppendLine(Text(options, "## DNS 测速", "## DNS benchmark")).AppendLine()
                .AppendLine($"- {Text(options, "查询域名", "Query name")} · {Safe(dns.QueryName, options)}").AppendLine()
                .AppendLine(Text(options, "| DNS | 均值 | 最低 | 最高 | 丢包率 |", "| DNS | Mean | Min | Max | Loss |"))
                .AppendLine("| --- | ---: | ---: | ---: | ---: |");
            foreach (var server in dns.Servers)
                report.AppendLine($"| {Safe(server.Address, options)}{(server.IsCurrent ? Text(options, "（当前）", " (current)") : "")} | " +
                    $"{Number(server.AvgMs, " ms")} | {Number(server.MinMs, " ms")} | {Number(server.MaxMs, " ms")} | {Number(server.PacketLossPercent, "%")} |");
            report.AppendLine();
        }

        if (assessment.Recommendations.Count > 0)
        {
            report.AppendLine(Text(options, "## 建议", "## Recommendations")).AppendLine();
            foreach (var item in assessment.Recommendations)
                report.AppendLine($"- {CategoryLabel(item.Category).InLanguage(options.English)} · {Safe(item.Message.InLanguage(options.English), options)}");
        }

        return report.ToString();
    }

    private static void AppendSnapshot(StringBuilder report, string title, OptimizationSnapshot snapshot, OptimizationReportOptions options)
    {
        var timestamp = snapshot.SampledAt.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);
        var channel = snapshot.PrimaryChannel is int primary ? $"Ch {primary}" : "—";
        report.AppendLine($"## {title}").AppendLine()
            .AppendLine($"- {Text(options, "时间", "Time")} · {timestamp}")
            .AppendLine($"- SSID · {Safe(snapshot.Ssid, options)} · BSSID · {Safe(snapshot.Bssid, options)}")
            .AppendLine($"- {Text(options, "频段与信道", "Band and channel")} · {Safe(snapshot.Band, options)} · {channel} · {Number(snapshot.ChannelWidthMhz, " MHz")}")
            .AppendLine($"- RSSI · {Number(snapshot.RssiDbm, " dBm")}").AppendLine();
    }

    private static string Safe(string? value, OptimizationReportOptions options)
    {
        if (string.IsNullOrWhiteSpace(value)) return "—";
        var redacted = DiagnosticTextRedactor.Redact(value, options.KnownSecrets ?? []);
        if (options.HideBssidSuffix)
            redacted = BssidPattern.Replace(redacted, "${1}${separator}XX${separator}XX${separator}XX");
        var result = new StringBuilder(redacted.Length);
        foreach (var character in redacted)
        {
            if (character is '\r' or '\n' or '\t')
                result.Append(' ');
            else if (!char.IsControl(character) && char.GetUnicodeCategory(character) != UnicodeCategory.Format)
            {
                if (character is '\\' or '|' or '[' or ']' or '<' or '>' or '`' or '*' or '_' or '&' or '!' or '~')
                    result.Append('\\');
                result.Append(character);
            }
        }

        return result.ToString();
    }

    private static string Number(double? value, string unit = "", bool signed = false, string precision = "0.##")
    {
        if (value is null) return "—";
        var number = value.Value.ToString(precision, CultureInfo.InvariantCulture);
        return (signed && value.Value > 0 ? "+" : "") + number + unit;
    }

    private static string Text(OptimizationReportOptions options, string chinese, string english) => options.English ? english : chinese;

    private static LocalizedOptimizationText HealthLabel(SpectrumHealth health) => health switch
    {
        SpectrumHealth.Good => new("良好", "Good"),
        SpectrumHealth.Moderate => new("一般", "Moderate"),
        _ => new("拥挤", "Congested")
    };

    private static LocalizedOptimizationText CategoryLabel(OptimizationCategory category) => category == OptimizationCategory.LocalAction
        ? new("本机操作", "Local action") : new("路由器建议", "Router guidance");

    private static LocalizedOptimizationText MetricLabel(OptimizationMetric metric) => metric switch
    {
        OptimizationMetric.GatewayAvgMs => new("平均延迟 (ms)", "Mean latency (ms)"),
        OptimizationMetric.GatewayMaxMs => new("峰值延迟 (ms)", "Peak latency (ms)"),
        OptimizationMetric.GatewayStdDevMs => new("延迟抖动 (ms)", "Latency standard deviation (ms)"),
        OptimizationMetric.PacketLossPercent => new("丢包率", "Packet loss"),
        OptimizationMetric.RssiDbm => new("信号 RSSI (dBm)", "Signal RSSI (dBm)"),
        OptimizationMetric.ReceiveRateMbps => new("下行协商速率 (Mbps)", "Receive link rate (Mbps)"),
        OptimizationMetric.TransmitRateMbps => new("上行协商速率 (Mbps)", "Transmit link rate (Mbps)"),
        OptimizationMetric.StrongInterfererCount => new("强干扰源数量", "Strong interferers"),
        _ => new("未知指标", "Unknown metric")
    };
}
