using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Media3D;
using System.Windows.Threading;

namespace NetGuardian.App.Presentation;

public static class ResultTableInteraction
{
    internal static Func<bool> ClientAreaAnimationEnabled { get; set; } = () => SystemParameters.ClientAreaAnimation;

    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(ResultTableInteraction), new PropertyMetadata(false, EnabledChanged));
    public static readonly DependencyProperty DeferSingleClickProperty = DependencyProperty.RegisterAttached(
        "DeferSingleClick", typeof(bool), typeof(ResultTableInteraction), new PropertyMetadata(false));
    public static readonly DependencyProperty DetailsVisibilityProperty = DependencyProperty.RegisterAttached(
        "DetailsVisibility", typeof(Visibility), typeof(ResultTableInteraction), new PropertyMetadata(Visibility.Collapsed, DetailsVisibilityChanged));
    private static readonly ConditionalWeakTable<DataGrid, Gesture> Gestures = new();
    private static readonly ConditionalWeakTable<DataGridRow, Transition> Transitions = new();

    public static bool GetIsEnabled(DependencyObject target) => (bool)target.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject target, bool value) => target.SetValue(IsEnabledProperty, value);
    public static bool GetDeferSingleClick(DependencyObject target) => (bool)target.GetValue(DeferSingleClickProperty);
    public static void SetDeferSingleClick(DependencyObject target, bool value) => target.SetValue(DeferSingleClickProperty, value);
    public static Visibility GetDetailsVisibility(DependencyObject target) => (Visibility)target.GetValue(DetailsVisibilityProperty);
    public static void SetDetailsVisibility(DependencyObject target, Visibility value) => target.SetValue(DetailsVisibilityProperty, value);

    private sealed class Gesture
    {
        public DataGridRow? Row;
        public Point Start;
        public DispatcherTimer? Pending;
    }
    private sealed class Transition
    {
        public int Version;
        public bool PendingExpand;
        public double PendingFromHeight;
        public double PendingFromOpacity;
    }

    private static void EnabledChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not DataGrid grid) return;
        grid.PreviewMouseDown -= Down; grid.PreviewMouseUp -= Up; grid.PreviewMouseMove -= Move;
        grid.PreviewKeyDown -= Key; grid.LoadingRow -= RowLoading; grid.Unloaded -= Unloaded;
        if (!(bool)args.NewValue)
        {
            ResetGridPresenters(grid);
            return;
        }
        grid.PreviewMouseDown += Down; grid.PreviewMouseUp += Up; grid.PreviewMouseMove += Move;
        grid.PreviewKeyDown += Key; grid.LoadingRow += RowLoading; grid.Unloaded += Unloaded;
    }

    private static void ResetGridPresenters(DataGrid grid)
    {
        for (var i = 0; i < grid.Items.Count; i++)
        {
            if (grid.ItemContainerGenerator.ContainerFromIndex(i) is not DataGridRow row) continue;
            if (Descendant<DataGridDetailsPresenter>(row) is not { } presenter) continue;
            ResetPresenter(presenter, Transitions.GetOrCreateValue(row), row.DetailsVisibility);
        }
    }

    private static void ResetPresenter(DataGridDetailsPresenter presenter, Transition? transition, Visibility visibility)
    {
        if (transition is not null)
        {
            transition.Version++;
            transition.PendingExpand = false;
        }
        presenter.BeginAnimation(FrameworkElement.HeightProperty, null);
        presenter.BeginAnimation(UIElement.OpacityProperty, null);
        presenter.Height = double.NaN;
        presenter.Opacity = 1;
        presenter.Visibility = visibility;
    }

    internal static T? Ancestor<T>(DependencyObject? source) where T : DependencyObject
    {
        for (var current = source; current is not null; current = Parent(current))
            if (current is T match) return match;
        return null;
    }

    private static T? Descendant<T>(DependencyObject? root) where T : DependencyObject
    {
        if (root is null) return null;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (Descendant<T>(child) is { } nested) return nested;
        }
        return null;
    }

    private static DependencyObject? Parent(DependencyObject value) => value is Visual or Visual3D
        ? VisualTreeHelper.GetParent(value) : value is FrameworkContentElement content ? content.Parent : LogicalTreeHelper.GetParent(value);

    private static DataGridRow? PlainRow(DependencyObject? source)
    {
        for (var current = source; current is not null; current = Parent(current))
        {
            if (current is ButtonBase or TextBoxBase or PasswordBox or ScrollBar or Thumb or Hyperlink or DataGridDetailsPresenter or DataGridRowHeader)
                return null;
            if (current is FrameworkElement { Cursor: { } cursor } && cursor == Cursors.SizeAll) return null;
            if (current is DataGridRow row) return row;
        }
        return null;
    }

    private static void Down(object sender, MouseButtonEventArgs args)
    {
        if (args.ChangedButton != MouseButton.Left) return;
        var grid = (DataGrid)sender;
        if (!CanToggleDetails(grid)) return;
        var gesture = Gestures.GetOrCreateValue(grid);
        gesture.Pending?.Stop();
        gesture.Row = args.ClickCount > 1 ? null : PlainRow(args.OriginalSource as DependencyObject);
        gesture.Start = args.GetPosition(grid);
    }

    private static void Move(object sender, MouseEventArgs args)
    {
        var grid = (DataGrid)sender;
        var gesture = Gestures.GetOrCreateValue(grid);
        var position = args.GetPosition(grid);
        if (Math.Abs(position.X - gesture.Start.X) > SystemParameters.MinimumHorizontalDragDistance
            || Math.Abs(position.Y - gesture.Start.Y) > SystemParameters.MinimumVerticalDragDistance)
            gesture.Row = null;
    }

    private static void Up(object sender, MouseButtonEventArgs args)
    {
        if (args.ChangedButton != MouseButton.Left) return;
        var grid = (DataGrid)sender;
        if (!CanToggleDetails(grid)) return;
        var gesture = Gestures.GetOrCreateValue(grid);
        var row = gesture.Row;
        gesture.Row = null;
        if (row is null || !ReferenceEquals(row, PlainRow(args.OriginalSource as DependencyObject))) return;
        if (!GetDeferSingleClick(grid)) { Toggle(row); return; }
        // Wi-Fi 保留原有双击编辑：第二次按下会取消尚未执行的单击。
        var item = row.Item;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(System.Windows.Forms.SystemInformation.DoubleClickTime) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            gesture.Pending = null;
            if (row.IsLoaded && ReferenceEquals(row.Item, item)) Toggle(row);
        };
        gesture.Pending = timer;
        timer.Start();
    }

    private static void Key(object sender, KeyEventArgs args)
    {
        if (args.Key is not (System.Windows.Input.Key.Enter or System.Windows.Input.Key.Space) || args.KeyboardDevice.Modifiers != ModifierKeys.None) return;
        var source = args.OriginalSource as DependencyObject;
        if (Ancestor<DataGridRowHeader>(source) is not null && Ancestor<ToggleButton>(source) is { } button)
        {
            if (args.Key == System.Windows.Input.Key.Enter) { button.IsChecked = button.IsChecked != true; args.Handled = true; }
            return;
        }
        if (source is null || Ancestor<DataGrid>(source) is not { } grid || !CanToggleDetails(grid)) return;
        if (PlainRow(source) is not { } row) return;
        Toggle(row);
        args.Handled = true;
    }

    private static void Toggle(DataGridRow row) => row.DetailsVisibility = row.DetailsVisibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;

    private static bool CanToggleDetails(DataGrid grid) =>
        (grid.HeadersVisibility & DataGridHeadersVisibility.Row) != 0;

    private static void Unloaded(object sender, RoutedEventArgs args)
    {
        var gesture = Gestures.GetOrCreateValue((DataGrid)sender);
        gesture.Pending?.Stop(); gesture.Pending = null; gesture.Row = null;
    }

    private static void RowLoading(object? sender, DataGridRowEventArgs args)
    {
        var row = args.Row;
        if (!Transitions.TryGetValue(row, out var transition)) return;
        if (Descendant<DataGridDetailsPresenter>(row) is not { } presenter)
        {
            transition.Version++;
            transition.PendingExpand = false;
            return;
        }
        ResetPresenter(presenter, transition, row.DetailsVisibility);
    }

    private static void DetailsVisibilityChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not DataGridDetailsPresenter presenter) return;
        var next = (Visibility)args.NewValue;
        var row = Ancestor<DataGridRow>(presenter);
        var grid = Ancestor<DataGrid>(row);
        if (row is null || grid is null || !GetIsEnabled(grid))
        {
            ResetPresenter(presenter, row is not null && Transitions.TryGetValue(row, out var existing) ? existing : null, next);
            return;
        }

        var transition = Transitions.GetOrCreateValue(row);
        // 保留 Visibility.Hidden 的布局占位语义（进出 Hidden 均直接切换，避免从 Hidden 闪现 Visible）；未加载行直接恢复自然态，避免挂载前锁定零高度。
        if (next == Visibility.Hidden || args.OldValue is Visibility.Hidden || !row.IsLoaded)
        {
            ResetPresenter(presenter, transition, next);
            return;
        }

        var version = ++transition.Version;
        var expanded = next == Visibility.Visible;
        var details = DetailsRoot(presenter);
        var compact = details is not null && IsCompactDetails(details);

        var isHeightAnimated = DependencyPropertyHelper.GetValueSource(presenter, FrameworkElement.HeightProperty).IsAnimated;
        var isOpacityAnimated = DependencyPropertyHelper.GetValueSource(presenter, UIElement.OpacityProperty).IsAnimated;
        var fromHeight = isHeightAnimated && double.IsFinite(presenter.Height)
            ? Math.Max(0, presenter.Height)
            : transition.PendingExpand ? transition.PendingFromHeight : expanded ? 0d : Math.Max(0, presenter.ActualHeight);
        var fromOpacity = isOpacityAnimated
            ? presenter.Opacity
            : transition.PendingExpand ? transition.PendingFromOpacity : expanded ? 0d : 1d;

        presenter.BeginAnimation(FrameworkElement.HeightProperty, null);
        presenter.BeginAnimation(UIElement.OpacityProperty, null);
        transition.PendingExpand = false;

        if (!ClientAreaAnimationEnabled())
        {
            presenter.Height = double.NaN;
            presenter.Opacity = 1;
            presenter.Visibility = next;
            if (expanded)
                row.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
                {
                    if (version == transition.Version && row.IsLoaded && row.DetailsVisibility == Visibility.Visible
                        && DetailsRoot(presenter) is { } loadedDetails)
                        PrepareTableDetails(loadedDetails, grid);
                }));
            return;
        }

        // 折叠路径直接由本属性控制 presenter.Visibility，不被原生 TemplateBinding 覆盖，零闪烁、零回弹。
        if (!expanded)
        {
            if (fromHeight <= 0.5)
            {
                presenter.Height = double.NaN;
                presenter.Opacity = 1;
                presenter.Visibility = Visibility.Collapsed;
                return;
            }
            presenter.Visibility = Visibility.Visible;
            StartTransition(row, presenter, transition, version, compact, fromHeight, 0d, fromOpacity, 0d,
                details is not null ? ResolveDuration(details, compact) : new Duration(TimeSpan.FromMilliseconds(150)));
            return;
        }

        // 展开路径：先锁定高度为 fromHeight（全新展开为 0），再将 presenter 置为 Visible，
        // 让模板内容在 0 高度裁剪容器内加载，首帧绝不出现 40 -> 60/196 -> 40 跳动。
        presenter.Height = fromHeight;
        presenter.Opacity = compact ? fromOpacity : (fromHeight <= 0.5 ? 0d : 1d);
        presenter.Visibility = Visibility.Visible;
        transition.PendingExpand = true;
        transition.PendingFromHeight = fromHeight;
        transition.PendingFromOpacity = fromOpacity;

        row.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (version != transition.Version) return;
            transition.PendingExpand = false;
            if (!row.IsLoaded || !GetIsEnabled(grid) || row.DetailsVisibility != Visibility.Visible)
            {
                ResetPresenter(presenter, transition, row.DetailsVisibility);
                return;
            }
            var loadedDetails = DetailsRoot(presenter);
            if (loadedDetails is null)
            {
                ResetPresenter(presenter, transition, Visibility.Visible);
                return;
            }
            var loadedCompact = IsCompactDetails(loadedDetails);
            if (!loadedCompact) presenter.Opacity = 1;
            PrepareTableDetails(loadedDetails, grid);
            var availableWidth = MeasureWidth(grid, row);
            loadedDetails.InvalidateMeasure();
            loadedDetails.Measure(new Size(availableWidth, double.PositiveInfinity));
            var targetHeight = Math.Max(0, loadedDetails.DesiredSize.Height);
            if (targetHeight <= 0.5 && (!loadedCompact || fromOpacity >= 0.99))
            {
                presenter.Height = double.NaN;
                presenter.Opacity = 1;
                presenter.Visibility = Visibility.Visible;
                return;
            }
            StartTransition(row, presenter, transition, version, loadedCompact, fromHeight, targetHeight, fromOpacity, 1d,
                ResolveDuration(loadedDetails, loadedCompact));
        }));
    }

    private static FrameworkElement? DetailsRoot(DataGridDetailsPresenter presenter)
    {
        if (VisualTreeHelper.GetChildrenCount(presenter) == 0) presenter.ApplyTemplate();
        return VisualTreeHelper.GetChildrenCount(presenter) > 0
            ? VisualTreeHelper.GetChild(presenter, 0) as FrameworkElement
            : null;
    }

    private static bool IsCompactDetails(FrameworkElement details) =>
        details is TableRowDetails { IsCompact: true } ||
        details is Panel panel && panel.Children.OfType<TableRowDetails>().Any(child => child.IsCompact);

    private static void PrepareTableDetails(FrameworkElement details, DataGrid grid)
    {
        if (details is TableRowDetails tableDetails)
            tableDetails.PrepareForMeasure(grid);
        else if (details is Panel panel)
            foreach (var child in panel.Children.OfType<TableRowDetails>())
                child.PrepareForMeasure(grid);
    }

    private static double MeasureWidth(DataGrid grid, DataGridRow row)
    {
        if (Descendant<DataGridCellsPresenter>(row) is { ActualWidth: > 0 } cells)
            return cells.ActualWidth;
        return Math.Max(0, grid.ActualWidth - grid.RowHeaderWidth - SystemParameters.VerticalScrollBarWidth);
    }

    private static Duration ResolveDuration(FrameworkElement details, bool compact) =>
        compact && details.TryFindResource("WifiDetailsTransitionDuration") is Duration wifiDuration
            ? wifiDuration
            : new Duration(TimeSpan.FromMilliseconds(150));

    // 同一过渡中渲染时钟偶尔会给出更早的进度。每次反向都重新创建缓动对象，
    // 从此刻的显示高度接续，避免一帧回退同时拉动后续行和透明度。
    internal sealed class DetailsEase : IEasingFunction
    {
        private double _last;

        public double Ease(double normalizedTime)
        {
            var t = _last = Math.Clamp(normalizedTime, _last, 1);
            return t < .5 ? 2 * t * t : 1 - 2 * (1 - t) * (1 - t);
        }
    }

    private static void StartTransition(
        DataGridRow row, DataGridDetailsPresenter presenter, Transition transition, int version,
        bool compact, double fromHeight, double targetHeight, double fromOpacity, double targetOpacity, Duration duration)
    {
        // 新时钟在首个渲染周期前尚未提供动画值。基值必须保留当前画面，
        // 否则同步布局会先跳到终点，下一帧又退回起点。完成时再撤下时钟。
        presenter.Height = fromHeight;
        var animation = new DoubleAnimation(fromHeight, targetHeight, duration)
        {
            EasingFunction = new DetailsEase()
        };
        animation.Completed += (_, _) =>
        {
            if (version != transition.Version) return;
            presenter.Visibility = row.DetailsVisibility;
            presenter.Height = double.NaN;
            presenter.BeginAnimation(FrameworkElement.HeightProperty, null);
            if (compact)
            {
                presenter.Opacity = 1;
                presenter.BeginAnimation(UIElement.OpacityProperty, null);
            }
        };
        presenter.BeginAnimation(FrameworkElement.HeightProperty, animation);
        if (compact)
        {
            presenter.Opacity = fromOpacity;
            presenter.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(fromOpacity, targetOpacity, duration)
            {
                EasingFunction = new DetailsEase()
            });
        }
    }
}
