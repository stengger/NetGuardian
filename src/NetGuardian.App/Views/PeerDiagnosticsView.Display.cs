using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using NetGuardian.App.Presentation;
using NetGuardian.Core.PeerDiagnostics;
using Frame = NetGuardian.Core.PeerDiagnostics.Frame;

namespace NetGuardian.App.Views;

public partial class PeerDiagnosticsView
{
    private string? _monitorStyle;

    internal void SetLanguage(bool english)
    {
        _english = english;
        ShowWriteOutcome();
        Traffic.SetLanguage(english);
        JournalLabels();
        ShortcutLabels();
        FollowLabels();
        BindInsights();
        McpTitle.Text = T("AI 诊断 · 本机 MCP", "AI diagnostics · Local MCP");
        McpCopy.Content = T("复制 MCP 配置", "Copy MCP config");
        McpRead.Content = T("允许读取双端数据、片段和匿名排行", "Read both endpoints, clips and anonymous rankings");
        McpControl.Content = T("允许启停独立采样和标记卡顿", "Allow local sampling controls and stutter marks");
        McpHint.Text = T(
            "仅本次运行有效。当前 Windows 用户的本机程序可读取最近一小时的逐秒记录和系统事件、片段、匿名基准（含手动串流观察）及最多 7 天的匿名流量排行。AI 客户端可能将其发给模型。AI 不能开启进程采集、配对或切网，只能停止自己发起的独立采样。",
            "For this session only. Local apps under your Windows account can read the past hour of samples and system events, saved clips, anonymous baselines including manual stream notes and up to 7 days of anonymous traffic rankings. AI clients may share these with a model. AI can stop only its own sampling. It cannot enable process capture, pair or switch networks.");
        ReviewHistory.Content = T("回看并补标 · 1 小时", "Review last hour");
        GoToClips.Content = T("本轮与已存片段", "Session & clips");
        GoToClips.ToolTip = T("本轮内存保留最近 30 分钟，已保存片段另列。", "Last 30 minutes in memory and separately saved clips.");
        GoToFollow.Content = T("跟随设置", "Auto-start");
        GoToPair.Content = T("配对另一台设备", "Pair a device");
        ReplayTraffic.Content = T("本秒排行", "Rank here");
        ReplayTraffic.ToolTip = T("暂停回放，查看选中这一秒的本机进程收发排行。",
            "Pause replay and show local process traffic for this second.");
        OtherEvent.ItemsSource = new[] { EventLabel(Marker.SessionLost), EventLabel(Marker.Hang), EventLabel(Marker.Crash) };
        OtherEvent.SelectedIndex = 0;
        Mark.Content = T("标记", "Mark");
        Mini.Content = T("置顶小窗", "Mini window");
        CaptureAnomalies.Content = T("自动保存异常", "Auto-save anomalies");
        CaptureAnomalies.ToolTip = T("仅在采样时保存本机和对端异常前后的数据。不会启动诊断或调整网络。",
            "Save samples around local or peer anomalies during monitoring. Does not start monitoring or change networks.");
        Live.Content = T("返回实时", "Back to live");
        Legend.Text = T("公网 A / B 分别探测阿里和腾讯 DNS。× 表示 Ping 未应答或失败，— 表示未知。探针路径可能与远控不同。", "A / B ping Alibaba and Tencent DNS. × means no reply or failure, — unknown. Remote control may use a different path.");
        ConnectionTip.Text = T(
            "零节点直连：选本机 IPv4 生成邀请 (NG1)，或粘贴对方邀请加入。自建协调节点：两端粘贴管理员生成的短效邀请 (NG2) 加入，换网后自动重新发现并重试直连。双方均须核对 6 位数字确认，仅交换诊断摘要。",
            "Zero-node: invite with a reachable IPv4 (NG1), or paste an NG1/NG2 invite. Self-hosted coordinator invites (NG2) rediscover after network changes. Compare 6 digits on both devices; summaries only.");
        Invite.Content = T("生成邀请", "Invite");
        Join.Content = T("加入", "Join");
        Copy.Content = T("复制邀请", "Copy invite");
        Accept.Content = T("数字一致", "Match");
        Reject.Content = T("拒绝", "Reject");
        Disconnect.Content = T("断开", "Disconnect");
        DirectDetailsExpander.Header = T("连接详情", "Connection details");
        Devices.Header = T("已信任设备", "Trusted devices");
        Reconnect.Content = T("重新连接", "Reconnect");
        Forget.Content = T("撤销信任", "Revoke");
        Rename.Content = Selected is { Host: false, UsesCoordinator: false }
            ? T("保存名称和地址", "Save name and address")
            : T("保存名称", "Save name");
        TrustHint.Text = T(
            "直连设备可按需修改接收方 IPv4；协调节点设备换网后自动重新发现，直连不可达时仅交换端到端加密摘要。断开后可撤销信任。",
            "Edit listener IPv4 for direct pairs. Coordinator pairs rediscover automatically and exchange E2EE summaries when direct fails. Disconnect to revoke.");
        HistoryTitle.Text = T("回放 · 本轮记录与已存片段（最多 7 天 / 100 MB）", "Replay · This session and saved clips (up to 7 days / 100 MB)");
        Rolling.Content = T("本轮内存 · 30 分钟", "In memory · Last 30 min");
        Open.Content = T("回放", "Replay");
        Export.Content = T("脱敏导出", "Export");
        Import.Content = T("导入对照", "Compare file");
        WitnessLabels();
        HistoryTip.Text = T("片段含标记前 20 秒和后 10 秒。自动片段最多 240 条，探测异常不代表实际卡顿。导入同一事件按标记对齐，导出含时间和性能指标。",
            "Clips cover 20 s before and 10 s after. Up to 240 auto clips. Anomalies do not confirm stutter. Compare matching events by mark. Exports include time and performance.");
        ProcessLabel.Text = T("观察应用（可选）", "App (optional)");
        Refresh.Content = T("刷新应用", "Refresh apps");
        var selection = Math.Max(0, Apps.SelectedIndex);
        Apps.ItemsSource = Apps.Items.Cast<Choice<AppInstance?>>().Where(c => c.Value != null)
            .Prepend(new(T("不跟踪应用", "No app"), null)).ToArray();
        Apps.SelectedIndex = selection;
        foreach (var (control, label) in new (FrameworkElement, string)[]
        {
            (OtherEvent, T("用户报告的现象", "Reported symptom")), (Seek, T("采样位置", "Sample")),
            (Addresses, T("本机可达地址", "Local IPv4")), (Input, T("粘贴直连邀请 (NG1) 或协调节点邀请 (NG2)", "Paste direct (NG1) or coordinator (NG2) invitation")),
            (Output, T("一次性邀请", "One-time invitation")), (Trusted, T("设备", "Device")),
            (Alias, T("设备名称", "Device name")), (Address, T("接收端地址", "Listener address")),
            (History, T("本机标记", "Local mark")), (Apps, T("观察应用", "App to watch"))
        })
        {
            AutomationProperties.SetName(control, label);
            if (control != Apps) control.ToolTip = label;
        }
        if (_devices != null && IsVisible) { Try(LoadAddresses); Try(LoadHistory); }
        Pause();
        Render();
    }

    private string FormatDirectFailure(Exception ex, DirectDiagnosticDetail? detail)
    {
        if (ex is FormatException) return T("邀请或地址格式无效。", "Invalid invitation or address.");
        if (ex is UnauthorizedAccessException) return T("设备信任或本机访问权限不可用。", "Device trust or access unavailable.");
        return detail?.FailureKind switch
        {
            "port_in_use" => T("本机直连端口 48736 已被占用，请关闭重复实例后重试。本机仍独立采样。",
                "Local direct port 48736 is already in use. Close duplicate instances and retry; local sampling continues."),
            "listen_failed" => T("无法监听本机直连端口 48736，请检查端口权限或占用情况。本机仍独立采样。",
                "Could not listen on local port 48736. Check port permissions or conflicts; local sampling continues."),
            "tcp_refused" => T("对端拒绝 TCP 48736 连接（对端可能尚未生成邀请/监听，或邀请中的地址已过期）。本机仍独立采样。",
                "TCP 48736 connection was refused (peer may not be listening or the invited IPv4 is stale). Local sampling continues."),
            "tcp_timeout" => T("连接对端 TCP 48736 超时（可能因邀请地址已失效、跨网段路由不可达或系统防火墙未放行当前网络配置文件）。本机仍独立采样。",
                "TCP 48736 timed out (possible stale invited IP, unreachable route, or firewall profile blocking inbound). Local sampling continues."),
            "tcp_unreachable" => T("无法路由到邀请中的 IPv4 地址，请核对两端是否在同一局域网或 VPN 网段。本机仍独立采样。",
                "No route to the invited IPv4. Verify both devices are on the same LAN or VPN subnet; local sampling continues."),
            "tls_failed" or "tls_timeout" => T("直连 TLS 握手或证书指纹校验失败，请重新生成最新邀请并核对完整邀请串。本机仍独立采样。",
                "Direct TLS handshake or certificate pin check failed. Generate a fresh invite and retry; local sampling continues."),
            "invite_expired" => T("一次性直连邀请已超过 5 分钟有效期，请重新生成邀请。本机仍独立采样。",
                "One-time direct invitation expired (5 min limit). Generate a new invite; local sampling continues."),
            "confirm_rejected" or "confirm_timeout" => T("双方未完成 6 位数字确认或已取消配对，未保存设备信任。本机仍独立采样。",
                "Six-digit confirmation was rejected or timed out; device trust was not saved. Local sampling continues."),
            "udp_bind_failed" => T("UDP 探针端口绑定失败，请检查端口占用或系统权限。本机仍独立采样。",
                "Failed to bind local UDP probe port. Check port conflicts or permissions; local sampling continues."),
            _ => T("未建立直连。请检查本机地址是否最新、双方确认和端口 48736 可达性。本机仍独立采样。",
                "Direct link failed. Check that local IPv4 is current, mutual confirmation, and port 48736 reachability. Local sampling continues.")
        };
    }

    private string FormatDirectDetails(PeerStatus status, bool connected)
    {
        var detail = connected ? status.DirectDetail : _lastDirectFailureDetail;
        var localIps = CurrentLocalIps();
        var addrSummary = localIps.Length == 0
            ? T("无可用 IPv4", "No active IPv4")
            : T($"可用 {localIps.Length} 个", $"{localIps.Length} active");
        var stageText = detail?.Stage switch
        {
            DirectStage.Listening => T("TCP 监听中（等待对端接入）", "Listening on TCP (awaiting peer)"),
            DirectStage.TcpConnecting => T("正在建立 TCP 直连", "Connecting TCP"),
            DirectStage.TlsHandshaking => T("TLS 握手与证书指纹校验中", "TLS handshake & pin verification"),
            DirectStage.Authenticating => T("设备身份校验中", "Authenticating device"),
            DirectStage.Confirming => T("等待双方核对 6 位数字", "Waiting for 6-digit confirmation"),
            DirectStage.Exchanging => T("已建立认证直连", "Authenticated direct link active"),
            DirectStage.UdpSilent => T("TCP 摘要通道正常，UDP 探针暂无回包", "TCP summaries active; no UDP probe replies yet"),
            DirectStage.Failed => T($"直连阶段失败（{detail.FailureKind ?? "unknown"}）", $"Direct stage failed ({detail.FailureKind ?? "unknown"})"),
            _ => T("等待候选或空闲", "Waiting for candidates / idle")
        };
        var udpText = detail?.Stage switch
        {
            DirectStage.Exchanging when detail.UdpEchoReceived => T("正常收发", "Replies OK"),
            DirectStage.Exchanging => T("等待首个回包", "Awaiting first reply"),
            DirectStage.UdpSilent => T("暂无回包（可能受 UDP 策略或 NAT 限制）", "No replies (possible UDP/NAT restriction)"),
            _ => T("未开始", "Not started")
        };
        var lines = new System.Collections.Generic.List<string>
        {
            T($"本机地址：{addrSummary}   ·   当前阶段：{stageText}", $"Local IPv4: {addrSummary}   ·   Stage: {stageText}"),
            T($"UDP 探针：{udpText}", $"UDP probe: {udpText}")
        };
        if (detail?.CandidateCount > 0)
            lines.Add(T($"对端直连候选：{detail.CandidateCount} 个（优先匹配同子网）", $"Peer direct candidates: {detail.CandidateCount} (same-subnet prioritized)"));
        if (detail?.SocketError is { } se)
            lines.Add(T($"底层错误码：{se}", $"Socket error: {se}"));
        return string.Join("\n", lines);
    }

    private string FormatCoordinatorFailure(CoordinatorFailureInfo info) => info.Kind switch
    {
        CoordinatorFailureKind.InvalidInvitation => T(
            "协调节点邀请格式无效（必须为 HTTPS 的 NG2 邀请）。",
            "Invalid coordinator invitation (must be an HTTPS NG2 invitation)."),
        CoordinatorFailureKind.Timeout => T(
            "连接协调节点超时（可能受跨境丢包、防火墙或代理延迟影响）。请稍后重试，或检查系统代理与节点线路；本机仍独立采样。",
            "Coordinator request timed out (possible packet loss, firewall or proxy delay). Retry later or check system proxy; local sampling continues."),
        CoordinatorFailureKind.TlsFailure => T(
            "协调节点 TLS 校验失败（证书指纹不匹配，或代理/安全软件拦截了 HTTPS）。请核对最新邀请与代理设置；本机仍独立采样。",
            "Coordinator TLS verification failed (certificate pin mismatch or HTTPS interception). Check the latest invite and proxy; local sampling continues."),
        CoordinatorFailureKind.ProxyError => T(
            "经系统代理连接协调节点失败。请检查系统代理是否正常运行及是否允许访问节点端口；本机仍独立采样。",
            "Failed to reach coordinator via system proxy. Check system proxy status and port access; local sampling continues."),
        CoordinatorFailureKind.NetworkUnreachable => T(
            "无法连接到协调节点，请检查节点 HTTPS 端口可达性、防火墙或系统代理。本机仍独立采样。",
            "Could not reach the coordinator. Check HTTPS port reachability, firewall or system proxy. Local sampling continues."),
        CoordinatorFailureKind.InviteExpired => T(
            "配对邀请已过期或不存在，请让管理员重新生成 NG2 邀请并在有效期内两端加入。本机仍独立采样。",
            "Pairing invitation expired or not found. Ask the admin for a new NG2 invite and join on both devices before expiry. Local sampling continues."),
        CoordinatorFailureKind.ClockSkew => T(
            "本机系统时间与协调节点偏差过大，请校准系统时间后重试。本机仍独立采样。",
            "System clock skew exceeds coordinator tolerance. Sync system time and retry. Local sampling continues."),
        CoordinatorFailureKind.DuplicateDevice => T(
            "本机已加入该邀请，请在另一台电脑粘贴同一邀请，或重新生成邀请。本机仍独立采样。",
            "This device already joined this invite. Paste the same invite on the other device or create a new one. Local sampling continues."),
        CoordinatorFailureKind.InviteConsumed => T(
            "该邀请已被其他设备使用，请让管理员重新生成新的 NG2 邀请。本机仍独立采样。",
            "This invitation was already used. Ask the admin for a new NG2 invite. Local sampling continues."),
        CoordinatorFailureKind.PairingRejected => T(
            "双方未完成 6 位数字确认或已拒绝配对，未保存设备信任。本机仍独立采样。",
            "Six-digit confirmation was rejected or incomplete; device trust was not saved. Local sampling continues."),
        CoordinatorFailureKind.TrustRevoked => T(
            "设备信任已被撤销或协调节点拒绝访问。",
            "Device trust was revoked or rejected by the coordinator."),
        CoordinatorFailureKind.LocalStorageError => T(
            "读写本机设备信任文件失败，请检查当前用户目录读写权限与安全软件拦截。本机仍独立采样。",
            "Failed to read or write the local device trust file. Check user permissions and security software. Local sampling continues."),
        CoordinatorFailureKind.RateLimited => T(
            "协调节点触发请求限流，请稍后再试。本机仍独立采样。",
            "Coordinator rate limit reached. Retry shortly; local sampling continues."),
        CoordinatorFailureKind.ResponseFormatError => T(
            "协调节点返回了无效的响应格式（可能被代理或认证页劫持）。请检查节点地址与代理设置；本机仍独立采样。",
            "Coordinator returned an invalid response format (possible proxy or captive portal interception). Check node address and proxy; local sampling continues."),
        CoordinatorFailureKind.PairingFailed when !string.IsNullOrWhiteSpace(info.ApiErrorCode) => T(
            $"协调节点配对未完成（{CoordinatorRedaction.Sanitize(info.ApiErrorCode)}），请核对邀请、双方确认与节点状态。本机仍独立采样。",
            $"Coordinator pairing failed ({CoordinatorRedaction.Sanitize(info.ApiErrorCode)}). Check invite, confirmation and node status. Local sampling continues."),
        CoordinatorFailureKind.PairingFailed => T(
            "协调节点配对未完成，请核对邀请有效期、双方确认与节点证书。本机仍独立采样。",
            "Coordinator pairing failed. Check invite expiry, mutual confirmation and node TLS. Local sampling continues."),
        _ => T(
            "协调节点连接中断。请检查节点 HTTPS 可达性与信任状态。本机仍独立采样。",
            "Coordinator connection ended. Check HTTPS reachability and trust status. Local sampling continues.")
    };

    private string TriggerLabel(CaptureTrigger trigger)
    {
        string Signals(Anomaly value) => string.Join(T("、", ", "), Enum.GetValues<Anomaly>()
            .Where(a => a != Anomaly.None && value.HasFlag(a)).Select(a => a switch
            {
                Anomaly.Gateway => T("网关", "Gateway"),
                Anomaly.Public => T("公网探测", "Public ping"),
                Anomaly.HighUpload => T("同条记录高上传", "High upload in same sample"),
                Anomaly.Cpu => "CPU",
                Anomaly.SamplingDelay => T("采样延迟", "Sampling delay"),
                Anomaly.Application => T("应用状态", "Application"),
                Anomaly.Rtt => "RTT",
                Anomaly.OutgoingLoss => T("发出探针缺包", "Outgoing probe loss"),
                Anomaly.IncomingLoss => T("接收探针缺包", "Incoming probe loss"),
                _ => ""
            }));
        return T("自动捕获", "Auto capture") +
            (trigger.Local != 0 ? T(" · 本机 ", " · Local ") + Signals(trigger.Local) : "") +
            (trigger.Peer != 0 ? T(" · 对端 ", " · Peer ") + Signals(trigger.Peer) : "") +
            (trigger.Link != 0 ? T(" · 直连 ", " · Direct ") + Signals(trigger.Link) : "");
    }

    private string EventLabel(Marker kind) => kind switch
    {
        Marker.Stutter => T("卡顿", "Stutter"),
        Marker.PeerStutter => T("对端快捷标记 · 卡顿", "Peer shortcut · Stutter"),
        Marker.AiStutter => T("AI 标记 · 卡顿", "AI mark · Stutter"),
        Marker.Hang => T("应用卡死", "App hang"),
        Marker.Crash => T("应用崩溃", "App crash"),
        Marker.SessionLost => T("会话掉线", "Session lost"),
        _ => T("滚动回放", "Recent samples")
    };

    private string Phase(PeerStatus status)
    {
        var node = status.CoordinatorHost;
        return status.Phase switch
        {
            PeerPhase.Listening when _session?.Invitation != null => T("等待加入 · 邀请 5 分钟内有效，请私下发送", "Waiting · Share privately within 5 min"),
            PeerPhase.Listening when node != null => T($"等待直连或摘要 · 协调节点 {node}", $"Waiting · Coordinator {node}"),
            PeerPhase.Listening => T("等待已信任设备连接", "Waiting for trusted device"),
            PeerPhase.Connecting when node != null => T($"正在连接协调节点 · {node}", $"Connecting coordinator · {node}"),
            PeerPhase.Connecting => T("正在验证对端", "Authenticating peer"),
            PeerPhase.Confirm when node != null => T($"协调节点 {node} · 请在两端核对相同的 6 位数字", $"Coordinator {node} · Verify the same 6 digits on both devices"),
            PeerPhase.Confirm => T("请在两端核对相同的 6 位数字", "Verify the same six digits on both devices"),
            PeerPhase.Waiting when node != null => T($"等待对端加入或确认 · {node}", $"Waiting for peer · {node}"),
            PeerPhase.Waiting => T("等待对端确认", "Waiting for confirmation"),
            PeerPhase.Connected when node != null && status.DirectDetail?.Stage == DirectStage.UdpSilent =>
                T($"已直连 · UDP 探针暂无回包（TLS 摘要正常 · 协调节点 {node} 仅辅助发现）",
                    $"Direct connected · No UDP probe replies (TLS summaries active; node {node} discovery only)"),
            PeerPhase.Connected when status.DirectDetail?.Stage == DirectStage.UdpSilent =>
                T("已直连 · UDP 探针暂无回包（TLS 摘要正常）", "Direct connected · No UDP probe replies (TLS summaries active)"),
            PeerPhase.Connected when node != null => T($"已直连 · 认证直连探针（协调节点 {node} 仅辅助发现）", $"Direct connected · Authenticated probe (node {node} discovery only)"),
            PeerPhase.Connected => T("已直连 · 认证直连探针与摘要交换中", "Direct connected · Authenticated summaries"),
            PeerPhase.SummaryOnly when status.Sync is { Health: PeerSyncHealth.SyncDelayed } =>
                T($"仅摘要 · 同步重试中（经 {node}，正自动重试直连）", $"Summary only · Sync retrying via {node} (retrying direct)"),
            PeerPhase.SummaryOnly => T($"仅摘要 · 直连不可达，经 {node} 交换端到端加密摘要（正自动重试直连）", $"Summary only · Direct unreachable; E2EE summaries via {node} (retrying direct)"),
            PeerPhase.Retrying when node != null && status.Sync is { Health: PeerSyncHealth.WaitingPeer } waitSync =>
                waitSync.LastSummaryReceivedUtc is { } lastUtc
                    ? T($"节点在线 · 等待对端更新摘要（上次收到于 {Math.Max(0, (int)Math.Floor((DateTimeOffset.UtcNow - lastUtc).TotalSeconds))} 秒前 · {node}）",
                        $"Node online · Waiting for peer update ({Math.Max(0, (int)Math.Floor((DateTimeOffset.UtcNow - lastUtc).TotalSeconds))}s ago · {node})")
                    : T($"节点在线 · 等待对端首次采样（{node}）", $"Node online · Waiting for peer's first sample ({node})"),
            PeerPhase.Retrying when node != null && status.Sync is { Health: PeerSyncHealth.SyncDelayed } delaySync =>
                T($"同步延迟 · {DelayReason(delaySync.LastFailureKind)}（{node}）",
                    $"Sync delayed · {DelayReason(delaySync.LastFailureKind)} ({node})"),
            PeerPhase.Retrying when node != null && status.Sync is { Health: PeerSyncHealth.LeaseExpired } =>
                T($"授权已过期 · 正在经 {node} 重新连接", $"Lease expired · Reconnecting via {node}"),
            PeerPhase.Retrying when node != null => T($"未知 · 连接中断，正经 {node} 重新发现并重试直连", $"Unknown · Reconnecting via {node}"),
            PeerPhase.Retrying => T("未知 · 连接中断，自动重试中", "Unknown · Disconnected, retrying"),
            _ => T("连接另一台设备", "Connect a device")
        };
    }

    private string DelayReason(CoordinatorFailureKind kind) => kind switch
    {
        CoordinatorFailureKind.RateLimited => T("触发限流，冷却中", "rate-limited, cooling down"),
        CoordinatorFailureKind.TlsFailure => T("TLS 校验异常，重试中", "TLS error, retrying"),
        CoordinatorFailureKind.ProxyError => T("代理连接异常，重试中", "proxy error, retrying"),
        CoordinatorFailureKind.ResponseFormatError => T("响应格式异常，重试中", "invalid response, retrying"),
        _ => T("正在重试", "retrying")
    };

    private void DescribeSampling()
    {
        var selected = Apps.SelectedItem as Choice<AppInstance?>;
        var label = IsSamplingActive ? _samplingLabel :
            FollowApp.IsChecked == true ? System.IO.Path.GetFileName(_targetPath) :
            selected?.Value is null ? null : selected.Label;
        AppIdentity.Text = label == null ? "" : T("本机应用 · ", "Local app · ") + label;
        AppIdentity.Visibility = Show(!string.IsNullOrEmpty(label));
        Apps.Visibility = Refresh.Visibility = ProcessLabel.Visibility = Show(Apps.IsEnabled);
        SamplingScope.Text = SamplingSummary(IsSamplingActive, _connection != null, ActiveStatus.Phase);
    }

    private string SamplingSummary(bool active, bool connected, PeerPhase phase)
    {
        var peer = !connected ? T("对端未连接", "No peer connected") : phase switch
        {
            PeerPhase.Connected => T("已直连", "Direct"),
            PeerPhase.SummaryOnly => T("仅摘要", "Summaries only"),
            _ => T("对端待确认", "Peer unconfirmed")
        };
        if (!active)
        {
            var selection = FollowApp.IsChecked == true
                ? T("更换应用前先关闭跟随。", "Turn off auto-start to change apps.")
                : Apps.SelectedItem is Choice<AppInstance?> { Value: not null }
                    ? T("将同时记录所选应用。", "Selected app included.")
                    : T("需要应用数据时，请在开始前刷新并选择。", "Refresh and select an app before starting to include it.");
            return T("网络与整机性能", "Network and system performance") + " · " + peer + " · " + selection +
                T("自动保存不会启动采样。进程流量需另开。",
                    " Auto-save does not start sampling. Start process capture separately while sampling.");
        }

        var app = _samplingApp.HasValue
            ? T("观察应用已锁定", "App locked")
            : T("未选应用，采样期间已锁定", "No app, selection locked");
        var traffic = Traffic.Running ? T("进程流量采集中", "Process capture active")
            : T("进程流量未在采集", "No process capture");
        var mark = MarkChannel?.Ready == true && EnableKey.IsChecked == true
            ? T("按钮仅标记本机，快捷键可请求对端标记。", "Buttons mark locally. The hotkey can request a peer mark.")
            : T("按钮仅标记本机。", "Buttons mark locally only.");
        return T("网络与整机性能", "Network and system performance") + $" · {app} · {traffic} · {peer}\n{mark}";
    }

    private void Render()
    {
        var active = _monitor != null;
        var connected = _connection != null;
        var status = ActiveStatus;
        RenderShortcut();
        Traffic.Refresh(active && !_closed ? _writer?.Session : null);
        var latest = _recorder.Latest;
        var ready = active && latest != null;
        var style = active || connected ? "SecondaryButtonStyle" : "PrimaryButtonStyle";
        if (_monitorStyle != style)
        {
            _monitorStyle = style;
            Monitor.SetResourceReference(StyleProperty, style);
        }
        Monitor.Content = active ? T("停止采样", "Stop sampling") : T("开始本机采样", "Start local sampling");
        GoToPair.Visibility = Show(!active || connected);
        GoToPair.Content = connected ? T("查看配对", "Pairing") : T("配对另一台设备", "Pair a device");
        Monitor.IsEnabled = active || !connected;
        Stutter.IsEnabled = OtherEvent.IsEnabled = Mark.IsEnabled = ready;
        Stutter.Visibility = OtherEvent.Visibility = Mark.Visibility = Mini.Visibility = Show(active);
        GoToClips.Visibility = ReviewHistory.Visibility = Show(!active);
        Stutter.Content = _clip == null ? T("刚才卡了 · 标记本机", "Stutter · Mark locally") : T("标记本机现在", "Mark live local time");
        Stutter.ToolTip = Mark.ToolTip = T("按当前时间在本机标记。联动请求请使用已授权的快捷键。",
            "Mark locally at the current time. Use the authorized hotkey to request a peer mark.");
        ReplayTraffic.Visibility = Show(_replayRows != null);
        PeakTraffic.Visibility = StreamHere.Visibility = Show(_replayRows != null);
        PeakTraffic.IsEnabled = Traffic.Peak != null;
        PeakTraffic.Content = Traffic.Peak is { } peak
            ? T($"查上传峰值秒  ·  {peak.Mbps:0.##} Mbps  ·  {peak.Second.ToLocalTime():HH:mm:ss}",
                $"Rank at upload peak  ·  {peak.Mbps:0.##} Mbps  ·  {peak.Second.ToLocalTime():HH:mm:ss}")
            : T("没有可定位的网卡计数窗口","No timed adapter window");
        Traffic.SetReplay(_replayRows?.ElementAtOrDefault((int)Seek.Value));
        UpdateMarkButtons();
        Mini.IsEnabled = active;
        RetryClips.Visibility = Show(_unsaved.Failed);
        RetryClips.Content = T("重试保存", "Retry save");
        SaveWarning.Text = _unsaved.Failed
            ? T("片段尚未写入，请检查目录权限和磁盘空间后重试。关闭程序会丢失待保存的片段。",
                "Clips not written. Check folder access and disk space, then retry. Pending clips will be lost on exit.")
            : _history?.CleanupPending == true
                ? T("旧片段暂时无法清理，请检查文件占用或目录权限。", "Cannot clean up older clips. Check file locks and folder access.")
                : "";
        SaveWarning.Visibility = Show(!string.IsNullOrEmpty(SaveWarning.Text));
        var pendingClips = _unsaved.Count + _recorder.Pending;
        Progress.Text = _unsaved.Failed ? T("写入失败 · 待保存 ", "Write failed · Pending ") + pendingClips :
            _unsaved.Count > 0 ? T("写入中 · 待保存 ", "Saving · Pending ") + pendingClips :
            _recorder.Pending > 0 ? T("采集中 · 待保存 ", "Capturing · Pending ") + _recorder.Pending :
            Owner == SamplingOwner.Application ? T("应用跟随采样中", "App sampling") :
            _mcpOwner != null ? T("AI 独立采样中", "AI sampling") :
            active ? T("采样中", "Sampling") : T("未采样", "Stopped");
        Apps.IsEnabled = Refresh.IsEnabled = !active && FollowApp.IsChecked != true;
        FollowDuration.IsEnabled = FollowApp.IsChecked != true;
        FollowApp.IsEnabled = FollowApp.IsChecked == true || !active && !connected;
        GoToFollow.Visibility = Show(!active || FollowApp.IsChecked == true);
        GoToFollow.IsEnabled = FollowApp.IsEnabled;
        DescribeSampling();
        Rolling.IsEnabled = latest != null;
        Setup.Visibility = Show(!connected);
        Pairing.Visibility = Show(connected);
        var hasDetails = connected || _lastDirectFailureDetail != null;
        DirectDetailsExpander.Visibility = Show(hasDetails);
        if (hasDetails) DirectDetailsText.Text = FormatDirectDetails(status, connected);
        Devices.Visibility = Show(!connected);
        ConnectionTip.Visibility = Show(!connected);
        Connection.Text = Phase(status);
        Output.Text = _session?.Invitation ?? "";
        Output.Visibility = Copy.Visibility = Show(Output.Text.Length > 0);
        var confirm = status.Phase == PeerPhase.Confirm;
        if (CheckCode.Text != status.Code) Accept.IsEnabled = Reject.IsEnabled = true;
        CheckCode.Text = status.Code ?? "";
        CheckCode.Visibility = Accept.Visibility = Reject.Visibility = Show(confirm);
        Live.Visibility = Playback.Visibility = Show(_clip != null);
        // 实时视图由同一份 ActiveStatus 派生唯一链路快照，确保主区、状态栏与置顶小窗在状态切换时完全一致，绝不混显旧 RTT。
        var liveLink = connected && status.Phase is PeerPhase.Connected or PeerPhase.SummaryOnly ? status.Link : null;
        var liveFrame = !active ? null : latest != null ? new Frame(latest.Local, liveLink) : null;
        var frame = _clip == null ? liveFrame : CurrentReplayFrame();
        var link = frame?.Direct;
        var peer = link?.Peer;
        Source.Text = _clip == null ? (connected ? Phase(status) : active ? LocalStatus(compact: true) : T("双端诊断", "Peer diagnostics"))
            : (_clip.Trigger is { } trigger ? TriggerLabel(trigger) :
                (_clip.Kind is Marker.Rolling or Marker.AiStutter or Marker.PeerStutter ? "" : T("用户标记 · ", "Reported · ")) + EventLabel(_clip.Kind)) +
              (_clip.Kind != Marker.Rolling && !_clip.Complete ? T(" · 片段不完整", " · Partial") : "") +
              (_compared ? T(" · 离线对照", " · Offline comparison") : "");
        var sourceBrush = _clip == null && connected
            ? status.Phase switch
            {
                PeerPhase.Connected => "StatusHealthyBrush",
                PeerPhase.SummaryOnly => "StatusWarningBrush",
                PeerPhase.Retrying when status.Sync is { Health: PeerSyncHealth.SyncDelayed or PeerSyncHealth.LeaseExpired } => "StatusWarningBrush",
                _ => "StatusInfoBrush"
            }
            : link?.EffectiveMode switch
            {
                LinkMode.Direct => "StatusHealthyBrush",
                LinkMode.SummaryOnly => "StatusWarningBrush",
                _ => "StatusInfoBrush"
            };
        Source.SetResourceReference(TextBlock.ForegroundProperty, sourceBrush);
        var liveStatus = _clip == null && connected ? status : null;
        Summary.Text = Finding(frame);
        if (active && _clip == null)
        {
            var unknown = T("当前证据不足以判断远控故障", "Remote-control cause undetermined");
            if (frame == null) Summary.Text = T("正在采样 · 等待首条读数", "Sampling · Awaiting first reading");
            else if (!connected && Summary.Text == unknown)
            {
                Summary.Text = T("采样中 · 卡顿时标记本机", "Sampling · Mark a stutter when it happens");
                Source.Text += " · " + unknown;
            }
        }
        Transport.Text = PathText(link, _compared, liveStatus);
        LocalTitle.Text = T("本机", "Local") + Clock(frame?.Local);
        // 旧摘要仅在租约有效且距上次收到不超过 30 秒时作历史参考展示，绝不进入实时故障判断或回放记录。
        Reading? stalePeer = null;
        if (_clip == null && connected && peer == null &&
            status.Sync is { LeaseValid: true, Health: PeerSyncHealth.WaitingPeer or PeerSyncHealth.SyncDelayed, LastSummaryReading: { } cachedPeer, LastSummaryReceivedUtc: { } cachedAt } &&
            (DateTimeOffset.UtcNow - cachedAt) <= TimeSpan.FromSeconds(30))
        {
            stalePeer = cachedPeer;
        }
        PeerTitle.Text = stalePeer != null
            ? T("对端", "Peer") + Clock(stalePeer) + T("  ·  已过期（仅供参考）", "  ·  Stale (reference)")
            : T("对端", "Peer") + Clock(peer);
        var entry = _clip == null ? (active ? _liveRow : null) : _replayRows?.ElementAtOrDefault((int)Seek.Value);
        if (_replayRows != null) Source.Text = T("本机历史 · 最近一小时", "Local history · Past hour");
        LocalCoverage.Text = _clip == null ? LocalStatus() : T("回放", "Replay") +
            (entry != null ? T($" · 本机记录 #{entry.Sequence}", $" · Saved sample #{entry.Sequence}") : "");
        PeerCoverage.Text = _clip == null ? PeerStatus(liveLink, status.Observation) :
            T("回放 · ", "Replay · ") + ObservationText(entry?.Observation);
        LocalText.Text = Metrics(frame?.Local) + ProbeText(entry);
        ShowWifi(entry);
        ShowPerformance(entry?.Performance);
        ShowProtocol(entry?.Protocol);
        PeerText.Text = Metrics(peer ?? stalePeer);
        if (_clip != null && frame != null)
        {
            var offset = (frame.Local.At - _clip.At).TotalSeconds;
            Position.Text = _replayRows == null ? $"{offset:+0;-0;0} s   ·   {Seek.Value + 1:0} / {_clip.Frames.Length}" :
                $"{frame.Local.At.ToLocalTime():HH:mm:ss.fff}   ·   {Seek.Value + 1:0} / {_clip.Frames.Length}";
        }
        if (_witness != null) RenderWitness();
        if (_mini != null)
        {
            _mini.Title = T("双端诊断 · 实时", "Peer diagnostics · Live");
            _mini.Mark.Content = T("刚才卡了 · 标记本机", "Stutter · Mark locally");
            _mini.Mark.IsEnabled = ready;
            _mini.Details.Text = active ? (liveFrame == null ? T("等待首条读数", "Awaiting first reading") : Finding(liveFrame)) +
                (connected ? "\n" + PathText(liveFrame?.Direct, liveStatus: status) : "") + "\n" +
                T("本机公网 ", "Local ") + Public(liveFrame?.Local) + "   ·   " + T("对端 ", "Peer ") + Public(liveFrame?.Direct?.Peer) +
                "\n" + LocalStatus(compact: true) + "\n" + PeerStatus(liveLink, status.Observation, compact: true) :
                LocalStatus(compact: true) + "\n" + PeerStatus(null, null, compact: true);
            if (pendingClips > 0) _mini.Details.Text += "\n" + Progress.Text;
            if (_unverifiedClips > 0) _mini.Details.Text += "\n" + WriteOutcome.Text;
        }
    }

    private string Finding(Frame? frame)
    {
        if (frame == null) return T("先在本机采样，也可直接配对", "Start locally or pair two devices");
        foreach (var (sample, side) in new[] { (frame.Local, T("本机", "Local")), (frame.Direct?.Peer, T("对端", "Peer")) })
        {
            var issue = sample switch
            {
                { App: AppState.Hung } => T("应用窗口未响应", "App window unresponsive"),
                { App: AppState.AbnormalExit } => T("应用异常退出，崩溃原因待核", "Nonzero exit · Cause unknown"),
                { App: AppState.Exited } => T("应用已退出", "App exited"),
                { Delay: >= 500 } => T("采样调度延迟较高", "Sampling delayed"),
                { PublicA: -1, PublicB: -1 } => T("两个公网探针均未应答或失败", "Both public probes unanswered or failed"),
                _ => null
            };
            if (issue != null) return side + " · " + issue;
        }
        if (frame.Direct?.EffectiveMode == LinkMode.SummaryOnly)
            return T("仅摘要 · 直连不可达，未测得直连链路质量", "Summary only · Direct unreachable; direct link unmeasured");
        return frame.Direct is { Outgoing.Missing: > 0 } or { Incoming.Missing: > 0 }
            ? T("直连探针存在缺包", "Direct probe gaps detected")
            : T("当前证据不足以判断远控故障", "Remote-control cause undetermined");
    }

    private static string Clock(Reading? reading) => reading == null ? "" : $"  ·  {reading.At.ToLocalTime():HH:mm:ss}";
    private static string Latency(int? ms) => ms switch { null => "—", < 0 => "×", _ => $"{ms} ms" };
    private static string Public(Reading? r) => $"{Latency(r?.PublicA)} / {Latency(r?.PublicB)}";
    private static string Count(Delivery? d) => d == null ? "—" : $"{d.Missing}/{d.Sent}";
    private string PathText(Link? link, bool compared = false, PeerStatus? liveStatus = null)
    {
        if (compared)
            return T("按标记相对时间对照 · 未校时，无法推断方向丢包", "Aligned by mark · Clocks unverified, loss unknown");
        if (link == null || link.EffectiveMode == LinkMode.Unknown)
        {
            return liveStatus?.Sync?.Health switch
            {
                PeerSyncHealth.WaitingPeer => T(
                    "状态：等待对端更新 · 协调节点在线，但暂未收到新鲜对端摘要（不参与当前故障判定，不触发自动恢复或切网）",
                    "Status: Waiting for peer · Coordinator online, no fresh peer summary (excluded from live findings; no recovery or network changes)"),
                PeerSyncHealth.SyncDelayed => T(
                    "状态：同步延迟 · 授权仍有效，正自动重试协调节点同步（不参与当前故障判定，不触发自动恢复或切网）",
                    "Status: Sync delayed · Lease active, retrying coordinator sync (excluded from live findings; no recovery or network changes)"),
                PeerSyncHealth.LeaseExpired => T(
                    "状态：授权已过期 · 协调节点暂不可达，已停止新直连并持续重连（不触发自动恢复或切网）",
                    "Status: Lease expired · Coordinator unreachable, direct paused while reconnecting (no recovery or network changes)"),
                _ => T("状态：未知 · 未建立直连或摘要通道，不触发自动恢复或切网", "Status: Unknown · No direct or summary link; no recovery or network changes")
            };
        }
        if (link.EffectiveMode == LinkMode.SummaryOnly)
            return T("状态：仅摘要 · 直连不可达，已通过协调节点交换端到端加密摘要（不以节点延迟代替直连 RTT / 缺包）",
                "Status: Summary only · Direct unreachable; E2EE summaries via coordinator (no direct RTT / gaps)");
        var udpSilentSuffix = liveStatus?.DirectDetail?.Stage == DirectStage.UdpSilent
            ? T("    ·  UDP 探针暂无回包", "    ·  No UDP probe replies")
            : "";
        return T("状态：已直连 · ", "Status: Direct · ") + $"UDP RTT  {Latency(link.Rtt)}    " + T("发出缺包 ", "Out gaps ") + Count(link.Outgoing) +
            "    " + T("收到缺包 ", "In gaps ") + Count(link.Incoming) +
            (link.ClockReliable ? "" : T("    ·  时钟不确定", "    ·  Clock uncertain")) + udpSilentSuffix;
    }

    private void ShowWifi(JournalEntry? row)
    {
        WifiPanel.Visibility = Show(row?.Frame.Local.Exit == ExitKind.Wireless);
        WifiText.Text = "";
        WifiPanel.Header = T("本机 Wi-Fi · 协商读数缺测", "Local Wi-Fi · Link readings unavailable");
        if (row?.Frame.Local.Exit != ExitKind.Wireless) return;
        if (row.Wifi is not { } sample || row.AnchorMs is not { } anchor)
        {
            WifiText.Text = T("未取得匹配本机出口的有效读数。旧记录、断连、网卡不同或无权限都可能缺测。",
                "No valid reading for the active adapter. Older records, disconnects, another adapter or denied access can leave gaps.");
            return;
        }
        var band = sample.Band switch
        {
            WirelessBand.Ghz24 => "2.4 GHz", WirelessBand.Ghz5 => "5 GHz", WirelessBand.Ghz6 => "6 GHz",
            WirelessBand.Ghz60 => "60 GHz", _ => "—"
        };
        var channel = sample.Channel?.ToString() ?? "—";
        var stamp = row.Frame.Local.At.AddMilliseconds(sample.ObservedMs - anchor).ToLocalTime();
        var age = sample.AgeMs(anchor) / 1000d;
        var state = age > 0 ? T($"缓存 {age:0.00} 秒", $"Cached {age:0.00} s") :
            sample.AccessPointChanged switch
            {
                true => T("接入点已变", "Access point changed"),
                false => T("接入点未变", "Same access point"),
                null => T("接入点变化未知", "Access point change unknown")
            };
        WifiPanel.Header = $"Wi-Fi · {band} · " + T($"信道 {channel}", $"Channel {channel}") + $" · {state}";
        static string Rate(double? rate) => rate?.ToString("0.##") ?? "—";
        WifiText.Text = T($"本机读取 {stamp:HH:mm:ss.fff}    协商接收 / 发送 {Rate(sample.ReceiveMbps)} / {Rate(sample.TransmitMbps)} Mbps",
            $"Local reading {stamp:HH:mm:ss.fff}    Negotiated receive / send {Rate(sample.ReceiveMbps)} / {Rate(sample.TransmitMbps)} Mbps") +
            "\n" + T("协商速率不能代表实际吞吐。约每 5 秒读取一次，缓存不重复计数。— 表示缺测。无线重试计数待核，未用于分析。",
                "Link rates do not measure throughput. Read about every 5 s. Cached readings count once. — means missing. Unverified retries are excluded.");
    }

    private string Metrics(Reading? r)
    {
        if (r == null) return T("暂无样本", "No samples");
        var exit = r.Exit switch
        {
            ExitKind.Wireless => "Wi-Fi", ExitKind.Ethernet => T("以太网", "Ethernet"),
            ExitKind.Tunnel => T("隧道", "Tunnel"), ExitKind.Other => T("其他", "Other"), _ => "—"
        };
        var app = r.App switch
        {
            AppState.Responsive => T("窗口响应", "Responsive"), AppState.Hung => T("无响应", "Hung"),
            AppState.Exited => T("已退出", "Exited"), AppState.AbnormalExit => T("异常退出", "Nonzero exit"), _ => T("窗口 —", "Window —")
        };
        static string Rate(long? bytes) => bytes is { } value
            ? $"{value * 8d / 1_000_000:F2} Mbps ({value / 1024d:F1} KiB/s)" : "—";
        var cpu = r.Cpu.HasValue ? $"{r.Cpu}%" : "—";
        var route = r.Route > 0 ? $" #{r.Route}" : "";
        var signal = r.Signal.HasValue ? $"  {r.Signal}%" : "";
        return $"{exit}{route}{signal}    " + T("网关 ", "GW ") + Latency(r.Gateway) +
            "\n" + T("公网 ", "Public ") + "A / B   " + Public(r) +
            $"\n↓ {Rate(r.Down)}   ↑ {Rate(r.Up)}" +
            "\n" + T("整机 CPU ", "System CPU ") + cpu + "    " + T("调度 ", "Lag ") + Latency(r.Delay) + "    " + app;
    }
}
