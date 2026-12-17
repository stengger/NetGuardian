using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;

namespace NetGuardian.App.Presentation;

// 直接复用表格列的绑定；详情只负责展示，不向业务模型增加字段。
public sealed class TableRowDetails : Grid
{
    // 仅由 Wi-Fi 显式启用；其他页面保留原来的多行详情策略。
    public static readonly DependencyProperty IsCompactProperty = DependencyProperty.Register(
        nameof(IsCompact), typeof(bool), typeof(TableRowDetails), new PropertyMetadata(false));
    public bool IsCompact { get => (bool)GetValue(IsCompactProperty); set => SetValue(IsCompactProperty, value); }
    private DataGrid? owner;
    private readonly List<(DataGridColumn Column, TextBlock Label, TextBox Value)> fields = new();
    private bool arranging;
    private bool rebuildPending;
    private object? builtContext;
    private DispatcherOperation? pendingArrange;
    private static readonly DependencyPropertyDescriptor ColumnWidth = DependencyPropertyDescriptor.FromProperty(
        DataGridColumn.ActualWidthProperty, typeof(DataGridColumn));
    private static readonly DependencyPropertyDescriptor ColumnVisibility = DependencyPropertyDescriptor.FromProperty(
        DataGridColumn.VisibilityProperty, typeof(DataGridColumn));

    public TableRowDetails()
    {
        SetResourceReference(MarginProperty, "SpacingDetailsOuter");
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Loaded += (_, _) =>
        {
            var grid = ResultTableInteraction.Ancestor<DataGrid>(this);
            if (grid is null) return;
            AttachOwner(grid);
            if (!ReferenceEquals(builtContext, DataContext) || fields.Count == 0)
                rebuildPending = true;
            Resize(this, null!);
        };
        Unloaded += (_, _) =>
        {
            DetachOwner();
            pendingArrange?.Abort();
            pendingArrange = null;
            rebuildPending = true;
        };
        DataContextChanged += (_, _) =>
        {
            if (ReferenceEquals(builtContext, DataContext) && fields.Count > 0) return;
            rebuildPending = true;
            QueueArrange(this, EventArgs.Empty);
        };
    }

    internal void PrepareForMeasure(DataGrid grid)
    {
        pendingArrange?.Abort();
        pendingArrange = null;
        if (IsLoaded) AttachOwner(grid);
        else if (IsCompact) SetResourceReference(MarginProperty, "WifiDetailsMargin");
        UpdateWidth(grid);
        if (rebuildPending || fields.Count == 0 || !ReferenceEquals(builtContext, DataContext))
        {
            rebuildPending = false;
            Build(grid);
        }
        else ArrangeFields(grid);
    }

    private void AttachOwner(DataGrid grid)
    {
        if (IsCompact) SetResourceReference(MarginProperty, "WifiDetailsMargin");
        if (ReferenceEquals(owner, grid)) return;
        DetachOwner();
        owner = grid;
        owner.SizeChanged += Resize;
        foreach (var column in owner.Columns)
        {
            ColumnWidth.AddValueChanged(column, QueueArrange);
            ColumnVisibility.AddValueChanged(column, QueueArrange);
        }
    }

    private void DetachOwner()
    {
        if (owner is null) return;
        owner.SizeChanged -= Resize;
        foreach (var column in owner.Columns)
        {
            ColumnWidth.RemoveValueChanged(column, QueueArrange);
            ColumnVisibility.RemoveValueChanged(column, QueueArrange);
        }
        owner = null;
    }

    private void UpdateWidth(DataGrid? target = null)
    {
        var grid = target ?? owner;
        if (grid is null) return;
        // 为行头、边框和可能出现的纵向滚动条预留空间，长文本不参与列宽扩张。
        Width = Math.Max(0, grid.ActualWidth - grid.RowHeaderWidth - SystemParameters.VerticalScrollBarWidth - Margin.Left - Margin.Right
            - (double)FindResource("DetailMeasureReserve"));
    }

    private void Resize(object sender, SizeChangedEventArgs args)
    {
        if (owner is null) return;
        UpdateWidth();
        QueueArrange(this, EventArgs.Empty);
    }

    private void QueueArrange(object? sender, EventArgs args)
    {
        if (!IsLoaded || owner is null || pendingArrange?.Status == DispatcherOperationStatus.Pending) return;
        // 绑定更新可能发生在 WPF 正遍历逻辑树时；此时不能修改子元素或行定义。
        pendingArrange = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            pendingArrange = null;
            if (!IsLoaded || owner is null) return;
            if (rebuildPending)
            {
                rebuildPending = false;
                Build();
            }
            else ArrangeFields();
        }));
    }

    private void Build(DataGrid? target = null)
    {
        var grid = target ?? owner;
        Children.Clear();
        fields.Clear();
        RowDefinitions.Clear();
        builtContext = DataContext;
        if (grid is null || DataContext is null) return;
        foreach (var column in grid.Columns.OrderBy(column => column.DisplayIndex))
        {
            var original = (column is DataGridBoundColumn bound ? bound.Binding : column.ClipboardContentBinding) as Binding;
            if (string.IsNullOrWhiteSpace(original?.Path?.Path)) continue;
            if (IsCompact && (original.Path.Path == "DragHandle" || string.IsNullOrWhiteSpace(column.Header?.ToString()))) continue;
            var label = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Top };
            label.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
            var value = new TextBox
            {
                IsReadOnly = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new Thickness(0),
                Background = Brushes.Transparent, Padding = new Thickness(0),
                MinHeight = 0, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalContentAlignment = VerticalAlignment.Top
            };
            value.SetResourceReference(Control.ForegroundProperty, "TextFillColorPrimaryBrush");
            if (IsCompact)
            {
                label.VerticalAlignment = VerticalAlignment.Center;
                value.TextWrapping = TextWrapping.NoWrap;
                value.VerticalContentAlignment = VerticalAlignment.Center;
                value.SetResourceReference(StyleProperty, "WifiDetailValueStyle");
                value.SetBinding(ToolTipProperty, new Binding(nameof(TextBox.Text)) { Source = value });
            }
            // 先加入视觉树以继承 DataContext、字体和主题样式，再立即同步目标值，避免首次展开因空文本导致字段数量二次跳变。
            fields.Add((column, label, value));
            Children.Add(label); Children.Add(value);
            label.SetBinding(TextBlock.TextProperty, new Binding(nameof(column.Header)) { Source = column });
            value.SetBinding(TextBox.TextProperty, new Binding(original.Path.Path)
            {
                Mode = BindingMode.OneWay, Converter = original.Converter, ConverterParameter = original.ConverterParameter,
                ConverterCulture = original.ConverterCulture, StringFormat = original.StringFormat,
                TargetNullValue = original.TargetNullValue, FallbackValue = original.FallbackValue
            });
            value.SetBinding(AutomationProperties.NameProperty, new Binding(nameof(column.Header)) { Source = column });
            BindingOperations.GetBindingExpression(label, TextBlock.TextProperty)?.UpdateTarget();
            BindingOperations.GetBindingExpression(value, TextBox.TextProperty)?.UpdateTarget();
            value.TextChanged += QueueArrange;
        }
        ArrangeFields(grid);
    }

    private void ArrangeFields(DataGrid? target = null)
    {
        var grid = target ?? owner;
        if (arranging || grid is null || fields.Count == 0 || !double.IsFinite(Width)) return;
        arranging = true;
        try
        {
            var compact = !IsCompact && Width < (double)FindResource("DetailStackBreakpoint");
            var labelLimit = Math.Min(Width, (double)FindResource("DetailLabelMaxWidth"));
            ColumnDefinitions[0].Width = compact ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
            ColumnDefinitions[0].MaxWidth = compact ? double.PositiveInfinity : labelLimit;
            ColumnDefinitions[1].Width = compact ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            var row = ResultTableInteraction.Ancestor<DataGridRow>(this);
            var overflow = fields.Select(field => IsOverflow(field.Column, field.Value, row, IsCompact)).ToArray();
            var hasOverflow = overflow.Any(value => value);
            RowDefinitions.Clear();
            for (var index = 0; index < fields.Count; index++)
            {
                var field = fields[index];
                // 保留行标识、主行隐藏列和溢出字段；全部短值时仍提供完整的可复制视图。
                var visible = IsCompact ? overflow[index] : !hasOverflow || index == 0 || overflow[index];
                field.Label.Visibility = field.Value.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
                if (!visible) continue;
                field.Label.MaxWidth = compact ? Width : labelLimit;
                field.Label.SetResourceReference(MarginProperty, IsCompact ? "WifiDetailLabelMargin" : compact ? "SpacingDetailStackLabel" : "SpacingDetailLabel");
                field.Value.SetResourceReference(MarginProperty, IsCompact ? "WifiDetailValueMargin" : compact ? "SpacingDetailStackValue" : "SpacingDetailValue");
                var labelRow = RowDefinitions.Count;
                RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                if (compact) RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                SetRow(field.Label, labelRow);
                SetRow(field.Value, compact ? labelRow + 1 : labelRow);
                SetColumn(field.Value, compact ? 0 : 1);
            }
            if (IsCompact) SetResourceReference(MarginProperty, RowDefinitions.Count == 0 ? "SpacingNone" : "WifiDetailsMargin");
        }
        finally { arranging = false; }
    }

    private static bool IsOverflow(DataGridColumn column, TextBox value, DataGridRow? row, bool precise)
    {
        if (column.Visibility != Visibility.Visible) return !string.IsNullOrEmpty(value.Text);
        if (value.Text.Contains('\n') || value.Text.Contains('\r')) return true;
        if (row is null || string.IsNullOrEmpty(value.Text)) return false;
        var content = column.GetCellContent(row);
        // Wi-Fi 名称模板含连接徽标，必须测量绑定到同一字段的文字区域。
        var boundText = precise && content is not null ? Texts(content).FirstOrDefault(t =>
            BindingOperations.GetBinding(t, TextBlock.TextProperty)?.Path?.Path ==
            BindingOperations.GetBinding(value, TextBox.TextProperty)?.Path?.Path) : null;
        // 徽标模板的第一个 TextBlock 可能只是状态圆点，不能拿它的宽度衡量整列文字。
        var available = boundText?.ActualWidth ?? (content is TextBlock text ? text.ActualWidth
            : column.ActualWidth - (content?.Margin.Left ?? 0) - (content?.Margin.Right ?? 0));
        if (available <= 0) return false;
        var formatted = new FormattedText(value.Text, value.Language.GetEquivalentCulture(), value.FlowDirection,
            new Typeface(value.FontFamily, value.FontStyle, value.FontWeight, value.FontStretch), value.FontSize,
            value.Foreground, VisualTreeHelper.GetDpi(value).PixelsPerDip);
        // 文本布局按设备像素取整，忽略不足一个物理像素的测量差。
        return formatted.WidthIncludingTrailingWhitespace > available + 1 / VisualTreeHelper.GetDpi(value).DpiScaleX;
    }

    private static IEnumerable<TextBlock> Texts(DependencyObject root)
    {
        if (root is TextBlock text) yield return text;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Texts(VisualTreeHelper.GetChild(root, i))) yield return child;
    }

}
