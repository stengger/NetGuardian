using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Shapes;
using NetGuardian.Core.Connectivity;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Settings;

namespace NetGuardian.App.Presentation;

public sealed class NonEmptyContentVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => string.IsNullOrWhiteSpace(value?.ToString()) ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

internal static class HomeViewPresentation
{
    internal static void Initialize(Window window, AppSettings settings,
        Localizer localizer, Func<Action<AppSettings>, bool> trySave)
    {
        foreach (var name in new[] { "HomeViewStandardButton", "HomeViewMinimalButton", "MinimalStandardLink" })
        {
            var button = (Button)window.FindName(name);
            button.Click += (_, _) =>
            {
                trySave(draft => draft.HomeViewMode = button.Tag as string ?? "standard");
                Apply(window, settings.HomeViewMode, localizer);
            };
        }
        Apply(window, settings.HomeViewMode, localizer);
    }

    internal static void ApplyLanguage(Window window, Localizer localizer)
    {
        System.Windows.Automation.AutomationProperties.SetName((UIElement)window.FindName("WifiPageActions"), localizer.T("WifiActionsAccessible"));
        System.Windows.Automation.AutomationProperties.SetName((UIElement)window.FindName("DnsPageActions"), localizer.T("DnsActionsAccessible"));
        System.Windows.Automation.AutomationProperties.SetName((UIElement)window.FindName("NetworkPageActions"), localizer.T("NetworkActionsAccessible"));
        ((TextBlock)window.FindName("SidebarBrandSubtitle")).Text = localizer.T("BrandSubtitle");
        ((Button)window.FindName("HomeViewStandardButton")).Content = localizer.T("HomeViewStandard");
        ((Button)window.FindName("HomeViewMinimalButton")).Content = localizer.T("HomeViewMinimal");
        ((Button)window.FindName("HomeDiagnosticsButton")).Content = localizer.T("ProbeDetails");
        ((Button)window.FindName("MinimalStandardLink")).Content = localizer.T("HomeViewSwitchStandard");
        ((TextBlock)window.FindName("MinimalRingLabel")).Text = localizer.T("HomeViewProbes");
        ((Button)window.FindName("WifiMoreButton")).Content = localizer.T("WifiMore");
        ((Button)window.FindName("WifiBackupButton")).Content = localizer.T("AddSelected");
        ((Button)window.FindName("WifiScopeButton")).Content = localizer.T("WifiViewAll");
        ((TextBlock)window.FindName("WifiActionHintText")).Text = localizer.T("WifiActionHint");
        window.Resources["WifiModeHeaderLabel"] = localizer.T("WifiModeHeader");
        window.Resources["WifiModeConflictLabel"] = localizer.T("WifiModeAction");
        window.Resources["WifiModeConflictHint"] = localizer.T("WifiModeConflict");
        ((MenuItem)window.FindName("ForgetWifiMenuItem")).Header = localizer.T("ForgetWifi");
        ((MenuItem)window.FindName("ShowAllWifiProfilesMenuItem")).Header = localizer.T("ShowAllWifiProfiles");
        ((MenuItem)window.FindName("AutoScanWifiMenuItem")).Header = localizer.T("AutoScanWifiOnOpen");
    }

    internal static void Apply(Window window, string mode, Localizer localizer)
    {
        var minimal = mode == "minimal";
        ((UIElement)window.FindName("StatusStandardView")).Visibility = minimal ? Visibility.Collapsed : Visibility.Visible;
        ((UIElement)window.FindName("StatusMinimalView")).Visibility = minimal ? Visibility.Visible : Visibility.Collapsed;
        foreach (var (name, selected) in new[] { ("HomeViewStandardButton", !minimal), ("HomeViewMinimalButton", minimal) })
        {
            var button = (Button)window.FindName(name);
            AppThemePolicy.BindBrush(button, Control.BackgroundProperty, selected ? "RowSelectedBrush" : "ControlFillColorTransparentBrush");
            System.Windows.Automation.AutomationProperties.SetItemStatus(button,
                localizer.T("HomeView" + (selected ? "Selected" : "Available")));
        }
    }

    internal static string RingBrushKey(ProbeTimingSummary? timing, bool recovering, MeasurementFreshness freshness)
        => freshness == MeasurementFreshness.Expired || timing is not { Attempted: > 0 } ? "CardStrokeColorDefaultBrush"
        : timing.Succeeded == 0 ? "StatusDangerBrush"
        : recovering || freshness == MeasurementFreshness.Skipped || timing.Succeeded < timing.Attempted ? "StatusWarningBrush" : "StatusHealthyBrush";

    internal static void RenderRing(Window window, string kind, ProbeTimingSummary? timing, bool recovering,
        MeasurementFreshness freshness = MeasurementFreshness.Current)
        => AppThemePolicy.BindBrush((Path)window.FindName("Minimal" + kind + "Arc"), Shape.StrokeProperty,
            RingBrushKey(timing, recovering, freshness));
}
