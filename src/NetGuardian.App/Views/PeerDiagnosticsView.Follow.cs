using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Threading;
using NetGuardian.App.Presentation;
using NetGuardian.Core.PeerDiagnostics;

namespace NetGuardian.App.Views;

public partial class PeerDiagnosticsView
{
    internal readonly record struct FollowObservation(AppInstance[] Instances, bool Inaccessible);
    private enum StopReason { Manual, TimeLimit, WindowClosed, Interrupted }
    private StopReason? _lastFollowStop;
    private static readonly int[] Minutes = [5, 15, 30, 60];
    private readonly PeerAppTrigger _followRule = new();
    private readonly DispatcherTimer _followTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private int _followGeneration;
    private string? _targetPath;
    private bool _applicationOwned;
    private AppInstance[] _observed = [];
    internal bool FollowBusy { get; private set; }
    internal bool FollowRunning => _followTimer.IsEnabled;
    internal Func<long> FollowClock { get; set; } = () => Environment.TickCount64;
    internal Func<AppInstance, string?> ResolveTarget { get; set; } = ResolveApplication;
    internal Func<string, FollowObservation> FindTarget { get; set; } = FindApplications;

    internal SamplingOwner Owner => _connection != null ? SamplingOwner.Paired :
        !IsSamplingActive ? SamplingOwner.None : _mcpOwner != null ? SamplingOwner.Mcp :
        _applicationOwned ? SamplingOwner.Application : SamplingOwner.Manual;

    internal void SetApplicationChoices(IEnumerable<(string Label, AppInstance Key)> choices)
    {
        var previous = (Apps.SelectedItem as Choice<AppInstance?>)?.Value;
        Apps.ItemsSource = choices.OrderBy(c => c.Label).Select(c => new Choice<AppInstance?>(c.Label, c.Key))
            .Prepend(new(T("不跟踪应用", "No app"), null)).ToArray();
        // 仅保留同一进程实例，不能把复用的进程号当作原应用。
        Apps.SelectedItem = Apps.Items.Cast<Choice<AppInstance?>>().FirstOrDefault(c => c.Value == previous)
            ?? Apps.Items[0];
    }

    private void FollowLabels()
    {
        FollowApp.Content = T("跟随所选应用自动采样", "Sample while this app is open");
        var choice = FollowDuration.SelectedIndex;
        FollowDuration.ItemsSource = Minutes.Select(m => T($"每次 {m} 分钟", $"Up to {m} min")).ToArray();
        FollowDuration.SelectedIndex = choice < 0 ? 1 : choice;
        AutomationProperties.SetName(FollowDuration, T("每次采样时限", "Sampling limit"));
        FollowHelp.Text = T("仅本次运行。开启后，有窗口的同路径应用可启动独立采样并替换上一轮内存记录。窗口关闭或到时停止，手动停止后须重新打开应用。",
            "For this run. A window from the same executable starts local sampling and replaces the last in-memory session. Stops when the window closes or time runs out. After a manual stop, reopen the app.");
    }

    private static bool CannotInspect(Exception ex) => ex is InvalidOperationException or ArgumentException
        or UnauthorizedAccessException or IOException or Win32Exception or NotSupportedException or System.Security.SecurityException;

    private static string? ResolveApplication(AppInstance key)
    {
        using var app = Process.GetProcessById(key.Pid);
        using var current = Process.GetCurrentProcess();
        return app.Id != current.Id && app.SessionId == current.SessionId &&
            app.StartTime.ToUniversalTime().Ticks == key.CreatedUtcTicks && app.MainWindowHandle != IntPtr.Zero
            ? app.MainModule?.FileName : null;
    }

    private static FollowObservation FindApplications(string path)
    {
        var result = new List<AppInstance>();
        bool inaccessible = false;
        using var current = Process.GetCurrentProcess();
        int session = current.SessionId;
        foreach (var app in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(path)))
        {
            using (app)
            {
                try
                {
                    if (app.Id == Environment.ProcessId || app.SessionId != session || app.MainWindowHandle == IntPtr.Zero ||
                        !string.Equals(app.MainModule?.FileName, path, StringComparison.OrdinalIgnoreCase)) continue;
                    result.Add(new(app.Id, app.StartTime.ToUniversalTime().Ticks));
                }
                catch (Exception ex) when (CannotInspect(ex))
                {
                    if (ex is UnauthorizedAccessException or System.Security.SecurityException or Win32Exception { NativeErrorCode: 5 })
                        inaccessible = true;
                }
            }
        }
        return new(result.OrderByDescending(a => a.CreatedUtcTicks).ToArray(), inaccessible);
    }

    private async void FollowChanged(object sender, RoutedEventArgs e)
    {
        var generation = ++_followGeneration;
        _lastFollowStop = null;
        FollowNotice.Text = "";
        if (FollowApp.IsChecked != true)
        {
            _followTimer.Stop();
            _targetPath = null;
            _observed = [];
            if (_followRule.Disable(Owner) == TriggerDecision.Stop) StopMonitoring();
            Render();
            return;
        }
        Render();
        var selected = (Apps.SelectedItem as Choice<AppInstance?>)?.Value;
        string? path = null;
        if (selected is { } key && Owner == SamplingOwner.None)
        {
            try { path = await Task.Run(() => ResolveTarget(key)); }
            catch (Exception ex) when (CannotInspect(ex)) { }
        }
        if (_closed || generation != _followGeneration) return;
        if (string.IsNullOrEmpty(path) || Owner != SamplingOwner.None || FollowDuration.SelectedIndex < 0)
        {
            FollowApp.IsChecked = false;
            FollowNotice.Text = T("请在停止采样后刷新并选择一个可读的应用窗口。", "Stop sampling, refresh and choose an accessible app window.");
            return;
        }
        _targetPath = path;
        _followRule.Enable(Minutes[FollowDuration.SelectedIndex] * 60);
        _followTimer.Start();
        await PollFollowAsync();
    }

    private string WaitingMessage() => _lastFollowStop switch
    {
        StopReason.TimeLimit => T("已达到采样时限，等待应用新实例。", "Sampling limit reached. Waiting for a new app instance."),
        StopReason.WindowClosed => T("应用窗口已关闭，等待应用重新打开。", "App window closed. Waiting for the app to reopen."),
        StopReason.Manual => T("已手动停止，等待应用新实例。", "Stopped manually. Waiting for a new app instance."),
        _ => T("等待应用新实例。", "Waiting for a new app instance.")
    };

    private void StopFollowing(StopReason reason)
    {
        if (!_followTimer.IsEnabled) return;
        _followGeneration++;
        if (reason == StopReason.Interrupted && _applicationOwned)
        {
            // 防止故障实例反复触发。用户可以重新开启，不把异常记为手动停止。
            _applicationOwned = false;
            FollowApp.IsChecked = false;
            FollowNotice.Text = T("采样中断，已关闭跟随。检查权限后可重新开启。",
                "Sampling interrupted. Check permissions before re-enabling app sampling.");
            return;
        }
        _followRule.ManualStop(reason == StopReason.WindowClosed ? [] : _observed);
        _lastFollowStop = reason;
        FollowNotice.Text = WaitingMessage();
    }

    // 检查时限无需等待进程查询。停采时旧查询同时失效。
    private bool StopExpiredFollow()
    {
        if (Owner != SamplingOwner.Application || !_followRule.Expired(FollowClock())) return false;
        StopMonitoring(reason: StopReason.TimeLimit);
        return true;
    }

    internal async Task PollFollowAsync()
    {
        if (_closed || !_followTimer.IsEnabled || StopExpiredFollow() || FollowBusy || _targetPath is not { } path) return;
        int generation = _followGeneration;
        FollowBusy = true;
        try
        {
            var (active, inaccessible) = await Task.Run(() => FindTarget(path));
            if (_closed || generation != _followGeneration || StopExpiredFollow()) return;
            if (Owner == SamplingOwner.Application &&
                _followRule.Target is { } current && !active.Contains(current))
            {
                // 自然退出只抑制原实例。不要把短暂并存的新窗口也视为手动停采。
                StopMonitoring(reason: StopReason.WindowClosed);
            }
            _observed = active;
            var action = _followRule.Check(active, FollowClock(), Owner);
            if (action == TriggerDecision.Start && Owner == SamplingOwner.None && _followRule.Target is { } target)
            {
                _lastFollowStop = null;
                StartMonitoring(target);
            }
            else if (action == TriggerDecision.Stop && Owner == SamplingOwner.Application)
                StopMonitoring(reason: StopReason.TimeLimit);
            FollowNotice.Text = Owner switch
            {
                SamplingOwner.Application => T("正在跟随应用。", "Following the selected app."),
                SamplingOwner.None when inaccessible => T("无权读取同名应用，未能确认目标窗口。", "A same-name app is inaccessible. Target window unconfirmed."),
                SamplingOwner.None => WaitingMessage(),
                _ => T("已有其他来源在采样。", "Another source owns sampling.")
            };
        }
        catch (Exception ex) when (CannotInspect(ex))
        {
            if (_closed || generation != _followGeneration) return;
            FollowApp.IsChecked = false;
            FollowNotice.Text = T("无法核实应用，已关闭跟随。", "App unavailable. Automatic sampling disabled.");
        }
        finally { FollowBusy = false; }
    }
}
