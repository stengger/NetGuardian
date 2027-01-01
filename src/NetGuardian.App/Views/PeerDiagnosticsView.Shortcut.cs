using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using NetGuardian.App.Presentation;
using NetGuardian.Core.PeerDiagnostics;

namespace NetGuardian.App.Views;

public partial class PeerDiagnosticsView
{
    internal PeerHotkey Shortcut { get; set; } = new();
    private HwndSource? _keySource;
    private readonly Dictionary<DateTimeOffset, (PeerMarkChannel Channel, Guid Id)> _remoteMarks = new();
    private readonly HashSet<DateTimeOffset> _shortcutMarks = new();

    private void ClearLinkedMarks()
    {
        _remoteMarks.Clear();
        _shortcutMarks.Clear();
        KeyNotice.Text = "";
    }
    internal PeerMarkChannel? MarkChannel => IsSamplingActive && ActiveStatus.Phase == PeerPhase.Connected
        ? _session?.Marks ?? _coordinatedSession?.Marks : null;

    private void ShortcutLabels()
    {
        Shortcuts.Header = T("快捷键与联动标记", "Hotkey and linked marks");
        EnableKey.Content = T("启用全局快捷键", "Enable global hotkey");
        ShareMark.Content = T("允许本次直连双向标记", "Allow linked marks for this connection");
        AutomationProperties.SetName(KeyChoice, T("选择标记快捷键", "Select hotkey"));
        if (KeyChoice.ItemsSource == null)
        {
            KeyChoice.ItemsSource = Enumerable.Range(1,11).Select(i => $"Ctrl + Alt + F{i}").ToArray();
            KeyChoice.SelectedIndex = 7;
        }
        KeyHelp.Text = T("仅本次运行有效。快捷键只在采样时标记。双方同意并对时后，可互发事件编号和时间，各自保存本机片段。重连后需重新同意。",
            "For this run only. Marks require active sampling. With consent and clock sync, send only an event ID and time. Each side saves its own clip. Reconnects require fresh consent.");
    }

    private void ReleaseShortcut()
    {
        Shortcut.Dispose();
        _keySource?.RemoveHook(KeyMessage);
        _keySource = null;
        KeyChoice.IsEnabled = true;
    }

    private void ToggleKey(object sender, RoutedEventArgs e)
    {
        KeyNotice.Text = "";
        if (EnableKey.IsChecked != true) { ReleaseShortcut(); return; }
        if (!_closed && PresentationSource.FromVisual(this) is HwndSource source &&
            KeyChoice.SelectedIndex is >= 0 and < 11 &&
            Shortcut.Enable(source.Handle, (uint)(0x70 + KeyChoice.SelectedIndex), ShortcutMark))
        {
            _keySource = source;
            source.AddHook(KeyMessage);
            KeyChoice.IsEnabled = false;
            return;
        }
        EnableKey.IsChecked = false;
        KeyNotice.Text = T("快捷键不可用，请换一个组合。", "Hotkey unavailable. Choose another combination.");
    }

    private nint KeyMessage(nint window, int message, nint id, nint data, ref bool handled)
    {
        if (_keySource?.Handle == window && Shortcut.Accept(message, id, Environment.TickCount64)) handled = true;
        return 0;
    }

    private bool ShortcutMark()
    {
        var now = DateTimeOffset.UtcNow;
        if (!IsSamplingActive || _recorder.Latest is not { } sample ||
            (now - sample.Local.At).Duration().TotalSeconds > 3 || !MarkNow(Marker.Stutter, now))
        {
            KeyNotice.Text = T("未标记，请确认采样状态和待保存队列。", "Not marked. Check sampling and pending clips.");
            return false;
        }
        _shortcutMarks.Add(now);
        bool paired = MarkChannel?.TrySend(now) == true;
        KeyNotice.Text = paired ? T("本机待保存，已请求联动。", "Local clip pending. Linked mark requested.") :
            T("仅标记本机，等待保存。", "Local mark only. Save pending.");
        return true;
    }

    private void ShareMarkChanged(object sender, RoutedEventArgs e)
    {
        if (ShareMark.IsChecked != true) _remoteMarks.Clear();
        if ((_session?.Marks ?? _coordinatedSession?.Marks) is { } channel)
            channel.Consent = ShareMark.IsChecked == true && channel == MarkChannel;
    }

    private void RenderShortcut()
    {
        var channel = MarkChannel;
        ShareMark.IsEnabled = channel?.Available == true;
        if (channel?.Consent != true) ShareMark.IsChecked = false;
        // 第二次按键可能只标记本机。显示联动请求时间，以免上一条的迟到回执看似确认了新标记。
        var request = channel?.LastRequest;
        LinkNotice.Text = request?.State switch
        {
            MarkProgress.Queued => T("联动请求待发送", "Linked mark queued"),
            MarkProgress.Sent => T("已发出，尚未确认收到", "Sent. Receipt unconfirmed."),
            MarkProgress.Received => T("对端已收到，尚未确认保存", "Peer received the mark. Save unconfirmed."),
            MarkProgress.Expired => T("联动已过期，未确认对端保存", "Linked mark expired. Peer save unconfirmed."),
            MarkProgress.Saved => T("对端已保存并核对片段", "Peer saved and verified the clip."),
            _ when channel?.Ready == true => T("已允许双向标记", "Linked marks enabled"),
            _ when channel?.Consent == true => T("等待对端同意或直连对时", "Waiting for peer consent or clock sync"),
            _ => ""
        };
        if (request is { State: not MarkProgress.None, At: { } at })
            LinkNotice.Text += $" · {at.ToLocalTime():HH:mm:ss}";
    }

    private void ReceiveLinkedMark()
    {
        var now = DateTimeOffset.UtcNow;
        if (MarkChannel is not { Ready: true } channel || _recorder.Latest is not { } sample ||
            (now - sample.Local.At).Duration().TotalSeconds > 3 || _recorder.Pending + _unsaved.Count >= 12 ||
            channel.Take(now) is not { } mark) return;
        if (MarkNow(Marker.PeerStutter, mark.At))
        {
            if (_remoteMarks.Count >= 12) _remoteMarks.Remove(_remoteMarks.Keys.Min());
            _remoteMarks[mark.At] = (channel, mark.Id);
        }
    }

    private int _verifiedClips, _partialClips, _unverifiedClips, _olderClips;

    private void ShowWriteOutcome()
    {
        var total = _verifiedClips + _unverifiedClips;
        WriteOutcome.Text = total == 0 ? "" :
            T($"累计写入 {total} 个片段 · 已核对 {_verifiedClips} 个", $"Clips written: {total} · Verified: {_verifiedClips}") +
            (_partialClips > 0 ? T($"（含 {_partialClips} 个不完整片段）", $" ({_partialClips} partial)") : "") +
            (_unverifiedClips > 0 ? T($" · 未能核对 {_unverifiedClips} 个", $" · Unverified: {_unverifiedClips}") : "") +
            (_olderClips > 0 ? T($" · 含先前采样 {_olderClips} 个", $" · Earlier sessions: {_olderClips}") : "");
        WriteOutcome.SetResourceReference(TextBlock.ForegroundProperty, _unverifiedClips > 0
            ? "StatusWarningBrush" : "TextFillColorSecondaryBrush");
    }

    private void ClipWritten(Clip clip, int generation, bool verified)
    {
        // 旧轮次积压的片段也要核对并计数，但不能触发当前轮次的快捷键或对端回执。
        if (verified)
        {
            _verifiedClips++;
            if (!clip.Complete) _partialClips++;
        }
        else _unverifiedClips++;
        if (generation != _samplingGeneration) _olderClips++;
        ShowWriteOutcome();
        if (generation != _samplingGeneration) return;
        if (clip.Kind == Marker.PeerStutter && _remoteMarks.Remove(clip.At, out var request) &&
            MarkChannel == request.Channel)
            request.Channel.Confirm(request.Id, verified);
        if (clip.Kind == Marker.Stutter && _shortcutMarks.Remove(clip.At))
        {
            KeyNotice.Text = !verified ? T("未能确认本机保存", "Local save unconfirmed") :
                clip.Complete ? T("本机已保存并核对片段", "Local clip saved and verified") :
                T("本机已保存并核对，片段不完整", "Local clip saved and verified. Partial clip.");
            KeyNotice.Text += $" · {clip.At.ToLocalTime():HH:mm:ss}";
            if (_shortcutMarks.Count > 0)
                KeyNotice.Text += T($" · 另有 {_shortcutMarks.Count} 条待核对", $" · {_shortcutMarks.Count} more pending");
        }
    }
}
