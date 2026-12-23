using System;
using System.Collections.Generic;
using System.Linq;
using NetGuardian.Core.Connectivity;
using NetGuardian.Core.Models;
using Wpf.Ui.Controls;

namespace NetGuardian.App.Presentation;

internal enum ReplayTone { Unknown, Info, Healthy, Warning, Danger }
internal sealed record ReplayNode(string Name, SymbolRegular Icon, ReplayTone Tone, string Status, string Metric = "");
internal sealed record ReplayFrame(string Title, string Advice, ReplayTone Tone, IReadOnlyList<ReplayNode> Nodes);

internal static class IncidentReplay
{
    // 只使用当前观测点，避免把切换前的证据或后续复测结果带到另一个时间点。
    internal static ReplayFrame Analyze(IncidentStep step, bool english)
    {
        string T(string zh, string en) => english ? en : zh;
        var probes = step.Evidence?.Where(p => !string.IsNullOrWhiteSpace(p?.Name)).ToList() ?? [];
        var quality = ConnectivityQualitySummary.From(new ConnectivityReport { Probes = probes });
        var wifi = probes.Where(p => p.Name is "Wi-Fi adapter" or "Wi-Fi status" or "Wi-Fi connection"
            or "Wi-Fi hardware radio" or "Wi-Fi software radio" or "无线设备状态").ToArray();
        bool? link = step.Kind == IncidentStepKind.WifiAssociated ? true :
            wifi.Any(p => !p.Ok) ? false : wifi.Any(p => p.Name == "Wi-Fi connection") ? true : null;
        var ip = probes.FirstOrDefault(p => p.Name == "IPv4")?.Ok;
        var gateway = probes.FirstOrDefault(p => p.Name == "Default gateway")?.Ok;
        ReplayNode Unknown(string name, SymbolRegular icon) => new(name, icon, ReplayTone.Unknown, T("无记录", "No data"));
        ReplayNode State(string name, SymbolRegular icon, bool? ok, string pass, string fail) => ok switch
        {
            true => new(name, icon, ReplayTone.Healthy, pass),
            false => new(name, icon, ReplayTone.Danger, fail),
            _ => Unknown(name, icon)
        };
        string Time(ProbeTimingSummary q) => q.AverageMs is { } ms ? $"{ms:F0} ms" : "";
        ReplayNode Targets(string name, SymbolRegular icon, ProbeTimingSummary q, int required)
        {
            if (q.Attempted == 0) return Unknown(name, icon);
            var pass = q.Succeeded >= required;
            return new(name, icon, pass ? ReplayTone.Healthy : ReplayTone.Danger,
                $"{q.Succeeded}/{q.Attempted} " + (pass ? T("达标", "pass") : T("未达标", "fail")), Time(q));
        }
        var ping = quality.Gateway;
        var gatewayName = T("网关", "Gateway");
        var gatewayNode = ping.Attempted > 0
            ? ping.Succeeded > 0
                ? new ReplayNode(gatewayName, SymbolRegular.DesktopPulse24, ReplayTone.Healthy, T("可达", "Reachable"), Time(ping))
                : new ReplayNode(gatewayName, SymbolRegular.DesktopPulse24, ReplayTone.Warning, T("未响应", "No reply"))
            : gateway == false
                ? new ReplayNode(gatewayName, SymbolRegular.DesktopPulse24, ReplayTone.Warning, T("未配置", "Missing"))
                : Unknown(gatewayName, SymbolRegular.DesktopPulse24);
        var nodes = new[]
        {
            State("Wi-Fi", SymbolRegular.Wifi124, link, T("已关联", "Linked"), T("异常", "Issue")),
            State("IPv4", SymbolRegular.DesktopSignal24, ip, T("已获取", "Assigned"), T("无地址", "Missing")),
            gatewayNode,
            Targets("DNS", SymbolRegular.Search24, quality.Dns, 1),
            Targets("HTTPS", SymbolRegular.Globe24, quality.Https, Math.Min(2, quality.Https.Attempted))
        };
        ReplayFrame Result(string title, string advice, ReplayTone tone = ReplayTone.Info) => new(title, advice, tone, nodes);
        const ReplayTone danger = ReplayTone.Danger;
        return step.Kind switch
        {
            IncidentStepKind.Boundary => Result(T("观测中断", "Observation gap"),
                T("这段时间缺少记录，无法判断何时恢复。", "The exact time of recovery cannot be established."), ReplayTone.Warning),
            IncidentStepKind.LegacyRestored => Result(T("旧版记录了恢复", "Legacy recovery entry"),
                T("没有公网复测证据，无法确认恢复原因。", "No public probe evidence or confirmed cause."), ReplayTone.Warning),
            IncidentStepKind.WifiAssociated => Result(T("已关联 Wi-Fi，等待公网复测", "Wi-Fi associated, verification pending"),
                T("查看后续 HTTPS 结果，确认该网络能否上网。", "Check the next HTTPS results for internet access.")),
            IncidentStepKind.PublicVerified => Result(T("公网验证通过", "Internet verified"),
                gatewayNode.Tone == ReplayTone.Warning ? T("公网可达。网关可能限制了 Ping 响应。", "Internet reachable. The gateway may restrict ping.")
                : T("这次复测确认公网可用，单凭先后顺序无法确定恢复原因。", "Access was verified. The sequence alone does not identify a cause."), ReplayTone.Healthy),
            IncidentStepKind.Failure when link == false && ip != true => Result(T("Wi-Fi 链路异常", "Wi-Fi link issue"),
                T("检查无线设备、无线开关和接入点的关联状态。", "Check the adapter, radio and access point association."), danger),
            IncidentStepKind.Failure when ip == false => Result(T("未获取 IPv4 地址", "No IPv4 address"),
                T("核对网卡地址和 DHCP 租约，再检查网关。", "Inspect the adapter address and DHCP lease before checking the gateway."), danger),
            IncidentStepKind.Failure when nodes[3].Tone == danger => Result(T("DNS 探测全部失败", "All DNS probes failed"),
                T("用多目标诊断对比公网 IP 和域名，区分解析异常与上游中断。", "Compare public IP and hostname results in multi-target diagnostics."), danger),
            IncidentStepKind.Failure when nodes[4].Tone == danger => Result(T("公网 HTTPS 未达标", "HTTPS threshold missed"),
                T("检查是否需要网页认证，再对比多个公网目标与备用网络。", "Check for a sign-in page, then compare public targets and the backup network."), danger),
            IncidentStepKind.Failure => Result(T("检测到失联", "Outage recorded"),
                T("证据不足以定位故障层。查看相邻步骤和原始日志。", "Check nearby steps and raw logs for more evidence."), danger),
            IncidentStepKind.Inconclusive => Result(T("验证结果未知", "Inconclusive check"),
                T("等待下一次完整诊断。", "Wait for the next full check."), ReplayTone.Warning),
            IncidentStepKind.SwitchAttempt => Result(T("尝试切换网络", "Switch requested"),
                T("先确认 Wi-Fi 关联，再核对新出口的公网复测。", "Check association and internet verification on the new route.")),
            IncidentStepKind.ReconnectAttempt => Result(T("尝试重新连接", "Reconnect requested"),
                T("查看重连后的地址和公网结果。", "Check addressing and internet access after reconnection.")),
            IncidentStepKind.RoundStarted => Result(T("达到恢复阈值", "Recovery threshold reached"),
                T("查看后续动作及其验证结果。", "Review subsequent actions and verification results.")),
            _ => Result(step.Kind == IncidentStepKind.ActionStarted ? T("开始恢复操作", "Action started") : T("操作结果", "Action result"),
                T("以公网复测判断是否恢复。", "Use the public check to verify recovery."))
        };
    }
}
