using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using NetGuardian.App.Presentation;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Models;
using NetGuardian.Core.Wifi;

namespace NetGuardian.App;

public sealed class AddWifiDialog : FluentDialogWindow
{
    private readonly TextBox _ssidBox = new() { Name = "SsidInput" };
    private readonly ComboBox _authBox = new() { Name = "AuthenticationInput", IsEditable = true, IsTextSearchEnabled = false };
    private readonly Wpf.Ui.Controls.PasswordBox _passwordBox = new() { Name = "PasswordInput", RevealButtonEnabled = true };
    private readonly CheckBox _saveToWindowsBox = new();
    private readonly TextBlock _errorText = new();
    private readonly TextBlock _passwordErrorText = new();
    private readonly bool _connectMode;
    private readonly bool _requirePassword;

    public AddWifiDialog(Localizer localizer, WifiNetwork? network, string? initialPassword = null,
        IEnumerable<string>? authenticationOptions = null, bool connectMode = false, bool showAddToRecoveryOption = false)
    {
        _connectMode = connectMode;
        _requirePassword = connectMode && (network is null || network.IsSecure);
        var dialogTitle = localizer.T(connectMode ? "WifiConnectDialogTitle" : "AddWifi");
        Title = dialogTitle;
        Language = System.Windows.Markup.XmlLanguage.GetLanguage(localizer.Language);
        var form = new Grid();
        for (var row = 0; row < 6; row++)
            form.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Body.Content = form;

        var title = new TextBlock { Text = dialogTitle, FontWeight = FontWeights.SemiBold };
        title.SetResourceReference(FontSizeProperty, "FontSubtitle");
        title.SetResourceReference(MarginProperty, "SpacingSectionGap");
        form.Children.Add(title);
        var ssidPanel = AddLabeledControl(form, 1, localizer.T("Ssid"), _ssidBox);
        AddLabeledControl(form, 2, localizer.T("Authentication"), _authBox);
        var passwordPanel = AddLabeledControl(form, 3, localizer.T("Password"), _passwordBox);
        _ssidBox.SetResourceReference(StyleProperty, "DialogTextBoxStyle");
        _authBox.SetResourceReference(StyleProperty, "DialogComboBoxStyle");
        _passwordBox.SetResourceReference(StyleProperty, "DialogPasswordBoxStyle");
        _ssidBox.Text = network?.Ssid ?? "";
        if (connectMode && !string.IsNullOrWhiteSpace(network?.Ssid)) _ssidBox.IsReadOnly = true;
        if (connectMode)
        {
            // 直连模式锁定已识别的认证方式，禁止用户在加密网络弹窗中改写为 Open 或其他热点的认证类型。
            var lockedAuth = string.IsNullOrWhiteSpace(network?.Authentication) ? "WPA2-Personal" : network!.Authentication;
            _authBox.IsEditable = false;
            _authBox.ItemsSource = new[] { lockedAuth };
            _authBox.SelectedIndex = 0;
            _authBox.Text = lockedAuth;
            _authBox.IsEnabled = false;
        }
        else
        {
            // 只提供已有观测值供选择；未知字符串仍原样编辑、返回，不新增协议映射。
            _authBox.ItemsSource = (authenticationOptions ?? Array.Empty<string>()).Append(network?.Authentication ?? "")
                .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal).ToArray();
            _authBox.Text = network?.Authentication ?? "";
        }
        _passwordBox.Password = initialPassword ?? "";
        var hintText = localizer.T(_requirePassword ? "WifiConnectPasswordHint" : "PasswordHint");
        _passwordBox.ToolTip = hintText;
        AutomationProperties.SetHelpText(_passwordBox, hintText);
        FormField.SetRevealLabel(_passwordBox, localizer.T("Password"));
        if (connectMode)
        {
            _saveToWindowsBox.Content = localizer.T("WifiConnectAddToRecovery");
            _saveToWindowsBox.IsChecked = false;
            _saveToWindowsBox.Visibility = showAddToRecoveryOption ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            _saveToWindowsBox.Content = localizer.T("SaveToWindows");
            _saveToWindowsBox.IsChecked = true;
        }
        _saveToWindowsBox.SetResourceReference(MarginProperty, "SpacingOptionGap");
        Grid.SetRow(_saveToWindowsBox, 4);
        form.Children.Add(_saveToWindowsBox);

        _errorText.SetResourceReference(TextBlock.ForegroundProperty, "StatusDangerBrush");
        _errorText.SetResourceReference(MarginProperty, "SpacingValidationGap");
        _errorText.TextWrapping = TextWrapping.Wrap;
        _errorText.Text = localizer.T("SsidRequired");
        _errorText.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(_errorText, AutomationLiveSetting.Polite);
        ssidPanel.Children.Add(_errorText);

        _passwordErrorText.SetResourceReference(TextBlock.ForegroundProperty, "StatusDangerBrush");
        _passwordErrorText.SetResourceReference(MarginProperty, "SpacingValidationGap");
        _passwordErrorText.TextWrapping = TextWrapping.Wrap;
        _passwordErrorText.Text = localizer.T("WifiConnectPasswordRequired");
        _passwordErrorText.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(_passwordErrorText, AutomationLiveSetting.Polite);
        passwordPanel.Children.Add(_passwordErrorText);

        var hint = new TextBlock { Text = hintText, TextWrapping = TextWrapping.Wrap };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        Grid.SetRow(hint, 5);
        form.Children.Add(hint);

        var okButton = new Wpf.Ui.Controls.Button
        {
            Content = localizer.T(connectMode ? "Connect" : "Save"), Appearance = Wpf.Ui.Controls.ControlAppearance.Primary, IsDefault = true
        };
        var cancelButton = new Wpf.Ui.Controls.Button
        {
            Content = localizer.T("Cancel"), Appearance = Wpf.Ui.Controls.ControlAppearance.Secondary, IsCancel = true
        };
        foreach (var button in new[] { okButton, cancelButton })
        {
            button.SetResourceReference(StyleProperty, "DialogButtonStyle");
            Actions.Children.Add(button);
        }
        bool IsPasswordMissing()
        {
            if (!_requirePassword) return false;
            var authKind = WifiAuthenticationPolicy.Classify(_authBox.Text, network?.IsSecure ?? true);
            return !WifiAuthenticationPolicy.IsPasswordValid(
                authKind == WifiAuthKind.Unsupported ? WifiAuthKind.Wpa2Personal : authKind,
                _passwordBox.Password);
        }
        void UpdateAvailability()
        {
            var ssidInvalid = string.IsNullOrWhiteSpace(_ssidBox.Text);
            var passwordMissing = IsPasswordMissing();
            okButton.IsEnabled = !ssidInvalid && !passwordMissing;
            okButton.ToolTip = ssidInvalid ? localizer.T("SsidRequired")
                : passwordMissing ? localizer.T("WifiConnectPasswordRequired") : null;
            AutomationProperties.SetHelpText(okButton, okButton.ToolTip?.ToString() ?? "");
            if (!ssidInvalid)
            {
                _errorText.Visibility = Visibility.Collapsed;
                FormField.SetIsInvalid(_ssidBox, false);
                AutomationProperties.SetHelpText(_ssidBox, "");
            }
            if (!passwordMissing)
            {
                _passwordErrorText.Visibility = Visibility.Collapsed;
                FormField.SetIsInvalid(_passwordBox, false);
            }
        }
        void ShowValidation()
        {
            if (string.IsNullOrWhiteSpace(_ssidBox.Text))
            {
                _errorText.Visibility = Visibility.Visible;
                FormField.SetIsInvalid(_ssidBox, true);
                AutomationProperties.SetHelpText(_ssidBox, _errorText.Text);
                UIElementAutomationPeer.CreatePeerForElement(_errorText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            }
            if (IsPasswordMissing())
            {
                _passwordErrorText.Visibility = Visibility.Visible;
                FormField.SetIsInvalid(_passwordBox, true);
                UIElementAutomationPeer.CreatePeerForElement(_passwordErrorText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            }
        }
        _ssidBox.TextChanged += (_, _) => UpdateAvailability();
        _passwordBox.PasswordChanged += (_, _) => UpdateAvailability();
        _ssidBox.LostKeyboardFocus += (_, _) => { if (string.IsNullOrWhiteSpace(_ssidBox.Text)) ShowValidation(); };
        okButton.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(_ssidBox.Text))
            {
                ShowValidation();
                _ssidBox.Focus();
                _ssidBox.BringIntoView();
                return;
            }
            if (IsPasswordMissing())
            {
                ShowValidation();
                _passwordBox.Focus();
                _passwordBox.BringIntoView();
                return;
            }
            DialogResult = true;
        };
        cancelButton.Click += (_, _) => DialogResult = false;
        UpdateAvailability();
        Loaded += (_, _) =>
        {
            if (connectMode && !string.IsNullOrWhiteSpace(_ssidBox.Text)) _passwordBox.Focus();
            else _ssidBox.Focus();
        };
    }

    public string Ssid => _ssidBox.Text;
    public string Authentication => _authBox.Text;
    public string? Password => string.IsNullOrEmpty(_passwordBox.Password) ? null : _passwordBox.Password;
    public bool SaveToWindows => _connectMode || _saveToWindowsBox.IsChecked == true;
    public bool AddToRecoveryList => _connectMode && _saveToWindowsBox.Visibility == Visibility.Visible && _saveToWindowsBox.IsChecked == true;

    private static StackPanel AddLabeledControl(Grid root, int row, string label, Control control)
    {
        var panel = new StackPanel();
        panel.SetResourceReference(MarginProperty, "SpacingFieldGap");
        var caption = new TextBlock { Text = label, FontWeight = FontWeights.SemiBold };
        caption.SetResourceReference(MarginProperty, "SpacingFieldCaptionGap");
        caption.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        panel.Children.Add(caption);
        AutomationProperties.SetLabeledBy(control, caption);
        panel.Children.Add(control);
        Grid.SetRow(panel, row);
        root.Children.Add(panel);
        return panel;
    }
}
