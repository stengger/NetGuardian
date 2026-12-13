using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace NetGuardian.App.Presentation;

// 仅在主区域明确折叠时显示互斥内容，避免模板切换期间两套内容同时出现。
public sealed class InverseVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is false or Visibility.Collapsed ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
