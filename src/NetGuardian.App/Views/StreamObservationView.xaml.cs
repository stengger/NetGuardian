using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using NetGuardian.App.Presentation;
using NetGuardian.Core.PeerDiagnostics;

namespace NetGuardian.App.Views;

public partial class StreamObservationView : UserControl
{
    private readonly List<StreamMark> _marks = [];
    private readonly TextBox[] _boxes;
    private ExperimentSummary? _window;
    private StreamSignals? _signals;
    private JournalEntry[] _rows = [];
    private bool _english, _setting;
    internal event Action? Changed;
    private string T(string zh,string en) => _english ? en : zh;

    public StreamObservationView()
    {
        InitializeComponent();
        _boxes = [Start,End,ActualRate,ActualFps,Loss,FrameTime,PixelsWide,PixelsHigh];
        foreach (var box in _boxes) box.TextChanged += (_,_) => Edited();
        foreach (var box in new[] { Side,Symptom,Mode }) box.SelectionChanged += (_,_) => Edited();
        Configure(false,true);
    }

    internal void Configure(bool english,bool clear)
    {
        _english = english;
        _setting = true;
        if (clear)
        {
            _window = null;
            _signals = null;
            _rows = [];
            _marks.Clear();
            foreach (var text in _boxes) text.Clear();
            Editor.IsExpanded = false;
        }
        void Choices(ComboBox box,string[] choices)
        {
            int index = clear ? 0 : Math.Max(0,box.SelectedIndex);
            box.ItemsSource = choices;
            box.SelectedIndex = index;
        }
        Choices(Side,PeerStream.Sides(english));
        Choices(Symptom,PeerStream.Symptoms(english));
        Choices(Mode,PeerStream.Modes(english));
        SideLabel.Text = T("看到读数的一端","Observed on");
        SymptomLabel.Text = T("当时画面","Picture");
        ModeLabel.Text = T("远控连接模式","Remote link");
        StartLabel.Text = T("时点或起点 · 秒","Time or start · s");
        EndLabel.Text = T("区间终点 · 秒（选填）","Range end · s (optional)");
        ActualRateLabel.Text = T("实际码率 Mbps","Actual Mbps");
        ActualFpsLabel.Text = T("实际帧率 fps","Actual FPS");
        LossLabel.Text = "Loss %";
        FrameTimeLabel.Text = T("帧耗时 ms","Frame time ms");
        PixelsLabel.Text = T("实际分辨率 · 宽 × 高","Actual pixels · W × H");
        AutomationProperties.SetName(PixelsWide,T("实际宽度","Actual width"));
        AutomationProperties.SetName(PixelsHigh,T("实际高度","Actual height"));
        AutomationProperties.SetName(Saved,T("本次手动观察","Manual observations"));
        Units.Text = T("只填看到的数字，未知留空。用小数点，最多 3 位小数。只记得一段时间时填终点，终点不计入。加入后点「保存匿名基准」才会写入。切换记录或选区会清空未保存的观察。",
            "Enter numbers only. Leave unknowns blank. Use a decimal point and up to 3 decimal places. For a range, enter the exclusive end. After adding notes, save the baseline to keep them. Changing the session or range clears unsaved notes.");
        AddMark.Content = T("加入本次观察","Add observation");
        Reset.Content = T("清空输入","Clear input");
        Remove.Content = T("移除选中观察","Remove selected");
        Feedback.Text = "";
        _setting = false;
        Display();
    }

    internal void SetWindow(ExperimentSummary summary,StreamSignals signals,JournalEntry[] rows)
    {
        if (_window != null && !SameWindow(summary)) Configure(_english,true);
        _window = summary;
        _signals = signals;
        _rows = rows;
        var start = summary.First.ToLocalTime().ToString("HH:mm:ss.fff",CultureInfo.InvariantCulture);
        var seconds = PeerStream.Seconds(StreamLog.Duration(summary));
        WindowHint.Text = T($"手动填写远控软件显示的实际值。以本机 {start} 为 0 秒，范围 0–{seconds} 秒。没有数值也能只记画面表现。",
            $"Enter readings shown by the remote app. Local time {start} is zero. Range 0–{seconds} s. You can record just a symptom.");
        Display();
    }

    private bool SameWindow(ExperimentSummary summary) => summary.Session == _window?.Session &&
        summary.First == _window.First && summary.Last == _window.Last;

    private void Edited()
    {
        if (_setting) return;
        Feedback.Text = "";
        Changed?.Invoke();
    }

    internal bool HasNotes => _marks.Count != 0;

    internal bool HasInput => _boxes.Any(b => b.Text.Length>0) || Side.SelectedIndex>0 ||
        Symptom.SelectedIndex>0 || Mode.SelectedIndex>0;

    private void ResetFields()
    {
        _setting = true;
        Side.SelectedIndex = Symptom.SelectedIndex = Mode.SelectedIndex = 0;
        foreach (var box in _boxes) box.Clear();
        _setting = false;
        Edited();
    }

    private void ResetClick(object sender,RoutedEventArgs e) => ResetFields();

    private void EditorExpanded(object sender,RoutedEventArgs e)
    {
        if (e.OriginalSource == Editor) Feedback.Text = "";
    }

    internal void SetMoment(DateTimeOffset moment)
    {
        Editor.IsExpanded = true;
        if (_window == null || moment < _window.First || moment > _window.Last)
        {
            Feedback.Text = T("所选时刻在当前选区外，请扩大分析范围。","Outside this range. Select a wider window.");
            return;
        }
        if (HasInput)
        {
            Feedback.Text = T("请先加入或清空当前输入，再选时刻。","Add or clear the current input before choosing another time.");
            return;
        }
        Start.Text = PeerStream.Seconds((int)(moment-_window.First).TotalMilliseconds);
    }

    private void AddClick(object sender,RoutedEventArgs e)
    {
        if (_window == null || _signals == null) return;
        if (_marks.Count >= StreamLog.Limit)
        {
            Feedback.Text = T("每份摘要最多 8 条观察。请先移除一条。","Up to 8 observations. Remove one before adding another.");
            return;
        }
        if (Side.SelectedIndex <= 0)
        {
            Feedback.Text = T("请选择看到读数或画面变化的一端。","Choose the side where you saw the reading or symptom.");
            return;
        }
        int end = 0;
        if (!StreamObservation.TryOffset(Start.Text,out int start) ||
            End.Text.Length>0 && !StreamObservation.TryOffset(End.Text,out end) ||
            start > StreamLog.Duration(_window) || End.Text.Length>0 && (end <= start || end > StreamLog.Duration(_window)))
        {
            Feedback.Text = T("请输入选区内的秒数。终点要比起点晚，单个时点只填第一格。",
                "Use seconds within the window. End must be later than start. For a point leave the end blank.");
            return;
        }
        if (!StreamObservation.TryNumber(ActualRate.Text,out var mbps) ||
            !StreamObservation.TryNumber(ActualFps.Text,out var fps) ||
            !StreamObservation.TryNumber(Loss.Text,out var loss) ||
            !StreamObservation.TryNumber(FrameTime.Text,out var frame))
        {
            Feedback.Text = T("请只填数字，不带单位或百分号，最多 3 位小数。","Enter only numbers with up to 3 decimal places, without units or %.");
            return;
        }
        StreamObservation? actual = mbps == null && fps == null && loss == null && frame == null ? null : new(mbps,fps,loss,frame);
        if (actual is { Valid:false })
        {
            Feedback.Text = T("请核对范围。Loss 为 0–100，码率 0–1000000，帧率 0–10000，帧耗时 0–3600000。",
                "Check ranges. Loss 0–100, Mbps 0–1000000, FPS 0–10000, frame ms 0–3600000.");
            return;
        }
        VideoSize? resolution = null;
        if (PixelsWide.Text.Length>0 || PixelsHigh.Text.Length>0)
        {
            if (!int.TryParse(PixelsWide.Text,NumberStyles.None,CultureInfo.InvariantCulture,out int w) ||
                !int.TryParse(PixelsHigh.Text,NumberStyles.None,CultureInfo.InvariantCulture,out int h) ||
                !(resolution = new VideoSize(w,h)).Valid)
            {
                Feedback.Text = T("实际宽和高均须为 1–16384 的整数，或同时留空。","Use integers from 1 to 16384 for both dimensions, or leave both blank.");
                return;
            }
        }
        var mark = new StreamMark(start,End.Text.Length==0 ? null : end,(StreamSide)Side.SelectedIndex,
            (StreamSymptom)Symptom.SelectedIndex,(StreamMode)Mode.SelectedIndex,StreamSource.Manual,actual,resolution);
        if (!mark.Fits(StreamLog.Duration(_window)))
        {
            Feedback.Text = T("请至少记录画面、连接模式或一项读数。","Record a symptom, link mode or reading.");
            return;
        }
        if (_marks.Any(m => (m with { Uplink=null }) == mark))
        {
            Feedback.Text = T("这条观察已经加入。","This observation is already in the list.");
            return;
        }
        var now = DateTimeOffset.UtcNow;
        if (_window.First <= now.AddHours(-1) || _window.Last > now)
        {
            Feedback.Text = T("选区已过期或时间有误，请刷新记录。","Expired window or clock change. Refresh history.");
            return;
        }
        if (mark.EndExclusiveMs == null)
            mark = mark with { Uplink=StreamUplink.At(_window,_rows,mark.StartMs) };
        _marks.Add(mark);
        ResetFields();
        Display();
        Feedback.Text = T("已加入，尚未保存。","Added, not saved yet.");
    }

    private void RemoveClick(object sender,RoutedEventArgs e)
    {
        int index = Saved.SelectedIndex;
        if (index < 0 || index >= _marks.Count) return;
        _marks.RemoveAt(index);
        Edited();
        Display();
    }

    private StreamLog? Log() => _window == null || _signals == null || _marks.Count == 0 ? null :
        new(_window.Session,_window.First,_window.Last,[.. _marks],_signals);

    private void Display()
    {
        Editor.Header = T($"手动记录串流表现 · {_marks.Count}/8",$"Manual stream observations · {_marks.Count}/8");
        Saved.ItemsSource = _marks.Select((m,i) => $"{i+1}. {PeerStream.When(m,_english)} · " +
            PeerStream.Sides(_english)[(int)m.Side]).ToArray();
        Saved.SelectedIndex = _marks.Count-1;
        DeletePanel.Visibility = PreviewText.Visibility = _marks.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        PreviewText.Text = Log() is { } log ? PeerStream.Describe(_window! with { Stream=log },_english) : "";
    }

    internal bool Attach(ExperimentSummary summary,out ExperimentSummary result)
    {
        result = summary;
        if (HasInput || !SameWindow(summary)) return false;
        var log = Log();
        if (log != null && !log.CanAttach(summary,DateTimeOffset.UtcNow)) return false;
        result = summary with { Stream=log };
        return true;
    }
}
