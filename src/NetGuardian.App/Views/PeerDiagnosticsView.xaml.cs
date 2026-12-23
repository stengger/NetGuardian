using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using NetGuardian.App.Presentation;
using NetGuardian.Core.PeerDiagnostics;
using NetGuardian.Core.Wifi;
using Frame = NetGuardian.Core.PeerDiagnostics.Frame;

namespace NetGuardian.App.Views;

public partial class PeerDiagnosticsView : UserControl
{
    private sealed record Choice<T>(string Label, T Value);
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly DispatcherTimer _play = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Queue<Clip> _unsaved = new();
    internal Func<string[]> LocalAddresses { get; set; } = AvailableAddresses;
    internal Func<Func<Reading, Task>, CancellationToken, Task>? SampleSource { get; set; }
    internal int DirectPort { get; set; } = 48736;
    private IWifiClient? _wifi;
    private DeviceStore? _devices;
    private ClipStore? _history;
    private Recorder _recorder = new();
    private DirectSession? _session;
    private CancellationTokenSource? _monitor, _connection;
    private volatile Reading? _latest;
    private PeerMiniWindow? _mini;
    private Clip? _clip;
    private bool _english, _closed, _compared;
    private string T(string zh, string en) => _english ? en : zh;
    private static Visibility Show(bool yes) => yes ? Visibility.Visible : Visibility.Collapsed;
    private Device? Selected => (Trusted.SelectedItem as Choice<Device>)?.Value;
    private string? SelectedFile => (History.SelectedItem as Choice<string>)?.Value;

    public PeerDiagnosticsView()
    {
        InitializeComponent();
        SetLanguage(false);
        _refresh.Tick += (_, _) => Render();
        _play.Tick += (_, _) =>
        {
            if (Seek.Value < Seek.Maximum) Seek.Value++;
            if (Seek.Value >= Seek.Maximum) Pause();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) { Pause(); return; }
            if (_devices != null)
            {
                Try(LoadDevices);
                Try(LoadHistory);
                Try(LoadAddresses);
            }
            Render();
        };
    }

    internal void Initialize(string path, IWifiClient? wifi)
    {
        _wifi = wifi;
        _devices = new(path);
        _history = new(Path.Combine(path, "clips"));
    }

    public void Shutdown()
    {
        _closed = true;
        StopMonitoring();
        _refresh.Stop();
        _play.Stop();
        _mini?.Close();
    }

    private void Try(Action action)
    {
        Notice.Text = "";
        try { action(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException
            or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException or System.Runtime.InteropServices.COMException
            or ArgumentException or InvalidOperationException or FormatException or NetworkInformationException)
        {
            Notice.Text = T("操作未完成。请检查地址、文件格式或当前用户的读写权限。", "Action failed. Check the address, file format and user permissions.");
        }
    }

    private void MonitorClick(object sender, RoutedEventArgs e)
    {
        if (_monitor == null) StartMonitoring();
        else StopMonitoring();
    }

    private async void StartMonitoring()
    {
        if (_monitor != null || _closed) return;
        Notice.Text = "";
        _recorder = new();
        _latest = null;
        ShowClip(null);
        using var lifetime = new CancellationTokenSource();
        _monitor = lifetime;
        var sampler = new PeerSampler(_wifi, (Apps.SelectedItem as Choice<int?>)?.Value);
        _refresh.Start();
        Render();
        try
        {
            var run = SampleSource ?? sampler.RunAsync;
            await Task.Run(() => run(sample =>
            {
                _latest = sample;
                return Dispatcher.InvokeAsync(() =>
                {
                    if (_monitor != lifetime || _closed) return;
                    var completed = _recorder.Add(new(sample, _session?.Status.Link));
                    if (completed.Length > 0) Persist(completed);
                }, DispatcherPriority.Background, lifetime.Token).Task;
            }, lifetime.Token));
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception)
        {
            if (_monitor != lifetime) return;
            StopMonitoring();
            Notice.Text = T("本机采样中断，请检查系统权限后重试。", "Sampling stopped. Check system permissions and retry.");
        }
    }

    private void StopMonitoring()
    {
        _connection?.Cancel();
        _monitor?.Cancel();
        _monitor = null;
        _latest = null;
        _refresh.Stop();
        Persist(_recorder.Finish());
        Render();
    }

    private void Persist(IEnumerable<Clip> clips)
    {
        foreach (var item in clips)
            if (item.Frames.Length > 0) _unsaved.Enqueue(item);
        if (_unsaved.Count == 0 || _history == null) return;
        Try(() =>
        {
            while (_unsaved.TryPeek(out var clip))
            {
                _history.Save(clip);
                _unsaved.Dequeue();
            }
            LoadHistory();
        });
    }

    private void MarkClick(object sender, RoutedEventArgs e) =>
        MarkNow(sender == Stutter ? Marker.Stutter : (Marker)(OtherEvent.SelectedIndex + 1));

    private void MarkNow(Marker kind)
    {
        if (_monitor == null || _recorder.Latest == null) return;
        if (_unsaved.Count > 0) Persist([]);
        if (_unsaved.Count >= 12 || _recorder.Pending >= 12)
        {
            Notice.Text = T("待保存记录已满，请等待写入或检查目录权限。", "Pending queue full. Wait for writes or check folder permissions.");
            return;
        }
        _recorder.Mark(DateTimeOffset.UtcNow, kind);
        Render();
    }

    private void RefreshClick(object sender, RoutedEventArgs e) => Try(() =>
    {
        var choices = new List<Choice<int?>>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.MainWindowHandle != IntPtr.Zero && process.Id != Environment.ProcessId)
                        choices.Add(new($"{process.ProcessName} · {process.Id}", process.Id));
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }
        Apps.ItemsSource = choices.OrderBy(c => c.Label).Prepend(new(T("不跟踪应用", "No app"), null));
        Apps.SelectedIndex = 0;
    });

    private static string[] AvailableAddresses() =>
        NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up
            && n.NetworkInterfaceType != NetworkInterfaceType.Loopback).Select(n => n.GetIPProperties())
            .OrderByDescending(p => p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork))
            .SelectMany(p => p.UnicastAddresses).Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
            .Select(a => a.Address.ToString()).Distinct().ToArray();

    private void LoadAddresses()
    {
        var previous = Addresses.Text;
        var addresses = LocalAddresses();
        Addresses.ItemsSource = addresses;
        Addresses.Text = addresses.Contains(previous) ? previous : addresses.FirstOrDefault() ?? "";
    }

    private void LoadDevices()
    {
        var id = Selected?.Id;
        var devices = _devices!.List();
        Trusted.ItemsSource = devices.Select(d => new Choice<Device>(
            (d.Host ? T("接收 · ", "Listen · ") : T("连接 · ", "Call · ")) + d.Name, d));
        Trusted.SelectedIndex = devices.Length == 0 ? -1 : Math.Max(0, Array.FindIndex(devices, d => d.Id == id));
        Devices.Header = T("已信任设备", "Trusted devices") + $"  ·  {devices.Length}";
        DeviceChanged(null!, null!);
    }

    private void DeviceChanged(object sender, SelectionChangedEventArgs e)
    {
        Alias.Text = Selected?.Name ?? "";
        Address.Text = Selected?.Address ?? "";
        Address.Visibility = Show(Selected is { Host: false });
        Edit.Visibility = Show(Selected != null);
        Reconnect.IsEnabled = Forget.IsEnabled = Selected != null;
    }

    private void RenameClick(object sender, RoutedEventArgs e) => Try(() =>
    {
        if (Selected == null || _connection != null) return;
        _devices!.Update(Selected.Id, Alias.Text, Address.Text.Trim());
        LoadDevices();
    });

    private void ForgetClick(object sender, RoutedEventArgs e) => Try(() =>
    {
        if (Selected == null || _connection != null) return;
        _devices!.Revoke(Selected.Id);
        LoadDevices();
    });

    private void ReconnectClick(object sender, RoutedEventArgs e)
    {
        if (Selected != null) Connect(Selected.Host, "", Selected.Id);
    }

    private void InviteClick(object sender, RoutedEventArgs e) => Connect(true, Addresses.Text.Trim());

    private void JoinClick(object sender, RoutedEventArgs e)
    {
        var invitation = Input.Text.Trim();
        Input.Clear();
        Connect(false, invitation);
    }

    private async void Connect(bool host, string input, Guid? id = null)
    {
        if (_connection != null || _devices == null || _closed) return;
        if (id == null && (host ? !System.Net.IPAddress.TryParse(input, out _) : !input.StartsWith("NG1/", StringComparison.Ordinal)))
        {
            Notice.Text = T("请检查本机 IPv4 或完整邀请。", "Check the local IPv4 address or full invitation.");
            return;
        }
        if (_monitor == null) StartMonitoring();
        else ShowClip(null);
        Notice.Text = "";
        using var lifetime = new CancellationTokenSource();
        _connection = lifetime;
        _session = new DirectSession(_devices, () => _latest, DirectPort);
        var session = _session;
        Render();
        try { await Task.Run(() => session.RunAsync(host, input, id, lifetime.Token)); }
        catch (Exception) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Notice.Text = ex switch
            {
                FormatException => T("邀请或地址格式无效。", "Invalid invitation or address."),
                UnauthorizedAccessException => T("设备信任或本机访问权限不可用。", "Device trust or access unavailable."),
                _ => T("未建立直连。请检查邀请有效期、双方确认和端口可达性。本机仍独立采样。", "Direct link failed. Check invitation, confirmation and port access. Local sampling continues.")
            };
        }
        finally
        {
            _connection = null;
            _session = null;
            if (!_closed)
            {
                var message = Notice.Text;
                Try(LoadDevices);
                if (message.Length > 0) Notice.Text = message;
                Render();
            }
        }
    }

    private void DecisionClick(object sender, RoutedEventArgs e)
    {
        _session?.Confirm(CheckCode.Text, sender == Accept);
        Accept.IsEnabled = Reject.IsEnabled = false;
    }

    private void DisconnectClick(object sender, RoutedEventArgs e) => _connection?.Cancel();
    private void CopyClick(object sender, RoutedEventArgs e) => Try(() =>
    {
        if (_session?.Invitation is { } invite) Clipboard.SetText(invite);
    });

    private void LoadHistory()
    {
        History.ItemsSource = _history!.History().Select(f =>
        {
            var at = long.TryParse(f.Name.Split('-').ElementAtOrDefault(1), out var ticks) && ticks > 0 && ticks <= DateTime.MaxValue.Ticks
                ? new DateTime(ticks, DateTimeKind.Utc).ToLocalTime() : f.LastWriteTime;
            return new Choice<string>($"{at:yyyy-MM-dd HH:mm:ss}", f.FullName);
        }).ToArray();
        History.SelectedIndex = History.Items.Count == 0 ? -1 : 0;
        Open.IsEnabled = Export.IsEnabled = History.Items.Count > 0;
    }

    private void OpenClick(object sender, RoutedEventArgs e) => Try(() => ShowClip(ClipStore.Read(SelectedFile!)));
    private void RollingClick(object sender, RoutedEventArgs e) => ShowClip(_recorder.Snapshot());
    private void LiveClick(object sender, RoutedEventArgs e) => ShowClip(null);

    private void ExportClick(object sender, RoutedEventArgs e) => Try(() =>
    {
        var clip = ClipStore.Read(SelectedFile!);
        var dialog = new SaveFileDialog { FileName = $"NetGuardian-{clip.At:yyyyMMdd-HHmmss}.ngclip", Filter = "NetGuardian|*.ngclip" };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) ClipStore.Export(dialog.FileName, clip);
    });

    private void ImportClick(object sender, RoutedEventArgs e) => Try(() =>
    {
        var dialog = new OpenFileDialog { Filter = "NetGuardian|*.ngclip" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        var other = ClipStore.Read(dialog.FileName);
        if (SelectedFile != null) ShowClip(ClipStore.Read(SelectedFile).Compare(other), true);
        else ShowClip(other);
    });

    internal void ShowClip(Clip? clip, bool compared = false)
    {
        Pause();
        _clip = clip;
        _compared = compared;
        if (clip != null)
        {
            Seek.Maximum = Math.Max(0, clip.Frames.Length - 1);
            var index = Array.FindIndex(clip.Frames, f => f.Local.At >= clip.At);
            Seek.Value = index >= 0 ? index : Seek.Maximum;
        }
        Scroll.ScrollToTop();
        Render();
    }

    private void SeekChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_clip != null) Render();
    }

    private void Pause()
    {
        _play.Stop();
        Play.Content = T("播放", "Play");
    }

    private void PlayClick(object sender, RoutedEventArgs e)
    {
        if (_play.IsEnabled) { Pause(); return; }
        if (Seek.Value >= Seek.Maximum) Seek.Value = 0;
        Play.Content = T("暂停", "Pause");
        _play.Start();
    }

    private void MiniClick(object sender, RoutedEventArgs e)
    {
        if (_mini != null) { _mini.Activate(); return; }
        _mini = new PeerMiniWindow(() => MarkNow(Marker.Stutter));
        _mini.Closed += (_, _) => _mini = null;
        Render();
        _mini.Show();
    }
}

internal sealed class PeerMiniWindow : FluentDialogWindow
{
    internal readonly TextBlock Details = new() { TextWrapping = TextWrapping.Wrap };
    internal readonly Wpf.Ui.Controls.Button Mark = new();

    public PeerMiniWindow(Action mark)
    {
        Width = 440;
        Topmost = true;
        Body.Content = Details;
        Mark.SetResourceReference(StyleProperty, "PrimaryButtonStyle");
        Mark.Click += (_, _) => mark();
        Actions.Children.Add(Mark);
    }
}
