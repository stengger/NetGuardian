using System;
using System.Threading;
using System.Threading.Tasks;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Models;
using NetGuardian.Core.Settings;
using NetGuardian.Core.Wifi;

namespace NetGuardian.App;

public partial class MainWindow
{
    private Task? _savedWifiImportTask;

    private Task ImportSavedWifiProfilesAsync() => ImportSavedWifiProfilesAsync(CancellationToken.None);

    private async Task ImportSavedWifiProfilesAsync(CancellationToken cancellationToken)
    {
        if (_resourcesCleaned) return;
        if (_savedWifiImportTask is { IsCompleted: false })
        {
            await _savedWifiImportTask.WaitAsync(cancellationToken);
            return;
        }
        _savedWifiImportTask = ImportSavedWifiProfilesCoreAsync(cancellationToken);
        await _savedWifiImportTask;
    }

    private async Task ImportSavedWifiProfilesCoreAsync(CancellationToken cancellationToken)
    {
        if (_isNetworkActionRunning) return;
        var version = _wifiEditVersion;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        SavedWifiProfileInventory inventory;
        string? currentSsid;
        try
        {
            inventory = await _wifi.GetSavedProfilesAsync(deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            if (_resourcesCleaned) return;
            if (!inventory.Success)
            {
                Log(string.Format(_localizer.T("SavedWifiImportFailed"), inventory.Error), UiLogLevel.Warning);
                return;
            }
            if (inventory.SkippedCount > 0)
                Log(string.Format(_localizer.T("SavedWifiImportSkipped"), inventory.SkippedCount,
                    inventory.Warning ?? inventory.Error), UiLogLevel.Warning);
            else if (inventory.Warning is { } warning)
                Log(string.Format(_localizer.T("SavedWifiImportIncomplete"), warning), UiLogLevel.Warning);
            currentSsid = await _wifi.GetCurrentSsidAsync(deadline.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            if (!_resourcesCleaned) Log(_localizer.T("SavedWifiImportTimeout"), UiLogLevel.Warning);
            return;
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (_resourcesCleaned) return;

        if (_isNetworkActionRunning || version != _wifiEditVersion) return;
        // 先保存独立快照，再发布给界面和监控，避免写入失败仍显示导入成功。
        var (snapshot, result) = WifiProfileImportTransaction.PrepareAndSave(
            _settings, _profiles, inventory, currentSsid, SaveWifiDraft);
        // 仅系统模式变化时也要发布运行时标记，无需写盘。
        PublishSavedSettings(snapshot, acceptWifiModes: true);
        _nearbySavedWifi.View.Refresh();
        ProfileGrid.Items.Refresh();
        UpdateEmptyStates();
        RefreshNearbyPriorityMarkers();
        UpdateWifiSelectionUi();
        UpdateFirstRunGuide();
        if (result.AddedCount > 0) Log(string.Format(_localizer.T("SavedWifiImported"), result.AddedCount));
    }
}
