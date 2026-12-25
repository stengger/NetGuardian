using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using NetGuardian.App.Presentation;
using NetGuardian.App.Updates;
using NetGuardian.App.Startup;
using NetGuardian.Core.Connectivity;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Logging;
using NetGuardian.Core.Models;
using NetGuardian.Core.Monitoring;
using NetGuardian.Core.Network;
using NetGuardian.Core.Optimization;
using NetGuardian.Core.Portal;
using NetGuardian.Core.Recovery;
using NetGuardian.Core.Runtime;
using NetGuardian.Core.Settings;
using NetGuardian.Core.SystemCommands;
using NetGuardian.Core.Wifi;

namespace NetGuardian.App;

public partial class MainWindow : Wpf.Ui.Controls.FluentWindow
{
    private const int MaxLogLines = 500;
    private const string ScheduledStartupTaskName = "NetGuardian";
    private static readonly TimeSpan WifiValidationTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan WifiRestoreTimeout = TimeSpan.FromSeconds(10);
    private readonly SettingsStore _store;
    private readonly AppSettings _settings;
    private readonly Localizer _localizer;
    private readonly IWifiClient _wifi;
    private readonly NetworkConfigurationService _networkConfiguration;
    private readonly WebsiteTestService _websiteTester;
    private readonly PublicIpInfoService _publicIpInfo;
    private readonly NetworkSpeedTestService _speedTester;
    private readonly MonitoringEngine _engine;
    private readonly IPortalCredentialStore _portalCredentials;
    private readonly IPortalAuthenticator _portalAuthenticator;
    private readonly IConnectivityTester _connectivityTester;
    private readonly ISystemCommandRunner _commandRunner;
    private readonly UserLogonStartup _userLogonStartup;
    private bool _isSyncingUserLogonStartup;
    private string _userLogonStartupStatusKey = "UserLogonStartupLoading";
    private MonitoringLease? _monitorLease;
    private PolicyEditFeedback? _policyFeedback;
    private readonly ILogSink _fileLog;
    private readonly EventJournal _journal;
    private readonly ObservableCollection<NearbyWifiRow> _nearbyNetworks = [];
    private readonly ObservableCollection<WifiProfile> _profiles = [];
    private readonly NearbySavedWifiView _nearbySavedWifi;
    private readonly WifiListView _nearbyView;
    private readonly ObservableCollection<UiLogEntry> _recentEvents = [];
    private readonly ObservableCollection<DnsServerRow> _dnsRows = [];
    private readonly ObservableCollection<AdapterRow> _adapterRows = [];
    private readonly ObservableCollection<QualityProbeRow> _qualityRows = [];
    private readonly ObservableCollection<WebsiteTestRow> _websiteRows = [];
    private readonly ObservableCollection<IpInfoRow> _localIpInfoRows = [];
    private readonly ObservableCollection<IpInfoRow> _ipInfoRows = [];
    private readonly ObservableCollection<DiagnosticReportRow> _reportRows = [];
    private readonly DispatcherTimer _countdownTimer = new();
    private readonly DispatcherTimer _sidebarSpeedTimer = new();
    private readonly Queue<double> _downloadSpeedSamples = new();
    private readonly Queue<double> _uploadSpeedSamples = new();
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly Views.TrayContextMenu _trayMenu = new();
    private TrayMenuHost? _trayMenuHost;
    private readonly WindowWorkArea _windowWorkArea;
    private bool _forceExit;
    private bool _isSyncingDnsControls;
    private bool _isApplyingDns;
    private bool _isSyncingWifiSelection;
    private bool _isSyncingScheduledStartup;
    private ScheduledStartupEffectiveState _scheduledStartupState = ScheduledStartupEffectiveState.Unknown;
    private bool _lastConfirmedScheduledStartupChecked;
    private string? _scheduledStartupStatusOverrideKey;
    private long _scheduledStartupRevision;
    private bool _isSyncingHighRiskToggle;
    private bool _isFirstRun;
    private bool _isImmediateCheckRunning;
    private CancellationTokenSource? _immediateCheckCancellation;
    private readonly ConnectivityReportSelection _reportSelection = new();
    private bool _isNotifyIconDisposed;
    private bool _resourcesCleaned;
    private long? _lastSidebarSpeedTimestamp;
    private readonly NetworkTrafficSampler _trafficSampler = new();
    private Point _dragStartPoint;
    private WifiProfile? _draggedProfile;

    public MainWindow(
        SettingsStore store,
        Localizer localizer,
        IWifiClient wifi,
        IConnectivityTester connectivityTester,
        ISystemCommandRunner commandRunner,
        NetworkConfigurationService networkConfiguration,
        WebsiteTestService websiteTester,
        PublicIpInfoService publicIpInfo,
        NetworkSpeedTestService speedTester,
        ILogSink logSink,
        EventJournal journal,
        Wpf.Ui.ISnackbarService snackbarService,
        UserLogonStartup userLogonStartup,
        IWifiBssScanner? bssScanner = null,
        ChannelSpectrumAnalyzer? spectrumAnalyzer = null,
        IGatewayBurstPingService? gatewayBurstPing = null,
        IDnsBenchmarkService? dnsBenchmark = null,
        WifiOptimizationAdvisor? optimizationAdvisor = null,
        OptimizationComparisonStore? optimizationStore = null,
        IRoamingStabilityMonitor? roamingMonitor = null,
        AdapterTuningBackupStore? adapterTuningBackupStore = null,
        IWifiAdapterTuningService? adapterTuningService = null)
    {
        _store = store;
        _fileLog = logSink;
        _journal = journal;
        _localizer = localizer;
        _eventLogStore = new EventLogStore(localizer, MaxLogLines);
        _wifi = wifi;
        _connectivityTester = connectivityTester;
        _commandRunner = commandRunner;
        _userLogonStartup = userLogonStartup;
        _networkConfiguration = networkConfiguration;
        _websiteTester = websiteTester;
        _publicIpInfo = publicIpInfo;
        _speedTester = speedTester;

        InitializeComponent();
        PeerView.Initialize(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NetGuardian", "PeerDiagnostics"), _wifi, _fileLog);
        _windowWorkArea = new WindowWorkArea(this);
        WifiWorkspaceLayout.EnablePersistence(this);
        WifiListsGrid.SizeChanged += (_, _) => ResponsiveLayout.ApplyWifi(this);
        SizeChanged += (_, _) => ResponsiveLayout.ApplyWifi(this);
        _isFirstRun = !File.Exists(_store.Path);
        _settings = _store.Load();
        _localizer.SetLanguage(_settings.Language);
        HomeViewPresentation.Initialize(this, _settings, _localizer, SaveSettings);

        var dataDirectory = Path.GetDirectoryName(_store.Path)!;
        InitializeOperationsServices(dataDirectory);
        InitializeOptimization(dataDirectory, bssScanner, spectrumAnalyzer, gatewayBurstPing, dnsBenchmark, optimizationAdvisor,
            optimizationStore, roamingMonitor, adapterTuningBackupStore, adapterTuningService);
        var isMachineDirectory = string.Equals(
            Path.GetFullPath(dataDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(GuardianPaths.MachineDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);
        _portalCredentials = new DpapiPortalCredentialStore(dataDirectory, isMachineDirectory);
        _portalAuthenticator = new EdgeCdpPortalAuthenticator();

        _engine = new MonitoringEngine(
            _wifi,
            connectivityTester,
            commandRunner,
            () => _settings.Policy,
            () => _profiles.ToList(),
            highRiskService: new BudgetedRecoveryService(new HighRiskRecoveryService(commandRunner),
                new RecoveryBudget(dataDirectory),
                () => TimeSpan.FromMinutes(_settings.Policy.HighRiskCooldownMinutes),
                authorized: action => RecoveryPlanner.AllowsHighRiskAction(_settings.Policy, action, DateTimeOffset.Now)
                    && _store.TryLoadPrimary(out var saved)
                    && RecoveryPlanner.AllowsHighRiskAction(saved.Policy, action, DateTimeOffset.Now)),
            highRiskPolicy: () => _store.TryLoadPrimary(out var current) ? current.Policy : null,
            networkChanges: new NetworkChangeSource(),
            portalAuthenticator: _portalAuthenticator,
            portalCredentials: _portalCredentials,
            isExcluded: ssid => _settings.ExcludedWifiSsids.Contains(ssid, StringComparer.Ordinal))
        {
            WifiValidationTimeout = WifiValidationTimeout,
            WifiRestoreTimeout = WifiRestoreTimeout
        };
        _journal.ObserveIncidents(_engine, "前台");
        _engine.EngineEvent += Engine_Event;
        _engine.CheckCompleted += Engine_CheckCompleted;
        _engine.ProfileRecoveryResult += Engine_ProfileRecoveryResult;
        _engine.StateChanged += Engine_StateChanged;

        foreach (var profile in _settings.Profiles.OrderBy(profile => profile.Priority))
        {
            _profiles.Add(profile);
        }

        _nearbyView = new(_nearbyNetworks, item => ((NearbyWifiRow)item).Ssid,
            item => ((NearbyWifiRow)item).SignalPercent, item => ((NearbyWifiRow)item).IsInPriorityList);
        NearbyGrid.ItemsSource = _nearbyView.View;
        _nearbySavedWifi = new(_profiles);
        ProfileGrid.ItemsSource = _nearbySavedWifi.View;
        _nearbySavedWifi.BindPriorityColumn(ProfilePriorityColumn);
        WifiPasswordDetails.SetPasswordReader(ProfileGrid, _wifi.GetSavedPasswordAsync);
        RecentEventsList.ItemsSource = _recentEvents;
        DnsGrid.ItemsSource = _dnsRows;
        AdapterTargetComboBox.DisplayMemberPath = nameof(NetworkAdapterCandidate.Name);
        AdapterGrid.ItemsSource = _adapterRows;
        QualityProbeGrid.ItemsSource = _qualityRows;
        WebsiteGrid.ItemsSource = _websiteRows;
        LocalIpInfoGrid.ItemsSource = _localIpInfoRows;
        IpInfoGrid.ItemsSource = _ipInfoRows;
        ReportGrid.ItemsSource = _reportRows;
        InitializeLogView();

        RootSnackbar.Configure(_localizer);

        _countdownTimer.Interval = TimeSpan.FromSeconds(1);
        _countdownTimer.Tick += (_, _) => { UpdateMonitorStatus(); RefreshCurrentWifiIfDue(); RefreshMetricAge(); RefreshProxyAndVpnIfDue(); };
        _countdownTimer.Start();
        _sidebarSpeedTimer.Interval = TimeSpan.FromSeconds(1);
        _sidebarSpeedTimer.Tick += (_, _) => UpdateSidebarSpeed();
        _sidebarSpeedTimer.Start();

        _notifyIcon = CreateNotifyIcon();
        ApplySettingsToUi();
        InitializeUpdates();
        ApplyLanguage();
        _policyFeedback = new PolicyEditFeedback(PolicyPanel, PolicyStatusText, _localizer, CapturePolicyInputs, RevertPolicyButton);
        InitializeDnsControls();
        ResetQualityUi();
        InitializeSpeedTest();
        InitializeHostsInspector();
        InitializeMultiTargetDiagnostic();
        InitializeUnattendedHealth();
        InitializeConfigSnapshots();
        InitializeWorkspaceAutoLoad();
        NetworkChange.NetworkAddressChanged += DashboardNetworkChanged;
        ResetSpeedUi();
        RefreshConfiguration();
        RootNavigation.SelectPanel("StatusPanel");
        UpdateMonitorStatus();
        UpdateSidebarSpeed();
        UpdateWeeklySummary();
        InitializePersistedLogs();
        UpdateFirstRunGuide();
        _ = Dispatcher.BeginInvoke(async () =>
        {
            await RunUiActionAsync(CleanupTemporaryWifiProfilesAsync);
            await RunUiActionAsync(ImportSavedWifiProfilesAsync);
            if (!_resourcesCleaned && _settings.StartMonitoringOnLaunch) await StartMonitoringAsync();
        });
        _ = Dispatcher.BeginInvoke(async () => await RunUiActionAsync(RefreshScheduledStartupSettingAsync));
        _ = Dispatcher.BeginInvoke(async () => await RunUiActionAsync(RefreshUserLogonStartupAsync));
    }

    /// <summary>启动时是否只保留托盘图标；由 App 决定是否显示窗口，构造函数里隐藏会被随后的 Show 覆盖。</summary>
    internal bool StartMinimizedToTray => _settings.StartMinimizedToTray;

    private async void CheckNow_Click(object sender, RoutedEventArgs e) => await RunCheckAsync();
    private async void MonitorToggle_Click(object sender, RoutedEventArgs e)
    {
        if (!MonitorToggleButton.IsEnabled) return;
        if (MonitorToggleButton.Tag is true)
        {
            ShowPanelByTag("PolicyPanel");
            GuardStatusCard.BringIntoView();
            return;
        }
        if (_engine.IsMonitoring) StopMonitoring();
        else await StartMonitoringAsync();
    }

    private void RevertPolicy_Click(object sender, RoutedEventArgs e)
        => _policyFeedback?.Revert(ApplyPolicyToUi);

    private async void Scan_Click(object sender, RoutedEventArgs e)
    {
        await RunUiActionAsync(() => ScanWifiAsync(isAuto: false));
    }

    private async void AddSelected_Click(object sender, RoutedEventArgs e)
    {
        if (NearbyGrid.SelectedItem is NearbyWifiRow network)
        {
            await RunUiActionAsync(() => AddWifiProfileAsync(network));
            return;
        }

        SetWifiSelectionMessage(_localizer.T("SelectNearbyWifiFirst"));
    }

    private async void AddManual_Click(object sender, RoutedEventArgs e)
    {
        await RunUiActionAsync(() => AddWifiProfileAsync(null));
    }

    private async void SetPassword_Click(object sender, RoutedEventArgs e)
    {
        var profile = ProfileGrid.SelectedItem as WifiProfile;
        if (profile is null && NearbyGrid.SelectedItem is NearbyWifiRow network)
            profile = _profiles.FirstOrDefault(item => SsidEquals(item.Ssid, network.Ssid));

        if (profile is null) SetWifiSelectionMessage(_localizer.T("SelectProfileFirst"));
        else await RunUiActionAsync(() => ConfigureProfileCredentialAsync(profile));
    }

    private async void ImportPassword_Click(object sender, RoutedEventArgs e)
    {
        await RunUiActionAsync(ImportSelectedWifiPasswordAsync);
    }

    private async void NearbyGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (GetRowItemAtPoint<NearbyWifiRow>(NearbyGrid, e.GetPosition(NearbyGrid)) is NearbyWifiRow network)
        {
            await RunUiActionAsync(() => AddWifiProfileAsync(network));
        }
    }

    private async void ProfileGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (GetRowItemAtPoint<WifiProfile>(ProfileGrid, e.GetPosition(ProfileGrid)) is WifiProfile profile)
        {
            await RunUiActionAsync(() => ConfigureProfileCredentialAsync(profile));
        }
    }

    private void NearbyGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingWifiSelection)
        {
            UpdateWifiSelectionUi();
            return;
        }

        if (NearbyGrid.SelectedItem is not null && ProfileGrid.SelectedItem is not null)
        {
            _isSyncingWifiSelection = true;
            ProfileGrid.SelectedItem = null;
            _isSyncingWifiSelection = false;
        }

        UpdateWifiSelectionUi();
    }

    private void ProfileGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingWifiSelection)
        {
            UpdateWifiSelectionUi();
            return;
        }

        if (ProfileGrid.SelectedItem is not null && NearbyGrid.SelectedItem is not null)
        {
            _isSyncingWifiSelection = true;
            NearbyGrid.SelectedItem = null;
            _isSyncingWifiSelection = false;
        }

        UpdateWifiSelectionUi();
    }

    private void MoveUp_Click(object sender, RoutedEventArgs e) => MoveSelectedProfile(-1);
    private void MoveDown_Click(object sender, RoutedEventArgs e) => MoveSelectedProfile(1);

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (ProfileGrid.SelectedItem is not WifiProfile profile)
        {
            SetWifiSelectionMessage(_localizer.T("SelectProfileFirst"));
            return;
        }

        var removedIndex = _profiles.IndexOf(profile);
        if (!_settings.ExcludedWifiSsids.Contains(profile.Ssid, StringComparer.Ordinal))
            _settings.ExcludedWifiSsids.Add(profile.Ssid);
        _profiles.Remove(profile);
        RenumberProfiles();
        UpdateEmptyStates();
        SaveSettings();
        RefreshNearbyPriorityMarkers();
        UpdateWifiSelectionUi();

        ShowUndoDeleteSnackbar(profile, removedIndex);
    }

    /// <summary>Shows a Snackbar offering to restore a just-deleted Wi-Fi profile at its original position.</summary>
    private void ShowUndoDeleteSnackbar(WifiProfile removed, int originalIndex)
    {
        RootSnackbar.ShowMessage(_localizer.T("WifiProfileDeletedTitle"),
            string.Format(_localizer.T("WifiProfileDeletedMessage"), DisplaySsid(removed.Ssid)),
            "Warning", _localizer.T("Undo"), () =>
        {
            if (!_isNetworkActionRunning && !_profiles.Any(p => SsidEquals(p.Ssid, removed.Ssid)))
            {
                var insertAt = Math.Clamp(originalIndex, 0, _profiles.Count);
                _settings.ExcludedWifiSsids.RemoveAll(ssid => SsidEquals(ssid, removed.Ssid));
                _profiles.Insert(insertAt, removed);
                RenumberProfiles();
                UpdateEmptyStates();
                SaveSettings();
                RefreshNearbyPriorityMarkers();
                ProfileGrid.SelectedItem = removed;
                UpdateWifiSelectionUi();
            }

        }, Guid.NewGuid().ToString());
    }

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        var selectedProfile = ProfileGrid.SelectedItem as WifiProfile;
        var nearby = NearbyGrid.SelectedItem as NearbyWifiRow;
        var actions = WifiActionAvailability.Create(
            _profiles, selectedProfile, nearby?.Ssid, _isNetworkActionRunning, nearby?.IsSecure, nearby?.Authentication);
        if (actions.ConnectMode == WifiConnectMode.UnsupportedSecurity)
        {
            var unsupported = _localizer.T("WifiConnectUnsupportedTip");
            SetWifiSelectionMessage(unsupported);
            ShowFeedback(_localizer.T("Connect"), unsupported, FeedbackSeverity.Warning);
            return;
        }
        if (actions.ConnectMode == WifiConnectMode.None)
        {
            SetWifiSelectionMessage(_localizer.T("SelectProfileFirst"));
            return;
        }

        var existingProfile = actions.ConnectTarget;
        var targetSsid = existingProfile?.Ssid ?? nearby?.Ssid;
        if (string.IsNullOrWhiteSpace(targetSsid))
        {
            SetWifiSelectionMessage(_localizer.T("SelectProfileFirst"));
            return;
        }

        string? passwordToSave = null;
        var authToSave = !string.IsNullOrWhiteSpace(nearby?.Authentication)
            ? nearby!.Authentication
            : !string.IsNullOrWhiteSpace(existingProfile?.Security)
                ? existingProfile!.Security
                : actions.ConnectMode == WifiConnectMode.DirectOpen ? "Open" : "WPA2-Personal";
        var needsProfileSave = actions.ConnectMode is WifiConnectMode.DirectOpen or WifiConnectMode.PromptCredential;
        var addToRecoveryList = false;

        if (actions.ConnectMode == WifiConnectMode.PromptCredential)
        {
            var dialogNetwork = nearby is not null
                ? ToWifiNetwork(nearby)
                : new WifiNetwork(targetSsid, 0, authToSave, "", true, true);
            var dialog = new AddWifiDialog(
                _localizer,
                dialogNetwork,
                authenticationOptions: _nearbyNetworks.Select(row => row.Authentication),
                connectMode: true,
                showAddToRecoveryOption: existingProfile is null)
            { Owner = this };
            if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.Ssid))
            {
                return;
            }
            targetSsid = dialog.Ssid;
            authToSave = string.IsNullOrWhiteSpace(dialog.Authentication) ? authToSave : dialog.Authentication;
            passwordToSave = dialog.Password;
            addToRecoveryList = dialog.AddToRecoveryList;
        }

        string? completedMessage = null;
        await RunUiActionAsync(async () =>
        {
            await RunExclusiveNetworkActionAsync(async token =>
            {
                using var activity = new ButtonActivityPresentation(ConnectButton, _localizer.T("WifiConnecting"));
                var connecting = string.Format(_localizer.T("ConnectingTo"), targetSsid);
                SetWifiSelectionMessage(connecting);
                NetworkLog(connecting);

                // 取得独占锁后重新核对最新 _profiles，避免弹窗打开期间后台导入导致预判状态过期。
                var liveExisting = _profiles.FirstOrDefault(p => SsidEquals(p.Ssid, targetSsid));
                var shouldUseSavedProfileDirectly = !needsProfileSave
                    || (actions.ConnectMode == WifiConnectMode.DirectOpen && liveExisting?.CredentialSaved == true);

                if (shouldUseSavedProfileDirectly)
                {
                    var connectProfile = liveExisting ?? existingProfile;
                    if (connectProfile is null)
                    {
                        SetWifiSelectionMessage(_localizer.T("SelectProfileFirst"));
                        return false;
                    }
                    var policySnapshot = _settings.CreateSnapshot().Policy;
                    var result = await new ManualWifiConnector(_wifi, _connectivityTester).ConnectAsync(connectProfile, policySnapshot, token);
                    if (_resourcesCleaned) return result.Connected;
                    if (result.Report is { } report) ApplyReport(report, ConnectivityReportOrigin.Manual);
                    var key = !result.Connected ? string.IsNullOrWhiteSpace(result.Error) ? "ManualWifiFailed" : "ManualWifiRejected"
                        : result.Report?.Ok == true ? "ManualWifiConnected" : "ManualWifiNoInternet";
                    var message = string.Format(_localizer.T(key), targetSsid);
                    if (!string.IsNullOrWhiteSpace(result.Error)) message += " " + result.Error;
                    completedMessage = message;
                    SetWifiSelectionMessage(message);
                    NetworkLog(message, result.Connected && result.Report?.Ok == true ? UiLogLevel.Information : UiLogLevel.Warning);
                    ShowFeedback(_localizer.T("Connect"), message, result.Connected && result.Report?.Ok == true
                        ? FeedbackSeverity.Success : FeedbackSeverity.Warning);
                    return result.Connected;
                }

                var txRequest = new WifiDirectConnectRequest(
                    Ssid: targetSsid,
                    Authentication: authToSave,
                    IsSecure: actions.ConnectMode == WifiConnectMode.PromptCredential,
                    Password: passwordToSave,
                    AddToRecoveryList: addToRecoveryList,
                    ExistingInRecoveryList: liveExisting is not null,
                    ExistingProfileName: liveExisting?.ConnectionProfileName,
                    ExistingParticipatesInRecovery: liveExisting?.ParticipatesInRecovery ?? false);

                var outcome = await ExecuteWifiTransactionAsync(txRequest, token);
                completedMessage = outcome.Message;
                return outcome.Success;
            });
        });
        if (!_resourcesCleaned && completedMessage is not null) SetWifiSelectionMessage(completedMessage);
    }

    private void ApplySavedWifiSettingsSnapshot(AppSettings snapshot, string targetSsid, string? replacedSsid = null)
    {
        _settings.ExcludedWifiSsids = snapshot.ExcludedWifiSsids.ToList();
        var savedTarget = snapshot.Profiles.FirstOrDefault(p => SsidEquals(p.Ssid, targetSsid));
        if (savedTarget is not null)
        {
            var existing = _profiles.FirstOrDefault(p => SsidEquals(p.Ssid, targetSsid))
                ?? (!string.IsNullOrWhiteSpace(replacedSsid)
                    ? _profiles.FirstOrDefault(p => SsidEquals(p.Ssid, replacedSsid))
                    : null);
            if (existing is null)
            {
                _profiles.Add(savedTarget);
            }
            else
            {
                if (replacedSsid is not null) existing.PortalAuth = savedTarget.PortalAuth;
                existing.Ssid = savedTarget.Ssid;
                existing.CredentialSaved = savedTarget.CredentialSaved;
                existing.Security = savedTarget.Security;
                existing.WindowsProfileName = savedTarget.WindowsProfileName;
                existing.WindowsAutoConnect = savedTarget.WindowsAutoConnect;
                existing.Enabled = savedTarget.Enabled;
                existing.AutoConnect = savedTarget.AutoConnect;
                existing.Priority = savedTarget.Priority;
            }
        }
        RenumberProfiles();
        _settings.Profiles = _profiles.ToList();
        _nearbySavedWifi.View.Refresh();
        ProfileGrid.Items.Refresh();
        RefreshNearbyPriorityMarkers();
        UpdateEmptyStates();
        UpdateWifiSelectionUi();
    }

    private void SavePolicy_Click(object sender, RoutedEventArgs e)
    {
        var candidate = ReadPolicyFromUi();
        _settings.Profiles = _profiles.ToList();
        PolicySaveTransaction.Commit(_settings, candidate, snapshot => _store.Save(snapshot));
        ApplySettingsToUi();
        _engine.UpdateSchedule();
        var status = string.Format(
            _localizer.T("PolicySavedDetails"),
            FormatDuration(TimeSpan.FromSeconds(_settings.Policy.CheckIntervalSeconds)),
            _settings.Policy.ConsecutiveFailuresBeforeRecovery,
            FormatDuration(TimeSpan.FromSeconds(_settings.Policy.RecoveryCooldownSeconds)));
        _policyFeedback?.MarkSaved(status);
        Log(status);
        ShowFeedback(_localizer.T("PolicySavedTitle"), status, FeedbackSeverity.Success);
        UpdateMonitorStatus();
    }

    private async void ToolsFlushDns_Click(object sender, RoutedEventArgs e)
    {
        await RunUiActionAsync(async () => await RunSystemNetworkCommandAsync("ipconfig.exe", ["/flushdns"], _localizer.T("FlushDns")));
        var commandStatus = DnsStatusText.Text;
        var refreshed = RefreshConfiguration();
        DnsStatusText.Text = refreshed ? commandStatus : $"{commandStatus} {_localizer.T("NetworkReadFailed")}";
    }

    private void DnsRefresh_Click(object sender, RoutedEventArgs e)
    {
        RefreshConfiguration();
    }

    private void ConfigurationTarget_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingDnsControls)
        {
            return;
        }

        RefreshTargetDetails();
        SelectDnsPreset("none");
        ApplyDnsPresetToFields();
    }

    private void DnsPresetComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingDnsControls)
        {
            return;
        }

        ApplyDnsPresetToFields();
    }

    private async void DnsApply_Click(object sender, RoutedEventArgs e)
    {
        if (_isApplyingDns) return;
        _isApplyingDns = true;
        DnsEditor.IsEnabled = false;
        AdapterTargetComboBox.IsEnabled = false;
        AdapterRefreshButton.IsEnabled = false;
        DnsRefreshButton.IsEnabled = false;
        DnsFlushButton.IsEnabled = false;
        DnsApplyButton.IsEnabled = false;
        try
        {
            await RunUiActionAsync(ApplyDnsSettingsAsync);
        }
        finally
        {
            _isApplyingDns = false;
            DnsEditor.IsEnabled = true;
            AdapterTargetComboBox.IsEnabled = true;
            AdapterRefreshButton.IsEnabled = true;
            UpdateRenewAvailability();
            DnsRefreshButton.IsEnabled = true;
            DnsFlushButton.IsEnabled = true;
            UpdateDnsApplyAvailability();
        }
    }

    private async void ToolsRenewDhcp_Click(object sender, RoutedEventArgs e)
    {
        if (AdapterTargetComboBox.SelectedItem is not NetworkAdapterCandidate { IsUp: true, SupportsIpv4: true, IsDhcpEnabled: true } target)
        {
            SetDhcpOperationMessage("SelectDhcpAdapter", false);
            return;
        }
        using (SetBusy(AdapterRenewDhcpButton))
        {
            AdapterTargetComboBox.IsEnabled = false;
            AdapterRefreshButton.IsEnabled = false;
            DnsRefreshButton.IsEnabled = false;
            UpdateDnsApplyAvailability();
            try
            {
                if (!await ConfirmActionAsync(_localizer.T("ConfirmDhcpTitle"),
                    string.Format(_localizer.T("ConfirmTargetDhcp"), target.Name)))
                {
                    SetDhcpOperationMessage("ActionCancelled", false);
                    return;
                }
                await RunUiActionAsync(async () => await RunExclusiveNetworkActionAsync(async () =>
                {
                    var commandStarted = false;
                    try
                    {
                        var current = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(adapter => adapter.Id == target.Id);
                        if (current is null || !NetworkAdapterSelection.CanRenewDhcp(target, ReadDhcpCandidate(current)))
                        {
                            SetDhcpOperationMessage("NetworkTargetChanged", false);
                            return false;
                        }
                        SetDhcpOperationMessage("DhcpRenewingTarget", false, target.Name);
                        commandStarted = true;
                        var result = await _networkConfiguration.RenewDhcpAsync(target.Name);
                        var refreshed = RefreshConfiguration();
                        var status = SetDhcpOperationMessage(result.Success ? "DhcpTargetDone" : "DhcpTargetFailed", !refreshed, target.Name, result.ExitCode);
                        NetworkLog(status, result.Success ? UiLogLevel.Information : UiLogLevel.Error);
                        if (!string.IsNullOrWhiteSpace(result.Output)) NetworkLog(result.Output);
                        ShowFeedback(_localizer.T(result.Success ? "CommandCompletedTitle" : "ActionFailedTitle"), status,
                            result.Success && refreshed ? FeedbackSeverity.Success : FeedbackSeverity.Warning);
                        return result.Success;
                    }
                    catch (Exception ex) when (ex is NetworkInformationException or System.ComponentModel.Win32Exception or InvalidOperationException or IOException or OperationCanceledException)
                    {
                        var refreshed = RefreshConfiguration();
                        var status = SetDhcpOperationMessage(commandStarted ? "DhcpInterruptedCheckCurrent" : "NetworkTargetChanged", !refreshed, target.Name);
                        NetworkLog($"{target.Name}: {ex.Message}", UiLogLevel.Error);
                        ShowFeedback(_localizer.T("ActionFailedTitle"), status, FeedbackSeverity.Warning);
                        return false;
                    }
                }));
            }
            finally
            {
                AdapterTargetComboBox.IsEnabled = true;
                AdapterRefreshButton.IsEnabled = true;
                DnsRefreshButton.IsEnabled = true;
                UpdateRenewAvailability();
                UpdateDnsApplyAvailability();
            }
        }
        UpdateRenewAvailability();
    }

    private void AdapterRefresh_Click(object sender, RoutedEventArgs e)
    {
        RefreshConfiguration();
    }

    private async void QualityRun_Click(object sender, RoutedEventArgs e)
    {
        await RunQualityCheckAsync();
    }

    private async void WebsiteRun_Click(object sender, RoutedEventArgs e)
    {
        await RunUiActionAsync(() => RunWebsiteTestAsync(_localizer.T("CustomWebsite"), WebsiteUrlTextBox.Text));
    }

    private async void WebsitePreset_Click(object sender, RoutedEventArgs e)
    {
        if (!_websiteSession.IsBusy && sender is Button button && button.Tag is string url)
        {
            WebsiteUrlTextBox.Text = url;
            await RunUiActionAsync(() => RunWebsiteTestAsync(button.Content?.ToString() ?? url, url));
        }
    }

    private async void IpInfoRefresh_Click(object sender, RoutedEventArgs e)
    {
        await RunUiActionAsync(() => RefreshPublicIpInfoAsync(forceRefresh: true, isAuto: false));
    }

    private void IpInfoAutoQuery_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        _settings.AutoQueryPublicIpOnOpen = IpInfoAutoQueryCheckBox.IsChecked == true;
        SaveSettings();
        if (_settings.AutoQueryPublicIpOnOpen && ResolveActiveWorkspacePage() == WorkspacePageKind.IpInfo
            && !_ipSession.IsBusy && _publicIpInfo.PeekCached() is null)
        {
            _ = RefreshPublicIpInfoAsync(forceRefresh: false, isAuto: true);
        }
    }

    private async void ReportRun_Click(object sender, RoutedEventArgs e)
    {
        await RunUiActionAsync(RunDiagnosticReportAsync);
    }

    private void ToolsNetworkSettings_Click(object sender, RoutedEventArgs e)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = "ms-settings:network-status",
            UseShellExecute = true
        });
        SetToolOutput(_localizer.T("OpenNetworkSettings"));
    }

    private void ThemeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || ThemeComboBox.SelectedItem is not ComboBoxItem item || item.Tag is not string themeMode)
        {
            return;
        }

        if (_settings.Theme == themeMode)
        {
            return;
        }

        _settings.Theme = themeMode;
        SaveSettings();
        App.ApplyConfiguredTheme(themeMode);
    }

    private void LanguageComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LanguageComboBox.SelectedItem is not ComboBoxItem item || item.Tag is not string language)
        {
            return;
        }

        _settings.Language = language;
        _localizer.SetLanguage(language);
        ApplyLanguage();
        SaveSettings();
    }

    private void CloseBehaviorComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CloseBehaviorComboBox.SelectedItem is ComboBoxItem item && item.Tag is string behavior)
        {
            _settings.CloseBehavior = behavior;
            SaveSettings();
        }
    }

    private void SettingsCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded)
        {
            return;
        }

        _settings.StartMonitoringOnLaunch = StartMonitoringOnLaunchCheckBox.IsChecked == true;
        _settings.StartMinimizedToTray = StartMinimizedToTrayCheckBox.IsChecked == true;
        SaveSettings();
    }

    private async Task RefreshUserLogonStartupAsync()
    {
        _isSyncingUserLogonStartup = true;
        StartOnUserLogonCheckBox.IsEnabled = false;
        try
        {
            var enabled = await Task.Run(_userLogonStartup.IsEnabled);
            StartOnUserLogonCheckBox.IsChecked = enabled;
            _userLogonStartupStatusKey = enabled ? "UserLogonStartupEnabled" : "UserLogonStartupDisabled";
        }
        catch
        {
            _userLogonStartupStatusKey = "UserLogonStartupFailed";
            throw;
        }
        finally
        {
            UserLogonStartupStatusText.Text = _localizer.T(_userLogonStartupStatusKey);
            StartOnUserLogonCheckBox.IsEnabled = true;
            _isSyncingUserLogonStartup = false;
        }
    }

    private async void UserLogonStartup_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isSyncingUserLogonStartup) return;
        var enabled = StartOnUserLogonCheckBox.IsChecked == true;
        await RunUiActionAsync(async () =>
        {
            StartOnUserLogonCheckBox.IsEnabled = false;
            try { await Task.Run(() => _userLogonStartup.SetEnabled(enabled)); }
            finally { await RefreshUserLogonStartupAsync(); }
        });
    }

    private async void ScheduledStartup_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isSyncingScheduledStartup)
        {
            return;
        }

        var enable = ScheduledStartupCheckBox.IsChecked == true;
        if (!enable
            && !await ConfirmActionAsync(
                _localizer.T("ScheduledStartupDisableConfirmTitle"),
                _localizer.T("ScheduledStartupDisableConfirmMessage")))
        {
            _isSyncingScheduledStartup = true;
            ScheduledStartupCheckBox.IsChecked = true;
            _isSyncingScheduledStartup = false;
            return;
        }

        await RunUiActionAsync(async () =>
        {
            var revision = ++_scheduledStartupRevision;
            ScheduledStartupCheckBox.IsEnabled = false;
            try
            {
                (bool Success, bool TimedOut) outcome;
                try
                {
                    outcome = enable
                        ? await SetScheduledStartupAsync(register: true)
                        : await SetScheduledStartupAsync(register: false);
                }
                catch
                {
                    // 进程启动失败等异常路径须立即恢复上次确认勾选值，避免界面保留用户误点的新状态。
                    var failKey = enable ? "ScheduledStartupEnableFailed" : "ScheduledStartupDisableFailed";
                    _scheduledStartupStatusOverrideKey = failKey;
                    _isSyncingScheduledStartup = true;
                    try
                    {
                        ScheduledStartupCheckBox.IsChecked = _lastConfirmedScheduledStartupChecked;
                        ScheduledStartupStatusText.Text = _localizer.T(failKey);
                    }
                    finally
                    {
                        _isSyncingScheduledStartup = false;
                    }
                    throw;
                }

                var preserveKey = outcome.TimedOut
                    ? "ScheduledStartupTimeoutStatus"
                    : outcome.Success
                        ? null
                        : (enable ? "ScheduledStartupEnableFailed" : "ScheduledStartupDisableFailed");
                await RefreshScheduledStartupSettingAsync(preserveStatusKey: preserveKey, expectedRevision: revision);
                if (!outcome.Success)
                {
                    Log(_localizer.T(preserveKey!));
                }
            }
            finally
            {
                ScheduledStartupCheckBox.IsEnabled = true;
            }
        });
    }


    private void RootNavigation_SelectionChanged(Wpf.Ui.Controls.NavigationView sender, RoutedEventArgs args)
    {
        if (sender.SelectedItem is Wpf.Ui.Controls.NavigationViewItem item)
        {
            ShowPanelByTag(item.Tag?.ToString());
        }
    }

    private void WorkspaceTab_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (sender != e.OriginalSource || sender is not TabControl { IsVisible: true }) return;
        PanelNavigationPresenter.Show(this, sender == ToolsTabControl ? "ToolsPanel" : sender == ReportsTabs ? "ReportsWorkspace" : "ConfigurationWorkspace", _localizer);
        NotifyWorkspaceNavigation();
    }

    private Button? _metricReturnTarget;

    private void MetricReturn_Click(object sender, RoutedEventArgs e)
    {
        var target = _metricReturnTarget;
        RootNavigation.SelectPanel("StatusPanel");
        target?.BringIntoView();
        target?.Focus();
    }

    private void OpenDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        RootNavigation.SelectPanel("ToolsPanel");
        ShowPanelByTag("QualityPanel");
        _metricReturnTarget = sender as Button;
        MetricReturnButton.Visibility = Visibility.Visible;
        MetricReturnButton.Focus();
        var group = (sender as Button)?.Tag as string;
        if (_reportSelection.Diagnostics(group) is not { } target)
        {
            if (_qualitySession.ClearPreview()) RefreshQualityUi();
            return;
        }
        if (!_qualitySession.Preview(target.Report, target.Origin)) return;
        RefreshQualityUi();
        if (target.Report != _reportSelection.Report)
            QualityScopeText.Text += " · " + _localizer.T("MetricSkipped");
        if (target.Index < 0) return;
        QualityProbeGrid.SelectedIndex = target.Index;
        QualityProbeGrid.ScrollIntoView(_qualityRows[target.Index]);
    }

    private void ShowPanelByTag(string? tag) => ShowPanelByTag(tag, triggerAutoLoad: true);

    private void ShowPanelByTag(string? tag, bool triggerAutoLoad)
    {
        PanelNavigationPresenter.Show(this, tag, _localizer);
        if (tag is not ("QualityPanel" or "ToolsPanel"))
        {
            _metricReturnTarget = null;
            MetricReturnButton.Visibility = Visibility.Collapsed;
        }
        if (tag == "LogPanel") UpdateLogViewInfo();
        RenderCurrentWifi();
        if (tag == "SettingsPanel" && _updateSession is not null)
        {
            LoadPreviousUpdateResult();
            ApplyUpdateText();
        }
        if (tag == "WifiPanel" && triggerAutoLoad) _ = RefreshCurrentWifiAsync();
        if (triggerAutoLoad) NotifyWorkspaceNavigation();
    }

    private async Task StartMonitoringAsync(bool checkImmediately = true)
    {
        if (_isNetworkActionRunning || _resourcesCleaned) return;
        // 开始监控始终使用已保存策略，不隐式应用表单中的未保存编辑。
        _monitorLease ??= MonitoringLease.TryAcquire(GuardianPaths.MachineDirectory);
        if (_monitorLease is null)
        {
            var background = GuardianStatusStore.Read(GuardianPaths.MachineDirectory);
            var presentation = MonitorStatusPresentation.Create(false, false, background, DateTimeOffset.UtcNow, _localizer);
            var message = _localizer.T(presentation.HasBackground ? "BackgroundAlreadyActiveHint" : "MonitorLeaseUnavailableHint");
            Log(message);
            ShowFeedback(_localizer.T(presentation.HasBackground ? "BackgroundMonitoring" : "MonitorLeaseUnavailable"), message, FeedbackSeverity.Warning);
            UpdateMonitorStatus();
            return;
        }
        _engine.Start(checkImmediately ? null : TimeSpan.FromSeconds(30));
        if (checkImmediately) await RunCheckAsync();
    }

    private void StopMonitoring()
    {
        _engine.Stop();
        // 已开始的恢复收尾结束前不能将控制权交给另一进程。
        _ = ReleaseMonitorLeaseWhenIdleAsync();
    }

    private Task ReleaseMonitorLeaseWhenIdleAsync(CancellationToken token = default)
        => ApplicationExitCoordinator.WaitForIdleAsync(() => _engine.IsChecking, () =>
    {
        if (!_engine.IsMonitoring)
        {
            _monitorLease?.Dispose();
            _monitorLease = null;
        }
    }, token);

    private async Task RunCheckAsync()
    {
        if (_isImmediateCheckRunning || _engine.IsChecking || _resourcesCleaned || _isNetworkActionRunning) return;
        using var cancellation = new CancellationTokenSource();
        _immediateCheckCancellation = cancellation;
        _isImmediateCheckRunning = true;
        UpdateMonitorStatus();
        try
        {
            var policySnapshot = _settings.CreateSnapshot().Policy;
            if (_engine.IsMonitoring)
            {
                await _engine.CheckNowAsync();
            }
            else
            {
                // 手动检测只读，不能绕过后台控制锁自动启用网卡。
                var diagnostics = await _wifi.GetAdapterDiagnosticsAsync(cancellation.Token);
                var ssid = await _wifi.GetCurrentSsidAsync(cancellation.Token);
                var report = await _connectivityTester.RunFullCheckAsync(policySnapshot, ssid, diagnostics, cancellation.Token);
                if (!_resourcesCleaned) ApplyReport(report, ConnectivityReportOrigin.Manual);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!_resourcesCleaned)
            {
                Log(ex.Message, UiLogLevel.Error);
                ShowFeedback(_localizer.T("ActionFailedTitle"), ex.Message, FeedbackSeverity.Warning);
            }
        }
        finally
        {
            _isImmediateCheckRunning = false;
            _immediateCheckCancellation = null;
            if (!_resourcesCleaned) UpdateMonitorStatus();
        }
    }

    private void Engine_StateChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            CheckNowButton.IsEnabled = !_engine.IsChecking;
            UpdateMonitorStatus();
        });
    }

    private void Engine_CheckCompleted(object? sender, CheckCompletedEventArgs e)
    {
        _journal.RecordCheck(e.Report.State, e.Report.Ok);
        Dispatcher.BeginInvoke(() =>
        {
            ApplyReport(e.Report);
            RecordCheckObservability(e.Report);
            UpdateWeeklySummary();
            EngineLog($"{e.Report.CheckedAt:yyyy-MM-dd HH:mm:ss}  {_localizer.T(e.Report.IsLightweight ? "LightweightCheck" : "FullDiagnosticCheck")} · {StateText(e.Report.State)}: {LocalizeSummary(e.Report.Summary)}", e.Report.Ok ? UiLogLevel.Information : UiLogLevel.Warning);
            SetToolOutput($"{StateText(e.Report.State)}{Environment.NewLine}{LocalizeSummary(e.Report.Summary)}");
        });
    }

    private void Engine_ProfileRecoveryResult(object? sender, ProfileRecoveryResultEventArgs e)
    {
        Dispatcher.BeginInvoke(() => MarkProfileRecoveryResult(e.Ssid, e.Succeeded));
    }

    private void Engine_Event(object? sender, EngineEventArgs e)
    {
        Dispatcher.BeginInvoke(() => HandleEngineEvent(e));
    }

    private void HandleEngineEvent(EngineEventArgs e)
    {
        HandleOperationsEngineEvent(e);
        var args = e.Args;
        switch (e.Kind)
        {
            case EngineEventKind.MonitorStarted:
                EngineLog(_localizer.T("MonitorStartedLog"));
                break;
            case EngineEventKind.MonitorStopped:
                EngineLog(_localizer.T("MonitorStoppedLog"));
                break;
            case EngineEventKind.TryingEnableWifiAdapter:
                EngineLog(string.Format(_localizer.T("TryingEnableWifiAdapter"), args[0]));
                break;
            case EngineEventKind.WifiAdapterEnabled:
                EngineLog(_localizer.T("WifiAdapterEnabled"));
                break;
            case EngineEventKind.WifiAdapterEnableFailed:
                EngineLog(_localizer.T("WifiAdapterEnableFailed"), UiLogLevel.Error);
                break;
            case EngineEventKind.CheckError:
                EngineLog(args[0]?.ToString() ?? _localizer.T("CheckFailedLog"), UiLogLevel.Error);
                break;
            case EngineEventKind.RecoveryCooldownActive:
                if (args.Count >= 4 && args[3] is true && args[1] is int failedRounds && args[2] is int targetRounds)
                {
                    EngineLog(string.Format(_localizer.T("RecoveryCooldownActiveWithEscalation"),
                        FormatDuration((TimeSpan)args[0]!), failedRounds, targetRounds));
                }
                else
                {
                    EngineLog(string.Format(_localizer.T("RecoveryCooldownActive"), FormatDuration((TimeSpan)args[0]!)));
                }
                break;
            case EngineEventKind.RecoveryStarted:
                _journal.RecordRecoveryStarted(args[0] is int streak ? streak : 0);
                EngineLog(string.Format(_localizer.T("RecoveryStarted"), args[0]));
                break;
            case EngineEventKind.RecoveryDnsFlush:
                EngineLog(_localizer.T("RecoveryDnsFlush"));
                break;
            case EngineEventKind.RecoveryDnsFlushCompleted:
            {
                var label = _localizer.T("FlushDns");
                EngineLog(args[0] is true
                    ? string.Format(_localizer.T("CommandDone"), label)
                    : string.Format(_localizer.T("CommandFailed"), label, args[1]),
                    args[0] is true ? UiLogLevel.Information : UiLogLevel.Warning);
                if (args[2] is string output && !string.IsNullOrWhiteSpace(output))
                {
                    EngineLog(output, args[0] is true ? UiLogLevel.Information : UiLogLevel.Warning);
                }

                break;
            }
            case EngineEventKind.RecoveryPortalAuthStarted:
                Log(string.Format(_localizer.T("RecoveryPortalAuthStarted"), args[0], args[1]), source: UiLogSource.Recovery);
                break;
            case EngineEventKind.RecoveryPortalAuthCompleted:
                Log(string.Format(_localizer.T("RecoveryPortalAuthCompleted"), args[0], args[1], args[2]), source: UiLogSource.Recovery);
                break;
            case EngineEventKind.RecoveryPortalAuthPaused:
            {
                var pausedSsid = args[0]?.ToString() ?? "";
                var reason = args[1]?.ToString() ?? "";
                var pausedMessage = string.Format(_localizer.T("RecoveryPortalAuthPaused"), pausedSsid, reason);
                Log(pausedMessage, UiLogLevel.Warning, UiLogSource.Recovery);
                var targetProfile = _profiles.FirstOrDefault(p => SsidEquals(p.Ssid, pausedSsid));
                if (targetProfile?.PortalAuth is not null)
                {
                    targetProfile.PortalAuth.Paused = true;
                    targetProfile.PortalAuth.PauseReason = reason;
                    targetProfile.PortalAuth.LastFailureSummary = reason;
                    SaveSettings();
                    ProfileGrid.Items.Refresh();
                }
                if (!IsVisible || WindowState == WindowState.Minimized)
                    ShowTrayBalloon(pausedMessage, Forms.ToolTipIcon.Warning);
                break;
            }
            case EngineEventKind.RecoveryReconnectCurrent:
                Log(string.Format(_localizer.T("RecoveryReconnectCurrent"), args[0]), source: UiLogSource.Recovery);
                break;
            case EngineEventKind.RecoverySwitchWifi:
                Log(string.Format(_localizer.T("RecoverySwitchWifi"), args[0]), source: UiLogSource.Recovery);
                break;
            case EngineEventKind.RecoveryWifiSwitchSummary:
                EngineLog(args.ElementAtOrDefault(6) is WifiSwitchSummary summary
                    ? summary.Format(_localizer.T("RecoveryWifiSwitchDetails"), _localizer.T(summary.Retry ? "BackupRetry" : "BackupSwitch"))
                    : string.Format(_localizer.T("RecoveryWifiSwitchSummary"), args[0], args[1], args[2], args[3], args[4], args[5]));
                break;
            case EngineEventKind.RecoveryWifiConnected:
            {
                _journal.RecordRecoveryResult(true, args[0]?.ToString());
                var connectedMessage = string.Format(_localizer.T("RecoveryWifiConnected"), args[0]);
                EngineLog(connectedMessage);
                if (!IsVisible || WindowState == WindowState.Minimized)
                {
                    ShowTrayBalloon(connectedMessage, Forms.ToolTipIcon.Info);
                }

                SaveSettings();
                UpdateWeeklySummary();
                break;
            }
            case EngineEventKind.RecoveryNoActionsEnabled:
                if (args.Count > 0 && args[0] is string noActionReason && !string.IsNullOrWhiteSpace(noActionReason))
                    EngineLog(string.Format(_localizer.T("RecoveryNoActionsEnabledWithReason"), noActionReason));
                else
                    EngineLog(_localizer.T("RecoveryNoActionsEnabled"));
                break;
            case EngineEventKind.RecoveryFailed:
            {
                _journal.RecordRecoveryResult(false, null);
                SaveSettings();
                var failedMessage = _localizer.T("RecoveryFailed");
                EngineLog(failedMessage, UiLogLevel.Warning);
                if (!IsVisible || WindowState == WindowState.Minimized)
                {
                    ShowTrayBalloon(failedMessage, Forms.ToolTipIcon.Error);
                }

                UpdateWeeklySummary();
                break;
            }
            case EngineEventKind.HighRiskCooldownActive:
                EngineLog(string.Format(_localizer.T("HighRiskCooldownActive"), FormatDuration((TimeSpan)args[0]!)));
                break;
            case EngineEventKind.HighRiskActionStarted:
            {
                var message = string.Format(_localizer.T("HighRiskActionStarted"), args[0]);
                EngineLog(message, UiLogLevel.Warning);
                ShowTrayBalloon(message);
                break;
            }
            case EngineEventKind.HighRiskActionCompleted:
            {
                var action = args[0]?.ToString() ?? "";
                var commandOk = args[1] is true;
                var networkOk = args[2] is true;
                _journal.RecordHighRisk(action, commandOk, networkOk);
                HighRiskAlertWriter.Write(new HighRiskAlert(
                    DateTimeOffset.Now, action, commandOk, networkOk,
                    args[3]?.ToString(), args[4]?.ToString()));
                var message = string.Format(
                    _localizer.T("HighRiskActionDone"),
                    action,
                    _localizer.T(commandOk ? "HighRiskCmdOk" : "HighRiskCmdFailed"),
                    _localizer.T(networkOk ? "HighRiskNetRecovered" : "HighRiskNetStillDown"));
                EngineLog(message, commandOk && networkOk ? UiLogLevel.Information : UiLogLevel.Warning);
                ShowTrayBalloon(message);
                UpdateWeeklySummary();
                break;
            }
        }
    }

    private void HighRiskCheckBox_Checked(object sender, RoutedEventArgs e)
    {
        if (_isSyncingHighRiskToggle || _settings.Policy.EnableHighRiskRecovery)
        {
            return;
        }

        var result = DialogPresentation.Show(this,
            _localizer.T("HighRiskConfirmTitle"), _localizer.T("HighRiskConfirmText"),
            DialogPresentation.YesButtonText, DialogPresentation.NoButtonText,
            dangerous: true, defaultCancel: true);
        if (result != Wpf.Ui.Controls.MessageBoxResult.Primary)
        {
            _isSyncingHighRiskToggle = true;
            HighRiskCheckBox.IsChecked = false;
            _isSyncingHighRiskToggle = false;
        }
    }

    private void ShowTrayBalloon(string message, Forms.ToolTipIcon icon = Forms.ToolTipIcon.Warning)
    {
        try
        {
            if (!_isNotifyIconDisposed)
            {
                _notifyIcon.ShowBalloonTip(5000, _localizer.T("AppTitle"), message, icon);
            }
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static List<string> ParseProbeHosts(string text)
    {
        return text
            .Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
    }

    private void UpdateFirstRunGuide()
    {
        if (_isFirstRun && _profiles.Count > 0 && _engine.IsMonitoring)
        {
            _isFirstRun = false;
        }

        FirstRunGuideText.Visibility = _isFirstRun ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateWeeklySummary()
    {
        try
        {
            ApplyWeeklySummary(_journal.GetSummary());
        }
        catch (Exception ex)
        {
            WeeklySummaryText.Text = ex.Message;
            WeeklyOutagesText.Text = WeeklyRateText.Text = "—";
        }
    }

    private void ApplyWeeklySummary(WeeklySummary summary)
    {
        WeeklyOutagesText.Text = summary.OutageEpisodes.ToString();
        WeeklyRateText.Text = DashboardPresentation.SuccessRate(summary.RecoverySuccesses, summary.RecoveryAttempts);
        WeeklySummaryText.Text = string.Format(_localizer.T("WeeklySummary"),
            summary.OutageEpisodes, summary.RecoverySuccesses, summary.RecoveryAttempts);
    }

    private async void ExportLogs_Click(object sender, RoutedEventArgs e)
    {
        if (_exportingLogs || _resourcesCleaned) return;
        _exportingLogs = true;
        ExportLogsButton.IsEnabled = false;
        try
        {
            var choice = new LogExportDialog(_localizer) { Owner = this };
            if (choice.ShowDialog() != true || _resourcesCleaned) return;
            var picker = new Microsoft.Win32.OpenFolderDialog { Title = _localizer.T("LogExportChoose") };
            if (picker.ShowDialog(this) != true || _resourcesCleaned) return;

            ExportLogsButton.Content = _localizer.T("LogExportBusy");
            var parent = picker.FolderName;
            var sources = LogSources();
            var options = choice.Options;
            var language = new Localizer();
            language.SetLanguage(_localizer.Language);
            var result = await Task.Run(() => EventLogExporter.Export(parent, sources, options, language, DateTimeOffset.Now));
            if (_resourcesCleaned) return;

            var message = EventLogExporter.Summary(result, _localizer) + Environment.NewLine + result.Folder;
            var severity = result.Failed > 0 && result.Copied == 0 ? FeedbackSeverity.Danger
                : result.Failed > 0 || result.InvalidRecords > 0 ? FeedbackSeverity.Warning
                : result.Copied == 0 ? FeedbackSeverity.Info : FeedbackSeverity.Success;
            RootSnackbar.ShowMessage(_localizer.T("ExportLogs"), message, severity.ToString(),
                _localizer.T("LogExportOpen"), () =>
                {
                    try
                    {
                        if (!Directory.Exists(result.Folder)) throw new DirectoryNotFoundException();
                        Process.Start(new ProcessStartInfo(result.Folder) { UseShellExecute = true })?.Dispose();
                    }
                    catch (Exception)
                    {
                        ShowFeedback(_localizer.T("ExportLogs"), _localizer.T("LogExportOpenFailed"), FeedbackSeverity.Warning);
                    }
                });
        }
        catch (Exception ex)
        {
            if (!_resourcesCleaned)
                ShowFeedback(_localizer.T("ExportLogs"), string.Format(_localizer.T("ExportLogsFailed"), ex.Message), FeedbackSeverity.Danger);
        }
        finally
        {
            _exportingLogs = false;
            if (!_resourcesCleaned)
            {
                ExportLogsButton.Content = _localizer.T("ExportLogs");
                ExportLogsButton.IsEnabled = true;
            }
        }
    }

    private void MarkProfileRecoveryResult(string ssid, bool succeeded)
    {
        var profile = _profiles.FirstOrDefault(item => SsidEquals(item.Ssid, ssid));
        if (profile is null)
        {
            return;
        }

        if (succeeded)
        {
            profile.LastSuccessAt = DateTimeOffset.Now;
            return;
        }

        profile.LastFailureAt = DateTimeOffset.Now;
        profile.FailureCount++;
        ProfileGrid.Items.Refresh();
    }

    private async Task AddWifiProfileAsync(NearbyWifiRow? network, string? initialPassword = null)
    {
        if (_isNetworkActionRunning || _resourcesCleaned) return;
        if (network is not null)
        {
            var preExisting = _profiles.FirstOrDefault(profile => SsidEquals(profile.Ssid, network.Ssid));
            if (preExisting is not null)
            {
                await ConfigureProfileCredentialAsync(preExisting, initialPassword);
                return;
            }
        }

        var dialog = new AddWifiDialog(_localizer, network is null ? null : ToWifiNetwork(network), initialPassword,
            _nearbyNetworks.Select(row => row.Authentication)) { Owner = this };
        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.Ssid))
        {
            return;
        }

        if (!dialog.SaveToWindows)
        {
            SetWifiSelectionMessage(_localizer.T("WifiCredentialMustSave"));
            Log(_localizer.T("WifiCredentialMustSave"));
            return;
        }

        var auth = dialog.Authentication;
        await ExecuteCredentialValidationTransactionAsync(
            targetSsid: dialog.Ssid,
            authentication: auth,
            isSecure: ResolveDialogIsSecure(network, auth),
            password: dialog.Password,
            editingProfile: null,
            originalProfileSsid: null);
    }

    private async Task ConfigureProfileCredentialAsync(WifiProfile profile, string? initialPassword = null)
    {
        if (_isNetworkActionRunning || _resourcesCleaned) return;
        var originalSsid = profile.Ssid;
        var network = new WifiNetwork(
            profile.Ssid,
            0,
            string.IsNullOrWhiteSpace(profile.Security) ? "WPA2-Personal" : profile.Security,
            "",
            WifiAuthenticationPolicy.Classify(profile.Security) != WifiAuthKind.Open,
            true);
        var dialog = new AddWifiDialog(_localizer, network, initialPassword,
            _nearbyNetworks.Select(row => row.Authentication)) { Owner = this };
        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.Ssid))
        {
            return;
        }

        var ssid = dialog.Ssid;
        if (!SsidEquals(ssid, originalSsid)
            && _profiles.Any(item => SsidEquals(item.Ssid, ssid)))
        {
            var existsMsg = string.Format(_localizer.T("WifiProfileExists"), ssid);
            SetWifiSelectionMessage(existsMsg);
            Log(existsMsg);
            return;
        }

        if (!dialog.SaveToWindows)
        {
            SetWifiSelectionMessage(_localizer.T("WifiCredentialMustSave"));
            Log(_localizer.T("WifiCredentialMustSave"));
            return;
        }

        var auth = dialog.Authentication;
        await ExecuteCredentialValidationTransactionAsync(
            targetSsid: ssid,
            authentication: auth,
            isSecure: WifiAuthenticationPolicy.Classify(auth) != WifiAuthKind.Open,
            password: dialog.Password,
            editingProfile: profile,
            originalProfileSsid: originalSsid);
    }

    private static bool ResolveDialogIsSecure(NearbyWifiRow? network, string authentication)
    {
        if (network is not null && string.Equals(authentication.Trim(), network.Authentication.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return network.IsSecure;
        }
        return WifiAuthenticationPolicy.Classify(authentication) != WifiAuthKind.Open;
    }

    private async Task ExecuteCredentialValidationTransactionAsync(
        string targetSsid,
        string authentication,
        bool isSecure,
        string? password,
        WifiProfile? editingProfile,
        string? originalProfileSsid)
    {
        string? completedMessage = null;
        await RunExclusiveNetworkActionAsync(async token =>
        {
            WifiProfile? liveExisting;
            string? replaceProfileSsid = null;
            if (editingProfile is not null)
            {
                liveExisting = _profiles.FirstOrDefault(p => ReferenceEquals(p, editingProfile))
                    ?? _profiles.FirstOrDefault(p => SsidEquals(p.Ssid, originalProfileSsid));
                if (liveExisting is null)
                {
                    completedMessage = _localizer.T("SelectProfileFirst");
                    SetWifiSelectionMessage(completedMessage);
                    return false;
                }
                var renamed = !SsidEquals(targetSsid, liveExisting.Ssid);
                if (renamed && _profiles.Any(item => !ReferenceEquals(item, liveExisting) && SsidEquals(item.Ssid, targetSsid)))
                {
                    completedMessage = string.Format(_localizer.T("WifiProfileExists"), targetSsid);
                    SetWifiSelectionMessage(completedMessage);
                    NetworkLog(completedMessage, UiLogLevel.Warning);
                    return false;
                }
                if (renamed) replaceProfileSsid = liveExisting.Ssid;
            }
            else
            {
                liveExisting = _profiles.FirstOrDefault(p => SsidEquals(p.Ssid, targetSsid));
            }

            var validating = string.Format(_localizer.T("WifiCredentialValidating"), targetSsid);
            SetWifiSelectionMessage(validating);
            NetworkLog(validating);

            var txRequest = WifiDirectConnectRequest.ForValidation(
                targetSsid, authentication, isSecure, password, liveExisting, replaceProfileSsid);

            var outcome = await ExecuteWifiTransactionAsync(txRequest, token);
            completedMessage = outcome.Message;
            return outcome.Success;
        });

        if (!_resourcesCleaned && completedMessage is not null) SetWifiSelectionMessage(completedMessage);
    }

    private async Task<(bool Success, string? Message)> ExecuteWifiTransactionAsync(
        WifiDirectConnectRequest request, CancellationToken token)
    {
        var validate = request.ReturnToPreviousNetwork;
        var tx = new WifiDirectConnectTransaction(_wifi, _connectivityTester,
            connectionTimeout: validate ? WifiValidationTimeout : null, restoreTimeout: WifiRestoreTimeout);
        var result = await tx.ExecuteAsync(request, _settings, _profiles, snapshot => _store.Save(snapshot),
            ConfirmWifiValidationAsync, token, onWarning: warning => NetworkLog(warning, UiLogLevel.Warning));
        if (result.TouchedWindowsProfile) _wifiEditVersion++;
        if (_resourcesCleaned) return (result.Connected, null);

        var ssid = request.Ssid;
        if (result.SavedSettingsSnapshot is { } snapshot)
        {
            ApplySavedWifiSettingsSnapshot(snapshot, ssid, request.ReplaceProfileSsid);
            if (validate && !request.ExistingInRecoveryList)
                ProfileGrid.SelectedItem = _profiles.FirstOrDefault(p => SsidEquals(p.Ssid, ssid));
            UpdateFirstRunGuide();
        }
        // 事务只返回实际停留网络的报告，回切后使用复测结果。
        if (result.Report is { } report) ApplyReport(report, ConnectivityReportOrigin.Manual);

        var failure = result.FailureKind;
        if (failure == WifiDirectConnectFailureKind.CancelledByUser)
        {
            var cancelled = _localizer.T("ActionCancelled");
            SetWifiSelectionMessage(cancelled);
            NetworkLog(cancelled);
            return (false, cancelled);
        }

        string message;
        if (failure == WifiDirectConnectFailureKind.LocalSettingsSaveFailed)
        {
            var key = validate ? "WifiCredentialLocalSaveFailed" : "WifiConnectLocalSaveFailed";
            message = string.Format(_localizer.T(key), ssid, result.Error ?? "");
        }
        else if (failure == WifiDirectConnectFailureKind.ConnectionFailed)
        {
            var key = validate ? "WifiCredentialValidationFailed"
                : string.IsNullOrWhiteSpace(result.Error) ? "ManualWifiFailed" : "ManualWifiRejected";
            message = string.Format(_localizer.T(key), ssid);
            if (!string.IsNullOrWhiteSpace(result.Error)) message += " " + result.Error;
        }
        else if (failure != WifiDirectConnectFailureKind.None)
        {
            message = !string.IsNullOrWhiteSpace(result.Error) ? result.Error
                : string.Format(_localizer.T(validate ? "WifiCredentialSaveFailed" : "WifiConnectSaveFailed"), ssid);
        }
        else
        {
            var key = validate
                ? result.RestoredPreviousNetwork == false ? "WifiCredentialValidatedRestoreFailed" : "WifiCredentialValidated"
                : result.Report?.Ok == true ? "ManualWifiConnected" : "ManualWifiNoInternet";
            message = string.Format(_localizer.T(key), ssid);
        }

        if (failure != WifiDirectConnectFailureKind.None && result.RestoredPreviousNetwork == false)
            message += " " + _localizer.T("WifiRestorePreviousCheckHint");
        var success = result.Connected && failure == WifiDirectConnectFailureKind.None;
        var warning = !success || result.RestoredPreviousNetwork == false || (!validate && result.Report?.Ok != true);
        SetWifiSelectionMessage(message);
        NetworkLog(message, warning ? UiLogLevel.Warning : UiLogLevel.Information);
        ShowFeedback(_localizer.T(validate ? "Wifi" : "Connect"), message,
            warning ? FeedbackSeverity.Warning : FeedbackSeverity.Success);
        return (validate ? success : result.Connected, message);
    }

    private async Task<bool> ConfirmWifiValidationAsync(string? currentSsid, string targetSsid)
    {
        var current = string.IsNullOrWhiteSpace(currentSsid) ? "-" : currentSsid;
        var message = string.Format(_localizer.T("WifiCredentialRemoteConfirmMessage"), targetSsid, current);
        return await ConfirmActionAsync(_localizer.T("WifiCredentialRemoteConfirmTitle"), message);
    }

    private async Task CleanupTemporaryWifiProfilesAsync()
    {
        var removed = await _wifi.CleanupTemporaryProfilesAsync();
        if (removed > 0)
        {
            Log(string.Format(_localizer.T("TemporaryWifiProfilesCleaned"), removed));
        }
    }

    private static bool SsidEquals(string? left, string? right)
    {
        return RecoveryPlanner.SsidEquals(left, right);
    }

    private async Task ImportSelectedWifiPasswordAsync()
    {
        if (ProfileGrid.SelectedItem is WifiProfile profile)
        {
            var password = await _wifi.GetSavedPasswordAsync(profile.Ssid);
            if (string.IsNullOrWhiteSpace(password))
            {
                Log(string.Format(_localizer.T("WifiPasswordImportFailed"), profile.Ssid));
                return;
            }

            Log(string.Format(_localizer.T("WifiPasswordImported"), profile.Ssid));
            await ConfigureProfileCredentialAsync(profile, password);
            return;
        }

        if (NearbyGrid.SelectedItem is NearbyWifiRow network)
        {
            var password = await _wifi.GetSavedPasswordAsync(network.Ssid);
            if (string.IsNullOrWhiteSpace(password))
            {
                Log(string.Format(_localizer.T("WifiPasswordImportFailed"), network.Ssid));
                return;
            }

            Log(string.Format(_localizer.T("WifiPasswordImported"), network.Ssid));
            await AddWifiProfileAsync(network, password);
            return;
        }

        Log(_localizer.T("SelectWifiForPasswordImport"));
    }

    private void MoveSelectedProfile(int direction)
    {
        if (ProfileGrid.SelectedItem is not WifiProfile profile)
        {
            SetWifiSelectionMessage(_localizer.T("SelectProfileFirst"));
            return;
        }

        var visible = ProfileGrid.Items.Cast<WifiProfile>().ToList();
        var visibleIndex = visible.IndexOf(profile) + direction;
        if (visibleIndex < 0 || visibleIndex >= visible.Count)
        {
            SetWifiSelectionMessage(direction < 0 ? _localizer.T("AlreadyFirstProfile") : _localizer.T("AlreadyLastProfile"));
            return;
        }

        _profiles.Move(_profiles.IndexOf(profile), _profiles.IndexOf(visible[visibleIndex]));
        RenumberProfiles();
        ProfileGrid.SelectedItem = profile;
        SaveSettings();
        RefreshNearbyPriorityMarkers();
        UpdateWifiSelectionUi();
    }

    private void ProfileGrid_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStartPoint = e.GetPosition(null);
        _draggedProfile = GetRowItemAtPoint(e.GetPosition(ProfileGrid));
    }

    private void ProfileGrid_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _draggedProfile is null)
        {
            return;
        }

        var current = e.GetPosition(null);
        if (Math.Abs(current.X - _dragStartPoint.X) > SystemParameters.MinimumHorizontalDragDistance
            || Math.Abs(current.Y - _dragStartPoint.Y) > SystemParameters.MinimumVerticalDragDistance)
        {
            DragDrop.DoDragDrop(ProfileGrid, _draggedProfile, DragDropEffects.Move);
        }
    }

    private void ProfileGrid_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(typeof(WifiProfile)))
        {
            return;
        }

        var source = (WifiProfile)e.Data.GetData(typeof(WifiProfile))!;
        var target = GetRowItemAtPoint(e.GetPosition(ProfileGrid));
        if (target is null || ReferenceEquals(source, target))
        {
            return;
        }

        var sourceIndex = _profiles.IndexOf(source);
        var targetIndex = _profiles.IndexOf(target);
        if (sourceIndex < 0 || targetIndex < 0)
        {
            return;
        }

        _profiles.Move(sourceIndex, targetIndex);
        RenumberProfiles();
        ProfileGrid.SelectedItem = source;
        SaveSettings();
        RefreshNearbyPriorityMarkers();
        UpdateWifiSelectionUi();
    }

    private WifiProfile? GetRowItemAtPoint(Point point)
    {
        return GetRowItemAtPoint<WifiProfile>(ProfileGrid, point);
    }

    private static T? GetRowItemAtPoint<T>(DataGrid grid, Point point) where T : class
    {
        var element = grid.InputHitTest(point) as DependencyObject;
        while (element is not null and not DataGridRow)
        {
            element = VisualTreeHelper.GetParent(element);
        }

        return element is DataGridRow row ? row.Item as T : null;
    }

    private void RenumberProfiles()
    {
        for (var index = 0; index < _profiles.Count; index++)
        {
            _profiles[index].Priority = index + 1;
        }

        ProfileGrid.Items.Refresh();
    }

    private NearbyWifiRow CreateNearbyWifiRow(WifiNetwork network)
    {
        var row = new NearbyWifiRow(
            network.Ssid,
            network.SignalPercent,
            network.Authentication,
            network.Encryption,
            network.IsSecure,
            network.IsConnectable);
        ApplyNearbyPriorityMarker(row);
        return row;
    }

    private WifiNetwork ToWifiNetwork(NearbyWifiRow row)
    {
        return new WifiNetwork(
            row.Ssid,
            row.SignalPercent,
            row.Authentication,
            row.Encryption,
            row.IsSecure,
            row.IsConnectable);
    }

    private void RefreshNearbyPriorityMarkers()
    {
        foreach (var row in _nearbyNetworks)
        {
            ApplyNearbyPriorityMarker(row);
        }

        NearbyGrid.Items.Refresh();
        UpdateEmptyStates();
    }

    private void ApplyNearbyPriorityMarker(NearbyWifiRow row)
    {
        var profile = _profiles.FirstOrDefault(item => SsidEquals(item.Ssid, row.Ssid));
        row.IsInPriorityList = profile is not null;
        row.Priority = _nearbySavedWifi.GetPriority(profile);
        row.PriorityBadge = profile is null
            ? _localizer.T("NotInPriority")
            : row.Priority is { } priority
                ? string.Format(_localizer.T("InPriorityFormat"), priority)
                : _localizer.T("InPriority");
    }

    private void UpdateWifiSelectionUi()
    {
        var nearby = NearbyGrid.SelectedItem as NearbyWifiRow;
        var profile = ProfileGrid.SelectedItem as WifiProfile;
        var hasNearby = nearby is not null;
        var hasProfile = profile is not null;

        if (hasNearby)
        {
            CurrentWifiSelectionText.Text = string.Format(
                _localizer.T("SelectedNearbyWifi"),
                DisplaySsid(nearby!.Ssid),
                nearby.SignalPercent,
                string.IsNullOrWhiteSpace(nearby.Authentication) ? "-" : nearby.Authentication);
            SetWifiSelectionVisual(true);
        }
        else if (profile is not null)
        {
            CurrentWifiSelectionText.Text = string.Format(
                _localizer.T("SelectedProfileWifi"),
                _nearbySavedWifi.GetPriority(profile),
                DisplaySsid(profile.Ssid),
                profile.HasModeConflict ? _localizer.T("WifiModeConflict") : _localizer.T(profile.ParticipatesInRecovery ? "Enabled" : "Disabled"));
            SetWifiSelectionVisual(true);
        }
        else
        {
            CurrentWifiSelectionText.Text = _localizer.T("NoWifiSelected");
            SetWifiSelectionVisual(false);
        }

        var actions = WifiActionAvailability.Create(
            _profiles, profile, nearby?.Ssid, _isNetworkActionRunning, nearby?.IsSecure, nearby?.Authentication);
        AddSelectedMenuItem.IsEnabled = actions.CanAdd;
        SetPasswordMenuItem.IsEnabled = !_isNetworkActionRunning && actions.ConnectTarget is not null;
        ImportPasswordMenuItem.IsEnabled = actions.CanEdit;
        ConfigurePortalAuthMenuItem.IsEnabled = !_isNetworkActionRunning && actions.ConnectTarget is not null;
        SelectedPortalStatusText.Text = SelectedPortalPresentation.Status(actions.ConnectTarget, _localizer);
        EditSelectedPortalButton.Content = _localizer.T(actions.ConnectTarget?.PortalAuth is null ? "SetPortalAuth" : "EditPortalAuth");
        RemoveButton.IsEnabled = !_isNetworkActionRunning && hasProfile;
        ForgetWifiMenuItem.IsEnabled = !_isNetworkActionRunning && profile is { CredentialSaved: true };
        ProfileGrid.IsEnabled = !_isNetworkActionRunning;
        ConnectButton.IsEnabled = actions.CanConnect;
        ConnectButton.ToolTip = _localizer.T(_isNetworkActionRunning ? "ManualNetworkRunning"
            : actions.ConnectMode switch
            {
                WifiConnectMode.SavedProfile => "ConnectWifiTip",
                WifiConnectMode.DirectOpen => "ConnectOpenWifiTip",
                WifiConnectMode.PromptCredential => "ConnectPromptPasswordTip",
                WifiConnectMode.UnsupportedSecurity => "WifiConnectUnsupportedTip",
                _ => "SelectProfileFirst"
            });
        System.Windows.Automation.AutomationProperties.SetHelpText(ConnectButton, ConnectButton.ToolTip.ToString());
        ToolTipService.SetShowOnDisabled(ConnectButton, true);
        if (_isNetworkActionRunning && _networkActionStatusKey is not null)
            CurrentWifiSelectionText.Text = _localizer.T(_networkActionStatusKey);

        var profileIndex = hasProfile ? ProfileGrid.Items.IndexOf(profile!) : -1;
        MoveUpButton.IsEnabled = !_isNetworkActionRunning && profileIndex > 0;
        MoveDownButton.IsEnabled = !_isNetworkActionRunning && profileIndex >= 0 && profileIndex < ProfileGrid.Items.Count - 1;
        WifiWorkspacePresentation.ApplyDisabledReasons(this, _localizer, _isNetworkActionRunning, profileIndex, nearby?.Ssid);
        RefreshWifiWorkspaceSummary();
    }

    private void SetWifiSelectionMessage(string message)
    {
        CurrentWifiSelectionText.Text = message;
        SetWifiSelectionVisual(false);
    }

    private void SetWifiSelectionVisual(bool hasSelection)
    {
        AppThemePolicy.BindBrush(WifiSelectionBar, Border.BackgroundProperty,
            hasSelection ? "RowSelectedBrush" : "ControlFillColorDefaultBrush");
        AppThemePolicy.BindBrush(WifiSelectionBar, Border.BorderBrushProperty,
            hasSelection ? "StatusHealthyBrush" : "CardStrokeColorDefaultBrush");
    }

    private enum FeedbackSeverity
    {
        Info,
        Success,
        Warning,
        Danger
    }

    /// <summary>Shows a transient Snackbar with severity-mapped appearance and icon.</summary>
    private void ShowFeedback(string title, string message, FeedbackSeverity severity)
    {
        RootSnackbar.ShowMessage(title, message, severity.ToString());
    }

    /// <summary>Called by the global exception handler to surface an unhandled error to the user.</summary>
    public void NotifyUnhandledError()
    {
        try
        {
            ShowFeedback(_localizer.T("UnhandledErrorTitle"), _localizer.T("UnhandledErrorMessage"), FeedbackSeverity.Danger);
        }
        catch
        {
        }
    }

    /// <summary>Swaps a button's content for an inline ProgressRing + original label while a long task runs,
    /// disabling it; restores the original content and enabled state when done. Safe to nest per-button.</summary>
    private IDisposable SetBusy(System.Windows.Controls.Primitives.ButtonBase button)
    {
        var originalContent = button.Content;
        var wasEnabled = button.IsEnabled;

        var ring = new Wpf.Ui.Controls.ProgressRing
        {
            IsIndeterminate = true,
            Width = 16,
            Height = 16,
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        var label = new TextBlock
        {
            Text = originalContent?.ToString() ?? "",
            VerticalAlignment = VerticalAlignment.Center
        };
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(ring);
        panel.Children.Add(label);

        button.Content = panel;
        button.IsEnabled = false;

        return new BusyScope(() =>
        {
            button.Content = originalContent;
            button.IsEnabled = wasEnabled;
        });
    }

    private sealed class BusyScope(Action onDispose) : IDisposable
    {
        private Action? _onDispose = onDispose;

        public void Dispose()
        {
            _onDispose?.Invoke();
            _onDispose = null;
        }
    }

    private string DisplaySsid(string ssid)
    {
        return string.IsNullOrWhiteSpace(ssid) ? _localizer.T("HiddenWifi") : ssid;
    }

    private DateTimeOffset? _foregroundDeviceFaultSinceUtc;

    private void ApplyReport(ConnectivityReport report, ConnectivityReportOrigin origin = ConnectivityReportOrigin.Foreground, bool forceRefresh = false)
    {
        if (_resourcesCleaned) return;
        if (origin == ConnectivityReportOrigin.Foreground)
        {
            if (report.State == NetworkState.AdapterFault) _foregroundDeviceFaultSinceUtc ??= DateTimeOffset.UtcNow;
            else _foregroundDeviceFaultSinceUtc = null;
        }
        var unchanged = _reportSelection.Report?.CheckedAt == report.CheckedAt && _reportSelection.Origin == origin;
        if (!_reportSelection.TryAccept(report, origin) || unchanged && !forceRefresh) return;
        RenderDashboardMetrics(report);
        SummaryText.Text = LocalizeSummary(report.Summary);
        ReportContextText.Text = ConnectivityReportPresentation.Context(report, origin, _localizer);
        ReportContextText.Visibility = Visibility.Visible;
        CurrentSsidText.Text = _reportSelection.KnownSsid ?? "—";
        var activePage = ResolveActiveWorkspacePage();
        if (activePage == WorkspacePageKind.Quality) TryAutoPreviewQualityFromMonitor();
        else if (activePage == WorkspacePageKind.DiagnosticReport && _diagnosticSession.Result is null && !_diagnosticSession.IsBusy)
            RefreshDiagnosticReportUi();
    }

    private void UpdateRecoveryWaitSummary(GuardianStatus? background, bool hasBackground)
    {
        if (_reportSelection.Report is not { } report) return;
        var baseSummary = LocalizeSummary(report.Summary);
        if (report.Ok)
        {
            SummaryText.Text = baseSummary;
            return;
        }
        var nowUtc = DateTimeOffset.UtcNow;
        var hint = hasBackground && background is not null
            ? RecoveryWaitPresentation.BuildHint(
                report.State, _settings.Policy, background.FailedRecoveryRounds,
                background.DeviceFaultSinceUtc, background.RecoveryCooldownUntilUtc,
                background.HighRiskCooldownUntilUtc, nowUtc, _localizer)
            : RecoveryWaitPresentation.BuildHint(
                report.State, _settings.Policy, _engine.FailedRecoveryRounds,
                _foregroundDeviceFaultSinceUtc, _engine.RecoveryCooldownUntilUtc,
                _engine.HighRiskCooldownUntilUtc, nowUtc, _localizer);
        SummaryText.Text = string.IsNullOrWhiteSpace(hint) ? baseSummary : $"{baseSummary} · {hint}";
    }

    private string StateText(NetworkState state)
    {
        return state switch
        {
            NetworkState.Healthy => _localizer.T("Healthy"),
            NetworkState.AdapterFault => _localizer.T("AdapterFault"),
            NetworkState.WifiDisabled => _localizer.T("WifiDisabled"),
            NetworkState.WifiDisconnected => _localizer.T("WifiDisconnected"),
            NetworkState.Disconnected => _localizer.T("Disconnected"),
            NetworkState.GatewayIssue => _localizer.T("GatewayIssue"),
            NetworkState.DnsIssue => _localizer.T("DnsIssue"),
            NetworkState.InternetIssue => _localizer.T("InternetIssue"),
            NetworkState.Recovering => _localizer.T("Recovering"),
            NetworkState.Failed => _localizer.T("Failed"),
            _ => state.ToString()
        };
    }

    private string LocalizeProbeName(string name)
    {
        if (name.Equals("Default gateway", StringComparison.OrdinalIgnoreCase))
        {
            return _localizer.T("DefaultGateway");
        }

        if (name.Equals("Gateway ping", StringComparison.OrdinalIgnoreCase))
        {
            return _localizer.T("GatewayPing");
        }

        if (name.Equals("Wi-Fi adapter", StringComparison.OrdinalIgnoreCase))
        {
            return _localizer.T("WifiAdapter");
        }

        if (name.Equals("Wi-Fi status", StringComparison.OrdinalIgnoreCase))
        {
            return _localizer.T("WifiStatus");
        }

        if (name.Equals("Wi-Fi connection", StringComparison.OrdinalIgnoreCase))
        {
            return _localizer.T("WifiConnection");
        }

        if (name.Equals("Wi-Fi hardware radio", StringComparison.OrdinalIgnoreCase))
        {
            return _localizer.T("WifiHardwareRadio");
        }

        if (name.Equals("Wi-Fi software radio", StringComparison.OrdinalIgnoreCase))
        {
            return _localizer.T("WifiSoftwareRadio");
        }

        return name;
    }

    private string LocalizeProbeDetail(string detail)
    {
        return detail.Equals("Resolved", StringComparison.OrdinalIgnoreCase)
            ? _localizer.T("Resolved")
            : detail;
    }

    private string LocalizeSummary(string summary)
    {
        return summary switch
        {
            "No active IPv4 address." => _localizer.T("NoActiveIpv4"),
            "No Wi-Fi adapter detected." => _localizer.T("NoWifiAdapterDetected"),
            "Wi-Fi adapter is disabled." => _localizer.T("WifiAdapterDisabledSummary"),
            "Wi-Fi hardware radio is off." => _localizer.T("WifiHardwareRadioOff"),
            "Wi-Fi software radio is off." => _localizer.T("WifiSoftwareRadioOff"),
            "Wi-Fi is not connected." => _localizer.T("WifiNotConnected"),
            "Gateway is not reachable." => _localizer.T("GatewayNotReachable"),
            "DNS resolution failed." => _localizer.T("DnsResolutionFailed"),
            "Network is healthy." => _localizer.T("NetworkHealthySummary"),
            "Lightweight internet check succeeded." => _localizer.T("LightweightCheckSucceeded"),
            "Lightweight internet check failed." => _localizer.T("LightweightCheckFailed"),
            "Public HTTPS probes did not reach quorum." => _localizer.T("HttpsQuorumFailed"),
            _ => summary
        };
    }

    private void ApplyPolicyToUi()
    {
        using var policyLoading = _policyFeedback?.SuppressChanges();
        SetTimeFields(_settings.Policy.CheckIntervalSeconds, IntervalTextBox, IntervalUnitComboBox);
        SetTimeFields(_settings.Policy.RecoveryCooldownSeconds, CooldownTextBox, CooldownUnitComboBox);
        FailuresTextBox.Value = _settings.Policy.ConsecutiveFailuresBeforeRecovery;
        AutoSwitchCheckBox.IsChecked = _settings.Policy.EnableAutoSwitch;
        SoftReconnectCheckBox.IsChecked = _settings.Policy.EnableCurrentWifiReconnect;
        WifiAutoEnableCheckBox.IsChecked = _settings.Policy.EnableWifiAdapterAutoEnable;
        DnsFlushCheckBox.IsChecked = _settings.Policy.EnableDnsFlush;
        _isSyncingHighRiskToggle = true;
        HighRiskCheckBox.IsChecked = _settings.Policy.EnableHighRiskRecovery;
        _isSyncingHighRiskToggle = false;
        DnsProbeHostsTextBox.Text = string.Join(", ", _settings.Policy.DnsProbeHosts);
        HttpsProbeHostsTextBox.Text = string.Join(", ", _settings.Policy.HttpsProbeHosts);
        ApplyOperationsPolicyToUi();
    }

    private void ApplySettingsToUi()
    {
        ApplyPolicyToUi();
        StartMonitoringOnLaunchCheckBox.IsChecked = _settings.StartMonitoringOnLaunch;
        StartMinimizedToTrayCheckBox.IsChecked = _settings.StartMinimizedToTray;
        IpInfoAutoQueryCheckBox.IsChecked = _settings.AutoQueryPublicIpOnOpen;
        MultiTargetView.SetAutoRun(_settings.AutoRunMultiTargetOnOpen);
        AutoScanWifiMenuItem.IsChecked = _settings.AutoScanWifiOnOpen;
        SelectComboByTag(LanguageComboBox, _settings.Language);
        SelectComboByTag(ThemeComboBox, _settings.Theme);
        SelectComboByTag(CloseBehaviorComboBox, _settings.CloseBehavior);
    }

    private static void SetTimeFields(int seconds, Wpf.Ui.Controls.NumberBox numberBox, ComboBox comboBox)
    {
        var unit = seconds % 3600 == 0 ? 3600 : seconds % 60 == 0 ? 60 : 1;
        numberBox.Value = Math.Max(1, seconds / unit);
        SelectComboByTag(comboBox, unit.ToString());
    }

    private MonitorPolicy ReadPolicyFromUi()
    {
        // 在独立候选上编辑，磁盘写入成功前不改变引擎正在读取的策略对象。
        var policy = System.Text.Json.JsonSerializer.Deserialize<MonitorPolicy>(System.Text.Json.JsonSerializer.Serialize(_settings.Policy))!;
        policy.CheckIntervalSeconds = ReadTimeSeconds(IntervalTextBox, IntervalUnitComboBox, policy.CheckIntervalSeconds);
        policy.RecoveryCooldownSeconds = ReadTimeSeconds(CooldownTextBox, CooldownUnitComboBox, policy.RecoveryCooldownSeconds);

        if (FailuresTextBox.Value is double failures)
        {
            policy.ConsecutiveFailuresBeforeRecovery = (int)Math.Round(failures);
        }

        policy.EnableAutoSwitch = AutoSwitchCheckBox.IsChecked == true;
        policy.EnableCurrentWifiReconnect = SoftReconnectCheckBox.IsChecked == true;
        policy.EnableWifiAdapterAutoEnable = WifiAutoEnableCheckBox.IsChecked == true;
        policy.EnableDnsFlush = DnsFlushCheckBox.IsChecked == true;
        policy.EnableHighRiskRecovery = HighRiskCheckBox.IsChecked == true;
        policy.DnsProbeHosts = ParseProbeHosts(DnsProbeHostsTextBox.Text);
        policy.HttpsProbeHosts = ParseProbeHosts(HttpsProbeHostsTextBox.Text);
        ReadOperationsPolicyFromUi(policy);
        policy.Normalize();
        return policy;
    }

    private string CapturePolicyInputs() => System.Text.Json.JsonSerializer.Serialize(new
    {
        IntervalTextBox.Value,
        IntervalUnit = (IntervalUnitComboBox.SelectedItem as ComboBoxItem)?.Tag,
        Failures = FailuresTextBox.Value,
        Cooldown = CooldownTextBox.Value,
        CooldownUnit = (CooldownUnitComboBox.SelectedItem as ComboBoxItem)?.Tag,
        AutoSwitchCheckBox.IsChecked,
        Reconnect = SoftReconnectCheckBox.IsChecked,
        AutoEnable = WifiAutoEnableCheckBox.IsChecked,
        FlushDns = DnsFlushCheckBox.IsChecked,
        HighRisk = HighRiskCheckBox.IsChecked,
        Dns = DnsProbeHostsTextBox.Text,
        Https = HttpsProbeHostsTextBox.Text,
        EnableMaintenance = EnableMaintenanceWindowCheckBox.IsChecked,
        MaintenanceStart = MaintenanceStartTextBox.Text,
        MaintenanceEnd = MaintenanceEndTextBox.Text,
        EnableFailback = EnablePrimaryFailbackCheckBox.IsChecked,
        FailbackInterval = PrimaryFailbackIntervalBox.Value,
        PreferEthernet = PreferEthernetCheckBox.IsChecked
    });

    private static int ReadTimeSeconds(Wpf.Ui.Controls.NumberBox numberBox, ComboBox comboBox, int fallback)
    {
        if (numberBox.Value is not double raw || raw < 1)
        {
            return fallback;
        }

        var value = (int)Math.Round(raw);
        var multiplier = comboBox.SelectedItem is ComboBoxItem item && int.TryParse(item.Tag?.ToString(), out var tag) ? tag : 1;
        return value * multiplier;
    }

    private static void SelectComboByTag(ComboBox comboBox, string tag)
    {
        foreach (ComboBoxItem item in comboBox.Items)
        {
            if (item.Tag?.ToString() == tag)
            {
                comboBox.SelectedItem = item;
                return;
            }
        }

        if (comboBox.Items.Count > 0)
        {
            comboBox.SelectedIndex = 0;
        }
    }

    private void SaveSettings()
    {
        _settings.Profiles = _profiles.ToList();
        _store.Save(_settings);
    }

    private void ApplyLanguage()
    {
        Language = System.Windows.Markup.XmlLanguage.GetLanguage(_localizer.Language);
        Title = _localizer.T("AppTitle");
        Resources["TableDetailLabel"] = _localizer.T("Detail");
        Resources["TableCopyLabel"] = _localizer.T("SpeedCopy");
        Resources["TableDragLabel"] = _localizer.T("DragHint");
        TitleBar.Title = _localizer.T("AppTitle");
        StatusNavButton.Content = _localizer.T("Status");
        WifiNavButton.Content = _localizer.T("Wifi");
        PolicyNavButton.Content = _localizer.T("RecoveryWorkspace");
        AdapterNavButton.Content = _localizer.T("ConfigurationWorkspace");
        ToolsNavButton.Content = _localizer.T("DiagnosticsWorkspace");
        OptimizationNavButton.Content = _localizer.T("OptimizationWorkspace");
        OptimizationPanel.ApplyLanguage(_localizer);
        IncidentRawLogButton.Content = _localizer.T("RawEventLog");
        MetricReturnButton.Content = _localizer.T("BackToHome");
        RefreshIncidentLanguage();
        ExportLogsButton.Content = _localizer.T("ExportLogs");
        RefreshLogLanguage();
        SettingsNavButton.Content = _localizer.T("Settings");
        CheckNowButton.Content = _localizer.T("CheckNow");
        HealthStateLabel.Text = _localizer.T("HealthState");
        WeeklyPeriodText.Text = _localizer.T("UiLastSevenDays");
        WeeklyOutagesLabel.Text = _localizer.T("UiOutages");
        WeeklyRateLabel.Text = _localizer.T("UiRecoveryRate");
        RenderDashboardMetrics(_reportSelection.Report);
        MonitorStateLabel.Text = _localizer.T("MonitorStatus");
        NextCheckLabel.Text = _localizer.T("NextCheck");
        CurrentNetworkLabel.Text = _localizer.T("CurrentNetwork");
        FailureStreakLabel.Text = _localizer.T("FailureStreak");
        WeeklyIncidentsButton.Content = _localizer.T("AllIncidents");
        HomeLogsButton.Content = _localizer.T("IncidentAllLogs");
        RecoveryLogsButton.Content = _localizer.T("ViewRecoveryHistory");
        RecentRecoveryTitle.Text = _localizer.T("RecentRecovery");
        RecentRecoveryEmpty.Text = _localizer.T("NoRecoveryHistory");
        QualityToolsTab.Header = _localizer.T("ConnectivityTab");
        MultiTargetToolsTab.Header = _localizer.T("MultiTargetTab");
        MultiTargetView.ApplyLocalization(_localizer);
        UnattendedHealthToolsTab.Header = _localizer.T("HealthTab");
        PeerToolsTab.Header = _localizer.T("PeerTab");
        PeerView.SetLanguage(IncidentEnglish);
        UnattendedHealthView.ApplyLocalization(_localizer);
        OpenUnattendedHealthButton.Content = _localizer.T("HealthOpenFromPolicy");
        AdapterConfigTab.Header = _localizer.T("AdapterOverview");
        DnsConfigTab.Header = _localizer.T("DnsTools");
        HostsConfigTab.Header = _localizer.T("HostsTab");
        HostsInspectorView.ApplyLocalization(_localizer);
        ConfigDiffTab.Header = _localizer.T("ConfigDiffTab");
        ConfigDiffView.ApplyLocalization(_localizer);
        RecentEventsTitle.Text = _localizer.T("RecentEvents");
        UpdateWeeklySummary();
        ScanButton.Content = _localizer.T("Scan");
        AddSelectedMenuItem.Header = _localizer.T("AddSelected");
        AddManualMenuItem.Header = _localizer.T("AddManual");
        MoveUpButton.Content = _localizer.T("MoveUp");
        MoveDownButton.Content = _localizer.T("MoveDown");
        RemoveButton.Content = _localizer.T("RemoveFromRecovery");
        SetPasswordMenuItem.Header = _localizer.T("SetPassword");
        ImportPasswordMenuItem.Header = _localizer.T("ImportPassword");
        ConfigurePortalAuthMenuItem.Header = _localizer.T("ConfigurePortalAuth");
        WifiPasswordDetails.SetUiLanguage(ProfileGrid, _localizer.Language);
        WifiPortalDetails.SetUiLanguage(ProfileGrid, _localizer.Language);
        ConnectButton.Content = _localizer.T("Connect");
        DragHintText.Text = _localizer.T("DoubleClickWifiHint");
        Resources["WifiConnectedLabel"] = _localizer.T("WifiCurrentConnected");
        NearbyNetworksTitle.Text = _localizer.T("NearbyNetworks");
        NearbySearchTextBox.ToolTip = _localizer.T("WifiSearch");
        System.Windows.Automation.AutomationProperties.SetName(NearbySearchTextBox, _localizer.T("WifiSearch"));
        NearbyOnlyNewCheckBox.Content = _localizer.T("WifiOnlyNew");
        NearbySortSignalItem.Content = _localizer.T("WifiSortSignal");
        NearbySortNameItem.Content = _localizer.T("WifiSortName");
        System.Windows.Automation.AutomationProperties.SetName(NearbySortComboBox, _localizer.T("WifiSortSignal"));
        NearbyClearFilterButton.Content = _localizer.T("WifiClearFilter");
        NearbyEmptyText.Text = _localizer.T("NoNearbyWifiRows");
        RecentEventsEmptyText.Text = _localizer.T("NoRecentEvents");
        WebsiteEmptyText.Text = _localizer.T("NoWebsiteRows");
        IpInfoEmptyText.Text = _localizer.T("NoIpInfoRows");
        ReportEmptyText.Text = _localizer.T("NoReportRows");
        DnsEmptyText.Text = _localizer.T("NoDnsRows");
        AdapterEmptyText.Text = _localizer.T("NoAdapterRows");
        ((CredentialStatusConverter)Resources["CredentialStatusConverter"]).Localizer = _localizer;
        ProfileGrid.Items.Refresh();
        NearbySsidColumn.Header = _localizer.T("Ssid");
        NearbySignalColumn.Header = _localizer.T("Signal");
        NearbySecurityColumn.Header = _localizer.T("Security");
        ProfileDragColumn.Header = "";
        ProfileSsidColumn.Header = _localizer.T("Ssid");
        ProfilePriorityColumn.Header = _localizer.T("Priority");
        ProfileCredentialColumn.Header = _localizer.T("CredentialSaved");
        ProfileEnabledColumn.Header = _localizer.T("WifiRecoveryParticipation");
        ProfileFailuresColumn.Header = _localizer.T("Failures");
        NearbyPriorityColumn.Header = _localizer.T("PriorityState");
        PolicyTitle.Text = _localizer.T("Policy");
        PolicyDetectionTitle.Text = _localizer.T("UiPolicyDetection");
        PolicyActionsTitle.Text = _localizer.T("UiPolicyActions");
        PolicyTargetsTitle.Text = _localizer.T("UiPolicyTargets");
        IntervalLabel.Text = _localizer.T("IntervalValue");
        FailuresBeforeRecoveryLabel.Text = _localizer.T("FailuresBeforeRecovery");
        CooldownLabel.Text = _localizer.T("CooldownValue");
        AutoSwitchCheckBox.Content = _localizer.T("AutoSwitch");
        SoftReconnectCheckBox.Content = _localizer.T("SoftReconnect");
        WifiAutoEnableCheckBox.Content = _localizer.T("WifiAutoEnable");
        DnsFlushCheckBox.Content = _localizer.T("DnsFlush");
        HighRiskCheckBox.Content = _localizer.T("HighRiskRecovery");
        HighRiskTipText.Text = _localizer.T("HighRiskTip");
        DnsProbeHostsLabel.Text = _localizer.T("DnsProbeHostsLabel");
        HttpsProbeHostsLabel.Text = _localizer.T("HttpsProbeHostsLabel");
        ProbeTargetsTipText.Text = _localizer.T("ProbeTargetsTip");
        FirstRunGuideText.Text = _localizer.T("FirstRunGuide");
        SavePolicyButton.Content = _localizer.T("Save");
        _policyFeedback?.RefreshLanguage();
        SpeedToolsTab.Header = _localizer.T("SpeedTools");
        WebsiteToolsTab.Header = _localizer.T("WebsiteTools");
        IpInfoToolsTab.Header = _localizer.T("IpInfoTools");
        ReportsNavButton.Content = _localizer.T("ReportsWorkspace");
        IncidentsReportTab.Header = _localizer.T("IncidentsReportTab");
        LogsReportTab.Header = _localizer.T("Log");
        DiagnosticReportTab.Header = _localizer.T("DiagnosticReportTab");
        GuardStatusTitle.Text = _localizer.T("GuardStatusTitle");
        RevertPolicyButton.Content = _localizer.T("RevertPolicy");
        DnsToolsTitle.Text = _localizer.T("DnsTools");
        DnsRefreshButton.Content = _localizer.T("RefreshStatus");
        DnsFlushButton.Content = _localizer.T("FlushDns");
        DnsApplyButton.Content = _localizer.T("ApplyDns");
        DnsToolsHint.Text = _localizer.T("DnsToolsHint");
        DnsPlanLabel.Text = _localizer.T("DnsPlanLabel");
        DnsPrimaryLabel.Text = _localizer.T("DnsPrimaryLabel");
        DnsSecondaryLabel.Text = _localizer.T("DnsSecondaryLabel");
        AdapterTargetLabel.Text = _localizer.T("ConfigurationTarget");
        DnsAdapterColumn.Header = _localizer.T("Adapter");
        DnsServersColumn.Header = _localizer.T("DnsServersAll");
        DnsSourceColumn.Header = _localizer.T("Source");
        DnsStatusColumn.Header = _localizer.T("StatusColumn");
        foreach (ComboBoxItem item in DnsPresetComboBox.Items)
            item.Content = _localizer.T(item.Tag?.ToString() switch
            {
                "automatic" => "AutomaticDns", "ali" => "AliDns", "tencent" => "TencentDns",
                "cloudflare" => "CloudflareDns", "google" => "GoogleDns", "custom" => "CustomDns", _ => "SelectDnsPlan"
            });
        RelocalizeNetworkInfo();
        RefreshTargetDetails();
        if (_configurationReadFailed) DnsCurrentText.Text = DnsEmptyText.Text = _localizer.T("NetworkReadFailed");
        if (_configurationReadFailed) AdapterEmptyText.Text = _localizer.T("NetworkReadFailed");
        DnsStatusText.Text = _dnsOperationMessage?.Format(_localizer) ?? (_configurationReadFailed ? _localizer.T("NetworkReadFailed")
            : _dnsRows.Count == 0 ? _localizer.T("NoDnsServers") : string.Format(_localizer.T("DnsServerCount"), _dnsRows.Count));
        AdapterStatusText.Text = _dhcpOperationMessage?.Format(_localizer) ?? (_configurationReadFailed ? _localizer.T("NetworkReadFailed")
            : string.Format(_localizer.T("AdapterCount"), _adapterRows.Count));
        QualityToolsTitle.Text = _localizer.T("QualityCheckTitle");
        QualityScopeText.Text = _localizer.T("QualityCheckScope");
        QualityRunButton.Content = _localizer.T("RunQualityCheck");
        QualityCancelButton.Content = _localizer.T("Cancel");
        QualityGatewayLabel.Text = _localizer.T("QualityGatewayTiming");
        QualityDnsLabel.Text = _localizer.T("QualityDnsTiming");
        QualityHttpsLabel.Text = _localizer.T("QualityHttpsTiming");
        QualityProbeColumn.Header = _localizer.T("Probe");
        QualityResultColumn.Header = _localizer.T("Result");
        QualityLatencyColumn.Header = _localizer.T("ProbeElapsed");
        QualityDetailColumn.Header = _localizer.T("Detail");
        RefreshQualityUi();
        RefreshSpeedView();
        WebsiteRunButton.Content = _localizer.T("Test");
        WebsiteAppleButton.Content = "Apple";
        WebsiteGitHubButton.Content = "GitHub";
        WebsiteGoogleButton.Content = "Google";
        WebsiteYouTubeButton.Content = "YouTube";
        WebsiteNameColumn.Header = _localizer.T("Website");
        WebsiteStatusColumn.Header = _localizer.T("StatusColumn");
        WebsiteHttpColumn.Header = "HTTP";
        WebsiteDnsColumn.Header = _localizer.T("WebsiteDnsTime");
        WebsiteLatencyColumn.Header = _localizer.T("WebsiteHttpTime");
        WebsiteAddressColumn.Header = "IP";
        WebsiteDetailColumn.Header = _localizer.T("Detail");
        IpInfoRefreshButton.Content = _localizer.T("QueryPublicIpInfo");
        LocalIpSectionTitle.Text = _localizer.T("LocalIpSectionTitle");
        LocalIpNameColumn.Header = _localizer.T("Item");
        LocalIpValueColumn.Header = _localizer.T("Value");
        PublicIpSectionTitle.Text = _localizer.T("PublicIpSectionTitle");
        IpInfoAutoQueryCheckBox.Content = _localizer.T("IpInfoAutoQueryLabel");
        IpInfoNameColumn.Header = _localizer.T("Item");
        IpInfoValueColumn.Header = _localizer.T("Value");
        ReportRunButton.Content = _localizer.T("RunDiagnosticReport");
        ReportItemColumn.Header = _localizer.T("Item");
        ReportResultColumn.Header = _localizer.T("Result");
        ReportAdviceColumn.Header = _localizer.T("Advice");
        AdapterToolsTitle.Text = _localizer.T("AdapterTools");
        AdapterRefreshButton.Content = _localizer.T("RefreshStatus");
        AdapterRenewDhcpButton.Content = _localizer.T("RenewDhcp");
        AdapterSettingsButton.Content = _localizer.T("OpenNetworkSettings");
        AdapterToolsHint.Text = _localizer.T("AdapterToolsHint");
        AdapterNameColumn.Header = _localizer.T("Adapter");
        AdapterTypeColumn.Header = _localizer.T("Type");
        AdapterStatusColumn.Header = _localizer.T("StatusColumn");
        AdapterIpv4Column.Header = "IPv4";
        AdapterGatewayColumn.Header = _localizer.T("Gateway");
        AdapterDnsColumn.Header = _localizer.T("DnsServersAll");
        SettingsTitle.Text = _localizer.T("SettingsAppearance");
        LanguageLabel.Text = _localizer.T("Language");
        TrayTitle.Text = _localizer.T("SettingsStartup");
        CloseBehaviorLabel.Text = _localizer.T("CloseBehavior");
        StartOnUserLogonCheckBox.Content = _localizer.T("StartOnUserLogon");
        UserLogonStartupStatusText.Text = _localizer.T(_userLogonStartupStatusKey);
        StartMonitoringOnLaunchCheckBox.Content = _localizer.T("StartMonitoringOnLaunch");
        StartMinimizedToTrayCheckBox.Content = _localizer.T("StartMinimizedToTray");
        ScheduledStartupCheckBox.Content = _localizer.T("ScheduledStartup");
        ScheduledStartupStatusText.Text = _localizer.T(ResolveScheduledStartupStatusKey(_scheduledStartupState, _scheduledStartupStatusOverrideKey));
        ((ComboBoxItem)LanguageComboBox.Items[0]).Content = _localizer.T("Chinese");
        ((ComboBoxItem)LanguageComboBox.Items[1]).Content = _localizer.T("English");
        ThemeLabel.Text = _localizer.T("ThemeMode");
        ((ComboBoxItem)ThemeComboBox.Items[0]).Content = _localizer.T("ThemeAuto");
        ((ComboBoxItem)ThemeComboBox.Items[1]).Content = _localizer.T("ThemeLight");
        ((ComboBoxItem)ThemeComboBox.Items[2]).Content = _localizer.T("ThemeDark");
        ((ComboBoxItem)IntervalUnitComboBox.Items[0]).Content = _localizer.T("Seconds");
        ((ComboBoxItem)IntervalUnitComboBox.Items[1]).Content = _localizer.T("Minutes");
        ((ComboBoxItem)IntervalUnitComboBox.Items[2]).Content = _localizer.T("Hours");
        ((ComboBoxItem)CooldownUnitComboBox.Items[0]).Content = _localizer.T("Seconds");
        ((ComboBoxItem)CooldownUnitComboBox.Items[1]).Content = _localizer.T("Minutes");
        ((ComboBoxItem)CooldownUnitComboBox.Items[2]).Content = _localizer.T("Hours");
        ((ComboBoxItem)CloseBehaviorComboBox.Items[0]).Content = _localizer.T("CloseAsk");
        ((ComboBoxItem)CloseBehaviorComboBox.Items[1]).Content = _localizer.T("CloseExit");
        ((ComboBoxItem)CloseBehaviorComboBox.Items[2]).Content = _localizer.T("CloseTray");
        SidebarSpeedTitle.Text = _localizer.T("InterfaceTraffic");
        SidebarSpeedScopeText.Text = _localizer.T("InterfaceTrafficSummary");
        SidebarUploadLegend.Text = _localizer.T("UploadSpeed");
        SidebarDownloadLegend.Text = _localizer.T("DownloadSpeed");

        ApplyHomeViewLanguage();
        ApplyTooltips();
        ApplyOperationsLanguage();
        if (_reportSelection.Report is { } currentReport) ApplyReport(currentReport, _reportSelection.Origin, forceRefresh: true);
        RefreshNearbyPriorityMarkers();
        UpdateWifiSelectionUi();
        RefreshWifiScanUi();
        RefreshWebsiteUi();
        RefreshIpToolUi();
        RefreshDiagnosticReportUi();
        UpdateEmptyStates();
        UpdateMonitorStatus();
        UpdateTrayText();
        var selected = (RootNavigation.SelectedItem as Wpf.Ui.Controls.NavigationViewItem)?.Tag?.ToString();
        ShowPanelByTag(selected, triggerAutoLoad: false);
    }

    private void UpdateEmptyStates()
    {
        RefreshWifiWorkspaceSummary();
        NearbyEmptyText.Visibility = NearbyGrid.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var filteredEmpty = _nearbyNetworks.Count > 0 && NearbyGrid.Items.Count == 0;
        if (filteredEmpty) NearbyEmptyText.Text = _localizer.T("WifiNoMatches");
        else NearbyEmptyText.Text = _localizer.T(ResolveNearbyEmptyTextKey());
        NearbyClearFilterButton.Visibility = filteredEmpty ? Visibility.Visible : Visibility.Collapsed;
        NearbyEmptyAction.Visibility = filteredEmpty ? Visibility.Collapsed : Visibility.Visible;
        ProfileEmptyText.Visibility = ProfileGrid.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RecentRecoveryEmpty.Visibility = RecoveryEventsList.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RecentEventsEmptyText.Visibility = _recentEvents.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        DnsEmptyText.Visibility = _dnsRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AdapterEmptyText.Visibility = _adapterRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyTooltips()
    {
        SetTooltip(CheckNowButton, "CheckNowTip");
        SetTooltip(ScanButton, "ScanTip");
        SetTooltip(AddSelectedMenuItem, "AddSelectedTip");
        SetTooltip(SetPasswordMenuItem, "SetPasswordTip");
        SetTooltip(ImportPasswordMenuItem, "ImportPasswordTip");
        SetTooltip(ConfigurePortalAuthMenuItem, "ConfigurePortalAuthTip");
        SetTooltip(AddManualMenuItem, "AddManualTip");
        SetTooltip(MoveUpButton, "MoveUpTip");
        SetTooltip(MoveDownButton, "MoveDownTip");
        SetTooltip(RemoveButton, "RemoveWifiTip");
        SetTooltip(ConnectButton, "ConnectWifiTip");
        SetTooltip(SavePolicyButton, "SavePolicyTip");
        SetTooltip(IntervalTextBox, "AdaptiveIntervalTip");
        SetTooltip(DnsRefreshButton, "DnsRefreshTip");
        SetTooltip(DnsFlushButton, "DnsFlushTip");
        SetTooltip(DnsApplyButton, "DnsApplyTip");
        SetTooltip(QualityRunButton, "QualityRunTip");
        SetTooltip(WebsiteRunButton, "WebsiteRunTip");
        SetTooltip(IpInfoRefreshButton, "IpInfoRefreshTip");
        SetTooltip(ReportRunButton, "ReportRunTip");
        SetTooltip(AdapterRefreshButton, "AdapterRefreshTip");
        SetTooltip(AdapterRenewDhcpButton, "RenewDhcpTip");
        SetTooltip(AdapterSettingsButton, "OpenNetworkSettingsTip");
        SetTooltip(AutoSwitchCheckBox, "AutoSwitchTip");
        SetTooltip(SoftReconnectCheckBox, "SoftReconnectTip");
        SetTooltip(WifiAutoEnableCheckBox, "WifiAutoEnableTip");
        SetTooltip(DnsFlushCheckBox, "DnsFlushPolicyTip");
        SetTooltip(CloseBehaviorComboBox, "CloseBehaviorTip");
        SetTooltip(StartMonitoringOnLaunchCheckBox, "StartMonitoringOnLaunchTip");
        SetTooltip(StartOnUserLogonCheckBox, "StartOnUserLogonTip");
        SetTooltip(StartMinimizedToTrayCheckBox, "StartMinimizedToTrayTip");
        SetTooltip(ScheduledStartupCheckBox, "ScheduledStartupTip");
        _updateSettingsControls?.ApplyLanguage(_localizer);
        ApplyUpdateText();
    }

    private void SetTooltip(FrameworkElement element, string key)
    {
        element.ToolTip = _localizer.T(key);
        ToolTipService.SetShowOnDisabled(element, true);
    }

    private void UpdateMonitorStatus()
    {
        var background = GuardianStatusStore.Read(GuardianPaths.MachineDirectory);
        var presentation = MonitorStatusPresentation.Create(_engine.IsMonitoring, _engine.IsChecking || _isImmediateCheckRunning,
            background, DateTimeOffset.UtcNow, _localizer, _isNetworkActionRunning);
        MonitorStateText.Text = presentation.OwnerText;
        HeaderStateText.Text = presentation.ActivityText;
        System.Windows.Automation.AutomationProperties.SetName(StatusDot, presentation.ActivityText);
        AppThemePolicy.BindBrush(StatusDot, System.Windows.Shapes.Shape.FillProperty, presentation.BrushKey);
        HeaderStateText.ToolTip = presentation.Hint;
        CheckNowButton.ToolTip = presentation.CanCheck
            ? string.Format(_localizer.T("ShortcutCheck"), _localizer.T("CheckNowTip")) : presentation.Hint;
        presentation.ApplyToggle(MonitorToggleButton, _engine.IsMonitoring, _localizer);
        CheckNowButton.IsEnabled = presentation.CanCheck;
        CheckNowButton.Content = _localizer.T(_isImmediateCheckRunning ? "Checking" : "CheckNow");
        UpdateTrayText(presentation);
        if (presentation.HasBackground && background is not null)
        {
            if (!_isNetworkActionRunning && background.State != "ManualControl" && background.Report is { } report)
                ApplyReport(report, ConnectivityReportOrigin.Background);
            UpdateRecoveryWaitSummary(background, hasBackground: true);
            FailureStreakText.Text = background.FailureStreak.ToString();
            NextCheckText.Text = background.NextCheckAt.HasValue
                ? FormatDuration(background.NextCheckAt.Value > DateTimeOffset.Now ? background.NextCheckAt.Value - DateTimeOffset.Now : TimeSpan.Zero)
                : "—";
            return;
        }
        UpdateRecoveryWaitSummary(null, hasBackground: false);
        FailureStreakText.Text = _engine.FailureStreak.ToString();

        if (_engine.IsMonitoring && _engine.NextCheckAt.HasValue)
        {
            var remaining = _engine.NextCheckAt.Value - DateTimeOffset.Now;
            NextCheckText.Text = remaining <= TimeSpan.Zero ? "0s" : FormatDuration(remaining);
        }
        else
        {
            NextCheckText.Text = "-";
        }

        UpdateFirstRunGuide();
    }

    private void UpdateSidebarSpeed()
    {
        var now = Stopwatch.GetTimestamp();
        var rate = _trafficSampler.Sample(ReadNetworkByteCounters(), _lastSidebarSpeedTimestamp is { } last
            ? Stopwatch.GetElapsedTime(last, now) : TimeSpan.Zero);
        _lastSidebarSpeedTimestamp = now;
        var scope = _localizer.T("InterfaceTrafficScope");
        if (rate is null)
        {
            _downloadSpeedSamples.Clear();
            _uploadSpeedSamples.Clear();
            SidebarDownloadSpeedText.Text = SidebarUploadSpeedText.Text = "—";
            SidebarDownloadUnitText.Text = SidebarUploadUnitText.Text = "";
            SidebarCompactDownloadText.Text = SidebarCompactUploadText.Text = "—";
            SetTrafficTooltips($"{_localizer.T("TrafficAwaitingSample")}\n{scope}");
            DrawSidebarSpeedLines();
            return;
        }
        var downloadBytesPerSecond = rate.DownloadBytesPerSecond;
        var uploadBytesPerSecond = rate.UploadBytesPerSecond;

        PushSpeedSample(_downloadSpeedSamples, downloadBytesPerSecond);
        PushSpeedSample(_uploadSpeedSamples, uploadBytesPerSecond);
        SetRateText(SidebarDownloadSpeedText, SidebarDownloadUnitText, downloadBytesPerSecond);
        SetRateText(SidebarUploadSpeedText, SidebarUploadUnitText, uploadBytesPerSecond);
        SidebarCompactDownloadText.Text = FormatRateCompact(downloadBytesPerSecond);
        SidebarCompactUploadText.Text = FormatRateCompact(uploadBytesPerSecond);
        SetTrafficTooltips($"↑ {FormatRate(uploadBytesPerSecond)}   ↓ {FormatRate(downloadBytesPerSecond)}\n{string.Format(_localizer.T("TrafficSampledInterfaces"), rate.SampledInterfaces, rate.CurrentInterfaces)}\n{scope}");
        DrawSidebarSpeedLines();
    }

    private void SetTrafficTooltips(string text)
    {
        foreach (var card in new[] { SidebarSpeedCard, SidebarSpeedCompact })
        {
            if (card.ToolTip is ToolTip { Content: TextBlock content }) content.Text = text;
            else card.ToolTip = new ToolTip { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 320 } };
            System.Windows.Automation.AutomationProperties.SetHelpText(card, text);
        }
    }

    private static IReadOnlyList<NetworkByteCounter> ReadNetworkByteCounters()
    {
        var counters = new List<NetworkByteCounter>();
        NetworkInterface[] interfaces;
        try { interfaces = NetworkInterface.GetAllNetworkInterfaces(); }
        catch (NetworkInformationException) { return counters; }
        foreach (var networkInterface in interfaces
            .Where(item => item.OperationalStatus == OperationalStatus.Up
                && item.NetworkInterfaceType != NetworkInterfaceType.Loopback
                && item.NetworkInterfaceType != NetworkInterfaceType.Tunnel))
        {
            try
            {
                var statistics = networkInterface.GetIPv4Statistics();
                counters.Add(new(networkInterface.Id, statistics.BytesReceived, statistics.BytesSent));
            }
            catch (NetworkInformationException)
            {
            }
        }

        return counters;
    }

    private static void PushSpeedSample(Queue<double> samples, double value)
    {
        const int sampleLimit = 28;
        samples.Enqueue(Math.Max(0, value));
        while (samples.Count > sampleLimit)
        {
            samples.Dequeue();
        }
    }

    private void DrawSidebarSpeedLines()
    {
        var max = _downloadSpeedSamples.Concat(_uploadSpeedSamples).DefaultIfEmpty(1).Max();
        max = Math.Max(1, max);
        SidebarDownloadLine.Points = BuildSparklinePoints(_downloadSpeedSamples, (double)FindResource("TrafficChartWidth"), (double)FindResource("TrafficChartHeight"), max);
        SidebarUploadLine.Points = BuildSparklinePoints(_uploadSpeedSamples, (double)FindResource("TrafficChartWidth"), (double)FindResource("TrafficChartHeight"), max);
    }

    private static PointCollection BuildSparklinePoints(IEnumerable<double> samples, double width, double height, double max)
    {
        var values = samples.ToList();
        var points = new PointCollection();
        if (values.Count == 0)
        {
            return points;
        }

        if (values.Count == 1)
        {
            points.Add(new Point(0, height));
            points.Add(new Point(width, height - (values[0] / max * height)));
            return points;
        }

        for (var index = 0; index < values.Count; index++)
        {
            var x = width * index / (values.Count - 1);
            var y = height - (values[index] / max * height);
            points.Add(new Point(x, Math.Clamp(y, 0, height)));
        }

        return points;
    }

    private static void SetRateText(TextBlock valueText, TextBlock unitText, double bytesPerSecond)
    {
        var (value, unit) = FormatRateParts(bytesPerSecond);
        valueText.Text = value;
        unitText.Text = unit;
    }

    private static string FormatRate(double bytesPerSecond)
    {
        var (value, unit) = FormatRateParts(bytesPerSecond);
        return $"{value} {unit}";
    }

    private static string FormatRateCompact(double bytesPerSecond)
    {
        var (value, unit) = FormatRateParts(bytesPerSecond, compact: true);
        return value + (unit switch
        {
            "KiB/s" => "Ki",
            "MiB/s" => "Mi",
            "GiB/s" => "Gi",
            _ => "B"
        });
    }

    private static (string Value, string Unit) FormatRateParts(double bytesPerSecond, bool compact = false)
    {
        var units = new[] { "B/s", "KiB/s", "MiB/s", "GiB/s" };
        var value = Math.Max(0, bytesPerSecond);
        var unitIndex = 0;
        while (value >= 1024 && unitIndex < units.Length - 1)
        {
            value /= 1024;
            unitIndex++;
        }

        return (value >= 10 || unitIndex == 0 ? $"{value:F0}" : compact ? $"{value:0.#}" : $"{value:F1}", units[unitIndex]);
    }

    private async Task RunUiActionAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            Log(ex.Message, UiLogLevel.Error);
            ShowFeedback(_localizer.T("ActionFailedTitle"), ex.Message, FeedbackSeverity.Danger);
        }
    }

    private async Task<bool> ConfirmActionAsync(string title, string message)
    {
        var result = await DialogPresentation.ShowAsync(this, title, message,
            _localizer.T("Continue"), _localizer.T("Cancel"));
        return result == Wpf.Ui.Controls.MessageBoxResult.Primary;
    }

    private Task RefreshScheduledStartupSettingAsync() => RefreshScheduledStartupSettingAsync(preserveStatusKey: null, expectedRevision: null);

    private async Task RefreshScheduledStartupSettingAsync(string? preserveStatusKey, long? expectedRevision)
    {
        var revision = expectedRevision ?? ++_scheduledStartupRevision;
        var mainState = await QueryScheduledTaskAsync(ScheduledStartupTaskName);
        var watchdogState = await QueryScheduledTaskAsync($"{ScheduledStartupTaskName}-Watchdog");
        // 若期间发起了更新的用户操作或新的刷新请求，丢弃迟到的旧查询结果。
        if (revision != _scheduledStartupRevision) return;

        var effectiveState = CombineScheduledStartupStates(mainState, watchdogState);
        _scheduledStartupState = effectiveState;
        _scheduledStartupStatusOverrideKey = preserveStatusKey;
        if (effectiveState == ScheduledStartupEffectiveState.Enabled) _lastConfirmedScheduledStartupChecked = true;
        else if (effectiveState == ScheduledStartupEffectiveState.Disabled) _lastConfirmedScheduledStartupChecked = false;
        if (effectiveState == ScheduledStartupEffectiveState.Partial)
        {
            Log($"开机守护双任务状态不一致：主任务={mainState}，监督任务={watchdogState}。", UiLogLevel.Warning);
        }

        _isSyncingScheduledStartup = true;
        try
        {
            ScheduledStartupCheckBox.IsChecked = effectiveState switch
            {
                ScheduledStartupEffectiveState.Enabled => true,
                ScheduledStartupEffectiveState.Disabled => false,
                _ => _lastConfirmedScheduledStartupChecked
            };
            ScheduledStartupStatusText.Text = _localizer.T(ResolveScheduledStartupStatusKey(effectiveState, preserveStatusKey));
        }
        finally
        {
            _isSyncingScheduledStartup = false;
        }
    }

    internal enum ScheduledStartupQueryState
    {
        Registered,
        NotRegistered,
        Unknown
    }

    internal enum ScheduledStartupEffectiveState
    {
        Enabled,
        Disabled,
        Partial,
        Unknown
    }

    internal static ScheduledStartupEffectiveState CombineScheduledStartupStates(
        ScheduledStartupQueryState main,
        ScheduledStartupQueryState watchdog)
    {
        if (main == ScheduledStartupQueryState.Registered && watchdog == ScheduledStartupQueryState.Registered)
            return ScheduledStartupEffectiveState.Enabled;
        if (main == ScheduledStartupQueryState.NotRegistered && watchdog == ScheduledStartupQueryState.NotRegistered)
            return ScheduledStartupEffectiveState.Disabled;
        if (main == ScheduledStartupQueryState.Unknown && watchdog == ScheduledStartupQueryState.Unknown)
            return ScheduledStartupEffectiveState.Unknown;
        return ScheduledStartupEffectiveState.Partial;
    }

    internal static string ResolveScheduledStartupStatusKey(
        ScheduledStartupEffectiveState state,
        string? preserveStatusKey = null)
    {
        if (!string.IsNullOrWhiteSpace(preserveStatusKey)) return preserveStatusKey;
        return state switch
        {
            ScheduledStartupEffectiveState.Enabled => "ScheduledStartupEnabledStatus",
            ScheduledStartupEffectiveState.Disabled => "ScheduledStartupDisabledStatus",
            ScheduledStartupEffectiveState.Partial => "ScheduledStartupPartialStatus",
            _ => "ScheduledStartupUnknownStatus"
        };
    }

    internal static ScheduledStartupQueryState ParseScheduledTaskQuery(SystemCommandResult result)
    {
        if (result.Ok) return ScheduledStartupQueryState.Registered;
        if (result.ExitCode == 124) return ScheduledStartupQueryState.Unknown;
        var output = result.Output ?? string.Empty;
        if (output.Contains("找不到", StringComparison.OrdinalIgnoreCase)
            || output.Contains("cannot find", StringComparison.OrdinalIgnoreCase)
            || output.Contains("does not exist", StringComparison.OrdinalIgnoreCase)
            || output.Contains("cannot locate", StringComparison.OrdinalIgnoreCase))
        {
            return ScheduledStartupQueryState.NotRegistered;
        }
        return ScheduledStartupQueryState.Unknown;
    }

    private async Task<ScheduledStartupQueryState> QueryScheduledTaskAsync(string taskName)
    {
        var result = await _commandRunner.RunAsync("schtasks.exe", ["/Query", "/TN", taskName]);
        return ParseScheduledTaskQuery(result);
    }

    private async Task<(bool Success, bool TimedOut)> SetScheduledStartupAsync(bool register)
    {
        var root = FindProjectRoot();
        if (root is null)
        {
            ScheduledStartupStatusText.Text = _localizer.T("ScheduledStartupScriptMissing");
            return (false, false);
        }

        var scriptName = register ? "register-netguardian-task.ps1" : "unregister-netguardian-task.ps1";
        var script = Path.Combine(root, "scripts", scriptName);
        if (!File.Exists(script))
        {
            ScheduledStartupStatusText.Text = _localizer.T("ScheduledStartupScriptMissing");
            return (false, false);
        }

        ScheduledStartupStatusText.Text = register
            ? _localizer.T("ScheduledStartupEnabling")
            : _localizer.T("ScheduledStartupDisabling");

        var result = await RunPowerShellFileAsync(script, ["-TaskName", ScheduledStartupTaskName]);
        if (!string.IsNullOrWhiteSpace(result.Output))
        {
            Log(result.Output);
        }

        var timedOut = !result.Success && result.ExitCode == 124;
        if (timedOut)
        {
            var mainState = await QueryScheduledTaskAsync(ScheduledStartupTaskName);
            var watchdogState = await QueryScheduledTaskAsync($"{ScheduledStartupTaskName}-Watchdog");
            Log($"任务脚本超时后复核结果：主任务={mainState}，监督任务={watchdogState}。", UiLogLevel.Warning);
            ScheduledStartupStatusText.Text = _localizer.T("ScheduledStartupTimeoutStatus");
            return (false, true);
        }

        ScheduledStartupStatusText.Text = result.Success
            ? register ? _localizer.T("ScheduledStartupEnabledStatus") : _localizer.T("ScheduledStartupDisabledStatus")
            : register ? _localizer.T("ScheduledStartupEnableFailed") : _localizer.T("ScheduledStartupDisableFailed");
        return (result.Success, false);
    }

    private static string? FindProjectRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var launcher = Path.Combine(directory.FullName, "Start-NetGuardian.vbs");
            var scripts = Path.Combine(directory.FullName, "scripts");
            if (File.Exists(launcher) && Directory.Exists(scripts))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        return null;
    }

    private static async Task<(bool Success, int ExitCode, string Output)> RunPowerShellFileAsync(string script, string[] arguments)
    {
        var processArguments = new List<string>
        {
            "-NoProfile",
            "-ExecutionPolicy",
            "Bypass",
            "-File",
            script
        };
        processArguments.AddRange(arguments);

        // 安全停服脚本最长等待后台优雅收尾 90 秒，这里给予 120 秒上限复用公共命令执行器。
        var runner = ProcessCommandRunner.CreateWindowsDefault(TimeSpan.FromSeconds(120));
        var result = await runner.RunAsync("powershell.exe", processArguments);
        return (result.Ok, result.ExitCode, result.Output);
    }

    private async Task RunSystemNetworkCommandAsync(string fileName, string[] arguments, string label)
    {
        await RunExclusiveNetworkActionAsync(async () =>
        {
            await RunSystemNetworkCommandCoreAsync(fileName, arguments, label);
            return true;
        });
    }

    private async Task RunSystemNetworkCommandCoreAsync(string fileName, string[] arguments, string label)
    {
        NetworkLog($"{label}...");
        SetToolOutput($"{label}...");
        var result = await _commandRunner.RunAsync(fileName, arguments);
        var output = result.Output;
        var status = result.Ok
            ? string.Format(_localizer.T("CommandDone"), label)
            : string.Format(_localizer.T("CommandFailed"), label, result.ExitCode);
        NetworkLog(status, result.Ok ? UiLogLevel.Information : UiLogLevel.Error);

        if (!string.IsNullOrWhiteSpace(output))
        {
            NetworkLog(output);
        }

        SetToolOutput(string.IsNullOrWhiteSpace(output) ? status : $"{status}{Environment.NewLine}{Environment.NewLine}{output}");
    }

    private void SetToolOutput(string text)
    {
        if (DnsPanel.IsVisible)
        {
            DnsStatusText.Text = text;
        }

        if (NetworkPanel.IsVisible)
        {
            AdapterStatusText.Text = text;
        }
    }

    private void InitializeDnsControls()
    {
        _isSyncingDnsControls = true;
        DnsPresetComboBox.SelectedIndex = 0;
        _isSyncingDnsControls = false;
        ApplyDnsPresetToFields();
    }

    private async Task ApplyDnsSettingsAsync()
    {
        await RunExclusiveNetworkActionAsync(async () => { await ApplyDnsSettingsCoreAsync(); return true; });
    }

    private async Task ApplyDnsSettingsCoreAsync()
    {
        if (AdapterTargetComboBox.SelectedItem is not NetworkAdapterCandidate { IsUp: true, SupportsIpv4: true } adapter)
        {
            SetDnsOperationMessage("SelectAdapter", false);
            return;
        }

        var preset = GetSelectedDnsPreset();
        if (preset == "none")
        {
            SetDnsOperationMessage("SelectDnsPlan", false);
            return;
        }
        var isAutomatic = preset == "automatic";
        var primary = DnsPrimaryTextBox.Text.Trim();
        var secondary = DnsSecondaryTextBox.Text.Trim();
        if (!isAutomatic)
        {
            if (!IsValidIpv4(primary) || (!string.IsNullOrWhiteSpace(secondary) && !IsValidIpv4(secondary)))
            {
                SetDnsOperationMessage("InvalidDnsAddress", false);
                return;
            }
        }

        var plan = isAutomatic ? _localizer.T("AutomaticDns") : string.Join(", ", new[] { primary, secondary }.Where(value => !string.IsNullOrWhiteSpace(value)));
        if (!await ConfirmActionAsync(_localizer.T("ConfirmDnsTitle"),
            string.Format(_localizer.T("ConfirmTargetDns"), adapter.Name, plan)))
        {
            SetDnsOperationMessage("ActionCancelled", false);
            return;
        }

        if (!NetworkTargetStillMatches(adapter.Id, adapter.Name))
        {
            SetDnsOperationMessage("NetworkTargetChanged", false);
            return;
        }
        SetDnsOperationMessage("ApplyingDns", false);
        try
        {
            var result = isAutomatic
                ? await _networkConfiguration.SetAutomaticDnsAsync(adapter.Name)
                : await _networkConfiguration.SetStaticDnsAsync(
                    adapter.Name,
                    primary, string.IsNullOrWhiteSpace(secondary) ? null : secondary);

            var refreshed = RefreshConfiguration();
            var status = SetDnsOperationMessage(result.Success ? "DnsTargetApplied" : result.WasCanceled ? "DnsPartialCanceled" : result.MayHaveChanged ? "DnsMayHaveChanged" : "DnsApplyFailed",
                !refreshed, result.Success ? [adapter.Name] : [result.ExitCode]);
            NetworkLog(status, result.Success ? UiLogLevel.Information : UiLogLevel.Error);
            if (result.Success)
            {
                ShowFeedback(_localizer.T("DnsAppliedTitle"), status, refreshed ? FeedbackSeverity.Success : FeedbackSeverity.Warning);
            }
            else
            {
                ShowFeedback(_localizer.T("ActionFailedTitle"), status, FeedbackSeverity.Danger);
            }

            if (!string.IsNullOrWhiteSpace(result.Output))
            {
                NetworkLog(result.Output);
            }

        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or OperationCanceledException)
        {
            var refreshed = RefreshConfiguration();
            SetDnsOperationMessage("DnsInterruptedCheckCurrent", !refreshed);
            NetworkLog(ex.Message, UiLogLevel.Error);
            ShowFeedback(_localizer.T("ActionFailedTitle"), DnsStatusText.Text, FeedbackSeverity.Warning);
        }
    }

    private void ApplyDnsPresetToFields()
    {
        var preset = GetSelectedDnsPreset();
        var servers = GetPresetDnsServers(preset);
        var isCustom = preset == "custom";

        DnsPrimaryTextBox.IsEnabled = isCustom;
        DnsSecondaryTextBox.IsEnabled = isCustom;
        UpdateDnsApplyAvailability();
        if (servers is null)
        {
            DnsPrimaryTextBox.Text = "";
            DnsSecondaryTextBox.Text = "";
            return;
        }

        DnsPrimaryTextBox.Text = servers.Value.Primary;
        DnsSecondaryTextBox.Text = servers.Value.Secondary;
    }

    private void FillDnsFieldsFromSelectedAdapter()
    {
        if (AdapterTargetComboBox.SelectedItem is not NetworkAdapterCandidate { IsUp: true, SupportsIpv4: true } adapter)
        {
            DnsCurrentText.Text = _localizer.T("SelectDnsTarget");
            UpdateDnsApplyAvailability();
            return;
        }
        var row = _dnsRows.FirstOrDefault(item => item.Id == adapter.Id);
        DnsCurrentText.Text = string.Format(
            _localizer.T("DnsCurrentAddresses"),
            row?.Servers ?? "—",
            row?.Source ?? _localizer.T("DnsOriginUnknown"));
        UpdateDnsApplyAvailability();
    }

    private void UpdateDnsApplyAvailability()
    {
        DnsApplyButton.IsEnabled = !_isApplyingDns && !_isNetworkActionRunning && AdapterTargetComboBox.IsEnabled
            && AdapterTargetComboBox.SelectedItem is NetworkAdapterCandidate { IsUp: true, SupportsIpv4: true } && GetSelectedDnsPreset() != "none";
    }

    private void SelectDnsPreset(string key)
    {
        foreach (ComboBoxItem item in DnsPresetComboBox.Items)
        {
            if (item.Tag?.ToString() == key)
            {
                DnsPresetComboBox.SelectedItem = item;
                return;
            }
        }
    }

    private string GetSelectedDnsPreset()
    {
        return DnsPresetComboBox.SelectedItem is ComboBoxItem item
            ? item.Tag?.ToString() ?? "none"
            : "none";
    }

    private static (string Primary, string Secondary)? GetPresetDnsServers(string preset)
    {
        return preset switch
        {
            "ali" => ("223.5.5.5", "223.6.6.6"),
            "tencent" => ("119.29.29.29", "182.254.116.116"),
            "cloudflare" => ("1.1.1.1", "1.0.0.1"),
            "google" => ("8.8.8.8", "8.8.4.4"),
            "custom" => ("", ""),
            _ => null
        };
    }

    private static bool IsValidIpv4(string value)
    {
        return IPAddress.TryParse(value, out var address) && address.AddressFamily == AddressFamily.InterNetwork;
    }

    private static bool NetworkTargetStillMatches(string id, string name) => NetworkInterface.GetAllNetworkInterfaces()
        .Any(adapter => adapter.Id == id && adapter.Name == name && adapter.OperationalStatus == OperationalStatus.Up && adapter.Supports(NetworkInterfaceComponent.IPv4));

    private static NetworkAdapterCandidate ReadDhcpCandidate(NetworkInterface adapter)
    {
        var supportsIpv4 = adapter.Supports(NetworkInterfaceComponent.IPv4);
        return new(adapter.Id, adapter.Name, adapter.OperationalStatus == OperationalStatus.Up, false, supportsIpv4,
            supportsIpv4 ? adapter.GetIPProperties().GetIPv4Properties()?.IsDhcpEnabled : null);
    }

    private void AddLocalIpInfoRow(string key, string value)
    {
        _localIpInfoRows.Add(new IpInfoRow(_localizer.T(key), string.IsNullOrWhiteSpace(value) ? "-" : value));
    }

    private void AddIpInfoRow(string key, string value)
    {
        _ipInfoRows.Add(new IpInfoRow(_localizer.T(key), string.IsNullOrWhiteSpace(value) ? "-" : value));
    }

    private void AddReportRow(string key, string result, string advice)
    {
        _reportRows.Add(new DiagnosticReportRow(_localizer.T(key), result, advice));
    }

    private string AdviceForState(NetworkState state)
    {
        return state switch
        {
            NetworkState.Healthy => _localizer.T("NoActionNeeded"),
            NetworkState.WifiDisabled => _localizer.T("CheckWifiSwitch"),
            NetworkState.WifiDisconnected => _localizer.T("ConnectWifi"),
            NetworkState.Disconnected => _localizer.T("CheckAdapter"),
            NetworkState.GatewayIssue => _localizer.T("CheckRouter"),
            NetworkState.DnsIssue => _localizer.T("TryDnsSettings"),
            NetworkState.InternetIssue => _localizer.T("CheckProxyOrIsp"),
            _ => _localizer.T("RunAgainLater")
        };
    }

    private string ProbeSummary(ConnectivityReport report, string prefix)
    {
        var probes = report.Probes.Where(probe => probe.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
        if (probes.Count == 0)
        {
            return "-";
        }

        return $"{probes.Count(probe => probe.Ok)}/{probes.Count}";
    }

    private static string FormatLatency(double? latencyMs)
    {
        return latencyMs is { } value && double.IsFinite(value) && value >= 0 ? $"{value:F0} ms" : "-";
    }

    private string LocalizeOperationalStatus(OperationalStatus status)
    {
        return NetworkAdapterPresentation.Status(status, _localizer);
    }

    private static string FormatDuration(TimeSpan duration)
    {
        if (duration.TotalHours >= 1)
        {
            return $"{(int)duration.TotalHours}h {duration.Minutes}m";
        }

        return duration.TotalMinutes >= 1 ? $"{duration.Minutes}m {duration.Seconds}s" : $"{Math.Max(0, duration.Seconds)}s";
    }

    private Forms.NotifyIcon CreateNotifyIcon()
    {
        var icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath ?? System.Reflection.Assembly.GetExecutingAssembly().Location);
        var notifyIcon = new Forms.NotifyIcon
        {
            Icon = icon,
            Visible = true,
            Text = "NetGuardian"
        };
        _trayMenuHost = new TrayMenuHost(this, _trayMenu);
        _trayMenu.CommandRequested += command => _ = RunUiActionAsync(() => RunTrayCommandAsync(command));
        notifyIcon.MouseUp += (_, e) =>
        {
            if (e.Button != Forms.MouseButtons.Right) return;
            Dispatcher.Invoke(() =>
            {
                if (_resourcesCleaned || _isNotifyIconDisposed) return;
                UpdateTrayText();
                _trayMenuHost.ShowAtCursor();
            });
        };
        notifyIcon.MouseDoubleClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) Dispatcher.Invoke(ShowFromTray);
        };
        return notifyIcon;
    }

    private async Task RunTrayCommandAsync(string command)
    {
        if (_resourcesCleaned) return;
        switch (command)
        {
            case "ShowWindow": ShowFromTray(); break;
            case "CheckNow": await RunCheckAsync(); break;
            case "StartMonitor": await StartMonitoringAsync(); break;
            case "Stop": StopMonitoring(); break;
            case "Exit": ExitApplication(); break;
        }
    }

    private void UpdateTrayText(MonitorStatusPresentation? presentation = null)
    {
        if (_notifyIcon is null || _isNotifyIconDisposed)
        {
            return;
        }

        presentation ??= MonitorStatusPresentation.Create(_engine.IsMonitoring, _engine.IsChecking || _isImmediateCheckRunning,
            GuardianStatusStore.Read(GuardianPaths.MachineDirectory), DateTimeOffset.UtcNow, _localizer);
        TrayMonitorPresenter.Apply(_notifyIcon, _trayMenu, presentation, _localizer);
    }

    private void ShowFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
        NotifyWorkspaceNavigation();
    }

    private void HideToTray()
    {
        _tabActivateDebounce.Stop();
        CancelWifiCacheLoad();
        if (_autoWifiScanInFlight && _wifiScan.IsBusy) _wifiScan.Cancel();
        Hide();
        if (!_isNotifyIconDisposed)
        {
            _notifyIcon.Visible = true;
        }
    }

    private readonly ApplicationExitCoordinator _exitCoordinator = new();
    private bool _isExiting => _exitCoordinator.IsExiting;

    private async void ExitApplication()
    {
        if (_isExiting || _isUpdatePreparing) return;
        try { await ExitApplicationAsync(CancellationToken.None); }
        catch (Exception ex)
        {
            Log(ex.Message, UiLogLevel.Error);
            ShowFeedback(_localizer.T("ActionFailedTitle"), ex.Message, FeedbackSeverity.Danger);
        }
    }

    private Task ExitApplicationAsync(CancellationToken token) => _exitCoordinator.ExitAsync(async exitToken =>
    {
        _roamingCancellation?.Cancel();
        _networkActionCancellation?.Cancel();
        if (_networkActionCompletion is { } actionCompletion) await actionCompletion.WaitAsync(exitToken);
        exitToken.ThrowIfCancellationRequested();
        _engine.Stop();
        await ReleaseMonitorLeaseWhenIdleAsync(exitToken);
    }, () =>
    {
        _forceExit = true;
        CleanupResources();
        Close();
    }, token);

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized && _settings.StartMinimizedToTray)
        {
            HideToTray();
        }
    }

    private bool _isCloseDialogShowing = false;

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_isUpdatePreparing && !_forceExit) { e.Cancel = true; return; }
        if (_forceExit)
        {
            CleanupResources();
            return;
        }

        if (_settings.CloseBehavior == "tray")
        {
            DeferCloseAction(this, e, HideToTray);
            return;
        }

        if (_settings.CloseBehavior == "ask")
        {
            e.Cancel = true;
            if (_isCloseDialogShowing) return;
            _isCloseDialogShowing = true;
            DeferCloseAction(this, e, () => _ = ShowCloseDialogAsync());
            return;
        }

        DeferCloseAction(this, e, ExitApplication);
    }

    private static void DeferCloseAction(Window window, CancelEventArgs e, Action action)
    {
        e.Cancel = true;
        // 等 Closing 返回后再关闭、隐藏或询问，避免窗口状态操作重入。
        _ = window.Dispatcher.BeginInvoke(action);
    }

    private async Task ShowCloseDialogAsync()
    {
        try
        {
            var result = await DialogPresentation.ShowAsync(this,
                _localizer.T("ClosePromptTitle"), _localizer.T("ClosePrompt"),
                _localizer.T("CloseTray"), _localizer.T("Cancel"), _localizer.T("CloseExit"));

            if (result == Wpf.Ui.Controls.MessageBoxResult.Primary)
            {
                HideToTray();
            }
            else if (result == Wpf.Ui.Controls.MessageBoxResult.Secondary)
            {
                ExitApplication();
            }
        }
        catch (Exception ex)
        {
            Log(ex.Message, UiLogLevel.Error);
        }
        finally
        {
            _isCloseDialogShowing = false;
        }
    }

    private void CleanupResources()
    {
        if (_resourcesCleaned)
        {
            return;
        }

        _resourcesCleaned = true;
        PeerView.Shutdown();
        _optimizationCancellation?.Cancel();
        _roamingCancellation?.Cancel();
        StopAutomaticUpdate();
        _updateSession?.Dispose();
        _updateHttp.Dispose();
        _currentWifiLifetime.Cancel();
        _networkActionCancellation?.Cancel();
        _windowWorkArea.Dispose();
        _engine.Stop();
        _engine.Dispose();
        _ = ReleaseMonitorLeaseWhenIdleAsync();
        _logRefreshTimer.Stop();
        _tabActivateDebounce.Stop();
        _countdownTimer.Stop();
        _sidebarSpeedTimer.Stop();
        NetworkChange.NetworkAddressChanged -= DashboardNetworkChanged;
        CleanupSpeedTest();
        CancelWifiCacheLoad();
        _wifiScan.Cancel();
        _websiteSession.Cancel();
        _ipSession.Cancel();
        _diagnosticSession.Cancel();
        _multiTargetSession.Cancel();
        _unattendedHealthSession.Cancel();
        CancelConfigSnapshotOperation();
        _qualityCancellation?.Cancel();
        _immediateCheckCancellation?.Cancel();
        DisposeNotifyIcon();
    }

    private void DisposeNotifyIcon()
    {
        if (_isNotifyIconDisposed)
        {
            return;
        }

        _isNotifyIconDisposed = true;
        try
        {
            _notifyIcon.Visible = false;
            _trayMenuHost?.Dispose();
            _notifyIcon.Icon?.Dispose();
            _notifyIcon.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private sealed record QualityProbeRow(string Name, string ResultText, string LatencyText, string Detail);
    private sealed record WebsiteTestRow(string Name, string Status, string HttpStatus, string DnsLatency, string HttpLatency, string Address, string Detail, string TimeText);
    private sealed record IpInfoRow(string Name, string Value);
    private sealed record DiagnosticReportRow(string Item, string Result, string Advice);
    private sealed record DnsServerRow(string Id, string Adapter, string Servers, string Source, string Status, OperationalStatus LinkState, DnsOriginKind Origin = DnsOriginKind.Unknown);
    private sealed record AdapterRow(string Id, string Name, string Type, string Status, string Ipv4, string Gateway, string DnsServers,
        NetworkInterfaceType InterfaceType, OperationalStatus LinkState);

    private sealed class NearbyWifiRow(
        string ssid,
        int signalPercent,
        string authentication,
        string encryption,
        bool isSecure,
        bool isConnectable)
    {
        public string Ssid { get; } = ssid;
        public int SignalPercent { get; } = signalPercent;
        public string Authentication { get; } = authentication;
        public string Encryption { get; } = encryption;
        public bool IsSecure { get; } = isSecure;
        public bool IsConnectable { get; } = isConnectable;
        public bool IsInPriorityList { get; set; }
        public int? Priority { get; set; }
        public string PriorityBadge { get; set; } = "";
    }
}
