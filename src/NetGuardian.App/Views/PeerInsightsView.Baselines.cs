using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using NetGuardian.App.Presentation;
using NetGuardian.Core.PeerDiagnostics;

namespace NetGuardian.App.Views;

public partial class PeerInsightsView
{
    private sealed record Change(ExperimentSummary Summary, bool Delete, bool Expired);
    private Change? _pendingChange;

    internal void OpenBaselines()
    {
        if (_store == null || _journal == null) return;
        Visibility = Visibility.Visible;
        if (HasReplay) Section.IsExpanded = true;
        if (!TagSection.IsExpanded) TagSection.IsExpanded = true;
        else if (!HasReplay) _ = RefreshAsync();
        // 入口可能刚从折叠状态恢复，等本次布局完成后再定位到标题。
        var request = _generation;
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (request != _generation || !TagSection.IsVisible || !TagSection.IsExpanded) return;
            TagSection.Focus();
            TagSection.BringIntoView(new Rect(0,0,Math.Min(200,TagSection.ActualWidth),44));
        },System.Windows.Threading.DispatcherPriority.Background);
    }

    private string DetailsLabel(DetailStatus status) => status switch
    {
        DetailStatus.Available => T("有明细","Details"),
        DetailStatus.Expired => T("明细已过期","Details expired"),
        _ => T("仅摘要","Summary only")
    };

    private ExperimentSummary? Select(Guid id)
    {
        var value = Baselines.Items.Cast<Option>().FirstOrDefault(o => o.Summary.Id == id);
        if (value != null) Baselines.SelectedItem = value;
        return value?.Summary;
    }

    private void SetBusy(bool saving)
    {
        _saving = saving;
        Save.IsEnabled = _storeReady && Chart.Line != null && !saving && IsVisible;
        Baselines.IsEnabled = !saving;
        Inputs.IsEnabled = !saving && Chart.Line != null;
        Commands();
    }

    private void Commands()
    {
        var item = Baselines.SelectedItem as Option;
        var ready = _storeReady && !_saving && item != null;
        Compare.IsEnabled = Reuse.IsEnabled = ready && Chart.Line != null;
        TogglePin.IsEnabled = RemoveBaseline.IsEnabled = ready;
        TogglePin.Content = item?.Summary.Pinned == true ? T("取消置顶","Unpin") : T("置顶","Pin");
    }

    private void ShowBaseline()
    {
        Commands();
        if (Baselines.SelectedItem is not Option option)
        {
            SelectedBaseline.Text = "";
            return;
        }
        var item = option.Summary;
        var date = item.Expires.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        var expiry = item.Pinned ? T($"已置顶 · 普通期限 {date}", $"Pinned · Ordinary expiry {date}")
            : T($"保留至 {date}", $"Expires {date}");
        SelectedBaseline.Text = T("已选基准   ","Selected baseline   ") + expiry + " · " + DetailsLabel(option.Details) +
            T($" · {item.Count} 条",$" · {item.Count} samples") + "\n" + PeerInsights.Conditions(item.Labels,_english) +
            "\n" + PeerStream.Describe(item,_english);
    }

    private static (ExperimentSummary Item, DetailStatus Details)[] ReadBaselines(
        ExperimentStore store, DiagnosticJournal journal, DateTimeOffset now)
    {
        var stored = store.Read();
        JournalEntry[] latest = [];
        if (stored.Any(s => s.First > now.AddHours(-1)))
        {
            try { latest = journal.Snapshot().Rows; }
            catch (Exception e) when (Unavailable(e)) { /* 明细不可查时仍能管理独立摘要。 */ }
        }
        return stored.Select(s => (s,s.DetailState(latest,now))).ToArray();
    }

    private void DisplayOptions((ExperimentSummary Item, DetailStatus Details)[] items)
    {
        Baselines.ItemsSource = items.Select(pair => new Option(
            (pair.Item.Pinned ? "★ " : "") + $"{pair.Item.First.ToLocalTime():MM-dd HH:mm:ss} · " +
            DetailsLabel(pair.Details), pair.Item, pair.Details)).ToArray();
        Baselines.SelectedIndex = items.Length > 0 ? 0 : -1;
        Commands();
    }

    private async Task RefreshBaselinesAsync(ExperimentStore store, DiagnosticJournal journal)
    {
        var gen = ++_generation;
        ClearResult();
        Message.Text = T("正在核对基准…","Checking baselines…");
        try
        {
            var items = await Task.Run(() => ReadBaselines(store,journal,DateTimeOffset.UtcNow));
            if (gen != _generation) return;
            _storeReady = true;
            DisplayOptions(items);
            Message.Text = items.Length == 0 ? T("还没有可用的基准。","No saved baselines.") : "";
        }
        catch (Exception e) when (Unavailable(e))
        {
            if (gen == _generation) Message.Text = T("无法读取已存基准。","Baselines unavailable.");
        }
    }

    private void DismissChange()
    {
        _pendingChange = null;
        ConfirmPanel.Visibility = Visibility.Collapsed;
        ConfirmText.Text = "";
    }

    private void CancelChangeClick(object sender,RoutedEventArgs e)
    {
        var deleting = _pendingChange?.Delete == true;
        DismissChange();
        (deleting ? RemoveBaseline : TogglePin).Focus();
    }

    private void ManageClick(object sender,RoutedEventArgs e)
    {
        DismissChange();
        if (_saving || !_storeReady || Baselines.SelectedItem is not Option choice) return;
        Message.Text = _comparison = "";
        var item = choice.Summary;
        var now = DateTimeOffset.UtcNow;
        if (!item.Visible(now))
        {
            Message.Text = T("基准已过期或时间有误，请刷新。","Expired or clock changed. Refresh history.");
            return;
        }
        bool delete = sender == RemoveBaseline;
        if (!delete && !item.Pinned && Baselines.Items.Cast<Option>().Count(o => o.Summary.Pinned) >= BaselinePolicy.MaximumPinned)
        {
            Message.Text = T("已置顶 8 份，请先取消一份。","8 summaries are already pinned. Unpin one first.");
            return;
        }
        var expired = item.Expires <= now;
        var prompt = delete
            ? T("删除这份摘要？原始明细和片段不受影响。","Delete this summary? Original samples and clips are unaffected.")
            : !item.Pinned
                ? T("置顶后，匿名摘要将保留到主动取消或删除。逐秒明细仍只保留 1 小时。确认置顶？",
                    "Keep the anonymous summary until unpinned or deleted? Details still expire after 1 hour.")
                : expired
                    ? T("已超过 7 天，取消置顶会立即移除这份摘要。确认移除？",
                        "Older than 7 days. Unpinning removes this summary immediately. Remove it?")
                    : T("取消置顶后恢复原来的 7 天期限。确认取消？","Unpin and restore the original 7-day expiry?");
        _pendingChange = new(item,delete,expired);
        ConfirmText.Text = $"{item.First.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {prompt}";
        ConfirmPanel.Visibility = Visibility.Visible;
        ConfirmPanel.BringIntoView();
        CancelChange.Focus();
    }

    private async void ConfirmChangeClick(object sender,RoutedEventArgs e)
    {
        if (_saving || !_storeReady || _pendingChange is not { } pending || _store is not { } store ||
            Baselines.SelectedItem is not Option selected || selected.Summary != pending.Summary) return;
        var gen = _generation;
        var item = pending.Summary;
        DismissChange();
        SetBusy(true);
        try
        {
            await Task.Run(() =>
            {
                if (pending.Delete) store.Delete(item.Id);
                else store.SetPinned(item.Id,!item.Pinned,pending.Expired);
            });
            if (gen != _generation) return;
            await RefreshAsync();
            if (gen+1 != _generation) return;
            var saved = Select(item.Id);
            bool removed = pending.Delete || item.Pinned && pending.Expired;
            if (!_storeReady || (removed ? saved != null : saved != (item with { Pinned=!item.Pinned })))
                Message.Text = T("无法核对变更，请刷新。","Change not verified. Refresh history.");
            else
                Message.Text = removed ? T("已移除摘要。","Summary removed.") :
                    item.Pinned ? T("已取消置顶。","Summary unpinned.") : T("已置顶匿名摘要。","Anonymous summary pinned.");
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            if (gen == _generation)
                Message.Text = T("未能确认变更，请检查期限、置顶数量和本机记录后重试。",
                    "Change unconfirmed. Check expiry, pin count and local history before retrying.");
        }
        finally { SetBusy(false); }
    }
}
