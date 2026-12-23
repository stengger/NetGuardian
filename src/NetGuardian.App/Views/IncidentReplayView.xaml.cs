using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Models;

namespace NetGuardian.App.Views;

public partial class IncidentReplayView : UserControl
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1.6) };
    private IReadOnlyList<IncidentStep> _steps = [];
    private IncidentSummary? _snapshot;
    private bool _english;
    private bool _updating;
    private bool IsDrill => _snapshot is null || SourcePicker.SelectedIndex > 0;
    internal event EventHandler? Closed;
    internal bool IsPlaying => _timer.IsEnabled;
    private string T(string zh, string en) => _english ? en : zh;

    public IncidentReplayView()
    {
        InitializeComponent();
        _timer.Tick += (_, _) => SelectStep(Track.SelectedIndex + 1);
        IsVisibleChanged += (_, _) => { if (!IsVisible) Stop(); };
        Unloaded += (_, _) => Stop();
        Details.SizeChanged += (_, _) =>
        {
            var stacked = Details.ActualWidth < 640;
            TrackWidth.Width = new GridLength(stacked ? 0 : 2, GridUnitType.Star);
            Grid.SetColumn(TrackCard, stacked ? 1 : 0);
            Grid.SetRow(TrackCard, stacked ? 1 : 0);
            TrackCard.Margin = stacked ? new Thickness(0, 10, 0, 0) : new Thickness(0, 0, 12, 0);
        };
    }

    internal void Open(IncidentSummary? incident, bool english)
    {
        Stop();
        // 固定打开时的快照，后台轮询不能将播放位置切换到另一场故障。
        _snapshot = incident is { Steps.Count: > 0 } ? incident : null;
        _english = english;
        _updating = true;
        try
        {
            var choices = new List<string>();
            if (_snapshot != null) choices.Add(T("所选故障 · 历史快照", "Incident snapshot"));
            choices.AddRange([T("演练 · DNS 缓存异常", "Drill · DNS cache"), T("演练 · 主网上游异常", "Drill · Upstream outage"),
                T("演练 · 短时波动", "Drill · Brief outage"), T("演练 · 双网失联", "Drill · Both networks down")]);
            SourcePicker.ItemsSource = choices;
            SourcePicker.SelectedIndex = 0;
            StrategyHint.Text = T("选择下方策略，回放预设结果与用时", "Select a strategy to replay its scripted outcome and timing");
            Back.Content = T("返回概览", "Back");
            TrackLabel.Text = T("事件序列", "Events");
            Previous.Content = T("上一步", "Previous");
            Next.Content = T("下一步", "Next");
            AdviceLabel.Text = T("研判建议", "What to check");
            Legend.Text = T("仅显示本步证据  ·  成功数 / 探测数  ·  成功样本平均耗时", "Current step only  ·  Passed / tested  ·  Mean latency of successful probes");
            AutomationProperties.SetName(Seek, T("回放进度", "Playback position"));
            AutomationProperties.SetName(SourcePicker, T("回放来源", "Replay source"));
            AutomationProperties.SetName(ActionPicker, T("模拟策略", "Simulated action"));
        }
        finally { _updating = false; }
        ChangeSource();
    }

    private void SourceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_updating) ChangeSource();
    }

    private sealed record Strategy(string Label, string Outcome, ReplayTone Tone, IReadOnlyList<IncidentStep> Steps);

    private void ChangeSource()
    {
        Stop();
        StrategyHint.Visibility = ActionPicker.Visibility = IsDrill ? Visibility.Visible : Visibility.Collapsed;
        if (IsDrill)
        {
            var scenario = (DrillScenario)(SourcePicker.SelectedIndex - (_snapshot is null ? 0 : 1));
            var selected = Math.Max(0, ActionPicker.SelectedIndex);
            _updating = true;
            try
            {
                ActionPicker.ItemsSource = Enum.GetValues<DrillAction>().Select(action =>
                {
                    var label = action switch
                    {
                        DrillAction.Switch => T("切换备用网", "Try backup"),
                        DrillAction.Flush => T("刷新 DNS 缓存", "Flush DNS cache"),
                        _ => T("等待复测", "Wait and retest")
                    };
                    var path = IncidentDrill.Build(scenario, action);
                    var last = path[^1];
                    var ok = last.Kind == IncidentStepKind.PublicVerified;
                    var result = ok ? T("公网通过", "Verified") : T("仍未通过", "Still offline");
                    return new Strategy(label, $"{last.Target}  ·  {(last.At - path[0].At).TotalSeconds:F0} s  ·  {result}",
                        ok ? ReplayTone.Healthy : ReplayTone.Danger, path);
                }).ToArray();
                ActionPicker.SelectedIndex = selected;
            }
            finally { _updating = false; }
        }
        LoadSteps();
    }

    private void ActionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_updating && ActionPicker.SelectedItem is Strategy) LoadSteps();
    }

    private void LoadSteps()
    {
        Stop();
        _steps = IsDrill ? ((Strategy)ActionPicker.SelectedItem).Steps : _snapshot!.Steps;
        SourceLabel.Text = IsDrill ? T("离线演练 · 虚构数据，不操作本机网络", "Offline drill · Synthetic data, no network changes")
            : T("历史快照 · ", "Snapshot · ") + $"{_snapshot!.StartedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}" +
              (_snapshot.HasObservationGap ? T(" · 存在观测缺口", " · Observation gap") : "");
        _updating = true;
        try
        {
            Track.ItemsSource = _steps.Select(s => new { Offset = Offset(s), Name = StepLabel(s) }).ToArray();
            Seek.Maximum = _steps.Count - 1;
            Seek.IsEnabled = Play.IsEnabled = _steps.Count > 1;
        }
        finally { _updating = false; }
        SelectStep(0);
        BodyScroll.ScrollToTop();
    }

    private string Offset(IncidentStep step)
    {
        var delta = step.At - _steps[0].At;
        return delta.TotalHours >= 1 ? $"+{(int)delta.TotalHours}:{delta:mm\\:ss}" : $"+{delta:mm\\:ss}";
    }

    private string StepLabel(IncidentStep step) => step.Kind switch
    {
        IncidentStepKind.Failure => T("诊断失败", "Check failed"),
        IncidentStepKind.PublicVerified => T("公网验证通过", "Internet verified"),
        IncidentStepKind.Boundary => T("观测缺口", "Observation gap"),
        IncidentStepKind.WifiAssociated => T("已关联 Wi-Fi", "Wi-Fi associated"),
        IncidentStepKind.SwitchAttempt => T("尝试切网", "Switch requested"),
        IncidentStepKind.ReconnectAttempt => T("尝试重连", "Reconnect requested"),
        IncidentStepKind.RoundStarted => T("开始恢复", "Recovery started"),
        IncidentStepKind.ActionStarted => T("执行操作", "Action started"),
        IncidentStepKind.ActionResult => T("操作结果", "Action result"),
        IncidentStepKind.LegacyRestored => T("旧版恢复记录", "Legacy recovery"),
        _ => T("结果未知", "Inconclusive")
    };

    private void SelectStep(int index)
    {
        if (index < 0 || index >= _steps.Count) { Stop(); return; }
        _updating = true;
        try
        {
            Seek.Value = Track.SelectedIndex = index;
            Track.ScrollIntoView(Track.SelectedItem);
        }
        finally { _updating = false; }
        var step = _steps[index];
        var frame = IncidentReplay.Analyze(step, _english);
        Nodes.ItemsSource = frame.Nodes;
        FindingTitle.Text = frame.Title;
        FindingTitle.SetResourceReference(TextBlock.ForegroundProperty, frame.Tone == ReplayTone.Unknown
            ? "TextFillColorSecondaryBrush" : $"Status{frame.Tone}Brush");
        Advice.Text = frame.Advice;
        Clock.Text = Offset(step);
        Evidence.Text = IsDrill ? $"{step.Target}  ·  {((Strategy)ActionPicker.SelectedItem).Label}  ·  {StepLabel(step)}" : IncidentPresentation.Describe(step, _english);
        Difference.Text = "";
        if (index > 0 && step.Evidence is { Count: > 0 })
        {
            for (var i = index - 1; i >= 0; i--)
            {
                var previous = _steps[i];
                if (previous.Kind == IncidentStepKind.Boundary || previous.Session != step.Session) break;
                if (previous.Evidence is not { Count: > 0 }) continue;
                var before = IncidentReplay.Analyze(previous, _english);
                var changes = before.Nodes.Zip(frame.Nodes)
                    .Where(pair => pair.First.Tone != ReplayTone.Unknown && pair.Second.Tone != ReplayTone.Unknown &&
                        pair.First.Status != pair.Second.Status)
                    .Select(pair => $"{pair.First.Name}  {pair.First.Status} → {pair.Second.Status}");
                var summary = string.Join("  ·  ", changes);
                if (summary.Length > 0) Difference.Text = T("对比 ", "Compared with ") + Offset(previous) + "   " + summary;
                break;
            }
        }
        Position.Text = $"{index + 1} / {_steps.Count}";
        Previous.IsEnabled = index > 0;
        Next.IsEnabled = index < _steps.Count - 1;
        if (!Next.IsEnabled) Stop();
        UpdatePlayLabel();
    }

    private void TrackChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || Track.SelectedIndex < 0) return;
        Stop();
        SelectStep(Track.SelectedIndex);
    }

    private void SeekChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updating || _steps.Count == 0) return;
        Stop();
        SelectStep((int)Math.Round(e.NewValue));
    }

    private void Move_Click(object sender, RoutedEventArgs e)
    {
        Stop();
        SelectStep(Track.SelectedIndex + (sender == Previous ? -1 : 1));
    }

    private void Play_Click(object sender, RoutedEventArgs e)
    {
        if (IsPlaying) { Stop(); return; }
        if (!Next.IsEnabled) SelectStep(0);
        _timer.Start();
        UpdatePlayLabel();
    }

    private void UpdatePlayLabel() => Play.Content = IsPlaying ? T("暂停", "Pause") :
        !Next.IsEnabled && _steps.Count > 1 ? T("重播", "Replay") : T("播放", "Play");

    private void Stop()
    {
        _timer.Stop();
        UpdatePlayLabel();
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        Stop();
        Closed?.Invoke(this, EventArgs.Empty);
    }
}
