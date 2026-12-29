using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace NetGuardian.App.Presentation;

public sealed class DiagnosticTabPanel : TabPanel
{
    protected override Size MeasureOverride(Size constraint)
    {
        // 从其他页面首次切入时标签可能尚未挂到可视树。直接使用扣除操作栏后的测量宽度。
        const double labels = 350;
        var side = Math.Clamp(Math.Floor((constraint.Width - labels) / 14), 5, 12);
        var padding = new Thickness(side, 6, side, 6);
        foreach (UIElement child in InternalChildren)
            if (child is TabItem item && item.Padding != padding)
                item.SetCurrentValue(Control.PaddingProperty, padding);
        return base.MeasureOverride(constraint);
    }
}
