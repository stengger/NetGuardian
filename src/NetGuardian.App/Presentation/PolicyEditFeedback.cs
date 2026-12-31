using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using NetGuardian.Core.Localization;
using NetGuardian.Core.Settings;

namespace NetGuardian.App.Presentation;

internal sealed class PolicyEditFeedback
{
    private readonly TextBlock _status;
    private readonly Localizer _localizer;
    private readonly Func<string> _readState;
    private readonly Button? _revert;
    private string _baseline;
    private int _suppression;
    private bool _saved;
    private string? _saveBlock;
    public bool IsDirty { get; private set; }

    public PolicyEditFeedback(FrameworkElement editor, TextBlock status, Localizer localizer, Func<string> readState, Button? revert = null)
    {
        _status = status;
        _localizer = localizer;
        _readState = readState;
        _revert = revert;
        _baseline = readState();
        editor.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) => Changed()));
        editor.AddHandler(Selector.SelectionChangedEvent, new SelectionChangedEventHandler((_, _) => Changed()));
        editor.AddHandler(ToggleButton.CheckedEvent, new RoutedEventHandler((_, _) => Changed()));
        editor.AddHandler(ToggleButton.UncheckedEvent, new RoutedEventHandler((_, _) => Changed()));
        RefreshLanguage();
    }

    public IDisposable SuppressChanges()
    {
        _suppression++;
        return new Scope(() => _suppression--);
    }

    public void MarkSaved(string message)
    {
        IsDirty = false;
        _saved = true;
        _baseline = _readState();
        _status.Text = message;
        UpdateColor();
    }

    public void SetSaveBlock(string? key)
    {
        if (_saveBlock == key) return;
        _saveBlock = key;
        RefreshLanguage();
    }

    public void RefreshLanguage()
    {
        _status.Text = _localizer.T(_saveBlock ?? (IsDirty ? "PolicyUnsavedHint" : _saved ? "PolicySavedTitle" : "PolicySaveHint"));
        UpdateColor();
    }

    public void SyncPublishedPolicy(AppSettings? form, bool changed, bool conflict, Action restore)
    {
        // 主配置已保存或成功回读。只读启动留下的基线即使策略值相同也不能用于下次保存。
        // 正在编辑时仍保留原基线，只有本表单自身的冲突才允许放弃草稿。
        if (conflict || !IsDirty && (changed || form?.IsReadOnlySnapshot == true)) Revert(restore);
    }

    public void Revert(Action restore)
    {
        using (SuppressChanges()) restore();
        _baseline = _readState();
        IsDirty = false;
        _saved = false;
        RefreshLanguage();
    }

    private void UpdateColor()
    {
        _status.SetResourceReference(TextBlock.ForegroundProperty,
            IsDirty || _saveBlock is not null ? "StatusWarningBrush" : _saved ? "StatusHealthyBrush" : "TextFillColorSecondaryBrush");
        if (_revert is not null) _revert.IsEnabled = IsDirty;
    }

    private void Changed()
    {
        if (_suppression != 0) return;
        IsDirty = _readState() != _baseline;
        RefreshLanguage();
    }

    private sealed class Scope(Action dispose) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            dispose();
        }
    }
}
