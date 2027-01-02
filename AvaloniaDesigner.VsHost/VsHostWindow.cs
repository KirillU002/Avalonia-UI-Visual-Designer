using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using FormDesigner.Controls;
using FormDesigner.DesignerSystem.Hosting;
using FormDesigner.ViewModels;
using FormDesigner.Views;
using System;
using System.Threading.Tasks;

namespace AvaloniaDesigner.VsHost;

/// <summary>
/// Hosts the existing standalone Designer window in the external process. This is intentional:
/// the current DesignerSurface still delegates its long-lived interaction controller to MainWindow,
/// so using the original host avoids introducing a second Canvas or a second interaction engine.
/// </summary>
public sealed class VsHostWindow : MainWindow
{
    private readonly TextBlock _statusText;
    private readonly Button _detailsButton;
    private readonly IDesignerFilePickerService _filePicker;

    public VsHostWindow(IDesignerHostServices hostServices)
        : base(hostServices, DesignerDocumentPersistence.HostBuffer)
    {
        _filePicker = hostServices.FilePicker;
        var applyButton = new Button
        {
            Content = "Применить изменения",
            Classes = { "editor-primary-button" }
        };
        applyButton.Click += (_, _) => ApplyRequested?.Invoke(this, EventArgs.Empty);

        var reloadButton = new Button
        {
            Content = "Перезагрузить из Visual Studio",
            Classes = { "toolbar-button" }
        };
        reloadButton.Click += (_, _) => ReloadHostDocument();
        var refreshComponents = new Button { Content = "Обновить компоненты", Classes = { "toolbar-button" } };
        refreshComponents.Click += (_, _) => ProjectRefreshRequested?.Invoke(this, EventArgs.Empty);
        _detailsButton = new Button { Content = "Подробнее", Classes = { "toolbar-button" } };
        _detailsButton.Click += (_, _) => ShowAxamlImportReport();

        _statusText = new TextBlock
        {
            Text = "Подключение к Visual Studio...",
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Brushes.White,
            MaxWidth = 420,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var bar = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#0F3B66")),
            BorderBrush = new SolidColorBrush(Color.Parse("#245987")),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 6),
            CornerRadius = new CornerRadius(6),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 46, 16, 0),
            ZIndex = 10_000,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children = { _statusText, _detailsButton, applyButton, reloadButton, refreshComponents }
            }
        };

        Opened += (_, _) => AttachBridgeChrome(bar);
    }

    public event EventHandler? ApplyRequested;
    public event EventHandler? ReloadRequested;
    public event EventHandler? ProjectRefreshRequested;

    internal Func<bool>? HasPendingDocumentChanges { get; set; }
    internal Func<IDesignerFilePickerService, Task>? SaveRecoveryCopy { get; set; }

    internal bool HasInspectorDraft => PendingInspectorRow != null;

    internal void PrepareRecoveryPickerFocus()
    {
        // After Enter/Esc the field still has focus. Restoring it when the native
        // picker closes would start an empty Undo batch and invalidate the copy.
        if (FocusManager?.GetFocusedElement() is PropertyGridTextEditor)
            _detailsButton.Focus();
    }

    internal string? InspectorHint(bool includeActiveField = false)
    {
        var row = PendingInspectorRow;
        if (row?.ValidationState == PropertyGridValidationState.Error)
            return $"Исправьте {row.Key} или нажмите Esc в этом поле.";
        if (row == null && !(includeActiveField && FocusManager?.GetFocusedElement() is PropertyGridTextEditor))
            return null;
        return "Enter — принять ввод, Esc — отменить." +
            (SaveRecoveryCopy != null ? " Затем Ctrl+Shift+S." : "");
    }

    protected override bool CanLeaveHostEditor()
    {
        if (InspectorHint() is not { } hint) return true;
        SetBridgeStatus(hint);
        return false;
    }

    protected override Task SaveHostDocumentAsAsync() =>
        SaveRecoveryCopy?.Invoke(_filePicker) ?? base.SaveHostDocumentAsAsync();

    protected override bool HasChangesToConfirm() => HasPendingDocumentChanges?.Invoke() ?? base.HasChangesToConfirm();

    protected override Task<bool> ApplyHostDocumentAsync()
    {
        ApplyRequested?.Invoke(this, EventArgs.Empty);
        // Do not close/discard the session while its patch acknowledgement is pending.
        return Task.FromResult(false);
    }

    protected override async void ReloadHostDocument()
    {
        try
        {
            if (await ConfirmDocumentChangeAsync(forReload: true) && IsVisible)
                ReloadRequested?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            SetBridgeStatus($"Не удалось подтвердить перезагрузку AXAML: {ex.Message}");
        }
    }

    public void SetBridgeStatus(string text)
    {
        _statusText.Text = text;
        ToolTip.SetTip(_statusText, text);
    }

    public void CloseForBridgeShutdown() => CloseForExternalHost();

    private void AttachBridgeChrome(Control chrome)
    {
        if (chrome.Parent is not null)
            return;

        if (Content is Panel panel)
        {
            panel.Children.Add(chrome);
            return;
        }

        // MainWindow currently exposes a Grid root. Retaining this fallback makes the bridge
        // fail visibly rather than silently re-parenting the standalone visual tree.
        throw new InvalidOperationException("VsHost cannot attach bridge chrome to the MainWindow root.");
    }
}
