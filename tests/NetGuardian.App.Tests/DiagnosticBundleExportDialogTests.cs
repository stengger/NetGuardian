using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Logging;
using Wpf.Ui.Appearance;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class DiagnosticBundleExportDialogTests
{
    [Theory]
    [InlineData("zh-CN", ApplicationTheme.Light, true)]
    [InlineData("en-US", ApplicationTheme.Dark, true)]
    [InlineData("zh-CN", ApplicationTheme.HighContrast, false)]
    [InlineData("en-US", ApplicationTheme.HighContrast, true)]
    public void 默认保护隐私且详细模式显示风险并按确认结果返回(string language, ApplicationTheme theme, bool confirm)
    {
        DesktopFixture.Run(owner =>
        {
            var localizer = new Localizer();
            localizer.SetLanguage(language);
            var dialog = new DiagnosticBundleExportDialog(localizer)
            {
                Owner = owner, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000
            };
            var resources = dialog.Resources.MergedDictionaries;
            foreach (var dictionary in owner.Resources.MergedDictionaries) resources.Add(dictionary);
            resources[0] = theme == ApplicationTheme.HighContrast
                ? new ResourceDictionary { Source = new Uri("pack://application:,,,/Wpf.Ui;component/Resources/Theme/HCBlack.xaml") }
                : new Wpf.Ui.Markup.ThemesDictionary { Theme = theme };
            resources.Add(AppThemePolicy.CreatePalette(theme));

            Exception? failure = null;
            dialog.Dispatcher.BeginInvoke(() =>
            {
                try
                {
                    dialog.UpdateLayout();
                    var choices = DesktopFixture.Descendants(dialog).OfType<RadioButton>().ToArray();
                    Assert.Equal(2, choices.Length);
                    Assert.All(choices, button => Assert.Same(dialog.FindResource("TextFillColorPrimaryBrush"), button.Foreground));
                    Assert.True(choices[0].IsChecked);
                    Assert.Contains(language == "zh-CN" ? "推荐" : "recommended", choices[0].Content.ToString());
                    Assert.Equal(DiagnosticExportMode.Privacy, dialog.SelectedMode);
                    var warning = DesktopFixture.Descendants(dialog).OfType<TextBlock>().Single(t => t.Name == "DetailedWarning");
                    Assert.False(warning.IsVisible);
                    DesktopFixture.Save(dialog, $"privacy-{language}-{theme}.png");
                    choices[1].IsChecked = true;
                    dialog.UpdateLayout();
                    Assert.False(choices[0].IsChecked);
                    Assert.True(warning.IsVisible);
                    Assert.True(warning.ActualWidth > 0 && warning.ActualHeight > 0);
                    Assert.Contains(language == "zh-CN" ? "设备实例" : "device instance", warning.Text);
                    Assert.Contains("MAC", warning.Text);
                    Assert.Same(dialog.FindResource("StatusWarningBrush"), warning.Foreground);
                    Assert.Same(dialog.FindResource("SurfaceCardBrush"), dialog.Background);
                    DesktopFixture.Save(dialog, $"detailed-{language}-{theme}.png");
                    choices[0].IsChecked = true;
                    Assert.False(warning.IsVisible);
                    choices[1].IsChecked = true;
                    var action = DesktopFixture.Descendants(dialog).OfType<Button>().Single(b => confirm ? b.IsDefault : b.IsCancel);
                    action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                catch (Exception ex) { failure = ex; dialog.Close(); }
            }, DispatcherPriority.ContextIdle);

            var result = TestDesktopWindow.ShowDialog(dialog);
            if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
            Assert.Equal(confirm, result);
            if (confirm) Assert.Equal(DiagnosticExportMode.Detailed, dialog.SelectedMode);
        });
    }
}
