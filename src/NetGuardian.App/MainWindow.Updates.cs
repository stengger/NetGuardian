using System;
using System.IO;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using NetGuardian.App.Presentation;
using NetGuardian.App.Updates;
using NetGuardian.Core.Updates;

namespace NetGuardian.App;

public partial class MainWindow
{
    private UpdateClient _updateHttp = null!;
    private readonly UpdateStorage _updateStorage = new();
    private readonly CancellationTokenSource _autoUpdateLifetime = new();
    private int _updateNetworkRestored;
    private bool _automaticSession;
    private PendingReleaseNotesStore _pendingReleaseNotes = null!;
    private UpdateSettingsControls? _updateSettingsControls;
    private UpdateSession? _updateSession;
    private bool _releaseNotesEvaluated;
    private bool _isUpdatePreparing;
    private bool? _previousUpdateSucceeded;
    private string? _previousUpdateLog;
    private string? _previousUpdateVersion;
    private DateTime _previousUpdateTime;
    private static Version CurrentAppVersion
    {
        get
        {
            var version = typeof(MainWindow).Assembly.GetName().Version!;
            return new Version(version.Major, version.Minor, version.Build);
        }
    }

    private void InitializeUpdates()
    {
        _pendingReleaseNotes = new(_updateStorage);
        _updateSettingsControls = new(AutoDownloadUpdatesCheckBox, ShowReleaseNotesAfterUpdateCheckBox,
            AutoDownloadUpdatesDescription, _settings, SaveSettings);
        _updateHttp = UpdateClient.CreateOfficial(_updateStorage.PrepareRoot, UpdateStorage.AssertProtected,
            UpdateStorage.CreatePartial, UpdateProxyPolicy.AllowMirrorDirect);
        _updateSession = new UpdateSession(_updateHttp.Service, CurrentAppVersion, async (release, token) =>
        {
            var directory = Path.Combine(_updateStorage.Root, "downloads");
            if (!Directory.Exists(directory)) return default;
            return await _updateHttp.InspectCacheAsync(release, _updateStorage.PrepareDownloads(), token);
        }, downloaded => UpdateStorage.ProtectFile(downloaded.InstallerPath));
        _updateSession.Changed += ApplyUpdateText;
        LoadPreviousUpdateResult();
        ApplyUpdateText();

        Loaded += (_, _) => QueueReleaseNotes();
        IsVisibleChanged += (_, _) => { if (IsVisible) QueueReleaseNotes(); };
        StateChanged += (_, _) => { if (WindowState != WindowState.Minimized) QueueReleaseNotes(); };
        QueueReleaseNotes();
        var lifetime = _autoUpdateLifetime.Token;
        if (_updateHttp.Signed is not null)
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => _ = RunAutomaticUpdateAsync(lifetime)));
    }

    private async Task RunAutomaticUpdateAsync(CancellationToken lifetime)
    {
        if (lifetime.IsCancellationRequested || _updateSession is not { } session) return;

        bool Active() => !lifetime.IsCancellationRequested && !_isExiting && !_resourcesCleaned;
        bool Enabled() => _store.TryLoadPrimary(out var latest) ? latest.AutoDownloadUpdates
            : _isFirstRun && !File.Exists(_store.Path);

        void SaveSchedule()
        {
            // 只合并调度进度，避免常驻窗口用启动时的配置覆盖其他设置。
            if (_store.TryLoadPrimary(out var latest))
            {
                if (!latest.AutoDownloadUpdates) throw new OperationCanceledException();
                AutoUpdateSchedule.Read(_settings).Apply(latest);
                _store.Save(latest);
            }
            else if (_isFirstRun && !File.Exists(_store.Path)) SaveSettings();
            else throw new IOException();
        }

        var coordinator = new AutoUpdateCoordinator(_settings,
            () => UpdateInstallLauncher.IsInstalledDirectory(AppContext.BaseDirectory),
            Active,
            () => session.Phase, () => session.IsBusy || _isUpdatePreparing,
            SaveSchedule, session.CheckAsync, DownloadUpdateAsync, () => session.Error, LogAutomaticUpdateError,
            stillEnabled: Enabled);
        var healthy = _reportSelection.Report?.Ok == true;
        try { NetworkChange.NetworkAvailabilityChanged += UpdateNetworkAvailabilityChanged; }
        catch (NetworkInformationException ex) { LogAutomaticUpdateError(ex); }
        AutoDownloadUpdatesCheckBox.Unchecked += CancelAutomaticUpdate;
        await AutoUpdateSchedule.RunAsync(async () =>
        {
            if (!Active() || session.IsBusy || _isUpdatePreparing) return;
            var report = _reportSelection.Report;
            var restored = Interlocked.Exchange(ref _updateNetworkRestored, 0) != 0 ||
                !healthy && report is { Ok: true } && report.CheckedAt > _settings.LastAutoUpdateCheckUtc;
            healthy = report?.Ok == true;
            _automaticSession = true;
            try
            {
                if (await coordinator.TryRunAsync(restored) && Active() && IsUpdateWindowVisible &&
                    session.Downloaded is { } downloaded)
                    ShowFeedback(_localizer.T("UpdateTitle"),
                        string.Format(_localizer.T("UpdateAutoDownloadReady"), downloaded.Version), FeedbackSeverity.Success);
            }
            finally { _automaticSession = false; }
        }, lifetime);
    }

    private void UpdateNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e) =>
        Interlocked.Exchange(ref _updateNetworkRestored, e.IsAvailable ? 1 : 0);

    private void CancelAutomaticUpdate(object sender, RoutedEventArgs e)
    {
        if (_automaticSession) _updateSession?.Cancel();
    }

    private void StopAutomaticUpdate()
    {
        NetworkChange.NetworkAvailabilityChanged -= UpdateNetworkAvailabilityChanged;
        AutoDownloadUpdatesCheckBox.Unchecked -= CancelAutomaticUpdate;
        _autoUpdateLifetime.Cancel();
        _autoUpdateLifetime.Dispose();
    }

    private bool IsUpdateWindowVisible => IsLoaded && IsVisible && WindowState != WindowState.Minimized;

    private void LogAutomaticUpdateError(Exception error)
    {
        if (error is OperationCanceledException)
            Log(_localizer.T("UpdateAutoOperationCancelledLog"));
        else
            Log(string.Format(_localizer.T("UpdateAutoOperationFailedLog"),
                AutoUpdateCoordinator.DescribeFailure(error, _updateHttp.Signed?.Status)), UiLogLevel.Warning);
    }

    private void QueueReleaseNotes()
    {
        if (_releaseNotesEvaluated || _resourcesCleaned || _isExiting) return;
        // 更新重启时先让 App 发出 ApplicationIdle 的就绪信号。
        Dispatcher.BeginInvoke(DispatcherPriority.SystemIdle, new Action(TryShowReleaseNotes));
    }

    private void TryShowReleaseNotes()
    {
        if (_releaseNotesEvaluated || _resourcesCleaned || _isExiting) return;

        PendingReleaseNotes? pending = null;
        try { pending = _pendingReleaseNotes.TryLoad(); }
        catch (Exception ex) { LogReleaseNotesError(ex); }
        var version = CurrentAppVersion;
        var decision = UpdateReleaseNotesPolicy.Evaluate(version, _settings.ShowReleaseNotesAfterUpdate,
            _settings.LastSeenReleaseNotesVersion, pending);
        if (decision.ShouldShow && !IsUpdateWindowVisible) return;

        _releaseNotesEvaluated = true;
        try
        {
            if (decision.ShouldPersistLastSeen)
            {
                var previous = _settings.LastSeenReleaseNotesVersion;
                _settings.LastSeenReleaseNotesVersion = version.ToString();
                try { SaveSettings(); }
                catch
                {
                    _settings.LastSeenReleaseNotesVersion = previous;
                    throw;
                }
            }
            if (decision.ShouldClearPending) _pendingReleaseNotes.Clear();
            if (decision.ShouldShow)
                new ReleaseNotesDialog(_localizer, version, decision.NotesBody) { Owner = this }.ShowDialog();
        }
        catch (Exception ex) { LogReleaseNotesError(ex); }
    }

    private void LogReleaseNotesError(Exception error) =>
        Log(string.Format(_localizer.T("UpdateReleaseNotesRecordFailedLog"), error.Message), UiLogLevel.Warning);

    private void ApplyUpdateText()
    {
        if (_updateSession is null) return;
        UpdatePresentation.Apply(this, _updateSession, CurrentAppVersion, _localizer,
            UpdateInstallLauncher.IsInstalledDirectory(AppContext.BaseDirectory));
        UpdatePresentation.ApplyHistory(this, _localizer, _previousUpdateSucceeded, _previousUpdateVersion, _previousUpdateTime, _previousUpdateLog);
    }

    private void LoadPreviousUpdateResult()
    {
        try
        {
            _previousUpdateSucceeded = null;
            var resultFile = Path.Combine(_updateStorage.Root, "last-result.json");
            if (!File.Exists(resultFile)) return;
            UpdateStorage.AssertProtected(new FileInfo(resultFile));
            if (new FileInfo(resultFile).Length > 65536) return;
            using var result = JsonDocument.Parse(File.ReadAllText(resultFile));
            if (result.RootElement.TryGetProperty("Stage", out var stage) && stage.GetString() == "Installed") return;
            _previousUpdateVersion = result.RootElement.TryGetProperty("Version", out var version) ? version.GetString() : "—";
            _previousUpdateTime = File.GetLastWriteTime(resultFile);
            _previousUpdateSucceeded = result.RootElement.GetProperty("Success").GetBoolean();
            var job = result.RootElement.GetProperty("JobDirectory").GetString();
            _previousUpdateLog = Path.Combine(job ?? _updateStorage.Root, "update.log");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or System.Collections.Generic.KeyNotFoundException)
        { _previousUpdateSucceeded = null; }
    }

    private async void UpdateCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_updateSession is null || _isUpdatePreparing || _updateSession.IsBusy) return;
        _automaticSession = false;
        await _updateSession.CheckAsync();
    }

    private async void UpdateDownload_Click(object sender, RoutedEventArgs e)
    {
        if (_updateSession is null || _isUpdatePreparing || _updateSession.IsBusy || _updateSession.Release is null) return;
        _automaticSession = false;
        await DownloadUpdateAsync();
    }

    private async Task<UpdatePhase?> DownloadUpdateAsync()
    {
        if (_updateSession is not { } session) return null;
        try
        {
            return await session.DownloadAsync(_updateStorage.PrepareDownloads());
        }
        catch (Exception ex)
        {
            session.DownloadPreparationFailed(ex);
            return UpdatePhase.Failed;
        }
    }

    private void UpdateCancel_Click(object sender, RoutedEventArgs e) => _updateSession?.Cancel();

    private async void UpdateInstall_Click(object sender, RoutedEventArgs e)
    {
        if (_updateSession is not { Phase: UpdatePhase.Ready, Downloaded: { } downloaded } || _isUpdatePreparing) return;
        _isUpdatePreparing = true;
        try
        {
            ApplyUpdateText();
            if (!await ConfirmActionAsync(_localizer.T("UpdateConfirmTitle"),
                string.Format(_localizer.T("UpdateConfirmMessage"), downloaded.Version))) return;
            _updateSession.BeginInstall();
            if (_updateHttp.Signed is not null)
            {
                try
                {
                    _pendingReleaseNotes.Save(new(downloaded.Version.ToString(),
                        _updateSession.Release?.Notes ?? string.Empty, DateTimeOffset.UtcNow));
                }
                catch (Exception ex) { LogReleaseNotesError(ex); }
            }
            IsEnabled = false;
            await new UpdateInstallLauncher(_updateStorage).PrepareAndExitAsync(downloaded,
                ExitApplicationAsync, _updateSession.WaitForExit, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _updateSession.InstallFailed(ex);
            Log(ex.Message, UiLogLevel.Error);
        }
        finally { IsEnabled = true; _isUpdatePreparing = false; ApplyUpdateText(); }
    }
}
