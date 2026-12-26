using NetGuardian.Core.Models;
using NetGuardian.Core.Monitoring;

namespace NetGuardian.Core.Logging;

public sealed partial class EventJournal
{
    private bool _observesIncidents;

    /// <summary>只订阅本进程持有控制权的引擎。界面导入心跳和历史时无需再次写日志。</summary>
    public void ObserveIncidents(MonitoringEngine engine, string actor)
    {
        lock (_syncRoot)
        {
            if (_observesIncidents) throw new InvalidOperationException("日志已绑定监控引擎。");
            _observesIncidents = true;
        }
        var session = Guid.NewGuid().ToString("N");
        var healthy = false;
        var observing = 0;
        void Write(IncidentStepKind kind, string? target, string? detail, ConnectivityReport? report, bool afterAction,
            WifiSwitchSummary? wifiSwitch = null)
        {
            lock (_syncRoot)
            {
                // 覆盖记录在健康事件去重之前写入；心跳导入不走这条实际探测路径。
                if (Volatile.Read(ref observing) != 0 && (report is not null || kind is IncidentStepKind.Boundary
                    or IncidentStepKind.SwitchAttempt or IncidentStepKind.ReconnectAttempt or IncidentStepKind.ActionStarted))
                {
                    var at = _time.GetLocalNow();
                    var state = kind == IncidentStepKind.Boundary ? ObservationState.Boundary
                        : kind == IncidentStepKind.PublicVerified ? ObservationState.Healthy
                        : kind == IncidentStepKind.Failure ? ObservationState.Offline : ObservationState.Unknown;
                    Append(new JournalRecord { Timestamp = at, Type = "observation",
                        Observation = new(Guid.NewGuid().ToString("N"), session, at, state,
                            engine.ObservationBudgetSecondsFor(state == ObservationState.Healthy)) });
                }
                if (kind == IncidentStepKind.PublicVerified && healthy) return;
                healthy = kind == IncidentStepKind.PublicVerified;
                var now = _time.GetLocalNow();
                var step = new IncidentStep(Guid.NewGuid().ToString("N"), now, kind, actor, session, target, detail,
                    report?.Probes, afterAction, engine.ObservationBudgetSeconds) { WifiSwitch = wifiSwitch };
                Append(new JournalRecord { Timestamp = now, Type = "incident", Incident = step });
            }
        }
        engine.IncidentObserved += (kind, target, detail, report, afterAction) =>
        {
            if (kind == IncidentStepKind.RoundStarted) RecordRecoveryStarted(engine.FailureStreak);
            Write(kind, target, detail, report, afterAction);
        };
        engine.RecoveryCompleted += (_, result) =>
        {
            if (result.ReportSuccess || result.ReportFailure)
                RecordRecoveryResult(result.ReportSuccess, result.Report.CurrentSsid);
            if (result.Outcome == RecoveryOutcome.Recovered) return;
            var detail = result.Outcome switch
            {
                RecoveryOutcome.Failed => result.Retry ? "备用续试未恢复公网" : "恢复轮次结束，公网尚未验证恢复",
                RecoveryOutcome.Suppressed => "本轮恢复受策略或运行环境限制",
                RecoveryOutcome.BudgetDenied => "恢复预算未放行",
                RecoveryOutcome.Cancelled => "本轮恢复已取消",
                RecoveryOutcome.TimedOut => "本轮恢复超时",
                RecoveryOutcome.NotExecuted => "本轮未执行恢复动作",
                _ => "本轮恢复结果无法确认"
            };
            Write(IncidentStepKind.ActionResult, null, detail, null, false);
        };
        engine.ProfileRecoveryResult += (_, e) =>
        {
            // 成功在相同接口的公网复测点已经入账，失败仍需记录命令拒绝、超时等结果。
            if (!e.Succeeded) Write(IncidentStepKind.ActionResult, e.Ssid, "连接或公网验证失败", null, false);
        };
        engine.EngineEvent += (_, e) =>
        {
            if (e.Kind == EngineEventKind.HighRiskActionCompleted)
                RecordHighRisk(e.Args[0]?.ToString() ?? "", e.Args[1] as bool?, e.Args[4] is null ? null : e.Args[2] as bool?);
            if (e.Kind == EngineEventKind.MonitorStarted)
            {
                lock (_syncRoot) { session = Guid.NewGuid().ToString("N"); healthy = false; Interlocked.Exchange(ref observing, 1); }
            }
            if (e.Kind == EngineEventKind.MonitorStopped && Volatile.Read(ref observing) == 0) return;
            string? Arg(int n) => e.Args.Count > n ? e.Args[n]?.ToString() : null;
            if (e.Kind == EngineEventKind.RecoveryWifiSwitchSummary && e.Args.ElementAtOrDefault(6) is WifiSwitchSummary summary)
            {
                Write(IncidentStepKind.ActionResult, null, summary.ToString(), null, false, summary);
                return;
            }
            (IncidentStepKind? Kind, string? Target, string? Detail) entry = e.Kind switch
            {
                EngineEventKind.MonitorStarted => (IncidentStepKind.Boundary, null, "监控开始"),
                EngineEventKind.MonitorStopped => (IncidentStepKind.Boundary, null, "监控停止"),
                EngineEventKind.RecoveryWifiSwitchSummary => (IncidentStepKind.ActionResult, null,
                    $"{Arg(0)}，配置 {Arg(1)} 条，候选 {Arg(2)} 条，跳过 {Arg(3)} 条，尝试 {Arg(4)} 次。{Arg(5)}"),
                EngineEventKind.RecoveryDnsFlushCompleted => (IncidentStepKind.ActionResult, "DNS", $"刷新 DNS，退出码 {Arg(1)}"),
                EngineEventKind.RecoveryPortalAuthCompleted => (IncidentStepKind.ActionResult, Arg(0), $"网页认证结果：{Arg(1)} · {Arg(2)}"),
                EngineEventKind.RecoveryPortalAuthPaused => (IncidentStepKind.ActionResult, Arg(0), $"已暂停自动认证：{Arg(1)}"),
                EngineEventKind.WifiAdapterEnabled => (IncidentStepKind.ActionResult, Arg(0), "已复核无线网卡启用状态"),
                EngineEventKind.WifiAdapterEnableFailed => (IncidentStepKind.ActionResult, Arg(0), $"启用无线网卡失败，{Arg(1)}"),
                EngineEventKind.RecoveryNoActionsEnabled => (IncidentStepKind.ActionResult, null,
                    string.IsNullOrWhiteSpace(Arg(0)) ? "本轮没有可执行动作" : $"本轮没有可执行动作：{Arg(0)}"),
                EngineEventKind.RecoverySuppressedByMaintenanceOrPause => (IncidentStepKind.ActionResult, null, $"处于维护窗口或暂停状态，已跳过自动恢复：{Arg(0)}"),
                EngineEventKind.RecoverySuppressedByHealthyEthernet => (IncidentStepKind.ActionResult, Arg(0), "有线互联网畅通，已抑制无线设备高风险重启"),
                EngineEventKind.PrimaryFailbackRollbackFailed => (IncidentStepKind.ActionResult, Arg(1), "主网与备用网均未确认联网，等待快速复查"),
                EngineEventKind.PrimaryFailbackSucceeded => (IncidentStepKind.ActionResult, Arg(0), "已成功回切至主 Wi-Fi"),
                EngineEventKind.PrimaryFailbackRolledBack => (IncidentStepKind.ActionResult, Arg(1), $"回切主 Wi-Fi“{Arg(0)}”未通过公网校验，已回滚备用网"),
                _ => ((IncidentStepKind?)null, null, null)
            };
            if (entry.Kind is { } kind) Write(kind, entry.Target, entry.Detail, null, false);
            if (e.Kind == EngineEventKind.MonitorStopped) Interlocked.Exchange(ref observing, 0);
        };
    }
}
