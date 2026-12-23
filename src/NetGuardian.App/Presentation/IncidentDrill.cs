using System;
using System.Collections.Generic;
using NetGuardian.Core.Models;

namespace NetGuardian.App.Presentation;

internal enum DrillScenario { Dns, Upstream, Transient, DualOutage }
internal enum DrillAction { Switch, Flush, Wait }

// 纯内存脚本，不持有监控引擎、配置或日志写入器。时间只用于显示相对进度。
internal static class IncidentDrill
{
    internal static IReadOnlyList<IncidentStep> Build(DrillScenario scenario, DrillAction action)
    {
        var steps = new List<IncidentStep>();
        var network = "Lab-A";
        void Add(int seconds, IncidentStepKind kind, string detail, IReadOnlyList<ConnectivityProbe>? probes = null) =>
            steps.Add(new($"demo-{seconds}", DateTimeOffset.UnixEpoch.AddSeconds(seconds), kind,
                "演练", "demo", network, detail, probes));
        void Test(int seconds, bool online)
        {
            var dns = online || network == "Lab-B" || scenario != DrillScenario.Dns;
            var ping = scenario != DrillScenario.Transient;
            var probes = new List<ConnectivityProbe>
            {
                new("Wi-Fi connection", true), new("IPv4", true), new("Default gateway", true),
                new("Gateway ping", ping, ping ? 3 : null), new("DNS a", dns, dns ? 12 : null),
                new("DNS b", dns, dns ? 16 : null)
            };
            if (dns)
            {
                probes.Add(new("HTTPS a", online, online ? 44 : null));
                probes.Add(new("HTTPS b", online, online ? 56 : null));
                probes.Add(new("HTTPS c", scenario != DrillScenario.DualOutage, 68));
            }
            Add(seconds, online ? IncidentStepKind.PublicVerified : IncidentStepKind.Failure, "", probes);
        }
        Test(0, false);
        switch (action)
        {
            case DrillAction.Switch:
                network = "Lab-B";
                Add(2, IncidentStepKind.SwitchAttempt, "尝试切换 Wi-Fi");
                Add(6, IncidentStepKind.WifiAssociated, "已关联");
                Test(9, scenario != DrillScenario.DualOutage);
                break;
            case DrillAction.Flush:
                Add(2, IncidentStepKind.ActionStarted, "尝试刷新 DNS 缓存");
                Add(3, IncidentStepKind.ActionResult, "缓存已刷新");
                Test(5, scenario == DrillScenario.Dns);
                break;
            case DrillAction.Wait:
                Test(10, false);
                Test(20, scenario == DrillScenario.Transient);
                break;
        }
        return steps;
    }
}
