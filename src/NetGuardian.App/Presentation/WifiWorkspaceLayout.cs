using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using NetGuardian.Core.Localization;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;

namespace NetGuardian.App.Presentation;

internal static class WifiWorkspaceLayout
{
    private sealed class State
    {
        internal WifiLayoutPreferences Preferences = new();
        internal bool Persistent, Horizontal, Applying, ShortDecision, PendingLayout;
        internal Expander? Focused;
        internal Localizer? Labels;
    }
    private static readonly ConditionalWeakTable<FrameworkElement, State> States = new();
    private sealed class ColumnUpdate
    {
        internal bool Pending, Manual;
        internal double? LastAutomaticWidth;
    }
    private static readonly ConditionalWeakTable<DataGrid, ColumnUpdate> ColumnUpdates = new();

    internal static void EnablePersistence(FrameworkElement root)
    {
        var state = GetState(root);
        Restore(root, WifiLayoutPreferences.Load());
        state.Persistent = true;
    }

    internal static void SetLabels(FrameworkElement root, Localizer labels) => GetState(root).Labels = labels;

    internal static WifiLayoutPreferences Snapshot(FrameworkElement root) => GetState(root).Preferences;

    internal static void Restore(FrameworkElement root, WifiLayoutPreferences preferences)
    {
        var state = GetState(root);
        state.Focused = null;
        state.ShortDecision = false;
        state.Preferences = preferences with { HorizontalRatio = WifiLayoutPreferences.Normalize(preferences.HorizontalRatio),
            VerticalRatio = WifiLayoutPreferences.Normalize(preferences.VerticalRatio) };
        state.Applying = true;
        ((Expander)root.FindName("NearbyNetworksExpander")).IsExpanded = state.Preferences.NearbyExpanded;
        ((Expander)root.FindName("PriorityNetworksExpander")).IsExpanded = state.Preferences.PriorityExpanded;
        state.Applying = false;
        Apply(root);
    }

    private static State GetState(FrameworkElement root) => States.GetValue(root, owner =>
    {
        var state = new State();
        foreach (var name in new[] { "NearbyNetworksExpander", "PriorityNetworksExpander" })
        {
            var section = (Expander)owner.FindName(name);
            section.Expanded += Changed;
            section.Collapsed += Changed;
        }
        void Connect(string button, string section)
        {
            var control = (Button)owner.FindName(button);
            var list = (Expander)owner.FindName(section);
            control.Click += (_, _) =>
            {
                if (!control.IsVisible) return;
                state.ShortDecision = true;
                state.Focused = state.Focused == list ? null : list;
                Apply(owner);
            };
        }
        Connect("FocusNearbyList", "NearbyNetworksExpander");
        Connect("FocusPriorityList", "PriorityNetworksExpander");
        void Changed(object sender, RoutedEventArgs args)
        {
            if (state.Applying || !ReferenceEquals(args.OriginalSource, sender)) return;
            state.Focused = null;
            state.ShortDecision = owner.ActualHeight < 600;
            Remember(owner, state, ratio: false, (Expander)sender);
            Apply(owner);
        }
        ((GridSplitter)owner.FindName("WifiWorkspaceSplitter")).DragCompleted += (_, _) => Remember(owner, state, ratio: true);
        ((GridSplitter)owner.FindName("WifiWorkspaceSplitter")).PreviewKeyUp += (_, args) =>
        {
            if (args.Key is Key.Left or Key.Right or Key.Up or Key.Down) Remember(owner, state, ratio: true);
        };
        var region = (Grid)owner.FindName("WifiListsGrid");
        // 列表可能在进入短窗以后才异步填入。合并同一轮扫描引起的多次通知。
        foreach (var name in new[] { "NearbyGrid", "ProfileGrid" })
        {
            var table = (DataGrid)owner.FindName(name);
            ((System.Collections.Specialized.INotifyCollectionChanged)table.Items).CollectionChanged += (_, _) =>
            {
                if (state.ShortDecision || state.PendingLayout || owner.ActualHeight >= 600 || table.Items.Count < 2) return;
                state.PendingLayout = true;
                owner.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
                {
                    state.PendingLayout = false;
                    Apply(owner);
                }));
            };
        }
        var previousSlotWidth = double.NaN;
        region.LayoutUpdated += (_, _) =>
        {
            var width = LayoutInformation.GetLayoutSlot(region).Width;
            if (width == previousSlotWidth) return;
            previousSlotWidth = width;
            // 父级预算改变但 MinWidth 撑住 RenderSize 时不会触发 SizeChanged。
            owner.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => Apply(owner)));
        };
        return state;
    });

    private static void Remember(FrameworkElement root, State state, bool ratio, Expander? changed = null)
    {
        if (state.Focused != null) return;
        var region = (Grid)root.FindName("WifiListsGrid");
        // 只保存手动操作的折叠箭头，另一栏可能因临时放大而收起。
        var a = changed?.Name == "NearbyNetworksExpander" ? changed.IsExpanded : state.Preferences.NearbyExpanded;
        var b = changed?.Name == "PriorityNetworksExpander" ? changed.IsExpanded : state.Preferences.PriorityExpanded;
        var preferences = state.Preferences with { NearbyExpanded = a, PriorityExpanded = b };
        if (ratio && a && b)
        {
            var first = state.Horizontal ? region.ColumnDefinitions[0].ActualWidth : region.RowDefinitions[0].ActualHeight;
            var last = state.Horizontal ? region.ColumnDefinitions[2].ActualWidth : region.RowDefinitions[2].ActualHeight;
            var value = WifiLayoutPreferences.Normalize(first / Math.Max(1, first + last));
            preferences = state.Horizontal ? preferences with { HorizontalRatio = value } : preferences with { VerticalRatio = value };
        }
        state.Preferences = preferences;
        if (state.Persistent) preferences.Save();
    }

    internal static void Apply(FrameworkElement root)
    {
        var state = GetState(root);
        if (state.Applying) return;
        state.Applying = true;
        try
        {
            var region = (Grid)root.FindName("WifiListsGrid");
            var nearby = (FrameworkElement)root.FindName("NearbyNetworksCard");
            var priority = (FrameworkElement)root.FindName("PriorityNetworksCard");
            var splitter = (GridSplitter)root.FindName("WifiWorkspaceSplitter");
            var firstList = (Expander)root.FindName("NearbyNetworksExpander");
            var lastList = (Expander)root.FindName("PriorityNetworksExpander");
            var a = state.Preferences.NearbyExpanded;
            var b = state.Preferences.PriorityExpanded;
            var nearbyTable = (DataGrid)root.FindName("NearbyGrid");
            var priorityTable = (DataGrid)root.FindName("ProfileGrid");
            var leftMinimum = MinimumWidth(nearbyTable) + CardInset(nearby);
            var rightMinimum = MinimumWidth(priorityTable) + CardInset(priority);
            var gap = new GridLength((double)root.FindResource("WifiSplitGap"));
            // 双栏的 MinWidth 可能把 RenderSize 撑到父级分配区域之外；断点必须以布局槽预算为准。
            var slot = LayoutInformation.GetLayoutSlot(region);
            var availableWidth = Math.Min(region.ActualWidth, Math.Max(0, slot.Width - region.Margin.Left - region.Margin.Right));
            var horizontal = a && b && root.ActualWidth >= (double)root.FindResource("WifiWorkspaceBreakpoint")
                && availableWidth + .5 >= leftMinimum + rightMinimum + gap.Value;
            state.Horizontal = horizontal;
            foreach (var name in new[] { "NearbySectionHeader", "PrioritySectionHeader" })
                ((Views.ListSectionHeader)root.FindName(name)).IsCompact = !horizontal;
            var page = (FrameworkElement)root.FindName("WifiPanel");
            var shortViewport = !horizontal && root.ActualHeight < 600;
            var showFocus = shortViewport && a && b;
            if (shortViewport) gap = new GridLength(6);
            ((Border)nearby).Padding = ((Border)priority).Padding = shortViewport
                ? new Thickness(8, 4, 7, 4) : new Thickness(8, 8, 7, 8);
            if (!shortViewport) state.ShortDecision = false;
            if (!showFocus) state.Focused = null;
            else if (!state.ShortDecision && root.ActualHeight > 0 && (nearbyTable.Items.Count > 1 || priorityTable.Items.Count > 1))
            {
                state.ShortDecision = true;
                state.Focused = priorityTable.SelectedItem != null || nearbyTable.SelectedItem == null && nearbyTable.Items.Count < 2
                    ? lastList : firstList;
            }
            void LayoutFocus(string name, Expander list)
            {
                var button = (Button)root.FindName(name);
                button.Visibility = showFocus ? Visibility.Visible : Visibility.Collapsed;
                if (!showFocus) return;
                var title = (state.Labels ??= new Localizer()).T(state.Focused == list ? "WifiShowBoth" : "WifiFocusList");
                button.Content = title;
                AutomationProperties.SetName(button, title + " · " + AutomationProperties.GetName(list));
            }
            LayoutFocus("FocusNearbyList", firstList);
            LayoutFocus("FocusPriorityList", lastList);
            a = firstList.IsExpanded = a && state.Focused != lastList;
            b = lastList.IsExpanded = b && state.Focused != firstList;
            var backup = (Grid)root.FindName("WifiBackupActions");
            var currentCard = (Border)root.FindName("CurrentWifiCard");
            Grid.SetColumnSpan(currentCard, shortViewport ? 1 : 2);
            Grid.SetRow(backup, shortViewport ? 0 : 1);
            Grid.SetColumn(backup, shortViewport ? 1 : 0);
            Grid.SetColumnSpan(backup, shortViewport ? 1 : 2);
            backup.Margin = (Thickness)root.FindResource(shortViewport ? "SpacingLeadingGap" : "SpacingOptionGap");
            currentCard.Margin = shortViewport ? new Thickness(0, 0, 0, 4) : new Thickness(0);
            ((TextBlock)root.FindName("WifiActionHintText")).Visibility = shortViewport ? Visibility.Collapsed : Visibility.Visible;
            // 短工作区缩减留白，所有字段及操作仍保留在各自分区中。
            page.Resources["WifiSectionGap"] = new Thickness(0, 0, 0, shortViewport ? 4 : 20);
            page.Resources["WifiSectionContentGap"] = new Thickness(0, shortViewport ? 0 : 8, 0, 0);
            page.Resources["WifiSummaryPadding"] = new Thickness(12, shortViewport ? 0 : 4, 12, shortViewport ? 0 : 4);
            var actions = (FrameworkElement)root.FindName("WifiPageActions");
            actions.Resources["WifiPrimaryActionWidth"] = shortViewport ? 112d : 144d;
            actions.Resources["ToolbarControlPadding"] = shortViewport ? new Thickness(8, 0, 8, 0) : root.FindResource("ToolbarControlPadding");
            var viewport = (ScrollViewer)root.FindName("WifiContentScrollViewer");
            if (shortViewport) viewport.Padding = new Thickness(0);
            else viewport.SetResourceReference(Control.PaddingProperty, "SpacingScrollViewport");
            var ratio = horizontal ? state.Preferences.HorizontalRatio : state.Preferences.VerticalRatio;
            if (horizontal)
            {
                var available = region.ActualWidth - gap.Value;
                var minimum = leftMinimum / available;
                // 恰好容纳两栏时，浮点除法可能使上界比下界小一个尾数位。
                var maximum = Math.Max(minimum, 1 - rightMinimum / available);
                ratio = Math.Clamp(ratio, minimum, maximum);
            }
            // 任一栏折叠时改为上下排列，折叠栏只占标题高度，展开栏使用剩余空间。
            var first = a ? new GridLength(ratio, GridUnitType.Star) : GridLength.Auto;
            var last = b ? new GridLength(1 - ratio, GridUnitType.Star) : GridLength.Auto;
            for (var i = 0; i < 3; i++)
            {
                var value = i == 0 ? first : i == 1 ? gap : last;
                region.ColumnDefinitions[i].Width = horizontal ? value : i == 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
                region.RowDefinitions[i].Height = horizontal ? i == 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(0) : value;
                // 约束分隔条不能把搜索或核心列拖出面板。
                region.ColumnDefinitions[i].MinWidth = horizontal && i != 1 && (i == 0 ? a : b)
                    ? i == 0 ? leftMinimum : rightMinimum : 0;
                region.RowDefinitions[i].MinHeight = !horizontal && i != 1 && (i == 0 ? a : b)
                    ? Math.Min(122, Math.Max(0, (region.ActualHeight - gap.Value) / 2)) : 0;
            }
            Grid.SetColumn(nearby, 0); Grid.SetRow(nearby, 0);
            Grid.SetColumn(priority, horizontal ? 2 : 0); Grid.SetRow(priority, horizontal ? 0 : 2);
            Grid.SetColumn(splitter, horizontal ? 1 : 0); Grid.SetRow(splitter, horizontal ? 0 : 1);
            splitter.ResizeDirection = horizontal ? GridResizeDirection.Columns : GridResizeDirection.Rows;
            splitter.Cursor = horizontal ? Cursors.SizeWE : Cursors.SizeNS;
            splitter.IsEnabled = a && b;
            splitter.Visibility = a && b ? Visibility.Visible : Visibility.Collapsed;
            foreach (var name in new[] { "NearbyGrid", "ProfileGrid" })
            {
                var table = (DataGrid)root.FindName(name);
                table.HeadersVisibility = DataGridHeadersVisibility.All;
                table.ColumnHeaderHeight = (double)root.FindResource("WifiTableHeaderHeight");
                table.SizeChanged -= TableResized;
                table.SizeChanged += TableResized;
                QueueColumns(table);
            }
            var summary = (TextBlock)root.FindName("WifiRecoverySummaryText");
            summary.MaxWidth = Math.Max(100, ((FrameworkElement)root.FindName("CurrentWifiCard")).ActualWidth * .42);
            summary.TextTrimming = TextTrimming.CharacterEllipsis;
        }
        finally { state.Applying = false; }
    }

    // 卡片描边和留白属于列预算之外，避免新增表面挤占列表的必要列。
    private static double CardInset(FrameworkElement element) => element is Border card
        ? card.Padding.Left + card.Padding.Right + card.BorderThickness.Left + card.BorderThickness.Right : 0;

    private static double MinimumWidth(DataGrid table) => table.RowHeaderWidth
        + (double)table.FindResource("OverlayScrollHitWidth")
        + table.Columns.Where(c => table.Name == "NearbyGrid" || c != table.Columns[3] && c != table.Columns[5])
            .Sum(c => c.MinWidth);

    private static void TableResized(object sender, SizeChangedEventArgs args) => QueueColumns((DataGrid)sender);
    private static void QueueColumns(DataGrid table)
    {
        var state = ColumnUpdates.GetOrCreateValue(table);
        if (state.Pending) return;
        state.Pending = true;
        // 合并同一轮布局触发的列更新，等视口完成测量后再使用实际宽度预算。
        table.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            state.Pending = false;
            ApplyColumns(table);
        }));
    }
    private static void ApplyColumns(DataGrid table)
    {
        if (table.ActualWidth <= 0) return;
        var state = ColumnUpdates.GetOrCreateValue(table);
        var fill = table.Columns[table.Name == "NearbyGrid" ? 0 : 1];
        // 自动填充使用视口逻辑宽度预算；用户改过名称列后不再覆盖其选择。
        if (state.LastAutomaticWidth is { } previous && fill.Width.IsAbsolute && Math.Abs(fill.Width.Value - previous) > .5)
            state.Manual = true;
        var optional = table.Name == "NearbyGrid" ? Array.Empty<int>() : new[] { 3, 5 };
        var reserve = (double)table.FindResource("OverlayScrollHitWidth");
        var required = table.RowHeaderWidth + reserve + table.Columns.Sum(c => ReferenceEquals(c, fill)
            ? Math.Max(state.Manual ? fill.Width.Value : c.MinWidth, c.MinWidth) : c.Width.IsAbsolute ? Math.Max(c.Width.Value, c.MinWidth) : c.MinWidth);
        foreach (var i in optional) table.Columns[i].Visibility = table.ActualWidth + .5 >= required ? Visibility.Visible : Visibility.Collapsed;
        if (state.Manual) return;
        var remaining = Math.Max(fill.MinWidth, table.ActualWidth - table.RowHeaderWidth - reserve - table.Columns
            .Where(c => !ReferenceEquals(c, fill) && c.Visibility == Visibility.Visible)
            .Sum(c => c.Width.IsAbsolute ? Math.Max(c.Width.Value, c.MinWidth) : c.ActualWidth));
        fill.Width = new DataGridLength(remaining);
        state.LastAutomaticWidth = remaining;
    }
}
