using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using NetGuardian.Core.PeerDiagnostics;
using Frame = NetGuardian.Core.PeerDiagnostics.Frame;

namespace NetGuardian.App.Views;

public partial class PeerDiagnosticsView
{
    private WitnessReplay? _witness;
    private WitnessRow[] _witnessRows = [];
    private CancellationTokenSource? _witnessImport;
    private bool _witnessBinding;
    private int _offsetMs;
    internal Func<string?>? PickWitness { get; set; }
    internal Func<Clip, string, MachineRole, CancellationToken, Task<WitnessReplay>> ReadWitness { get; set; } =
        (main, file, role, token) => Task.Run(() => WitnessReplay.Load(main, file, role, token), token);

    private Frame? CurrentReplayFrame() => _witness == null
        ? _clip?.Frames.ElementAtOrDefault((int)Seek.Value) : _witnessRows.ElementAtOrDefault((int)Seek.Value)?.Original;

    private MachineRole Role => (WitnessRole.SelectedItem as Choice<MachineRole>)?.Value ?? MachineRole.Unknown;

    private string RoleName(MachineRole role) => role switch
    {
        MachineRole.Controller => T("控制端", "Controller"),
        MachineRole.Host => T("被控端", "Host"),
        MachineRole.SameNetwork => T("同网对照机", "Reference"),
        _ => T("未选角色", "No role")
    };

    private void WitnessLabels()
    {
        WitnessPanel.Header = T("三机对照 · 导入同网片段", "Three devices · Import a reference clip");
        WitnessHelp.Text = T("选本机角色，再选同一事件的同网电脑片段。只读它的本机数据，保留原有两端。文件不含机器身份，请核对来源。",
            "Select this device’s role and a clip of the same event from another device on its network. Only local samples are added. Check the source, as clips have no device identity.");
        _witnessBinding = true;
        var role = Role;
        var options = new Choice<MachineRole>[] {
            new(T("选择本机角色","Choose local role"),MachineRole.Unknown),
            new(T("本机 · 控制端","Local · Controller"),MachineRole.Controller),
            new(T("本机 · 被控端","Local · Host"),MachineRole.Host) };
        WitnessRole.ItemsSource = options;
        WitnessRole.SelectedItem = options.Single(item => item.Value == role);
        _witnessBinding = false;
        ImportWitness.Content = T("导入同网片段", "Add reference");
        RemoveWitness.Content = T("移除对照", "Remove reference");
        CancelWitness.Content = T("取消", "Cancel");
        WitnessOffsetLabel.Text = T("对照机相对标记偏移（ms）", "Reference shift (ms)");
        ApplyWitnessOffset.Content = T("应用偏移", "Apply");
        ResetWitnessOffset.Content = T("归零", "Reset");
        AutomationProperties.SetName(WitnessOffset, WitnessOffsetLabel.Text);
        AutomationProperties.SetName(WitnessRole,options[0].Label);
        AutomationProperties.SetName(WitnessSelect,T("切换查看的角色","Device to display"));
        UpdateWitnessButtons();
        UpdateWitnessRoles();
    }

    private void UpdateWitnessRoles()
    {
        if (_witness is not { } model) return;
        int index = WitnessSelect.SelectedIndex;
        WitnessSelect.ItemsSource = new[] { RoleName(model.LocalRole) + T(" · 本机"," · Local"),
            RoleName(model.OtherRole) + T(" · 对端"," · Peer"),RoleName(MachineRole.SameNetwork) };
        WitnessSelect.SelectedIndex = index is >= 0 and < 3 ? index : 2;
        WitnessCaution.Text = T("按各自标记对齐。正数将对照机向前移，负数向后移，限 ±86,400,000 ms。只改变显示。关闭回放或离开页面即清除。",
            "Aligned by mark. Positive shifts move the reference earlier, negative shifts later (±86,400,000 ms). Display only. Leaving replay or this page clears it.");
    }

    private void WitnessRoleChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_witnessBinding) return;
        ClearWitness();
        UpdateWitnessButtons();
    }

    private void UpdateWitnessButtons()
    {
        bool loading = _witnessImport != null;
        WitnessRole.IsEnabled = !loading;
        ImportWitness.IsEnabled = !_closed && !loading && Role is MachineRole.Controller or MachineRole.Host;
        CancelWitness.Visibility = Show(loading);
        RemoveWitness.Visibility = WitnessControls.Visibility = WitnessLimits.Visibility = Show(_witness != null);
        WitnessControls.IsEnabled = !loading;
    }

    private string? ChooseWitnessFile()
    {
        var picker = new OpenFileDialog { Filter = "NetGuardian|*.ngclip", CheckFileExists = true,
            Multiselect = false, AddToRecent = false, DereferenceLinks = false, RestoreDirectory = true };
        return picker.ShowDialog(Window.GetWindow(this)) == true ? picker.FileName : null;
    }

    private async void ImportWitnessClick(object sender, RoutedEventArgs e)
    {
        if (_closed || !IsVisible || _compared || _witnessImport != null || _replayRows != null ||
            _clip is not { Kind: not Marker.Rolling } main || Role is not (MachineRole.Controller or MachineRole.Host)) return;
        Pause();
        var role = Role;
        using var gate = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        _witnessImport = gate;
        UpdateWitnessButtons();
        WitnessMessage.Text = "";
        bool Current() => !gate.IsCancellationRequested && !_closed && IsVisible && _witnessImport == gate &&
            ReferenceEquals(main, _clip) && Role == role;
        try
        {
            var file = (PickWitness ?? ChooseWitnessFile)();
            if (!Current() || file == null) return;
            WitnessMessage.Text = T("正在核对片段…", "Checking clip…");
            var replay = await ReadWitness(main,file,role,gate.Token);
            if (!Current()) return;
            WitnessMessage.Text = "";
            SetWitness(replay,0);
        }
        catch (OperationCanceledException) when (gate.IsCancellationRequested) { }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or
            System.Security.SecurityException or System.Text.Json.JsonException or NotSupportedException or
            ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            if (Current()) WitnessMessage.Text = T("导入失败。请选择另一台电脑导出的有效本地 .ngclip 文件。原回放未变。",
                "Import failed. Select a valid local .ngclip from another device. Replay is unchanged.");
        }
        finally
        {
            if (_witnessImport == gate)
            {
                _witnessImport = null;
                UpdateWitnessButtons();
            }
        }
    }

    private void CancelWitnessClick(object sender, RoutedEventArgs e)
    {
        CancelWitnessRead();
        WitnessMessage.Text = T("已取消导入，原回放未变。","Import cancelled. Replay is unchanged.");
        UpdateWitnessButtons();
    }

    private void CancelWitnessRead()
    {
        var gate = _witnessImport;
        _witnessImport = null;
        gate?.Cancel();
    }

    private void RemoveWitnessClick(object sender, RoutedEventArgs e) => ClearWitness();

    private void ClearWitness(bool resetRole = false)
    {
        CancelWitnessRead();
        bool loaded = _witness != null;
        var current = loaded ? CurrentReplayFrame() : null;
        _witness = null;
        _witnessRows = [];
        WitnessText.Text = WitnessTitle.Text = WitnessCoverage.Text = WitnessLimits.Text =
            WitnessMessage.Text = WitnessCaution.Text = "";
        WitnessOffset.Text = "0";
        _offsetMs = 0;
        WitnessSelect.ItemsSource = null;
        if (resetRole)
        {
            _witnessBinding = true;
            WitnessRole.SelectedIndex = 0;
            WitnessPanel.IsExpanded = false;
            _witnessBinding = false;
        }
        UpdateWitnessButtons();
        LayoutWitness();
        if (loaded && _clip != null)
        {
            Pause();
            Seek.Maximum = Math.Max(0,_clip.Frames.Length-1);
            var index = Array.FindIndex(_clip.Frames,f=>ReferenceEquals(f,current));
            Seek.Value = index >= 0 ? index : Seek.Maximum;
            if (!_closed) Render();
        }
    }

    private void ApplyWitnessClick(object sender, RoutedEventArgs e)
    {
        if (_witness == null || _witnessImport != null) return;
        if (!int.TryParse(WitnessOffset.Text,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out int shift)
            || shift is < -86_400_000 or > 86_400_000)
        {
            WitnessMessage.Text = T("请输入 ±86,400,000 以内的整数毫秒。偏移未更改。",
                "Enter whole milliseconds within ±86,400,000. Shift unchanged.");
            return;
        }
        SetWitness(_witness,shift);
    }

    private void WitnessOffsetKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        ApplyWitnessClick(sender,e);
    }

    private void ResetWitnessClick(object sender, RoutedEventArgs e)
    {
        if (_witness != null && _witnessImport == null) SetWitness(_witness,0);
    }

    private void SetWitness(WitnessReplay replay,int shift)
    {
        Pause();
        var current = CurrentReplayFrame();
        var previous = _witnessRows.ElementAtOrDefault((int)Seek.Value)?.Witness;
        _witnessRows = replay.Rows(shift);
        _witness = replay;
        _offsetMs = shift;
        WitnessOffset.Text = shift.ToString(CultureInfo.InvariantCulture);
        WitnessMessage.Text = "";
        UpdateWitnessRoles();
        UpdateWitnessButtons();
        LayoutWitness();
        var index = Array.FindIndex(_witnessRows,r => current != null ? ReferenceEquals(current,r.Original) :
            previous != null && ReferenceEquals(previous,r.Witness));
        Seek.Maximum = _witnessRows.Length - 1;
        Seek.Value = Math.Max(0,index);
        Render();
    }

    private void ReadingColumnsChanged(object sender,SizeChangedEventArgs e) => LayoutWitness();
    private void WitnessColumnChanged(object sender,SelectionChangedEventArgs e) => LayoutWitness();

    private void LayoutWitness()
    {
        if (ReadingColumns == null || WitnessCard == null) return;
        bool compact = _witness != null && ReadingColumns.ActualWidth < 760;
        WitnessSelect.Visibility = Show(compact);
        int selected = Math.Max(0,WitnessSelect.SelectedIndex);
        var widths = ReadingColumns.ColumnDefinitions;
        for (int i=0;i<3;i++)
        {
            var card = i == 0 ? LocalCard : i == 1 ? PeerCard : WitnessCard;
            bool visible = (i < 2 || _witness != null) && (!compact || selected == i);
            card.Visibility = Show(visible);
            widths[i*2].Width = visible ? new GridLength(1,GridUnitType.Star) : new GridLength(0);
            if (i>0) widths[i*2-1].Width = new GridLength(visible && !compact ? 12 : 0);
        }
    }

    private void RenderWitness()
    {
        if (_witness is not { } model || _witnessRows.ElementAtOrDefault((int)Seek.Value) is not { } row) return;
        string Coverage(WitnessStats stats)
        {
            string pairs = stats.PublicPairs > 0 ? $"{stats.BothUnanswered}/{stats.PublicPairs}" : "—";
            string load = stats.ObservedUpload > 0 ? $"{stats.HighUpload}/{stats.ObservedUpload}" : "—";
            string gateway = stats.BothUnanswered > 0 ? $"{stats.GatewayRepliedDuringIssue}/{stats.BothUnanswered}" : "—";
            return T($"全段 · {stats.Samples} 条 · 双公网 × {pairs}\n双 × 时网关应答 {gateway} · 高上传 {load}",
                $"Clip · {stats.Samples} samples · Both × {pairs}\nGW reply on both × {gateway} · High upload {load}");
        }
        string Title(MachineRole role,Reading? sample,string suffix) => RoleName(role) + suffix +
            (sample == null ? "" : $"\n{sample.At.ToLocalTime():MM-dd HH:mm:ss.fff}");
        string Data(Reading? sample) => Metrics(sample) + (sample?.Up is long up ?
            T($"\n上传 {up*8d/1_000_000:0.##} Mbps",$"\nUpload {up*8d/1_000_000:0.##} Mbps") : "");
        LocalTitle.Text = Title(model.LocalRole,row.Original?.Local,T(" · 本机"," · Local"));
        PeerTitle.Text = Title(model.OtherRole,row.Original?.Direct?.Peer,T(" · 对端"," · Peer"));
        WitnessTitle.Text = Title(MachineRole.SameNetwork,row.Witness,"");
        LocalCoverage.Text = Coverage(model.Local);
        PeerCoverage.Text = Coverage(model.Peer);
        WitnessCoverage.Text = Coverage(model.Reference);
        LocalText.Text = Data(row.Original?.Local);
        PeerText.Text = Data(row.Original?.Direct?.Peer);
        WitnessText.Text = Data(row.Witness);
        var relative = row.Original != null ? row.Original.Local.At - model.MainMark :
            row.Witness!.At - model.WitnessMark - TimeSpan.FromMilliseconds(_offsetMs);
        Position.Text = $"{relative.TotalSeconds:+0.###;-0.###;0} s   ·   {Seek.Value+1:0} / {_witnessRows.Length}";
        if (row.Original == null)
        {
            Summary.Text = T("此位置仅有同网对照机记录","Only the reference has a sample here");
            Transport.Text = T("原两端在此位置没有读数。","No original samples here.");
        }
        string shift = _offsetMs.ToString("+0;-0;0",CultureInfo.InvariantCulture);
        var limits = T($"仅相对对照 · 偏移 {shift} ms。片段无独立校时和探测区间，不计算确定重叠。高上传按 ≥10 Mbps 筛选。",
            $"Relative only · Shift {shift} ms. No independent clock or probe intervals. Confirmed overlap unavailable. High upload ≥10 Mbps.");
        if (model.MainPartial) limits += T(" 本机片段不完整。"," Partial local clip.");
        if (model.WitnessPartial) limits += T(" 对照机片段不完整。"," Partial reference clip.");
        if (model.Peer.Samples == 0)
            limits += T($" 缺少{RoleName(model.OtherRole)}，不能排除另一端网络。",
                $" {RoleName(model.OtherRole)} missing. Check the other end’s network too.");
        if (model.Reference.Wireless > 0) limits += T(" 对照机用过无线。"," Reference used Wi-Fi.");
        if (model.Reference.HighUpload > 0) limits += T(" 对照机有高上传。"," Reference had high upload.");
        if (model.Reference.GatewayRepliedDuringIssue > 0 && model.Local.GatewayRepliedDuringIssue > 0)
            limits += T(" 两机各有网关应答而双公网异常的记录，可排查共享路径，仍需检查无线、目标和上游。",
                "Both saw public failures with gateway replies. Check shared paths, Wi-Fi, targets and upstream.");
        WitnessLimits.Text = limits;
    }
}
