using System.Windows;
using System.Windows.Controls;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Models;
using NetGuardian.Core.Settings;
using NetGuardian.Core.Wifi;
using Wpf.Ui.Appearance;
using Xunit;

namespace NetGuardian.App.Tests;

[Collection("WPF 桌面")]
public sealed class WifiTransactionFeedbackTests
{
    private static readonly WifiDirectConnectRequest Backup = WifiDirectConnectRequest.ForValidation(
        "Backup-Lab-5G", "WPA2-PSK", true, null, null);

    private static WifiDirectConnectResult Saved(bool? targetOk, bool? previousOk, bool? enabled = true)
    {
        ConnectivityReport? Report(string ssid, bool? ok) => ok is null ? null :
            new() { CurrentSsid = ssid, State = ok.Value ? NetworkState.Healthy : NetworkState.InternetIssue };
        var settings = new AppSettings();
        if (enabled.HasValue) settings.Profiles.Add(new WifiProfile
        {
            Ssid = Backup.Ssid, Enabled = enabled.Value, AutoConnect = true, CredentialSaved = true
        });
        return new(true, Report: Report("Office", previousOk), SavedSettingsSnapshot: settings,
            TouchedWindowsProfile: true, RestoredPreviousNetwork: true, TargetReport: Report(Backup.Ssid, targetOk),
            PreviousSsid: "Office");
    }

    [Theory]
    [InlineData(true, true, false, "WifiTargetOk", "WifiPreviousOk")]
    [InlineData(false, true, true, "WifiTargetIssue", "WifiPreviousOk")]
    [InlineData(true, false, true, "WifiTargetOk", "WifiPreviousIssue")]
    [InlineData(null, null, true, "WifiTargetUnknown", "WifiPreviousUnknown")]
    public void 两侧检测与保存和监控启动分开反馈(bool? target, bool? previous, bool warning, string a, string b)
    {
        var labels = new Localizer();
        var feedback = WifiTransactionFeedback.Create(Backup, Saved(target, previous), labels);
        Assert.Equal(warning, feedback.Warning);
        Assert.Contains(labels.T(a), feedback.Message);
        Assert.Contains(labels.T(b), feedback.Message);
        Assert.Contains(labels.T("WifiRecoveryOn"), feedback.Message);
        Assert.Equal(feedback, feedback.WithGuidance(true, true, labels));
        var guidance = feedback.WithGuidance(false, false, labels);
        Assert.Contains(labels.T("WifiStartGuide"), guidance.Message);
        Assert.Contains(labels.T("WifiSwitchGuide"), guidance.Message);
    }

    [Fact]
    public void 未参与本地失败回切失败和取消都不会宣称已启用或成功()
    {
        var labels = new Localizer();
        foreach (bool? enabled in new bool?[] { false, null })
        {
            var feedback = WifiTransactionFeedback.Create(Backup, Saved(true, true, enabled), labels);
            Assert.Contains(labels.T(enabled is null ? "WifiRecoveryExcluded" : "WifiRecoveryOff"), feedback.Message);
            Assert.Equal(feedback, feedback.WithGuidance(false, false, labels));
        }
        var failed = Saved(true, true) with { SavedSettingsSnapshot = null,
            FailureKind = WifiDirectConnectFailureKind.LocalSettingsSaveFailed, RestoredPreviousNetwork = false, Report = null };
        var partial = WifiTransactionFeedback.Create(Backup, failed, labels);
        Assert.True(partial.Warning);
        Assert.Contains("Windows", partial.Message);
        Assert.Contains("Office", partial.Message);
        Assert.DoesNotContain(labels.T("WifiRecoveryOn"), partial.Message);
        var cancelled = WifiTransactionFeedback.Create(Backup, new(false, WifiDirectConnectFailureKind.CancelledByUser,
            CleanupWarnings: ["cleanup"]), labels);
        Assert.True(cancelled.Cancelled && cancelled.Warning);
        Assert.Contains(labels.T("WifiWarnings"), cancelled.Message);
    }

    [Theory]
    [InlineData(ApplicationTheme.Light, "zh-CN", "Office")]
    [InlineData(ApplicationTheme.Dark, "en-US", "Office")]
    [InlineData(ApplicationTheme.Light, "en-US", null)]
    [InlineData(ApplicationTheme.Dark, "zh-CN", null)]
    public void 验证确认框使用当前语言标明替换且默认取消(ApplicationTheme theme, string language, string? original)
    {
        DesktopFixture.Run(owner =>
        {
            var labels = new Localizer();
            labels.SetLanguage(language);
            var dialog = WifiWorkspacePresentation.CreateConfirmation(owner, labels, "Office", Backup.Ssid, original);
            dialog.WindowStartupLocation = WindowStartupLocation.Manual;
            dialog.Left = -20000;
            foreach (var resource in owner.Resources.MergedDictionaries) dialog.Resources.MergedDictionaries.Add(resource);
            try
            {
                TestDesktopWindow.Show(dialog);
                UiTransitionWait.Settle(dialog);
                var buttons = DesktopFixture.Descendants(dialog).OfType<Button>().ToArray();
                var cancel = Assert.Single(buttons, b => b.IsDefault);
                Assert.True(cancel.IsCancel && (cancel.IsFocused || cancel.IsKeyboardFocused));
                Assert.Equal(labels.T("Cancel"), cancel.Content);
                var primary = labels.T(original is null ? "WifiVerifySave" : "WifiConfirmReplace");
                Assert.Contains(buttons, b => Equals(b.Content, primary));
                if (original is not null)
                    Assert.Contains(DesktopFixture.Descendants(dialog).OfType<TextBlock>(),
                        t => t.Text.Contains(string.Format(labels.T("WifiRenameConfirm"), original, Backup.Ssid)));
                DesktopFixture.Save(dialog, $"wifi-confirm-{theme}-{language}.png");
            }
            finally { dialog.Close(); }
        }, theme);
    }

    [Theory]
    [InlineData(ApplicationTheme.Light, "zh-CN", 1180, 758)]
    [InlineData(ApplicationTheme.Dark, "zh-CN", 960, 500)]
    [InlineData(ApplicationTheme.Light, "en-US", 960, 500)]
    [InlineData(ApplicationTheme.Dark, "en-US", 1180, 758)]
    public void 验证操作和回切反馈在小窗口和双栏中可见(ApplicationTheme theme, string language, int width, int height)
    {
        DesktopFixture.Run(window =>
        {
            window.MinWidth = 960;
            window.MinHeight = 500;
            var labels = new Localizer();
            labels.SetLanguage(language);
            UiAuditCaptureTests.PopulateLabels(window, labels);
            WifiWorkspaceLayoutTests.Populate(window);
            DesktopFixture.Layout(window, width, height);
            void Check(string phase, string message, string action)
            {
                WifiWorkspacePresentation.ShowOperation(window, message, action, phase == "result" ? "StatusWarningBrush" : "StatusInfoBrush");
                UiTransitionWait.Settle(window);
                foreach (var name in new[] { "WifiOperationText", "WifiOperationButton", "WifiBackupButton", "WifiScopeButton" })
                {
                    var item = (FrameworkElement)window.FindName(name);
                    var bounds = item.TransformToAncestor(window).TransformBounds(new Rect(item.RenderSize));
                    Assert.True(item.IsVisible && bounds.Width > 0 && bounds.Right <= width && bounds.Bottom <= height);
                }
                Assert.Equal(action, ((Button)window.FindName("WifiOperationButton")).Content);
                DesktopFixture.Save(window, $"wifi-{phase}-{theme}-{language}.png");
            }
            Check("validating", string.Format(labels.T("WifiCredentialValidating"), "Office-5G-012345678901234567890"), labels.T("WifiCancelVerify"));
            WifiWorkspacePresentation.ShowOperation(window, labels.T("WifiSaving"), null, "StatusInfoBrush");
            Assert.Equal(Visibility.Collapsed, ((Button)window.FindName("WifiOperationButton")).Visibility);
            var feedback = WifiTransactionFeedback.Create(Backup, Saved(false, true), labels).WithGuidance(false, true, labels);
            Check("result", feedback.Message, labels.T("Close"));
        }, theme);
    }
}
