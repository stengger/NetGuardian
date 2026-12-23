using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using NetGuardian.Core.PeerDiagnostics;
using Frame = NetGuardian.Core.PeerDiagnostics.Frame;

namespace NetGuardian.App.Views;

public partial class PeerDiagnosticsView
{
    internal void SetLanguage(bool english)
    {
        _english = english;
        Stutter.Content = T("刚才卡了", "Stutter");
        OtherEvent.ItemsSource = new[] { EventLabel(Marker.SessionLost), EventLabel(Marker.Hang), EventLabel(Marker.Crash) };
        OtherEvent.SelectedIndex = 0;
        Mark.Content = T("标记", "Mark");
        Mini.Content = T("置顶小窗", "Mini window");
        Live.Content = T("返回实时", "Back to live");
        Legend.Text = T("公网 A / B 分别探测阿里和腾讯 DNS。× 表示 Ping 未响应，— 表示未知。探针路径可能与远控不同。", "A / B ping Alibaba and Tencent DNS. × means no reply, — unknown. Remote control may use a different path.");
        ConnectionTip.Text = T("选择对方可达的本机 IPv4 生成邀请，或粘贴对方邀请加入。双方核对数字后确认。直连使用 TCP / UDP 48736，自动开始采样，仅交换诊断摘要。", "Invite with a reachable local IPv4, or paste an invitation. Compare digits on both devices. Uses TCP / UDP 48736 and starts sampling. Only diagnostic summaries are shared.");
        Invite.Content = T("生成邀请", "Invite");
        Join.Content = T("加入", "Join");
        Copy.Content = T("复制邀请", "Copy invite");
        Accept.Content = T("数字一致", "Match");
        Reject.Content = T("拒绝", "Reject");
        Disconnect.Content = T("断开", "Disconnect");
        Devices.Header = T("已信任设备", "Trusted devices");
        Reconnect.Content = T("重新连接", "Reconnect");
        Forget.Content = T("撤销信任", "Revoke");
        Rename.Content = T("保存名称和地址", "Save name and address");
        TrustHint.Text = T("两端各选同一对设备重新连接。换网后可修改接收方 IPv4。断开后可撤销，重新配对需新邀请。", "Reconnect the same pair on both devices. Edit the listener IPv4 after network changes. Disconnect to revoke. Pair again with a new invitation.");
        HistoryTitle.Text = T("卡顿与事件回放", "Stutter and event playback");
        Rolling.Content = T("最近 30 分钟", "Last 30 min");
        Open.Content = T("回放", "Replay");
        Export.Content = T("脱敏导出", "Export");
        Import.Content = T("导入对照", "Compare file");
        HistoryTip.Text = T("标记保留前 20 秒和后 10 秒，最多 7 天 / 100 MB。选择本机记录后导入对方同一事件，按标记对齐。导出含时间和性能指标。", "Marks retain 20 s before and 10 s after, up to 7 days / 100 MB. Select a local mark and import its counterpart to align by mark. Exports include time and performance.");
        ProcessLabel.Text = T("可选 · 观察应用窗口", "Optional · app window");
        Refresh.Content = T("刷新应用", "Refresh apps");
        var selection = Math.Max(0, Apps.SelectedIndex);
        Apps.ItemsSource = Apps.Items.Cast<Choice<int?>>().Where(c => c.Value != null)
            .Prepend(new(T("不跟踪应用", "No app"), null)).ToArray();
        Apps.SelectedIndex = selection;
        foreach (var (control, label) in new (FrameworkElement, string)[]
        {
            (OtherEvent, T("用户报告的现象", "Reported symptom")), (Seek, T("采样位置", "Sample")),
            (Addresses, T("本机可达地址", "Local IPv4")), (Input, T("粘贴邀请", "Paste invitation")),
            (Output, T("一次性邀请", "One-time invitation")), (Trusted, T("设备", "Device")),
            (Alias, T("设备名称", "Device name")), (Address, T("接收端地址", "Listener address")),
            (History, T("本机标记", "Local mark")), (Apps, T("观察应用", "App to watch"))
        })
        {
            AutomationProperties.SetName(control, label);
            control.ToolTip = label;
        }
        Pause();
        Render();
    }

    private string EventLabel(Marker kind) => kind switch
    {
        Marker.Stutter => T("卡顿", "Stutter"),
        Marker.Hang => T("应用卡死", "App hang"),
        Marker.Crash => T("应用崩溃", "App crash"),
        Marker.SessionLost => T("会话掉线", "Session lost"),
        _ => T("滚动回放", "Recent samples")
    };

    private string Phase(PeerPhase phase) => phase switch
    {
        PeerPhase.Listening when _session?.Invitation != null => T("等待加入 · 邀请 5 分钟内有效，请私下发送", "Waiting · Share privately within 5 min"),
        PeerPhase.Listening => T("等待已信任设备连接", "Waiting for trusted device"),
        PeerPhase.Connecting => T("正在验证对端", "Authenticating peer"),
        PeerPhase.Confirm => T("请在两端核对相同的 6 位数字", "Verify the same six digits on both devices"),
        PeerPhase.Waiting => T("等待对端确认", "Waiting for confirmation"),
        PeerPhase.Connected => T("已认证直连 · 摘要交换中", "Authenticated · Exchanging summaries"),
        PeerPhase.Retrying => T("连接中断 · 自动重试中", "Disconnected · Retrying"),
        _ => T("连接另一台设备", "Connect a device")
    };

    private void Render()
    {
        var active = _monitor != null;
        var connected = _connection != null;
        var status = _session?.Status ?? new(PeerPhase.Idle);
        var latest = _recorder.Latest;
        var ready = active && latest != null;
        Monitor.Content = active ? T("停止诊断", "Stop") : T("独立监测", "Start locally");
        Monitor.IsEnabled = active || !connected;
        Stutter.IsEnabled = OtherEvent.IsEnabled = Mark.IsEnabled = ready;
        Mini.IsEnabled = active;
        Progress.Text = _unsaved.Count > 0 ? T("写入失败 · 待保存 ", "Write failed · Pending ") + _unsaved.Count :
            _recorder.Pending > 0 ? T("采集中 · 待保存 ", "Capturing · Pending ") + _recorder.Pending :
            active ? T("采样中", "Sampling") : T("未采样", "Stopped");
        Apps.IsEnabled = Refresh.IsEnabled = !active;
        Rolling.IsEnabled = latest != null;
        Setup.Visibility = Show(!connected);
        Pairing.Visibility = Show(connected);
        Devices.Visibility = Show(!connected);
        ConnectionTip.Visibility = Show(!connected);
        Connection.Text = Phase(status.Phase);
        Output.Text = _session?.Invitation ?? "";
        Output.Visibility = Copy.Visibility = Show(Output.Text.Length > 0);
        var confirm = status.Phase == PeerPhase.Confirm;
        if (CheckCode.Text != status.Code) Accept.IsEnabled = Reject.IsEnabled = true;
        CheckCode.Text = status.Code ?? "";
        CheckCode.Visibility = Accept.Visibility = Reject.Visibility = Show(confirm);
        Live.Visibility = Playback.Visibility = Show(_clip != null);
        Play.IsEnabled = Seek.IsEnabled = Seek.Maximum > 0;
        var frame = _clip == null ? (active ? latest : null) : _clip.Frames.ElementAtOrDefault((int)Seek.Value);
        var link = frame?.Direct;
        var peer = link?.Peer;
        Source.Text = _clip == null ? (connected ? Phase(status.Phase) : active ? T("独立监测", "Local monitoring") : T("双端诊断", "Peer diagnostics"))
            : (_clip.Kind == Marker.Rolling ? "" : T("用户标记 · ", "Reported · ")) + EventLabel(_clip.Kind) +
              (_clip.Kind != Marker.Rolling && !_clip.Complete ? T(" · 片段不完整", " · Partial") : "") +
              (_compared ? T(" · 离线对照", " · Offline comparison") : "");
        Summary.Text = Finding(frame);
        Transport.Text = PathText(link, _compared);
        LocalTitle.Text = T("本机", "Local") + Clock(frame?.Local);
        PeerTitle.Text = T("对端", "Peer") + Clock(peer);
        LocalText.Text = Metrics(frame?.Local);
        PeerText.Text = Metrics(peer);
        if (_clip != null && frame != null)
        {
            var offset = (frame.Local.At - _clip.At).TotalSeconds;
            Position.Text = $"{offset:+0;-0;0} s   ·   {Seek.Value + 1:0} / {_clip.Frames.Length}";
        }
        if (_mini != null)
        {
            _mini.Title = T("双端诊断 · 实时", "Peer diagnostics · Live");
            _mini.Mark.Content = Stutter.Content;
            _mini.Mark.IsEnabled = ready;
            _mini.Details.Text = active ? Finding(latest) + "\n" + PathText(latest?.Direct) + "\n" +
                T("本机公网 ", "Local ") + Public(latest?.Local) + "   ·   " + T("对端 ", "Peer ") + Public(latest?.Direct?.Peer) +
                "\n" + Progress.Text : T("已停止诊断", "Stopped");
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
                { PublicA: -1, PublicB: -1 } => T("两个公网探针均未响应", "Both public probes unanswered"),
                _ => null
            };
            if (issue != null) return side + " · " + issue;
        }
        return frame.Direct is { Outgoing.Missing: > 0 } or { Incoming.Missing: > 0 }
            ? T("直连探针存在缺包", "Direct probe gaps detected")
            : T("当前证据不足以判断远控故障", "Remote-control cause undetermined");
    }

    private static string Clock(Reading? reading) => reading == null ? "" : $"  ·  {reading.At.ToLocalTime():HH:mm:ss}";
    private static string Latency(int? ms) => ms switch { null => "—", < 0 => "×", _ => $"{ms} ms" };
    private static string Public(Reading? r) => $"{Latency(r?.PublicA)} / {Latency(r?.PublicB)}";
    private static string Count(Delivery? d) => d == null ? "—" : $"{d.Missing}/{d.Sent}";
    private string PathText(Link? link, bool compared = false)
    {
        if (compared)
            return T("按标记相对时间对照 · 未校时，无法推断方向丢包", "Aligned by mark · Clocks unverified, loss unknown");
        if (link == null) return T("直连未知 · 无需服务器，不触发恢复或切网", "Direct link unknown · No server, recovery or network changes");
        return $"UDP RTT  {Latency(link.Rtt)}    " + T("发出缺包 ", "Out gaps ") + Count(link.Outgoing) +
            "    " + T("收到缺包 ", "In gaps ") + Count(link.Incoming) +
            (link.ClockReliable ? "" : T("    ·  时钟不确定", "    ·  Clock uncertain"));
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
            AppState.Exited => T("已退出", "Exited"), AppState.AbnormalExit => T("异常退出", "Nonzero exit"), _ => "—"
        };
        static string Rate(long? v) => v.HasValue ? $"{v.Value / 1024d:F1}" : "—";
        var route = r.Route > 0 ? $" #{r.Route}" : "";
        var signal = r.Signal.HasValue ? $"  {r.Signal}%" : "";
        return $"{exit}{route}{signal}    " + T("网关 ", "GW ") + Latency(r.Gateway) +
            "\n" + T("公网 ", "Public ") + "A / B   " + Public(r) +
            $"\n↓ {Rate(r.Down)}   ↑ {Rate(r.Up)} KiB/s" +
            $"\nCPU {r.Cpu?.ToString() ?? "—"}%    " + T("调度 ", "Lag ") + Latency(r.Delay) + "    " + app;
    }
}
