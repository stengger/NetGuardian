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

public partial class PeerInsightsView : UserControl
{
    private sealed record Option(string Label, ExperimentSummary Summary, DetailStatus Details);
    private JournalEntry[]? _rows;
    private ExperimentStore? _store;
    private DiagnosticJournal? _journal;
    private ClipStore? _clips;
    private TrafficJournal? _traffic;
    private DateTimeOffset[] _events = [];
    private int _generation;
    private bool _english, _binding, _saving, _storeReady;
    private string _comparison = "";
    private DateTimeOffset? _pendingMoment;
    private string T(string zh, string en) => _english ? en : zh;

    public PeerInsightsView()
    {
        InitializeComponent();
        StreamNotes.Changed += InputChanged;
        foreach (var choice in new[] { Controller, Host, Screens, Bitrate, Remote, Network, HostNetwork,
                     Proxy, BackgroundLoad, Load, Feeling, Baselines })
            choice.SelectionChanged += (_, _) => InputChanged();
        foreach (var box in new[] { TargetFps, TargetWidth, TargetHeight, CustomBitrate })
            box.TextChanged += (_, _) => InputChanged();
        Section.Collapsed += (_, e) =>
        {
            if (e.OriginalSource != Section || _binding) return;
            _generation++;
            _pendingMoment=null;
            TagSection.Visibility = Visibility.Collapsed;
            ClearResult();
        };
        TagSection.Expanded += async (_,e) =>
        {
            if (e.OriginalSource == TagSection && !_binding && !HasReplay) await RefreshAsync();
        };
        TagSection.Collapsed += (_,e) =>
        {
            if (e.OriginalSource != TagSection) return;
            DismissChange();
            if (!HasReplay) { _generation++; ClearResult(); }
        };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                _pendingMoment=null;
                _generation++;
                ClearResult();
            }
            else if (Section.IsExpanded || !HasReplay && TagSection.IsExpanded) _ = RefreshAsync();
        };
    }

    private bool HasReplay => _rows is { Length: > 0 };

    private void ShowSections()
    {
        Section.Visibility = Inputs.Visibility = Reuse.Visibility = Compare.Visibility =
            HasReplay ? Visibility.Visible : Visibility.Collapsed;
        TagSection.Visibility = !HasReplay || Section.IsExpanded ? Visibility.Visible : Visibility.Collapsed;
        TagSection.Header = HasReplay ? T("保存基准与对照实验", "Save and compare baselines")
            : T("管理匿名基准", "Manage baselines");
        ManageHelp.Visibility = HasReplay ? Visibility.Collapsed : Visibility.Visible;
        ManageHelp.Text = T("回放本机记录时可保存基准。匿名摘要默认保留 7 天，可置顶 8 份。删除摘要不影响原始记录。",
            "Save baselines during local replay. Summaries last 7 days unless pinned (up to 8). Deleting a summary leaves original samples intact.");
    }

    private void ClearResult()
    {
        _storeReady = Save.IsEnabled = Compare.IsEnabled = Copy.IsEnabled = Inputs.IsEnabled = false;
        Legend.Text = Report.Text = Bands.Text = Message.Text = Status.Text = _comparison = "";
        SelectedBaseline.Text = "";
        Reuse.IsEnabled = TogglePin.IsEnabled = RemoveBaseline.IsEnabled = false;
        DismissChange();
        Chart.Display(null, _english);
        AutomationProperties.SetName(Chart, "");
        Baselines.ItemsSource = null;
    }

    internal void Bind(JournalEntry[]? rows, ExperimentStore? store, DiagnosticJournal? journal,
        ClipStore? clips, DateTimeOffset[] events, bool english, TrafficJournal? traffic = null)
    {
        _generation++;
        _binding = true;
        bool same = rows != null && _rows == rows;
        _rows = rows;
        _store = store;
        _journal = journal;
        _clips = clips;
        _traffic = traffic;
        _events = events;
        _english = english;
        _pendingMoment = null;
        StreamNotes.Configure(english,!same);
        ClearResult();
        if (!same) Section.IsExpanded = TagSection.IsExpanded = BandSection.IsExpanded = false;
        BandSection.Header = T("上行分档、探测等待期与协议活动","Upload bands, probe windows and protocol activity");
        ShowSections();
        Visibility = HasReplay ? Visibility.Visible : Visibility.Collapsed;
        Section.Header = T("趋势、反例与诊断报告", "Trends, counterexamples and report");
        Help.Text = T("填写实际设置，一次只改一项。未知可留空。预设仅供输入，代理开关不能证明远控流量路径。后台上传按已核实的同时段填写。匿名摘要最多 64 份，默认 7 天，可置顶 8 份。明细只保留 1 小时。",
            "Record actual settings and vary one at a time. Leave unknowns blank. Presets are examples. Proxy settings do not confirm routing. Only label verified concurrent uploads. Up to 64 summaries for 7 days, including 8 optional pins. Details last 1 hour.");
        RemoveBaseline.Content = T("删除","Delete");
        CancelChange.Content = T("取消","Cancel");
        ConfirmChange.Content = T("确认","Confirm");
        ClearLabels.Content = T("清空条件", "Clear labels");
        Reuse.Content = T("沿用条件", "Reuse settings");
        Reuse.ToolTip = T("仅复制条件，重新填写本次体感。", "Copy settings only. Record your current experience.");
        Save.Content = T("保存匿名基准", "Save baseline");
        Compare.Content = T("与当前对照", "Compare");
        Copy.Content = T("复制脱敏报告", "Copy report");
        AutomationProperties.SetName(Baselines, T("已保存的基准", "Saved baseline"));
        AutomationProperties.SetName(Range, T("回放分析范围", "Report range"));
        void Choices(ComboBox box, string zh, string en, TextBlock? label = null)
        {
            var choices = T(zh, en).Split('|');
            var index = same ? Math.Max(0, box.SelectedIndex) : 0;
            if (label != null) label.Text = choices[0];
            box.ItemsSource = label == null ? choices : choices[1..];
            box.SelectedIndex = index;
        }
        Choices(Range, "整轮记录|末尾 30 秒|末尾 1 分钟|末尾 5 分钟", "Whole session|Last 30 seconds|Last minute|Last 5 minutes");
        const string devices = "|未知|台式机|笔记本|手机 A|手机 B|平板";
        const string endpoints = "|Unknown|Desktop|Laptop|Phone A|Phone B|Tablet";
        Choices(Controller, "控制端" + devices, "Controller" + endpoints, ControllerLabel);
        Choices(Host, "被控端" + devices, "Host" + endpoints, HostLabel);
        Choices(Screens, "屏幕|未知|单屏|双屏", "Screens|Unknown|Single|Dual", ScreensLabel);
        var bitrate = same ? Bitrate.SelectedItem as string : null;
        var custom = same && CustomSelected;
        BitrateLabel.Text = T("目标码率 Mbps", "Target Mbps");
        Bitrate.ItemsSource = new[] { T("未知","Unknown") }
            .Concat(TrialSettings.Presets().Select(n => n.ToString(CultureInfo.InvariantCulture)))
            .Append(T("自定义","Custom")).ToArray();
        if (custom) Bitrate.SelectedIndex = Bitrate.Items.Count-1;
        else if (bitrate != null && Bitrate.Items.Contains(bitrate)) Bitrate.SelectedItem = bitrate;
        else Bitrate.SelectedIndex = 0;
        CustomLabel.Text = "1–1000 Mbps";
        TargetFpsLabel.Text = T("目标帧率 fps","Target FPS");
        ResolutionLabel.Text = T("目标分辨率 · 宽 × 高","Target pixels · W × H");
        AutomationProperties.SetName(TargetWidth,T("目标像素宽度","Target width in pixels"));
        AutomationProperties.SetName(TargetHeight,T("目标像素高度","Target height in pixels"));
        if (!same) TargetFps.Text = TargetWidth.Text = TargetHeight.Text = CustomBitrate.Text = "";
        Choices(Remote, "远控|未知|UU|无界趣联|其他", "Remote|Unknown|UU|Wujie|Other", RemoteLabel);
        Choices(Network, "控制端网络|未知|有线|无线|移动网络", "Controller network|Unknown|Wired|Wi-Fi|Cellular", NetworkLabel);
        Choices(HostNetwork, "被控端网络|未知|有线|无线|移动网络", "Host network|Unknown|Wired|Wi-Fi|Cellular", HostNetworkLabel);
        Choices(Proxy, "代理设置|未知|已关|已开", "Proxy setting|Unknown|Off|On", ProxyLabel);
        Choices(BackgroundLoad, "同期后台上传|未知|无明显上传|有上传", "Background upload|Unknown|None apparent|Uploading", BackgroundLoadLabel);
        Choices(Load, "负载|未知|游戏|视频|桌面|游戏和视频", "Workload|Unknown|Game|Video|Desktop|Game + video", LoadLabel);
        Choices(Feeling, "体感|未知|流畅|卡顿|时好时坏", "Experience|Unknown|Smooth|Stutter|Mixed", FeelingLabel);
        _binding = false;
        InputChanged();
        if (same && Section.IsExpanded && IsVisible) _ = RefreshAsync();
    }

    private bool CustomSelected => Bitrate.Items.Count > 0 && Bitrate.SelectedIndex == Bitrate.Items.Count - 1;

    private void ClearComparison()
    {
        if (_comparison.Length > 0 && Chart.Line is { } line)
        {
            Report.Text = PeerInsights.Overview(line,_english);
            AutomationProperties.SetName(Chart,PeerInsights.Report(line,_english));
        }
        Message.Text = _comparison = "";
    }

    private void InputChanged()
    {
        if (_binding) return;
        CustomPanel.Visibility = CustomSelected ? Visibility.Visible : Visibility.Collapsed;
        ClearComparison();
        DismissChange();
        ShowBaseline();
    }

    private static bool Number(string? text, int maximum, out int value) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= 1 && value <= maximum;

    private ExperimentLabels? Labels()
    {
        int bitrate = 0, fps = 0, width = 0, height = 0;
        if (Bitrate.SelectedIndex != 0 && !Number(CustomSelected ? CustomBitrate.Text : Bitrate.SelectedItem as string,1000,out bitrate) ||
            TargetFps.Text.Length != 0 && !Number(TargetFps.Text,1000,out fps))
        {
            Message.Text = T("码率、帧率请填 1–1000 的整数，未知码率请选择“未知”。",
                "Use whole numbers from 1 to 1000 for Mbps and FPS. Select Unknown for an unknown bitrate.");
            return null;
        }
        if ((TargetWidth.Text.Length != 0 || TargetHeight.Text.Length != 0) &&
            (!Number(TargetWidth.Text,16384,out width) || !Number(TargetHeight.Text,16384,out height)))
        {
            Message.Text = T("宽和高都填 1–16384 的像素整数，或同时留空。",
                "Use whole pixels from 1 to 16384 for both dimensions, or leave both blank.");
            return null;
        }
        return new((Endpoint)Controller.SelectedIndex,(Endpoint)Host.SelectedIndex,(ScreenCount)Screens.SelectedIndex,
            bitrate,(RemoteCategory)Remote.SelectedIndex,(LinkCategory)Network.SelectedIndex,
            (Workload)Load.SelectedIndex,(Experience)Feeling.SelectedIndex)
        {
            Settings = new(fps == 0 ? null : fps,(ProxyCondition)Proxy.SelectedIndex,
                width == 0 ? null : new(width,height),(LinkCategory)HostNetwork.SelectedIndex,
                (Core.PeerDiagnostics.BackgroundLoad)BackgroundLoad.SelectedIndex)
        };
    }

    private void ClearLabelsClick(object sender, RoutedEventArgs e) => ApplyLabels(ExperimentLabels.Empty);

    private void ReuseClick(object sender, RoutedEventArgs e)
    {
        if (Baselines.SelectedItem is Option item) ApplyLabels(item.Summary.Labels);
    }

    private void ApplyLabels(ExperimentLabels labels)
    {
        _binding = true;
        var settings = labels.Settings;
        Controller.SelectedIndex = (int)labels.Controller;
        Host.SelectedIndex = (int)labels.Host;
        Network.SelectedIndex = settings == null ? 0 : (int)labels.Network;
        HostNetwork.SelectedIndex = (int)(settings?.HostNetwork ?? 0);
        Proxy.SelectedIndex = (int)(settings?.Proxy ?? 0);
        BackgroundLoad.SelectedIndex = (int)(settings?.Background ?? 0);
        Remote.SelectedIndex = (int)labels.Remote;
        Load.SelectedIndex = (int)labels.Load;
        Screens.SelectedIndex = (int)labels.Screens;
        Feeling.SelectedIndex = 0;
        var value = labels.BitrateMbps.ToString(CultureInfo.InvariantCulture);
        var custom = labels.BitrateMbps > 0 && !Bitrate.Items.Contains(value);
        if (custom || labels.BitrateMbps == 0) Bitrate.SelectedIndex = custom ? Bitrate.Items.Count-1 : 0;
        else Bitrate.SelectedItem = value;
        CustomBitrate.Text = custom ? value : "";
        TargetFps.Text = settings?.TargetFps?.ToString(CultureInfo.InvariantCulture) ?? "";
        TargetWidth.Text = settings?.Resolution?.Width.ToString(CultureInfo.InvariantCulture) ?? "";
        TargetHeight.Text = settings?.Resolution?.Height.ToString(CultureInfo.InvariantCulture) ?? "";
        _binding = false;
        InputChanged();
    }
    private async void ExpandedSection(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource != Section || _binding) return;
        TagSection.Visibility = Visibility.Visible;
        await RefreshAsync();
    }

    private async void ChangeRange(object sender, SelectionChangedEventArgs e)
    {
        if (!_binding && Section.IsExpanded)
        {
            _pendingMoment = null;
            StreamNotes.Configure(_english,true);
            await RefreshAsync();
        }
    }

    private static bool Unavailable(Exception e) => e is IOException or UnauthorizedAccessException or
        InvalidDataException or System.Text.Json.JsonException or ArgumentException or System.Security.SecurityException;

    private async Task RefreshAsync()
    {
        if (_binding || _store is not { } store || _journal is not { } journal) return;
        if (_rows is not { Length: > 0 } rows || rows[^1].Frame.Local.At <= DateTimeOffset.UtcNow.AddHours(-1))
        {
            if (HasReplay)
            {
                _rows = null;
                Section.IsExpanded = false;
                ShowSections();
                ManageHelp.Text = T("本轮明细已过期。仍可管理已保存的摘要。","This replay expired. You can still manage saved summaries.");
            }
            await RefreshBaselinesAsync(store,journal);
            return;
        }
        var gen = ++_generation;
        var items = Range.SelectedIndex switch { 1 => 30, 2 => 60, 3 => 300, _ => 3600 };
        var columns = (int)Math.Clamp(ActualWidth - 240, 80, 1024);
        var events = _events;
        var clips = _clips;
        var traffic = _traffic;
        ClearResult();
        Status.Text = T("正在核对记录…", "Checking history…");
        try
        {
            var result = await Task.Run(() =>
            {
                var now = DateTimeOffset.UtcNow;
                var first = rows[^1].Frame.Local.At.AddSeconds(-items);
                var selected = rows.Where(r => r.Frame.Local.At > first && r.Frame.Local.At > now.AddHours(-1)).ToArray();
                if (selected.Length == 0) throw new InvalidDataException();
                var marks = (clips?.ReadOnlyHistory() ?? []).Select(f => f.Name.Split('-').ElementAtOrDefault(1))
                    .Where(s => long.TryParse(s, out var ticks) && ticks > 0 && ticks <= DateTime.MaxValue.Ticks)
                    .Select(s => new DateTimeOffset(long.Parse(s!, CultureInfo.InvariantCulture), TimeSpan.Zero)).ToArray();
                var line = PeerInsights.Timeline(selected, columns, marks, events, traffic);
                var signals = StreamSignals.From(line,selected);
                try
                {
                    return (Line: line, Signals: signals, Rows: selected, Items: ReadBaselines(store,journal,now), Failed: false);
                }
                catch (Exception e) when (Unavailable(e))
                { return (Line: line, Signals: signals, Rows: selected, Items: Array.Empty<(ExperimentSummary Item, DetailStatus Details)>(), Failed: true); }
            });
            if (gen != _generation) return;
            Chart.Display(result.Line, _english);
            StreamNotes.SetWindow(result.Line.Summary,result.Signals,result.Rows);
            Inputs.IsEnabled = !_saving;
            Legend.Text = T("各行刻度独立，断线表示缺测或换出口。虚线为标记，竖实线为系统事件，顶部粗线为测速。",
                "Rows use independent scales. Gaps or route changes break lines. Dashed marks · Solid events · Top bar for speed tests.");
            Report.Text = PeerInsights.Overview(result.Line, _english);
            Bands.Text = PeerInsights.Bands(result.Line,_english);
            AutomationProperties.SetName(Chart, PeerInsights.Report(result.Line,_english));
            Copy.IsEnabled = true;
            _storeReady = !result.Failed;
            Save.IsEnabled = _storeReady && !_saving;
            Status.Text = result.Failed ? T("无法读取已存基准", "Baselines unavailable") : "";
            DisplayOptions(result.Items);
            ShowMoment();
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            if (gen == _generation)
            {
                _pendingMoment=null;
                Status.Text = T("记录已过期或不可用", "History expired or unavailable");
            }
        }
    }

    internal void RecordStreamAt(DateTimeOffset moment)
    {
        if (!HasReplay || !IsVisible || _saving) return;
        _pendingMoment = moment;
        Section.IsExpanded = TagSection.IsExpanded = true;
        if (Chart.Line != null) ShowMoment();
    }

    private void ShowMoment()
    {
        if (_pendingMoment is not { } at || !Section.IsExpanded || !TagSection.IsExpanded) return;
        _pendingMoment = null;
        StreamNotes.SetMoment(at);
        var request = _generation;
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (request != _generation || !StreamNotes.IsVisible || !StreamNotes.Editor.IsExpanded) return;
            PeerDiagnosticsView.FocusReplayField(this,StreamNotes,StreamNotes.Side);
        },System.Windows.Threading.DispatcherPriority.Background);
    }

    private ExperimentSummary? CurrentExperiment(DiagnosticTimeline line)
    {
        if (Labels() is not { } labels) return null;
        if (StreamNotes.Attach(line.Summary with { Labels = labels },out var result)) return result;
        Message.Text = StreamNotes.HasInput
            ? T("请先加入或清空尚未提交的串流观察。","Add or clear the pending stream observation first.")
            : T("选区已过期或已切换，请刷新记录。","Window expired or changed. Refresh history.");
        StreamNotes.Editor.IsExpanded = true;
        Message.BringIntoView();
        return null;
    }

    private async void SaveClick(object sender, RoutedEventArgs e)
    {
        if (!_storeReady || _saving || _store is not { } store || Chart.Line is not { } line) return;
        if (CurrentExperiment(line) is not { } experiment) return;
        var summary = experiment with { Id = Guid.NewGuid() };
        var gen = _generation;
        DismissChange();
        SetBusy(true);
        try
        {
            await Task.Run(() => store.Save(summary));
            if (gen != _generation) return;
            await RefreshAsync();
            if (gen + 1 == _generation)
            {
                var saved = Select(summary.Id);
                Message.Text = saved == summary ? T("已保存并核对匿名摘要。", "Anonymous summary saved and verified.") :
                    T("无法核对已保存的摘要。请刷新。","Could not verify the saved summary. Refresh history.");
            }
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            if (gen == _generation) Message.Text = ex is ExperimentLimitException
                ? T("摘要或串流观察已达存储上限（64 份或 256 KiB）。请先删除不需要的摘要。",
                    "Storage limit reached (64 summaries or 256 KiB). Remove an unwanted summary first.")
                : T("无法确认保存，请检查本机记录。", "Save unconfirmed. Check local history.");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void CompareClick(object sender, RoutedEventArgs e)
    {
        if (Baselines.SelectedItem is not Option selected || Chart.Line is not { } line) return;
        ClearComparison();
        var a = selected.Summary;
        if (!a.Visible(DateTimeOffset.UtcNow)) { Message.Text = T("基准已过期或时间有误", "Baseline expired or clock changed"); return; }
        if (line.Summary.First <= DateTimeOffset.UtcNow.AddHours(-1))
        {
            Message.Text = T("回放明细已过期，请刷新记录。", "Replay expired. Refresh history.");
            return;
        }
        if (CurrentExperiment(line) is not { } b) return;
        var saved = Baselines.Items.Cast<Option>().Select(o => o.Summary).Where(s => s.Visible(DateTimeOffset.UtcNow)).ToArray();
        Message.Text = _comparison = PeerInsights.Comparison(a,b,saved,_english);
        Report.Text = PeerInsights.Overview(line,_english,includeNext:false);
        AutomationProperties.SetName(Chart,Report.Text+"\n\n"+Bands.Text);
    }

    internal string? ExportReport()
    {
        if (Chart.Line == null || Report.Text.Length == 0) return null;
        var text = Report.Text + "\n\n" + Bands.Text;
        if (_comparison.Length != 0) return text + "\n\n" + _comparison;
        if (!TagSection.IsExpanded && !StreamNotes.HasNotes && !StreamNotes.HasInput) return text;
        if (StreamNotes.HasInput) TagSection.IsExpanded = true;
        if (CurrentExperiment(Chart.Line) is not { } current) return null;
        return text + "\n\n" + T("当前实验   ","Current experiment   ") + PeerInsights.Conditions(current.Labels,_english) +
            "\n" + PeerStream.Describe(current,_english);
    }
    private void CopyClick(object sender, RoutedEventArgs e)
    {
        if (Report.Text.Length == 0) return;
        if (ExportReport() is not { } report) return;
        try { Clipboard.SetText(report); Status.Text = T("已复制", "Copied"); }
        catch (System.Runtime.InteropServices.COMException) { Status.Text = T("剪贴板正忙", "Clipboard busy"); }
    }
}
