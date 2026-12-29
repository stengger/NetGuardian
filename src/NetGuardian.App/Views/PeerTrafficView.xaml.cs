using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using NetGuardian.App.Presentation;
using NetGuardian.Core.PeerDiagnostics;

namespace NetGuardian.App.Views;

public partial class PeerTrafficView : UserControl
{
    private static readonly int[] Minutes = [1,5,15,30,60];
    private readonly SemaphoreSlim _reader = new(1,1);
    private TrafficJournal? _details;
    private TrafficMinuteStore? _history;
    private TrafficRun? _run;
    private Guid? _session;
    private (Guid Session, DateTimeOffset At)? _replay;
    private const int ReplaySecond = 4, PeakSecond = 5;
    internal TrafficPeak? Peak { get; private set; }
    internal void SetPeak(TrafficPeak? value)
    {
        Peak = value;
        if (Range.SelectedIndex == PeakSecond) SelectRange();
    }
    private CancellationTokenSource? _stop;
    private Task _drain = Task.CompletedTask;
    private int _generation;
    private bool _english, _binding, _closed;
    private LiveTraffic? _shown;
    private string T(string chinese, string english) => _english ? english : chinese;
    private static Visibility VisibleWhen(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
    internal Func<TrafficJournal,TrafficMinuteStore,TrafficRun> Create { get; set; } = (d,m) => new(d,m);
    internal bool Running => _stop != null && _run?.State == TrafficState.Recording;
    private bool Active => IsVisible && Section.IsExpanded && !_closed;

    public PeerTrafficView()
    {
        InitializeComponent();
        Section.Expanded += (_,e) => { if (e.OriginalSource == Section) { SelectRange(); Refresh(_session); } };
        Section.Collapsed += (_,e) => { if (e.OriginalSource == Section) { InvalidateRows(); Refresh(_session); } };
        IsVisibleChanged += (_,_) => { if (Active) SelectRange(); else InvalidateRows(); };
        Range.SelectionChanged += (_,_) => { if (!_binding) SelectRange(); };
        Order.SelectionChanged += (_,_) => { if (!_binding) SelectRange(); };
        From.TextChanged += (_,_) => CustomChanged();
        Until.TextChanged += (_,_) => CustomChanged();
    }

    internal void Bind(TrafficJournal details, TrafficMinuteStore history)
    {
        _stop?.Cancel();
        _details = details;
        _history = history;
        if (_stop == null) _run = null;
        InvalidateRows();
        Refresh(null);
    }

    internal void SetLanguage(bool english)
    {
        _english = english;
        _binding = true;
        void Choices(ComboBox box, string label, string[] values, int fallback)
        {
            int last = box.SelectedIndex;
            box.ItemsSource = values;
            box.SelectedIndex = last >= 0 ? last : fallback;
            AutomationProperties.SetName(box,label);
        }
        Choices(Duration,T("进程采集时限","Capture duration"),
            Minutes.Select(n => T($"{n} 分钟",$"{n} min")).ToArray(),1);
        Choices(Range,T("排行时段","Ranking period"),
            [T("实时","Live"),T("最近一小时","Last hour"),T("今天","Today"),T("自选时段","Custom range"),
                T("回放所在秒","Replay second"),T("上传峰值秒","Upload peak")],0);
        Choices(Order,T("排行顺序","Sort by"),[T("发送量优先","Most sent"),T("接收量优先","Most received")],0);
        _binding = false;
        Privacy.Text = T("手动开启后统计所有进程，短暂使用地址、端口与本机连接表区分路径和代理迹象。不保存端点或载荷。名称仅本机实时可见，历史和 AI 使用匿名编号。",
            "Measures all processes. Addresses, ports and local connections are used briefly to classify paths and proxy activity. No endpoints or payloads are saved. Names are live and local only. History and AI use anonymous IDs.");
        Scope.Text = T("Windows TCP / UDP 收发包含回环和可能的代理转发，不能等同于出口网卡或远控流量。明细保留 1 小时，分钟合计最多 7 天、16 MiB。各次采集的编号独立。",
            "Windows TCP / UDP includes loopback and possible proxy forwarding. These counts differ from adapter and stream traffic. Details last 1 h, minute totals up to 7 days or 16 MiB. IDs reset per capture.");
        RefreshButton.Content = T("查询","Refresh");
        WrapDetails.Content = T("展开分类","Wrap details");
        FromLabel.Text = T("起点 · 本地时间","From · Local time");
        UntilLabel.Text = T("终点 · 不含此刻","Until · Exclusive");
        AutomationProperties.SetName(From,FromLabel.Text);
        AutomationProperties.SetName(Until,UntilLabel.Text);
        Sent.Text = T("发送","Sent");
        Received.Text = T("接收","Received");
        SelectRange();
        Refresh(_session);
    }

    internal void SetReplay(JournalEntry? row)
    {
        (Guid Session, DateTimeOffset At)? point = row == null ? null :
            (row.Session, DateTimeOffset.FromUnixTimeSeconds(row.Frame.Local.At.ToUnixTimeSeconds()));
        if (point == _replay) return;
        _replay = point;
        if (Range.SelectedIndex != ReplaySecond || _closed) return;
        InvalidateRows();
        Coverage.Text = ReplayHint();
    }

    private string ReplayHint() => _replay is { } point
        ? T($"回放位置已变。点查询查看 {point.At.ToLocalTime():HH:mm:ss} 的排行。",
            $"Replay moved. Refresh to see traffic at {point.At.ToLocalTime():HH:mm:ss}.")
        : T("请先回放最近一小时的本机记录。","Start a local history replay from the last hour first.");

    internal void ShowReplay(JournalEntry row,bool peak = false)
    {
        if (_closed) return;
        SetReplay(row);
        bool expanded = Section.IsExpanded;
        if (!expanded) Section.IsExpanded = true;
        int choice = peak ? PeakSecond : ReplaySecond;
        if (Range.SelectedIndex != choice) Range.SelectedIndex = choice;
        else if (expanded) SelectRange();
    }

    internal void CheckSession(Guid? session)
    {
        if (_session != session) Refresh(session);
    }

    internal void Refresh(Guid? session)
    {
        if (_session != session) _stop?.Cancel();
        _session = session;
        if (_closed) return;
        bool active = _stop != null;
        var run = _run;
        var stopping = _stop?.IsCancellationRequested == true || active && run?.State is not
            (TrafficState.Starting or TrafficState.Recording);
        Duration.IsEnabled = !active;
        Toggle.Content = active ? T("停止采集","Stop capture") : T("开始进程采集","Start capture");
        Toggle.IsEnabled = !stopping && (active || _session != null && _details != null && _history != null) &&
            run?.State != TrafficState.NotReleased;
        string hint = run?.State switch
        {
            TrafficState.NotReleased => T("未能确认跟踪已关闭，暂停新采集","Trace cleanup unconfirmed. New capture blocked."),
            _ when stopping => T("正在停止并核对写入…","Stopping and verifying…"),
            TrafficState.Lost => T("事件缺失，本次统计不可用","Events lost. Capture unavailable."),
            TrafficState.ClockChanged => T("系统时间改变，本次统计不可用","Clock changed. Capture unavailable."),
            TrafficState.Interrupted => T("采集中断，本次统计不可用","Capture interrupted. Results unavailable."),
            TrafficState.Denied => T("Windows 权限不足，未能采集","Access denied by Windows"),
            TrafficState.Unavailable => T("跟踪不可用，未能采集","Tracing unavailable"),
            TrafficState.Starting => T("正在启动…","Starting…"),
            TrafficState.Recording => T($"采集中 · 剩余 {TimeSpan.FromSeconds(run.Remaining):mm\\:ss}",
                $"Capturing · {TimeSpan.FromSeconds(run.Remaining):mm\\:ss} left"),
            TrafficState.Expired => T("已到时","Time limit reached"),
            TrafficState.Stopped => T("已停止","Stopped"),
            _ => session == null ? T("先开始诊断或配对","Start diagnostics or pair first") :
                T("尚未开启，之前的进程流量无法补采","Off. Earlier traffic cannot be recovered.")
        };
        Section.Header = T("进程流量与排行","Process traffic and rankings") + (!Section.IsExpanded &&
            (active || run?.State == TrafficState.NotReleased) ? "  ·  " + hint : "");
        if (run != null)
        {
            if (run.State is TrafficState.Recording or TrafficState.Expired or TrafficState.Stopped)
                hint += T($" · 已写入 {run.Saved} 秒",$" · {run.Saved}s saved");
            if (run.InvalidationFailed)
                hint += T(" · 失效标记未保存，重启后请勿采用本次记录"," · Exclusion not saved. Disregard this capture after restart.");
            else if (run.SaveFailed) hint += T(" · 部分写入失败"," · Some writes failed");
        }
        Status.Text = hint;
        if (Active && Range.SelectedIndex == 0) ShowLive();
    }

    private async void ToggleClick(object sender, RoutedEventArgs e)
    {
        if (_closed || !Toggle.IsEnabled) return;
        if (_stop != null)
        {
            _stop.Cancel();
            Refresh(_session);
            return;
        }
        if (_session is not Guid id || _details == null || _history == null ||
            Duration.SelectedIndex is < 0 || Duration.SelectedIndex >= Minutes.Length) return;
        using var stop = new CancellationTokenSource();
        int seconds = Minutes[Duration.SelectedIndex] * 60;
        var next = Create(_details,_history);
        _run = next;
        _stop = stop;
        Range.SelectedIndex = 0;
        InvalidateRows();
        Refresh(id);
        _drain = Task.Run(() => next.RunAsync(id,seconds,stop.Token));
        try { await _drain; }
        finally
        {
            _stop = null;
            if (!_closed) { Refresh(_session); SelectRange(); }
        }
    }

    internal Task CloseAsync()
    {
        _closed = true;
        InvalidateRows();
        _stop?.Cancel();
        return _drain;
    }

    private void InvalidateRows()
    {
        ++_generation;
        _shown = null;
        Head.Visibility = Visibility.Collapsed;
        Rows.ItemsSource = null;
        Adapter.Text = Limits.Text = Coverage.Text = "";
        RefreshButton.IsEnabled = !_closed;
    }

    private void CustomChanged()
    {
        if (_binding || Range.SelectedIndex != 3) return;
        InvalidateRows();
        Coverage.Text = T("输入本地时间后点查询，格式 yyyy-MM-dd HH:mm:ss。","Enter local times as yyyy-MM-dd HH:mm:ss, then refresh.");
    }

    private void SelectRange()
    {
        InvalidateRows();
        Custom.Visibility = VisibleWhen(Range.SelectedIndex == 3);
        RefreshButton.Visibility = VisibleWhen(Range.SelectedIndex > 0);
        if (!Active) return;
        if (Range.SelectedIndex == 0) { ShowLive(); return; }
        if (Range.SelectedIndex == 3 && string.IsNullOrWhiteSpace(From.Text))
        {
            var now = DateTimeOffset.Now;
            From.Text = now.AddMinutes(-5).ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture);
            Until.Text = now.ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture);
        }
        _ = QueryAsync();
    }

    private void Reload(object sender,RoutedEventArgs e) => _ = QueryAsync();

    private async Task QueryAsync()
    {
        InvalidateRows();
        if (!Active || Range.SelectedIndex < 1 || _details == null || _history == null) return;
        var details = _details;
        var history = _history;
        var until = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var from = until.AddHours(-1);
        Guid? replaySession = null;
        if (Range.SelectedIndex == ReplaySecond)
        {
            if (_replay is not { } point) { Coverage.Text = ReplayHint(); return; }
            replaySession = point.Session;
            from = point.At;
            until = from.AddSeconds(1);
        }
        if (Range.SelectedIndex == PeakSecond)
        {
            if (Peak is not { } peak) { Coverage.Text = ReplayHint(); return; }
            replaySession = peak.Session;
            from = peak.Second;
            until = from.AddSeconds(1);
        }
        if (Range.SelectedIndex == 2) from = new DateTimeOffset(until.LocalDateTime.Date).ToUniversalTime();
        if (Range.SelectedIndex == 3 && (!PeerDiagnosticsView.ParseLocal(From.Text,out from) ||
            !PeerDiagnosticsView.ParseLocal(Until.Text,out until) || from < DateTimeOffset.UtcNow.AddDays(-7) ||
            until > DateTimeOffset.UtcNow || from >= until))
        {
            Coverage.Text = T("请输入近 7 天内的有效时段，格式 yyyy-MM-dd HH:mm:ss。结束时间应晚于起点。",
                "Use yyyy-MM-dd HH:mm:ss within the last 7 days. End must be after start.");
            return;
        }
        if (until <= from)
        {
            Coverage.Text = T("此时段尚无完整秒。","No complete second yet.");
            return;
        }
        int generation = _generation;
        RefreshButton.IsEnabled = false;
        Coverage.Text = T("正在读取已保存的匿名统计…","Reading anonymous history…");
        await _reader.WaitAsync();
        try
        {
            if (generation != _generation) return;
            var result = await Task.Run(() =>
            {
                // 分钟汇总跨会话，不能用来填补回放选中秒的空白。
                var seconds = details.Read(replaySession);
                var minutes = replaySession == null ? history.Read() : new TrafficHistory([],false);
                var first = minutes.Minutes.Select(m => (DateTimeOffset?)m.First)
                    .Concat(seconds.Rows.Select(s => (DateTimeOffset?)s.At)).Min();
                return (Rank: seconds.Rank(minutes.Minutes,from,until), First:first,
                    Limited: seconds.Limited || minutes.Limited || seconds.Damaged || seconds.Lost);
            });
            if (generation != _generation) return;
            var rank = result.Rank;
            var covered = $"{rank.CoveredSeconds} / {(long)(until - from).TotalSeconds}";
            Coverage.Text = T($"实测 {covered} 秒", $"Measured {covered} s") + (rank.CoveredSeconds == 0
                ? T(" · 无记录，不能按零流量计算"," · No readings. Traffic unknown.")
                : T($" · {from.ToLocalTime():MM-dd HH:mm:ss} 至 {until.ToLocalTime():MM-dd HH:mm:ss}",
                    $" · {from.ToLocalTime():MM-dd HH:mm:ss} to {until.ToLocalTime():MM-dd HH:mm:ss}"));
            if (replaySession.HasValue && rank.CoveredSeconds == 0)
                Coverage.Text += T($" · 回放 {from.ToLocalTime():HH:mm:ss}",$" · Replay {from.ToLocalTime():HH:mm:ss}");
            if (Range.SelectedIndex == PeakSecond && Peak is { } peak)
                Coverage.Text += T($"\n网卡峰值 {peak.Mbps:0.##} Mbps · {peak.From.ToLocalTime():HH:mm:ss.fff}–{peak.Until.ToLocalTime():HH:mm:ss.fff}，与所查整秒重叠 {peak.OverlapMs:0.##} ms。",
                    $"\nAdapter peak {peak.Mbps:0.##} Mbps · {peak.From.ToLocalTime():HH:mm:ss.fff}–{peak.Until.ToLocalTime():HH:mm:ss.fff}, {peak.OverlapMs:0.##} ms overlap with this second.");
            if (result.First is { } first)
                Limits.Text = T($"最早可查 {first.ToLocalTime():MM-dd HH:mm:ss}。每行按采集编号和应用编号区分。",
                    $"Available from {first.ToLocalTime():MM-dd HH:mm:ss}. Rows use capture and app IDs.");
            if (rank.BoundaryExcluded)
                Limits.Text += T(" 边界分钟缺少明细，仅计可核实的秒。"," Partial minutes include verified seconds only.");
            if (result.Limited)
                Limits.Text += T(" 部分记录受限或失效。"," Some data is unavailable.");
            ShowRows(rank,null);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
            ArgumentException or System.Security.SecurityException or OverflowException)
        {
            if (generation == _generation)
                Coverage.Text = T("无法核对本机记录，请检查存储权限或稍后重试。","History unavailable. Check permissions or retry.");
        }
        finally
        {
            if (generation == _generation) RefreshButton.IsEnabled = true;
            _reader.Release();
        }
    }

    private void ShowLive()
    {
        if (!Running || _run?.Live is not { } live)
        {
            if (_shown != null) InvalidateRows();
            Coverage.Text = Running ? T("等待首个完整秒，记录约延迟 3 秒。","Waiting for a full second. About 3 s delay.") :
                T("实时排行仅在采集期间显示。可切换时段查看已保存的数据。","Live rankings appear during capture. Change period to view saved data.");
            return;
        }
        // 结算完整秒后还需等待三秒。再漏掉两轮刷新时，旧行不能继续充当实时排行。
        var age = (_run.Clock() - live.Latest.At.AddSeconds(1)).TotalSeconds;
        if (age is < 0 or >= 6)
        {
            if (_shown != null) InvalidateRows();
            Coverage.Text = T("实时读数已过期，等待新的完整秒。","Live readings are stale. Waiting for a new full second.");
            return;
        }
        if (_shown == live) return;
        _shown = live;
        var row = live.Latest;
        Coverage.Text = T($"最近完整秒 · {row.At.ToLocalTime():HH:mm:ss}，约延迟 3 秒",
            $"Last full second · {row.At.ToLocalTime():HH:mm:ss}, about 3 s delay");
        Limits.Text = T("按本次采集内的进程实例区分。无法确认的收发单列为未归属。",
            "Separate process instances. Unverified activity is unattributed.");
        ShowRows(new TrafficSnapshot([row],false,false,false).Rank([],row.At,row.At.AddSeconds(1)),live.Names);
    }

    private sealed record Entry(string Label,string Up,string Down,string ExactUp,string ExactDown,string Summary,string? Details);

    private void ShowRows(TrafficRanking rank,IReadOnlyDictionary<int,string>? names)
    {
        var list = Order.SelectedIndex == 1 ? rank.Download : rank.Upload;
        Application.Text = names == null ? T("采集 / 应用","Capture / app") : T("本机进程","Local process");
        Head.Visibility = VisibleWhen(list.Length > 0);
        if (list.Length == 0 && rank.CoveredSeconds > 0)
            Coverage.Text += T(" · 实测收发均为 0 B"," · Measured 0 B in both directions");
        if (list.Length > 20) Limits.Text += T($" 仅列前 20 项，共 {list.Length} 项。",$" Top 20 of {list.Length}.");
        string Label(AppTotal row)
        {
            string app = row.App == 0 ? T("未归属","Unattributed") : $"#{row.App}";
            if (names == null) return row.Capture.ToString("N")[..8] + "  /  " + app;
            var prefix = row.Capture.ToString("N")[..8] + " / " + app;
            return names.TryGetValue(row.App,out var name) ? $"{prefix}   {name}" : prefix;
        }
        static string Size(long bytes) => bytes switch
        {
            >= 1L << 40 => $"{bytes / (double)(1L<<40):0.##} TiB",
            >= 1L << 30 => $"{bytes / (double)(1L<<30):0.##} GiB",
            >= 1L << 20 => $"{bytes / (double)(1L<<20):0.##} MiB",
            >= 1024 => $"{bytes / 1024d:0.##} KiB",
            _ => $"{bytes} B"
        };
        Adapter.Text = rank.Physical is { } p
            ? T($"物理网卡 {p.Adapters} 张 · 发 {Size(p.Sent)} / 收 {Size(p.Received)}",
                $"{p.Adapters} physical adapter(s) · Sent {Size(p.Sent)} / received {Size(p.Received)}") +
                $" · {p.From.ToLocalTime():HH:mm:ss.fff}–{p.Until.ToLocalTime():HH:mm:ss.fff}"
            : T("物理网卡合计未知","Physical adapter total unknown");
        if (rank.CoveredSeconds > 0)
            Adapter.Text += T($" · 路径明细 {rank.ClassifiedSeconds}/{rank.CoveredSeconds} 秒",
                $" · Path details {rank.ClassifiedSeconds}/{rank.CoveredSeconds} s");
        Entry Describe(AppTotal a)
        {
            var entry = new Entry(Label(a),Size(a.Sent),Size(a.Received),$"{a.Sent} B",$"{a.Received} B","","");
            if (rank.Detail(a) is not { } d) return entry with { Summary = T("仅分钟合计","Minute totals only") };
            var b = d.Protocols;
            string Pair(long up,long down) => $"{Size(up)} ↑  {Size(down)} ↓";
            var text = new List<string> { $"TCP {Pair(b.TcpUp,b.TcpDown)}", $"UDP {Pair(b.UdpUp,b.UdpDown)}" };
            void Add(string title, Func<TrafficPath,bool> match)
            {
                long up = d.Sent(match), down = d.Received(match);
                if (up != 0 || down != 0) text.Add($"{title} {Pair(up,down)}");
            }
            Add(T("回环","Loopback"),p => p.Scope == TrafficScope.Loopback);
            Add(T("同机","Host"),p => p.Scope == TrafficScope.SameHost);
            Add(T("同链路","On-link"),p => p.Scope == TrafficScope.OnLink);
            Add(T("链路外","Off-link"),p => p.Scope == TrafficScope.OffLink);
            Add(T("未知","Unknown"),p => p.Scope == TrafficScope.Unknown);
            if (d.UnclassifiedSent != 0 || d.UnclassifiedReceived != 0)
                text.Add(T("无分类 ","Unclassified ") + Pair(d.UnclassifiedSent,d.UnclassifiedReceived));
            Add(T("其中代理迹象","Possible proxy"),p => p.Proxy);
            Add(T("绑定物理接口","Physical binding"),p => p.Interface == TrafficInterface.Physical);
            Add(T("虚拟或隧道","Virtual or tunnel"),p => p.Interface == TrafficInterface.VirtualOrTunnel);
            Add(T("其他接口","Other interface"),p => p.Interface == TrafficInterface.Other);
            Add(T("接口未知","Unknown interface"),p => p.Interface == TrafficInterface.Unknown);
            return entry with { Summary=string.Join("   ·   ",text), Details=string.Join("\n",text) };
        }
        Rows.ItemsSource = list.Take(20).Select(Describe).ToArray();
    }
}
