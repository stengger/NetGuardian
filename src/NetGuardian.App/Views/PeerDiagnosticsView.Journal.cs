using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using NetGuardian.App.Presentation;
using NetGuardian.Core.PeerDiagnostics;

namespace NetGuardian.App.Views;

public partial class PeerDiagnosticsView
{
    internal PeerSystemEvents? SystemEvents { get; set; }
    private PeerEventWindow? _events;
    private DateTimeOffset _eventsThrough;
    private int _queryGeneration;
    private bool _savingPast;
    private bool _enteringTime;
    private bool MarkPlayback => _replayRows != null && !_enteringTime;
    private bool _limitedHistory, _damagedHistory;
    private DateTimeOffset? _peerAt;
    private long _peerSeen;
    private long _localSeen;
    private JournalEntry[]? _replayRows;
    private JournalEntry? _liveRow;
    private JournalSession? SelectedSession => (Sessions.SelectedItem as Choice<JournalSession>)?.Value;
    private const string TimeFormat = "yyyy-MM-dd HH:mm:ss.fff";

    private void JournalLabels()
    {
        EventPanel.Header = T("系统事件与采样空白", "System events and sampling gaps");
        JournalPanel.Header = T("最近 1 小时 · 本机记录与补标", "Past hour · Saved history and marks");
        RefreshSessions.Content = T("刷新记录", "Refresh");
        ReplaySession.Content = T("回放本轮", "Replay session");
        ManageBaselines.Content = T("管理基准","Manage baselines");
        StreamPast.Content = T("补记串流","Add stream note");
        StreamHere.Content = T("记录此刻串流","Note stream here");
        StreamPast.ToolTip = T("使用填写的本地时间打开实验记录。不会另存卡顿片段。",
            "Open the experiment at the entered local time. No stutter clip will be created.");
        PastTen.Content = T("补标 10 秒前", "Mark 10 s ago");
        PastThirty.Content = T("补标 30 秒前", "Mark 30 s ago");
        SavePast.Content = T("补标指定时间", "Mark entered time");
        ChooseTime.Content = T("指定本轮时间…", "Enter playback time…");
        SpecifyTime.Content = T("按所选记录补标或补记串流…", "Mark or log stream in selected session…");
        UsePosition.Content = T("改用播放位置", "Use playback position");
        AutomationProperties.SetName(MarkTime, T("本地卡顿时间", "Local stutter time"));
        AutomationProperties.SetName(Sessions, T("选择采样记录", "Select sampling session"));
        JournalHelp.Text = T("选择一轮记录，输入本地时间（年-月-日 时:分:秒）或在回放进度条旁补标。仅保留前 20 秒、后 10 秒内已有的数据。",
            "Choose a session and enter local time (yyyy-MM-dd HH:mm:ss), or mark the playback position. Only available samples from 20 s before to 10 s after are saved.");
    }

    private readonly System.Windows.Threading.DispatcherTimer _markClock = new() { Interval = TimeSpan.FromSeconds(1) };

    private void ReviewHistoryClick(object sender, RoutedEventArgs e)
    {
        if (!JournalPanel.IsExpanded) JournalPanel.IsExpanded = true;
        else _ = LoadSessionsAsync();
        JournalPanel.BringIntoView();
        Sessions.Focus();
    }

    private void ManageBaselinesClick(object sender,RoutedEventArgs e)
    {
        if (!_closed && _experiments != null && _journal != null) Insights.OpenBaselines();
    }

    private void ChooseTimeClick(object sender, RoutedEventArgs e)
    {
        if (_savingPast || _replayRows == null) return;
        Pause();
        _enteringTime = true;
        ReplayFeedback.Text = "";
        var opening = !JournalPanel.IsExpanded;
        JournalPanel.IsExpanded = true;
        UpdateMarkButtons();
        if (opening || !RefreshSessions.IsEnabled)
        {
            FocusReplayField(JournalPanel, JournalPanel, JournalPanel);
            return;
        }
        FocusTimeEntry(sender == ChooseTime);
    }

    private void FocusTimeEntry(bool fromPlayback)
    {
        if (fromPlayback && _replayRows?.ElementAtOrDefault((int)Seek.Value) is { } point)
        {
            Sessions.SelectedItem = Sessions.Items.Cast<Choice<JournalSession>>()
                .FirstOrDefault(item => item.Value.Id == point.Session);
            if (SelectedSession != null)
                MarkTime.Text = point.Frame.Local.At.ToLocalTime().ToString(TimeFormat, CultureInfo.InvariantCulture);
            else if (Sessions.Items.Count > 0)
                JournalInfo.Text = T("原采样记录不可用，请先选择其他记录。", "Session unavailable. Select another session.");
        }
        FocusReplayField(JournalPanel, JournalPanel, MarkTime.IsEnabled ? MarkTime : Sessions);
        if (MarkTime.IsEnabled) MarkTime.SelectAll();
    }

    private void UsePositionClick(object sender, RoutedEventArgs e)
    {
        if (_savingPast || _replayRows == null) return;
        _enteringTime = false;
        UpdateMarkButtons();
        ReplayMark.BringIntoView();
        ReplayMark.Focus();
    }

    private void UpdateMarkButtons()
    {
        var now = DateTimeOffset.UtcNow;
        var session = SelectedSession;
        var active = IsSamplingActive && _writer != null && (session == null || session.Id == _writer.Session);
        var first = session?.First.Frame.Local.At ?? (active ? _liveRow?.Started : null);
        var last = active ? _liveRow?.Frame.Local.At ?? session?.Last.Frame.Local.At : session?.Last.Frame.Local.At;
        bool CanMark(DateTimeOffset at) => !_savingPast && at >= first && at <= last;
        var playback = MarkPlayback;
        Play.IsEnabled = Seek.IsEnabled = !_savingPast && Seek.Maximum > 0;
        EnteredTimeActions.Visibility = Show(!playback);
        ReplayMark.Visibility = ChooseTime.Visibility = SpecifyTime.Visibility = Show(playback);
        UsePosition.Visibility = Show(_replayRows != null && !playback);
        ChooseTime.IsEnabled = !_savingPast && (!JournalPanel.IsExpanded || RefreshSessions.IsEnabled);
        SpecifyTime.IsEnabled = !_savingPast && session != null;
        UsePosition.IsEnabled = !_savingPast;
        if (playback && _replayRows?.ElementAtOrDefault((int)Seek.Value) is { } current)
        {
            var time = current.Frame.Local.At.ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
            ReplayMark.Content = T($"补标播放位置 · {time}", $"Mark playback · {time}");
        }
        PastTen.IsEnabled = CanMark(now.AddSeconds(-10));
        PastThirty.IsEnabled = CanMark(now.AddSeconds(-30));
        StreamPast.IsEnabled = !_savingPast && session != null;
        ReplayMark.IsEnabled = StreamHere.IsEnabled = !_savingPast && _replayRows?.ElementAtOrDefault((int)Seek.Value) is { } row &&
            row.Frame.Local.At > now.AddHours(-1) && row.Frame.Local.At <= now;
        _markClock.IsEnabled = IsVisible && !_closed && !IsSamplingActive && (JournalPanel.IsExpanded || _replayRows != null);
    }

    private async void JournalExpanded(object sender, RoutedEventArgs e)
    {
        var entering = _enteringTime;
        var rows = _replayRows;
        var load = LoadSessionsAsync();
        var generation = _queryGeneration;
        await load;
        if (!entering || !CurrentQuery(generation)) return;
        // 展开前列表还不可见。布局完成且焦点仍在展开标题时才接续，避免抢走其他控件的焦点。
        await Dispatcher.InvokeAsync(() =>
        {
            if (CurrentQuery(generation) && _enteringTime && rows == _replayRows && RefreshSessions.IsEnabled &&
                Sessions.Items.Count > 0 && Window.GetWindow(this) is { } owner &&
                System.Windows.Input.FocusManager.GetFocusedElement(owner) == JournalPanel)
                FocusTimeEntry(fromPlayback: true);
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }
    private async void RefreshJournal(object sender, RoutedEventArgs e) => await LoadSessionsAsync();
    private void JournalCollapsed(object sender, RoutedEventArgs e)
    {
        _queryGeneration++;
        _enteringTime = false;
        Sessions.ItemsSource = null;
        UpdateMarkButtons();
    }

    private bool CurrentQuery(int generation) =>
        !_closed && generation == _queryGeneration && JournalPanel.IsExpanded && IsVisible;

    private static bool HistoryError(Exception e) => e is IOException or UnauthorizedAccessException
        or InvalidDataException or System.Text.Json.JsonException or System.Security.SecurityException or ArgumentException;

    private async Task LoadSessionsAsync()
    {
        if (_journal is not { } journal || _closed || _savingPast) return;
        int generation = ++_queryGeneration;
        var selected = SelectedSession?.Id ?? _replayRows?.FirstOrDefault()?.Session;
        var events = SystemEvents;
        var token = _shutdown.Token;
        Sessions.ItemsSource = null;
        RefreshSessions.IsEnabled = false;
        JournalInfo.Text = T("正在读取本机记录…", "Reading local history…");
        try
        {
            await _drained;
            var result = await Task.Run(() =>
            {
                var snapshot = journal.Snapshot();
                var now = DateTimeOffset.UtcNow;
                var system = snapshot.Rows.Length > 0 ? events?.Query(now.AddHours(-1), now, token) : null;
                return (Sessions: JournalSession.From(snapshot), snapshot.Damaged, snapshot.Limited, System: system, Through: now);
            });
            if (!CurrentQuery(generation)) return;
            _events = result.System;
            _eventsThrough = result.Through;
            _damagedHistory = result.Damaged;
            _limitedHistory = result.Limited;
            Sessions.ItemsSource = result.Sessions.Select(s => new Choice<JournalSession>(
                $"{s.First.Frame.Local.At.ToLocalTime():MM-dd HH:mm:ss} – {s.Last.Frame.Local.At.ToLocalTime():HH:mm:ss}  ·  {s.Rows.Length}", s)).ToArray();
            var index = Array.FindIndex(result.Sessions, s => s.Id == selected);
            var missing = _enteringTime && selected != null && index < 0 && result.Sessions.Length > 0;
            Sessions.SelectedIndex = result.Sessions.Length == 0 || missing ? -1 : Math.Max(0, index);
            DescribeSession();
            if (missing) JournalInfo.Text = T("原采样记录不可用，请先选择其他记录。", "Session unavailable. Select another session.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) when (HistoryError(e))
        {
            if (CurrentQuery(generation)) JournalInfo.Text = T("无法读取本机记录，请检查目录权限。", "Cannot read local history. Check folder access.");
        }
        finally
        {
            if (CurrentQuery(generation)) { RefreshSessions.IsEnabled = true; UpdateMarkButtons(); }
        }
    }

    private void SessionChanged(object sender, SelectionChangedEventArgs e) => DescribeSession();

    private void DescribeSession(bool resetTime = true)
    {
        var session = SelectedSession;
        EventPanel.Visibility = Show(session != null);
        if (session != null) DisplaySystemEvents(session);
        ReplaySession.IsEnabled = SavePast.IsEnabled = MarkTime.IsEnabled = session != null && !_savingPast;
        UpdateMarkButtons();
        var warning = (_damagedHistory ? T("有损坏批次 · ", "Damaged batch · ") : "") +
            (_limitedHistory ? T("容量受限 · ", "Storage limit · ") : "");
        if (session == null)
        {
            MarkTime.Clear();
            JournalInfo.Text = warning + T("最近一小时没有已保存的样本。", "No saved samples in the past hour.");
            return;
        }
        var first = session.First.Frame.Local.At;
        var last = session.Last.Frame.Local.At;
        var mark = last.AddSeconds(-10);
        if (resetTime) MarkTime.Text = (mark < first ? first : mark).ToLocalTime().ToString(TimeFormat, CultureInfo.InvariantCulture);
        var status = session.Closed ? T("已结束", "Ended") :
            IsSamplingActive && session.Id == _writer?.Session ? T("采样中", "Sampling") :
            T("未正常结束或缺少结束记录", "Interrupted or missing end record");
        var peers = session.Rows.Select(r => r.Frame.Direct?.Peer?.At).OfType<DateTimeOffset>().Distinct().Count();
        JournalInfo.Text = warning + status + T($" · 本机 {session.Rows.Length} 条 · 缺口 {session.Gaps} 处 · 对端独立读数 {peers} 条",
            $" · Local samples {session.Rows.Length} · Gaps {session.Gaps} · Unique peer samples {peers}") +
            (session.First.Sequence > 1 ? T(" · 开头缺失", " · Start missing") : "");
    }

    private void DisplaySystemEvents(JournalSession session)
    {
        var from = session.First.Frame.Local.At;
        // 保留下轮开始前的事件，以便看见上次采样停止之后的系统记录。
        var end = Sessions.Items.Cast<Choice<JournalSession>>().Select(c => c.Value.First.Frame.Local.At)
            .Where(t => t > session.Last.Frame.Local.At).DefaultIfEmpty(_eventsThrough).Min();
        var events = (_events?.Events ?? []).Where(e => e.At >= from && e.At < end)
            .Concat(PeerSystemEvents.Gaps(session.Rows)).OrderBy(e => e.At).ToArray();
        var warning = _events == null ? T("系统记录不可用。", "System log unavailable. ") :
            _events.Unavailable.Length == 0 ? "" :
            T("无法读取以下通道 ", "Unavailable channels ") + string.Join(", ", _events.Unavailable) + " · ";
        EventSummary.Text = warning + T($"截至 {end.ToLocalTime():HH:mm:ss}，共 {events.Length} 项。系统事件按写入时间展示，缺样原因未知。",
            $"Through {end.ToLocalTime():HH:mm:ss} · {events.Length} entries. System log times only. Gaps have unknown causes.") +
            (events.Length > 128 || _events?.Truncated == true ? T(" · 仅显示部分记录", " · Partial history") : "");
        EventRows.ItemsSource = events.TakeLast(128).Select(e =>
        {
            var label = e.Kind switch
            {
                PeerEventKind.UnexpectedRestart => T("上次关机异常", "Unexpected shutdown"),
                PeerEventKind.BugCheck => T("系统错误检查记录（蓝屏）", "System bug check"),
                PeerEventKind.Sleep => T("进入睡眠", "Sleep"),
                PeerEventKind.Wake => T("从低功耗状态恢复", "Resume"),
                PeerEventKind.WifiDisconnect => T("无线连接断开", "Wi-Fi disconnected"),
                PeerEventKind.AdapterReset => T("网络接口开始重置", "Adapter reset started"),
                _ => T("采样中断 · 原因未知", "Sampling gap · Cause unknown")
            };
            var range = e.Until == null ? "" : $" – {e.Until.Value.ToLocalTime():HH:mm:ss}";
            var source = e.Kind == PeerEventKind.UnknownGap ? T("本机采样", "Sample") : T("系统日志", "System log");
            return $"{e.At.ToLocalTime():HH:mm:ss}{range}  ·  {source}  ·  {label}";
        }).ToArray();
    }

    private void ReplayJournal(object sender, RoutedEventArgs e)
    {
        if (SelectedSession is not { } session) return;
        var rows = session.Rows.Where(r => r.Frame.Local.At > DateTimeOffset.UtcNow.AddHours(-1)).ToArray();
        if (rows.Length == 0) { JournalInfo.Text = T("记录已过期。", "History expired."); return; }
        ShowClip(new(rows[^1].Frame.Local.At, Marker.Rolling, rows.Select(r => r.Frame).ToArray()), journalRows: rows);
    }

    private void RecordStreamClick(object sender,RoutedEventArgs e)
    {
        if (_closed || _savingPast || !IsVisible) return;
        Pause();
        if (sender == StreamHere && _replayRows?.ElementAtOrDefault((int)Seek.Value) is { } row)
        {
            Insights.RecordStreamAt(row.Frame.Local.At);
            return;
        }
        if (sender != StreamPast || SelectedSession is not { } session) return;
        var now = DateTimeOffset.UtcNow;
        var rows = session.Rows.Where(r => r.Frame.Local.At > now.AddHours(-1) && r.Frame.Local.At <= now).ToArray();
        bool valid = ParseLocal(MarkTime.Text,out var at);
        // 补标框只显示到毫秒。重新输入画面中的样本时间时按原样本定位，避免亚毫秒截断落到前一个窗口。
        if (valid && MarkTime.Text.Trim().Contains('.'))
        {
            var displayed = at.ToUnixTimeMilliseconds();
            var exact = rows.Where(r => r.Frame.Local.At.ToUnixTimeMilliseconds() == displayed).Take(2).ToArray();
            if (exact.Length == 1) at = exact[0].Frame.Local.At;
        }
        if (!valid || rows.Length == 0 || at < rows[0].Frame.Local.At || at > rows[^1].Frame.Local.At)
        {
            JournalInfo.Text = T("请填写所选记录内最近一小时的有效本地时间。",
                "Enter a valid local time within the selected session and the past hour.");
            return;
        }
        DescribeSession(resetTime:false);
        if (_replayRows == null || !_replayRows.SequenceEqual(rows))
            ShowClip(new(rows[^1].Frame.Local.At,Marker.Rolling,rows.Select(r => r.Frame).ToArray()),journalRows:rows);
        Insights.RecordStreamAt(at);
    }

    private void ReplayTrafficClick(object sender, RoutedEventArgs e)
    {
        if (_replayRows?.ElementAtOrDefault((int)Seek.Value) is not { } row || _closed) return;
        Pause();
        Traffic.ShowReplay(row,sender == PeakTraffic);
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (_closed || !IsVisible || !Traffic.Range.IsVisible || !Traffic.Section.IsExpanded ||
                _replayRows?.ElementAtOrDefault((int)Seek.Value) != row) return;
            FocusReplayField(Traffic,Traffic.Range,Traffic.Range);
        },System.Windows.Threading.DispatcherPriority.Background);
    }

    internal static void FocusReplayField(FrameworkElement section, FrameworkElement first, UIElement field)
    {
        // 嵌套的展开动画会在布局完成后继续平移内容。用各级布局偏移，避开动画中途的渲染坐标。
        DependencyObject? parent = section;
        while (parent != null && parent is not ScrollViewer)
            parent = System.Windows.Media.VisualTreeHelper.GetParent(parent);
        if (parent is not ScrollViewer scroll) return;
        var top = section.TranslatePoint(new Point(),scroll).Y;
        for (System.Windows.Media.Visual? child = first; child != section;
             child = System.Windows.Media.VisualTreeHelper.GetParent(child) as System.Windows.Media.Visual)
        {
            if (child == null) return;
            top += System.Windows.Media.VisualTreeHelper.GetOffset(child).Y;
        }
        field.Focus();
        scroll.ScrollToVerticalOffset(scroll.VerticalOffset + top - 8);
    }

    internal static bool ParseLocal(string text, out DateTimeOffset at)
    {
        at = default;
        if (!DateTime.TryParseExact(text.Trim(), [TimeFormat, "yyyy-MM-dd HH:mm:ss"], CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var local) || local.Year is < 2000 or > 9900 ||
            TimeZoneInfo.Local.IsAmbiguousTime(local) || TimeZoneInfo.Local.IsInvalidTime(local)) return false;
        at = new DateTimeOffset(local).ToUniversalTime();
        return true;
    }

    private async void SavePastClick(object sender, RoutedEventArgs e)
    {
        if (_closed || _savingPast || _history is not { } history || _journal is not { } journal) return;
        var now = DateTimeOffset.UtcNow;
        var replay = sender == ReplayMark;
        if (replay != MarkPlayback || !replay && !JournalPanel.IsExpanded) return;
        var rows = replay ? _replayRows : null;
        var point = rows?.ElementAtOrDefault((int)Seek.Value);
        if (replay && point == null) return;
        var feedback = replay ? ReplayFeedback : JournalInfo;
        var session = replay ? null : SelectedSession;
        var target = point?.Session ?? session?.Id;
        var generation = _queryGeneration;
        bool Current() => replay
            ? !_closed && IsVisible && rows == _replayRows && point == rows?.ElementAtOrDefault((int)Seek.Value)
            : CurrentQuery(generation);
        DateTimeOffset at;
        if (point != null)
        {
            Pause();
            at = point.Frame.Local.At;
        }
        else if (sender == PastTen || sender == PastThirty) at = now.AddSeconds(sender == PastTen ? -10 : -30);
        else if (!ParseLocal(MarkTime.Text, out at))
        {
            feedback.Text = T("本地时间无效或有歧义，请核对日期和时间。", "Check the local date and time. It is invalid or ambiguous.");
            return;
        }
        if (at > now || at <= now.AddHours(-1))
        {
            feedback.Text = T("请选择最近一小时内已发生的时刻。", "Choose a past time within the last hour.");
            return;
        }

        var active = IsSamplingActive && _writer != null && (target == null || target == _writer.Session);
        var live = active ? _recorder.Snapshot().Frames : [];
        var first = rows?[0].Frame.Local.At ?? session?.First.Frame.Local.At ?? live.FirstOrDefault()?.Local.At;
        var last = live.LastOrDefault()?.Local.At ?? rows?[^1].Frame.Local.At ?? session?.Last.Frame.Local.At;
        if (first == null || last == null || at < first || at > last)
        {
            feedback.Text = T("该时刻不在所选记录内，请刷新或另选一轮。", "Time outside this session. Refresh or select another session.");
            return;
        }
        if (active && at.AddSeconds(10) > last)
        {
            if (_recorder.Pending + _unsaved.Count >= 12)
            {
                feedback.Text = T("待保存记录已满。", "Pending queue full.");
                return;
            }
            _recorder.Mark(at, Marker.Stutter);
            feedback.Text = T("已标记，等待后 10 秒的样本。", "Marked. Waiting for the following 10 seconds.");
            Render();
            return;
        }

        var id = target ?? _writer!.Session;
        _savingPast = true;
        UpdateMarkButtons();
        Sessions.IsEnabled = RefreshSessions.IsEnabled = SavePast.IsEnabled = MarkTime.IsEnabled =
            ReplaySession.IsEnabled = PastTen.IsEnabled = PastThirty.IsEnabled = false;
        feedback.Text = T("正在保存并核对片段…", "Saving and checking the clip…");
        try
        {
            var clip = await Task.Run(() =>
            {
                // 活跃会话末尾可能尚在队列中。完整落在内存范围内时优先用这一份连续快照。
                if (live.Length > 0 && live[0].Local.At <= at.AddSeconds(-20))
                {
                    var frames = live.Where(f => (f.Local.At - at).TotalSeconds is >= -20 and <= 10).ToArray();
                    return frames.Length is > 0 and <= 64 ? new Clip(at, Marker.Stutter, frames) : null;
                }
                return JournalClip.Stutter(id, at, journal.Read(id, at.AddSeconds(-20).AddTicks(-1), at.AddSeconds(10)));
            });
            if (!Current()) return;
            if (clip == null)
            {
                feedback.Text = T("该窗口没有可用数据。", "No samples in this window.");
                return;
            }
            var confirmed = await Task.Run(() =>
            {
                var path = history.SaveFile(clip);
                var saved = ClipStore.Read(path);
                if (saved.At != clip.At || saved.Kind != clip.Kind || !saved.Frames.SequenceEqual(clip.Frames))
                    throw new InvalidDataException();
                return saved;
            });
            if (!Current()) return;
            LoadHistory(false);
            feedback.Text = confirmed.Complete ? T("已保存并核对卡顿片段。", "Stutter clip saved and checked.") :
                T("已保存并核对，片段不完整。", "Saved and checked. Partial clip.");
            feedback.Text += $" · {at.ToLocalTime():HH:mm:ss.fff}";
            if (replay) BindInsights();
            else ShowClip(confirmed);
        }
        catch (Exception ex) when (HistoryError(ex))
        {
            if (Current()) feedback.Text = T("未能确认保存，请检查本机记录和写入权限。", "Save unconfirmed. Check history and write access.");
        }
        finally
        {
            _savingPast = false;
            if (!_closed)
            {
                Sessions.IsEnabled = RefreshSessions.IsEnabled = true;
                SavePast.IsEnabled = MarkTime.IsEnabled = ReplaySession.IsEnabled = SelectedSession != null;
                UpdateMarkButtons();
                if (generation != _queryGeneration && JournalPanel.IsExpanded && IsVisible) await LoadSessionsAsync();
            }
        }
    }

    private void ObservePeer(Reading? peer)
    {
        if (peer == null || _peerAt.HasValue && peer.At <= _peerAt) return;
        _peerAt = peer.At;
        _peerSeen = Environment.TickCount64;
    }

    private string ObservationText(PeerObservation? observation, bool compact = false)
    {
        if (observation == null) return T("对端采样与保存未确认", "Peer sampling and storage unconfirmed");
        var state = observation.Progress is { } progress ?
            (progress.Sampling ? T("对端采样中", "Peer sampling") : T("对端已停止", "Peer stopped")) +
            $" #{progress.Sequence}" + (progress.Saved is { } saved ?
                T($" · 已写入 #{saved}", $" · Saved #{saved}") : T(" · 保存未确认", " · Storage unconfirmed")) :
            T("对端采样与保存未确认", "Peer sampling and storage unconfirmed");
        return compact ? state : state + (observation.Timing is { } timing ?
            T($" · 对端时钟偏差 {timing.OffsetMs:+0.0;-0.0;0} ± {timing.RadiusMs:0.0} ms",
              $" · Peer clock offset {timing.OffsetMs:+0.0;-0.0;0} ± {timing.RadiusMs:0.0} ms") :
            T(" · 对时误差未知", " · Clock error unknown"));
    }

    private string LocalStatus(bool compact = false)
    {
        var local = IsSamplingActive ? T("本机采样中", "Local sampling") : T("本机已停止", "Local stopped");
        if (_writer != null)
        {
            local += $" #{_writer.Sequence}";
            local += _writer.Saved is { } saved && saved.Session == _writer.Session
                ? T($" · 已写入 #{saved.Sequence}（样本 {saved.Frame.Local.At.ToLocalTime():HH:mm:ss}）",
                    $" · Saved #{saved.Sequence} (sample {saved.Frame.Local.At.ToLocalTime():HH:mm:ss})")
                : T(" · 尚未确认写入", " · No save confirmed");
            if (_writer.Failed) local += T(" · 写入失败", " · Write failed");
            if (_writer.Dropped > 0) local += T($" · 缺失 {_writer.Dropped} 条", $" · {_writer.Dropped} dropped");
        }
        if (!compact && IsSamplingActive)
        {
            var age = (Environment.TickCount64 - _localSeen) / 1000;
            local += _latest == null ? T("\n等待首条读数", "\nAwaiting first reading") :
                T($"\n最近读数 {age} 秒前", $"\nLast reading {age}s ago");
        }
        return local;
    }

    private string PeerStatus(Link? liveLink, PeerObservation? observation, bool compact = false)
    {
        var mode = liveLink?.EffectiveMode switch
        {
            LinkMode.Direct => T("直连", "Direct"),
            LinkMode.SummaryOnly => T("仅摘要", "Summary only"),
            _ => T("未连接", "Disconnected")
        };
        var freshness = _peerAt == null ? T("无读数", "No data") :
            T($"最近新读数 {(Environment.TickCount64 - _peerSeen) / 1000} 秒前", $"Last new reading {(Environment.TickCount64 - _peerSeen) / 1000}s ago");
        var history = liveLink?.EffectiveMode != LinkMode.Direct && LastPeerStop is { } stop
            ? T($" · {stop.ReceivedUtc.ToLocalTime():HH:mm:ss} 收到对端停止报告",
                $" · Peer stop reported at {stop.ReceivedUtc.ToLocalTime():HH:mm:ss}") : "";
        var progress = ObservationText(liveLink?.EffectiveMode == LinkMode.Direct ? observation : null, compact);
        return mode + " · " + freshness + (compact ? " · " : "\n") + progress + history;
    }

    private void ShowPerformance(AppPerformance? value)
    {
        PerformancePanel.Visibility = Show(value != null);
        if (value == null)
        {
            PerformanceText.Text = "";
            return;
        }
        var age = value.AgeMs / 1000d;
        PerformancePanel.Header = T($"所选应用 · 采样时读数已过去 {age:F2} 秒",
            $"Selected app · Reading age at sampling {age:F2} s");
        string Percent(double? number) => number is { } n ? $"{n:F1}%" : "—";
        var memory = value.WorkingSetBytes is { } bytes ? $"{bytes / 1048576d:F1} MiB" : "—";
        PerformanceText.Text = value.State switch
        {
            PerformanceState.Denied => T("读取权限不足", "Access denied"),
            PerformanceState.Stale => T("读数已过期", "Reading expired"),
            PerformanceState.Exited => T("所选应用实例已退出", "Selected instance exited"),
            PerformanceState.Running =>
                T($"进程 CPU（占整机） {Percent(value.Cpu)}    工作集 {memory}",
                  $"Process CPU (machine share) {Percent(value.Cpu)}    Working set {memory}") + "\n" +
                T($"GPU 最忙引擎 {Percent(value.Peak)}    编码 {Percent(value.Encode)}    解码 {Percent(value.Decode)}",
                  $"GPU busiest engine {Percent(value.Peak)}    Encode {Percent(value.Encode)}    Decode {Percent(value.Decode)}") + "\n" +
                (value.Codec == null ? "" :
                    T($"合并编解码 {Percent(value.Codec)} · 此引擎不区分编码和解码。",
                      $"Combined video codec {Percent(value.Codec)} · This engine does not separate encoding and decoding.") + "\n") +
                T("来自 Windows 进程和 GPU 引擎计数器。— 表示未取得读数。",
                  "Windows process and GPU engine counters. — means unavailable."),
            _ => T("无法读取所选应用", "Selected app unavailable")
        };
    }

    private void ShowProtocol(ProtocolInterval? interval)
    {
        ProtocolPanel.Visibility = Show(interval != null);
        if (interval == null)
        {
            ProtocolText.Text = "";
            return;
        }
        var seconds = (interval.Window.EndMs - interval.Window.StartMs) / 1000d;
        ProtocolPanel.Header = T($"整机 TCP / UDP · {seconds:F2} 秒", $"System TCP / UDP · {seconds:F2} s");
        string Rate(long? n) => interval.PerSecond(n)?.ToString("F1") ?? "—";
        string Format(ProtocolCounters counters) =>
            T($"TCP 发送 / 重传 {Rate(counters.TcpSent)} / {Rate(counters.TcpResent)} 段/秒    UDP 发送 / 接收错误 {Rate(counters.UdpSent)} / {Rate(counters.UdpReceiveErrors)} 数据报/秒",
              $"TCP sent / retransmitted {Rate(counters.TcpSent)} / {Rate(counters.TcpResent)} segments/s    UDP sent / receive errors {Rate(counters.UdpSent)} / {Rate(counters.UdpReceiveErrors)} datagrams/s");
        ProtocolText.Text = $"IPv4    {Format(interval.IPv4)}\nIPv6    {Format(interval.IPv6)}\n" +
            T("涵盖本机全部接口，无法据此判断某个应用的丢包。", "All local interfaces. Application packet loss cannot be inferred.");
    }

    private string ProbeText(JournalEntry? row)
    {
        var load = row?.SpeedTest == null ? "" : T("\n含主动测速 · 不计入自然异常", "\nSpeed test · Excluded from passive results");
        if (row?.AnchorMs == null) return load;
        string Result(TimedProbe p) => p.Outcome switch
        {
            ProbeOutcome.Reply => $"{p.RttMs} ms",
            ProbeOutcome.TimedOut => T("超时", "Timeout"),
            ProbeOutcome.Unreachable => T("不可达", "Unreachable"),
            ProbeOutcome.OtherStatus => T("其他状态", "Other status"),
            ProbeOutcome.Failed => T("调用失败", "Call failed"),
            ProbeOutcome.NotSent => T("未发出", "Not sent"),
            _ => T("未知", "Unknown")
        };
        var note = "\n" + T("网关 / 公网 A / B  ", "Gateway / A / B  ") +
            $"{Result(row.Gateway)} / {Result(row.PublicA)} / {Result(row.PublicB)}" + load;
        if (row.Traffic is { } regular)
            note += T($"\n常规网卡计数 {regular.StartMs}–{regular.EndMs} ms",
                $"\nRegular adapter window {regular.StartMs}–{regular.EndMs} ms");
        if (row.ProbeTraffic is not { } wait) return note;
        var window = wait.Window;
        bool comparable = wait.Comparable(row.PublicA,row.PublicB,row.Gateway);
        return note + T($"\n探测附加计数 {window.StartMs}–{window.EndMs} ms · 发 {wait.SentBytes:N0} B",
            $"\nProbe counter {window.StartMs}–{window.EndMs} ms · Sent {wait.SentBytes:N0} B") +
            (comparable ? $" · {wait.Mbps:0.##} Mbps" :
                T(" · 过短或偏离探测终点，仅列计数"," · Short or misaligned. Counts only."));
    }
}
