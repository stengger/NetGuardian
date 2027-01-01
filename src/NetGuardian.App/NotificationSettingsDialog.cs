using System;
using System.Windows;
using System.Threading;
using System.Windows.Automation;
using System.Linq;
using System.Windows.Controls;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Notifications;
using Wpf.Ui.Controls;
using Button = Wpf.Ui.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using ComboBox = System.Windows.Controls.ComboBox;
using ComboBoxItem = System.Windows.Controls.ComboBoxItem;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = Wpf.Ui.Controls.TextBox;

namespace NetGuardian.App;

/// <summary>远程告警渠道、触发事件与 Webhook 测试配置弹窗。</summary>
public sealed class NotificationSettingsDialog : FluentDialogWindow
{
    private readonly Localizer _localizer;
    private readonly AlertNotificationService _notificationService;
    private readonly string? _currentSsid;

    private readonly NotificationSettings _initial;
    private readonly Button _clear;
    internal TextBlock CredentialWarning { get; }
    private int _revision;
    private bool _closed;
    private CancellationTokenSource? _send;

    public CheckBox EnableCheckBox { get; }
    public ComboBox ChannelComboBox { get; }
    public TextBox WebhookUrlTextBox { get; }
    public CheckBox NotifyOfflineCheckBox { get; }
    public CheckBox NotifyRecoveredCheckBox { get; }
    public CheckBox NotifyFailedCheckBox { get; }
    public CheckBox NotifyHighRiskCheckBox { get; }
    public Button TestSendButton { get; }
    public TextBlock TestResultText { get; }
    public Button SaveButton { get; }
    public Button CancelButton { get; }

    public NotificationSettings ResultSettings { get; private set; }

    public NotificationSettingsDialog(
        NotificationSettings initial,
        Localizer localizer,
        AlertNotificationService notificationService,
        string? currentSsid = null)
    {
        _localizer = localizer;
        _notificationService = notificationService;
        _currentSsid = currentSsid;

        _initial = initial;
        Closed += (_, _) => { _closed = true; _send?.Cancel(); };
        var copy = Clone(initial);
        copy.Normalize();
        ResultSettings = copy;

        Title = _localizer.T("NotificationDialogTitle");
        Width = 540;

        var panel = new StackPanel { Margin = new Thickness(0, 0, 10, 4) };

        EnableCheckBox = new CheckBox
        {
            Content = _localizer.T("NotificationEnableCheck"),
            IsChecked = copy.Enabled,
            Margin = new Thickness(0, 0, 0, 10)
        };
        CredentialWarning = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8),
            Text = localizer.T("NotificationSecretUnreadableWarning"),
            Visibility = initial.WebhookSecretUnreadable ? Visibility.Visible : Visibility.Collapsed };
        CredentialWarning.SetResourceReference(ForegroundProperty, "StatusWarningBrush");
        panel.Children.Add(CredentialWarning);

        panel.Children.Add(new TextBlock
        {
            Text = _localizer.T("NotificationChannelLabel"),
            Margin = new Thickness(0, 0, 0, 4)
        });
        ChannelComboBox = new ComboBox { Margin = new Thickness(0, 0, 0, 10) };
        ChannelComboBox.Items.Add(new ComboBoxItem { Tag = NotificationChannelType.GenericWebhook, Content = _localizer.T("ChannelGenericWebhook") });
        ChannelComboBox.Items.Add(new ComboBoxItem { Tag = NotificationChannelType.WeCom, Content = _localizer.T("ChannelWeCom") });
        ChannelComboBox.Items.Add(new ComboBoxItem { Tag = NotificationChannelType.Feishu, Content = _localizer.T("ChannelFeishu") });
        ChannelComboBox.Items.Add(new ComboBoxItem { Tag = NotificationChannelType.DingTalk, Content = _localizer.T("ChannelDingTalk") });
        SelectChannel(copy.Channel);
        AutomationProperties.SetName(ChannelComboBox, localizer.T("NotificationChannelLabel"));
        panel.Children.Add(ChannelComboBox);

        panel.Children.Add(new TextBlock
        {
            Text = _localizer.T("WebhookUrlLabel"),
            Margin = new Thickness(0, 0, 0, 4)
        });
        WebhookUrlTextBox = new TextBox
        {
            Text = copy.WebhookUrl,
            PlaceholderText = "https://...",
            Margin = new Thickness(0, 0, 0, 10)
        };
        AutomationProperties.SetName(WebhookUrlTextBox, localizer.T("WebhookUrlLabel"));
        panel.Children.Add(WebhookUrlTextBox);

        TestResultText = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) };
        AutomationProperties.SetLiveSetting(TestResultText, AutomationLiveSetting.Polite);
        panel.Children.Add(TestResultText);
        var disclosure = new TextBlock { Text = localizer.T("AlertTestScope"), FontSize = 12,
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
        disclosure.SetResourceReference(ForegroundProperty, "TextFillColorSecondaryBrush");
        panel.Children.Add(disclosure);
        panel.Children.Add(EnableCheckBox);
        var events = new StackPanel();
        NotifyOfflineCheckBox = new CheckBox { Content = _localizer.T("NotifyOnOfflineCheck"), IsChecked = copy.NotifyOnOffline, Margin = new Thickness(0, 0, 10, 4) };
        NotifyRecoveredCheckBox = new CheckBox { Content = _localizer.T("NotifyOnRecoveredCheck"), IsChecked = copy.NotifyOnRecovered, Margin = new Thickness(0, 0, 10, 4) };
        NotifyFailedCheckBox = new CheckBox { Content = _localizer.T("NotifyOnFailedCheck"), IsChecked = copy.NotifyOnRecoveryFailed, Margin = new Thickness(0, 0, 10, 4) };
        NotifyHighRiskCheckBox = new CheckBox { Content = _localizer.T("NotifyOnHighRiskCheck"), IsChecked = copy.NotifyOnHighRisk, Margin = new Thickness(0, 0, 0, 10) };
        events.Children.Add(NotifyOfflineCheckBox);
        events.Children.Add(NotifyRecoveredCheckBox);
        events.Children.Add(NotifyFailedCheckBox);
        events.Children.Add(NotifyHighRiskCheckBox);

        var pendingCount = _notificationService.GetPendingSnapshot().Count;
        var queueHint = new TextBlock
        {
            Text = string.Format(_localizer.T("PendingQueueHint"), copy.MaxQueuedItems, pendingCount),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 8)
        };
        queueHint.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        events.Children.Add(queueHint);
        var section = new System.Windows.Controls.Expander { Content = events };
        panel.Children.Add(section);
        var choices = new[] { NotifyOfflineCheckBox, NotifyRecoveredCheckBox, NotifyFailedCheckBox, NotifyHighRiskCheckBox };
        void CountEvents(object? sender, RoutedEventArgs? args) => section.Header = string.Format(
            localizer.T("AlertEventCount"), choices.Count(box => box.IsChecked == true), pendingCount);
        foreach (var choice in choices)
        {
            choice.Checked += CountEvents;
            choice.Unchecked += CountEvents;
        }
        CountEvents(null, null);
        _clear = new Button { Content = localizer.T("AlertClear"), HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 10, 0, 0),
            Visibility = initial.WebhookSecretUnreadable || initial.WebhookUrl.Length > 0 ? Visibility.Visible : Visibility.Collapsed };
        _clear.SetResourceReference(StyleProperty, "DangerButtonStyle");
        _clear.Click += (_, _) => Finish(clear: true);
        panel.Children.Add(_clear);
        Body.Content = panel;

        TestSendButton = new Button
        {
            Content = _localizer.T("TestNotificationButton"),
            Margin = new Thickness(0, 0, 8, 0)
        };
        TestSendButton.Click += TestSend_Click;

        SaveButton = new Button
        {
            Content = _localizer.T("SaveButtonText"),
            IsDefault = true,
            Margin = new Thickness(0, 0, 8, 0)
        };
        SaveButton.SetResourceReference(StyleProperty, "PrimaryButtonStyle");
        SaveButton.Click += Save_Click;

        CancelButton = new Button
        {
            Content = _localizer.T("CancelButtonText"),
            IsCancel = true
        };
        CancelButton.Click += (_, _) => DialogResult = false;

        Actions.Children.Add(TestSendButton);
        Actions.Children.Add(SaveButton);
        Actions.Children.Add(CancelButton);
        WebhookUrlTextBox.TextChanged += (_, _) => TargetChanged();
        ChannelComboBox.SelectionChanged += (_, _) => TargetChanged();
        TargetChanged();
    }

    private NotificationSettings BuildCandidate()
    {
        var channel = (ChannelComboBox.SelectedItem as ComboBoxItem)?.Tag is NotificationChannelType t
            ? t
            : NotificationChannelType.GenericWebhook;
        var candidate = new NotificationSettings
        {
            Enabled = EnableCheckBox.IsChecked == true,
            Channel = channel,
            WebhookUrl = WebhookUrlTextBox.Text?.Trim() ?? string.Empty,
            NotifyOnOffline = NotifyOfflineCheckBox.IsChecked == true,
            NotifyOnRecovered = NotifyRecoveredCheckBox.IsChecked == true,
            NotifyOnRecoveryFailed = NotifyFailedCheckBox.IsChecked == true,
            NotifyOnHighRisk = NotifyHighRiskCheckBox.IsChecked == true,
            TimeoutSeconds = ResultSettings.TimeoutSeconds,
            MaxQueuedItems = ResultSettings.MaxQueuedItems
        };
        candidate.Normalize();
        return candidate;
    }

    private void Result(string message, string brush)
    {
        TestResultText.Text = message;
        TestResultText.SetResourceReference(ForegroundProperty, brush);
    }

    private void TargetChanged()
    {
        _revision++;
        var old = _send;
        _send = null;
        old?.Cancel();
        var current = BuildCandidate();
        var valid = current.ComputeTargetFingerprint().Length > 0;
        var replacing = _initial.WebhookSecretUnreadable || _initial.WebhookUrl.Length > 0 &&
            current.ComputeTargetFingerprint() != _initial.ComputeTargetFingerprint();
        SaveButton.Content = _localizer.T(replacing ? "AlertReplace" : "SaveButtonText");
        SaveButton.IsEnabled = (valid || current.WebhookUrl.Length == 0 && !_initial.WebhookSecretUnreadable && _initial.WebhookUrl.Length == 0);
        TestSendButton.IsEnabled = valid;
        _clear.IsEnabled = true;
        Result(_localizer.T(valid ? "AlertUntested" : "AlertEnterUrl"), "TextFillColorSecondaryBrush");
    }

    private async void TestSend_Click(object sender, RoutedEventArgs e)
    {
        if (_send is not null || !TestSendButton.IsEnabled) return;
        var revision = _revision;
        using var lifetime = new CancellationTokenSource();
        _send = lifetime;
        TestSendButton.IsEnabled = SaveButton.IsEnabled = _clear.IsEnabled = false;
        Result(_localizer.T("TestNotificationSending"), "StatusInfoBrush");
        try
        {
            var result = await _notificationService.SendTestAsync(BuildCandidate(), _currentSsid, lifetime.Token);
            if (_closed || revision != _revision) return;
            Result(result.Succeeded ? _localizer.T("TestNotificationSucceeded")
                : string.Format(_localizer.T("TestNotificationFailed"), result.ErrorMessage ?? "—"),
                result.Succeeded ? "StatusHealthyBrush" : "StatusDangerBrush");
        }
        catch (Exception)
        {
            if (!_closed && revision == _revision) Result(_localizer.T("AlertUnconfirmed"), "StatusDangerBrush");
        }
        finally
        {
            if (_send == lifetime)
            {
                _send = null;
                if (!_closed) TestSendButton.IsEnabled = SaveButton.IsEnabled = _clear.IsEnabled = true;
            }
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e) => Finish(clear: false);

    private void Finish(bool clear)
    {
        if (_send is not null || _closed || !clear && !SaveButton.IsEnabled) return;
        var candidate = clear ? Clone(_initial) : BuildCandidate();
        if (clear)
        {
            candidate.Enabled = false;
            candidate.WebhookUrl = "";
        }
        if (candidate.Enabled && !candidate.IsConfigured())
        {
            Result(_localizer.T("AlertEnterUrl"), "StatusDangerBrush");
            return;
        }
        if (candidate.Enabled && !candidate.NotifyOnOffline && !candidate.NotifyOnRecovered &&
            !candidate.NotifyOnHighRisk && !candidate.NotifyOnRecoveryFailed)
        {
            Result(_localizer.T("AlertNoEvents"), "StatusDangerBrush");
            return;
        }
        var next = candidate.ComputeTargetFingerprint();
        var changed = next != _initial.ComputeTargetFingerprint();
        var removed = !candidate.Enabled || changed ? _notificationService.GetPendingSnapshot().Count(item =>
            !candidate.Enabled || !string.Equals(item.TargetFingerprint, next, StringComparison.OrdinalIgnoreCase)) : 0;
        var replace = changed && (_initial.WebhookSecretUnreadable || _initial.WebhookUrl.Length > 0);
        if (clear || replace || removed > 0 || _initial.Enabled && !candidate.Enabled)
        {
            var action = _localizer.T(clear ? "AlertClear" : replace ? "AlertReplace" : "AlertDisable");
            var prompt = (clear ? _localizer.T("AlertClearWarning") : replace ? _localizer.T("AlertReplaceWarning")
                : _localizer.T("AlertDisableWarning")) + "\n\n" +
                string.Format(_localizer.T(candidate.Enabled ? "AlertDiscardOthers" : "AlertDiscard"), removed);
            if (DialogPresentation.Show(this, action, prompt, action, _localizer.T("Cancel"),
                    dangerous: true, defaultCancel: true) != Wpf.Ui.Controls.MessageBoxResult.Primary) return;
        }
        ResultSettings = candidate;
        DialogResult = true;
    }

    private void SelectChannel(NotificationChannelType channel)
    {
        foreach (ComboBoxItem item in ChannelComboBox.Items)
        {
            if (item.Tag is NotificationChannelType t && t == channel)
            {
                ChannelComboBox.SelectedItem = item;
                return;
            }
        }
        if (ChannelComboBox.Items.Count > 0)
        {
            ChannelComboBox.SelectedIndex = 0;
        }
    }

    private static NotificationSettings Clone(NotificationSettings source) => new()
    {
        Enabled = source.Enabled,
        Channel = source.Channel,
        WebhookUrl = source.WebhookUrl,
        NotifyOnOffline = source.NotifyOnOffline,
        NotifyOnRecovered = source.NotifyOnRecovered,
        NotifyOnRecoveryFailed = source.NotifyOnRecoveryFailed,
        NotifyOnHighRisk = source.NotifyOnHighRisk,
        TimeoutSeconds = source.TimeoutSeconds,
        MaxQueuedItems = source.MaxQueuedItems
    };
}
