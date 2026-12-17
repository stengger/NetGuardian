using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace NetGuardian.App.Presentation;

// 仅改变列的可见性；完整原值仍可从行详情和原生复制命令读取。
public static class ResultTablePresentation
{
    public static readonly DependencyProperty CompactColumnsProperty = DependencyProperty.RegisterAttached(
        "CompactColumns", typeof(string), typeof(ResultTablePresentation), new PropertyMetadata("", Changed));

    public static readonly DependencyProperty AutoHideRowHeaderProperty = DependencyProperty.RegisterAttached(
        "AutoHideRowHeader", typeof(bool), typeof(ResultTablePresentation), new PropertyMetadata(false, Changed));

    public static string GetCompactColumns(DependencyObject target) => (string)target.GetValue(CompactColumnsProperty);
    public static void SetCompactColumns(DependencyObject target, string value) => target.SetValue(CompactColumnsProperty, value);
    public static bool GetAutoHideRowHeader(DependencyObject target) => (bool)target.GetValue(AutoHideRowHeaderProperty);
    public static void SetAutoHideRowHeader(DependencyObject target, bool value) => target.SetValue(AutoHideRowHeaderProperty, value);

    private static void Changed(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not DataGrid grid) return;
        grid.SizeChanged -= Resize;
        grid.SizeChanged += Resize;
        grid.Loaded -= Loaded;
        grid.Loaded += Loaded;
    }

    private static void Loaded(object sender, RoutedEventArgs args) => Resize(sender, null!);

    internal static double RequiredWidth(DataGrid grid) => (GetAutoHideRowHeader(grid) ? 36d : grid.RowHeaderWidth) + SystemParameters.VerticalScrollBarWidth + 4
        + grid.Columns.Sum(column => column.Width.IsAbsolute ? Math.Max(column.Width.Value, column.MinWidth) : Math.Max(120, column.MinWidth));

    private static void Resize(object sender, SizeChangedEventArgs args)
    {
        var grid = (DataGrid)sender;
        var compact = grid.ActualWidth > 0 && grid.ActualWidth < RequiredWidth(grid);
        var anyCollapsed = false;
        foreach (var index in GetCompactColumns(grid).Split(',', StringSplitOptions.RemoveEmptyEntries))
            if (int.TryParse(index, out var column) && column >= 0 && column < grid.Columns.Count)
            {
                grid.Columns[column].Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
                if (compact) anyCollapsed = true;
            }

        if (GetAutoHideRowHeader(grid))
        {
            // 仅在窄窗口实际折叠了列时显示左侧 > 展开行头，宽窗口下隐藏行头与 36px 占位。
            grid.HeadersVisibility = anyCollapsed ? DataGridHeadersVisibility.All : DataGridHeadersVisibility.Column;
            grid.RowHeaderWidth = anyCollapsed ? 36d : 0d;
        }
    }

}

public sealed class RowDetailsToggleConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is Visibility.Visible;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => value is true ? Visibility.Visible : Visibility.Collapsed;
}

// 原文与列表是并列区域；原文上限随实际可用高度变化。
public sealed class ViewportFractionConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is double height && double.TryParse(parameter?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var fraction)
            ? Math.Max(0, height * fraction) : double.PositiveInfinity;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

// 先为正文保留可用空间，再限制底部提示；详情始终可在提示区内滚动到达。
public sealed class FeedbackViewportConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 2 || values[0] is not double height || values[1] is not FrameworkElement root)
            return double.PositiveInfinity;
        var reserve = (double)root.FindResource("FeedbackBodyReserve");
        var minimum = (double)root.FindResource("FeedbackViewportMinimum");
        var fraction = (double)root.FindResource("FeedbackViewportFraction");
        return Math.Min(height * fraction, Math.Max(minimum, height - reserve));
    }
    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
