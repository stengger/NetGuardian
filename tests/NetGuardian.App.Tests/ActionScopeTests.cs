using System.Windows;
using System.Windows.Controls;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Notifications;
using NetGuardian.App.Views;
using Wpf.Ui.Appearance;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class ActionScopeTests
{
    [Theory]
    [InlineData(ApplicationTheme.Dark, "zh-CN", true)]
    [InlineData(ApplicationTheme.Light, "zh-CN", false)]
    [InlineData(ApplicationTheme.Dark, "en-US", false)]
    [InlineData(ApplicationTheme.Light, "en-US", true)]
    public void AlertResultBelongsOnlyToTestedChannelAndAddress(ApplicationTheme theme, string language, bool late)
    {
        DesktopFixture.Run(owner =>
        {
            var text = new Localizer();
            text.SetLanguage(language);
            var response = new TaskCompletionSource<(bool, string?)>();
            var calls = new List<string>();
            var service = new AlertNotificationService(System.IO.Path.Combine(System.IO.Path.GetTempPath(), Guid.NewGuid().ToString("N")),
                transport: (url, payload, _, _) => { calls.Add(url); return response.Task; });
            var dialog = new NotificationSettingsDialog(new NotificationSettings
            {
                Channel = NotificationChannelType.WeCom, Enabled = true, WebhookSecretUnreadable = true,
                PreservedProtectedWebhookUrl = "synthetic"
            }, text, service, "Demo")
            { Owner = owner, Left = -20000, WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false };
            foreach (var d in owner.Resources.MergedDictionaries) dialog.Resources.MergedDictionaries.Add(d);
            try
            {
                TestDesktopWindow.Show(dialog);
                dialog.MaxHeight = 560;
                UiTransitionWait.Settle(dialog);
                DesktopFixture.Save(dialog, $"unreadable-{theme}-{language}.png");
                dialog.WebhookUrlTextBox.Text = "https://a.invalid/alpha";
                dialog.TestSendButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (late) dialog.ChannelComboBox.SelectedIndex = 2;
                response.SetResult((true, null));
                UiTransitionWait.Settle(dialog);
                if (!late)
                {
                    Assert.Contains(text.T("TestNotificationSucceeded"), dialog.TestResultText.Text);
                    dialog.WebhookUrlTextBox.Text = "https://a.invalid/beta";
                }
                UiTransitionWait.Settle(dialog);
                DesktopFixture.Save(dialog, $"changed-{theme}-{language}.png");
                Assert.Equal("https://a.invalid/alpha", Assert.Single(calls));
                Assert.DoesNotContain(text.T("TestNotificationSucceeded"), dialog.TestResultText.Text);
                Assert.Contains(DesktopFixture.Descendants(dialog).OfType<TextBlock>(),
                    block => block.IsVisible && block.Text.Contains(text.T("NotificationSecretUnreadableWarning")));
                Assert.True(dialog.TestSendButton.IsEnabled);
            }
            finally { dialog.Close(); }
        }, theme);
    }
}
