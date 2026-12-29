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
    private sealed record Option(string Label, ExperimentSummary Summary);
    private JournalEntry[]? _rows;
    private ExperimentStore? _store;
    private DiagnosticJournal? _journal;
    private ClipStore? _clips;
    private TrafficJournal? _traffic;
    private DateTimeOffset[] _events = [];
    private int _generation;
    private bool _english, _binding, _saving, _canSave;
    private string T(string zh, string en) => _english ? en : zh;

    public PeerInsightsView()
    {
        InitializeComponent();
        foreach (var choice in new[] { Controller, Host, Screens, Bitrate, Remote, Network, Load, Feeling, Baselines })
            choice.SelectionChanged += (_, _) => Message.Text = "";
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                _generation++;
                ClearResult();
            }
            else if (Section.IsExpanded) _ = RefreshAsync();
        };
    }

    private void ClearResult()
    {
        _canSave = Save.IsEnabled = Compare.IsEnabled = Copy.IsEnabled = false;
        Legend.Text = Report.Text = Bands.Text = Message.Text = Status.Text = "";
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
        ClearResult();
        if (!same) Section.IsExpanded = TagSection.IsExpanded = BandSection.IsExpanded = false;
        BandSection.Header = T("上行分档、探测等待期与协议活动","Upload bands, probe windows and protocol activity");
        Visibility = rows is { Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        Section.Header = T("趋势、反例与诊断报告", "Trends, counterexamples and report");
        TagSection.Header = T("保存基准与对照实验", "Save and compare baselines");
        Help.Text = T("选择实际条件，未确认的项目保留未知。只保存匿名摘要，最多 64 份、7 天。每次只改一个条件。",
            "Label known conditions only. Up to 64 anonymous summaries for 7 days. Change one setting at a time.");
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
        Choices(Bitrate, "码率 Mbps|未知|5|10|15|20|25|30|40|50|60|80|100", "Mbps|Unknown|5|10|15|20|25|30|40|50|60|80|100", BitrateLabel);
        Choices(Remote, "远控|未知|UU|无界趣联|其他", "Remote|Unknown|UU|Wujie|Other", RemoteLabel);
        Choices(Network, "网络|未知|有线|无线|移动网络", "Network|Unknown|Wired|Wi-Fi|Cellular", NetworkLabel);
        Choices(Load, "负载|未知|游戏|视频|桌面", "Workload|Unknown|Game|Video|Desktop", LoadLabel);
        Choices(Feeling, "体感|未知|流畅|卡顿|时好时坏", "Experience|Unknown|Smooth|Stutter|Mixed", FeelingLabel);
        _binding = false;
        if (same && Section.IsExpanded && IsVisible) _ = RefreshAsync();
    }

    private ExperimentLabels Labels() => new((Endpoint)Controller.SelectedIndex, (Endpoint)Host.SelectedIndex,
        (ScreenCount)Screens.SelectedIndex, int.TryParse(Bitrate.SelectedItem as string, out var rate) ? rate : 0,
        (RemoteCategory)Remote.SelectedIndex, (LinkCategory)Network.SelectedIndex,
        (Workload)Load.SelectedIndex, (Experience)Feeling.SelectedIndex);

    private async void ExpandedSection(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource == Section) await RefreshAsync();
    }

    private async void ChangeRange(object sender, SelectionChangedEventArgs e)
    {
        if (!_binding && Section.IsExpanded) await RefreshAsync();
    }

    private static bool Unavailable(Exception e) => e is IOException or UnauthorizedAccessException or
        InvalidDataException or System.Text.Json.JsonException or ArgumentException or System.Security.SecurityException;

    private async Task RefreshAsync()
    {
        if (_binding || _rows is not { Length: > 0 } rows || _store is not { } store || _journal is not { } journal) return;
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
                try
                {
                    var stored = store.Read();
                    var latest = stored.Length == 0 ? [] : journal.Snapshot().Rows;
                    return (Line: line, Items: stored.Select(s => (Item: s, Full: s.DetailsAvailable(latest, now))).ToArray(), Failed: false);
                }
                catch (Exception e) when (Unavailable(e))
                { return (Line: line, Items: Array.Empty<(ExperimentSummary Item, bool Full)>(), Failed: true); }
            });
            if (gen != _generation) return;
            Chart.Display(result.Line, _english);
            Legend.Text = T("各行刻度独立，断线表示缺测或换出口。虚线为标记，竖实线为系统事件，顶部粗线为测速。",
                "Rows use independent scales. Gaps or route changes break lines. Dashed marks · Solid events · Top bar for speed tests.");
            Report.Text = PeerInsights.Overview(result.Line, _english);
            Bands.Text = PeerInsights.Bands(result.Line,_english);
            AutomationProperties.SetName(Chart, PeerInsights.Report(result.Line,_english));
            Copy.IsEnabled = true;
            _canSave = !result.Failed;
            Save.IsEnabled = _canSave && !_saving;
            Status.Text = result.Failed ? T("无法读取已存基准", "Baselines unavailable") : "";
            Baselines.ItemsSource = result.Items.Select(pair => new Option(
                $"{pair.Item.First.ToLocalTime():MM-dd HH:mm:ss} · {pair.Item.Count} · " +
                (pair.Full ? T("可回看", "Details") : T("仅摘要", "Summary only")), pair.Item)).ToArray();
            Compare.IsEnabled = result.Items.Length > 0;
            Baselines.SelectedIndex = result.Items.Length > 0 ? 0 : -1;
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            if (gen == _generation) Status.Text = T("记录已过期或不可用", "History expired or unavailable");
        }
    }

    private async void SaveClick(object sender, RoutedEventArgs e)
    {
        if (!_canSave || _saving || _store is not { } store || Chart.Line is not { } line) return;
        var summary = line.Summary with { Id = Guid.NewGuid(), Labels = Labels() };
        var gen = _generation;
        _saving = true;
        Save.IsEnabled = false;
        try
        {
            await Task.Run(() => store.Save(summary));
            if (gen != _generation) return;
            await RefreshAsync();
            if (gen + 1 == _generation && Baselines.SelectedItem is Option selected && selected.Summary == summary)
                Message.Text = T("已保存并核对匿名摘要。", "Anonymous summary saved and verified.");
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            if (gen == _generation) Message.Text = T("无法确认保存，请检查本机记录。", "Save unconfirmed. Check local history.");
        }
        finally
        {
            _saving = false;
            Save.IsEnabled = _canSave && IsVisible;
        }
    }

    private void CompareClick(object sender, RoutedEventArgs e)
    {
        if (Baselines.SelectedItem is not Option selected || Chart.Line is not { } line) return;
        var a = selected.Summary;
        if (a.Expires <= DateTimeOffset.UtcNow) { Message.Text = T("基准已过期", "Baseline expired"); return; }
        if (line.Summary.First <= DateTimeOffset.UtcNow.AddHours(-1))
        {
            Message.Text = T("回放明细已过期，请刷新记录。", "Replay expired. Refresh history.");
            return;
        }
        var b = line.Summary with { Labels = Labels() };
        var result = ExperimentComparison.Compare(a, b);
        static string N(double? value, string unit) => value is { } n ? n.ToString("0.#") + unit : "—";
        string Show(ExperimentSummary s) =>
            $"P95 {N(s.ProbeP95Ms, " ms")}   ·   ↑ {N(s.MeanUpMbps, " Mbps")}   ↓ {N(s.MeanDownMbps, " Mbps")}   ·   " +
            T("整机 CPU ", "System CPU ") + N(s.MeanCpu, "%") + "   " + T("应用 GPU ", "App GPU ") + N(s.MeanGpu, "%") +
            "   ·   " + T("异常 ", "Issues ") + (s.Analysis.IssueRate?.ToString("P1") ?? "—");
        string Conditions(ExperimentLabels labels)
        {
            string Choice(ComboBox box, int index) => (string)box.Items[index];
            return string.Join(" · ", Choice(Controller, (int)labels.Controller) + " → " + Choice(Host, (int)labels.Host),
                Choice(Screens, (int)labels.Screens), labels.BitrateMbps == 0 ? "—" : labels.BitrateMbps + " Mbps",
                Choice(Remote, (int)labels.Remote), Choice(Network, (int)labels.Network), Choice(Load, (int)labels.Load),
                Choice(Feeling, (int)labels.Feeling));
        }
        Message.Text = (result.Controlled ?
            T("单变量对照，差异不能确认因果。", "Single change. Differences do not establish causation.") :
            T("仅描述差异。请核对标签、时长、对端覆盖和对时。", "Descriptive only. Check labels, duration, peer coverage and clock.")) +
            "\n" + T("基准   ", "Baseline   ") + Conditions(a.Labels) + "\n" + Show(a) +
            "\n" + T("当前   ", "Current   ") + Conditions(b.Labels) + "\n" + Show(b);
    }

    private void CopyClick(object sender, RoutedEventArgs e)
    {
        if (Report.Text.Length == 0) return;
        try { Clipboard.SetText(Report.Text + "\n\n" + Bands.Text); Status.Text = T("已复制", "Copied"); }
        catch (System.Runtime.InteropServices.COMException) { Status.Text = T("剪贴板正忙", "Clipboard busy"); }
    }
}
