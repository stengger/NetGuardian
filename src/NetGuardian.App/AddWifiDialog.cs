using System;
using System.Collections.Generic;
using System.ComponentModel;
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
    private readonly CheckBox _addToRecovery = new() { Visibility = Visibility.Collapsed };
    private readonly TextBlock _errorText = new();
    private readonly TextBlock _passwordErrorText = new();

    public AddWifiDialog(Localizer localizer, WifiNetwork? network, string? initialPassword = null,
        IEnumerable<string>? authenticationOptions = null, bool connectMode = false, bool showAddToRecoveryOption = false,
        bool editMode = false, Func<string, bool>? profileExists = null)
    {
        var originalSsid = network?.Ssid;
        var namedNetwork = !string.IsNullOrWhiteSpace(originalSsid);
        var dialogTitle = localizer.T(connectMode ? "WifiConnectDialogTitle" : editMode ? "SetPassword" : "AddWifi");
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
        var authPanel = AddLabeledControl(form, 2, localizer.T("Authentication"), _authBox);
        var passwordPanel = AddLabeledControl(form, 3, localizer.T("Password"), _passwordBox);
        _ssidBox.SetResourceReference(StyleProperty, "DialogTextBoxStyle");
        _authBox.SetResourceReference(StyleProperty, "DialogComboBoxStyle");
        _passwordBox.SetResourceReference(StyleProperty, "DialogPasswordBoxStyle");
        _ssidBox.Text = network?.Ssid ?? "";
        _ssidBox.IsReadOnly = namedNetwork;
        if (editMode)
        {
            var rename = new Wpf.Ui.Controls.Button
            {
                Name = "RenameWifiButton", Content = localizer.T("WifiRename"),
                HorizontalAlignment = HorizontalAlignment.Right
            };
            rename.SetResourceReference(StyleProperty, "ToolbarButtonStyle");
            rename.SetResourceReference(MarginProperty, "SpacingValidationGap");
            var impact = new TextBlock { Text = localizer.T("WifiRenameImpact"), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
            impact.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
            impact.SetResourceReference(MarginProperty, "SpacingValidationGap");
            rename.Click += (_, _) =>
            {
                Title = title.Text = localizer.T("WifiRename");
                rename.Visibility = Visibility.Collapsed;
                impact.Visibility = Visibility.Visible;
                _ssidBox.IsReadOnly = false;
                // 改名后不得把导入的原网密码意外写给另一个网络。
                _passwordBox.Password = "";
                _ssidBox.Focus();
                _ssidBox.SelectAll();
            };
            ssidPanel.Children.Add(rename);
            ssidPanel.Children.Add(impact);
        }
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
            _authBox.ItemsSource = (authenticationOptions ?? Array.Empty<string>()).Append(network?.Authentication ?? "")
                .Concat(["WPA2-Personal", "WPA3-Personal", "WPA-Personal", "Open"])
                .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal).ToArray();
            _authBox.Text = network?.Authentication ?? "";
        }
        _passwordBox.Password = initialPassword ?? "";
        var hintText = localizer.T(connectMode ? "WifiConnectPasswordHint" : "PasswordHint");
        _passwordBox.ToolTip = hintText;
        AutomationProperties.SetHelpText(_passwordBox, hintText);
        FormField.SetRevealLabel(_passwordBox, localizer.T("Password"));
        if (connectMode && showAddToRecoveryOption)
        {
            _addToRecovery.Content = localizer.T("WifiConnectAddToRecovery");
            _addToRecovery.Visibility = Visibility.Visible;
            _addToRecovery.SetResourceReference(MarginProperty, "SpacingOptionGap");
            Grid.SetRow(_addToRecovery, 4);
            form.Children.Add(_addToRecovery);
        }
        else if (!connectMode)
        {
            var required = new TextBlock { Text = localizer.T("WifiCredentialMustSave"), TextWrapping = TextWrapping.Wrap };
            required.SetResourceReference(MarginProperty, "SpacingOptionGap");
            Grid.SetRow(required, 4);
            form.Children.Add(required);
        }

        var authKey = !namedNetwork || editMode ? "WifiAuthRequired"
            : network!.IsSecure ? "WifiSecureAuthRequired" : "WifiOpenAuthRequired";
        var authError = new TextBlock { Text = localizer.T(authKey), TextWrapping = TextWrapping.Wrap };
        authError.SetResourceReference(TextBlock.ForegroundProperty, "StatusDangerBrush");
        authError.SetResourceReference(MarginProperty, "SpacingValidationGap");
        AutomationProperties.SetLiveSetting(authError, AutomationLiveSetting.Polite);
        authPanel.Children.Add(authError);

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
            Content = localizer.T(connectMode ? "Connect" : "WifiVerifySave"), Appearance = Wpf.Ui.Controls.ControlAppearance.Primary, IsDefault = true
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
        string? NameError()
        {
            if (string.IsNullOrWhiteSpace(Ssid)) return localizer.T("SsidRequired");
            if ((!editMode || Ssid != originalSsid) && profileExists?.Invoke(Ssid) == true)
                return string.Format(localizer.T("WifiProfileExists"), Ssid);
            return null;
        }
        WifiAuthKind Security() => WifiAuthenticationPolicy.Classify(Authentication,
            namedNetwork && Ssid == originalSsid && !editMode ? network!.IsSecure : null);

        void UpdateAvailability()
        {
            var nameError = NameError();
            var kind = Security();
            var invalidAuth = kind == WifiAuthKind.Unsupported || string.IsNullOrWhiteSpace(Authentication);
            var invalidPassword = !invalidAuth && !WifiAuthenticationPolicy.IsPasswordValid(kind, Password);
            _passwordErrorText.Text = localizer.T(kind == WifiAuthKind.Open ? "WifiOpenPassword" : "WifiConnectPasswordRequired");
            okButton.IsEnabled = nameError is null && !invalidAuth && !invalidPassword;
            okButton.ToolTip = nameError ?? (invalidAuth ? authError.Text : invalidPassword ? _passwordErrorText.Text : null);
            AutomationProperties.SetHelpText(okButton, okButton.ToolTip?.ToString() ?? "");
            if (nameError is not null) _errorText.Text = nameError;
            if (nameError is null || !string.IsNullOrWhiteSpace(Ssid))
            {
                _errorText.Visibility = nameError is null ? Visibility.Collapsed : Visibility.Visible;
                FormField.SetIsInvalid(_ssidBox, nameError is not null);
                AutomationProperties.SetHelpText(_ssidBox, nameError ?? "");
            }
            authError.Visibility = invalidAuth && nameError is null ? Visibility.Visible : Visibility.Collapsed;
            FormField.SetIsInvalid(_authBox, authError.Visibility == Visibility.Visible);
            AutomationProperties.SetHelpText(_authBox, invalidAuth ? authError.Text : "");
            _passwordErrorText.Visibility = invalidPassword && nameError is null && Password is not null
                ? Visibility.Visible : Visibility.Collapsed;
            FormField.SetIsInvalid(_passwordBox, _passwordErrorText.Visibility == Visibility.Visible);
        }
        void ShowNameError()
        {
            if (NameError() is not { } error) return;
            _errorText.Text = error;
            _errorText.Visibility = Visibility.Visible;
            FormField.SetIsInvalid(_ssidBox, true);
            AutomationProperties.SetHelpText(_ssidBox, error);
            UIElementAutomationPeer.CreatePeerForElement(_errorText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
        _ssidBox.TextChanged += (_, _) => UpdateAvailability();
        _passwordBox.PasswordChanged += (_, _) => UpdateAvailability();
        // 同时覆盖下拉选择、键入和粘贴，不依赖模板内部 TextBox 的事件顺序。
        var authText = DependencyPropertyDescriptor.FromProperty(ComboBox.TextProperty, typeof(ComboBox));
        void AuthChanged(object? sender, EventArgs args) => UpdateAvailability();
        authText.AddValueChanged(_authBox, AuthChanged);
        Closed += (_, _) => authText.RemoveValueChanged(_authBox, AuthChanged);
        _ssidBox.LostKeyboardFocus += (_, _) => ShowNameError();
        okButton.Click += (_, _) =>
        {
            UpdateAvailability();
            if (!okButton.IsEnabled)
            {
                ShowNameError();
                Control field = NameError() is not null ? _ssidBox
                    : authError.Visibility == Visibility.Visible ? _authBox : _passwordBox;
                field.Focus();
                field.BringIntoView();
                return;
            }
            DialogResult = true;
        };
        cancelButton.Click += (_, _) => DialogResult = false;
        UpdateAvailability();
        Loaded += (_, _) =>
        {
            if (_ssidBox.IsReadOnly) _passwordBox.Focus();
            else _ssidBox.Focus();
        };
    }

    public string Ssid => _ssidBox.Text;
    public string Authentication => _authBox.Text;
    public string? Password => string.IsNullOrEmpty(_passwordBox.Password) ? null : _passwordBox.Password;
    public bool AddToRecoveryList => _addToRecovery.Visibility == Visibility.Visible && _addToRecovery.IsChecked == true;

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
