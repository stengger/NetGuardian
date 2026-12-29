using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace NetGuardian.App.Presentation;

public sealed class DiagnosticTabPaddingConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        // 表头实际宽度已经扣除了当前页的操作栏。为七项中英文标题及边框保留空间。
        const double labels = 350;
        var side = value is double width ? Math.Clamp(Math.Floor((width - labels) / 14), 5, 12) : 12;
        return new Thickness(side, 6, side, 6);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
