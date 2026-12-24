using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using NetGuardian.Core.Network;

namespace NetGuardian.App;

public partial class MainWindow
{
    private int _hostsInspectVersion;
    private bool _hostsLoadedOnce;
    private bool _hostsLastReadFailed;
    private DateTime? _hostsLastFileWriteUtc;
    private HostsInspectionReport? _latestHostsReport;

    private void InitializeHostsInspector()
    {
        HostsInspectorView.RefreshRequested += async (_, _) => await RefreshHostsInspectorAsync();
        HostsInspectorView.CopyRequested += (_, _) => CopyHostsSummary();
        HostsInspectorView.LocateFileRequested += (_, _) => LocateHostsFile();
    }

    private async Task RefreshHostsIfNeededAsync()
    {
        if (_resourcesCleaned) return;
        if (_hostsLoadedOnce && !_hostsLastReadFailed)
        {
            DateTime? currentWriteUtc = null;
            try
            {
                var path = _latestHostsReport?.FilePath ?? HostsInspector.DefaultHostsPath;
                if (File.Exists(path)) currentWriteUtc = File.GetLastWriteTimeUtc(path);
            }
            catch { }
            if (currentWriteUtc == _hostsLastFileWriteUtc) return;
        }
        await RefreshHostsInspectorAsync();
    }

    private async Task RefreshHostsInspectorAsync()
    {
        if (_resourcesCleaned) return;
        var version = Interlocked.Increment(ref _hostsInspectVersion);
        var settingsSnapshot = _settings.CreateSnapshot();
        HostsInspectionReport report;
        try
        {
            report = await Task.Run(() => HostsInspector.Inspect(settings: settingsSnapshot));
        }
        catch (Exception ex)
        {
            report = new HostsInspectionReport(
                HostsInspector.DefaultHostsPath, false, null, null, false, null, [], [], [], ex.Message);
        }

        if (_resourcesCleaned || version != _hostsInspectVersion) return;
        _hostsLoadedOnce = true;
        _hostsLastReadFailed = !report.ReadSucceeded;
        try
        {
            _hostsLastFileWriteUtc = File.Exists(report.FilePath) ? File.GetLastWriteTimeUtc(report.FilePath) : null;
        }
        catch
        {
            _hostsLastFileWriteUtc = null;
        }
        _latestHostsReport = report;
        HostsInspectorView.SetReport(report, _localizer);
    }

    private void CopyHostsSummary()
    {
        if (string.IsNullOrWhiteSpace(HostsInspectorView.RedactedSummary)) return;
        try
        {
            Clipboard.SetText(HostsInspectorView.RedactedSummary);
            HostsInspectorView.ShowCopyFeedback(_localizer.T("CopiedToClipboard"));
        }
        catch (Exception ex)
        {
            HostsInspectorView.ShowCopyFeedback(string.Format(_localizer.T("CopyFailedFormat"), ex.Message));
        }
    }

    private void LocateHostsFile()
    {
        try
        {
            var path = _latestHostsReport?.FilePath ?? HostsInspector.DefaultHostsPath;
            var dir = Path.GetDirectoryName(path);
            if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            }
            else if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            HostsInspectorView.ShowCopyFeedback(ex.Message);
        }
    }
}
