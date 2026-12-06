using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Win32;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Network;
using NetGuardian.Core.Optimization;
using NetGuardian.Core.Wifi;

namespace NetGuardian.App;

public partial class MainWindow
{
    private IWifiBssScanner _optimizationScanner = null!;
    private ChannelSpectrumAnalyzer _optimizationSpectrum = null!;
    private IGatewayBurstPingService _optimizationPing = null!;
    private IDnsBenchmarkService _optimizationDns = null!;
    private WifiOptimizationAdvisor _optimizationAdvisor = null!;
    private OptimizationComparisonStore _optimizationStore = null!;
    private OptimizationSnapshots _optimizationSnapshots = new();
    private OptimizationAssessment? _optimizationAssessment;
    private OptimizationAdapter? _optimizationAdapter;
    private OptimizationDnsBackup? _optimizationDnsBackup;
    private CancellationTokenSource? _optimizationCancellation;
    private bool _optimizationChangingNetwork;

    private sealed record OptimizationAdapter(string Id, string Name, IPAddress? Gateway, IReadOnlyList<IPAddress> DnsServers);
    private sealed record OptimizationDnsBackup(string Id, string Name, string? Primary, string? Secondary);

    private void InitializeOptimization(string dataDirectory, IWifiBssScanner? scanner, ChannelSpectrumAnalyzer? spectrum,
        IGatewayBurstPingService? ping, IDnsBenchmarkService? dns, WifiOptimizationAdvisor? advisor, OptimizationComparisonStore? store)
    {
        _optimizationScanner = scanner ?? new NativeWifiScanner();
        _optimizationSpectrum = spectrum ?? new();
        _optimizationPing = ping ?? new GatewayBurstPingService();
        _optimizationDns = dns ?? new DnsBenchmarkService();
        _optimizationAdvisor = advisor ?? new();
        _optimizationStore = store ?? new(Path.Combine(dataDirectory, "optimization-snapshots.json"));
        _optimizationSnapshots = _optimizationStore.Load();
        OptimizationPanel.SetResults(null, _optimizationSnapshots);
        OptimizationPanel.RunRequested += async (_, _) => await RunOptimizationAsync();
        OptimizationPanel.CancelRequested += (_, _) => CancelOptimization();
        OptimizationPanel.BaselineRequested += (_, _) => SetOptimizationBaseline();
        OptimizationPanel.ClearRequested += (_, _) => UpdateOptimizationSnapshots(_optimizationSnapshots with { Baseline = null }, "OptimizationCleared");
        OptimizationPanel.CopyRequested += (_, _) => WriteOptimizationReport(copy: true);
        OptimizationPanel.ExportRequested += (_, _) => WriteOptimizationReport(copy: false);
        OptimizationPanel.ActionRequested += async (action, payload) => await RunUiActionAsync(() => RunOptimizationActionAsync(action, payload));
        OptimizationPanel.RestoreDnsRequested += async (_, _) => await RunUiActionAsync(() => ChangeOptimizationDnsAsync(null));
    }

    private async Task RunOptimizationAsync()
    {
        if (_resourcesCleaned || _isExiting || _optimizationCancellation is not null || _isNetworkActionRunning || _optimizationChangingNetwork)
            return;

        using var cancellation = new CancellationTokenSource();
        _optimizationCancellation = cancellation;
        var token = cancellation.Token;
        try
        {
            var preferAwdl = OptimizationPanel.PreferAwdl;
            OptimizationPanel.SetProgress(true, "OptimizationScan");
            var connection = await _wifi.GetConnectionInfoAsync(token);
            var entries = await _optimizationScanner.ScanBssListAsync(cancellationToken: token);
            token.ThrowIfCancellationRequested();
            var spectrum = _optimizationSpectrum.Analyze(entries, connection, preferAwdl);
            var adapter = ReadOptimizationAdapter(connection.Connected ? connection.AdapterName : null);
            var gateway = adapter?.Gateway?.ToString();
            BurstPingResult? ping = null;
            if (gateway is not null)
            {
                var options = new BurstPingOptions();
                var received = 0;
                var sampling = true;
                OptimizationPanel.SetProgress(true, "OptimizationSampling", 0, options.Count);
                var progress = new Progress<BurstPingSample>(_ =>
                {
                    if (sampling && !token.IsCancellationRequested && !_resourcesCleaned)
                        OptimizationPanel.SetProgress(true, "OptimizationSampling", ++received, options.Count);
                });
                try { ping = await _optimizationPing.SampleAsync(gateway, options, progress, token); }
                finally { sampling = false; }
            }

            token.ThrowIfCancellationRequested();
            OptimizationPanel.SetProgress(true, "OptimizationBenchmarking");
            var dns = await _optimizationDns.BenchmarkAsync(adapter?.DnsServers ?? [], cancellationToken: token);
            token.ThrowIfCancellationRequested();
            OptimizationPanel.SetProgress(true, "OptimizationAdvising");
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            token.ThrowIfCancellationRequested();
            var saved = _profiles.Where(profile => profile.CredentialSaved)
                .Select(profile => new SavedVisibleWifi(profile.Ssid, profile.ConnectionProfileName)).ToArray();
            var assessment = _optimizationAdvisor.Assess(connection, spectrum, ping, dns, saved, gateway);
            var snapshots = _optimizationSnapshots with { Current = assessment.CreateSnapshot() };
            _optimizationAssessment = assessment;
            _optimizationAdapter = adapter;
            _optimizationSnapshots = snapshots;
            OptimizationPanel.SetResults(assessment, snapshots);
            PersistOptimizationSnapshots(snapshots, "OptimizationDone");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (!_resourcesCleaned) OptimizationPanel.SetProgress(false, "OptimizationCancelled");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NetworkInformationException
            or SocketException or Win32Exception or InvalidOperationException or PingException)
        {
            if (!_resourcesCleaned)
            {
                OptimizationPanel.SetProgress(false, "OptimizationFailed", ex.Message);
                ShowOptimizationFeedback("OptimizationFailed", FeedbackSeverity.Warning, ex.Message);
            }
        }
        finally
        {
            _optimizationCancellation = null;
        }
    }

    private void CancelOptimization()
    {
        if (_optimizationCancellation is not { IsCancellationRequested: false } cancellation) return;
        OptimizationPanel.SetProgress(true, "OptimizationCancelling");
        cancellation.Cancel();
    }

    private void SetOptimizationBaseline()
    {
        var current = _optimizationSnapshots.Current ?? _optimizationAssessment?.CreateSnapshot();
        if (current is not null) UpdateOptimizationSnapshots(new(current), "OptimizationSaved");
    }

    private void UpdateOptimizationSnapshots(OptimizationSnapshots snapshots, string success)
    {
        if (!PersistOptimizationSnapshots(snapshots, success)) return;
        _optimizationSnapshots = snapshots;
        OptimizationPanel.SetResults(_optimizationAssessment, snapshots);
    }

    private bool PersistOptimizationSnapshots(OptimizationSnapshots snapshots, string success)
    {
        try
        {
            _optimizationStore.Save(snapshots);
            OptimizationPanel.SetProgress(false, success);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            OptimizationPanel.SetProgress(false, "OptimizationStoreFailed", ex.Message);
            ShowOptimizationFeedback("OptimizationStoreFailed", FeedbackSeverity.Warning, ex.Message);
            return false;
        }
    }

    private void WriteOptimizationReport(bool copy)
    {
        var options = new OptimizationReportOptions(English: _localizer.Language == "en-US", HideBssidSuffix: true);
        var sections = new List<string>();
        if (_optimizationSnapshots is { Baseline: { } baseline, Current: { } current })
            sections.Add(OptimizationReportFormatter.FormatComparison(OptimizationComparisonCalculator.Compare(baseline, current), options));
        if (_optimizationAssessment is { } assessment)
            sections.Add(OptimizationReportFormatter.FormatAssessment(assessment, options));
        if (sections.Count == 0) return;
        try
        {
            var report = string.Join(Environment.NewLine, sections);
            if (copy)
                Clipboard.SetText(report);
            else
            {
                var dialog = new SaveFileDialog
                {
                    Filter = _localizer.T("OptimizationReportFilter"),
                    DefaultExt = ".md",
                    FileName = $"netguardian-optimization-{DateTime.Now:yyyy-MM-dd}.md"
                };
                if (dialog.ShowDialog(this) != true) return;
                File.WriteAllText(dialog.FileName, report);
            }
            ShowOptimizationFeedback(copy ? "OptimizationCopied" : "OptimizationExported", FeedbackSeverity.Success);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ExternalException)
        {
            ShowOptimizationFeedback("OptimizationReportFailed", FeedbackSeverity.Warning, ex.Message);
        }
    }

    private async Task RunOptimizationActionAsync(OptimizationActionKind action, OptimizationActionPayload payload)
    {
        if (_resourcesCleaned || _isExiting || _optimizationCancellation is not null || _optimizationChangingNetwork) return;
        switch (action)
        {
            case OptimizationActionKind.OpenGateway:
                if (TryCreateOptimizationGatewayUri(payload.GatewayAddress, out var uri))
                    Process.Start(new ProcessStartInfo(uri!.AbsoluteUri) { UseShellExecute = true });
                else
                    ShowOptimizationFeedback("OptimizationGatewayRejected", FeedbackSeverity.Warning);
                break;
            case OptimizationActionKind.ApplyDns:
                if (_optimizationAssessment?.Dns?.Servers.FirstOrDefault(server =>
                    !server.IsCurrent && server.Received > 0 && server.PacketLossPercent == 0 &&
                    server.Address == payload.DnsAddress) is { } server)
                    await ChangeOptimizationDnsAsync(server.Address);
                break;
            case OptimizationActionKind.SwitchWifi:
                await SwitchOptimizationWifiAsync(payload.WifiProfileName);
                break;
        }
    }

    internal static bool TryCreateOptimizationGatewayUri(string? value, out Uri? uri)
    {
        uri = null;
        if (!IPAddress.TryParse(value, out var parsed) || parsed.AddressFamily != AddressFamily.InterNetwork ||
            !string.Equals(value, parsed.ToString(), StringComparison.Ordinal))
            return false;
        var bytes = parsed.GetAddressBytes();
        var isPrivate = bytes[0] == 10 || bytes[0] == 172 && bytes[1] is >= 16 and <= 31 ||
            bytes[0] == 192 && bytes[1] == 168;
        if (!isPrivate) return false;
        uri = new UriBuilder(Uri.UriSchemeHttp, parsed.ToString()).Uri;
        return true;
    }

    private async Task SwitchOptimizationWifiAsync(string? profileName)
    {
        var profile = _profiles.FirstOrDefault(item => item.CredentialSaved &&
            string.Equals(item.ConnectionProfileName, profileName, StringComparison.Ordinal));
        if (profile is null)
        {
            ShowOptimizationFeedback("WifiConnectNeedCredential", FeedbackSeverity.Warning);
            return;
        }
        await RunOptimizationNetworkChangeAsync(async () =>
        {
            if (!await ConfirmActionAsync(_localizer.T("OptimizationSwitchWifi"),
                string.Format(_localizer.T("OptimizationConfirmWifi"), profile.Ssid))) return;
            await RunExclusiveNetworkActionAsync(async token =>
            {
                if (!_profiles.Contains(profile) || !profile.CredentialSaved ||
                    !string.Equals(profile.ConnectionProfileName, profileName, StringComparison.Ordinal))
                {
                    ShowOptimizationFeedback("WifiConnectNeedCredential", FeedbackSeverity.Warning);
                    return false;
                }
                var result = await new ManualWifiConnector(_wifi, _connectivityTester).ConnectAsync(profile, _settings.Policy, token);
                if (_resourcesCleaned) return result.Connected;
                if (result.Report is { } report) ApplyReport(report, ConnectivityReportOrigin.Manual);
                var key = !result.Connected ? "ManualWifiFailed"
                    : result.Report?.Ok == true ? "ManualWifiConnected" : "ManualWifiNoInternet";
                ShowOptimizationFeedback(key, result.Connected && result.Report?.Ok == true
                    ? FeedbackSeverity.Success : FeedbackSeverity.Warning, profile.Ssid);
                return result.Connected;
            });
        });
    }

    private async Task ChangeOptimizationDnsAsync(string? address)
    {
        if (_resourcesCleaned || _optimizationCancellation is not null || _optimizationChangingNetwork) return;
        var restoring = address is null;
        var backup = _optimizationDnsBackup;
        var id = restoring ? backup?.Id : _optimizationAdapter?.Id;
        var name = restoring ? backup?.Name : _optimizationAdapter?.Name;
        if (id is null || name is null || (!restoring && !IsValidIpv4(address!)))
        {
            ShowOptimizationFeedback("NetworkTargetChanged", FeedbackSeverity.Warning);
            return;
        }
        if (backup is not null && backup.Id != id)
        {
            ShowOptimizationFeedback("OptimizationDnsRestoreFirst", FeedbackSeverity.Warning);
            return;
        }

        await RunOptimizationNetworkChangeAsync(async () =>
        {
            var primary = restoring ? backup!.Primary : address;
            var secondary = restoring ? backup!.Secondary : null;
            var plan = primary is null ? _localizer.T("AutomaticDns")
                : secondary is null ? primary : $"{primary}, {secondary}";
            if (!await ConfirmActionAsync(_localizer.T("ConfirmDnsTitle"),
                string.Format(_localizer.T("ConfirmTargetDns"), name, plan))) return;

            await RunExclusiveNetworkActionAsync(async token =>
            {
                if (!NetworkTargetStillMatches(id, name))
                {
                    ShowOptimizationFeedback("NetworkTargetChanged", FeedbackSeverity.Warning);
                    return false;
                }

                if (!restoring && _optimizationDnsBackup is null)
                {
                    _optimizationDnsBackup = ReadOptimizationDnsBackup(id, name);
                    if (_optimizationDnsBackup is null)
                    {
                        ShowOptimizationFeedback("OptimizationDnsCannotRead", FeedbackSeverity.Warning);
                        return false;
                    }
                }

                var result = primary is null ? await _networkConfiguration.SetAutomaticDnsAsync(name, token)
                    : await _networkConfiguration.SetStaticDnsAsync(name, primary, secondary, token);
                if (restoring && result.Success) _optimizationDnsBackup = null;
                if (_resourcesCleaned) return result.Success;
                var refreshed = RefreshConfiguration();
                var key = result.Success ? (restoring ? "OptimizationDnsRestored" : "OptimizationDnsApplied")
                    : result.WasCanceled ? "DnsPartialCanceled" : result.MayHaveChanged ? "DnsMayHaveChanged" : "DnsApplyFailed";
                object[] arguments = result.Success ? (restoring ? [name] : [name, address!]) : [result.ExitCode];
                var message = SetDnsOperationMessage(key, !refreshed, arguments);
                NetworkLog(message, result.Success ? UiLogLevel.Information : UiLogLevel.Warning);
                ShowOptimizationFeedback(key, result.Success && refreshed ? FeedbackSeverity.Success : FeedbackSeverity.Warning, arguments);
                return result.Success;
            });
        });
    }

    private async Task RunOptimizationNetworkChangeAsync(Func<Task> action)
    {
        if (_isNetworkActionRunning || _optimizationChangingNetwork || _resourcesCleaned || _isExiting) return;
        _optimizationChangingNetwork = true;
        RefreshOptimizationActionState();
        try { await action(); }
        finally
        {
            _optimizationChangingNetwork = false;
            RefreshOptimizationActionState();
        }
    }

    private void RefreshOptimizationActionState()
    {
        if (!_resourcesCleaned)
            OptimizationPanel.SetNetworkActionState(_optimizationChangingNetwork || _isNetworkActionRunning, _optimizationDnsBackup is not null);
    }

    private static OptimizationAdapter? ReadOptimizationAdapter(string? wifiAdapter)
    {
        var candidates = NetworkInterface.GetAllNetworkInterfaces().Where(adapter => adapter.OperationalStatus == OperationalStatus.Up
            && adapter.NetworkInterfaceType is not (NetworkInterfaceType.Tunnel or NetworkInterfaceType.Loopback)
            && adapter.Supports(NetworkInterfaceComponent.IPv4))
            .Select(adapter =>
            {
                var properties = adapter.GetIPProperties();
                var gateway = properties.GatewayAddresses.Select(item => item.Address)
                    .FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork && !address.Equals(IPAddress.Any));
                return new OptimizationAdapter(adapter.Id, adapter.Name, gateway, properties.DnsAddresses.ToArray());
            }).ToArray();
        if (!string.IsNullOrWhiteSpace(wifiAdapter))
            return candidates.FirstOrDefault(candidate => string.Equals(candidate.Name, wifiAdapter, StringComparison.OrdinalIgnoreCase));
        var routed = candidates.Where(candidate => candidate.Gateway is not null).Take(2).ToArray();
        return routed.Length == 1 ? routed[0] : null;
    }

    private static OptimizationDnsBackup? ReadOptimizationDnsBackup(string id, string name)
    {
        if (!Guid.TryParse(id, out var interfaceId)) return null;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{interfaceId:B}");
            if (key is null) return null;
            // NameServer 保存接口的静态 IPv4 DNS。空值表示自动获取，与 IP 地址是否使用 DHCP 无关。
            var configured = key.GetValue("NameServer");
            if (configured is null || configured is string blank && string.IsNullOrWhiteSpace(blank)) return new(id, name, null, null);
            if (configured is not string servers) return null;
            var parts = servers.Split([',', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length is < 1 or > 2 || parts.Any(part => !IsValidIpv4(part))) return null;
            return new(id, name, parts[0], parts.ElementAtOrDefault(1));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return null;
        }
    }

    private void ShowOptimizationFeedback(string key, FeedbackSeverity severity, params object[] arguments)
    {
        if (!_resourcesCleaned)
            ShowFeedback(_localizer.T("OptimizationWorkspace"), string.Format(_localizer.T(key), arguments), severity);
    }
}
