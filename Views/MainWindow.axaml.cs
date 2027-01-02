using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FormDesigner.DesignerSystem.Binding;
using FormDesigner.DesignerSystem.BuiltIn;
using FormDesigner.DesignerSystem.Infrastructure;
using FormDesigner.DesignerSystem.Hosting;
using FormDesigner.DesignerSystem.AxamlRoundTrip;
using FormDesigner.EditorCommands;
using FormDesigner.Models;
using FormDesigner.PluginContracts;
using FormDesigner.Services;
using FormDesigner.ViewModels;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FormDesigner.Views;

/// <summary>
/// Основное окно конструктора.
/// Здесь UI из XAML "оживает": drag-and-drop, выделение, ресайз,
/// направляющие выравнивания, палитра цветов и пользовательский предпросмотр.
/// </summary>
public partial class MainWindow : Window
{
    private const double DesignPreviewChromeHeight = 36;
    private static readonly TimeSpan AutosaveInterval = TimeSpan.FromSeconds(45);
    private static readonly double[] SurfaceZoomLevels = { 0.25, 0.5, 0.75, 1.0, 1.25, 1.5, 2.0 };
    // Avalonia validates application-format identifiers and rejects values with '/'.
    private const string ControlTypeDataFormat = "formdesigner-control-type";
    private const string ControlSourceDocumentDataFormat = "formdesigner-source-document";
    private static readonly DesignerFileTypeFilter DesignerDocumentFileType = DesignerFileTypeFilter.Create("Документы конструктора форм", "*.formdesigner.json", "*.json");
    private static readonly DesignerFileTypeFilter AxamlDocumentFileType = DesignerFileTypeFilter.Create("Avalonia AXAML (Experimental)", "*.axaml", "*.xaml");
    private static readonly DesignerFileTypeFilter ImageFileType = DesignerFileTypeFilter.Create("Изображения", "*.png", "*.jpg", "*.jpeg", "*.bmp", "*.gif", "*.webp", "*.ico");
    private static readonly DesignerFileTypeFilter AssemblyFileType = DesignerFileTypeFilter.Create(".NET сборки", "*.dll");
    private static readonly DesignerFileTypeFilter ZipFileType = DesignerFileTypeFilter.Create("ZIP archive", "*.zip");

    // Кэши и служебные словари нужны, чтобы не пересоздавать тяжелые объекты и
    // быстро находить visual-обертку по модели контрола во время drag/resize.
    private readonly Dictionary<string, Bitmap?> _imageCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Border> _wrapperByControlId = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Point> _dragRootStartPositions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Signature, IReadOnlyList<Dictionary<string, string>> Rows)> _previewRowsBySourceKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _sqlPreviewRowsLoading = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<TextBox, SimpleInspectorEditContext> _simpleInspectorEditContexts = new();
    private readonly List<DesignControlModel> _dragSelectionRoots = new();
    private readonly List<DesignControlModel> _marqueeBaseSelection = new();
    private readonly List<CanvasSnapCandidate> _snapCandidates = new();

    // Текущее состояние активной операции мышью на дизайнерской поверхности.
    private Border? _draggedBorder;
    private DesignControlModel? _draggedModel;
    private Point _dragStartPointerPosition;
    private string _highlightedContainerId = "";

    private bool _isDragging;
    private bool _isMarqueeSelecting;
    private bool _isMarqueeAdditive;
    private bool _isMarqueeToggle;
    private bool _isPanningViewport;
    private bool _isMiniMapDraggingViewport;
    private bool _isResizing;
    private bool _isResizingDiagnosticsPane;
    private bool _isResizingLeftDockPanel;
    private bool _isResizingRightDockPanel;
    private bool _isResizingGridColumn;
    private DesignControlModel? _resizingModel;
    private Rect _miniMapContentBounds;
    private Rect _miniMapViewportBounds;
    private Point _marqueeStart;
    private Point _marqueeCurrent;
    private Point _panStartViewportPosition;
    private Point _diagnosticsPaneResizeStart;
    private Point _dockPanelResizeStart;
    private Point _resizeStart;
    private double _startWidth;
    private double _startHeight;
    private double _diagnosticsPaneResizeStartHeight;
    private double _dockPanelResizeStartSize;
    private double _miniMapScale = 1.0;
    private Vector _panStartViewportOffset;
    private Vector _miniMapDragOffset;
    private Size _miniMapViewportHostSize;
    private double _surfaceZoom = 1.0;
    private bool _isSpacePressed;
    private bool _isSpacePanGesture;
    private bool _isUpdatingZoomPresetSelection;

    private const double MarqueeActivationThreshold = 4;
    private const double SmartMeasurementMaxDistance = 240;
    private const double SmartMeasurementTickSize = 6;
    private const int MaxPreviewDataGridRows = 50;

    private sealed record CanvasSnapCandidate(string Id, string ParentId, Rect Bounds);

    private bool _isResizingDesignSurface;
    private Point _designResizeStart;
    private double _designStartWidth;
    private double _designStartHeight;

    private bool _isApplyingTextChanges;
    private MainWindowViewModel? _attachedViewModel;
    private PreviewWindow? _launchPreviewWindow;
    private HelpWindow? _helpWindow;
    private SettingsWindow? _settingsWindow;
    private TextBox? _inlineCanvasEditor;
    private DesignControlModel? _inlineCanvasEditingModel;
    private string? _inlineCanvasEditingProperty;
    private bool _isClosingInlineCanvasEditor;
    private string _pendingContextMenuControlId = string.Empty;
    private readonly AutosaveRecoveryService _autosaveRecoveryService;
    private readonly AppSettingsService _appSettingsService;
    private readonly DocumentBackupService _documentBackupService;
    private readonly DispatcherTimer _settingsSaveTimer = new();
    private AppSettingsModel _appSettings = new();
    private readonly DispatcherTimer _autosaveTimer = new();
    private readonly DispatcherTimer _previewFilterRefreshTimer = new();
    private readonly DispatcherTimer _designerRenderTimer = new();
    private bool _isDesignerRenderScheduled;
    private MainWindowViewModel.InspectorRenderChange? _pendingInspectorChange;
    private string _scheduledDesignerRenderSessionId = string.Empty;
    private string _dragGestureSessionId = string.Empty;
    private string _resizeGestureSessionId = string.Empty;
    private bool _isAutosaveRunning;
    private CancellationTokenSource? _pendingAutosave;
    private bool _hasCheckedRecoveryOnStartup;
    private bool _isApplyingAppSettings;
    private bool _isCloseConfirmed;
    private bool _hostClosePending;
    private bool _suppressRecoverySessionChangeHandling;
    // Until recovery is inspected, a draft can belong to another document.
    private bool _hasUnresolvedRecoveryDraft = true;
    private string _lastObservedDocumentSessionId = string.Empty;
    private int _responsiveShellBreakpoint = -1;
    private readonly IDesignerHostServices _hostServices;
    private readonly DesignerDocumentPersistence _documentPersistence;
    protected bool UsesHostDocumentBuffer => _documentPersistence == DesignerDocumentPersistence.HostBuffer;
    protected virtual Task<bool> ApplyHostDocumentAsync() => Task.FromResult(false);
    protected virtual Task SaveHostDocumentAsAsync() => ApplyHostDocumentAsync();
    protected virtual bool CanLeaveHostEditor() => true;
    // A collapsed category can still own an invalid draft. Only consider editors
    // attached to the current Inspector, never an old row from a recycled view.
    private FormDesigner.Controls.PropertyGridTextEditor? PendingInspectorEditor => DesignerPropertyInspector
        .GetVisualDescendants().OfType<FormDesigner.Controls.PropertyGridTextEditor>()
        .FirstOrDefault(editor => editor.HasPendingInput);
    protected PropertyGridRowViewModel? PendingInspectorRow => PendingInspectorEditor?.Row;

    private bool PrepareInspectorNavigation(bool allowCommit)
    {
        if (FocusManager?.GetFocusedElement() is FormDesigner.Controls.PropertyGridTextEditor active &&
            active.GetVisualAncestors().Contains(DesignerPropertyInspector))
            active.FinishBeforeNavigation(allowCommit);

        if (PendingInspectorEditor is not { } pending) return true;
        pending.ShowNavigationHint(VM);
        // The TreeView has already changed before its TwoWay setter runs. The
        // binding ignores a notification for the unchanged source value.
        var owner = VM;
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsVisible || _attachedViewModel != owner || !pending.HasPendingInput) return;
            if (owner.IsSourceTreeVisible)
                SourceStructureTree.SetCurrentValue(TreeView.SelectedItemProperty, owner.SelectedSourceNode);
            else
                TemplateStructureTree.SetCurrentValue(TreeView.SelectedItemProperty, owner.SelectedStructureItem);
            if (pending.IsEffectivelyVisible) pending.Focus();
        });
        return false;
    }
    protected virtual bool HasChangesToConfirm() => VM.HasUnsavedWorkspaceChanges;
    protected virtual void ReloadHostDocument() { }

    private sealed record SimpleInspectorEditContext(string ControlId, string PropertyName, string InitialText);

    /// <summary>
    /// Подключает обработчики окна и запускает первичную синхронизацию предпросмотра.
    /// </summary>
    public MainWindow()
        : this(null)
    {
    }

    public MainWindow(IDesignerHostServices? hostServices, DesignerDocumentPersistence documentPersistence = DesignerDocumentPersistence.StandaloneFiles)
    {
        _documentPersistence = documentPersistence;
        _hostServices = hostServices ?? new StandaloneDesignerHostServices();
        if (_hostServices is StandaloneDesignerHostServices standaloneHostServices)
            standaloneHostServices.AttachTopLevel(this);

        _autosaveRecoveryService = new AutosaveRecoveryService(_hostServices.Paths.RecoveryDirectory);
        _appSettingsService = new AppSettingsService(_hostServices.Paths.UserDataDirectory);
        _documentBackupService = new DocumentBackupService(_hostServices.Paths.UserDataDirectory);

        InitializeComponent();
        InitializeStandardItemsUi();
        InitializeDesignerInteraction();
        DesignerSurface.HostServices = _hostServices;
        DataContextChanged += MainWindow_DataContextChanged;
        KeyDown += MainWindow_KeyDown;
        KeyUp += MainWindow_KeyUp;
        DesignerSurface.ViewportPointerWheelChanged += DesignerViewport_PointerWheelChanged;
        DesignerSurface.ViewportPointerPressed += DesignerViewport_PointerPressed;
        DesignerSurface.ViewportPointerMoved += DesignerViewport_PointerMoved;
        DesignerSurface.ViewportPointerReleased += DesignerViewport_PointerReleased;
        DesignerSurface.CanvasPointerPressed += DesignerCanvas_PointerPressed;
        DesignerSurface.CanvasPointerMoved += DesignerCanvas_PointerMoved;
        DesignerSurface.CanvasPointerReleased += DesignerCanvas_PointerReleased;
        DesignerSurface.CanvasDragOver += DesignerCanvas_DragOver;
        DesignerSurface.CanvasDrop += DesignerCanvas_Drop;
        DesignerSurface.DesignResizeHandlePointerPressed += DesignResizeHandle_PointerPressed;
        DesignerSurface.DesignResizeHandlePointerMoved += DesignResizeHandle_PointerMoved;
        DesignerSurface.DesignResizeHandlePointerReleased += DesignResizeHandle_PointerReleased;
        DesignerSurface.MiniMapPointerPressed += MiniMapCanvas_PointerPressed;
        DesignerSurface.MiniMapPointerMoved += MiniMapCanvas_PointerMoved;
        DesignerSurface.MiniMapPointerReleased += MiniMapCanvas_PointerReleased;
        DesignerSurface.ZoomOutRequested += ZoomOutButton_Click;
        DesignerSurface.ResetZoomRequested += ResetZoomButton_Click;
        DesignerSurface.ZoomInRequested += ZoomInButton_Click;
        DesignerSurface.ZoomPresetChanged += ZoomPresetComboBox_SelectionChanged;
        DesignerSurface.DiagnosticReported += DesignerSurface_DiagnosticReported;
        DesignerToolbox.ToolboxItemPointerPressed += ToolboxItem_PointerPressed;
        DesignerPropertyInspector.FavoriteRequested += PropertyGridFavoriteButton_Click;
        DesignerPropertyInspector.ColorRequested += PropertyGridColorButton_Click;
        DesignerPropertyInspector.ResetRequested += PropertyGridResetButton_Click;
        DesignerPropertyInspector.ActionRequested += PropertyGridActionButton_Click;
        DesignerPropertyInspector.NullRequested += (sender, _) =>
        {
            if (sender is Button { DataContext: PropertyGridRowViewModel row } && row.CanSetNull)
                VM.CommitPropertyGridTextEdit(row, FormDesigner.DesignerSystem.Metadata.MetadataValueCodec.NullText);
        };
        DesignerPropertyInspector.NativeValuesRequested += (_, _) => VM.RefreshNativeInspectorValues(InspectorNativeControl());
        RightDockPanel.AddHandler(InputElement.PointerPressedEvent, RightInspector_PointerPressed, RoutingStrategies.Bubble, true);
        RightDockPanel.AddHandler(InputElement.PointerReleasedEvent, RightInspector_PointerReleased, RoutingStrategies.Bubble, true);
        DesignerViewportScrollViewer.SizeChanged += (_, _) => RenderMiniMap();
        DesignerViewportScrollViewer.PropertyChanged += DesignerViewportScrollViewer_PropertyChanged;
        DesignViewportRoot.SizeChanged += (_, _) => RenderMiniMap();
        MiniMapCanvas.SizeChanged += (_, _) => RenderMiniMap();
        Opened += (_, _) =>
        {
            RefreshPreviewMetricsAndSurface();
            ApplySurfaceZoom();
        };
        Opened += MainWindow_Opened;
        Closed += (_, _) => StopWindowTimers();
        Closed += (_, _) => DetachInspectorNavigation();
        Closed += (_, _) => ResetNativePreview();
        InitializeInputDiagnostics();
        Closing += MainWindow_Closing;
        PositionChanged += (_, _) =>
        {
            RefreshPreviewMetricsAndSurface();
            ScheduleSettingsSave();
        };
        SizeChanged += (_, _) =>
        {
            if (DataContext is MainWindowViewModel viewModel && viewModel.IsImmersiveDesignerMode)
                RefreshPreviewMetricsAndSurface();
            ApplyResponsiveShellPreset(Bounds.Width);
            ScheduleSettingsSave();
        };

        _autosaveTimer.Interval = AutosaveInterval;
        _autosaveTimer.Tick += AutosaveTimer_Tick;
        _previewFilterRefreshTimer.Interval = TimeSpan.FromMilliseconds(350);
        _previewFilterRefreshTimer.Tick += PreviewFilterRefreshTimer_Tick;
        _designerRenderTimer.Interval = TimeSpan.FromMilliseconds(33);
        _designerRenderTimer.Tick += DesignerRenderTimer_Tick;
        _settingsSaveTimer.Interval = TimeSpan.FromSeconds(1);
        _settingsSaveTimer.Tick += SettingsSaveTimer_Tick;
        _appSettings = _appSettingsService.Load();
        SetZoomPresetSelection(_surfaceZoom);
        UpdateDesignerViewportCursor();
    }

    private MainWindowViewModel VM => _templateDraft ?? (MainWindowViewModel)DataContext!;

    // DesignerSurface owns the visual tree. These compatibility accessors keep
    // the existing, extensively tested interaction implementation intact while
    // it is moved out of MainWindow in small verified slices.
    private ScrollViewer DesignerViewportScrollViewer => DesignerSurface.ViewportScrollViewer;
    private Canvas DesignViewportRoot => DesignerSurface.ViewportRoot;
    private Canvas DesignSurfaceHost => DesignerSurface.SurfaceHost;
    private Border DesignSurfaceTitleBar => DesignerSurface.SurfaceTitleBar;
    private Border DesignSurfaceBorder => DesignerSurface.SurfaceBorder;
    private Canvas GridOverlayCanvas => DesignerSurface.GridOverlay;
    private Canvas GuideOverlayCanvas => DesignerSurface.GuideOverlay;
    private Canvas DesignerCanvas => DesignerSurface.Canvas;
    private Canvas SelectionOverlayCanvas => DesignerSurface.SelectionOverlay;
    private Border DesignResizeHandle => DesignerSurface.ResizeHandle;
    private Border MiniMapHost => DesignerSurface.MiniMap;
    private Canvas MiniMapCanvas => DesignerSurface.MiniMapCanvasControl;
    private TextBlock MiniMapStatusTextBlock => DesignerSurface.MiniMapStatus;
    private ComboBox ZoomPresetComboBox => DesignerSurface.ZoomPreset;
    private ItemsControl PropertyGridCategoriesItemsControl => DesignerPropertyInspector.CategoriesItemsControl;

    private Control? InspectorNativeControl()
    {
        if (VM.SelectedControl is not { } model || !_wrapperByControlId.TryGetValue(model.Id, out var wrapper)
            || !ReferenceEquals(wrapper.Tag, model)) return null;
        return wrapper.GetVisualDescendants().OfType<Control>().FirstOrDefault(c => c.Name == model.Name);
    }

    private void DesignerSurface_DiagnosticReported(object? sender, DesignerSurfaceDiagnosticEventArgs e)
    {
        if (DataContext is not MainWindowViewModel viewModel)
            return;

        viewModel.LogWorkspace(WorkspaceLogLevel.Info, MainWindowViewModel.OutputCategoryGeneral, e.EventName, e.Details);
    }

    private void ApplyResponsiveShellPreset(double width)
    {
        if (_isApplyingAppSettings || DataContext is not MainWindowViewModel viewModel)
            return;

        var breakpoint = width < 1366 ? 2 : width < 1600 ? 1 : 0;
        if (breakpoint == _responsiveShellBreakpoint)
            return;

        _responsiveShellBreakpoint = breakpoint;

        if (breakpoint >= 1)
        {
            viewModel.IsBottomDockOpen = false;
            viewModel.RightDockPanelWidth = Math.Min(viewModel.RightDockPanelWidth, 320);
        }

        if (breakpoint >= 2)
        {
            viewModel.IsLeftDockOpen = false;
            viewModel.IsRightDockOpen = false;
        }
    }

    private IEnumerable<DesignControlModel> GetActiveChildControls(string? parentId)
    {
        return VM.GetChildControlsForDesignerRender(parentId);
    }

    private BindingSourceModel? GetActiveBindingSource(string? bindingSourceId)
    {
        return VM.GetBindingSource(bindingSourceId);
    }

    private IReadOnlyList<BindingSourceModel> GetActiveBindingSources()
    {
        return VM.BindingSources.ToList();
    }

    private void DetachInspectorNavigation()
    {
        if (_attachedViewModel?.PrepareInspectorNavigation == PrepareInspectorNavigation)
            _attachedViewModel.PrepareInspectorNavigation = null;
    }

    private void MainWindow_DataContextChanged(object? sender, EventArgs e)
    {
        _pendingAutosave?.Cancel();
        // Окно живет дольше конкретной ViewModel, поэтому аккуратно переподписываемся,
        // чтобы не держать старый документ в памяти и не получать двойные события.
        if (_attachedViewModel is not null)
        {
            DetachInspectorNavigation();
            _attachedViewModel.DesignerChanged -= ViewModel_DesignerChanged;
            _attachedViewModel.PropertyChanged -= ViewModel_PropertyChanged;
            _attachedViewModel.ExternalEditorCommandRequested -= ViewModel_ExternalEditorCommandRequested;
        }

        _attachedViewModel = DataContext as MainWindowViewModel;

        if (_attachedViewModel is not null)
        {
            _attachedViewModel.PrepareInspectorNavigation = PrepareInspectorNavigation;
            _attachedViewModel.DesignerChanged += ViewModel_DesignerChanged;
            _attachedViewModel.PropertyChanged += ViewModel_PropertyChanged;
            _attachedViewModel.ExternalEditorCommandRequested += ViewModel_ExternalEditorCommandRequested;
            ApplyAppSettingsToViewModel(_attachedViewModel);
            _lastObservedDocumentSessionId = _attachedViewModel.DocumentSessionId;
            UpdateWindowTitle();
            RefreshSimpleInspectorFields(force: true);
        }

        RefreshPreviewMetrics();
        RenderDesigner();
    }

    private static StructureTreeItemModel? GetStructureTreeItem(object? sender)
    {
        return (sender as Control)?.DataContext as StructureTreeItemModel;
    }

    private void StructureSelectButton_Click(object? sender, RoutedEventArgs e)
    {
        if (GetStructureTreeItem(sender)?.Control is { } control)
            VM.SelectSingleControl(control);

        e.Handled = true;
    }

    private void StructureToggleVisibilityButton_Click(object? sender, RoutedEventArgs e)
    {
        if (GetStructureTreeItem(sender)?.Control is { } control)
            VM.ToggleStructureControlVisibility(control);

        e.Handled = true;
    }

    private void StructureToggleLockButton_Click(object? sender, RoutedEventArgs e)
    {
        if (GetStructureTreeItem(sender)?.Control is { } control)
            VM.ToggleStructureControlLock(control);

        e.Handled = true;
    }

    private void StructureDuplicateButton_Click(object? sender, RoutedEventArgs e)
    {
        if (GetStructureTreeItem(sender)?.Control is { } control)
        {
            VM.SelectSingleControl(control);
            VM.TryExecuteEditorCommand(EditorCommandId.Duplicate);
        }

        e.Handled = true;
    }

    private void StructureDeleteButton_Click(object? sender, RoutedEventArgs e)
    {
        if (GetStructureTreeItem(sender)?.Control is { } control)
        {
            VM.SelectSingleControl(control);
            VM.TryExecuteEditorCommand(EditorCommandId.Delete);
        }

        e.Handled = true;
    }

    private void StructureMoveUpButton_Click(object? sender, RoutedEventArgs e)
    {
        if (GetStructureTreeItem(sender)?.Control is { } control)
            VM.MoveStructureControlLayer(control, towardFront: true);

        e.Handled = true;
    }

    private void StructureMoveDownButton_Click(object? sender, RoutedEventArgs e)
    {
        if (GetStructureTreeItem(sender)?.Control is { } control)
            VM.MoveStructureControlLayer(control, towardFront: false);

        e.Handled = true;
    }

    private async void MainWindow_Opened(object? sender, EventArgs e)
    {
        if (_hasCheckedRecoveryOnStartup)
            return;
        _hasCheckedRecoveryOnStartup = true;
        _startupTask = InitializeWorkspaceOnStartupAsync();
        await _startupTask;
    }

    private async void MainWindow_Closing(object? sender, WindowClosingEventArgs e)
    {
        if (_templateDraft != null && !_isCloseConfirmed)
        {
            e.Cancel = true;
            TemplateMessage.Text = "Примените изменения шаблона или закройте редактор кнопкой Отмена.";
            return;
        }
        if (_templateDraft != null) LeaveTemplate();
        if (!_isCloseConfirmed)
        {
            e.Cancel = true;
            if (UsesHostDocumentBuffer && DataContext is MainWindowViewModel)
            {
                if (!await PrepareHostCloseAsync()) return;
                _isCloseConfirmed = true;
            }
            else
            {
                if (!await EnsureUnsavedChangesHandledAsync()) return;
                _isCloseConfirmed = true;
                await SaveAppSettingsNowAsync();
            }

            TryDeleteCurrentRecoveryDraft();
            Close();
            return;
        }

        _autosaveTimer.Stop();
        _previewFilterRefreshTimer.Stop();
        _settingsSaveTimer.Stop();
    }

    private async Task<bool> PrepareHostCloseAsync()
    {
        if (_hostClosePending) return false;
        _hostClosePending = true;
        try
        {
            if (!await EnsureUnsavedChangesHandledAsync()) return false;
            // Discard authorizes only the confirmed revision. Keep a second close
            // from bypassing the check while the settings write is in flight.
            var scope = CaptureDocumentSaveScope();
            var revision = scope.Session.Revision;
            var snapshot = VM.CaptureLiveDocumentSnapshot();
            await SaveAppSettingsNowAsync();
            return IsVisible && CanLeaveHostEditor() && IsSaveDocumentCurrent(scope) && scope.Session.Revision == revision &&
                snapshot == VM.CaptureLiveDocumentSnapshot();
        }
        finally { _hostClosePending = false; }
    }

    /// <summary>
    /// Allows an external process host to close this window without invoking the standalone
    /// unsaved-changes workflow. The external host never owns or writes the user document.
    /// </summary>
    public void CloseForExternalHost()
    {
        _isCloseConfirmed = true;
        StopWindowTimers();
        Close();
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not MainWindowViewModel viewModel)
            return;
        // A second active field can block the previous commit's timer tick.
        // Escape ends that edit without publishing another DesignerChanged.
        if (e.PropertyName == nameof(MainWindowViewModel.IsPropertyEditorFocused) && !viewModel.IsPropertyEditorFocused &&
            _hasPendingAuthoredDesignerChange && !_isDesignerRenderScheduled &&
            _scheduledDesignerRenderSessionId == viewModel.DocumentSessionId)
            ScheduleDesignerRender();

        if (e.PropertyName is nameof(MainWindowViewModel.SelectedControl) or nameof(MainWindowViewModel.DocumentSessionId)
            or nameof(MainWindowViewModel.ActiveAxamlCapabilityReport) or nameof(MainWindowViewModel.SelectedControlSummary))
            RefreshNativePreviewContext();

        if (e.PropertyName is nameof(MainWindowViewModel.SelectedLayoutGridRow) or nameof(MainWindowViewModel.SelectedLayoutGridColumn) or nameof(MainWindowViewModel.SelectedGridTrackIsRow))
        {
            // Selection also rebinds the grid ruler. Definition edits still raise DesignerChanged.
            if (!IsGridEditorPointerInteraction) ScheduleDesignerRender(selectionOnly: true);
        }
        if (e.PropertyName == nameof(MainWindowViewModel.IsBusy))
            LogStartupEvent("BUSY_STATE_CHANGED");

        if (e.PropertyName == nameof(MainWindowViewModel.IsUserPreviewMode))
        {
            ResetInteractiveRuntimePreviewState();

            RenderDesigner();
            return;
        }

        if (e.PropertyName == nameof(MainWindowViewModel.CurrentDocumentDisplayName)
            || e.PropertyName == nameof(MainWindowViewModel.HasUnsavedChanges))
        {
            UpdateWindowTitle();
        }

        if (e.PropertyName == nameof(MainWindowViewModel.PropertiesTabRefreshVersion))
        {
            RefreshPropertiesTabContentVisual(viewModel, "PropertiesTabRefreshVersion");
        }

        var isSimpleInspectorVisible = SimpleInspectorScrollViewer?.IsVisible == true;
        if (isSimpleInspectorVisible
            && (e.PropertyName == nameof(MainWindowViewModel.SelectedControl)
                || e.PropertyName == nameof(MainWindowViewModel.DocumentSessionId)))
        {
            RefreshSimpleInspectorFields(force: true);
        }
        else if (isSimpleInspectorVisible
            && e.PropertyName == nameof(MainWindowViewModel.SelectedControlSummary))
        {
            RefreshSimpleInspectorFields(force: false);
        }

        if (e.PropertyName == nameof(MainWindowViewModel.IsCommandPaletteOpen)
            && viewModel.IsCommandPaletteOpen)
        {
            Dispatcher.UIThread.Post(() =>
            {
                CommandPaletteSearchTextBox.Focus();
                CommandPaletteSearchTextBox.SelectAll();
            }, DispatcherPriority.Background);
        }

        if (IsSessionProperty(e.PropertyName) || IsExportSettingsProperty(e.PropertyName))
            ScheduleSettingsSave();

        if (e.PropertyName != nameof(MainWindowViewModel.DocumentSessionId))
            return;

        if (string.Equals(_lastObservedDocumentSessionId, viewModel.DocumentSessionId, StringComparison.Ordinal))
            return;

        _pendingAutosave?.Cancel();
        _lastObservedDocumentSessionId = viewModel.DocumentSessionId;
        ResetDocumentVisualState(viewModel.DocumentSessionId);
        RenderDesigner();

        if (!_hasCheckedRecoveryOnStartup || _suppressRecoverySessionChangeHandling)
            return;

        if (!viewModel.HasUnsavedWorkspaceChanges)
        {
            if (TryDeleteCurrentRecoveryDraft())
                viewModel.AutosaveStatusText = "Черновик очищен для новой сессии.";
        }
    }

    private async void ViewModel_ExternalEditorCommandRequested(EditorCommandId id)
    {
        switch (id)
        {
            case EditorCommandId.New:
                NewDocumentButton_Click(this, new RoutedEventArgs());
                break;
            case EditorCommandId.Open:
                OpenDocumentButton_Click(this, new RoutedEventArgs());
                break;
            case EditorCommandId.OpenProject:
                OpenDocumentButton_Click(this, new RoutedEventArgs());
                break;
            case EditorCommandId.Save:
                SaveDocumentButton_Click(this, new RoutedEventArgs());
                break;
            case EditorCommandId.SaveProject:
                SaveDocumentButton_Click(this, new RoutedEventArgs());
                break;
            case EditorCommandId.SaveAs:
                SaveDocumentAsButton_Click(this, new RoutedEventArgs());
                break;
            case EditorCommandId.AddAsset:
                await ImportProjectAssetAsync();
                break;
            case EditorCommandId.RecentFiles:
                VM.StatusText = "Recent files are available from the toolbar flyout.";
                break;
            case EditorCommandId.RestoreAutosave:
                await CheckRecoveryOnStartupAsync();
                break;
            case EditorCommandId.TogglePreviewMode:
                await LaunchPreviewAsync();
                break;
            case EditorCommandId.OpenHelp:
            case EditorCommandId.OpenQuickStart:
            case EditorCommandId.OpenPluginSdkDocs:
                OpenHelpWindow();
                break;
            case EditorCommandId.OpenColumnEditor:
                OpenDataGridColumnEditorButton_Click(this, new RoutedEventArgs());
                break;
            case EditorCommandId.CopyCurrentGeneratedFile:
                await CopyCurrentGeneratedFileAsync();
                break;
            case EditorCommandId.ValidateExportBuild:
                await ValidateExportBuildAsync();
                break;
            case EditorCommandId.ExportToProject:
                await ExportToProjectAsync();
                break;
            case EditorCommandId.ExportAsZip:
                await ExportAsZipAsync();
                break;
            case EditorCommandId.OpenValidationFolder:
                OpenValidationFolder();
                break;
            case EditorCommandId.CopyXaml:
                await CopyGeneratedXamlAsync();
                break;
            case EditorCommandId.CopyCSharp:
                await CopyGeneratedCSharpAsync();
                break;
            case EditorCommandId.ZoomIn:
                SetSurfaceZoom(GetAdjacentSurfaceZoom(zoomIn: true));
                break;
            case EditorCommandId.ZoomOut:
                SetSurfaceZoom(GetAdjacentSurfaceZoom(zoomIn: false));
                break;
            case EditorCommandId.Zoom100:
                SetSurfaceZoom(1.0);
                break;
            case EditorCommandId.FitToScreen:
                FitSurfaceToViewport();
                break;
            case EditorCommandId.RunSmokeTests:
                await RunSmokeTestsAsync();
                break;
            case EditorCommandId.ReopenLastWorkspace:
                await TryRestoreLastSessionDocumentAsync(ignoreSetting: true);
                break;
            case EditorCommandId.ResetInteractionState:
                ResetInteractionState("ExternalCommand");
                break;
        }
    }

    private async Task RunSmokeTestsAsync()
    {
        var scriptPath = System.IO.Path.Combine(_hostServices.Paths.ApplicationBaseDirectory, "smoke-tests", "run-smoke-tests.ps1");
        if (!_hostServices.FileSystem.FileExists(scriptPath))
            scriptPath = System.IO.Path.Combine(Directory.GetCurrentDirectory(), "smoke-tests", "run-smoke-tests.ps1");

        if (!_hostServices.FileSystem.FileExists(scriptPath))
        {
            const string message = "Smoke test script was not found.";
            VM.StatusText = message;
            VM.LogWorkspace(WorkspaceLogLevel.Error, MainWindowViewModel.OutputCategorySmokeTests, message);
            VM.ShowWorkspaceToast(WorkspaceToastLevel.Error, "Smoke tests unavailable", message, isPersistent: true);
            return;
        }

        var task = VM.StartWorkspaceTask("Running smoke tests", scriptPath, 0);
        VM.OpenOutputPanelCommand.Execute(null);
        VM.LogWorkspace(WorkspaceLogLevel.Info, MainWindowViewModel.OutputCategorySmokeTests, "Smoke tests started.", scriptPath);

        try
        {
            var processStartInfo = new ProcessStartInfo
            {
                FileName = "powershell",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\"",
                WorkingDirectory = Directory.GetCurrentDirectory(),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            using var process = new Process { StartInfo = processStartInfo, EnableRaisingEvents = true };
            process.OutputDataReceived += (_, args) =>
            {
                if (string.IsNullOrWhiteSpace(args.Data))
                    return;

                Dispatcher.UIThread.Post(() =>
                {
                    VM.LogWorkspace(
                        args.Data.Contains("FAIL", StringComparison.OrdinalIgnoreCase) ? WorkspaceLogLevel.Error : WorkspaceLogLevel.Info,
                        MainWindowViewModel.OutputCategorySmokeTests,
                        args.Data);
                });
            };
            process.ErrorDataReceived += (_, args) =>
            {
                if (string.IsNullOrWhiteSpace(args.Data))
                    return;

                Dispatcher.UIThread.Post(() =>
                    VM.LogWorkspace(WorkspaceLogLevel.Error, MainWindowViewModel.OutputCategorySmokeTests, args.Data));
            };

            if (!process.Start())
                throw new InvalidOperationException("Could not start smoke tests process.");

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            VM.ReportWorkspaceTask(task, 20, "Building generated projects");
            await process.WaitForExitAsync();

            if (process.ExitCode == 0)
            {
                VM.CompleteWorkspaceTask(task, "Smoke tests passed");
                VM.StatusText = "Smoke tests passed.";
                VM.ShowWorkspaceToast(WorkspaceToastLevel.Success, "Smoke tests passed");
            }
            else
            {
                VM.FailWorkspaceTask(task, $"Exit code {process.ExitCode}");
                VM.StatusText = $"Smoke tests failed: exit code {process.ExitCode}";
                VM.ShowWorkspaceToast(WorkspaceToastLevel.Error, "Smoke tests failed", VM.StatusText, isPersistent: true);
            }
        }
        catch (Exception ex)
        {
            VM.FailWorkspaceTask(task, ex.Message);
            VM.StatusText = $"Smoke tests failed: {ex.Message}";
            VM.ShowWorkspaceToast(WorkspaceToastLevel.Error, "Smoke tests failed", ex.Message, isPersistent: true);
        }
    }

    private async Task CopyGeneratedXamlAsync()
    {
        VM.GenerateXamlCommand.Execute(null);
        await CopyTextToClipboardAsync(VM.GeneratedXaml, "XAML copied. Install required NuGet packages when the checklist asks for them.");
        VM.LogWorkspace(WorkspaceLogLevel.Success, MainWindowViewModel.OutputCategoryExport, "XAML copied to clipboard.");
        VM.ShowWorkspaceToast(WorkspaceToastLevel.Success, "XAML copied");
    }

    private async Task CopyGeneratedCSharpAsync()
    {
        VM.GenerateXamlCommand.Execute(null);
        await CopyTextToClipboardAsync(VM.GeneratedCSharp, "C# copied. Check the generated namespace in the target project.");
        VM.LogWorkspace(WorkspaceLogLevel.Success, MainWindowViewModel.OutputCategoryExport, "C# copied to clipboard.");
        VM.ShowWorkspaceToast(WorkspaceToastLevel.Success, "C# copied");
    }

    private async Task CopyCurrentGeneratedFileAsync()
    {
        var file = VM.SelectedGeneratedFile;
        if (file is null)
        {
            VM.StatusText = "Select a generated file first.";
            return;
        }

        await CopyTextToClipboardAsync(file.Content, $"{file.Path} copied.");
        VM.LogWorkspace(WorkspaceLogLevel.Success, MainWindowViewModel.OutputCategoryExport, $"Copied generated file: {file.Path}");
    }

    private async Task ValidateExportBuildAsync()
    {
        VM.OpenOutputPanelCommand.Execute(null);
        var task = VM.StartWorkspaceTask("Validate export build", "Temporary Avalonia project", 0);
        var artifactsRoot = System.IO.Path.Combine(Directory.GetCurrentDirectory(), "artifacts", "export-validation");

        try
        {
            var result = await VM.ValidateCurrentExportBuildAsync(
                artifactsRoot,
                message =>
                {
                    Dispatcher.UIThread.Post(() =>
                        VM.LogWorkspace(WorkspaceLogLevel.Info, MainWindowViewModel.OutputCategoryExport, message));
                    return Task.CompletedTask;
                });

            if (result.Status == ExportBuildValidationStatus.Passed)
            {
                VM.CompleteWorkspaceTask(task, "Build passed");
                VM.StatusText = $"Export build passed: {result.ProjectPath}";
                VM.ShowWorkspaceToast(WorkspaceToastLevel.Success, "Build passed", result.ProjectPath);
                VM.LogWorkspace(
                    WorkspaceLogLevel.Success,
                    MainWindowViewModel.OutputCategoryExport,
                    "Export build validation passed.",
                    BuildValidationDetails(result));
            }
            else
            {
                VM.FailWorkspaceTask(task, $"Exit code {result.ExitCode}");
                VM.StatusText = $"Export build failed: exit code {result.ExitCode}";
                VM.ShowWorkspaceToast(WorkspaceToastLevel.Error, "Build failed", VM.StatusText, isPersistent: true);
                VM.LogWorkspace(
                    WorkspaceLogLevel.Error,
                    MainWindowViewModel.OutputCategoryExport,
                    "Export build validation failed.",
                    BuildValidationDetails(result));
            }
        }
        catch (Exception ex)
        {
            VM.FailWorkspaceTask(task, ex.Message);
            VM.StatusText = $"Export build validation failed: {ex.Message}";
            VM.ShowWorkspaceToast(WorkspaceToastLevel.Error, "Build validation failed", ex.Message, isPersistent: true);
            VM.LogWorkspace(WorkspaceLogLevel.Error, MainWindowViewModel.OutputCategoryExport, "Build validation failed.", ex.Message);
        }
    }

    private static string BuildValidationDetails(ExportBuildValidationResult result)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(result.StepSummary))
            parts.Add(result.StepSummary);
        if (!string.IsNullOrWhiteSpace(result.DetailedLogPath))
            parts.Add($"Detailed log: {result.DetailedLogPath}");
        if (!string.IsNullOrWhiteSpace(result.Output))
            parts.Add(result.Output);

        return string.Join(Environment.NewLine, parts);
    }

    private async Task ExportToProjectAsync()
    {
        string? targetPath;
        try
        {
            VM.LogWorkspace(WorkspaceLogLevel.Info, MainWindowViewModel.OutputCategoryDiagnostics, "HOST_FILE_PICKER_REQUEST", "operation=ExportProjectFolder");
            targetPath = await _hostServices.FilePicker.SelectFolderAsync("Export generated files to Avalonia project");
            VM.LogWorkspace(WorkspaceLogLevel.Info, MainWindowViewModel.OutputCategoryDiagnostics, "HOST_FILE_PICKER_RESULT", $"operation=ExportProjectFolder; selected={!string.IsNullOrWhiteSpace(targetPath)}");
        }
        catch (Exception ex)
        {
            VM.StatusText = $"Folder picker is unavailable in this environment: {ex.Message}";
            return;
        }

        if (string.IsNullOrWhiteSpace(targetPath))
            return;

        if (!await ConfirmExportToProjectAsync(targetPath))
        {
            VM.StatusText = "Export to project cancelled.";
            return;
        }

        VM.OpenOutputPanelCommand.Execute(null);
        var task = VM.StartWorkspaceTask("Export to project", targetPath, 0);
        try
        {
            await VM.ExportCurrentResultToProjectAsync(
                targetPath,
                message =>
                {
                    Dispatcher.UIThread.Post(() =>
                        VM.LogWorkspace(WorkspaceLogLevel.Info, MainWindowViewModel.OutputCategoryExport, message));
                    return Task.CompletedTask;
                });
            VM.CompleteWorkspaceTask(task, "Export completed");
            VM.StatusText = $"Generated files exported: {targetPath}";
            VM.ShowWorkspaceToast(WorkspaceToastLevel.Success, "Export completed", targetPath);
            VM.LogWorkspace(WorkspaceLogLevel.Success, MainWindowViewModel.OutputCategoryExport, "Export to project completed.", targetPath);
        }
        catch (Exception ex)
        {
            VM.FailWorkspaceTask(task, ex.Message);
            VM.StatusText = $"Export to project failed: {ex.Message}";
            VM.ShowWorkspaceToast(WorkspaceToastLevel.Error, "Export failed", ex.Message, isPersistent: true);
            VM.LogWorkspace(WorkspaceLogLevel.Error, MainWindowViewModel.OutputCategoryExport, "Export to project failed.", ex.Message);
        }
    }

    private async Task ExportAsZipAsync()
    {
        string? zipPath;
        try
        {
            VM.LogWorkspace(WorkspaceLogLevel.Info, MainWindowViewModel.OutputCategoryDiagnostics, "HOST_FILE_PICKER_REQUEST", "operation=ExportZip");
            var file = await _hostServices.FilePicker.SaveFileAsync(new DesignerSaveFilePickerOptions(
                "Export generated files as ZIP",
                "avalonia-generated-export.zip",
                "zip",
                new[] { ZipFileType }));
            zipPath = file?.LocalPath;
            VM.LogWorkspace(WorkspaceLogLevel.Info, MainWindowViewModel.OutputCategoryDiagnostics, "HOST_FILE_PICKER_RESULT", $"operation=ExportZip; selected={!string.IsNullOrWhiteSpace(zipPath)}");
        }
        catch (Exception ex)
        {
            VM.StatusText = $"ZIP export is unavailable in this environment: {ex.Message}";
            return;
        }

        if (string.IsNullOrWhiteSpace(zipPath))
            return;

        var task = VM.StartWorkspaceTask("Export ZIP", zipPath, 0);
        try
        {
            await VM.ExportCurrentResultAsZipAsync(zipPath);
            VM.CompleteWorkspaceTask(task, "ZIP exported");
            VM.StatusText = $"ZIP exported: {zipPath}";
            VM.ShowWorkspaceToast(WorkspaceToastLevel.Success, "ZIP exported", zipPath);
            VM.LogWorkspace(WorkspaceLogLevel.Success, MainWindowViewModel.OutputCategoryExport, "ZIP export completed.", $"{zipPath}\nIncluded generated files, README.generated.md, required-packages.txt and export-diagnostics.txt.");
        }
        catch (Exception ex)
        {
            VM.FailWorkspaceTask(task, ex.Message);
            VM.StatusText = $"ZIP export failed: {ex.Message}";
            VM.ShowWorkspaceToast(WorkspaceToastLevel.Error, "ZIP export failed", ex.Message, isPersistent: true);
            VM.LogWorkspace(WorkspaceLogLevel.Error, MainWindowViewModel.OutputCategoryExport, "ZIP export failed.", ex.Message);
        }
    }

    private async void OpenValidationFolder()
    {
        var folder = VM.CurrentExportBuildValidation.ProjectPath;
        if (string.IsNullOrWhiteSpace(folder) || !_hostServices.FileSystem.DirectoryExists(folder))
        {
            VM.StatusText = "Run Validate build first.";
            VM.ShowWorkspaceToast(WorkspaceToastLevel.Warning, "Validation folder is unavailable", VM.StatusText);
            return;
        }

        try
        {
            VM.LogWorkspace(WorkspaceLogLevel.Info, MainWindowViewModel.OutputCategoryDiagnostics, "HOST_SERVICE_CALL", "service=ExternalLauncher; operation=OpenFolder");
            await _hostServices.ExternalLauncher.OpenFolderAsync(folder);
            VM.LogWorkspace(WorkspaceLogLevel.Info, MainWindowViewModel.OutputCategoryExport, "Opened validation folder.", folder);
        }
        catch (Exception ex)
        {
            VM.StatusText = $"Could not open validation folder: {ex.Message}";
            VM.ShowWorkspaceToast(WorkspaceToastLevel.Error, "Could not open validation folder", ex.Message, isPersistent: true);
        }
    }

    private async void CopyBuildLogsButton_Click(object? sender, RoutedEventArgs e)
    {
        var logText = await ReadCurrentBuildLogTextAsync();
        if (string.IsNullOrWhiteSpace(logText))
        {
            VM.StatusText = "Run Validate Build first.";
            VM.ShowWorkspaceToast(WorkspaceToastLevel.Warning, "Build logs unavailable", VM.StatusText);
            return;
        }

        await CopyTextToClipboardAsync(logText, "Build logs copied.");
        VM.LogWorkspace(WorkspaceLogLevel.Success, MainWindowViewModel.OutputCategoryExport, "Build logs copied.");
    }

    private async void OpenBuildLogsFolderButton_Click(object? sender, RoutedEventArgs e)
    {
        var path = VM.CurrentExportBuildValidation.DetailedLogPath;
        var folder = _hostServices.FileSystem.FileExists(path)
            ? System.IO.Path.GetDirectoryName(path)
            : VM.CurrentExportBuildValidation.ProjectPath;

        if (string.IsNullOrWhiteSpace(folder) || !_hostServices.FileSystem.DirectoryExists(folder))
        {
            VM.StatusText = "Run Validate Build first.";
            VM.ShowWorkspaceToast(WorkspaceToastLevel.Warning, "Build logs folder is unavailable", VM.StatusText);
            return;
        }

        try
        {
            VM.LogWorkspace(WorkspaceLogLevel.Info, MainWindowViewModel.OutputCategoryDiagnostics, "HOST_SERVICE_CALL", "service=ExternalLauncher; operation=OpenFolder");
            await _hostServices.ExternalLauncher.OpenFolderAsync(folder);
            VM.LogWorkspace(WorkspaceLogLevel.Info, MainWindowViewModel.OutputCategoryExport, "Opened build logs folder.", folder);
        }
        catch (Exception ex)
        {
            VM.StatusText = $"Could not open build logs folder: {ex.Message}";
            VM.ShowWorkspaceToast(WorkspaceToastLevel.Error, "Could not open build logs folder", ex.Message, isPersistent: true);
        }
    }

    private async Task<string> ReadCurrentBuildLogTextAsync()
    {
        var path = VM.CurrentExportBuildValidation.DetailedLogPath;
        if (!string.IsNullOrWhiteSpace(path) && _hostServices.FileSystem.FileExists(path))
            return await _hostServices.FileSystem.ReadAllTextAsync(path);

        return VM.CurrentExportBuildValidation.Output;
    }

    private async void CopyOutputLogsButton_Click(object? sender, RoutedEventArgs e)
    {
        var text = string.Join(
            Environment.NewLine,
            VM.OutputEntries
                .Reverse()
                .Select(entry =>
                {
                    var details = string.IsNullOrWhiteSpace(entry.Details) ? "" : $" | {entry.Details.ReplaceLineEndings(" ")}";
                    return $"[{entry.TimestampUtc:O}] [{entry.Level}] [{entry.Category}] {entry.Message}{details}";
                }));

        if (string.IsNullOrWhiteSpace(text))
        {
            VM.StatusText = "Output is empty.";
            VM.ShowWorkspaceToast(WorkspaceToastLevel.Warning, "Output is empty");
            return;
        }

        await CopyTextToClipboardAsync(text, "Output logs copied.");
        VM.LogWorkspace(WorkspaceLogLevel.Success, MainWindowViewModel.OutputCategoryGeneral, "Output logs copied.");
    }

    private async void OpenLogsFolderButton_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var folder = string.IsNullOrWhiteSpace(VM.LogsFolderPath)
                ? _hostServices.Paths.LogsDirectory
                : VM.LogsFolderPath;
            _hostServices.FileSystem.CreateDirectory(folder);
            VM.LogWorkspace(WorkspaceLogLevel.Info, MainWindowViewModel.OutputCategoryDiagnostics, "HOST_PATH_RESOLVED", "path=LogsDirectory");
            await _hostServices.ExternalLauncher.OpenFolderAsync(folder);
            VM.LogWorkspace(WorkspaceLogLevel.Info, MainWindowViewModel.OutputCategoryGeneral, "Opened logs folder.", folder);
        }
        catch (Exception ex)
        {
            VM.StatusText = $"Could not open logs folder: {ex.Message}";
            VM.ShowWorkspaceToast(WorkspaceToastLevel.Error, "Could not open logs folder", ex.Message, isPersistent: true);
        }
    }

    private async Task<bool> ConfirmExportToProjectAsync(string targetPath)
    {
        var existingFiles = VM.GeneratedFiles
            .Select(file => System.IO.Path.Combine(targetPath, file.Path.Replace('/', System.IO.Path.DirectorySeparatorChar)))
            .Where(File.Exists)
            .Select(System.IO.Path.GetFileName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var filesText = VM.GeneratedFiles.Count == 0
            ? "No generated files yet. The export will refresh first."
            : $"{VM.GeneratedFiles.Count} generated files will be written.";
        var packagesText = VM.RequiredPackages.Count == 0
            ? "No additional packages required."
            : $"{VM.RequiredPackages.Count} package(s) required. Commands will be written to required-packages.txt.";
        var overwriteText = existingFiles.Count == 0
            ? "No generated files with the same names were found in the selected folder."
            : $"Overwrite warning: {string.Join(", ", existingFiles.Take(5))}{(existingFiles.Count > 5 ? "..." : "")}";

        var dialog = new Window
        {
            Title = "Export to Avalonia project",
            Width = 520,
            Height = 340,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false
        };

        var exportButton = new Button
        {
            Content = "Export",
            MinWidth = 110,
            Classes = { "export-primary" }
        };
        var cancelButton = new Button
        {
            Content = "Cancel",
            MinWidth = 100,
            Classes = { "export-secondary" }
        };

        exportButton.Click += (_, _) => dialog.Close(true);
        cancelButton.Click += (_, _) => dialog.Close(false);

        dialog.Content = new Border
        {
            Padding = new Thickness(18),
            Background = Brushes.White,
            Child = new Grid
            {
                RowDefinitions = new RowDefinitions("Auto,*,Auto"),
                Children =
                {
                    new StackPanel
                    {
                        Spacing = 6,
                        Children =
                        {
                            new TextBlock
                            {
                                Text = "Export generated files?",
                                FontSize = 18,
                                FontWeight = FontWeight.Bold
                            },
                            new TextBlock
                            {
                                Text = targetPath,
                                Foreground = Brushes.SlateGray,
                                TextWrapping = TextWrapping.Wrap
                            }
                        }
                    },
                    new Border
                    {
                        [Grid.RowProperty] = 1,
                        Margin = new Thickness(0, 16, 0, 16),
                        Padding = new Thickness(12),
                        Background = new SolidColorBrush(Color.Parse("#F8FAFC")),
                        BorderBrush = new SolidColorBrush(Color.Parse("#D7E2EE")),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(12),
                        Child = new StackPanel
                        {
                            Spacing = 8,
                            Children =
                            {
                                new TextBlock { Text = filesText, TextWrapping = TextWrapping.Wrap },
                                new TextBlock { Text = packagesText, TextWrapping = TextWrapping.Wrap },
                                new TextBlock
                                {
                                    Text = overwriteText,
                                    TextWrapping = TextWrapping.Wrap,
                                    Foreground = existingFiles.Count == 0
                                        ? Brushes.SlateGray
                                        : new SolidColorBrush(Color.Parse("#B45309")),
                                    FontWeight = existingFiles.Count == 0 ? FontWeight.Normal : FontWeight.SemiBold
                                },
                                new TextBlock
                                {
                                    Text = "Files are written directly to the selected folder. Build validation can be run after export.",
                                    Foreground = Brushes.SlateGray,
                                    TextWrapping = TextWrapping.Wrap
                                }
                            }
                        }
                    },
                    new StackPanel
                    {
                        [Grid.RowProperty] = 2,
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { cancelButton, exportButton }
                    }
                }
            }
        };

        return await dialog.ShowDialog<bool>(this);
    }

    private void FitSurfaceToViewport()
    {
        var chromeHeight = VM.FormHasSystemDecorations ? DesignPreviewChromeHeight : 0;
        var targetWidth = Math.Max(1, VM.PreviewFormWidth);
        var targetHeight = Math.Max(1, VM.PreviewFormHeight + chromeHeight);
        var viewportWidth = Math.Max(1, DesignerViewportScrollViewer.Viewport.Width - 48);
        var viewportHeight = Math.Max(1, DesignerViewportScrollViewer.Viewport.Height - 48);
        var zoom = Math.Clamp(Math.Min(viewportWidth / targetWidth, viewportHeight / targetHeight), 0.25, 2.0);

        SetSurfaceZoom(zoom);
        DesignerViewportScrollViewer.Offset = ClampViewportOffset(new Vector(0, 0));
    }

    private void ResetInteractiveRuntimePreviewState()
    {
        _previewFilterRefreshTimer.Stop();
        _sqlPreviewRowsLoading.Clear();
        _previewRowsBySourceKey.Clear();
        InvalidateNativePreviewContent();

        if (DataContext is MainWindowViewModel viewModel)
            viewModel.ClearPreviewRuntimeDiagnostics();
    }

    private void ResetDocumentVisualState(string sessionId)
    {
        CancelDesignerInteraction("document-changed", false);
        _designerRenderTimer.Stop();
        _isDesignerRenderScheduled = false;
        _scheduledDesignerRenderSessionId = sessionId;
        _dragGestureSessionId = string.Empty;
        _resizeGestureSessionId = string.Empty;

        _isDragging = false;
        _isMarqueeSelecting = false;
        _isMarqueeAdditive = false;
        _isMarqueeToggle = false;
        _isResizing = false;
        _isResizingGridColumn = false;
        _isResizingDesignSurface = false;
        _draggedBorder = null;
        _draggedModel = null;
        _resizingModel = null;
        _highlightedContainerId = string.Empty;
        _dragSelectionRoots.Clear();
        _marqueeBaseSelection.Clear();
        _dragRootStartPositions.Clear();
        ClearSnapCandidateSnapshot();
        _wrapperByControlId.Clear();
        _nativeContentKeys.Clear();

        GuideOverlayCanvas.Children.Clear();
        SelectionOverlayCanvas.Children.Clear();
        DesignerCanvas.Children.Clear();
        MiniMapCanvas.Children.Clear();
        ResetInteractiveRuntimePreviewState();

        if (DataContext is MainWindowViewModel viewModel)
            viewModel.RecordCanvasRenderStats(0, 0, $"ResetDocumentVisualState:{sessionId}");
    }

    private string CaptureViewInteractionState()
    {
        return
            $"viewFlags=drag:{_isDragging}, resizing:{_isResizing}, gridResize:{_isResizingGridColumn}, designResize:{_isResizingDesignSurface}, " +
            $"marquee:{_isMarqueeSelecting}, marqueeAdd:{_isMarqueeAdditive}, marqueeToggle:{_isMarqueeToggle}, panning:{_isPanningViewport}, miniMap:{_isMiniMapDraggingViewport}, " +
            $"leftResize:{_isResizingLeftDockPanel}, rightResize:{_isResizingRightDockPanel}, diagnosticsResize:{_isResizingDiagnosticsPane}, " +
            $"applyingText:{_isApplyingTextChanges}, inlineEditor:{_inlineCanvasEditor is not null}, closingInline:{_isClosingInlineCanvasEditor}, " +
            $"renderScheduled:{_isDesignerRenderScheduled}, renderSession:{_scheduledDesignerRenderSessionId}, dragSession:{_dragGestureSessionId}, resizeSession:{_resizeGestureSessionId}, " +
            $"dragged={_draggedModel?.Name ?? "-"}:{_draggedModel?.Id ?? "-"}, resizingModel={_resizingModel?.Name ?? "-"}:{_resizingModel?.Id ?? "-"}, " +
            $"dragRoots={_dragSelectionRoots.Count}, wrappers={_wrapperByControlId.Count}, highlightedContainer={_highlightedContainerId}";
    }

    private void DumpInteractionState(string reason)
    {
        VM.DumpInteractionState(reason, CaptureViewInteractionState());
    }

    private string GetFocusedElementDebugName()
    {
        try
        {
            var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
            return focused is Control control
                ? $"{control.GetType().Name}:{control.Name ?? "-"}"
                : focused?.GetType().Name ?? "-";
        }
        catch
        {
            return "-";
        }
    }

    private static string DescribeInputElement(object? value)
    {
        return value switch
        {
            Control control => $"{control.GetType().Name}:{control.Name ?? "-"}:{control.DataContext?.GetType().Name ?? "-"}",
            null => "-",
            _ => value.GetType().Name
        };
    }

    private void TraceInspectorInput(string eventName, object? sender, RoutedEventArgs e)
    {
        var details =
            $"sender={DescribeInputElement(sender)}; source={DescribeInputElement(e.Source)}; " +
            $"handled={e.Handled}; activeDocument={VM.ActiveDocumentId}; selected={VM.SelectedControl?.Name ?? "-"}:{VM.SelectedControl?.Id ?? "-"}";
        Debug.WriteLine($"[InspectorInput] {eventName}; {details}; focused={GetFocusedElementDebugName()}; {CaptureViewInteractionState()}");
        VM.AddInteractionTrace(eventName, details, GetFocusedElementDebugName(), CaptureViewInteractionState());
    }

    private void TraceInspectorInput(string eventName, object? sender, EventArgs e)
    {
        var details =
            $"sender={DescribeInputElement(sender)}; event={e.GetType().Name}; " +
            $"activeDocument={VM.ActiveDocumentId}; selected={VM.SelectedControl?.Name ?? "-"}:{VM.SelectedControl?.Id ?? "-"}";
        Debug.WriteLine($"[InspectorInput] {eventName}; {details}; focused={GetFocusedElementDebugName()}; {CaptureViewInteractionState()}");
        VM.AddInteractionTrace(eventName, details, GetFocusedElementDebugName(), CaptureViewInteractionState());
    }

    private bool IsInsideRightInspector(object? source)
    {
        if (source is not Visual visual)
            return false;

        return ReferenceEquals(visual, RightDockPanel)
            || visual.GetVisualAncestors().Any(ancestor => ReferenceEquals(ancestor, RightDockPanel));
    }

    private void RightInspector_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsInsideRightInspector(e.Source))
            return;

        TraceInspectorInput("RIGHT_INSPECTOR_POINTER_PRESSED_STOP_BUBBLE", sender, e);
        CancelDesignerInteraction("inspector-press");
        e.Handled = true;
    }

    private void RightInspector_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!IsInsideRightInspector(e.Source))
            return;

        TraceInspectorInput("RIGHT_INSPECTOR_POINTER_RELEASED_STOP_BUBBLE", sender, e);
        e.Handled = true;
    }

    private void ResetInteractionState(string reason)
    {
        CancelDesignerInteraction(reason, false);
        DumpInteractionState($"BeforeResetInteractionState:{reason}");

        _designerRenderTimer.Stop();
        _isDesignerRenderScheduled = false;
        _scheduledDesignerRenderSessionId = VM.DocumentSessionId;
        _isDragging = false;
        _isMarqueeSelecting = false;
        _isMarqueeAdditive = false;
        _isMarqueeToggle = false;
        _isPanningViewport = false;
        _isMiniMapDraggingViewport = false;
        _isResizing = false;
        _isResizingDiagnosticsPane = false;
        _isResizingLeftDockPanel = false;
        _isResizingRightDockPanel = false;
        _isResizingGridColumn = false;
        _isResizingDesignSurface = false;
        _isSpacePanGesture = false;
        _isApplyingTextChanges = false;
        _dragGestureSessionId = string.Empty;
        _resizeGestureSessionId = string.Empty;
        _draggedBorder = null;
        _draggedModel = null;
        _resizingModel = null;
        _dragSelectionRoots.Clear();
        _dragRootStartPositions.Clear();
        _marqueeBaseSelection.Clear();
        ClearSnapCandidateSnapshot();
        ClearGuideOverlay();
        ClearSelectionOverlay();
        CloseInlineCanvasEditor(commitChanges: true);

        VM.ResetInteractionStateFromShell(reason);
        ResetDocumentVisualState(VM.DocumentSessionId);
        RenderDesigner();
        DumpInteractionState($"AfterResetInteractionState:{reason}");
    }

    private void UpdateWindowTitle()
    {
        if (DataContext is MainWindowViewModel viewModel)
            Title = $"{viewModel.CurrentDocumentDisplayName} - Конструктор форм Avalonia · Beta 0.1";
    }

    private void ApplyAppSettingsToViewModel(MainWindowViewModel viewModel)
    {
        _isApplyingAppSettings = true;
        try
        {
            viewModel.ApplyAppSettings(_appSettings);
        }
        finally
        {
            _isApplyingAppSettings = false;
        }

        if (!string.IsNullOrWhiteSpace(_appSettingsService.LastError))
            viewModel.StatusText = $"Настройки приложения сброшены: {_appSettingsService.LastError}";
    }

    private void ApplySessionWindowState(SessionStateModel session)
    {
        try
        {
            if (session.WindowWidth >= 900)
                Width = session.WindowWidth;
            if (session.WindowHeight >= 640)
                Height = session.WindowHeight;
            if (session.WindowX != 0 || session.WindowY != 0)
                Position = new PixelPoint(session.WindowX, session.WindowY);
            if (Enum.TryParse<WindowState>(session.WindowState, out var state))
                WindowState = state;
        }
        catch
        {
            // Broken session geometry should never block startup.
        }
    }

    private void ApplySessionViewportState(SessionStateModel session)
    {
        if (session.SurfaceZoom > 0)
            SetSurfaceZoom(Math.Clamp(session.SurfaceZoom, 0.25, 2.0));

        Dispatcher.UIThread.Post(() =>
        {
            DesignerViewportScrollViewer.Offset = new Vector(
                Math.Max(0, session.ViewportOffsetX),
                Math.Max(0, session.ViewportOffsetY));

            if (!string.IsNullOrWhiteSpace(session.SelectedControlId))
                VM.TrySelectControlById(session.SelectedControlId);
        }, DispatcherPriority.Loaded);
    }

    private void ScheduleSettingsSave()
    {
        if (_isApplyingAppSettings || DataContext is not MainWindowViewModel)
            return;

        _settingsSaveTimer.Stop();
        _settingsSaveTimer.Start();
    }

    private async void SettingsSaveTimer_Tick(object? sender, EventArgs e)
    {
        _settingsSaveTimer.Stop();
        await SaveAppSettingsNowAsync();
    }

    private async Task SaveAppSettingsNowAsync()
    {
        if (DataContext is not MainWindowViewModel form)
            return;

        _appSettings.RecentFiles = form.RecentFiles.ToList();
        _appSettings.PropertyGrid = form.CapturePropertyGridSettings();
        _appSettings.PropertyGridFavorites = form.CapturePropertyGridFavorites();
        _appSettings.PropertyGridCollapsedCategories = form.CapturePropertyGridCollapsedCategories();
        _appSettings.General = form.CaptureGeneralSettings();
        _appSettings.CanvasEditor = form.CaptureCanvasEditorSettings();
        _appSettings.Interface = form.CaptureInterfaceSettings();
        _appSettings.UiDensity = form.CaptureUiDensitySettings();
        _appSettings.Preview = form.CapturePreviewSettings();
        _appSettings.BuildAndLogs = form.CaptureBuildAndLogsSettings();
        _appSettings.SqlServer = form.CaptureSqlServerSettings();
        _appSettings.PostgreSql = form.CapturePostgreSqlSettings();
        _appSettings.Advanced = form.CaptureAdvancedSettings();
        _appSettings.ExportCache = form.CaptureExportCache();
        _appSettings.Session = CaptureSessionState();
        await _appSettingsService.SaveAsync(_appSettings);
    }

    private SessionStateModel CaptureSessionState()
    {
        return new SessionStateModel
        {
            LastDocumentPath = VM.CurrentDocumentPath,
            WindowWidth = Width,
            WindowHeight = Height,
            WindowX = Position.X,
            WindowY = Position.Y,
            WindowState = WindowState.ToString(),
            SurfaceZoom = _surfaceZoom,
            ViewportOffsetX = DesignerViewportScrollViewer.Offset.X,
            ViewportOffsetY = DesignerViewportScrollViewer.Offset.Y,
            WorkspaceMode = VM.WorkspaceMode,
            SelectedControlId = VM.SelectedControl?.Id ?? "",
            OpenDocumentIds = VM.Workspace.Session.OpenDocumentIds.ToList(),
            ActiveDocumentId = VM.ActiveFormDocument?.Id ?? "",
            LastProjectPath = string.IsNullOrWhiteSpace(VM.CurrentProjectPath) ? VM.CurrentDocumentPath : VM.CurrentProjectPath,
            ReopenLastWorkspaceOnStartup = VM.ReopenLastWorkspaceOnStartup,
            EditorShell = VM.CaptureEditorShellLayoutState()
        };
    }

    private static bool IsSessionProperty(string? propertyName)
    {
        return propertyName is nameof(MainWindowViewModel.CurrentDocumentPath)
            or nameof(MainWindowViewModel.WorkspaceMode)
            or nameof(MainWindowViewModel.IsLeftDockOpen)
            or nameof(MainWindowViewModel.IsRightDockOpen)
            or nameof(MainWindowViewModel.IsBottomDockOpen)
            or nameof(MainWindowViewModel.ActiveBottomDockTab)
            or nameof(MainWindowViewModel.SelectedOutputCategory)
            or nameof(MainWindowViewModel.ReopenLastWorkspaceOnStartup)
            or nameof(MainWindowViewModel.LeftDockPanelWidth)
            or nameof(MainWindowViewModel.RightDockPanelWidth)
            or nameof(MainWindowViewModel.DiagnosticsPaneHeight)
            or nameof(MainWindowViewModel.IsDiagnosticsPaneExpanded)
            or nameof(MainWindowViewModel.IsCanvasSnappingEnabled)
            or nameof(MainWindowViewModel.IsDesignerGridVisible)
            or nameof(MainWindowViewModel.IsSmartGuidesEnabled)
            or nameof(MainWindowViewModel.IsDistanceHintsEnabled)
            or nameof(MainWindowViewModel.IgnoreLockedDuringSelection)
            or nameof(MainWindowViewModel.IsSelectionToolbarEnabled)
            or nameof(MainWindowViewModel.UiDensityMode)
            or nameof(MainWindowViewModel.ShowPreviewRuntimeBadge)
            or nameof(MainWindowViewModel.EnableExperimentalLayoutTab)
            or nameof(MainWindowViewModel.ValidateBuildAfterExport)
            or nameof(MainWindowViewModel.VerboseBuildLogs)
            or nameof(MainWindowViewModel.KeepSuccessfulBuildArtifacts)
            or nameof(MainWindowViewModel.CleanOldArtifactsAutomatically)
            or nameof(MainWindowViewModel.SaveLogsToFile)
            or nameof(MainWindowViewModel.UseCustomNuGetSource)
            or nameof(MainWindowViewModel.CustomNuGetSource)
            or nameof(MainWindowViewModel.AllowInsecureNuGetSource)
            or nameof(MainWindowViewModel.ExportSqlConnectionString)
            or nameof(MainWindowViewModel.PropertyGridSettingsVersion);
    }

    private static bool IsExportSettingsProperty(string? propertyName)
    {
        return propertyName is nameof(MainWindowViewModel.ExportTarget)
            or nameof(MainWindowViewModel.ExportProjectNamespace)
            or nameof(MainWindowViewModel.DataGridExportMode)
            or nameof(MainWindowViewModel.LayoutExportMode)
            or nameof(MainWindowViewModel.XamlVerbosity)
            or nameof(MainWindowViewModel.IncludeExportComments)
            or nameof(MainWindowViewModel.IncludeSampleData)
            or nameof(MainWindowViewModel.IncludeCrudSkeleton)
            or nameof(MainWindowViewModel.IncludeCommunityToolkitAttributes)
            or nameof(MainWindowViewModel.ExportSqlConnectionString)
            or nameof(MainWindowViewModel.IncludePluginRuntimeReferences)
            or nameof(MainWindowViewModel.GeneratedXaml)
            or nameof(MainWindowViewModel.GeneratedCSharp)
            or nameof(MainWindowViewModel.IsExportCacheStale)
            or nameof(MainWindowViewModel.ExportCacheStatusText);
    }

    private async void AutosaveTimer_Tick(object? sender, EventArgs e)
    {
        if (_templateDraft != null || DataContext is not MainWindowViewModel form) return;
        if (UsesHostDocumentBuffer || form.IsAxamlRoundTripDocument || _isAutosaveRunning || _isCloseConfirmed
            || !form.HasUnsavedWorkspaceChanges
            || form.IsBusy
            || _isDragging
            || _isMarqueeSelecting
            || _isResizing
            || _isResizingGridColumn
            || _isResizingDesignSurface)
        {
            return;
        }

        if (_hasUnresolvedRecoveryDraft)
        {
            form.AutosaveStatusText = "Автосохранение приостановлено: сначала восстановите или удалите найденный черновик через меню восстановления.";
            return;
        }

        var scope = CaptureDocumentSaveScope();
        using var pending = new CancellationTokenSource();
        _pendingAutosave = pending;
        _isAutosaveRunning = true;
        bool IsCurrent() => !pending.IsCancellationRequested && !_isCloseConfirmed && !_hasUnresolvedRecoveryDraft
            && IsSaveDocumentCurrent(scope) && !UsesHostDocumentBuffer && !form.IsAxamlRoundTripDocument;

        try
        {
            var draft = new RecoveryDraftFileModel
            {
                SessionId = form.DocumentSessionId,
                DocumentPath = form.CurrentDocumentPath,
                DocumentDisplayName = form.GetRecoveryDisplayName(),
                LastAutosaveUtc = DateTime.UtcNow,
                HasUnsavedChanges = true
            };

            var snapshot = form.CaptureRecoveryWorkspace();
            var revision = scope.Session.Revision;
            var saved = scope.Session.SavedSnapshot;
            bool CanPublish() => IsCurrent() && form.HasUnsavedWorkspaceChanges
                && form.CurrentDocumentPath == draft.DocumentPath && ReferenceEquals(saved, scope.Session.SavedSnapshot);
            await _autosaveRecoveryService.SaveWorkspaceAsync(draft, snapshot,
                async () => await Dispatcher.UIThread.InvokeAsync(CanPublish, DispatcherPriority.Normal, pending.Token),
                pending.Token);
            if (!IsCurrent()) return;
            form.AutosaveStatusText = revision == scope.Session.Revision
                ? $"Черновик автосохранён: {DateTime.Now:HH:mm:ss}"
                : "Черновик сохранён. Более поздние изменения в него ещё не вошли.";
            _appSettings.Autosave.LastAutosaveUtc = draft.LastAutosaveUtc;
            _appSettings.Autosave.LastDraftPath = _autosaveRecoveryService.RecoveryFilePath;
            form.LogWorkspace(WorkspaceLogLevel.Success, MainWindowViewModel.OutputCategoryBackgroundTasks, "Autosave completed.", _autosaveRecoveryService.RecoveryFilePath);
            ScheduleSettingsSave();
        }
        catch (OperationCanceledException) { /* Session changed or the recovery copy was explicitly cleared. */ }
        catch (Exception ex)
        {
            if (IsCurrent()) form.AutosaveStatusText = $"Ошибка автосохранения: {ex.Message}";
        }
        finally
        {
            _pendingAutosave = null;
            _isAutosaveRunning = false;
        }
    }

    private void PreviewFilterRefreshTimer_Tick(object? sender, EventArgs e)
    {
        _previewFilterRefreshTimer.Stop();

        if (DataContext is MainWindowViewModel viewModel && viewModel.IsUserPreviewMode)
            RenderDesigner();
    }

    private void SchedulePreviewFilterRefresh()
    {
        _previewFilterRefreshTimer.Stop();
        _previewFilterRefreshTimer.Start();
    }

    private async Task<bool> CheckRecoveryOnStartupAsync()
    {
        _pendingAutosave?.Cancel();
        _hasUnresolvedRecoveryDraft = File.Exists(_autosaveRecoveryService.RecoveryFilePath);
        var draft = await _autosaveRecoveryService.TryLoadDraftAsync();
        if (draft is null)
        {
            if (_hasUnresolvedRecoveryDraft)
                VM.AutosaveStatusText = "Не удалось прочитать recovery-файл. Он сохранён; повторите восстановление после устранения ошибки.";
            return false;
        }

        if (!draft.HasUnsavedChanges)
        {
            _hasUnresolvedRecoveryDraft = !_autosaveRecoveryService.TryDeleteDraft();
            return false;
        }

        var recoveryWindow = new RecoveryWindow(draft);
        var decision = await recoveryWindow.ShowDialog<RecoveryDialogResult>(this);

        switch (decision)
        {
            case RecoveryDialogResult.RestoreDraft:
                _suppressRecoverySessionChangeHandling = true;
                try
                {
                    VM.LoadDocumentJson(
                        draft.DocumentJson,
                        string.IsNullOrWhiteSpace(draft.DocumentPath) ? null : draft.DocumentPath,
                        markAsSaved: false);
                }
                finally
                {
                    _suppressRecoverySessionChangeHandling = false;
                    _lastObservedDocumentSessionId = VM.DocumentSessionId;
                }

                if (!string.IsNullOrWhiteSpace(draft.DocumentPath))
                    VM.AddOrUpdateRecentFile(draft.DocumentPath);
                _hasUnresolvedRecoveryDraft = false;
                VM.StatusText = "Восстановлен автосохранённый черновик.";
                VM.AutosaveStatusText = $"Восстановлен черновик от {draft.LastAutosaveUtc.ToLocalTime():dd.MM.yyyy HH:mm:ss}";
                await SaveAppSettingsNowAsync();
                return true;

            case RecoveryDialogResult.DeleteDraft:
                _hasUnresolvedRecoveryDraft = !_autosaveRecoveryService.TryDeleteDraft();
                VM.AutosaveStatusText = _hasUnresolvedRecoveryDraft ? "Не удалось удалить recovery-файл. Он сохранён." : "Recovery-файл удалён.";
                return false;

            case RecoveryDialogResult.OpenNormally:
            case RecoveryDialogResult.None:
            default:
                VM.AutosaveStatusText = $"Найден черновик от {draft.LastAutosaveUtc.ToLocalTime():dd.MM.yyyy HH:mm:ss}. Восстановление отложено; автосохранение новой работы приостановлено.";
                return false;
        }
    }

    private bool TryDeleteCurrentRecoveryDraft()
    {
        _pendingAutosave?.Cancel();
        return !_hasUnresolvedRecoveryDraft && _autosaveRecoveryService.TryDeleteDraft();
    }

    private async Task LoadStandaloneDocumentAsync(string path)
    {
        if (UsesHostDocumentBuffer)
            throw new InvalidOperationException("Host-owned documents must be supplied by the host buffer.");
        using var reader = new StreamReader(path, detectEncodingFromByteOrderMarks: true);
        var text = await reader.ReadToEndAsync();
        if (FormDesigner.DesignerSystem.DesignerDocumentFormat.ForPath(path) == FormDesigner.DesignerSystem.DesignerDocumentKind.AxamlRoundTrip)
        {
            var result = new AxamlImportService().Import(text, path);
            result.RoundTripDocument.SetTextEncoding(reader.CurrentEncoding);
            VM.LoadAxamlImportedDocument(result, path);
        }
        else
            VM.LoadDocumentJson(text, path);
    }

    private async Task TryRestoreLastSessionDocumentAsync(bool ignoreSetting = false)
    {
        LogStartupEvent("WORKSPACE_RESTORE_BEGIN", $"ignoreSetting={ignoreSetting}");
        try
        {
            await RestoreLastSessionDocumentCoreAsync(ignoreSetting);
        }
        finally
        {
            LogStartupEvent("WORKSPACE_RESTORE_END");
        }
    }

    private async Task RestoreLastSessionDocumentCoreAsync(bool ignoreSetting)
    {
        if (UsesHostDocumentBuffer)
        {
            ReloadHostDocument();
            return;
        }
        if (!ignoreSetting && !_appSettings.Session.ReopenLastWorkspaceOnStartup)
        {
            VM.LogWorkspace(WorkspaceLogLevel.Info, MainWindowViewModel.OutputCategoryGeneral, "Reopen last workspace is disabled.");
            return;
        }

        var lastPath = string.IsNullOrWhiteSpace(_appSettings.Session.LastProjectPath)
            ? _appSettings.Session.LastDocumentPath
            : _appSettings.Session.LastProjectPath;
        if (string.IsNullOrWhiteSpace(lastPath))
            return;

        if (!File.Exists(lastPath))
        {
            VM.StatusText = $"Последний файл недоступен: {lastPath}";
            VM.LogWorkspace(WorkspaceLogLevel.Warning, MainWindowViewModel.OutputCategoryGeneral, VM.StatusText);
            VM.ShowWorkspaceToast(WorkspaceToastLevel.Warning, "Last workspace unavailable", lastPath, isPersistent: true);
            LogStartupEvent("WORKSPACE_RESTORE_FAILED", $"reason=FileNotFound; path={lastPath}; rooted={System.IO.Path.IsPathFullyQualified(lastPath)}", WorkspaceLogLevel.Warning);
            return;
        }

        try
        {
            await LoadStandaloneDocumentAsync(lastPath);
            VM.AddOrUpdateRecentFile(lastPath);
            VM.StatusText = $"Восстановлена последняя сессия: {System.IO.Path.GetFileName(lastPath)}";
            VM.LogWorkspace(WorkspaceLogLevel.Success, MainWindowViewModel.OutputCategoryGeneral, VM.StatusText, lastPath);
        }
        catch (Exception ex)
        {
            VM.StatusText = $"Не удалось восстановить последнюю сессию: {ex.Message}";
            VM.LogWorkspace(WorkspaceLogLevel.Error, MainWindowViewModel.OutputCategoryGeneral, VM.StatusText, $"path={lastPath}; {ex}");
            VM.ShowWorkspaceToast(WorkspaceToastLevel.Error, "Reopen failed", ex.Message, isPersistent: true);
            LogStartupEvent("WORKSPACE_RESTORE_FAILED", $"path={lastPath}; exception={ex}", WorkspaceLogLevel.Error);
        }
    }

    private void DesignerViewportScrollViewer_PropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == ScrollViewer.OffsetProperty)
        {
            RenderMiniMap();
            ScheduleSettingsSave();
        }
    }

    private void ViewModel_DesignerChanged(object? sender, EventArgs e)
    {
        LayoutDropProfile.Note("DesignerChanged:"+e.GetType().Name);
        var edit = !_hasPendingAuthoredDesignerChange && _nativeDropVisualChange is null
            ? e as MainWindowViewModel.InspectorRenderChange : null;
        _pendingInspectorChange = null;
        var selectionOnly = e is FormDesigner.DesignerSystem.DesignerDocumentSessionSelectionChangedEventArgs
            && _nativeDropVisualChange is null;
        if (!selectionOnly && e is not MainWindowViewModel.NativeDropRenderChange)
            _hasPendingAuthoredDesignerChange = true;
        _nativeDropVisualChange = e as MainWindowViewModel.NativeDropRenderChange;
        if (VM.IsPropertyEditorFocused)
        {
            return;
        }

        if (IsGridEditorPointerInteraction || _isDragging || _isMarqueeSelecting || _isResizing || _isResizingGridColumn || _isResizingDesignSurface)
        {
            return;
        }

        ScheduleDesignerRender(selectionOnly, edit);
    }

    private void ScheduleDesignerRender(bool selectionOnly = false, MainWindowViewModel.InspectorRenderChange? edit = null)
    {
        // A second queued update, even another Inspector edit, invalidates the shortcut.
        _pendingInspectorChange = _isDesignerRenderScheduled ? null : edit;
        // A selection cannot supersede a queued edit, native preview or layout change.
        _selectionOnlyRenderScheduled = selectionOnly && (!_isDesignerRenderScheduled || _selectionOnlyRenderScheduled);
        _scheduledDesignerRenderSessionId = VM.DocumentSessionId;
        _isDesignerRenderScheduled = true;
        if (!_designerRenderTimer.IsEnabled)
            _designerRenderTimer.Start();
    }

    private void DesignerRenderTimer_Tick(object? sender, EventArgs e)
    {
        _designerRenderTimer.Stop();
        if (!_isDesignerRenderScheduled)
            return;

        var edit = _pendingInspectorChange;
        _pendingInspectorChange = null;
        _isDesignerRenderScheduled = false;
        if (VM.IsPropertyEditorFocused || IsGridEditorPointerInteraction || _isDragging || _isMarqueeSelecting || _isResizing || _isResizingGridColumn || _isResizingDesignSurface)
        {
            return;
        }

        if (!string.Equals(_scheduledDesignerRenderSessionId, VM.DocumentSessionId, StringComparison.Ordinal))
            return;

        var stopwatch = Stopwatch.StartNew();
        var refreshed = _selectionOnlyRenderScheduled
            ? TryRefreshSingleSelection()
            : edit is not null && TryRefreshCanvasEdit(edit);
        if (!refreshed)
            RenderDesigner();
        stopwatch.Stop();
        if (stopwatch.Elapsed.TotalMilliseconds >= 16)
            Debug.WriteLine($"[FormDesigner:Perf] Designer render: {stopwatch.Elapsed.TotalMilliseconds:0.0} ms");
    }

    private void RefreshPreviewMetricsAndSurface()
    {
        RefreshPreviewMetrics();
        RenderDesigner();
    }

    private void RefreshPreviewMetrics()
    {
        if (DataContext is not MainWindowViewModel viewModel)
            return;

        // Считываем параметры текущего монитора, чтобы режимы "Рабочая область" и "Полный экран"
        // в дизайнере выглядели так же, как будут выглядеть у пользователя при запуске.
        var screen = Screens?.ScreenFromVisual(this)
            ?? Screens?.ScreenFromWindow(this)
            ?? Screens?.All.FirstOrDefault(item => item.IsPrimary)
            ?? Screens?.All.FirstOrDefault();

        if (screen is null)
            return;

        var scaling = screen.Scaling <= 0 ? 1d : screen.Scaling;
        var monitorName = screen.IsPrimary ? "Основной монитор" : "Текущий монитор";

        viewModel.UpdatePreviewDisplayMetrics(
            screen.Bounds.Width / scaling,
            screen.Bounds.Height / scaling,
            screen.WorkingArea.Width / scaling,
            screen.WorkingArea.Height / scaling,
            monitorName);
    }

    private void ApplySurfaceZoom()
    {
        if (DesignSurfaceHost is null || DesignViewportRoot is null)
            return;

        DesignSurfaceHost.RenderTransform = new ScaleTransform(_surfaceZoom, _surfaceZoom);
        DesignViewportRoot.Width = Math.Max(1, (DesignSurfaceHost.Width + (VM.UsesNativeLayout && !VM.IsUserPreviewMode ? 124 : 0)) * _surfaceZoom);
        DesignViewportRoot.Height = Math.Max(1, (DesignSurfaceHost.Height + (VM.UsesNativeLayout && !VM.IsUserPreviewMode ? 32 : 0)) * _surfaceZoom);
        DesignViewportRoot.InvalidateMeasure();
        DesignViewportRoot.InvalidateArrange();
        DesignerViewportScrollViewer.InvalidateMeasure();
        SetZoomPresetSelection(_surfaceZoom);
        RenderMiniMap();
    }

    private void SetSurfaceZoom(double zoom, Point? viewportAnchor = null)
    {
        var normalizedZoom = NormalizeSurfaceZoom(zoom);
        if (Math.Abs(normalizedZoom - _surfaceZoom) < 0.001)
        {
            SetZoomPresetSelection(normalizedZoom);
            return;
        }

        var currentOffset = DesignerViewportScrollViewer.Offset;
        var anchor = viewportAnchor ?? new Point(
            Math.Max(0, DesignerViewportScrollViewer.Viewport.Width / 2),
            Math.Max(0, DesignerViewportScrollViewer.Viewport.Height / 2));
        var safeZoom = Math.Max(0.001, _surfaceZoom);
        var designAnchor = new Point(
            (currentOffset.X + anchor.X) / safeZoom,
            (currentOffset.Y + anchor.Y) / safeZoom);

        _surfaceZoom = normalizedZoom;
        VM.SetEditorZoom(_surfaceZoom);
        ApplySurfaceZoom();

        Dispatcher.UIThread.Post(() =>
        {
            var targetOffset = new Vector(
                (designAnchor.X * _surfaceZoom) - anchor.X,
                (designAnchor.Y * _surfaceZoom) - anchor.Y);
            DesignerViewportScrollViewer.Offset = ClampViewportOffset(targetOffset);
            ScheduleSettingsSave();
        }, DispatcherPriority.Render);
    }

    private static double NormalizeSurfaceZoom(double zoom)
    {
        var closest = SurfaceZoomLevels[0];
        var bestDistance = Math.Abs(zoom - closest);

        foreach (var candidate in SurfaceZoomLevels)
        {
            var distance = Math.Abs(candidate - zoom);
            if (distance < bestDistance)
            {
                closest = candidate;
                bestDistance = distance;
            }
        }

        return closest;
    }

    private double GetAdjacentSurfaceZoom(bool zoomIn)
    {
        var currentIndex = Array.FindIndex(SurfaceZoomLevels, level => Math.Abs(level - _surfaceZoom) < 0.001);
        if (currentIndex < 0)
            currentIndex = Array.FindLastIndex(SurfaceZoomLevels, level => level <= _surfaceZoom);

        if (currentIndex < 0)
            currentIndex = 0;

        var nextIndex = zoomIn
            ? Math.Min(SurfaceZoomLevels.Length - 1, currentIndex + 1)
            : Math.Max(0, currentIndex - 1);
        return SurfaceZoomLevels[nextIndex];
    }

    private void SetZoomPresetSelection(double zoom)
    {
        if (ZoomPresetComboBox is null)
            return;

        var targetText = $"{Math.Round(zoom * 100):0}%";
        _isUpdatingZoomPresetSelection = true;

        try
        {
            ComboBoxItem? targetItem = null;
            foreach (var item in ZoomPresetComboBox.Items.OfType<ComboBoxItem>())
            {
                if (string.Equals(item.Content?.ToString(), targetText, StringComparison.Ordinal))
                {
                    targetItem = item;
                    break;
                }
            }

            ZoomPresetComboBox.SelectedItem = targetItem;
        }
        finally
        {
            _isUpdatingZoomPresetSelection = false;
        }
    }

    private static double? ParseZoomPercent(object? value)
    {
        var raw = value switch
        {
            ComboBoxItem comboBoxItem => comboBoxItem.Content?.ToString(),
            _ => value?.ToString()
        };

        if (string.IsNullOrWhiteSpace(raw))
            return null;

        raw = raw.Replace("%", string.Empty, StringComparison.Ordinal).Trim();
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var percent)
            ? percent / 100d
            : null;
    }

    private Vector ClampViewportOffset(Vector desiredOffset)
    {
        var maxX = Math.Max(0, DesignerViewportScrollViewer.Extent.Width - DesignerViewportScrollViewer.Viewport.Width);
        var maxY = Math.Max(0, DesignerViewportScrollViewer.Extent.Height - DesignerViewportScrollViewer.Viewport.Height);
        return new Vector(
            Math.Clamp(desiredOffset.X, 0, maxX),
            Math.Clamp(desiredOffset.Y, 0, maxY));
    }

    private void RenderMiniMap()
    {
        if (DataContext is not MainWindowViewModel || MiniMapHost is null || MiniMapCanvas is null || MiniMapStatusTextBlock is null)
            return;

        var viewport = DesignerViewportScrollViewer.Viewport;
        var extent = DesignerViewportScrollViewer.Extent;
        var shouldShow = !VM.IsUserPreviewMode
            && viewport.Width > 0
            && viewport.Height > 0
            && _surfaceZoom > 1.001;

        if (!shouldShow || DesignSurfaceHost.Width <= 0 || DesignSurfaceHost.Height <= 0)
        {
            _isMiniMapDraggingViewport = false;
            MiniMapHost.IsVisible = false;
            MiniMapCanvas.Children.Clear();
            MiniMapStatusTextBlock.Text = $"{Math.Round(_surfaceZoom * 100):0}%";
            return;
        }

        MiniMapHost.IsVisible = true;
        MiniMapCanvas.Cursor = new Cursor(StandardCursorType.Hand);

        var canvasWidth = MiniMapCanvas.Width > 0 ? MiniMapCanvas.Width : Math.Max(1, MiniMapCanvas.Bounds.Width);
        var canvasHeight = MiniMapCanvas.Height > 0 ? MiniMapCanvas.Height : Math.Max(1, MiniMapCanvas.Bounds.Height);
        var hostWidth = Math.Max(1, DesignSurfaceHost.Width);
        var hostHeight = Math.Max(1, DesignSurfaceHost.Height);
        const double padding = 10;
        var availableWidth = Math.Max(20, canvasWidth - (padding * 2));
        var availableHeight = Math.Max(20, canvasHeight - (padding * 2));
        _miniMapScale = Math.Min(availableWidth / hostWidth, availableHeight / hostHeight);

        if (!double.IsFinite(_miniMapScale) || _miniMapScale <= 0)
            _miniMapScale = 1;

        var contentWidth = hostWidth * _miniMapScale;
        var contentHeight = hostHeight * _miniMapScale;
        var contentX = (canvasWidth - contentWidth) / 2;
        var contentY = (canvasHeight - contentHeight) / 2;
        _miniMapContentBounds = new Rect(contentX, contentY, contentWidth, contentHeight);

        var safeZoom = Math.Max(0.001, _surfaceZoom);
        var viewportHostWidth = Math.Min(hostWidth, viewport.Width / safeZoom);
        var viewportHostHeight = Math.Min(hostHeight, viewport.Height / safeZoom);
        var viewportHostX = Math.Clamp(DesignerViewportScrollViewer.Offset.X / safeZoom, 0, Math.Max(0, hostWidth - viewportHostWidth));
        var viewportHostY = Math.Clamp(DesignerViewportScrollViewer.Offset.Y / safeZoom, 0, Math.Max(0, hostHeight - viewportHostHeight));
        _miniMapViewportHostSize = new Size(viewportHostWidth, viewportHostHeight);
        _miniMapViewportBounds = new Rect(
            contentX + (viewportHostX * _miniMapScale),
            contentY + (viewportHostY * _miniMapScale),
            Math.Max(18, viewportHostWidth * _miniMapScale),
            Math.Max(18, viewportHostHeight * _miniMapScale));

        MiniMapStatusTextBlock.Text = $"{Math.Round(_surfaceZoom * 100):0}% • область {Math.Round(viewportHostWidth):0}×{Math.Round(viewportHostHeight):0}";
        MiniMapCanvas.Children.Clear();

        var frame = new Border
        {
            Width = contentWidth,
            Height = contentHeight,
            Background = new SolidColorBrush(Color.Parse("#EEF4FB")),
            BorderBrush = new SolidColorBrush(Color.Parse("#8FA7C6")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            IsHitTestVisible = false
        };
        Canvas.SetLeft(frame, contentX);
        Canvas.SetTop(frame, contentY);
        MiniMapCanvas.Children.Add(frame);

        var titleBarHeight = DesignSurfaceTitleBar.IsVisible ? DesignPreviewChromeHeight : 0;
        if (titleBarHeight > 0)
        {
            var titleBar = new Border
            {
                Width = contentWidth,
                Height = titleBarHeight * _miniMapScale,
                Background = new SolidColorBrush(Color.Parse("#D6E2F1")),
                BorderBrush = new SolidColorBrush(Color.Parse("#7F97B6")),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10, 10, 0, 0),
                IsHitTestVisible = false
            };
            Canvas.SetLeft(titleBar, contentX);
            Canvas.SetTop(titleBar, contentY);
            MiniMapCanvas.Children.Add(titleBar);
        }

        var surfaceTop = GetDesignerCanvasHostTop();
        foreach (var control in VM.Controls)
        {
            var absolute = VM.GetAbsolutePosition(control);
            var miniRect = new Border
            {
                Width = Math.Max(3, control.Width * _miniMapScale),
                Height = Math.Max(3, control.Height * _miniMapScale),
                Background = new SolidColorBrush(Color.Parse(VM.IsControlSelected(control) ? "#60A5FA99" : "#0F172A33")),
                BorderBrush = new SolidColorBrush(Color.Parse(VM.IsControlSelected(control) ? "#2563EB" : "#64748B")),
                BorderThickness = new Thickness(VM.IsControlSelected(control) ? 1.5 : 1),
                CornerRadius = new CornerRadius(3),
                IsHitTestVisible = false
            };

            Canvas.SetLeft(miniRect, contentX + (absolute.X * _miniMapScale));
            Canvas.SetTop(miniRect, contentY + ((absolute.Y + surfaceTop) * _miniMapScale));
            MiniMapCanvas.Children.Add(miniRect);
        }

        var viewportRect = new Border
        {
            Width = _miniMapViewportBounds.Width,
            Height = _miniMapViewportBounds.Height,
            Background = new SolidColorBrush(Color.FromArgb(52, 37, 99, 235)),
            BorderBrush = new SolidColorBrush(Color.Parse("#1D4ED8")),
            BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(8),
            IsHitTestVisible = false
        };
        Canvas.SetLeft(viewportRect, _miniMapViewportBounds.X);
        Canvas.SetTop(viewportRect, _miniMapViewportBounds.Y);
        MiniMapCanvas.Children.Add(viewportRect);
    }

    private double GetDesignerCanvasHostLeft()
    {
        var left = Canvas.GetLeft(DesignerCanvas);
        return double.IsNaN(left) ? 0 : left;
    }

    private double GetDesignerCanvasHostTop()
    {
        var top = Canvas.GetTop(DesignerCanvas);
        return double.IsNaN(top) ? 0 : top;
    }

    private Point ClampMiniMapPointToContent(Point point)
    {
        return new Point(
            Math.Clamp(point.X, _miniMapContentBounds.X, _miniMapContentBounds.Right),
            Math.Clamp(point.Y, _miniMapContentBounds.Y, _miniMapContentBounds.Bottom));
    }

    private Point MiniMapPointToHost(Point point)
    {
        var clamped = ClampMiniMapPointToContent(point);
        return new Point(
            (clamped.X - _miniMapContentBounds.X) / Math.Max(0.001, _miniMapScale),
            (clamped.Y - _miniMapContentBounds.Y) / Math.Max(0.001, _miniMapScale));
    }

    private void NavigateViewportToMiniMapPoint(Point point)
    {
        var hostPoint = MiniMapPointToHost(point);
        var targetOffset = new Vector(
            (hostPoint.X * _surfaceZoom) - (DesignerViewportScrollViewer.Viewport.Width / 2),
            (hostPoint.Y * _surfaceZoom) - (DesignerViewportScrollViewer.Viewport.Height / 2));
        DesignerViewportScrollViewer.Offset = ClampViewportOffset(targetOffset);
    }

    private void MoveViewportToMiniMapTopLeft(Point miniMapTopLeft)
    {
        var maxMiniMapX = Math.Max(_miniMapContentBounds.X, _miniMapContentBounds.Right - _miniMapViewportBounds.Width);
        var maxMiniMapY = Math.Max(_miniMapContentBounds.Y, _miniMapContentBounds.Bottom - _miniMapViewportBounds.Height);
        var clampedTopLeft = new Point(
            Math.Clamp(miniMapTopLeft.X, _miniMapContentBounds.X, maxMiniMapX),
            Math.Clamp(miniMapTopLeft.Y, _miniMapContentBounds.Y, maxMiniMapY));
        var hostTopLeft = new Point(
            (clampedTopLeft.X - _miniMapContentBounds.X) / Math.Max(0.001, _miniMapScale),
            (clampedTopLeft.Y - _miniMapContentBounds.Y) / Math.Max(0.001, _miniMapScale));
        var clampedHostTopLeft = new Point(
            Math.Clamp(hostTopLeft.X, 0, Math.Max(0, DesignSurfaceHost.Width - _miniMapViewportHostSize.Width)),
            Math.Clamp(hostTopLeft.Y, 0, Math.Max(0, DesignSurfaceHost.Height - _miniMapViewportHostSize.Height)));

        DesignerViewportScrollViewer.Offset = ClampViewportOffset(new Vector(
            clampedHostTopLeft.X * _surfaceZoom,
            clampedHostTopLeft.Y * _surfaceZoom));
    }

    private Point GetDesignHostPosition(PointerEventArgs e)
    {
        return GetDesignHostPosition(e.GetPosition(DesignViewportRoot));
    }

    private Point GetDesignHostPosition(DragEventArgs e)
    {
        return GetDesignHostPosition(e.GetPosition(DesignViewportRoot));
    }

    private Point GetDesignHostPosition(Point viewportRootPosition)
    {
        var safeZoom = Math.Max(0.001, _surfaceZoom);
        // Position is requested relative to DesignViewportRoot, the ScrollViewer content,
        // so Avalonia has already accounted for the scroll offset.
        return new Point(viewportRootPosition.X / safeZoom, viewportRootPosition.Y / safeZoom);
    }

    private Point GetDesignCanvasPosition(PointerEventArgs e)
    {
        return ToDesignerCanvasPosition(GetDesignHostPosition(e));
    }

    private Point GetDesignCanvasPosition(DragEventArgs e)
    {
        return ToDesignerCanvasPosition(GetDesignHostPosition(e));
    }

    private Point ToDesignerCanvasPosition(Point hostPoint)
    {
        return new Point(hostPoint.X - GetDesignerCanvasHostLeft(), hostPoint.Y - GetDesignerCanvasHostTop());
    }

    private void UpdateDesignerViewportCursor()
    {
        var cursorType = (_isPanningViewport || _isSpacePressed)
            ? StandardCursorType.SizeAll
            : StandardCursorType.Arrow;
        DesignerViewportScrollViewer.Cursor = new Cursor(cursorType);
    }

    private void StartViewportPan(PointerEventArgs e, bool isSpacePanGesture)
    {
        CancelDesignerInteraction("viewport-pan", false);
        _isPanningViewport = true;
        _isSpacePanGesture = isSpacePanGesture;
        _panStartViewportPosition = e.GetPosition(DesignerViewportScrollViewer);
        _panStartViewportOffset = DesignerViewportScrollViewer.Offset;
        UpdateDesignerViewportCursor();
        e.Pointer.Capture(DesignerViewportScrollViewer);
        e.Handled = true;
    }

    private void StopViewportPan(PointerEventArgs? e = null)
    {
        _isPanningViewport = false;
        _isSpacePanGesture = false;
        UpdateDesignerViewportCursor();

        if (e is not null)
        {
            e.Pointer.Capture(null);
            e.Handled = true;
        }
    }

    private void DesignerViewport_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control))
            return;

        var nextZoom = e.Delta.Y >= 0
            ? GetAdjacentSurfaceZoom(zoomIn: true)
            : GetAdjacentSurfaceZoom(zoomIn: false);
        var viewportAnchor = e.GetPosition(DesignerViewportScrollViewer);
        SetSurfaceZoom(nextZoom, viewportAnchor);
        e.Handled = true;
    }

    private void DesignerViewport_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        TraceInspectorInput("DESIGNER_VIEWPORT_POINTER_PRESSED", sender, e);
        if (IsInsideRightInspector(e.Source))
        {
            TraceInspectorInput("DESIGNER_VIEWPORT_POINTER_IGNORED_INSPECTOR", sender, e);
            return;
        }

        var point = e.GetCurrentPoint(DesignerViewportScrollViewer);
        if (point.Properties.IsMiddleButtonPressed)
        {
            StartViewportPan(e, isSpacePanGesture: false);
            return;
        }

        if (_isSpacePressed && point.Properties.IsLeftButtonPressed)
            StartViewportPan(e, isSpacePanGesture: true);
    }

    private void DesignerViewport_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isPanningViewport)
            return;

        var currentPosition = e.GetPosition(DesignerViewportScrollViewer);
        var delta = currentPosition - _panStartViewportPosition;
        DesignerViewportScrollViewer.Offset = ClampViewportOffset(
            new Vector(_panStartViewportOffset.X - delta.X, _panStartViewportOffset.Y - delta.Y));
        e.Handled = true;
    }

    private void DesignerViewport_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isPanningViewport)
            return;

        var point = e.GetCurrentPoint(DesignerViewportScrollViewer);
        var middleStillPressed = point.Properties.IsMiddleButtonPressed;
        var leftStillPressed = point.Properties.IsLeftButtonPressed;
        if (middleStillPressed || (_isSpacePanGesture && leftStillPressed))
            return;

        StopViewportPan(e);
    }

    private bool TryExecuteEditorShortcut(KeyEventArgs e)
    {
        if (DataContext is not MainWindowViewModel viewModel)
            return false;

        var isCtrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var isShift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var sourceEditsText = e.Source is TextBox or ComboBox;
        EditorCommandId? commandId = null;

        if (isCtrl && isShift && e.Key == Key.P)
            commandId = EditorCommandId.OpenCommandPalette;
        else if (e.Key == Key.F1)
            commandId = EditorCommandId.OpenHelp;
        else if (e.Key == Key.F5)
            commandId = EditorCommandId.TogglePreviewMode;
        else if (e.Key == Key.F12)
            commandId = EditorCommandId.ToggleDesignFrames;
        else if (isCtrl && isShift && e.Key == Key.S)
            commandId = EditorCommandId.SaveAs;
        else if (isCtrl && e.Key == Key.S)
            commandId = EditorCommandId.Save;
        else if (isCtrl && e.Key == Key.O)
            commandId = EditorCommandId.Open;
        else if (isCtrl && e.Key == Key.N)
            commandId = EditorCommandId.New;
        else if (isCtrl && IsKeyNamed(e, "D0", "NumPad0"))
            commandId = EditorCommandId.Zoom100;
        else if (isCtrl && IsKeyNamed(e, "OemPlus", "Add"))
            commandId = EditorCommandId.ZoomIn;
        else if (isCtrl && IsKeyNamed(e, "OemMinus", "Subtract"))
            commandId = EditorCommandId.ZoomOut;
        else if (!sourceEditsText)
        {
            if (isCtrl && e.Key == Key.Z)
                commandId = EditorCommandId.Undo;
            else if (isCtrl && e.Key == Key.Y)
                commandId = EditorCommandId.Redo;
            else if (isCtrl && e.Key == Key.X)
                commandId = EditorCommandId.Cut;
            else if (isCtrl && e.Key == Key.C)
                commandId = EditorCommandId.Copy;
            else if (isCtrl && e.Key == Key.V)
                commandId = EditorCommandId.Paste;
            else if (isCtrl && e.Key == Key.A)
                commandId = EditorCommandId.SelectAll;
            else if (isCtrl && e.Key == Key.D)
                commandId = EditorCommandId.Duplicate;
            else if (isCtrl && isShift && e.Key == Key.G)
                commandId = EditorCommandId.Ungroup;
            else if (isCtrl && e.Key == Key.G)
                commandId = EditorCommandId.Group;
            else if (isCtrl && isShift && e.Key == Key.L)
                commandId = EditorCommandId.Unlock;
            else if (isCtrl && e.Key == Key.L)
                commandId = EditorCommandId.Lock;
            else if (e.Key == Key.Delete)
                commandId = EditorCommandId.Delete;
            else if (e.Key == Key.PageUp)
                commandId = EditorCommandId.BringToFront;
            else if (e.Key == Key.PageDown)
                commandId = EditorCommandId.SendToBack;
        }

        if (commandId is null)
            return false;

        var command = viewModel.GetEditorCommand(commandId.Value);
        if (command is null)
            return false;

        if (!command.CanExecute(null))
        {
            viewModel.StatusText = string.IsNullOrWhiteSpace(command.DisabledReason)
                ? $"Command is disabled: {command.Title}"
                : $"{command.Title}: {command.DisabledReason}";
            e.Handled = true;
            return true;
        }

        command.Execute(null);
        viewModel.RefreshEditorCommands();
        e.Handled = true;
        return true;
    }

    private static bool IsKeyNamed(KeyEventArgs e, params string[] names)
    {
        var keyName = e.Key.ToString();
        return names.Any(name => string.Equals(keyName, name, StringComparison.OrdinalIgnoreCase));
    }

    private void MainWindow_KeyDown(object? sender, KeyEventArgs e)
    {
        if (_templateDraft != null)
        {
            if (e.Source is not TextBox && e.KeyModifiers == KeyModifiers.Control && e.Key is Key.Z or Key.Y)
            {
                (e.Key == Key.Z ? VM.UndoCommand : VM.RedoCommand).Execute(null);
                e.Handled = true;
            }
            return;
        }
        if (e.Key == Key.Escape && _contextMenuPointer is not null)
        { CancelPendingContextMenu(); e.Handled = true; return; }
        if (DataContext is not MainWindowViewModel)
            return;

        if (e.Key == Key.Space && e.Source is not TextBox and not ComboBox)
        {
            _isSpacePressed = true;
            UpdateDesignerViewportCursor();
        }

        if (e.Key == Key.Escape && _designerInteractionMode != DesignerInteractionMode.None)
        {
            CancelDesignerInteraction("escape");
            RenderDesigner();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && _inlineCanvasEditor is not null)
        {
            CloseInlineCanvasEditor(commitChanges: false);
            e.Handled = true;
            return;
        }

        if (TryExecuteEditorShortcut(e))
            return;

        if (e.Key == Key.F1)
        {
            OpenHelpWindow();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.F11)
        {
            VM.ToggleImmersiveDesignerModeCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.F12)
        {
            VM.ToggleUserPreviewModeCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.F5)
        {
            _ = LaunchPreviewAsync();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && VM.IsUserPreviewMode)
        {
            VM.ToggleUserPreviewModeCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && VM.IsImmersiveDesignerMode)
        {
            VM.ToggleImmersiveDesignerModeCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (VM.IsUserPreviewMode)
            return;

        if (e.Source is TextBox or ComboBox)
            return;

        if (e.Key == Key.Escape && VM.HasSelectedControl)
        {
            VM.TryExecuteEditorCommand(EditorCommandId.ClearSelection);
            ClearGuideOverlay();
            ClearSelectionOverlay();
            RenderDesigner();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.F2 && VM.SelectedControl is not null && VM.SupportsText(VM.SelectedControl))
        {
            BeginInlineCanvasInteraction(VM.SelectedControl);
            e.Handled = true;
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.S)
        {
            SaveDocumentButton_Click(this, new Avalonia.Interactivity.RoutedEventArgs());
            e.Handled = true;
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.O)
        {
            OpenDocumentButton_Click(this, new Avalonia.Interactivity.RoutedEventArgs());
            e.Handled = true;
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.N)
        {
            NewDocumentButton_Click(this, new Avalonia.Interactivity.RoutedEventArgs());
            e.Handled = true;
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.Z)
        {
            VM.UndoCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.Y)
        {
            VM.RedoCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control)
            && e.KeyModifiers.HasFlag(KeyModifiers.Shift)
            && e.Key == Key.L)
        {
            VM.UnlockSelectedCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.L)
        {
            VM.LockSelectedCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control)
            && e.KeyModifiers.HasFlag(KeyModifiers.Shift)
            && e.Key == Key.G)
        {
            VM.UngroupSelectionCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.G)
        {
            VM.GroupSelectionCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.D)
        {
            VM.DuplicateSelectedCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control)
            && e.KeyModifiers.HasFlag(KeyModifiers.Shift)
            && e.Key == Key.C)
        {
            VM.CopyStyleCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control)
            && e.KeyModifiers.HasFlag(KeyModifiers.Shift)
            && e.Key == Key.V)
        {
            VM.PasteStyleCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.C)
        {
            VM.CopySelectionCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.V)
        {
            VM.PasteSelectionCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.A)
        {
            VM.SelectAllControls();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.PageUp)
        {
            VM.BringSelectionToFrontCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.PageDown)
        {
            VM.SendSelectionToBackCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Delete)
        {
            VM.DeleteSelectedCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (VM.SelectedControl is null)
            return;

        if (TryHandleCanvasNudge(e))
            return;
    }

    private bool TryHandleCanvasNudge(KeyEventArgs e)
    {
        var isArrow = e.Key is Key.Left or Key.Right or Key.Up or Key.Down;
        if (!isArrow)
            return false;

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            var step = Math.Max(1, VM.SnapStep);
            var dx = e.Key == Key.Left ? -step : e.Key == Key.Right ? step : 0;
            var dy = e.Key == Key.Up ? -step : e.Key == Key.Down ? step : 0;
            VM.MoveSelectedControl(dx, dy);
            e.Handled = true;
            return true;
        }

        var large = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var commandId = e.Key switch
        {
            Key.Left => large ? EditorCommandId.NudgeLargeLeft : EditorCommandId.NudgeLeft,
            Key.Right => large ? EditorCommandId.NudgeLargeRight : EditorCommandId.NudgeRight,
            Key.Up => large ? EditorCommandId.NudgeLargeUp : EditorCommandId.NudgeUp,
            Key.Down => large ? EditorCommandId.NudgeLargeDown : EditorCommandId.NudgeDown,
            _ => (EditorCommandId?)null
        };

        if (commandId.HasValue)
        {
            VM.TryExecuteEditorCommand(commandId.Value);
            e.Handled = true;
            return true;
        }

        return false;
    }

    private void MainWindow_KeyUp(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space)
            return;

        _isSpacePressed = false;
        if (!_isPanningViewport)
            UpdateDesignerViewportCursor();
    }

    private void CommandPaletteTextBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainWindowViewModel viewModel)
            return;

        if (e.Key == Key.Escape)
        {
            viewModel.CloseCommandPaletteView();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter)
        {
            viewModel.ExecuteSelectedCommandPaletteView();
            e.Handled = true;
        }
    }

    private void CommandPaletteListBox_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel viewModel)
            return;

        viewModel.ExecuteSelectedCommandPaletteView();
        e.Handled = true;
    }

    private async void ToolboxItem_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel || VM.IsUserPreviewMode) return;
        if (sender is not Border border || border.DataContext is not ToolboxItem item || !e.GetCurrentPoint(border).Properties.IsLeftButtonPressed) return;
        if (!VM.TryBeginProjectToolboxDrag(item)) { e.Handled = true; return; }
        TraceDesignerInteraction("DESIGNER_POINTER_PRESSED", e, "toolbox");
        BeginToolboxInteraction(e);
        var data = new DataObject();
        data.Set(ControlTypeDataFormat, item.Type);
        data.Set(ControlSourceDocumentDataFormat, VM.ActiveDocumentId);
        data.Set(ToolboxGestureDataFormat, Guid.NewGuid().ToString("N"));
        try { await DragDrop.DoDragDrop(e, data, DragDropEffects.Copy); }
        finally { FinishToolboxInteraction("toolbox-drag-completed"); }
    }

    private void DesignerCanvas_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel || VM.IsUserPreviewMode || IsInsideRightInspector(e.Source)) return;
        if (_designerInteractionMode != DesignerInteractionMode.None || _isDragging || _isResizing || _isResizingDesignSurface || _isResizingGridColumn || _isPanningViewport) return;
        if (!IsEmptyDesignerCanvasPress(e)) return;
        if (_inlineCanvasEditor is not null) { CloseInlineCanvasEditor(commitChanges: true); e.Handled = true; return; }
        _pendingContextMenuControlId = "";
        _isMarqueeSelecting = true;
        _isMarqueeToggle = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        _isMarqueeAdditive = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        _marqueeBaseSelection.Clear(); _marqueeBaseSelection.AddRange(VM.GetSelectedControls());
        _marqueeStart = _marqueeCurrent = GetDesignCanvasPosition(e);
        ClearGuideOverlay();
        CaptureDesignerInteraction(DesignerInteractionMode.Selecting, e, DesignerCanvas);
        e.Handled = true;
    }

    private void DesignerCanvas_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (IsGridControlInteraction) { GridControl_PointerMoved(e); return; }
        if (!_isMarqueeSelecting || _isPanningViewport || VM.IsUserPreviewMode) return;
        if (!DesignerPointerCanContinue(e)) return;
        _marqueeCurrent = GetDesignCanvasPosition(e);
        var selectionRect = CreateSelectionRect(_marqueeStart, _marqueeCurrent);
        if (selectionRect.Width >= MarqueeActivationThreshold || selectionRect.Height >= MarqueeActivationThreshold)
        {
            if (_designerInteractionMode == DesignerInteractionMode.Selecting)
            {
                _designerInteractionMode = DesignerInteractionMode.MarqueeSelecting;
                ClearSelectionOverlay();
                TraceDesignerInteraction("MARQUEE_STARTED", e);
            }
            RenderSelectionMarquee(selectionRect);
        }
        else ClearGuideOverlay();
        e.Handled = true;
    }

    private void DesignerCanvas_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        // Selection can replace the pressed wrapper before a right-button release.
        // Capture belongs to the stable Canvas; dispatch to the current wrapper.
        if (_pendingContextMenuControlId.Length > 0 && e.InitialPressMouseButton == MouseButton.Right)
        {
            if (VM.GetControl(_pendingContextMenuControlId) is not null && _wrapperByControlId.TryGetValue(_pendingContextMenuControlId, out var contextTarget)) Control_PointerReleased(contextTarget, e);
            else CancelPendingContextMenu();
            return;
        }
        if (IsGridControlInteraction) { GridControl_PointerReleased(e); return; }
        if (!_isMarqueeSelecting || !ReferenceEquals(e.Pointer, _designerPointer)) return;
        if (e.GetCurrentPoint(DesignerCanvas).Properties.IsLeftButtonPressed) return;
        if (_designerInteractionSession != VM.DocumentSessionId) { CancelDesignerInteraction("release-session-changed"); return; }
        RememberDesignerPointer(e);
        _marqueeCurrent = GetDesignCanvasPosition(e);
        var rectangle = CreateSelectionRect(_marqueeStart, _marqueeCurrent);
        var hasArea = _designerInteractionMode == DesignerInteractionMode.MarqueeSelecting;
        var toggle = _isMarqueeToggle; var additive = _isMarqueeAdditive;
        var selected = _marqueeBaseSelection.ToList();
        if (hasArea) TraceDesignerInteraction("MARQUEE_COMPLETED", e);
        FinishDesignerInteraction("released", e);
        _isMarqueeSelecting = _isMarqueeAdditive = _isMarqueeToggle = false;
        _marqueeBaseSelection.Clear();
        if (!hasArea)
        {
            if (!additive && !toggle) VM.ClearSelection();
        }
        else
        {
            var hits = GetControlsInSelection(rectangle);
            if (toggle)
            {
                foreach (var control in hits)
                    if (selected.Any(item => item.Id == control.Id)) selected.RemoveAll(item => item.Id == control.Id);
                    else selected.Add(control);
                VM.SelectControls(selected, hits.LastOrDefault(c => selected.Contains(c)) ?? selected.LastOrDefault());
            }
            else if (additive)
            {
                foreach (var control in hits.Where(c => selected.All(item => item.Id != c.Id))) selected.Add(control);
                VM.SelectControls(selected, hits.LastOrDefault() ?? selected.LastOrDefault());
            }
            else VM.SelectControls(hits, hits.LastOrDefault());
        }
        ClearGuideOverlay(); ClearSelectionOverlay(); RenderDesigner(); e.Handled = true;
    }

    private void DesignerCanvas_DragOver(object? sender, DragEventArgs e)
    {
        if (VM.IsUserPreviewMode)
        {
            e.DragEffects = DragDropEffects.None;
            ClearGuideOverlay();
            return;
        }

        if (VM.IsAxamlRoundTripDocument && e.Data.Get(ControlTypeDataFormat) is string sourceType &&
            !VM.CanInsertAxamlToolboxItem(sourceType))
        {
            e.DragEffects = DragDropEffects.None;
            e.Handled = true;
            return;
        }
        var position = GetDesignCanvasPosition(e);
        var target = VM.IsAxamlRoundTripDocument ? VM.FindDeepestContainerAt(position.X, position.Y) : null;
        if (SourceDropRestriction(target, position) is { } reason)
        { e.DragEffects = DragDropEffects.None; e.Handled = true; VM.StatusText = reason; ClearGuideOverlay(); return; }
        if (TryNativeGridToolboxPreview(e)) return;
        if (e.Data.Contains(ControlTypeDataFormat)) BeginToolboxInteraction();

        e.DragEffects = e.Data.Contains(ControlTypeDataFormat)
            ? DragDropEffects.Copy
            : DragDropEffects.None;

        if (e.DragEffects == DragDropEffects.Copy)
        {
            ClearGuideOverlay();
            RenderLayoutDropHint(VM.IsAxamlRoundTripDocument ? target : VM.FindDeepestContainerAt(position.X, position.Y), position);
        }
        else
        {
            ClearGuideOverlay();
        }
    }

    private void DesignerCanvas_Drop(object? sender, DragEventArgs e)
    {
        if (VM.IsUserPreviewMode)
            return;

        if (!e.Data.Contains(ControlTypeDataFormat))
            return;

        if (VM.IsAxamlRoundTripDocument && e.Data.Get(ControlTypeDataFormat) is string sourceType &&
            !VM.CanInsertAxamlToolboxItem(sourceType))
        {
            e.DragEffects = DragDropEffects.None;
            e.Handled = true;
            VM.StatusText = $"Для {sourceType} вставка в исходный AXAML пока недоступна.";
            return;
        }
        if (TryNativeGridToolboxDrop(e)) return;
        var appendCanvas=!_hasPendingAuthoredDesignerChange&&!_isDesignerRenderScheduled&&!VM.IsPropertyEditorFocused;
        using var canvasProfile=LayoutDropProfile.BeginIfEnabled(VM.ActiveDocumentId,"toolbox",(code,detail)=>VM.TraceDocumentDebug(code,detail,toOutput:true));
        using var canvasStage=LayoutDropProfile.Stage("CanvasToolboxDrop");
        BeginToolboxInteraction();
        try
        {
            var type = e.Data.Get(ControlTypeDataFormat) as string;
            if (string.IsNullOrWhiteSpace(type))
                return;

            var targetDocumentId = e.Data.Contains(ControlSourceDocumentDataFormat)
                ? e.Data.Get(ControlSourceDocumentDataFormat) as string ?? VM.ActiveDocumentId
                : VM.ActiveDocumentId;

            // При drop ищем самый глубокий контейнер под курсором и уже в его локальных координатах
            // создаем новый контрол. Благодаря этому drag работает и для вложенных Border/Grid.
            var position = GetDesignCanvasPosition(e);
            var targetContainer = VM.FindDeepestContainerAt(position.X, position.Y);
            if (SourceDropRestriction(targetContainer, position) is { } reason)
            {
                VM.StatusText = reason;
                e.DragEffects = DragDropEffects.None;
                e.Handled = true;
                ClearGuideOverlay();
                return;
            }
            var created = VM.TryCreateControlFromToolboxDrop(
                type,
                position.X,
                position.Y,
                targetContainer?.Id,
                IsSnapBypassed(e.KeyModifiers),
                targetDocumentId);
            if (created is null)
            {
                e.DragEffects = DragDropEffects.None;
                ClearGuideOverlay();
                return;
            }

            _designerInteractionControlId = created.Id;
            if(appendCanvas)TryAppendLegacyCanvasControl(created);
            ClearGuideOverlay();
            e.Handled = true;
        }
        finally { FinishToolboxInteraction("toolbox-drop"); }
    }

    private void RenderDesigner()
    {
        LayoutDropProfile.Note("RenderDesigner");
        using var profileStage = LayoutDropProfile.Stage("RebuildVisualTree");
        if (_attachedViewModel is null)
            return;

        _designerRenderTimer.Stop(); _isDesignerRenderScheduled = false;
        _pendingInspectorChange = null;
        var dropChange = _nativeDropVisualChange; _nativeDropVisualChange = null;
        var allowIncremental=!_hasPendingAuthoredDesignerChange;_hasPendingAuthoredDesignerChange=false;
        if(dropChange is not null)LayoutDropProfile.Count("NativeDropHintReceived");
        var nativeMeasured = false;
        if (dropChange?.AddedControlId.Length > 0) RefreshNativeCanvasThemeScope();
        if (allowIncremental&&dropChange is not null && VM.UsesNativeLayout && !VM.IsUserPreviewMode
            && dropChange.Session == VM.DocumentSessionId && dropChange.Fingerprint == VM.GridDropLayoutKey
            && (_nativeRenderedSelection == NativeSelectionStamp()
                || (dropChange.AddedControlId.Length > 0 && _nativeRenderedSelectionCount <= 1 && !VM.HasMultipleSelection)))
        {
            LayoutDropProfile.Count("NativeDropReuseEligible");
            MeasureNativeDesignerLayout(VM.PreviewFormWidth, VM.PreviewFormHeight); nativeMeasured = true;
            if (TryUpdateNativeDropVisuals(dropChange))
            {
                ClearGuideOverlay(); RenderIdleSelectionOverlay(); RenderControlNameBadge();
                RenderNativeGridEditorOverlay(); RenderMiniMap();
                _nativeRenderedSelection = NativeSelectionStamp(); _nativeRenderedSelectionCount = VM.SelectedControlIds.Count;
                _renderedPrimaryControlId=VM.SelectedControl?.Id??"";
                VM.MarkCanvasRenderedDocument("NativeDropPlacement", _wrapperByControlId.Count, _previewRowsBySourceKey.Values.Sum(item => item.Rows.Count));
                return;
            }
        }

        var renderStopwatch = Stopwatch.StartNew();
        DesignerSurface.ReportHostDiagnostic("DESIGNER_SURFACE_RENDER_START", $"document={VM.ActiveDocumentId}; controls={VM.Controls.Count}");
        RefreshPreviewMetrics();
        RefreshNativeCanvasThemeScope();
        _isApplyingTextChanges = true;

        try
        {
            // Поверхность в дизайнере имитирует реальную форму:
            // отдельно рисуем "рамку окна", сетку, слой направляющих и сами контролы.
            var surfaceWidth = VM.PreviewFormWidth;
            var surfaceHeight = VM.PreviewFormHeight;
            var chromeHeight = VM.FormHasSystemDecorations ? DesignPreviewChromeHeight : 0;

            DesignSurfaceHost.Width = surfaceWidth;
            DesignSurfaceHost.Height = surfaceHeight + chromeHeight;

            DesignSurfaceTitleBar.Width = surfaceWidth;
            DesignSurfaceTitleBar.Height = chromeHeight;
            DesignSurfaceTitleBar.IsVisible = chromeHeight > 0;

            DesignSurfaceBorder.Width = surfaceWidth;
            DesignSurfaceBorder.Height = surfaceHeight;
            DesignSurfaceBorder.CornerRadius = chromeHeight > 0
                ? new CornerRadius(0, 0, 10, 10)
                : new CornerRadius(10);

            Canvas.SetTop(DesignSurfaceBorder, chromeHeight);
            Canvas.SetTop(GridOverlayCanvas, chromeHeight);
            Canvas.SetTop(GuideOverlayCanvas, chromeHeight);
            Canvas.SetTop(DesignerCanvas, chromeHeight);
            Canvas.SetTop(SelectionOverlayCanvas, chromeHeight);

            Canvas.SetLeft(DesignResizeHandle, Math.Max(0, surfaceWidth - 10));
            Canvas.SetTop(DesignResizeHandle, Math.Max(0, surfaceHeight + chromeHeight - 10));
            ApplySurfaceZoom();

            RenderGridOverlay();
            GuideOverlayCanvas.Children.Clear();
            SelectionOverlayCanvas.Children.Clear();
            DesignerCanvas.Children.Clear();
            _wrapperByControlId.Clear();
            _nativeContentKeys.Clear();

            VM.AxamlLayoutBounds = VM.ActiveAxamlSourceDocument is { } axaml
                ? AxamlLayoutProjection.Arrange(axaml, VM.Controls, surfaceWidth, surfaceHeight)
                : new Dictionary<string, Rect>();
            if (VM.UsesNativeLayout && !nativeMeasured) MeasureNativeDesignerLayout(surfaceWidth, surfaceHeight);
            MeasureLegacyManagedCanvasLayouts();

            if (!VM.IsUserPreviewMode && VM.Controls.Count == 0)
            {
                DesignerCanvas.Children.Add(CreateEmptyStateCard());
            }

            AddControlsToCanvas(
                DesignerCanvas,
                null,
                VM.DesignWidth,
                VM.DesignHeight,
                VM.PreviewFormWidth,
                VM.PreviewFormHeight,
                VM.IsUserPreviewMode);

            RenderIdleSelectionOverlay();
            RenderControlNameBadge();
            RenderNativeGridEditorOverlay();
            RestoreNativeGridDropOverlay();
            RenderMiniMap();
            _nativeRenderedSelection = NativeSelectionStamp();
            _nativeRenderedSelectionCount = VM.SelectedControlIds.Count;
            _renderedPrimaryControlId=VM.SelectedControl?.Id??"";
            VM.MarkCanvasRenderedDocument(
                "RenderDesigner",
                _wrapperByControlId.Count,
                _previewRowsBySourceKey.Values.Sum(item => item.Rows.Count));
        }
        finally
        {
            _isApplyingTextChanges = false;
            renderStopwatch.Stop();
            DesignerSurface.ReportHostDiagnostic(
                "DESIGNER_SURFACE_RENDER_END",
                $"document={VM.ActiveDocumentId}; controls={VM.Controls.Count}; elapsedMs={renderStopwatch.Elapsed.TotalMilliseconds:0.0}");
        }
    }

    private void AddControlsToCanvas(
        Canvas host,
        DesignControlModel? parent,
        double baseParentWidth,
        double baseParentHeight,
        double actualParentWidth,
        double actualParentHeight,
        bool useUserPreview)
    {
        var children = GetActiveChildControls(parent?.Id)
            .Where(model => !useUserPreview || model.IsVisible)
            .ToList();
        if (children.Count == 0)
            return;

        if (VM.IsAxamlRoundTripDocument || VM.UsesNativeLayout || children.All(c => VM.AxamlLayoutBounds.ContainsKey(c.Id)))
        {
            var layoutBounds = VM.UsesNativeLayout ? VM.NativeLayoutBounds : VM.AxamlLayoutBounds;
            foreach (var child in children)
                if (layoutBounds.TryGetValue(child.Id, out var bounds))
                    if (bounds.Width > 0 && bounds.Height > 0) AddRenderedControl(host, child, bounds, useUserPreview);
            return;
        }

        var layoutMode = parent is null
            ? DesignerLayoutModes.NormalizeMode(VM.SurfaceLayoutMode)
            : VM.GetLayoutModeForControl(parent);

        if (DesignerLayoutModes.IsAbsolute(layoutMode))
        {
            foreach (var child in children)
            {
                var frame = new Rect(child.X, child.Y, child.Width, child.Height);
                AddRenderedControl(host, child, frame, useUserPreview);
            }

            return;
        }

        var orientation = parent is null ? VM.SurfaceLayoutOrientation : parent.LayoutOrientation;
        var spacing = parent is null ? VM.SurfaceLayoutSpacing : parent.LayoutSpacing;
        var columns = parent is null ? VM.SurfaceLayoutColumns : parent.Columns;
        var rows = parent is null ? VM.SurfaceLayoutRows : parent.Rows;
        var padding = parent?.Padding ?? 0;

        var snapshots = children
            .Select(child => new LayoutArrangementHelper.ChildSnapshot(
                child.Id,
                child.Width,
                child.Height,
                child.GridRow,
                child.GridColumn,
                child.GridRowSpan,
                child.GridColumnSpan,
                child.StackOrder))
            .ToList();
        var frames = LayoutArrangementHelper.ArrangeChildren(
            layoutMode,
            orientation,
            spacing,
            columns,
            rows,
            padding,
            actualParentWidth,
            actualParentHeight,
            snapshots)
            .ToDictionary(frame => frame.Id, StringComparer.Ordinal);

        foreach (var child in children)
        {
            if (!frames.TryGetValue(child.Id, out var frame))
                continue;

            AddRenderedControl(host, child, new Rect(frame.X, frame.Y, frame.Width, frame.Height), useUserPreview);
        }
    }

    private void AddRenderedControl(Canvas host, DesignControlModel model, Rect frame, bool useUserPreview)
    {
        var wrapper = CreateDesignerWrapper(model, frame.Width, frame.Height);
        _wrapperByControlId[model.Id] = wrapper;
        Canvas.SetLeft(wrapper, frame.X);
        Canvas.SetTop(wrapper, frame.Y);
        wrapper.ZIndex = VM.GetCanvasVisualZIndex(model);
        host.Children.Add(wrapper);
    }

    private static DesignControlModel CreateRenderModel(DesignControlModel model, double renderedWidth, double renderedHeight)
    {
        var clone = model.Clone();
        clone.Id = model.Id;
        clone.Width = renderedWidth;
        clone.Height = renderedHeight;
        return clone;
    }

    public void ShowAxamlImportReport()
    {
        var window = new Window
        {
            Title = "AXAML Import Report", Width = 960, Height = 680,
            MinWidth = 480, MinHeight = 320,
            Content = new TextBox
            {
                Text = VM.ActiveAxamlCapabilityReport?.Structure?.Format() ?? "Отчёт AXAML Import отсутствует.",
                IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap,
                Margin = new Thickness(12)
            }
        };
        window.Show(this);
    }

    private Control CreateEmptyStateCard()
    {
        if (VM.ActiveAxamlCapabilityReport?.Structure is { EmptyProjectionMessage.Length: > 0 } report)
        {
            var details = new Button { Content = "Подробнее" };
            details.Click += (_, _) => ShowAxamlImportReport();
            var message = new Border
            {
                Width = 440, Padding = new Thickness(16), Background = Brushes.White,
                Child = new StackPanel { Spacing = 12, Children =
                {
                    new TextBlock { Text = report.EmptyProjectionMessage, TextWrapping = TextWrapping.Wrap }, details
                } }
            };
            Canvas.SetLeft(message, 24); Canvas.SetTop(message, 24);
            return message;
        }
        var card = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#F8FAFC")),
            BorderBrush = new SolidColorBrush(Color.Parse("#CBD5E1")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(16),
            Width = 320,
            Child = new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    new TextBlock
                    {
                        Text = "Перетащите элементы сюда",
                        FontSize = 18,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = new SolidColorBrush(Color.Parse("#0F172A"))
                    },
                    new TextBlock
                    {
                        Text = "Собирайте форму визуально, меняйте размеры, а справа настраивайте текст, цвета, шрифты, изображения и привязку DataGrid.",
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = new SolidColorBrush(Color.Parse("#475569"))
                    }
                }
            },
            IsHitTestVisible = false
        };

        Canvas.SetLeft(card, 24);
        Canvas.SetTop(card, 24);
        return card;
    }

    private void RenderGridOverlay()
    {
        // Сетка нужна только как визуальная опора при компоновке.
        // Сами контролы живут на отдельном Canvas поверх нее.
        GridOverlayCanvas.Children.Clear();

        if (_attachedViewModel is null || VM.IsUserPreviewMode || !VM.IsDesignerGridVisible)
            return;

        var step = Math.Max(10, VM.SnapStep);
        var minorBrush = ParseBrush(VM.SurfaceGridMinorColor, "#DCE4EE");
        var majorBrush = ParseBrush(VM.SurfaceGridMajorColor, "#B7C7DA");
        var surfaceWidth = VM.PreviewFormWidth;
        var surfaceHeight = VM.PreviewFormHeight;

        var verticalIndex = 1;
        for (double x = step; x < surfaceWidth; x += step, verticalIndex++)
        {
            GridOverlayCanvas.Children.Add(new Line
            {
                StartPoint = new Point(x, 0),
                EndPoint = new Point(x, surfaceHeight),
                Stroke = verticalIndex % 5 == 0 ? majorBrush : minorBrush,
                StrokeThickness = 1,
                IsHitTestVisible = false
            });
        }

        var horizontalIndex = 1;
        for (double y = step; y < surfaceHeight; y += step, horizontalIndex++)
        {
            GridOverlayCanvas.Children.Add(new Line
            {
                StartPoint = new Point(0, y),
                EndPoint = new Point(surfaceWidth, y),
                Stroke = horizontalIndex % 5 == 0 ? majorBrush : minorBrush,
                StrokeThickness = 1,
                IsHitTestVisible = false
            });
        }

        // Native JSON uses measured track rulers. Keep only the background mesh here.
        if (VM.UsesNativeLayout) return;
        RenderLayoutGridOverlay(
            0,
            0,
            surfaceWidth,
            surfaceHeight,
            VM.SurfaceLayoutMode,
            VM.SurfaceLayoutColumns,
            VM.SurfaceLayoutRows,
            VM.SurfaceGridColumnDefinitions,
            VM.SurfaceGridRowDefinitions);

        foreach (var container in VM.Controls.Where(control => control.ShowGridLines && VM.GetLayoutModeForControl(control) == DesignerLayoutModes.Grid))
        {
            if (!_wrapperByControlId.TryGetValue(container.Id, out var wrapper))
                continue;
            var origin = wrapper.TranslatePoint(new Point(0, 0), GridOverlayCanvas);
            if (origin is null)
                continue;

            RenderLayoutGridOverlay(
                origin.Value.X,
                origin.Value.Y,
                Math.Max(1, wrapper.Width),
                Math.Max(1, wrapper.Height),
                VM.GetLayoutModeForControl(container),
                container.Columns,
                container.Rows,
                container.GridColumnDefinitions,
                container.GridRowDefinitions);
        }
    }

    private void RenderLayoutGridOverlay(
        double offsetX,
        double offsetY,
        double width,
        double height,
        string layoutMode,
        int columns,
        int rows,
        string? columnDefinitions,
        string? rowDefinitions)
    {
        if (DesignerLayoutModes.NormalizeMode(layoutMode) != DesignerLayoutModes.Grid)
            return;

        var normalizedColumns = Math.Max(1, columns);
        var normalizedRows = Math.Max(1, rows);
        var brush = new SolidColorBrush(Color.FromArgb(150, 37, 99, 235));
        var labelBrush = new SolidColorBrush(Color.Parse("#1D4ED8"));
        var columnLabels = BuildLayoutDefinitionLabels(columnDefinitions, normalizedColumns);
        var rowLabels = BuildLayoutDefinitionLabels(rowDefinitions, normalizedRows);

        for (var column = 1; column < normalizedColumns; column++)
        {
            var x = offsetX + (width / normalizedColumns * column);
            GridOverlayCanvas.Children.Add(new Line
            {
                StartPoint = new Point(x, offsetY),
                EndPoint = new Point(x, offsetY + height),
                Stroke = brush,
                StrokeThickness = 1.4,
                StrokeDashArray = new Avalonia.Collections.AvaloniaList<double> { 4, 4 },
                IsHitTestVisible = false
            });
        }

        for (var column = 0; column < normalizedColumns; column++)
        {
            var x = offsetX + (width / normalizedColumns * column);
            AddLayoutGridBadge(
                GridOverlayCanvas,
                $"{column}: {columnLabels[column]}",
                x + 4,
                offsetY + 4,
                labelBrush);
        }

        for (var row = 1; row < normalizedRows; row++)
        {
            var y = offsetY + (height / normalizedRows * row);
            GridOverlayCanvas.Children.Add(new Line
            {
                StartPoint = new Point(offsetX, y),
                EndPoint = new Point(offsetX + width, y),
                Stroke = brush,
                StrokeThickness = 1.4,
                StrokeDashArray = new Avalonia.Collections.AvaloniaList<double> { 4, 4 },
                IsHitTestVisible = false
            });
        }

        for (var row = 0; row < normalizedRows; row++)
        {
            var y = offsetY + (height / normalizedRows * row);
            AddLayoutGridBadge(
                GridOverlayCanvas,
                $"{row}: {rowLabels[row]}",
                offsetX + 4,
                y + 24,
                labelBrush);
        }
    }

    private static IReadOnlyList<string> BuildLayoutDefinitionLabels(string? definitions, int count)
    {
        var labels = (definitions ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .ToList();

        if (labels.Count == 0)
            labels = Enumerable.Repeat("*", Math.Max(1, count)).ToList();

        while (labels.Count < count)
            labels.Add("*");

        return labels.Take(Math.Max(1, count)).ToList();
    }

    private static void AddLayoutGridBadge(Canvas host, string text, double left, double top, IBrush foreground)
    {
        var badge = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(220, 239, 246, 255)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(210, 147, 197, 253)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(5, 1),
            Child = new TextBlock
            {
                Text = text,
                FontSize = 10,
                FontWeight = FontWeight.SemiBold,
                Foreground = foreground
            },
            IsHitTestVisible = false
        };

        Canvas.SetLeft(badge, left);
        Canvas.SetTop(badge, top);
        host.Children.Add(badge);
    }

    private void ClearGuideOverlay()
    {
        _highlightedContainerId = "";
        GuideOverlayCanvas.Children.Clear();
        GuideOverlayCanvas.ClearValue(Visual.ZIndexProperty);
    }

    private void ClearSelectionOverlay()
    {
        SelectionOverlayCanvas.Children.Clear();
    }

    private void RenderIdleSelectionOverlay()
    {
        ClearSelectionOverlay();

        if (_attachedViewModel is null || VM.IsUserPreviewMode || !VM.HasMultipleSelection)
            return;

        var selectedRoots = VM.GetVisibleEditableSelectedRootControls();
        if (selectedRoots.Count <= 1)
            return;

        RenderSelectionBounds(selectedRoots, SelectionOverlayCanvas, includeToolbar: VM.IsSelectionToolbarEnabled);
    }

    private void RenderLayoutDropHint(DesignControlModel? container, Point pointerPosition)
    {
        var host = container;
        var layoutMode = host is null
            ? DesignerLayoutModes.NormalizeMode(VM.SurfaceLayoutMode)
            : VM.GetLayoutModeForControl(host);

        if (host is null && DesignerLayoutModes.IsAbsolute(layoutMode))
            return;

        if (host is not null && DesignerLayoutModes.IsAbsolute(layoutMode))
        {
            RenderContainerHighlight(host);
            return;
        }

        var bounds = host is null
            ? new Rect(0, 0, VM.PreviewFormWidth, VM.PreviewFormHeight)
            : GetAbsoluteBounds(host);

        if (layoutMode == DesignerLayoutModes.Grid)
        {
            RenderGridCellDropHint(host, bounds, pointerPosition);
            return;
        }

        if (layoutMode == DesignerLayoutModes.Stack)
        {
            RenderStackInsertDropHint(host, bounds, pointerPosition);
            return;
        }

        if (host is not null)
            RenderContainerHighlight(host);
    }

    private void RenderGridCellDropHint(DesignControlModel? host, Rect bounds, Point pointerPosition)
    {
        if (VM.UsesNativeLayout)
        {
            UpdateNativeGridDropPreview(pointerPosition, _draggedModel ?? VM.CreateGridDropPrototype(DesignerControlTypes.Button));
            return;
        }
        Rect cell;
        int row, column;
        if (VM.IsAxamlRoundTripDocument)
        {
            if (host is null || !VM.TryResolveSourceGridCell(host.Id, pointerPosition, out row, out column, out cell, out _))
                return;
        }
        else
        {
            var columns = Math.Max(1, host?.Columns ?? VM.SurfaceLayoutColumns);
            var rows = Math.Max(1, host?.Rows ?? VM.SurfaceLayoutRows);
            var cellWidth = Math.Max(1, bounds.Width / columns);
            var cellHeight = Math.Max(1, bounds.Height / rows);
            column = Math.Clamp((int)Math.Floor((pointerPosition.X - bounds.X) / cellWidth), 0, columns - 1);
            row = Math.Clamp((int)Math.Floor((pointerPosition.Y - bounds.Y) / cellHeight), 0, rows - 1);
            cell = new Rect(bounds.X + column * cellWidth, bounds.Y + row * cellHeight, cellWidth, cellHeight);
        }
        var rect = new Rectangle
        {
            Width = cell.Width,
            Height = cell.Height,
            Stroke = new SolidColorBrush(Color.Parse("#F59E0B")),
            StrokeThickness = 2,
            Fill = new SolidColorBrush(Color.FromArgb(32, 245, 158, 11)),
            IsHitTestVisible = false
        };

        Canvas.SetLeft(rect, cell.X);
        Canvas.SetTop(rect, cell.Y);
        GuideOverlayCanvas.Children.Add(rect);

        AddLayoutDropLabel(
            $"Grid cell {row},{column}",
            Math.Clamp(cell.X + 8, 0, Math.Max(0, VM.PreviewFormWidth - 150)),
            Math.Max(0, cell.Y - 24));
    }

    private void RenderStackInsertDropHint(DesignControlModel? host, Rect bounds, Point pointerPosition)
    {
        var orientation = DesignerLayoutModes.NormalizeOrientation(host?.LayoutOrientation ?? VM.SurfaceLayoutOrientation);
        var children = VM.GetChildControls(host?.Id)
            .Select(GetAbsoluteBounds)
            .OrderBy(bound => orientation == DesignerLayoutModes.Horizontal ? bound.X : bound.Y)
            .ToList();
        var insertion = children.Count;
        var probe = orientation == DesignerLayoutModes.Horizontal ? pointerPosition.X : pointerPosition.Y;

        for (var index = 0; index < children.Count; index++)
        {
            var midpoint = orientation == DesignerLayoutModes.Horizontal
                ? children[index].X + children[index].Width / 2
                : children[index].Y + children[index].Height / 2;
            if (probe < midpoint)
            {
                insertion = index;
                break;
            }
        }

        var coordinate = insertion >= children.Count
            ? (children.Count == 0
                ? (orientation == DesignerLayoutModes.Horizontal ? bounds.X + 10 : bounds.Y + 10)
                : (orientation == DesignerLayoutModes.Horizontal ? children[^1].Right + 4 : children[^1].Bottom + 4))
            : (orientation == DesignerLayoutModes.Horizontal ? children[insertion].X - 4 : children[insertion].Y - 4);

        var line = new Line
        {
            StartPoint = orientation == DesignerLayoutModes.Horizontal
                ? new Point(coordinate, bounds.Y + 4)
                : new Point(bounds.X + 4, coordinate),
            EndPoint = orientation == DesignerLayoutModes.Horizontal
                ? new Point(coordinate, bounds.Bottom - 4)
                : new Point(bounds.Right - 4, coordinate),
            Stroke = new SolidColorBrush(Color.Parse("#F59E0B")),
            StrokeThickness = 3,
            IsHitTestVisible = false
        };

        GuideOverlayCanvas.Children.Add(line);
        AddLayoutDropLabel(
            children.Count == 0 ? "Drop controls here" : $"Insert at {insertion}",
            Math.Clamp(bounds.X + 8, 0, Math.Max(0, VM.PreviewFormWidth - 150)),
            Math.Max(0, bounds.Y - 24));
    }

    private void AddLayoutDropLabel(string text, double left, double top)
    {
        var label = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#FFFBEB")),
            BorderBrush = new SolidColorBrush(Color.Parse("#F59E0B")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(8, 3),
            Child = new TextBlock
            {
                Text = text,
                FontSize = 11,
                FontWeight = FontWeight.SemiBold,
                Foreground = new SolidColorBrush(Color.Parse("#92400E"))
            },
            IsHitTestVisible = false
        };

        Canvas.SetLeft(label, left);
        Canvas.SetTop(label, top);
        GuideOverlayCanvas.Children.Add(label);
    }

    private void RenderContainerHighlight(DesignControlModel? container)
    {
        _highlightedContainerId = container?.Id ?? "";

        if (container is null)
            return;

        // Во время drag подсвечиваем контейнер, в который сейчас потенциально упадет контрол.
        var position = VM.GetAbsolutePosition(container);
        GuideOverlayCanvas.Children.Add(new Rectangle
        {
            Width = Math.Max(0, container.Width),
            Height = Math.Max(0, container.Height),
            Stroke = new SolidColorBrush(Color.Parse("#F59E0B")),
            StrokeThickness = 2,
            StrokeDashArray = new AvaloniaList<double> { 6, 4 },
            Fill = new SolidColorBrush(Color.FromArgb(18, 245, 158, 11)),
            IsHitTestVisible = false
        });

        if (GuideOverlayCanvas.Children[^1] is Rectangle highlight)
        {
            Canvas.SetLeft(highlight, position.X);
            Canvas.SetTop(highlight, position.Y);
        }

        var label = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#FFFBEB")),
            BorderBrush = new SolidColorBrush(Color.Parse("#F59E0B")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(8, 3),
            Child = new TextBlock
            {
                Text = $"Drop into {container.Name}",
                FontSize = 11,
                FontWeight = FontWeight.SemiBold,
                Foreground = new SolidColorBrush(Color.Parse("#92400E"))
            },
            IsHitTestVisible = false
        };

        Canvas.SetLeft(label, Math.Max(0, position.X + 8));
        Canvas.SetTop(label, Math.Max(0, position.Y - 24));
        GuideOverlayCanvas.Children.Add(label);
    }

    private void RenderContainerPaddingHighlight(DesignControlModel? container)
    {
        if (container is null || container.Padding <= 0)
            return;

        var innerBounds = GetContainerInnerBounds(container);
        if (innerBounds.Width <= 1 || innerBounds.Height <= 1)
            return;

        var paddingRect = new Rectangle
        {
            Width = innerBounds.Width,
            Height = innerBounds.Height,
            Stroke = new SolidColorBrush(Color.Parse("#38BDF8")),
            StrokeThickness = 1.5,
            StrokeDashArray = new AvaloniaList<double> { 4, 3 },
            Fill = new SolidColorBrush(Color.FromArgb(10, 56, 189, 248)),
            IsHitTestVisible = false
        };

        Canvas.SetLeft(paddingRect, innerBounds.X);
        Canvas.SetTop(paddingRect, innerBounds.Y);
        GuideOverlayCanvas.Children.Add(paddingRect);
    }

    private void DrawGuideLine(bool isVertical, double coordinate)
    {
        // Линия рисуется на отдельном overlay-слое и служит только подсказкой выравнивания.
        var surfaceWidth = VM.PreviewFormWidth;
        var surfaceHeight = VM.PreviewFormHeight;
        GuideOverlayCanvas.Children.Add(new Line
        {
            StartPoint = isVertical ? new Point(coordinate, 0) : new Point(0, coordinate),
            EndPoint = isVertical ? new Point(coordinate, surfaceHeight) : new Point(surfaceWidth, coordinate),
            Stroke = new SolidColorBrush(Color.Parse("#EC4899")),
            StrokeThickness = 2,
            IsHitTestVisible = false
        });
    }

    private static Rect CreateSelectionRect(Point start, Point end)
    {
        var x = Math.Min(start.X, end.X);
        var y = Math.Min(start.Y, end.Y);
        var width = Math.Abs(end.X - start.X);
        var height = Math.Abs(end.Y - start.Y);
        return new Rect(x, y, width, height);
    }

    private void RenderSelectionMarquee(Rect selectionRect)
    {
        ClearGuideOverlay();

        if (selectionRect.Width < 1 || selectionRect.Height < 1)
            return;

        var marquee = new Rectangle
        {
            Width = selectionRect.Width,
            Height = selectionRect.Height,
            Stroke = new SolidColorBrush(Color.Parse("#2563EB")),
            StrokeThickness = 2,
            StrokeDashArray = new AvaloniaList<double> { 5, 3 },
            Name = "DesignerSelectionMarquee",
            Fill = new SolidColorBrush(Color.FromArgb(36, 37, 99, 235)),
            IsHitTestVisible = false
        };

        Canvas.SetLeft(marquee, selectionRect.X);
        Canvas.SetTop(marquee, selectionRect.Y);
        GuideOverlayCanvas.Children.Add(marquee);
    }

    private void RenderSelectionBounds(
        IEnumerable<DesignControlModel> controls,
        Canvas? host = null,
        bool includeToolbar = false)
    {
        host ??= GuideOverlayCanvas;
        var bounds = controls
            .Select(GetAbsoluteBounds)
            .ToList();

        if (bounds.Count == 0)
            return;

        var left = bounds.Min(bound => bound.X);
        var top = bounds.Min(bound => bound.Y);
        var right = bounds.Max(bound => bound.Right);
        var bottom = bounds.Max(bound => bound.Bottom);

        var outline = new Rectangle
        {
            Width = Math.Max(0, right - left),
            Height = Math.Max(0, bottom - top),
            Stroke = new SolidColorBrush(Color.Parse("#2563EB")),
            StrokeThickness = 2,
            StrokeDashArray = new AvaloniaList<double> { 8, 4 },
            Fill = new SolidColorBrush(Color.FromArgb(12, 37, 99, 235)),
            IsHitTestVisible = false
        };

        Canvas.SetLeft(outline, left);
        Canvas.SetTop(outline, top);
        host.Children.Add(outline);

        if (includeToolbar)
            RenderSelectionToolbar(host, new Rect(left, top, right - left, bottom - top));
    }

    private void RenderSelectionToolbar(Canvas host, Rect bounds)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return;

        var toolbar = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#0F172A")),
            BorderBrush = new SolidColorBrush(Color.Parse("#1E3A8A")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(6),
            BoxShadow = new BoxShadows(new BoxShadow
            {
                Blur = 18,
                OffsetY = 6,
                Color = Color.FromArgb(34, 15, 23, 42)
            }),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                Children =
                {
                    CreateSelectionToolbarButton("L", VM.AlignSelectionLeftCommand, "Align left"),
                    CreateSelectionToolbarButton("T", VM.AlignSelectionTopCommand, "Align top"),
                    CreateSelectionToolbarButton("R", VM.AlignSelectionRightCommand, "Align right"),
                    CreateSelectionToolbarButton("B", VM.AlignSelectionBottomCommand, "Align bottom"),
                    CreateSelectionToolbarButton("CX", VM.AlignSelectionCenterCommand, "Align center"),
                    CreateSelectionToolbarButton("CY", VM.AlignSelectionMiddleCommand, "Align middle"),
                    CreateSelectionToolbarButton("DH", VM.DistributeSelectionHorizontalCommand, "Distribute horizontal"),
                    CreateSelectionToolbarButton("DV", VM.DistributeSelectionVerticalCommand, "Distribute vertical"),
                    CreateSelectionToolbarButton("W", VM.MatchSelectionWidthCommand, "Same width"),
                    CreateSelectionToolbarButton("H", VM.MatchSelectionHeightCommand, "Same height")
                }
            }
        };

        toolbar.PointerPressed += (_, e) => e.Handled = true;
        toolbar.PointerMoved += (_, e) => e.Handled = true;
        toolbar.PointerReleased += (_, e) => e.Handled = true;

        Canvas.SetLeft(toolbar, Math.Clamp(bounds.X, 0, Math.Max(0, VM.PreviewFormWidth - 300)));
        Canvas.SetTop(toolbar, Math.Max(0, bounds.Y - 44));
        host.Children.Add(toolbar);
    }

    private static Button CreateSelectionToolbarButton(object content, System.Windows.Input.ICommand command, string tooltip)
    {
        var button = new Button
        {
            Content = content,
            Command = command,
            Width = 30,
            Height = 28,
            Padding = new Thickness(0),
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brushes.White,
            Background = new SolidColorBrush(Color.Parse("#1E293B")),
            BorderBrush = new SolidColorBrush(Color.Parse("#334155")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6)
        };

        ToolTip.SetTip(button, tooltip);
        return button;
    }

    private static Button CreateSelectionToolbarButton(string text, System.Windows.Input.ICommand command, string tooltip)
    {
        return CreateSelectionToolbarButton(new TextBlock
        {
            Text = text,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        }, command, tooltip);
    }

    private IReadOnlyList<DesignControlModel> GetControlsInSelection(Rect selectionRect)
    {
        var hitControls = VM.Controls
            .Where(control => control.IsVisible)
            .Where(control => !VM.IgnoreLockedDuringSelection || !control.IsLocked)
            .Where(control => RectanglesIntersect(selectionRect, GetAbsoluteBounds(control)))
            .OrderBy(control => GetAbsoluteBounds(control).Y)
            .ThenBy(control => GetAbsoluteBounds(control).X)
            .ToList();

        return hitControls
            .Where(control => !hitControls.Any(other => other.Id != control.Id && IsDescendantOf(control, other)))
            .ToList();
    }

    private Rect GetAbsoluteBounds(DesignControlModel control)
    {
        if (_wrapperByControlId.TryGetValue(control.Id, out var wrapper))
        {
            var transform = wrapper.TransformToVisual(DesignerCanvas);
            if (transform.HasValue)
            {
                var width = wrapper.Bounds.Width > 0 ? wrapper.Bounds.Width : control.Width;
                var height = wrapper.Bounds.Height > 0 ? wrapper.Bounds.Height : control.Height;
                return new Rect(new Size(Math.Max(0,width),Math.Max(0,height))).TransformToAABB(transform.Value);
            }
        }

        var position = VM.GetAbsolutePosition(control);
        return new Rect(position.X, position.Y, Math.Max(0, control.Width), Math.Max(0, control.Height));
    }

    private bool IsDescendantOf(DesignControlModel control, DesignControlModel ancestor)
    {
        var parent = VM.GetControl(control.ParentId);

        while (parent is not null)
        {
            if (parent.Id == ancestor.Id)
                return true;

            parent = VM.GetControl(parent.ParentId);
        }

        return false;
    }

    private void BuildSnapCandidateSnapshot(IEnumerable<DesignControlModel> excludedControls)
    {
        var excludedIds = excludedControls
            .Select(control => control.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        _snapCandidates.Clear();
        foreach (var control in VM.Controls)
        {
            if (excludedIds.Contains(control.Id) || !control.IsVisible)
                continue;

            _snapCandidates.Add(new CanvasSnapCandidate(
                control.Id,
                control.ParentId ?? string.Empty,
                GetAbsoluteBounds(control)));
        }
    }

    private void ClearSnapCandidateSnapshot()
    {
        _snapCandidates.Clear();
    }

    private static bool RectanglesIntersect(Rect first, Rect second)
    {
        return first.X < second.Right
            && first.Right > second.X
            && first.Y < second.Bottom
            && first.Bottom > second.Y;
    }

    private double ActiveSnapThreshold => Math.Clamp(VM.SnapThreshold, 1, 40);

    private static bool IsSnapBypassed(KeyModifiers keyModifiers)
    {
        return keyModifiers.HasFlag(KeyModifiers.Alt);
    }

    private double ApplyGridSnap(double value, KeyModifiers keyModifiers)
    {
        return !VM.IsCanvasSnappingEnabled || IsSnapBypassed(keyModifiers) ? value : VM.Snap(value);
    }

    private bool ShouldUseControlSnap(KeyModifiers keyModifiers)
    {
        return VM.IsCanvasSnappingEnabled && VM.IsControlSnapEnabled && !IsSnapBypassed(keyModifiers);
    }

    private void UpdateDragGuides(DesignControlModel active)
    {
        ClearGuideOverlay();

        // Ищем кандидатов только среди соседей в том же контейнере:
        // тогда линии выравнивания не "прилипают" к элементам из других уровней вложенности.
        var activeAbsolute = VM.GetAbsolutePosition(active);
        var targetContainer = VM.FindDeepestContainerAt(activeAbsolute.X + active.Width / 2, activeAbsolute.Y + active.Height / 2);
        if (targetContainer?.Id == active.Id || (targetContainer is not null && IsDescendantOf(targetContainer, active)))
            targetContainer = VM.GetControl(targetContainer.ParentId);

        var alignmentContainer = targetContainer ?? VM.GetControl(active.ParentId);
        RenderContainerHighlight(alignmentContainer);
        RenderContainerPaddingHighlight(alignmentContainer);

        var alignmentParentId = alignmentContainer?.Id ?? string.Empty;
        if (_snapCandidates.Count == 0)
            BuildSnapCandidateSnapshot(new[] { active });

        var candidates = _snapCandidates
            .Where(candidate => candidate.Id != active.Id)
            .Where(candidate => string.Equals(candidate.ParentId, alignmentParentId, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var activeLeft = activeAbsolute.X;
        var activeCenter = activeAbsolute.X + active.Width / 2;
        var activeRight = activeAbsolute.X + active.Width;
        var activeTop = activeAbsolute.Y;
        var activeMiddle = activeAbsolute.Y + active.Height / 2;
        var activeBottom = activeAbsolute.Y + active.Height;

        var bestVertical = ChooseBestAlignment(
            FindBestAlignment(activeLeft, activeCenter, activeRight, candidates, vertical: true),
            FindBestContainerAlignment(activeLeft, activeCenter, activeRight, alignmentContainer, vertical: true));
        var bestHorizontal = ChooseBestAlignment(
            FindBestAlignment(activeTop, activeMiddle, activeBottom, candidates, vertical: false),
            FindBestContainerAlignment(activeTop, activeMiddle, activeBottom, alignmentContainer, vertical: false));

        if (bestVertical.HasValue)
        {
            active.X += bestVertical.Value.Offset;
            if (VM.IsSmartGuidesEnabled)
                DrawGuideLine(true, bestVertical.Value.TargetCoordinate);
        }

        if (bestHorizontal.HasValue)
        {
            active.Y += bestHorizontal.Value.Offset;
            if (VM.IsSmartGuidesEnabled)
                DrawGuideLine(false, bestHorizontal.Value.TargetCoordinate);
        }

        VM.ClampControlToSurface(active);

        var adjustedAbsolute = VM.GetAbsolutePosition(active);
        var activeBounds = new Rect(adjustedAbsolute.X, adjustedAbsolute.Y, Math.Max(0, active.Width), Math.Max(0, active.Height));
        if (VM.IsDistanceHintsEnabled)
            RenderSpacingGuides(activeBounds, alignmentContainer, candidates.Select(candidate => candidate.Bounds).ToList());
    }

    private void UpdateResizeGuides(DesignControlModel active)
    {
        ClearGuideOverlay();

        var activeAbsolute = VM.GetAbsolutePosition(active);
        var right = activeAbsolute.X + active.Width;
        var bottom = activeAbsolute.Y + active.Height;
        var container = VM.GetControl(active.ParentId);
        if (_snapCandidates.Count == 0)
            BuildSnapCandidateSnapshot(new[] { active });

        var candidates = _snapCandidates
            .Where(candidate => candidate.Id != active.Id)
            .Where(candidate => string.Equals(candidate.ParentId, active.ParentId ?? string.Empty, StringComparison.OrdinalIgnoreCase))
            .ToList();

        RenderContainerHighlight(container);
        RenderContainerPaddingHighlight(container);

        var bestVertical = ChooseBestAlignment(
            FindBestResizeAlignment(right, candidates, vertical: true),
            FindBestContainerResizeAlignment(right, container, vertical: true));
        var bestHorizontal = ChooseBestAlignment(
            FindBestResizeAlignment(bottom, candidates, vertical: false),
            FindBestContainerResizeAlignment(bottom, container, vertical: false));

        if (bestVertical.HasValue)
        {
            active.Width += bestVertical.Value.Offset;
            if (VM.IsSmartGuidesEnabled)
                DrawGuideLine(true, bestVertical.Value.TargetCoordinate);
        }

        if (bestHorizontal.HasValue)
        {
            active.Height += bestHorizontal.Value.Offset;
            if (VM.IsSmartGuidesEnabled)
                DrawGuideLine(false, bestHorizontal.Value.TargetCoordinate);
        }

        VM.ClampControlToSurface(active);
        if (VM.IsDistanceHintsEnabled)
            RenderResizeSizeHint(active);
    }

    private (double Offset, double TargetCoordinate)? FindBestAlignment(
        double start,
        double center,
        double end,
        IReadOnlyList<CanvasSnapCandidate> candidates,
        bool vertical)
    {
        (double Offset, double TargetCoordinate)? best = null;

        foreach (var candidate in candidates)
        {
            var startCandidate = vertical ? candidate.Bounds.X : candidate.Bounds.Y;
            var sizeCandidate = vertical ? candidate.Bounds.Width : candidate.Bounds.Height;
            var centerCandidate = startCandidate + sizeCandidate / 2;
            var endCandidate = startCandidate + sizeCandidate;

            EvaluateAlignment(start, startCandidate);
            EvaluateAlignment(center, centerCandidate);
            EvaluateAlignment(end, endCandidate);
        }

        return best;

        void EvaluateAlignment(double sourceCoordinate, double targetCoordinate)
        {
            var delta = targetCoordinate - sourceCoordinate;
            if (Math.Abs(delta) > ActiveSnapThreshold)
                return;

            if (!best.HasValue || Math.Abs(delta) < Math.Abs(best.Value.Offset))
                best = (delta, targetCoordinate);
        }
    }

    private (double Offset, double TargetCoordinate)? FindBestResizeAlignment(
        double edgeCoordinate,
        IReadOnlyList<CanvasSnapCandidate> candidates,
        bool vertical)
    {
        (double Offset, double TargetCoordinate)? best = null;

        foreach (var candidate in candidates)
        {
            var startCandidate = vertical ? candidate.Bounds.X : candidate.Bounds.Y;
            var sizeCandidate = vertical ? candidate.Bounds.Width : candidate.Bounds.Height;
            var centerCandidate = startCandidate + sizeCandidate / 2;
            var endCandidate = startCandidate + sizeCandidate;

            EvaluateAlignment(edgeCoordinate, startCandidate);
            EvaluateAlignment(edgeCoordinate, centerCandidate);
            EvaluateAlignment(edgeCoordinate, endCandidate);
        }

        return best;

        void EvaluateAlignment(double sourceCoordinate, double targetCoordinate)
        {
            var delta = targetCoordinate - sourceCoordinate;
            if (Math.Abs(delta) > ActiveSnapThreshold)
                return;

            if (!best.HasValue || Math.Abs(delta) < Math.Abs(best.Value.Offset))
                best = (delta, targetCoordinate);
        }
    }

    private static (double Offset, double TargetCoordinate)? ChooseBestAlignment(
        (double Offset, double TargetCoordinate)? first,
        (double Offset, double TargetCoordinate)? second)
    {
        if (!first.HasValue)
            return second;

        if (!second.HasValue)
            return first;

        return Math.Abs(first.Value.Offset) <= Math.Abs(second.Value.Offset)
            ? first
            : second;
    }

    private (double Offset, double TargetCoordinate)? FindBestContainerAlignment(
        double start,
        double center,
        double end,
        DesignControlModel? container,
        bool vertical)
    {
        var bounds = GetContainerInnerBounds(container);
        var targetStart = vertical ? bounds.X : bounds.Y;
        var targetCenter = vertical ? bounds.X + (bounds.Width / 2) : bounds.Y + (bounds.Height / 2);
        var targetEnd = vertical ? bounds.Right : bounds.Bottom;
        (double Offset, double TargetCoordinate)? best = null;

        EvaluateAlignment(start, targetStart);
        EvaluateAlignment(center, targetCenter);
        EvaluateAlignment(end, targetEnd);

        return best;

        void EvaluateAlignment(double sourceCoordinate, double targetCoordinate)
        {
            var delta = targetCoordinate - sourceCoordinate;
            if (Math.Abs(delta) > ActiveSnapThreshold)
                return;

            if (!best.HasValue || Math.Abs(delta) < Math.Abs(best.Value.Offset))
                best = (delta, targetCoordinate);
        }
    }

    private (double Offset, double TargetCoordinate)? FindBestContainerResizeAlignment(
        double edgeCoordinate,
        DesignControlModel? container,
        bool vertical)
    {
        var bounds = GetContainerInnerBounds(container);
        var targetStart = vertical ? bounds.X : bounds.Y;
        var targetCenter = vertical ? bounds.X + (bounds.Width / 2) : bounds.Y + (bounds.Height / 2);
        var targetEnd = vertical ? bounds.Right : bounds.Bottom;
        (double Offset, double TargetCoordinate)? best = null;

        EvaluateAlignment(edgeCoordinate, targetStart);
        EvaluateAlignment(edgeCoordinate, targetCenter);
        EvaluateAlignment(edgeCoordinate, targetEnd);

        return best;

        void EvaluateAlignment(double sourceCoordinate, double targetCoordinate)
        {
            var delta = targetCoordinate - sourceCoordinate;
            if (Math.Abs(delta) > ActiveSnapThreshold)
                return;

            if (!best.HasValue || Math.Abs(delta) < Math.Abs(best.Value.Offset))
                best = (delta, targetCoordinate);
        }
    }

    private Rect GetContainerInnerBounds(DesignControlModel? container)
    {
        if (container is null)
            return new Rect(0, 0, Math.Max(0, VM.PreviewFormWidth), Math.Max(0, VM.PreviewFormHeight));

        var position = VM.GetAbsolutePosition(container);
        var inset = Math.Max(0, container.Padding);
        var width = Math.Max(0, container.Width - (inset * 2));
        var height = Math.Max(0, container.Height - (inset * 2));

        if (width <= 1 || height <= 1)
            return new Rect(position.X, position.Y, Math.Max(0, container.Width), Math.Max(0, container.Height));

        return new Rect(position.X + inset, position.Y + inset, width, height);
    }

    private void RenderSpacingGuides(Rect activeBounds, DesignControlModel? container, IReadOnlyList<Rect> candidateBounds)
    {
        var containerBounds = GetContainerInnerBounds(container);

        var left = FindNearestHorizontalSpacing(activeBounds, containerBounds, candidateBounds, searchLeft: true);
        var right = FindNearestHorizontalSpacing(activeBounds, containerBounds, candidateBounds, searchLeft: false);
        var top = FindNearestVerticalSpacing(activeBounds, containerBounds, candidateBounds, searchTop: true);
        var bottom = FindNearestVerticalSpacing(activeBounds, containerBounds, candidateBounds, searchTop: false);

        DrawDistanceGuide(left);
        DrawDistanceGuide(right);
        DrawDistanceGuide(top);
        DrawDistanceGuide(bottom);
        DrawEqualSpacingBadge(left, right);
        DrawEqualSpacingBadge(top, bottom);
    }

    private (bool IsHorizontal, double Start, double End, double Cross, double Distance, bool IsContainerReference)? FindNearestHorizontalSpacing(
        Rect activeBounds,
        Rect containerBounds,
        IReadOnlyList<Rect> candidateBounds,
        bool searchLeft)
    {
        (bool IsHorizontal, double Start, double End, double Cross, double Distance, bool IsContainerReference)? best = null;

        var containerCross = containerBounds.Height > 16
            ? Math.Clamp(activeBounds.Y + (activeBounds.Height / 2), containerBounds.Y + 8, containerBounds.Bottom - 8)
            : activeBounds.Y + (activeBounds.Height / 2);
        if (searchLeft)
        {
            var distance = activeBounds.X - containerBounds.X;
            Consider(containerBounds.X, activeBounds.X, containerCross, distance, isContainerReference: true);
        }
        else
        {
            var distance = containerBounds.Right - activeBounds.Right;
            Consider(activeBounds.Right, containerBounds.Right, containerCross, distance, isContainerReference: true);
        }

        foreach (var candidate in candidateBounds)
        {
            var overlapStart = Math.Max(activeBounds.Y, candidate.Y);
            var overlapEnd = Math.Min(activeBounds.Bottom, candidate.Bottom);
            if (overlapEnd - overlapStart < 1)
                continue;

            var cross = (overlapStart + overlapEnd) / 2;
            if (searchLeft && candidate.Right <= activeBounds.X)
                Consider(candidate.Right, activeBounds.X, cross, activeBounds.X - candidate.Right, isContainerReference: false);
            else if (!searchLeft && candidate.X >= activeBounds.Right)
                Consider(activeBounds.Right, candidate.X, cross, candidate.X - activeBounds.Right, isContainerReference: false);
        }

        return best;

        void Consider(double start, double end, double cross, double distance, bool isContainerReference)
        {
            if (distance <= 0 || distance > SmartMeasurementMaxDistance)
                return;

            if (!best.HasValue || distance < best.Value.Distance)
                best = (true, start, end, cross, distance, isContainerReference);
        }
    }

    private (bool IsHorizontal, double Start, double End, double Cross, double Distance, bool IsContainerReference)? FindNearestVerticalSpacing(
        Rect activeBounds,
        Rect containerBounds,
        IReadOnlyList<Rect> candidateBounds,
        bool searchTop)
    {
        (bool IsHorizontal, double Start, double End, double Cross, double Distance, bool IsContainerReference)? best = null;

        var containerCross = containerBounds.Width > 16
            ? Math.Clamp(activeBounds.X + (activeBounds.Width / 2), containerBounds.X + 8, containerBounds.Right - 8)
            : activeBounds.X + (activeBounds.Width / 2);
        if (searchTop)
        {
            var distance = activeBounds.Y - containerBounds.Y;
            Consider(containerBounds.Y, activeBounds.Y, containerCross, distance, isContainerReference: true);
        }
        else
        {
            var distance = containerBounds.Bottom - activeBounds.Bottom;
            Consider(activeBounds.Bottom, containerBounds.Bottom, containerCross, distance, isContainerReference: true);
        }

        foreach (var candidate in candidateBounds)
        {
            var overlapStart = Math.Max(activeBounds.X, candidate.X);
            var overlapEnd = Math.Min(activeBounds.Right, candidate.Right);
            if (overlapEnd - overlapStart < 1)
                continue;

            var cross = (overlapStart + overlapEnd) / 2;
            if (searchTop && candidate.Bottom <= activeBounds.Y)
                Consider(candidate.Bottom, activeBounds.Y, cross, activeBounds.Y - candidate.Bottom, isContainerReference: false);
            else if (!searchTop && candidate.Y >= activeBounds.Bottom)
                Consider(activeBounds.Bottom, candidate.Y, cross, candidate.Y - activeBounds.Bottom, isContainerReference: false);
        }

        return best;

        void Consider(double start, double end, double cross, double distance, bool isContainerReference)
        {
            if (distance <= 0 || distance > SmartMeasurementMaxDistance)
                return;

            if (!best.HasValue || distance < best.Value.Distance)
                best = (false, start, end, cross, distance, isContainerReference);
        }
    }

    private void DrawDistanceGuide((bool IsHorizontal, double Start, double End, double Cross, double Distance, bool IsContainerReference)? guide)
    {
        if (!guide.HasValue)
            return;

        var value = guide.Value;
        var guideBrush = new SolidColorBrush(Color.Parse(value.IsContainerReference ? "#0EA5E9" : "#2563EB"));
        var labelBackground = new SolidColorBrush(Color.Parse(value.IsContainerReference ? "#E0F2FE" : "#DBEAFE"));
        var labelForeground = new SolidColorBrush(Color.Parse(value.IsContainerReference ? "#0C4A6E" : "#1D4ED8"));
        var text = Math.Round(value.Distance).ToString(CultureInfo.InvariantCulture);

        if (value.IsHorizontal)
        {
            GuideOverlayCanvas.Children.Add(new Line
            {
                StartPoint = new Point(value.Start, value.Cross),
                EndPoint = new Point(value.End, value.Cross),
                Stroke = guideBrush,
                StrokeThickness = 2,
                IsHitTestVisible = false
            });

            GuideOverlayCanvas.Children.Add(new Line
            {
                StartPoint = new Point(value.Start, value.Cross - SmartMeasurementTickSize),
                EndPoint = new Point(value.Start, value.Cross + SmartMeasurementTickSize),
                Stroke = guideBrush,
                StrokeThickness = 2,
                IsHitTestVisible = false
            });

            GuideOverlayCanvas.Children.Add(new Line
            {
                StartPoint = new Point(value.End, value.Cross - SmartMeasurementTickSize),
                EndPoint = new Point(value.End, value.Cross + SmartMeasurementTickSize),
                Stroke = guideBrush,
                StrokeThickness = 2,
                IsHitTestVisible = false
            });

            AddDistanceLabel(text, labelBackground, labelForeground, ((value.Start + value.End) / 2) - 14, value.Cross - 14);
        }
        else
        {
            GuideOverlayCanvas.Children.Add(new Line
            {
                StartPoint = new Point(value.Cross, value.Start),
                EndPoint = new Point(value.Cross, value.End),
                Stroke = guideBrush,
                StrokeThickness = 2,
                IsHitTestVisible = false
            });

            GuideOverlayCanvas.Children.Add(new Line
            {
                StartPoint = new Point(value.Cross - SmartMeasurementTickSize, value.Start),
                EndPoint = new Point(value.Cross + SmartMeasurementTickSize, value.Start),
                Stroke = guideBrush,
                StrokeThickness = 2,
                IsHitTestVisible = false
            });

            GuideOverlayCanvas.Children.Add(new Line
            {
                StartPoint = new Point(value.Cross - SmartMeasurementTickSize, value.End),
                EndPoint = new Point(value.Cross + SmartMeasurementTickSize, value.End),
                Stroke = guideBrush,
                StrokeThickness = 2,
                IsHitTestVisible = false
            });

            AddDistanceLabel(text, labelBackground, labelForeground, value.Cross + 8, ((value.Start + value.End) / 2) - 12);
        }
    }

    private void DrawEqualSpacingBadge(
        (bool IsHorizontal, double Start, double End, double Cross, double Distance, bool IsContainerReference)? first,
        (bool IsHorizontal, double Start, double End, double Cross, double Distance, bool IsContainerReference)? second)
    {
        if (!first.HasValue || !second.HasValue)
            return;

        var a = first.Value;
        var b = second.Value;
        if (a.IsHorizontal != b.IsHorizontal)
            return;

        if (Math.Abs(a.Distance - b.Distance) > ActiveSnapThreshold)
            return;

        var background = new SolidColorBrush(Color.Parse("#DCFCE7"));
        var foreground = new SolidColorBrush(Color.Parse("#166534"));
        var x = a.IsHorizontal
            ? ((a.Start + a.End + b.Start + b.End) / 4) - 22
            : Math.Max(a.Cross, b.Cross) + 12;
        var y = a.IsHorizontal
            ? Math.Min(a.Cross, b.Cross) - 32
            : ((a.Start + a.End + b.Start + b.End) / 4) - 12;

        AddDistanceLabel($"= {Math.Round((a.Distance + b.Distance) / 2).ToString(CultureInfo.InvariantCulture)}", background, foreground, x, y);
    }

    private void AddDistanceLabel(string text, IBrush background, IBrush foreground, double x, double y)
    {
        var label = new Border
        {
            Background = background,
            BorderBrush = foreground,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(8, 3),
            Child = new TextBlock
            {
                Text = text,
                FontSize = 11,
                FontWeight = FontWeight.SemiBold,
                Foreground = foreground
            },
            IsHitTestVisible = false
        };

        Canvas.SetLeft(label, Math.Max(0, x));
        Canvas.SetTop(label, Math.Max(0, y));
        GuideOverlayCanvas.Children.Add(label);
    }

    private void RenderResizeSizeHint(DesignControlModel active)
    {
        var bounds = GetAbsoluteBounds(active);
        var background = new SolidColorBrush(Color.Parse("#0F172A"));
        var foreground = Brushes.White;
        var text = $"{Math.Round(active.Width).ToString(CultureInfo.InvariantCulture)} x {Math.Round(active.Height).ToString(CultureInfo.InvariantCulture)}";
        AddDistanceLabel(text, background, foreground, bounds.Right + 8, bounds.Bottom + 8);
    }

    private Border CreateDesignerWrapper(DesignControlModel model, double renderedWidth, double renderedHeight)
    {
        using var profileStage = LayoutDropProfile.Stage("CreateDesignerWrappers");
        LayoutDropProfile.Count("DesignerWrappersCreated");
        // У каждого элемента на форме есть не только его визуальное превью,
        // но и служебная обертка: рамка выделения, маркер размера, child-host и обработчики мыши.
        var isSelected = VM.IsControlSelected(model);
        var isPrimary = VM.SelectedControl?.Id == model.Id;
        var isUserPreviewMode = VM.IsUserPreviewMode;
        var renderModel = CreateRenderModel(model, renderedWidth, renderedHeight);
        var preview = FormDesigner.DesignerSystem.Metadata.StandardControlProperties.IsContainer(model.Type) ? CreatePreviewControl(renderModel)
            : VM.UsesNativeLayout && VM.CanHostChildren(model) ? CreateNativeContainerBackdrop(renderModel)
            : VM.IsAxamlRoundTripDocument && VM.CanHostChildren(model) ? CreateGroupPreview(renderModel) : CreatePreviewControl(renderModel);
        if (VM.UsesNativeLayout || _buildingLegacyCanvasProjection)
        {
            // The projection already applied margin/alignment. The shell only paints that frame.
            preview.Margin = new Thickness(0);
            preview.Width = renderedWidth; preview.Height = renderedHeight;
        }
        if (VM.ActiveAxamlSourceDocument?.SourceMap.TryGet(model.Id, out var phase4Reference) == true
            && (NativePreviewImage(model) ?? AxamlPhase4Projection.Create(phase4Reference, model, isDesignMode: !VM.IsUserPreviewMode)) is { } nativePreview)
        {
            preview = nativePreview;
            preview.Width = renderedWidth;
            preview.Height = renderedHeight;
            preview.Margin = new Thickness(0);
            preview.Tag = model;
            if (preview is TemplatedControl templatedPreview) templatedPreview.FontSize = model.FontSize;
            preview.IsHitTestVisible = false;
            if (preview is Expander expander && !FormDesigner.DesignerSystem.Metadata.StandardControlProperties.IsContainer(phase4Reference.Element.LocalName))
            {
                expander.IsHitTestVisible = true;
                expander.TemplateApplied += (_, _) =>
                {
                    foreach (var toggle in expander.GetVisualDescendants().OfType<ToggleButton>().Where(t => t.TemplatedParent == expander))
                        toggle.IsHitTestVisible = false;
                };
                var child = VM.Controls.SingleOrDefault(c => c.ParentId == model.Id);
                if (expander.IsExpanded && child is not null && VM.AxamlLayoutBounds.TryGetValue(child.Id, out var childBounds))
                {
                    var contentWrapper = CreateDesignerWrapper(child, childBounds.Width, childBounds.Height);
                    _wrapperByControlId[child.Id] = contentWrapper;
                    try { contentWrapper.Margin = Thickness.Parse(child.Margin); } catch (FormatException) { }
                    if (Enum.TryParse<HorizontalAlignment>(child.HorizontalAlignment, out var horizontal)) contentWrapper.HorizontalAlignment = horizontal;
                    if (Enum.TryParse<VerticalAlignment>(child.VerticalAlignment, out var vertical)) contentWrapper.VerticalAlignment = vertical;
                    expander.Content = contentWrapper;
                }
            }
            if (preview is ComboBox combo)
            {
                var children = VM.Controls.Where(c => c.ParentId == model.Id)
                    .OrderBy(c => VM.ActiveAxamlSourceDocument.SourceMap.ByControlId[c.Id].Element.ElementSpan.Start).ToArray();
                foreach (var child in children)
                    combo.Items.Add(AxamlPhase4Projection.Create(VM.ActiveAxamlSourceDocument.SourceMap.ByControlId[child.Id], child));
                AxamlPhase4Projection.SelectStaticItem(combo, phase4Reference, model, children, VM.ActiveAxamlSourceDocument.SourceMap);
            }
            else if (preview is ItemsControl items)
            {
                PopulateAxamlItemsPreview(items, model);
                if (items is ListBox list)
                    AxamlPhase4Projection.SelectStaticItem(list, phase4Reference, model,
                        VM.Controls.Where(c => c.ParentId == model.Id), VM.ActiveAxamlSourceDocument.SourceMap);
            }
            else if (preview is ListBoxItem item)
            {
                var child = VM.Controls.SingleOrDefault(c => c.ParentId == model.Id);
                if (child is not null) item.Content = CreateAxamlItemChildWrapper(child);
            }
        }
        if (VM.ActiveAxamlSourceDocument?.SourceMap.TryGet(model.Id, out var tabReference) == true
            && tabReference.Element.LocalName == "TabControl")
        {
            var tabs = new TabControl { Width = renderedWidth, Height = renderedHeight, IsHitTestVisible = false };
            foreach (var child in VM.Controls.Where(c => c.ParentId == model.Id).OrderBy(c => c.StackOrder))
                tabs.Items.Add(new TabItem { Header = AxamlControlMetadata.Find("TabItem")!.LiteralProperties[0].Read(child) });
            var selected = AxamlControlMetadata.Find("TabControl")!.LiteralProperties[0].Read(model);
            tabs.SelectedIndex = int.TryParse(selected, out var index) ? index : 0;
            preview = tabs;
        }
        if (VM.IsAxamlRoundTripDocument && VM.CanHostChildren(model) && preview is Border containerPreview
            && VM.ActiveAxamlSourceDocument!.SourceMap.TryGet(model.Id, out var sourceReference))
        {
            if (sourceReference.Element.FindAttribute("Background") is not null && sourceReference.Capability.CanEditProperty("Background"))
                containerPreview.Background = ParseBrush(model.Background, "Transparent");
            if (sourceReference.Element.LocalName == "Border")
            {
                containerPreview.BorderBrush = ParseBrush(model.BorderBrush, "Transparent");
                containerPreview.BorderThickness = sourceReference.Element.FindAttribute("BorderThickness") is null ? new Thickness(0) : UniformThickness(model.BorderThickness);
                containerPreview.CornerRadius = sourceReference.Element.FindAttribute("CornerRadius") is null ? new CornerRadius(0) : UniformCornerRadius(model.CornerRadius);
            }
        }

        if (VM.ActiveAxamlSourceDocument?.SourceMap.TryGet(model.Id, out var scalarReference) == true)
        {
            AxamlControlMetadata.ApplySourceScalars(scalarReference, model, preview, isDesignMode: !VM.IsUserPreviewMode);
            preview.Margin = default; // The wrapper already owns the measured source frame.
        }
        VM.ApplyFormStyle(preview, model);
        if (model.ItemTemplate is {} template) MainWindowViewModel.ApplyNativeItemTemplate(preview, model.Type, template, VM.Registry, VM.AppearanceDraft(), designSurface: true);

        var root = new Canvas
        {
            Width = renderedWidth,
            Height = renderedHeight,
            ClipToBounds = false
        };

        var visualLayer = new Canvas
        {
            Width = renderedWidth,
            Height = renderedHeight,
            ClipToBounds = false,
            Opacity = FormDesigner.DesignerSystem.Metadata.StandardControlProperties.SupportedTypes.TryGetValue(model.Type, out var metadataNativeType)
                && metadataNativeType.IsInstanceOfType(preview) || VM.ActiveAxamlSourceDocument?.SourceMap.TryGet(model.Id, out var opacityReference) == true
                && AxamlControlMetadata.Find(opacityReference.Element.LocalName)?.NativeType?.IsInstanceOfType(preview) == true
                    ? 1 : Math.Clamp(model.Opacity, 0, 1)
        };

        var advancedType=VM.ActiveAxamlSourceDocument?.SourceMap.TryGet(model.Id,out var advancedReference)==true?advancedReference.Element.LocalName:model.Type;
        if(FormDesigner.DesignerSystem.Metadata.StandardControlProperties.IsContainer(advancedType))PopulateAdvancedDesignerContainer(model,preview);
        visualLayer.Children.Add(preview);
        Canvas.SetLeft(preview, 0);
        Canvas.SetTop(preview, 0);

        if (VM.CanHostChildren(model) && !FormDesigner.DesignerSystem.Metadata.StandardControlProperties.IsContainer(advancedType)
            && (preview is TabControl || preview is not (Expander or ItemsControl or ComboBoxItem or ListBoxItem)))
        {
            var childHost = new Canvas
            {
                Width = renderedWidth,
                Height = renderedHeight,
                Background = Brushes.Transparent,
                ClipToBounds = true
            };

            AddControlsToCanvas(
                childHost,
                model,
                model.Width,
                model.Height,
                renderedWidth,
                renderedHeight,
                useUserPreview: isUserPreviewMode);

            visualLayer.Children.Add(childHost);
            Canvas.SetLeft(childHost, 0);
            Canvas.SetTop(childHost, 0);
        }

        root.Children.Add(visualLayer);
        Canvas.SetLeft(visualLayer, 0);
        Canvas.SetTop(visualLayer, 0);

        if (!isUserPreviewMode)
        {
            if (model.Opacity <= 0.01)
            {
                var invisibleOutline = new Rectangle
                {
                    Width = renderedWidth,
                    Height = renderedHeight,
                    Stroke = new SolidColorBrush(Color.Parse("#7C3AED")),
                    StrokeThickness = isSelected ? 2.5 : 1.5,
                    StrokeDashArray = new AvaloniaList<double> { 5, 3 },
                    Fill = Brushes.Transparent,
                    IsHitTestVisible = false
                };
                root.Children.Add(invisibleOutline);
                Canvas.SetLeft(invisibleOutline, 0);
                Canvas.SetTop(invisibleOutline, 0);
                VM.TraceDocumentDebug(
                    "DESIGNER_INVISIBLE_CONTROL_OUTLINE_SHOWN",
                    $"control={model.Name}:{model.Id}; type={model.Type}; opacity={model.Opacity.ToString(CultureInfo.InvariantCulture)}; selected={isSelected}",
                    toOutput: false);
            }

            var topRightBadgeY = 8d;

            void AddTopRightBadge(string text, string background, double minLeft)
            {
                var badge = new Border
                {
                    Background = new SolidColorBrush(Color.Parse(background)),
                    CornerRadius = new CornerRadius(999),
                    Padding = new Thickness(7, 2.5),
                    Child = new TextBlock
                    {
                        Text = text,
                        FontSize = 10.5,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = Brushes.White
                    },
                    IsHitTestVisible = false
                };

                Canvas.SetLeft(badge, Math.Max(8, renderedWidth - minLeft));
                Canvas.SetTop(badge, topRightBadgeY);
                root.Children.Add(badge);
                topRightBadgeY += 26;
            }

            if (!model.IsVisible)
                AddTopRightBadge("Скрыт", "#B45309", 72);

            if (model.IsLocked)
                AddTopRightBadge("Locked", "#334155", 82);

            if (isSelected && VM.HasMultipleSelection)
                AddTopRightBadge(isPrimary ? "Главный" : "Выбран", isPrimary ? "#2563EB" : "#C2410C", isPrimary ? 84 : 92);

            var resizeHitArea = new Border
            {
                Width = 18,
                Height = 18,
                Background = Brushes.Transparent,
                Cursor = new Cursor(StandardCursorType.BottomRightCorner),
                Tag = model,
                IsVisible = isPrimary && CanResizeControl(model)
            };

            var resizeVisual = new Border
            {
                Width = 11,
                Height = 11,
                Background = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.Parse("#2563EB")),
                BorderThickness = new Thickness(2),
                CornerRadius = new CornerRadius(5),
                IsHitTestVisible = false,
                IsVisible = isPrimary && CanResizeControl(model)
            };

            Canvas.SetLeft(resizeHitArea, Math.Max(0, renderedWidth - 9));
            Canvas.SetTop(resizeHitArea, Math.Max(0, renderedHeight - 9));
            Canvas.SetLeft(resizeVisual, Math.Max(0, renderedWidth - 11));
            Canvas.SetTop(resizeVisual, Math.Max(0, renderedHeight - 11));

            resizeHitArea.PointerPressed += ResizeHandle_PointerPressed;
            resizeHitArea.PointerMoved += ResizeHandle_PointerMoved;
            resizeHitArea.PointerReleased += ResizeHandle_PointerReleased;

            root.Children.Add(resizeHitArea);
            root.Children.Add(resizeVisual);
        }

        var wrapper = new Border
        {
            Width = renderedWidth,
            Height = renderedHeight,
            BorderThickness = isUserPreviewMode
                ? new Thickness(0)
                : isSelected ? new Thickness(isPrimary ? 2 : 1.5) : new Thickness(1),
            BorderBrush = isUserPreviewMode
                ? Brushes.Transparent
                : isSelected
                    ? new SolidColorBrush(Color.Parse(model.IsLocked ? "#0F766E" : isPrimary ? "#2563EB" : "#F97316"))
                    : new SolidColorBrush(Color.Parse(model.IsLocked ? "#64748B" : "#66CBD5E1")),
            Background = Brushes.Transparent,
            Opacity = 1,
            Tag = model,
            Child = root
        };

        if (VM.UsesNativeLayout) AddNativeSelectionFrame(root, wrapper, isSelected, renderedWidth, renderedHeight);

        if (!isUserPreviewMode)
        {
            ToolTip.SetTip(wrapper, model.Name + " · " + model.Type);
            var contextDocumentId = VM.ActiveDocumentId;
            var contextSessionId = VM.DocumentSessionId;
            wrapper.ContextRequested += (_, args) =>
            {
                args.Handled = true;
                OpenControlContextMenuRequest(model.Id, contextDocumentId, contextSessionId);
            };
            wrapper.PointerPressed += Control_PointerPressed;
            wrapper.PointerMoved += Control_PointerMoved;
            wrapper.PointerReleased += Control_PointerReleased;
        }

        if(HasReusableDataPreview(model)&&NativeContentKey(model) is { } contentKey)_nativeContentKeys[model.Id]=contentKey;
        return wrapper;
    }

    private bool CanResizeControl(DesignControlModel model)
    {
        var nativeContentControl = VM.ActiveAxamlSourceDocument?.SourceMap.TryGet(model.Id, out var reference) == true
            && reference.Element.LocalName is "Expander" or "ComboBox" or "ItemsControl" or "ListBox" or "TreeView" or "ProgressBar";
        return !model.IsLocked && (model.Type != DesignerControlTypes.Group || nativeContentControl) && VM.CanResizeAxamlControl(model);
    }

    private Border CreateAxamlItemChildWrapper(DesignControlModel child)
    {
        VM.AxamlLayoutBounds.TryGetValue(child.Id, out var bounds);
        var wrapper = CreateDesignerWrapper(child, bounds.Width, bounds.Height);
        _wrapperByControlId[child.Id] = wrapper;
        try { wrapper.Margin = Thickness.Parse(child.Margin); } catch (FormatException) { }
        if (Enum.TryParse<HorizontalAlignment>(child.HorizontalAlignment, out var horizontal)) wrapper.HorizontalAlignment = horizontal;
        if (Enum.TryParse<VerticalAlignment>(child.VerticalAlignment, out var vertical)) wrapper.VerticalAlignment = vertical;
        return wrapper;
    }

    private void PopulateAxamlItemsPreview(ItemsControl items, DesignControlModel model)
    {
        // Native item containers retain Avalonia hierarchy; designer wrappers remain selectable content.
        items.IsHitTestVisible = true;
        foreach (var child in VM.Controls.Where(c => c.ParentId == model.Id)
            .OrderBy(c => VM.ActiveAxamlSourceDocument!.SourceMap.ByControlId[c.Id].Element.ElementSpan.Start))
        {
            var reference = VM.ActiveAxamlSourceDocument!.SourceMap.ByControlId[child.Id];
            if (reference.Element.LocalName == "TreeViewItem")
            {
                var node = (TreeViewItem)AxamlPhase4Projection.Create(reference, child)!;
                node.Tag = child;
                var header = new Border
                {
                    Tag = child, Background = Brushes.Transparent,
                    BorderBrush = VM.IsControlSelected(child) ? Brushes.DodgerBlue : Brushes.Transparent,
                    BorderThickness = new Thickness(1),
                    Child = new TextBlock { Text = node.Header?.ToString(), FontSize = child.FontSize }
                };
                if (!VM.IsUserPreviewMode) header.PointerPressed += Control_PointerPressed;
                _wrapperByControlId[child.Id] = header;
                node.Header = header;
                node.TemplateApplied += (_, _) =>
                {
                    foreach (var toggle in node.GetVisualDescendants().OfType<ToggleButton>().Where(t => t.TemplatedParent == node))
                        toggle.IsHitTestVisible = false;
                };
                PopulateAxamlItemsPreview(node, child);
                items.Items.Add(node);
            }
            else if (reference.Element.LocalName == "ListBoxItem")
            {
                var item = (ListBoxItem)AxamlPhase4Projection.Create(reference, child)!;
                item.Tag = child;
                var contentChild = VM.Controls.SingleOrDefault(c => c.ParentId == child.Id);
                var content = contentChild is null
                    ? new Border { Tag = child, Background = Brushes.Transparent, Child = new TextBlock { Text = item.Content?.ToString(), FontSize = child.FontSize } }
                    : CreateAxamlItemChildWrapper(contentChild);
                if (contentChild is null && !VM.IsUserPreviewMode) content.PointerPressed += Control_PointerPressed;
                _wrapperByControlId[child.Id] = content;
                item.Content = content;
                items.Items.Add(item);
            }
            else items.Items.Add(CreateAxamlItemChildWrapper(child));
        }
    }

    private Control CreatePreviewControl(DesignControlModel model)
    {
        LayoutDropProfile.Count("PreviewControlsCreated");
        var descriptor = VM.Registry.GetRequiredControl(model.Type);
        var services = new DesignerServiceProvider()
            .Add<IBuiltInPreviewBridge>(new MainWindowPreviewBridge(this))
            .Add<IPreviewBindingItemsProvider>(new DelegatePreviewBindingItemsProvider(ResolvePreviewBindingItems));
        var context = new DesignerPreviewContext(
            DesignerPreviewMode.Designer,
            services,
            parentId => GetActiveChildControls(parentId)
                .Select(child => (IDesignControlNode)new DesignControlNodeAdapter(child))
                .ToList(),
            BindingMetadataMapper.ToMetadataMap(GetActiveBindingSources()));

        return PluginPreviewControlBuilder.TryBuild(
            "DesignerCanvas",
            descriptor,
            new DesignControlNodeAdapter(model),
            context,
            out var preview,
            out var failure)
            ? preview!
            : CreateMissingPreview(model, failure);
    }

    private Control CreateBuiltInPreviewControl(DesignControlModel model)
    {
        return model.Type switch
        {
            DesignerControlTypes.Group => CreateGroupPreview(model),
            DesignerControlTypes.Button => CreateButtonPreview(model),
            DesignerControlTypes.TextBox => CreateTextBoxPreview(model),
            DesignerControlTypes.TextBlock => CreateTextBlockPreview(model),
            DesignerControlTypes.CheckBox => CreateCheckBoxPreview(model),
            DesignerControlTypes.Border => CreateBorderPreview(model),
            DesignerControlTypes.Image => CreateImagePreview(model),
            DesignerControlTypes.StackLayout => CreateStackLayoutPreview(model),
            DesignerControlTypes.LayoutGrid => CreateGridPreview(model),
            DesignerControlTypes.FlexLayout => CreateFlexLayoutPreview(model),
            DesignerControlTypes.DataGrid => CreateModernDataGridPreview(model),
            _ => new Border
            {
                Width = model.Width,
                Height = model.Height,
                Background = ParseBrush("#F8FAFC", "#F8FAFC"),
                BorderBrush = ParseBrush("#CBD5E1", "#CBD5E1"),
                BorderThickness = new Thickness(1),
                Child = new TextBlock
                {
                    Text = model.Type,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                },
                IsHitTestVisible = false
            }
        };
    }

    private Control CreateMissingPreview(DesignControlModel model, PluginPreviewBuildFailure? failure = null)
    {
        var message = failure is null
            ? $"{model.Type}\nНет доступного preview"
            : $"Не удалось отобразить {model.Type}\nПричина: {failure.UserMessage}";
        var preview = new Border
        {
            Width = model.Width,
            Height = model.Height,
            Background = ParseBrush("#FFF7ED", "#FFF7ED"),
            BorderBrush = ParseBrush("#FB923C", "#FB923C"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Child = new TextBlock
            {
                Text = message,
                Margin = new Thickness(12),
                TextWrapping = TextWrapping.Wrap
            },
            IsHitTestVisible = false
        };

        if (failure is not null)
        {
            ToolTip.SetTip(preview, $"{failure.ExceptionType}: {failure.StackTrace}");
            PluginPreviewControlBuilder.LogPlaceholderReplacement("DesignerCanvas", failure);
        }

        return preview;
    }

    private sealed class MainWindowPreviewBridge : IBuiltInPreviewBridge
    {
        private readonly MainWindow _owner;
        private readonly Dictionary<string, Func<DesignControlModel, Control>> _builders;

        public MainWindowPreviewBridge(MainWindow owner)
        {
            _owner = owner;
            _builders = new Dictionary<string, Func<DesignControlModel, Control>>(StringComparer.OrdinalIgnoreCase)
            {
                [DesignerControlTypes.Group] = _owner.CreateGroupPreview,
                [DesignerControlTypes.Button] = _owner.CreateButtonPreview,
                [DesignerControlTypes.DropDownButton] = _owner.CreateStandardItemsPreview,
                [DesignerControlTypes.SplitButton] = _owner.CreateStandardItemsPreview,
                [DesignerControlTypes.ListBox] = _owner.CreateStandardItemsPreview,
                ["Menu"] = _owner.CreateStandardItemsPreview,
                ["ComboBox"] = _owner.CreateStandardItemsPreview,
                ["TabControl"] = _owner.CreateStandardItemsPreview,
                ["ItemsControl"] = _owner.CreateStandardItemsPreview,
                ["Carousel"] = _owner.CreateStandardItemsPreview,
                ["TabStrip"] = _owner.CreateStandardItemsPreview,
                ["TreeView"] = _owner.CreateStandardItemsPreview,
                [DesignerControlTypes.TextBox] = _owner.CreateTextBoxPreview,
                [DesignerControlTypes.TextBlock] = _owner.CreateTextBlockPreview,
                [DesignerControlTypes.CheckBox] = _owner.CreateCheckBoxPreview,
                [DesignerControlTypes.Border] = _owner.CreateBorderPreview,
                [DesignerControlTypes.Image] = _owner.CreateImagePreview,
                [DesignerControlTypes.StackLayout] = _owner.CreateStackLayoutPreview,
                [DesignerControlTypes.LayoutGrid] = _owner.CreateGridPreview,
                [DesignerControlTypes.FlexLayout] = _owner.CreateFlexLayoutPreview,
                [DesignerControlTypes.DataGrid] = _owner.CreateModernDataGridPreview
            };
        }

        public Control BuildPreview(string typeKey, IDesignControlNode control, IPreviewContext context)
        {
            if (control is not DesignControlNodeAdapter adapter || !_builders.TryGetValue(typeKey, out var builder))
                return _owner.CreateMissingPreview(new DesignControlModel { Type = typeKey, Width = 180, Height = 48 });

            var native=builder(adapter.Model);
            FormDesigner.DesignerSystem.Metadata.StandardControlProperties.ApplyAdditional(native,control);
            if(context.Mode == DesignerPreviewMode.Designer) native.IsHitTestVisible=false;
            return native;
        }
    }

    private Control CreateStackLayoutPreview(DesignControlModel model)
    {
        var direction = DesignerLayoutModes.NormalizeOrientation(model.LayoutOrientation) == DesignerLayoutModes.Horizontal
            ? "Horizontal"
            : "Vertical";
        return CreateLayoutContainerPreview(model, $"Stack • {direction}", "#DBEAFE", "#2563EB");
    }

    private Control CreateFlexLayoutPreview(DesignControlModel model)
    {
        var direction = DesignerLayoutModes.NormalizeOrientation(model.LayoutOrientation) == DesignerLayoutModes.Horizontal
            ? "Wrap by rows"
            : "Wrap by columns";
        return CreateLayoutContainerPreview(model, $"Flex • {direction}", "#DCFCE7", "#16A34A");
    }

    private Control CreateLayoutContainerPreview(DesignControlModel model, string title, string tint, string accent)
    {
        var accentBrush = ParseBrush(accent, accent);
        return new Border
        {
            Width = model.Width,
            Height = model.Height,
            Background = ParseBrush(model.Background, tint),
            BorderBrush = ParseBrush(model.BorderBrush, accent),
            BorderThickness = UniformThickness(Math.Max(1, model.BorderThickness)),
            CornerRadius = UniformCornerRadius(Math.Max(8, model.CornerRadius)),
            Child = new StackPanel
            {
                Margin = UniformThickness(Math.Max(8, model.Padding)),
                Spacing = 14,
                Children =
                {
                    new Border
                    {
                        Background = new SolidColorBrush(Color.FromArgb(24, 15, 23, 42)),
                        CornerRadius = new CornerRadius(999),
                        Padding = new Thickness(10, 4),
                        HorizontalAlignment = HorizontalAlignment.Left,
                        Child = new TextBlock
                        {
                            Text = title,
                            Foreground = accentBrush,
                            FontWeight = FontWeight.SemiBold
                        },
                        IsHitTestVisible = false
                    },
                    new Border
                    {
                        BorderBrush = accentBrush,
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(12),
                        Background = new SolidColorBrush(Color.FromArgb(22, 255, 255, 255)),
                        Child = new TextBlock
                        {
                            Text = "Элементы внутри раскладываются автоматически",
                            Margin = new Thickness(12),
                            Foreground = ParseBrush(model.Foreground, "#475569"),
                            TextWrapping = TextWrapping.Wrap
                        },
                        IsHitTestVisible = false
                    }
                }
            },
            IsHitTestVisible = false
        };
    }

    private Control CreateGroupPreview(DesignControlModel model)
    {
        return new Border
        {
            Width = model.Width,
            Height = model.Height,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            IsHitTestVisible = false
        };
    }

    private Control CreateButtonPreview(DesignControlModel model)
    {
        var text = ResolvePreviewTextValue(model, model.Text ?? string.Empty);
        if (VM.UsesNativeLayout || _buildingLegacyCanvasProjection)
            return new Button { Content = text, FontFamily = new FontFamily(model.FontFamily), FontSize = model.FontSize, FontWeight = ParseFontWeight(model.FontWeight),
                Background = ParseBrush(model.Background, "#2563EB"), Foreground = ParseBrush(model.Foreground, "#FFFFFF"),
                BorderBrush = ParseBrush(model.BorderBrush, "#1D4ED8"), BorderThickness = UniformThickness(model.BorderThickness),
                CornerRadius = UniformCornerRadius(model.CornerRadius), Padding = UniformThickness(model.Padding), IsHitTestVisible = false };
        VM.TraceDocumentDebug(
            "RENDER_BUTTON_CORNER_RADIUS",
            $"control={model.Name}:{model.Id}; value={model.CornerRadius.ToString(CultureInfo.InvariantCulture)}; renderMode=designer-border-preview",
            toOutput: false);
        return new Border
        {
            Width = model.Width,
            Height = model.Height,
            Background = ParseBrush(model.Background, "#2563EB"),
            BorderBrush = ParseBrush(model.BorderBrush, "#1D4ED8"),
            BorderThickness = UniformThickness(model.BorderThickness),
            CornerRadius = UniformCornerRadius(model.CornerRadius),
            Padding = UniformThickness(model.Padding),
            Child = new Grid
            {
                Children =
                {
                    CreatePreviewText(
                        text,
                        model,
                        model.Foreground,
                        HorizontalAlignment.Center,
                        VerticalAlignment.Center)
                }
            },
            IsHitTestVisible = false
        };
    }

    private Control CreateTextBoxPreview(DesignControlModel model)
    {
        if (VM.UsesNativeLayout || _buildingLegacyCanvasProjection)
            return new TextBox { Text = ResolvePreviewTextValue(model, model.Text ?? string.Empty), Watermark = model.PlaceholderText,
                FontFamily = new FontFamily(model.FontFamily), FontSize = model.FontSize, FontWeight = ParseFontWeight(model.FontWeight),
                Background = ParseBrush(model.Background, "#FFFFFF"), Foreground = ParseBrush(model.Foreground, "#0F172A"),
                BorderBrush = ParseBrush(model.BorderBrush, "#94A3B8"), BorderThickness = UniformThickness(model.BorderThickness),
                CornerRadius = UniformCornerRadius(model.CornerRadius), Padding = UniformThickness(model.Padding), IsHitTestVisible = false };
        var hasDesignText = !string.IsNullOrWhiteSpace(model.Text) || !string.IsNullOrWhiteSpace(model.TextBindingPath);
        var text = hasDesignText
            ? ResolvePreviewTextValue(model, string.IsNullOrWhiteSpace(model.Text) ? string.Empty : model.Text)
            : string.IsNullOrWhiteSpace(model.PlaceholderText) ? "TextBox" : model.PlaceholderText;

        var foreground = !hasDesignText
            ? "#94A3B8"
            : model.Foreground;

        return new Border
        {
            Width = model.Width,
            Height = model.Height,
            Background = ParseBrush(model.Background, "#FFFFFF"),
            BorderBrush = ParseBrush(model.BorderBrush, "#94A3B8"),
            BorderThickness = UniformThickness(model.BorderThickness),
            CornerRadius = UniformCornerRadius(model.CornerRadius),
            Padding = UniformThickness(model.Padding),
            Child = CreatePreviewText(
                text,
                model,
                foreground,
                HorizontalAlignment.Left,
                VerticalAlignment.Center),
            IsHitTestVisible = false
        };
    }

    private Control CreateTextBlockPreview(DesignControlModel model)
    {
        var text = ResolvePreviewTextValue(model, string.IsNullOrWhiteSpace(model.Text) ? "Текст" : model.Text);
        if (VM.UsesNativeLayout || _buildingLegacyCanvasProjection)
            return new TextBlock { Text = text, FontFamily = new FontFamily(model.FontFamily), FontSize = model.FontSize,
                FontWeight = ParseFontWeight(model.FontWeight), Foreground = ParseBrush(model.Foreground, "#0F172A"), IsHitTestVisible = false };

        return new Border
        {
            Width = model.Width,
            Height = model.Height,
            Background = Brushes.Transparent,
            Child = CreatePreviewText(
                text,
                model,
                model.Foreground,
                HorizontalAlignment.Left,
                VerticalAlignment.Center),
            IsHitTestVisible = false
        };
    }

    private Control CreateCheckBoxPreview(DesignControlModel model)
    {
        var caption = ResolvePreviewTextValue(model, string.IsNullOrWhiteSpace(model.Text) ? "Флажок" : model.Text);

        var layout = new Grid
        {
            Width = model.Width,
            Height = model.Height,
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            Margin = new Thickness(6, 0, 6, 0),
            IsHitTestVisible = false
        };

        layout.Children.Add(new Border
        {
            Width = 18,
            Height = 18,
            BorderBrush = ParseBrush(model.BorderBrush, "#475569"),
            BorderThickness = UniformThickness(Math.Max(1, model.BorderThickness)),
            CornerRadius = new CornerRadius(4),
            Background = Brushes.Transparent,
            VerticalAlignment = VerticalAlignment.Center
        });

        var text = CreatePreviewText(
            caption,
            model,
            model.Foreground,
            HorizontalAlignment.Left,
            VerticalAlignment.Center);
        Grid.SetColumn(text, 1);
        layout.Children.Add(text);

        return layout;
    }

    private Control CreateBorderPreview(DesignControlModel model)
    {
        return new Border
        {
            Width = model.Width,
            Height = model.Height,
            Background = ParseBrush(model.Background, "#F8FAFC"),
            BorderBrush = ParseBrush(model.BorderBrush, "#CBD5E1"),
            BorderThickness = UniformThickness(model.BorderThickness),
            CornerRadius = UniformCornerRadius(model.CornerRadius),
            Padding = UniformThickness(model.Padding),
            Child = CreatePreviewText(
                ResolvePreviewTextValue(model, string.IsNullOrWhiteSpace(model.Text) ? "Контейнер" : model.Text),
                model,
                model.Foreground,
                HorizontalAlignment.Left,
                VerticalAlignment.Top),
            IsHitTestVisible = false
        };
    }

    private string ResolvePreviewTextValue(DesignControlModel model, string fallback)
    {
        if (string.IsNullOrWhiteSpace(model.TextBindingPath))
            return fallback;

        var source = GetActiveBindingSource(model.BindingSourceId);
        var field = ResolvePreviewBindingField(source?.Fields, model.TextBindingPath);
        return string.IsNullOrWhiteSpace(field?.SampleValue) ? fallback : field.SampleValue;
    }

    private static BindingFieldModel? ResolvePreviewBindingField(IEnumerable<BindingFieldModel>? fields, string bindingPath)
    {
        if (fields is null || string.IsNullOrWhiteSpace(bindingPath))
            return null;

        foreach (var field in fields)
        {
            var directPath = field.Path?.Trim() ?? string.Empty;
            var sanitizedPath = SanitizeBindingToken(directPath, "Field");
            if (string.Equals(bindingPath, directPath, StringComparison.Ordinal)
                || string.Equals(bindingPath, sanitizedPath, StringComparison.Ordinal)
                || bindingPath.EndsWith("." + directPath, StringComparison.Ordinal)
                || bindingPath.EndsWith("." + sanitizedPath, StringComparison.Ordinal))
            {
                return field;
            }
        }

        return null;
    }

    private static string SanitizeBindingToken(string? value, string fallback)
    {
        var source = string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        var builder = new System.Text.StringBuilder(source.Length + 8);

        foreach (var ch in source)
        {
            if (char.IsLetterOrDigit(ch) || ch == '_')
                builder.Append(ch);
            else if (ch is ' ' or '-' or '.')
                builder.Append('_');
        }

        return builder.Length == 0 ? fallback : builder.ToString();
    }

    private Control CreateImagePreview(DesignControlModel model)
    {
        Control content;
        var image = TryCreateImageControl(model);

        if (image is not null)
        {
            content = image;
        }
        else
        {
            content = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Spacing = 6,
                Children =
                {
                    new TextBlock
                    {
                        Text = "Изображение",
                        FontSize = 18,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = ParseBrush(model.Foreground, "#0F172A"),
                        HorizontalAlignment = HorizontalAlignment.Center
                    },
                    new TextBlock
                    {
                        Text = string.IsNullOrWhiteSpace(model.ImageSource) ? "Укажите путь к файлу или avares URI" : model.ImageSource,
                        Foreground = new SolidColorBrush(Color.Parse("#64748B")),
                        TextWrapping = TextWrapping.Wrap,
                        TextAlignment = TextAlignment.Center,
                        MaxWidth = Math.Max(80, model.Width - 40),
                        HorizontalAlignment = HorizontalAlignment.Center
                    }
                }
            };
        }

        return new Border
        {
            Width = model.Width,
            Height = model.Height,
            Background = ParseBrush(model.Background, "#F8FAFC"),
            BorderBrush = ParseBrush(model.BorderBrush, "#CBD5E1"),
            BorderThickness = UniformThickness(model.BorderThickness),
            CornerRadius = UniformCornerRadius(model.CornerRadius),
            ClipToBounds = true,
            Child = content,
            IsHitTestVisible = false
        };
    }

    private Control CreateGridPreview(DesignControlModel model)
    {
        var grid = new Grid
        {
            Width = model.Width,
            Height = model.Height,
            Background = ParseBrush(model.Background, "#FFFFFF"),
            IsHitTestVisible = false
        };

        for (var columnIndex = 0; columnIndex < Math.Max(1, model.Columns); columnIndex++)
            grid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));

        for (var rowIndex = 0; rowIndex < Math.Max(1, model.Rows); rowIndex++)
            grid.RowDefinitions.Add(new RowDefinition(1, GridUnitType.Star));

        for (var rowIndex = 0; rowIndex < Math.Max(1, model.Rows); rowIndex++)
        {
            for (var columnIndex = 0; columnIndex < Math.Max(1, model.Columns); columnIndex++)
            {
                var cell = new Border
                {
                    BorderBrush = ParseBrush(model.BorderBrush, "#94A3B8"),
                    BorderThickness = model.ShowGridLines ? UniformThickness(Math.Max(1, model.BorderThickness)) : new Thickness(0),
                    Background = Brushes.Transparent
                };

                Grid.SetRow(cell, rowIndex);
                Grid.SetColumn(cell, columnIndex);
                grid.Children.Add(cell);
            }
        }

        return new Border
        {
            Width = model.Width,
            Height = model.Height,
            Background = ParseBrush(model.Background, "#FFFFFF"),
            BorderBrush = ParseBrush(model.BorderBrush, "#94A3B8"),
            BorderThickness = UniformThickness(model.BorderThickness),
            Child = grid,
            IsHitTestVisible = false
        };
    }

    private Control CreateDataGridPreview(DesignControlModel model)
    {
        // Вместо настоящего Avalonia DataGrid рисуем собственный легкий макет таблицы.
        // Так дизайнер сохраняет полный контроль над внешним видом и поведением в разных режимах.
        var fields = VM.GetGridColumns(model);
        var groupedFields = model.AllowGrouping
            ? fields
                .Where(field => field.GroupOrder >= 0)
                .OrderBy(field => field.GroupOrder)
                .ThenBy(field => field.Header)
                .ToList()
            : new List<BindingFieldModel>();
        var visibleFields = fields.Where(field => field.IsVisible).ToList();
        var showGroupPanel = model.AllowGrouping && (model.ShowGroupPanel || groupedFields.Count > 0);

        if (GetActiveBindingSource(model.BindingSourceId) is null)
            return CreateDataGridEmptyStatePreview(model, "DataGrid: источник данных не выбран", "Выберите BindingSource во вкладке Данные.");

        if (fields.Count == 0)
            return CreateDataGridEmptyStatePreview(model, "BindingSource выбран, но поля не добавлены", "Добавьте поля вручную или импортируйте схему из DLL/SQL.");

        if (visibleFields.Count == 0)
            return CreateDataGridEmptyStatePreview(model, "Все поля BindingSource скрыты", "Включите видимость хотя бы одной колонки.");

        var themePalette = DesignerThemeCatalog.Get(VM.FormTheme);
        var headerBackgroundColor = ParseColor(model.Background, themePalette.DataGridHeaderBackground);
        var bodyBackgroundColor = ParseColor(model.DataGridRowBackground, themePalette.DataGridRowBackground);
        var alternateRowColor = ParseColor(model.DataGridAlternateRowBackground, themePalette.DataGridAlternateRowBackground);
        var borderColor = ParseColor(model.BorderBrush, "#CBD5E1");
        var headerBrush = new SolidColorBrush(headerBackgroundColor);
        var bodyBrush = new SolidColorBrush(bodyBackgroundColor);
        var alternateRowBrush = new SolidColorBrush(alternateRowColor);
        var separatorBrush = new SolidColorBrush(borderColor);
        var headerForeground = ContrastBrush(headerBackgroundColor);

        var layout = new Grid
        {
            Width = model.Width,
            Height = model.Height,
            ClipToBounds = true,
            RowDefinitions = showGroupPanel ? new RowDefinitions("Auto,Auto,*") : new RowDefinitions("Auto,*"),
            IsHitTestVisible = false
        };

        layout.Children.Add(new Border
        {
            Background = headerBrush,
            Padding = new Thickness(10, 8),
            Child = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                Children =
                {
                    CreatePreviewText(
                        string.IsNullOrWhiteSpace(model.Name) ? "DataGrid" : model.Name,
                        model,
                        headerForeground is SolidColorBrush headerForegroundBrush ? headerForegroundBrush.Color.ToString() : "#FFFFFF",
                        HorizontalAlignment.Left,
                        VerticalAlignment.Center)
                }
            }
        });

        if (showGroupPanel)
        {
            var chips = new WrapPanel
            {
                Margin = new Thickness(10, 8, 10, 6)
            };

            if (groupedFields.Count == 0)
            {
                chips.Children.Add(new TextBlock
                {
                    Text = "Перетащите колонку сюда для группировки",
                    Foreground = new SolidColorBrush(Color.Parse("#64748B")),
                    FontSize = Math.Max(10, model.FontSize - 1),
                    VerticalAlignment = VerticalAlignment.Center
                });
            }

            foreach (var field in groupedFields)
            {
                chips.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Color.Parse("#E0F2FE")),
                    BorderBrush = new SolidColorBrush(Color.Parse("#7DD3FC")),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(999),
                    Padding = new Thickness(8, 4),
                    Margin = new Thickness(0, 0, 6, 6),
                    Child = new TextBlock
                    {
                        Text = $"Группа {field.GroupOrder + 1}: {field.Header}",
                        Foreground = new SolidColorBrush(Color.Parse("#0C4A6E")),
                        FontSize = Math.Max(10, model.FontSize - 1),
                        FontWeight = FontWeight.SemiBold
                    }
                });
            }

            Grid.SetRow(chips, 1);
            layout.Children.Add(chips);
        }

        var headerTable = new Grid
        {
            Background = headerBrush,
            IsHitTestVisible = false
        };

        var bodyTable = new Grid
        {
            Background = bodyBrush,
            IsHitTestVisible = false
        };

        for (var columnIndex = 0; columnIndex < visibleFields.Count; columnIndex++)
        {
            headerTable.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
            bodyTable.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        }

        var headerHeight = GetClassicPreviewDataGridHeaderHeight(model.FontSize);
        var rowHeight = GetClassicPreviewDataGridRowHeight(model.FontSize);
        var groupedAreaHeight = showGroupPanel ? Math.Max(40, rowHeight + 8) : 0;
        var availableRowsHeight = Math.Max(rowHeight, model.Height - headerHeight - groupedAreaHeight - 18);
        var visibleRowCount = Math.Min(MaxPreviewDataGridRows, Math.Max(2, (int)Math.Ceiling(availableRowsHeight / rowHeight)));
        var previewRowCount = Math.Min(MaxPreviewDataGridRows, Math.Max(20, visibleRowCount + 8));

        headerTable.RowDefinitions.Add(new RowDefinition(headerHeight, GridUnitType.Pixel));
        for (var rowIndex = 0; rowIndex < previewRowCount; rowIndex++)
            bodyTable.RowDefinitions.Add(new RowDefinition(rowHeight, GridUnitType.Pixel));

        for (var columnIndex = 0; columnIndex < visibleFields.Count; columnIndex++)
        {
            var field = visibleFields[columnIndex];
            var headerText = field.Header;

            if (!string.Equals(field.SortDirection, BindingFieldModel.SortDirectionNone, StringComparison.OrdinalIgnoreCase))
                headerText += string.Equals(field.SortDirection, BindingFieldModel.SortDirectionDescending, StringComparison.OrdinalIgnoreCase) ? " ↓" : " ↑";

            if (model.AllowGrouping && field.GroupOrder >= 0)
                headerText += $" [{field.GroupOrder + 1}]";

            AddDataGridCell(headerTable, 0, columnIndex, headerText, headerBrush, headerForeground, model, fontWeight: FontWeight.SemiBold);
            for (var rowIndex = 0; rowIndex < previewRowCount; rowIndex++)
            {
                var content = string.Empty;
                var rowBackground = rowIndex % 2 == 0
                    ? bodyBrush
                    : alternateRowBrush;
                var rowForeground = ParseBrush(model.Foreground, "#0F172A");

                AddDataGridCell(bodyTable, rowIndex, columnIndex, content, rowBackground, rowForeground, model);
            }
        }

        var tableContainer = new Grid
        {
            Background = bodyBrush,
            ClipToBounds = true,
            IsHitTestVisible = VM.IsUserPreviewMode,
            RowDefinitions = new RowDefinitions("Auto,*")
        };

        tableContainer.Children.Add(headerTable);
        var scrollViewer = new ScrollViewer
        {
            Content = bodyTable,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            IsHitTestVisible = VM.IsUserPreviewMode
        };
        Grid.SetRow(scrollViewer, 1);
        tableContainer.Children.Add(scrollViewer);

        Grid.SetRow(tableContainer, showGroupPanel ? 2 : 1);
        layout.Children.Add(tableContainer);

        var previewBorder = new Border
        {
            Width = model.Width,
            Height = model.Height,
            Background = bodyBrush,
            BorderBrush = separatorBrush,
            BorderThickness = UniformThickness(model.BorderThickness),
            Child = layout,
            IsHitTestVisible = VM.IsUserPreviewMode
        };

        if (VM.IsUserPreviewMode)
            previewBorder.PointerWheelChanged += (_, e) => HandlePreviewDataGridWheel(scrollViewer, e, rowHeight);

        return previewBorder;
    }

    private static void AddDataGridCell(
        Grid table,
        int row,
        int column,
        string text,
        IBrush background,
        IBrush foreground,
        DesignControlModel model,
        FontWeight? fontWeight = null,
        double? fontSize = null)
    {
        var cell = new Border
        {
            Background = background,
            BorderBrush = ParseBrush(model.BorderBrush, "#CBD5E1"),
            BorderThickness = new Thickness(0.5),
            Padding = GetClassicPreviewDataGridCellPadding(model.FontSize),
            Child = new TextBlock
            {
                Text = text,
                FontFamily = new FontFamily(model.FontFamily),
                FontSize = fontSize ?? Math.Max(11, model.FontSize),
                FontWeight = fontWeight ?? ParseFontWeight(model.FontWeight),
                Foreground = foreground,
                TextTrimming = TextTrimming.CharacterEllipsis
            }
        };

        Grid.SetRow(cell, row);
        Grid.SetColumn(cell, column);
        table.Children.Add(cell);
    }

    private static void HandlePreviewDataGridWheel(ScrollViewer scrollViewer, PointerWheelEventArgs e, double rowHeight)
    {
        // Колесико двигает только тело таблицы, не влияя на общую прокрутку формы.
        var maxOffsetY = Math.Max(0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);
        if (maxOffsetY <= 0)
            return;

        var wheelStep = Math.Max(24, rowHeight * 2);
        var nextOffsetY = Math.Clamp(scrollViewer.Offset.Y - (e.Delta.Y * wheelStep), 0, maxOffsetY);
        if (Math.Abs(nextOffsetY - scrollViewer.Offset.Y) < 0.1)
            return;

        scrollViewer.Offset = new Vector(scrollViewer.Offset.X, nextOffsetY);
        e.Handled = true;
    }

    private Control CreateDataGridEmptyStatePreview(DesignControlModel model, string title, string description)
    {
        var themePalette = DesignerThemeCatalog.Get(VM.FormTheme);
        var backgroundColor = ParseColor(model.DataGridRowBackground, themePalette.DataGridRowBackground);
        var borderColor = ParseColor(model.DataGridOuterBorderBrush, themePalette.AccentStrongBrush);
        var foregroundColor = ParseColor(model.DataGridRowForeground, "#0F172A");
        var isDark = IsDarkColor(backgroundColor);
        var mutedColor = BlendColor(foregroundColor, isDark ? Color.Parse("#CBD5E1") : Color.Parse("#64748B"), 0.55);

        return new Border
        {
            Width = model.Width,
            Height = model.Height,
            Background = new SolidColorBrush(backgroundColor),
            BorderBrush = new SolidColorBrush(borderColor),
            BorderThickness = UniformThickness(Math.Max(1, model.BorderThickness)),
            CornerRadius = new CornerRadius(Math.Max(0, model.CornerRadius)),
            Padding = new Thickness(18),
            ClipToBounds = true,
            IsHitTestVisible = false,
            Child = new StackPanel
            {
                Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new TextBlock
                    {
                        Text = title,
                        Foreground = new SolidColorBrush(foregroundColor),
                        FontFamily = new FontFamily(model.FontFamily),
                        FontSize = Math.Max(12, model.FontSize),
                        FontWeight = FontWeight.SemiBold,
                        TextAlignment = TextAlignment.Center,
                        TextWrapping = TextWrapping.Wrap
                    },
                    new TextBlock
                    {
                        Text = description,
                        Foreground = new SolidColorBrush(mutedColor),
                        FontFamily = new FontFamily(model.FontFamily),
                        FontSize = Math.Max(11, model.FontSize - 1),
                        TextAlignment = TextAlignment.Center,
                        TextWrapping = TextWrapping.Wrap,
                        MaxWidth = Math.Max(220, model.Width - 48)
                    }
                }
            }
        };
    }

    private Control CreateModernDataGridPreview(DesignControlModel model)
    {
        if (VM.UsesNativeLayout && GetActiveBindingSource(model.BindingSourceId) is null)
        {
            var empty = new DataGrid { AutoGenerateColumns = false, IsReadOnly = true,
                Background = ParseBrush(model.DataGridRowBackground, "#FFFFFF"), BorderBrush = ParseBrush(model.DataGridOuterBorderBrush, "#CBD5E1"),
                BorderThickness = UniformThickness(model.BorderThickness), RowHeight = model.DataGridRowHeight,
                ColumnHeaderHeight = model.DataGridHeaderHeight, IsHitTestVisible = false };
            DataGridVisualStyle.Create(model).Apply(empty);
            return empty;
        }
        var fields = VM.GetGridColumns(model);
        var groupedFields = model.AllowGrouping
            ? fields
                .Where(field => field.GroupOrder >= 0)
                .OrderBy(field => field.GroupOrder)
                .ThenBy(field => field.Header)
                .ToList()
            : new List<BindingFieldModel>();
        var visibleFields = fields.Where(field => field.IsVisible).ToList();
        var showGroupPanel = model.AllowGrouping && (model.ShowGroupPanel || groupedFields.Count > 0);

        if (GetActiveBindingSource(model.BindingSourceId) is not { } previewBindingSource)
            return CreateDataGridEmptyStatePreview(model, "DataGrid: источник данных не выбран", "Выберите BindingSource во вкладке Данные.");

        if (fields.Count == 0)
            return CreateDataGridEmptyStatePreview(model, "BindingSource выбран, но поля не добавлены", "Добавьте поля вручную или импортируйте схему из DLL/SQL.");

        if (visibleFields.Count == 0)
            return CreateDataGridEmptyStatePreview(model, "Все поля BindingSource скрыты", "Включите видимость хотя бы одной колонки.");

        var showSummaryFooter = ShouldShowModernDataGridSummaryFooter(model.ShowFooter, visibleFields);
        var themePalette = DesignerThemeCatalog.Get(VM.FormTheme);
        var headerBackgroundColor = ParseColor(model.DataGridHeaderBackground, themePalette.DataGridHeaderBackground);
        var bodyBackgroundColor = ParseColor(model.DataGridRowBackground, themePalette.DataGridRowBackground);
        var alternateRowColor = ParseColor(model.DataGridAlternateRowBackground, themePalette.DataGridAlternateRowBackground);
        var glowColor = ParseColor(model.DataGridGlowColor, themePalette.AccentStrongBrush);
        var outerBorderColor = ParseColor(model.DataGridOuterBorderBrush, themePalette.AccentStrongBrush);
        var gridLineColor = ParseColor(model.DataGridGridLineBrush, "#D7E2EE");
        var borderColor = ParseColor(model.BorderBrush, "#CBD5E1");
        var foregroundColor = ParseColor(model.Foreground, "#0F172A");
        var rowForegroundColor = ParseColor(model.DataGridRowForeground, "#0F172A");
        var hoverRowColor = ParseColor(model.DataGridHoverRowBackground, "#EFF6FF");
        var selectedRowColor = ParseColor(model.DataGridSelectedRowBackground, "#DBEAFE");
        var selectedRowForegroundColor = ParseColor(model.DataGridSelectedRowForeground, "#0F172A");
        var isDarkChrome = IsDarkColor(bodyBackgroundColor);
        var chromeBrush = new SolidColorBrush(bodyBackgroundColor);
        var headerBrush = new SolidColorBrush(headerBackgroundColor);
        var alternateRowBrush = new SolidColorBrush(model.DataGridShowAlternatingRows ? alternateRowColor : bodyBackgroundColor);
        var separatorBrush = new SolidColorBrush(gridLineColor);
        var accentBrush = new SolidColorBrush(glowColor);
        var outerBorderBrush = new SolidColorBrush(outerBorderColor);
        var headerForeground = new SolidColorBrush(ParseColor(model.DataGridHeaderForeground, IsDarkColor(headerBackgroundColor) ? "#F8FAFC" : "#0F172A"));
        var rowForeground = new SolidColorBrush(rowForegroundColor);
        var hoverRowBrush = new SolidColorBrush(hoverRowColor);
        var selectedRowBrush = new SolidColorBrush(selectedRowColor);
        var selectedRowForeground = new SolidColorBrush(selectedRowForegroundColor);
        var titleForeground = new SolidColorBrush(isDarkChrome ? Color.Parse("#F8FAFC") : Color.Parse("#0F172A"));
        var mutedBrush = new SolidColorBrush(BlendColor(
            rowForegroundColor,
            isDarkChrome ? Color.Parse("#CBD5E1") : Color.Parse("#94A3B8"),
            isDarkChrome ? 0.34 : 0.58));
        var groupChipBackground = new SolidColorBrush(Color.Parse(DataGridGroupPanelVisualCatalog.ChipBackground));
        var groupChipBorder = new SolidColorBrush(Color.Parse(DataGridGroupPanelVisualCatalog.ChipBorder));
        var groupChipForeground = new SolidColorBrush(Color.Parse(DataGridGroupPanelVisualCatalog.ChipForeground));
        var showInteractivePreview = false;
        var showColumnResizeHandles = !showInteractivePreview && !model.IsLocked && VM.IsControlSelected(model);
        var filterValues = GetDataGridFilterValues(model.Id);

        var layout = new Grid
        {
            Width = model.Width,
            Height = model.Height,
            ClipToBounds = true,
            RowDefinitions = showGroupPanel ? new RowDefinitions("Auto,*") : new RowDefinitions("*"),
            IsHitTestVisible = showInteractivePreview || showColumnResizeHandles
        };

        if (showGroupPanel)
        {
            var chips = new WrapPanel
            {
                VerticalAlignment = VerticalAlignment.Center
            };

            if (groupedFields.Count == 0)
            {
                chips.Children.Add(new TextBlock
                {
                    Text = DataGridGroupPanelVisualCatalog.PlaceholderText,
                    Foreground = headerForeground,
                    Opacity = DataGridGroupPanelVisualCatalog.PlaceholderOpacity,
                    FontFamily = new FontFamily(model.FontFamily),
                    FontSize = Math.Max(10, model.FontSize - 1),
                    VerticalAlignment = VerticalAlignment.Center
                });
            }

            foreach (var field in groupedFields)
            {
                chips.Children.Add(new Border
                {
                    Background = groupChipBackground,
                    BorderBrush = groupChipBorder,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(999),
                    Padding = new Thickness(
                        DataGridGroupPanelVisualCatalog.ChipPaddingHorizontal,
                        DataGridGroupPanelVisualCatalog.ChipPaddingVertical),
                    Margin = new Thickness(
                        0,
                        0,
                        DataGridGroupPanelVisualCatalog.ChipMarginRight,
                        DataGridGroupPanelVisualCatalog.ChipMarginBottom),
                    Child = new TextBlock
                    {
                        Text = $"Группа {field.GroupOrder + 1}: {field.Header}",
                        Foreground = groupChipForeground,
                        FontSize = Math.Max(10, model.FontSize - 1),
                        FontWeight = FontWeight.SemiBold
                    }
                });
            }

            var groupPanel = new Border
            {
                Background = headerBrush,
                BorderBrush = separatorBrush,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(
                    DataGridGroupPanelVisualCatalog.PaddingHorizontal,
                    DataGridGroupPanelVisualCatalog.PaddingVertical),
                MinHeight = DataGridGroupPanelVisualCatalog.MinHeight,
                Child = chips
            };
            Grid.SetRow(groupPanel, 0);
            layout.Children.Add(groupPanel);
        }

        var tableChrome = new Border
        {
            Background = chromeBrush,
            BorderBrush = outerBorderBrush,
            BorderThickness = UniformThickness(Math.Max(1, model.BorderThickness)),
            CornerRadius = new CornerRadius(Math.Max(16, model.CornerRadius + 8)),
            ClipToBounds = true,
            Child = new Grid
            {
                Background = chromeBrush,
                RowDefinitions = showSummaryFooter ? new RowDefinitions("Auto,*,Auto") : new RowDefinitions("Auto,*"),
                ClipToBounds = true
            }
        };

        Grid.SetRow(tableChrome, showGroupPanel ? 1 : 0);
        layout.Children.Add(tableChrome);

        var tableContainer = (Grid)tableChrome.Child!;
        tableContainer.IsHitTestVisible = showInteractivePreview || showColumnResizeHandles;

        var headerTable = new Grid
        {
            Background = Brushes.Transparent,
            IsHitTestVisible = showInteractivePreview || showColumnResizeHandles
        };

        var bodyTable = new Grid
        {
            Background = Brushes.Transparent,
            IsHitTestVisible = showInteractivePreview || showColumnResizeHandles
        };

        var footerTable = new Grid
        {
            Background = Brushes.Transparent,
            IsHitTestVisible = showInteractivePreview
        };

        for (var columnIndex = 0; columnIndex < visibleFields.Count; columnIndex++)
        {
            headerTable.ColumnDefinitions.Add(CreateModernDataGridColumnDefinition(visibleFields[columnIndex]));
            bodyTable.ColumnDefinitions.Add(CreateModernDataGridColumnDefinition(visibleFields[columnIndex]));
            footerTable.ColumnDefinitions.Add(CreateModernDataGridColumnDefinition(visibleFields[columnIndex]));
        }

        var headerHeight = model.DataGridShowHeader ? Math.Max(24, model.DataGridHeaderHeight) : 0;
        var rowHeight = Math.Max(18, model.DataGridRowHeight);
        var cellPadding = GetDataGridCellContentPadding(model.DataGridCellPadding, rowHeight, model.DataGridRowFontSize);
        var headerCellBorderThickness = new Thickness(0, 0, model.DataGridShowColumnLines ? 1 : 0, 0);
        var bodyCellBorderThickness = new Thickness(0, 0, model.DataGridShowColumnLines ? 1 : 0, model.DataGridShowRowLines ? 1 : 0);
        var groupedAreaHeight = showGroupPanel ? Math.Max(42, rowHeight + 8) : 0;
        var filterHeight = model.ShowFilterRow ? Math.Max(34, Math.Ceiling(rowHeight * 0.95)) : 0;
        var footerHeight = showSummaryFooter ? Math.Max(32, Math.Ceiling(rowHeight * 0.95)) : 0;
        var availableRowsHeight = Math.Max(rowHeight, model.Height - headerHeight - filterHeight - footerHeight - groupedAreaHeight - 12);
        var visibleRowCount = Math.Min(MaxPreviewDataGridRows, Math.Max(4, (int)Math.Ceiling(availableRowsHeight / rowHeight)));
        var previewRowCount = Math.Min(MaxPreviewDataGridRows, Math.Max(18, visibleRowCount + 6));
        var sqlPreviewRows = GetCachedInteractivePreviewRows(model.BindingSourceId);
        var usesSqlPreviewRows = sqlPreviewRows.Count > 0;
        // Demo values are inferred from the source header. Renaming a column
        // locally must not change the sample data for that field.
        var sampleFields = visibleFields;
        if (!usesSqlPreviewRows && model.DataGridColumns != null)
        {
            var paths = visibleFields.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
            if (previewBindingSource.Fields.Any(f => !f.IsVisible && paths.Contains(f.Path)))
            {
                previewBindingSource = previewBindingSource.Clone();
                foreach (var field in previewBindingSource.Fields)
                    if (paths.Contains(field.Path)) field.IsVisible = true;
            }
            sampleFields = previewBindingSource.Fields.Where(f => paths.Contains(f.Path)).ToList();
        }
        var suppressSyntheticRows = !usesSqlPreviewRows
            && ShouldSuppressSyntheticRowsForPreview(previewBindingSource);
        var previewRows = ApplyModernPreviewSort(
            ApplyModernPreviewFilter(
                usesSqlPreviewRows
                    ? ClonePreviewRows(sqlPreviewRows)
                    : suppressSyntheticRows
                        ? new List<Dictionary<string, string>>()
                        : BuildModernPreviewRows(sampleFields, previewRowCount),
                visibleFields,
                filterValues,
                model.FilterMode),
            visibleFields,
            model.Id);
        TraceDataGridPreviewDataMode(model, previewBindingSource, previewRows.Count, usesSqlPreviewRows, suppressSyntheticRows);
        var renderedRowCount = Math.Min(MaxPreviewDataGridRows, previewRows.Count);
        var summaryRows = previewRows.Count > 0
            ? previewRows
            : new List<Dictionary<string, string>>();

        if (model.ShowFilterRow)
            headerTable.RowDefinitions.Add(new RowDefinition(filterHeight, GridUnitType.Pixel));
        headerTable.RowDefinitions.Add(new RowDefinition(headerHeight, GridUnitType.Pixel));
        for (var rowIndex = 0; rowIndex < renderedRowCount; rowIndex++)
            bodyTable.RowDefinitions.Add(new RowDefinition(rowHeight, GridUnitType.Pixel));
        if (showSummaryFooter)
            footerTable.RowDefinitions.Add(new RowDefinition(footerHeight, GridUnitType.Pixel));

        var headerHost = new Grid
        {
            ClipToBounds = false,
            IsHitTestVisible = showInteractivePreview || showColumnResizeHandles
        };
        headerHost.Children.Add(headerTable);

        var headerResizeOverlay = new Canvas
        {
            Background = Brushes.Transparent,
            ClipToBounds = false,
            IsHitTestVisible = showColumnResizeHandles
        };
        headerHost.Children.Add(headerResizeOverlay);

        var headerShell = new Border
        {
            Background = headerBrush,
            BorderBrush = separatorBrush,
            BorderThickness = new Thickness(0, 0, 0, model.DataGridShowRowLines ? 1 : 0),
            Padding = new Thickness(model.DataGridCellPadding, 0),
            Child = headerHost,
            IsHitTestVisible = showInteractivePreview || showColumnResizeHandles
        };

        for (var columnIndex = 0; columnIndex < visibleFields.Count; columnIndex++)
        {
            var field = visibleFields[columnIndex];
            var headerCell = CreateModernDataGridHeaderCell(
                field,
                model,
                Brushes.Transparent,
                separatorBrush,
                headerForeground,
                mutedBrush,
                accentBrush,
                headerCellBorderThickness,
                showInteractivePreview,
                () => ToggleModernDataGridSort(model, field));

            Grid.SetRow(headerCell, model.ShowFilterRow ? 1 : 0);
            Grid.SetColumn(headerCell, columnIndex);
            headerTable.Children.Add(headerCell);

            if (model.ShowFilterRow)
            {
                var filterCell = CreateModernDataGridFilterCell(
                    model,
                    field,
                    filterValues,
                    separatorBrush,
                    headerForeground,
                    mutedBrush,
                    new Thickness(0, 0, model.DataGridShowColumnLines ? 1 : 0, model.DataGridShowRowLines ? 1 : 0),
                    showInteractivePreview);

                Grid.SetRow(filterCell, 0);
                Grid.SetColumn(filterCell, columnIndex);
                headerTable.Children.Add(filterCell);
            }

            for (var rowIndex = 0; rowIndex < renderedRowCount; rowIndex++)
            {
                var rowBackground = rowIndex % 2 == 0
                    ? chromeBrush
                    : alternateRowBrush;

                var rowKey = rowIndex < previewRows.Count
                    ? CreateModernDataGridRowKey(previewRows[rowIndex], rowIndex)
                    : rowIndex.ToString(CultureInfo.InvariantCulture);
                var rowValues = rowIndex < previewRows.Count
                    ? previewRows[rowIndex]
                    : null;
                var isSelectedRow = showInteractivePreview && IsRuntimeDataGridRowSelected(model.Id, rowKey);
                var content = rowIndex < previewRows.Count
                    ? previewRows[rowIndex].GetValueOrDefault(field.Path, string.Empty)
                    : string.Empty;

                var bodyCell = CreateModernDataGridBodyCell(
                    model,
                    field,
                    rowIndex,
                    columnIndex,
                    content,
                    isSelectedRow ? selectedRowBrush : rowBackground,
                    separatorBrush,
                    isSelectedRow ? selectedRowForeground : rowForeground,
                    mutedBrush,
                    hoverRowBrush,
                    selectedRowBrush,
                    selectedRowForeground,
                    bodyCellBorderThickness,
                    cellPadding,
                    showInteractivePreview,
                    useSemanticFormatting: !usesSqlPreviewRows,
                    isSelectedRow,
                    () => SelectRuntimeDataGridRow(model, rowKey, rowValues));

                Grid.SetRow(bodyCell, rowIndex);
                Grid.SetColumn(bodyCell, columnIndex);
                bodyTable.Children.Add(bodyCell);
            }

            if (showSummaryFooter)
            {
                var footerCell = CreateModernDataGridFooterCell(
                    model,
                    field,
                    CalculateModernDataGridSummaryText(field, summaryRows),
                    headerBrush,
                    separatorBrush,
                    headerForeground,
                    new Thickness(0, model.DataGridShowRowLines ? 1 : 0, model.DataGridShowColumnLines ? 1 : 0, 0),
                    cellPadding);

                Grid.SetRow(footerCell, 0);
                Grid.SetColumn(footerCell, columnIndex);
                footerTable.Children.Add(footerCell);
            }
        }

        if (showColumnResizeHandles)
        {
            AttachModernDataGridColumnResizeHandles(
                model,
                visibleFields,
                headerTable,
                bodyTable,
                headerResizeOverlay,
                accentBrush);
        }

        if (model.DataGridShowHeader || model.ShowFilterRow)
        {
            Grid.SetRow(headerShell, 0);
            tableContainer.Children.Add(headerShell);
        }
        var scrollViewer = new ScrollViewer
        {
            Content = bodyTable,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            IsHitTestVisible = showInteractivePreview
        };

        Grid.SetRow(scrollViewer, 1);
        tableContainer.Children.Add(scrollViewer);

        if (showSummaryFooter)
        {
            var footerShell = new Border
            {
                Background = headerBrush,
                BorderBrush = separatorBrush,
                BorderThickness = new Thickness(0, model.DataGridShowRowLines ? 1 : 0, 0, 0),
                Padding = new Thickness(model.DataGridCellPadding, 0),
                Child = footerTable,
                IsHitTestVisible = showInteractivePreview
            };

            Grid.SetRow(footerShell, 2);
            tableContainer.Children.Add(footerShell);
        }

        var previewBorder = new Border
        {
            Width = model.Width,
            Height = model.Height,
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Child = layout,
            IsHitTestVisible = showInteractivePreview || showColumnResizeHandles
        };

        if (showInteractivePreview)
            previewBorder.PointerWheelChanged += (_, e) => HandlePreviewDataGridWheel(scrollViewer, e, rowHeight);

        return previewBorder;
    }

    private string GetModernDataGridTitle(DesignControlModel model)
    {
        if (!string.IsNullOrWhiteSpace(model.Text))
            return model.Text.Trim();

        var source = GetActiveBindingSource(model.BindingSourceId);
        if (source is not null && !string.IsNullOrWhiteSpace(source.Name))
            return source.Name.Trim();

        return string.IsNullOrWhiteSpace(model.Name) ? "Таблица" : model.Name.Trim();
    }

    private void ToggleModernDataGridSort(DesignControlModel model, BindingFieldModel targetField)
    {
        if (!CanModernDataGridSort(targetField))
            return;

        if (VM.IsUserPreviewMode)
        {
            VM.StatusText = "Режим просмотра скрывает рамки дизайнера. Для runtime-сортировки откройте «Предпросмотр запуска».";
            return;
        }

        var fields = VM.GetGridColumns(model);
        if (!fields.Contains(targetField))
            return;

        var nextDirection = targetField.SortDirection switch
        {
            BindingFieldModel.SortDirectionAscending => BindingFieldModel.SortDirectionDescending,
            BindingFieldModel.SortDirectionDescending => BindingFieldModel.SortDirectionNone,
            _ => BindingFieldModel.SortDirectionAscending
        };

        foreach (var field in fields)
        {
            if (ReferenceEquals(field, targetField))
                continue;

            if (!string.Equals(field.SortDirection, BindingFieldModel.SortDirectionNone, StringComparison.OrdinalIgnoreCase) || field.SortOrder >= 0)
            {
                field.SortDirection = BindingFieldModel.SortDirectionNone;
                field.SortOrder = -1;
            }
        }

        targetField.SortDirection = nextDirection;
        targetField.SortOrder = string.Equals(nextDirection, BindingFieldModel.SortDirectionNone, StringComparison.OrdinalIgnoreCase) ? -1 : 0;
    }

    private void ToggleModernDataGridRuntimeSort(DesignControlModel model, BindingFieldModel targetField)
    {
        VM.StatusText = "Режим просмотра не выполняет runtime-сортировку. Откройте «Предпросмотр запуска».";
    }

    private string GetModernDataGridEffectiveSortDirection(DesignControlModel model, BindingFieldModel field)
    {
        return field.SortDirection;
    }

    private Border CreateModernDataGridHeaderCell(
        BindingFieldModel field,
        DesignControlModel model,
        IBrush background,
        IBrush separatorBrush,
        IBrush foreground,
        IBrush mutedBrush,
        IBrush accentBrush,
        Thickness borderThickness,
        bool isInteractive,
        Action onClick)
    {
        var appearance = DataGridVisualStyle.Create(model);
        var title = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(field.Header) ? field.Path : field.Header,
            FontFamily = new FontFamily(model.FontFamily),
            FontSize = Math.Max(8, model.DataGridHeaderFontSize),
            FontWeight = ParseFontWeight(model.DataGridHeaderFontWeight),
            Foreground = foreground,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = GetModernDataGridHorizontalAlignment(field.HeaderAlignment),
            TextAlignment = GetModernDataGridTextAlignment(field.HeaderAlignment),
            TextTrimming = GetModernDataGridTextTrimming(field.TextTrimming),
            TextWrapping = GetModernDataGridTextWrapping(field.TextWrapping),
            MaxLines = Math.Max(0, field.MaxLines)
        };

        var iconStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };

        iconStack.Children.Add(CreateModernDataGridFilterIcon(CanModernDataGridSort(field) ? accentBrush : mutedBrush));

        if (model.AllowGrouping && field.GroupOrder >= 0)
        {
            iconStack.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.Parse("#DBEAFE")),
                CornerRadius = new CornerRadius(999),
                Padding = new Thickness(6, 2),
                Child = new TextBlock
                {
                    Text = (field.GroupOrder + 1).ToString(CultureInfo.InvariantCulture),
                    FontSize = Math.Max(10, model.DataGridHeaderFontSize - 2),
                    FontWeight = FontWeight.Bold,
                    Foreground = new SolidColorBrush(Color.Parse("#1D4ED8"))
                }
            });
        }

        var sortDirection = GetModernDataGridEffectiveSortDirection(model, field);
        if (CanModernDataGridSort(field) && !string.Equals(sortDirection, BindingFieldModel.SortDirectionNone, StringComparison.OrdinalIgnoreCase))
        {
            iconStack.Children.Add(new TextBlock
            {
                Text = string.Equals(sortDirection, BindingFieldModel.SortDirectionDescending, StringComparison.OrdinalIgnoreCase) ? "↓" : "↑",
                FontSize = Math.Max(10, model.DataGridHeaderFontSize - 1),
                FontWeight = FontWeight.Bold,
                Foreground = accentBrush,
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        var content = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Children =
            {
                title
            }
        };

        Grid.SetColumn(iconStack, 1);
        content.Children.Add(iconStack);

        var cell = new Border
        {
            Background = Brush.Parse(appearance.HeaderBackground),
            BorderBrush = separatorBrush,
            BorderThickness = appearance.HeaderBorder,
            Padding = appearance.HeaderPadding,
            MinHeight = appearance.HeaderHeight,
            Tag = field,
            Child = content
        };

        if (CanModernDataGridSort(field) && isInteractive)
        {
            cell.Cursor = new Cursor(StandardCursorType.Hand);
            cell.PointerPressed += (_, e) =>
            {
                onClick();
                e.Handled = true;
            };
        }

        return cell;
    }

    private Border CreateModernDataGridFilterCell(
        DesignControlModel model,
        BindingFieldModel field,
        IDictionary<string, string> filterValues,
        IBrush separatorBrush,
        IBrush foreground,
        IBrush mutedBrush,
        Thickness borderThickness,
        bool isInteractive)
    {
        Control content;
        if (field.AllowFilter)
        {
            var textBox = new TextBox
            {
                Text = filterValues.TryGetValue(field.Path, out var value) ? value : string.Empty,
                Watermark = string.IsNullOrWhiteSpace(field.Header) ? field.Path : field.Header,
                FontFamily = new FontFamily(model.FontFamily),
                FontSize = Math.Max(10, model.DataGridRowFontSize - 1),
                Foreground = foreground,
                Background = new SolidColorBrush(Color.FromArgb(42, 255, 255, 255)),
                BorderBrush = mutedBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(8, 4),
                IsEnabled = isInteractive,
                IsHitTestVisible = isInteractive,
                VerticalAlignment = VerticalAlignment.Center
            };

            if (isInteractive)
            {
                textBox.TextChanged += (_, _) =>
                {
                    filterValues[field.Path] = textBox.Text ?? string.Empty;
                    SchedulePreviewFilterRefresh();
                };
                textBox.KeyUp += (_, e) =>
                {
                    if (e.Key == Key.Enter)
                    {
                        Dispatcher.UIThread.Post(RenderDesigner, DispatcherPriority.Background);
                        e.Handled = true;
                    }
                };
                textBox.LostFocus += (_, _) =>
                {
                    Dispatcher.UIThread.Post(RenderDesigner, DispatcherPriority.Background);
                };
            }

            content = textBox;
        }
        else
        {
            content = new TextBlock
            {
                Text = "Без фильтра",
                FontFamily = new FontFamily(model.FontFamily),
                FontSize = Math.Max(10, model.DataGridRowFontSize - 1),
                Foreground = mutedBrush,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
        }

        return new Border
        {
            Background = Brushes.Transparent,
            BorderBrush = separatorBrush,
            BorderThickness = borderThickness,
            Padding = new Thickness(2, 3),
            Child = content
        };
    }

    private void AttachModernDataGridColumnResizeHandles(
        DesignControlModel model,
        IReadOnlyList<BindingFieldModel> visibleFields,
        Grid headerTable,
        Grid bodyTable,
        Canvas overlay,
        IBrush accentBrush)
    {
        // The surface renders a sized clone. Commit only to the same live grid,
        // layout and source that supplied these handles.
        if (model.IsLocked || visibleFields.Count == 0 || VM.GetControl(model.Id) is not { } grid
            || GetActiveBindingSource(model.BindingSourceId) is not { } source)
            return;
        var layout = grid.DataGridColumns;

        const double handleWidth = 12;
        var fallbackWidth = Math.Max(56, model.Width / Math.Max(1, visibleFields.Count));

        var activeIndex = -1;
        var startPointerX = 0d;
        var startWidth = 0d;

        void ApplyLiveWidth(int columnIndex, double width)
        {
            var gridLength = new GridLength(width, GridUnitType.Pixel);
            headerTable.ColumnDefinitions[columnIndex].Width = gridLength;
            bodyTable.ColumnDefinitions[columnIndex].Width = gridLength;
        }

        void CommitResize(int columnIndex)
        {
            if (grid.IsLocked || !ReferenceEquals(VM.GetControl(model.Id), grid)
                || !ReferenceEquals(GetActiveBindingSource(grid.BindingSourceId), source)
                || !ReferenceEquals(grid.DataGridColumns, layout)) return;
            var field = visibleFields[columnIndex];
            var finalWidth = ClampModernDataGridColumnWidth(field, GetInteractivePreviewColumnWidth(headerTable.ColumnDefinitions[columnIndex], fallbackWidth));
            VM.SetGridColumnWidth(grid, field, Math.Round(finalWidth).ToString(CultureInfo.InvariantCulture));
            VM.StatusText = $"Ширина колонки «{field.Header}» изменена: {Math.Round(finalWidth)} px";
        }

        void RenderHandles()
        {
            overlay.Width = Math.Max(1, headerTable.Bounds.Width > 0 ? headerTable.Bounds.Width : model.Width);
            overlay.Height = Math.Max(1, headerTable.Bounds.Height);
            overlay.Children.Clear();

            if (!VM.IsControlSelected(model))
                return;

            var runningOffset = 0d;
            for (var columnIndex = 0; columnIndex < visibleFields.Count; columnIndex++)
            {
                runningOffset += GetInteractivePreviewColumnWidth(headerTable.ColumnDefinitions[columnIndex], fallbackWidth);

                if (!visibleFields[columnIndex].AllowResize)
                    continue;

                var handleIndex = columnIndex;
                var handle = new Border
                {
                    Width = handleWidth,
                    Height = Math.Max(1, headerTable.Bounds.Height),
                    Background = Brushes.Transparent,
                    Cursor = new Cursor(StandardCursorType.SizeWestEast),
                    Child = new Border
                    {
                        Width = 2,
                        CornerRadius = new CornerRadius(999),
                        Background = accentBrush,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Opacity = 0.9
                    }
                };

                Canvas.SetLeft(handle, Math.Max(0, runningOffset - (handleWidth * 0.5)));
                Canvas.SetTop(handle, 0);

                handle.PointerPressed += (_, e) =>
                {
                    var point = e.GetCurrentPoint(handle);
                    if (!point.Properties.IsLeftButtonPressed)
                        return;

                    activeIndex = handleIndex;
                    startPointerX = e.GetPosition(overlay).X;
                    startWidth = GetInteractivePreviewColumnWidth(headerTable.ColumnDefinitions[handleIndex], fallbackWidth);
                    _isResizingGridColumn = true;
                    VM.BeginUndoBatch();
                    e.Pointer.Capture(handle);
                    e.Handled = true;
                };

                handle.PointerMoved += (_, e) =>
                {
                    if (!_isResizingGridColumn || activeIndex != handleIndex)
                        return;

                    var delta = e.GetPosition(overlay).X - startPointerX;
                    var newWidth = ClampModernDataGridColumnWidth(visibleFields[handleIndex], startWidth + delta);
                    ApplyLiveWidth(handleIndex, newWidth);
                    Canvas.SetLeft(handle, Math.Max(0, e.GetPosition(overlay).X - (handleWidth * 0.5)));
                    e.Handled = true;
                };

                handle.PointerReleased += (_, e) =>
                {
                    if (!_isResizingGridColumn || activeIndex != handleIndex)
                        return;

                    _isResizingGridColumn = false;
                    activeIndex = -1;
                    CommitResize(handleIndex);
                    VM.CommitUndoBatch();
                    e.Pointer.Capture(null);
                    e.Handled = true;
                };

                handle.PointerCaptureLost += (_, _) =>
                {
                    if (!_isResizingGridColumn || activeIndex != handleIndex)
                        return;

                    _isResizingGridColumn = false;
                    activeIndex = -1;
                    CommitResize(handleIndex);
                    VM.CommitUndoBatch();
                };

                overlay.Children.Add(handle);
            }
        }

        headerTable.SizeChanged += (_, _) =>
        {
            if (!_isResizingGridColumn)
                RenderHandles();
        };

        Dispatcher.UIThread.Post(RenderHandles, DispatcherPriority.Loaded);
    }

    private Border CreateModernDataGridBodyCell(
        DesignControlModel model,
        BindingFieldModel field,
        int rowIndex,
        int columnIndex,
        string text,
        IBrush background,
        IBrush separatorBrush,
        IBrush foreground,
        IBrush mutedBrush,
        IBrush hoverBackground,
        IBrush selectedBackground,
        IBrush selectedForeground,
        Thickness borderThickness,
        Thickness padding,
        bool showData,
        bool useSemanticFormatting,
        bool isSelectedRow,
        Action onSelectRow)
    {
        var content = showData
            ? CreateModernDataGridValuePresenter(model, field, text, foreground, mutedBrush, useSemanticFormatting)
            : CreateModernDataGridSkeletonBar(model, rowIndex, columnIndex, mutedBrush);

        var cell = new Border
        {
            Background = background,
            BorderBrush = separatorBrush,
            BorderThickness = borderThickness,
            Padding = padding,
            Child = content
        };

        if (showData)
        {
            cell.Cursor = new Cursor(StandardCursorType.Hand);
            cell.PointerEntered += (_, _) =>
            {
                if (!isSelectedRow)
                    cell.Background = hoverBackground;
            };
            cell.PointerExited += (_, _) =>
            {
                cell.Background = isSelectedRow ? selectedBackground : background;
            };
            cell.PointerPressed += (_, e) =>
            {
                onSelectRow();
                cell.Background = selectedBackground;
                SetPresenterForeground(content, selectedForeground);
                e.Handled = true;
            };
        }

        return cell;
    }

    private static Border CreateModernDataGridFooterCell(
        DesignControlModel model,
        BindingFieldModel field,
        string text,
        IBrush background,
        IBrush separatorBrush,
        IBrush foreground,
        Thickness borderThickness,
        Thickness padding)
    {
        var normalizedSummaryType = BindingFieldModel.NormalizeSummaryType(field.SummaryType);
        return new Border
        {
            Background = background,
            BorderBrush = separatorBrush,
            BorderThickness = borderThickness,
            Padding = padding,
            Child = new TextBlock
            {
                Text = normalizedSummaryType == BindingFieldModel.SummaryTypeNone ? string.Empty : text,
                FontFamily = new FontFamily(model.FontFamily),
                FontSize = Math.Max(10, model.DataGridRowFontSize),
                FontWeight = FontWeight.SemiBold,
                Foreground = foreground,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = GetModernDataGridHorizontalAlignment(field.CellAlignment),
                TextAlignment = GetModernDataGridTextAlignment(field.CellAlignment),
                TextTrimming = TextTrimming.CharacterEllipsis
            }
        };
    }

    private static bool ShouldShowModernDataGridSummaryFooter(bool showFooter, IEnumerable<BindingFieldModel> fields)
    {
        return showFooter && fields.Any(field =>
            BindingFieldModel.NormalizeSummaryType(field.SummaryType) != BindingFieldModel.SummaryTypeNone);
    }

    private static string CalculateModernDataGridSummaryText(BindingFieldModel field, IReadOnlyList<Dictionary<string, string>> rows)
    {
        var summaryType = BindingFieldModel.NormalizeSummaryType(field.SummaryType);
        if (summaryType == BindingFieldModel.SummaryTypeNone)
            return string.Empty;

        if (summaryType == BindingFieldModel.SummaryTypeCount)
            return FormatModernDataGridSummaryValue(field, summaryType, rows.Count);

        var values = rows
            .Select(row => row.TryGetValue(field.Path, out var value) ? value : string.Empty)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .ToList();

        if (values.Count == 0)
            return string.Empty;

        var numbers = values
            .Select(value => TryParseModernDataGridNumber(value, out var number) ? (double?)number : null)
            .Where(number => number.HasValue)
            .Select(number => number!.Value)
            .ToList();

        return summaryType switch
        {
            BindingFieldModel.SummaryTypeSum when numbers.Count > 0 =>
                FormatModernDataGridSummaryValue(field, summaryType, numbers.Sum()),
            BindingFieldModel.SummaryTypeAvg when numbers.Count > 0 =>
                FormatModernDataGridSummaryValue(field, summaryType, numbers.Average()),
            BindingFieldModel.SummaryTypeMin when numbers.Count > 0 =>
                FormatModernDataGridSummaryValue(field, summaryType, numbers.Min()),
            BindingFieldModel.SummaryTypeMax when numbers.Count > 0 =>
                FormatModernDataGridSummaryValue(field, summaryType, numbers.Max()),
            BindingFieldModel.SummaryTypeMin =>
                FormatModernDataGridSummaryValue(field, summaryType, values.Min(StringComparer.CurrentCultureIgnoreCase) ?? string.Empty),
            BindingFieldModel.SummaryTypeMax =>
                FormatModernDataGridSummaryValue(field, summaryType, values.Max(StringComparer.CurrentCultureIgnoreCase) ?? string.Empty),
            _ => string.Empty
        };
    }

    private static string FormatModernDataGridSummaryValue(BindingFieldModel field, string summaryType, object value)
    {
        var format = field.SummaryFormat?.Trim();
        if (!string.IsNullOrWhiteSpace(format))
        {
            try
            {
                if (format.Contains("{0", StringComparison.Ordinal))
                    return string.Format(CultureInfo.CurrentCulture, format, value);

                if (value is IFormattable formattable)
                    return formattable.ToString(format, CultureInfo.CurrentCulture);
            }
            catch (FormatException)
            {
                // Если пользователь ошибся в формате, не ломаем превью, а показываем безопасное значение.
            }
        }

        return summaryType switch
        {
            BindingFieldModel.SummaryTypeCount => $"Count: {Convert.ToInt32(value, CultureInfo.InvariantCulture).ToString("N0", CultureInfo.CurrentCulture)}",
            BindingFieldModel.SummaryTypeSum when value is IFormattable formattable => $"Sum: {formattable.ToString("N2", CultureInfo.CurrentCulture)}",
            BindingFieldModel.SummaryTypeAvg when value is IFormattable formattable => $"Avg: {formattable.ToString("N2", CultureInfo.CurrentCulture)}",
            BindingFieldModel.SummaryTypeMin => $"Min: {value}",
            BindingFieldModel.SummaryTypeMax => $"Max: {value}",
            _ => value?.ToString() ?? string.Empty
        };
    }

    private static void SetPresenterForeground(Control control, IBrush foreground)
    {
        switch (control)
        {
            case TextBlock textBlock:
                textBlock.Foreground = foreground;
                break;
            case ContentControl { Content: Control child }:
                SetPresenterForeground(child, foreground);
                break;
            case Panel panel:
                foreach (var child in panel.Children.OfType<Control>())
                    SetPresenterForeground(child, foreground);
                break;
        }
    }

    private Control CreateModernDataGridValuePresenter(
        DesignControlModel model,
        BindingFieldModel field,
        string text,
        IBrush foreground,
        IBrush mutedBrush,
        bool useSemanticFormatting)
    {
        var signature = $"{field.Header} {field.Path} {field.TypeName}".ToLowerInvariant();
        var displayText = field.FormatDisplayValue(text);
        var horizontalAlignment = GetModernDataGridHorizontalAlignment(field.CellAlignment);
        var textAlignment = GetModernDataGridTextAlignment(field.CellAlignment);
        var textTrimming = GetModernDataGridTextTrimming(field.TextTrimming);
        var textWrapping = GetModernDataGridTextWrapping(field.TextWrapping);
        var maxLines = Math.Max(0, field.MaxLines);

        if (useSemanticFormatting && ModernDataGridLooksLikePercentage(signature, displayText))
        {
            var isNegative = displayText.Contains('-', StringComparison.Ordinal);
            return new Border
            {
                Background = new SolidColorBrush(Color.Parse(isNegative ? "#FEE2E2" : "#DCFCE7")),
                CornerRadius = new CornerRadius(999),
                Padding = new Thickness(10, 4),
                HorizontalAlignment = horizontalAlignment,
                Child = new TextBlock
                {
                    Text = displayText,
                    FontFamily = new FontFamily(model.FontFamily),
                    FontSize = Math.Max(10, model.DataGridRowFontSize - 1),
                    FontWeight = ParseFontWeight(model.DataGridRowFontWeight),
                    Foreground = new SolidColorBrush(Color.Parse(isNegative ? "#B91C1C" : "#15803D")),
                    TextTrimming = textTrimming,
                    TextWrapping = textWrapping,
                    MaxLines = maxLines
                }
            };
        }

        if (useSemanticFormatting && ModernDataGridLooksLikeBoolean(signature))
        {
            var isTrue = string.Equals(text, "Да", StringComparison.OrdinalIgnoreCase)
                || string.Equals(text, "true", StringComparison.OrdinalIgnoreCase);

            return new Border
            {
                Background = new SolidColorBrush(Color.Parse(isTrue ? "#DBEAFE" : "#E2E8F0")),
                CornerRadius = new CornerRadius(999),
                Padding = new Thickness(10, 4),
                HorizontalAlignment = horizontalAlignment,
                Child = new TextBlock
                {
                    Text = displayText,
                    FontFamily = new FontFamily(model.FontFamily),
                    FontSize = Math.Max(10, model.DataGridRowFontSize - 1),
                    FontWeight = ParseFontWeight(model.DataGridRowFontWeight),
                    Foreground = new SolidColorBrush(Color.Parse(isTrue ? "#1D4ED8" : "#475569")),
                    TextTrimming = textTrimming,
                    TextWrapping = textWrapping,
                    MaxLines = maxLines
                }
            };
        }

        if (useSemanticFormatting && ModernDataGridLooksLikeStatus(signature))
        {
            var (badgeBackground, badgeForeground, badgeBorder) = GetModernDataGridStatusPalette(displayText);
            return new Border
            {
                Background = new SolidColorBrush(badgeBackground),
                BorderBrush = new SolidColorBrush(badgeBorder),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(999),
                Padding = new Thickness(12, 5),
                HorizontalAlignment = horizontalAlignment,
                Child = new TextBlock
                {
                    Text = displayText,
                    FontFamily = new FontFamily(model.FontFamily),
                    FontSize = Math.Max(10, model.DataGridRowFontSize - 1),
                    FontWeight = ParseFontWeight(model.DataGridRowFontWeight),
                    Foreground = new SolidColorBrush(badgeForeground),
                    TextTrimming = textTrimming,
                    TextWrapping = textWrapping,
                    MaxLines = maxLines
                }
            };
        }

        if (useSemanticFormatting && ModernDataGridLooksLikeRating(signature))
        {
            return new TextBlock
            {
                Text = BuildModernDataGridRatingStars(displayText),
                FontFamily = new FontFamily(model.FontFamily),
                FontSize = Math.Max(11, model.DataGridRowFontSize),
                FontWeight = ParseFontWeight(model.DataGridRowFontWeight),
                Foreground = new SolidColorBrush(Color.Parse("#F59E0B")),
                TextTrimming = textTrimming,
                TextWrapping = textWrapping,
                MaxLines = maxLines,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = horizontalAlignment,
                TextAlignment = textAlignment
            };
        }

        var textBlock = new TextBlock
        {
            Text = displayText,
            FontFamily = new FontFamily(model.FontFamily),
            FontSize = Math.Max(11, model.DataGridRowFontSize),
            FontWeight = ParseFontWeight(model.DataGridRowFontWeight),
            Foreground = useSemanticFormatting && ModernDataGridLooksLikeSecondaryText(signature) ? mutedBrush : foreground,
            TextTrimming = textTrimming,
            TextWrapping = textWrapping,
            MaxLines = maxLines,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = horizontalAlignment,
            TextAlignment = textAlignment
        };

        return textBlock;
    }

    private static Border CreateModernDataGridSkeletonBar(
        DesignControlModel model,
        int rowIndex,
        int columnIndex,
        IBrush mutedBrush)
    {
        var width = 56 + ((rowIndex * 17) + (columnIndex * 23)) % 72;
        return new Border
        {
            Width = width,
            Height = Math.Max(8, model.FontSize - 2),
            Background = mutedBrush,
            CornerRadius = new CornerRadius(999),
            Opacity = 0.22,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = GetModernDataGridHorizontalAlignment(model.DataGridTextAlignment)
        };
    }

    private static double GetClassicPreviewDataGridHeaderHeight(double fontSize)
    {
        return Math.Max(34, Math.Ceiling(fontSize * 1.8 + 14));
    }

    private static double GetClassicPreviewDataGridRowHeight(double fontSize)
    {
        return Math.Max(28, Math.Ceiling(fontSize * 1.7 + 14));
    }

    private static Thickness GetClassicPreviewDataGridCellPadding(double fontSize)
    {
        var vertical = Math.Max(6, Math.Ceiling(fontSize * 0.35));
        return new Thickness(8, vertical);
    }

    private static double GetModernPreviewDataGridHeaderHeight(double fontSize)
    {
        return Math.Max(42, Math.Ceiling(fontSize * 2.0 + 14));
    }

    private static double GetModernPreviewDataGridRowHeight(double fontSize)
    {
        return Math.Max(34, Math.Ceiling(fontSize * 1.9 + 16));
    }

    private static Thickness GetModernPreviewDataGridHeaderPadding(double fontSize)
    {
        var top = Math.Max(10, Math.Ceiling(fontSize * 0.45));
        var bottom = Math.Max(12, Math.Ceiling(fontSize * 0.55));
        return new Thickness(16, top, 16, bottom);
    }

    private static Thickness GetModernPreviewDataGridCellPadding(double fontSize)
    {
        var vertical = Math.Max(11, Math.Ceiling(fontSize * 0.55));
        return new Thickness(16, vertical);
    }

    private static HorizontalAlignment GetModernDataGridHorizontalAlignment(string? alignment)
    {
        return BindingFieldModel.NormalizeAlignment(alignment) switch
        {
            BindingFieldModel.AlignmentCenter => HorizontalAlignment.Center,
            BindingFieldModel.AlignmentRight => HorizontalAlignment.Right,
            _ => HorizontalAlignment.Left
        };
    }

    private static TextAlignment GetModernDataGridTextAlignment(string? alignment)
    {
        return BindingFieldModel.NormalizeAlignment(alignment) switch
        {
            BindingFieldModel.AlignmentCenter => TextAlignment.Center,
            BindingFieldModel.AlignmentRight => TextAlignment.Right,
            _ => TextAlignment.Left
        };
    }

    private static TextTrimming GetModernDataGridTextTrimming(string? trimming)
    {
        return BindingFieldModel.NormalizeTextTrimming(trimming) switch
        {
            BindingFieldModel.TextTrimmingNone => TextTrimming.None,
            BindingFieldModel.TextTrimmingWordEllipsis => TextTrimming.WordEllipsis,
            _ => TextTrimming.CharacterEllipsis
        };
    }

    private static TextWrapping GetModernDataGridTextWrapping(string? wrapping)
    {
        return BindingFieldModel.NormalizeTextWrapping(wrapping) switch
        {
            BindingFieldModel.TextWrappingWrap => TextWrapping.Wrap,
            _ => TextWrapping.NoWrap
        };
    }

    private static bool CanModernDataGridSort(BindingFieldModel field) => field.AllowSort && field.IsSortable;

    private static Avalonia.Controls.Shapes.Path CreateModernDataGridFilterIcon(IBrush brush)
    {
        return new Avalonia.Controls.Shapes.Path
        {
            Width = 10,
            Height = 8,
            Stretch = Stretch.Fill,
            Fill = brush,
            Data = Geometry.Parse("M1,1 L5,6 L9,1 L7.8,0 L5,3.2 L2.2,0 Z"),
            VerticalAlignment = VerticalAlignment.Center
        };
    }

    private static ColumnDefinition CreateModernDataGridColumnDefinition(BindingFieldModel field)
    {
        var definition = CreateModernDataGridColumnDefinition(field.Width);
        definition.MinWidth = Math.Max(0, field.MinWidth);
        if (field.MaxWidth > 0)
            definition.MaxWidth = Math.Max(definition.MinWidth, field.MaxWidth);
        return definition;
    }

    private static ColumnDefinition CreateModernDataGridColumnDefinition(string? width)
    {
        if (string.IsNullOrWhiteSpace(width))
            return new ColumnDefinition(1, GridUnitType.Star);

        var normalized = width.Trim().Replace(',', '.');
        if (normalized.EndsWith("*", StringComparison.Ordinal))
        {
            var factorPart = normalized[..^1];
            if (string.IsNullOrWhiteSpace(factorPart))
                return new ColumnDefinition(1, GridUnitType.Star);

            return double.TryParse(factorPart, NumberStyles.Float, CultureInfo.InvariantCulture, out var starValue) && starValue > 0
                ? new ColumnDefinition(starValue, GridUnitType.Star)
                : new ColumnDefinition(1, GridUnitType.Star);
        }

        return double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out var pixelValue) && pixelValue > 0
            ? new ColumnDefinition(pixelValue, GridUnitType.Pixel)
            : new ColumnDefinition(1, GridUnitType.Star);
    }

    private static double ClampModernDataGridColumnWidth(BindingFieldModel field, double width)
    {
        var minWidth = Math.Max(0, field.MinWidth);
        var maxWidth = Math.Max(0, field.MaxWidth);
        var clamped = Math.Max(minWidth, width);
        return maxWidth > 0 ? Math.Min(maxWidth, clamped) : clamped;
    }

    private static double GetInteractivePreviewColumnWidth(ColumnDefinition definition, double fallbackWidth)
    {
        if (definition.ActualWidth > 1)
            return definition.ActualWidth;

        if (definition.Width.IsAbsolute && definition.Width.Value > 0)
            return definition.Width.Value;

        return fallbackWidth;
    }

    private static List<Dictionary<string, string>> BuildModernPreviewRows(IReadOnlyList<BindingFieldModel> fields, int rowCount)
    {
        return PreviewRowsLoader.BuildDemoRows(fields, rowCount).ToList();
    }

    private static List<Dictionary<string, string>> ClonePreviewRows(IReadOnlyList<Dictionary<string, string>> rows)
    {
        return rows
            .Select(row => new Dictionary<string, string>(row, row.Comparer))
            .ToList();
    }

    private List<Dictionary<string, string>> ApplyModernPreviewSort(
        List<Dictionary<string, string>> rows,
        IReadOnlyList<BindingFieldModel> fields,
        string controlId)
    {
        BindingFieldModel? sortedField;
        string sortDirection;

        sortedField = fields
            .Where(CanModernDataGridSort)
            .Where(field => !string.Equals(field.SortDirection, BindingFieldModel.SortDirectionNone, StringComparison.OrdinalIgnoreCase))
            .OrderBy(field => field.SortOrder < 0 ? int.MaxValue : field.SortOrder)
            .FirstOrDefault();
        sortDirection = sortedField?.SortDirection ?? BindingFieldModel.SortDirectionNone;

        if (sortedField is null || string.Equals(sortDirection, BindingFieldModel.SortDirectionNone, StringComparison.OrdinalIgnoreCase))
            return rows;

        var descending = string.Equals(sortDirection, BindingFieldModel.SortDirectionDescending, StringComparison.OrdinalIgnoreCase);
        var orderedRows = descending
            ? rows.OrderByDescending(row => GetModernDataGridSortKey(sortedField, row.GetValueOrDefault(sortedField.Path, string.Empty)))
            : rows.OrderBy(row => GetModernDataGridSortKey(sortedField, row.GetValueOrDefault(sortedField.Path, string.Empty)));

        return orderedRows.ToList();
    }

    private static List<Dictionary<string, string>> ApplyModernPreviewFilter(
        List<Dictionary<string, string>> rows,
        IReadOnlyList<BindingFieldModel> fields,
        IReadOnlyDictionary<string, string> filterValues,
        string? filterMode)
    {
        if (filterValues.Count == 0)
            return rows;

        var activeFilters = fields
            .Where(field => field.AllowFilter)
            .Select(field => new
            {
                Field = field,
                Query = filterValues.TryGetValue(field.Path, out var value) ? value?.Trim() : string.Empty
            })
            .Where(item => !string.IsNullOrWhiteSpace(item.Query))
            .ToList();

        if (activeFilters.Count == 0)
            return rows;

        return rows
            .Where(row => activeFilters.All(filter =>
                MatchesModernDataGridFilter(
                    row.GetValueOrDefault(filter.Field.Path, string.Empty),
                    filter.Query!,
                    filterMode)))
            .ToList();
    }

    private static bool MatchesModernDataGridFilter(string? value, string query, string? filterMode)
    {
        var text = value ?? string.Empty;
        return DesignControlModel.NormalizeDataGridFilterMode(filterMode) switch
        {
            DesignControlModel.DataGridFilterModeStartsWith => text.StartsWith(query, StringComparison.OrdinalIgnoreCase),
            DesignControlModel.DataGridFilterModeEquals => string.Equals(text, query, StringComparison.OrdinalIgnoreCase),
            _ => text.Contains(query, StringComparison.OrdinalIgnoreCase)
        };
    }

    private Dictionary<string, string> GetDataGridFilterValues(string controlId)
    {
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    private static string CreateModernDataGridRowKey(IReadOnlyDictionary<string, string> row, int rowIndex)
    {
        if (row.Count == 0)
            return rowIndex.ToString(CultureInfo.InvariantCulture);

        return string.Join(
            "\u001F",
            row
                .OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
                .Select(item => $"{item.Key}={item.Value}"));
    }

    private bool IsRuntimeDataGridRowSelected(string controlId, string rowKey)
    {
        return false;
    }

    private void SelectRuntimeDataGridRow(
        DesignControlModel model,
        string rowKey,
        IReadOnlyDictionary<string, string>? rowValues)
    {
        VM.StatusText = "Режим просмотра не выполняет DataGrid.SelectionChanged. Откройте «Предпросмотр запуска».";
    }

    private Dictionary<string, string> BuildRuntimeSourceValues(DesignControlModel source, string currentValue)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        switch (source.Type)
        {
            case DesignerControlTypes.TextBox:
            case DesignerControlTypes.TextBlock:
                values[InteractionModel.TargetPropertyText] = currentValue;
                break;

            case DesignerControlTypes.Button:
                values[InteractionModel.TargetPropertyContent] = currentValue;
                break;

            case DesignerControlTypes.CheckBox:
                values[InteractionModel.TargetPropertyIsChecked] = currentValue;
                break;
        }

        values["Value"] = currentValue;
        return values;
    }

    private bool ApplyRuntimeInteractions(
        DesignControlModel source,
        string eventName,
        IReadOnlyDictionary<string, string> sourceValues)
    {
        return false;
    }

    private async Task ShowRuntimeMessageAsync(string message, string? title)
    {
        try
        {
            var closeButton = new Button
            {
                Content = "OK",
                MinWidth = 92,
                HorizontalAlignment = HorizontalAlignment.Right
            };

            var dialog = new Window
            {
                Title = string.IsNullOrWhiteSpace(title) ? "Сообщение" : title,
                Width = 380,
                Height = 180,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = new StackPanel
                {
                    Margin = new Thickness(18),
                    Spacing = 16,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = string.IsNullOrWhiteSpace(message) ? "Сообщение" : message,
                            TextWrapping = TextWrapping.Wrap
                        },
                        closeButton
                    }
                }
            };

            closeButton.Click += (_, _) => dialog.Close();
            await dialog.ShowDialog(this);
        }
        catch (Exception ex)
        {
            VM.StatusText = $"Preview message failed: {ex.Message}";
        }
    }

    private static (int Kind, double Number, DateTime Date, string Text) GetModernDataGridSortKey(BindingFieldModel field, string value)
    {
        if (TryParseModernDataGridNumber(value, out var number))
            return (0, number, default, string.Empty);

        if (DateTime.TryParse(value, CultureInfo.CurrentCulture, DateTimeStyles.None, out var date)
            || DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
        {
            return (1, 0, date, string.Empty);
        }

        return (2, 0, default, value ?? string.Empty);
    }

    private static string CreateModernPreviewValue(string header, string path, string typeName, string sampleValue, int rowIndex)
    {
        var signature = $"{header} {path} {typeName}".ToLowerInvariant();

        if (ModernDataGridLooksLikeRating(signature))
            return rowIndex switch
            {
                0 => "4.9",
                1 => "4.2",
                2 => "3.8",
                3 => "4.6",
                4 => "2.9",
                _ => ((rowIndex % 5) + 1).ToString("0.0", CultureInfo.InvariantCulture)
            };

        if (ModernDataGridLooksLikePercentage(signature, sampleValue))
            return rowIndex switch
            {
                0 => "2.2%",
                1 => "-1.9%",
                2 => "4.7%",
                3 => "0.1%",
                4 => "3.6%",
                _ => $"{((rowIndex % 7) - 2) * 1.1:0.0}%"
            };

        if (ModernDataGridLooksLikeStatus(signature))             return rowIndex switch             {                 0 => "??????? ????????",                 1 => "??????? ????",                 2 => "????? ???",                 3 => "??????? ???????",                 4 => "? ??????",                 _ => "???????"             }; 
        if (ModernDataGridLooksLikeBoolean(signature))
            return rowIndex % 2 == 0 ? "Да" : "Нет";

        if (ModernDataGridLooksLikeCurrency(signature))
            return $"{12500 + (rowIndex * 1450):N0} ₽";

        if (ModernDataGridLooksLikeDate(signature))
            return DateTime.Today.AddDays(-rowIndex * 3).ToString("dd.MM.yyyy", CultureInfo.CurrentCulture);

        if (ModernDataGridLooksLikeNumeric(signature, sampleValue))
        {
            if (TryParseModernDataGridNumber(sampleValue, out var sampleNumber))
                return (sampleNumber + rowIndex).ToString("0.##", CultureInfo.InvariantCulture);

            return (1000 + rowIndex).ToString(CultureInfo.InvariantCulture);
        }

        if (!string.IsNullOrWhiteSpace(sampleValue))
            return rowIndex == 0 ? sampleValue : $"{sampleValue} • {rowIndex + 1}";

        return rowIndex == 0 ? (string.IsNullOrWhiteSpace(header) ? path : header) : $"{(string.IsNullOrWhiteSpace(header) ? path : header)} {rowIndex + 1}";
    }

    private static bool TryParseModernDataGridNumber(string? value, out double number)
    {
        number = 0;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var filtered = new string(value
            .Where(ch => char.IsDigit(ch) || ch is '-' or '+' or '.' or ',')
            .ToArray());

        return double.TryParse(filtered.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out number)
            || double.TryParse(filtered, NumberStyles.Float, CultureInfo.CurrentCulture, out number);
    }

    private static bool ModernDataGridLooksLikeEmail(string signature)
    {
        return signature.Contains("email", StringComparison.Ordinal)
            || signature.Contains("mail", StringComparison.Ordinal);
    }

    private static bool ModernDataGridLooksLikeName(string signature)
    {
        return signature.Contains("name", StringComparison.Ordinal)
            || signature.Contains("fio", StringComparison.Ordinal)
            || signature.Contains("full", StringComparison.Ordinal)
            || signature.Contains("customer", StringComparison.Ordinal)
            || signature.Contains("client", StringComparison.Ordinal);
    }

    private static bool ModernDataGridLooksLikeLocation(string signature)
    {
        return signature.Contains("province", StringComparison.Ordinal)
            || signature.Contains("country", StringComparison.Ordinal)
            || signature.Contains("city", StringComparison.Ordinal)
            || signature.Contains("region", StringComparison.Ordinal);
    }

    private static bool ModernDataGridLooksLikeDate(string signature)
    {
        return signature.Contains("date", StringComparison.Ordinal)
            || signature.Contains("created", StringComparison.Ordinal)
            || signature.Contains("updated", StringComparison.Ordinal)
            || signature.Contains("time", StringComparison.Ordinal);
    }

    private static bool ModernDataGridLooksLikeBoolean(string signature)
    {
        return signature.Contains("bool", StringComparison.Ordinal)
            || signature.Contains("active", StringComparison.Ordinal)
            || signature.Contains("enabled", StringComparison.Ordinal)
            || signature.Contains("available", StringComparison.Ordinal)
            || signature.Contains("visible", StringComparison.Ordinal);
    }

    private static bool ModernDataGridLooksLikeRating(string signature)
    {
        return signature.Contains("rating", StringComparison.Ordinal)
            || signature.Contains("score", StringComparison.Ordinal)
            || signature.Contains("rank", StringComparison.Ordinal);
    }

    private static bool ModernDataGridLooksLikeStatus(string signature)
    {
        return signature.Contains("status", StringComparison.Ordinal)
            || signature.Contains("state", StringComparison.Ordinal)
            || signature.Contains("stage", StringComparison.Ordinal)
            || signature.Contains("result", StringComparison.Ordinal)
            || signature.Contains("workflow", StringComparison.Ordinal);
    }

    private static bool ModernDataGridLooksLikeCurrency(string signature)
    {
        return signature.Contains("price", StringComparison.Ordinal)
            || signature.Contains("cost", StringComparison.Ordinal)
            || signature.Contains("amount", StringComparison.Ordinal)
            || signature.Contains("sum", StringComparison.Ordinal)
            || signature.Contains("total", StringComparison.Ordinal)
            || signature.Contains("salary", StringComparison.Ordinal);
    }

    private static bool ModernDataGridLooksLikePercentage(string signature, string? value)
    {
        return signature.Contains("%", StringComparison.Ordinal)
            || signature.Contains("percent", StringComparison.Ordinal)
            || signature.Contains("rate", StringComparison.Ordinal)
            || signature.Contains("gdp", StringComparison.Ordinal)
            || signature.Contains("unemployment", StringComparison.Ordinal)
            || (!string.IsNullOrWhiteSpace(value) && value.Contains('%', StringComparison.Ordinal));
    }

    private static bool ModernDataGridLooksLikeSecondaryText(string signature)
    {
        return ModernDataGridLooksLikeEmail(signature)
            || signature.Contains("description", StringComparison.Ordinal)
            || signature.Contains("comment", StringComparison.Ordinal);
    }

    private static (Color Background, Color Foreground, Color Border) GetModernDataGridStatusPalette(string text)
    {
        var value = text?.ToLowerInvariant() ?? string.Empty;

        if (value.Contains("закры") || value.Contains("done") || value.Contains("complete") || value.Contains("готов"))
            return (Color.Parse("#DCFCE7"), Color.Parse("#166534"), Color.Parse("#86EFAC"));

        if (value.Contains("ожида") || value.Contains("pending") || value.Contains("сч") || value.Contains("invoice"))
            return (Color.Parse("#FEF3C7"), Color.Parse("#92400E"), Color.Parse("#FCD34D"));

        if (value.Contains("ошиб") || value.Contains("reject") || value.Contains("cancel") || value.Contains("fail"))
            return (Color.Parse("#FEE2E2"), Color.Parse("#991B1B"), Color.Parse("#FCA5A5"));

        return (Color.Parse("#DBEAFE"), Color.Parse("#1D4ED8"), Color.Parse("#93C5FD"));
    }

    private static bool ModernDataGridLooksLikeNumeric(string signature, string? value)
    {
        if (ModernDataGridLooksLikePercentage(signature, value)
            || ModernDataGridLooksLikeCurrency(signature)
            || ModernDataGridLooksLikeRating(signature))
        {
            return true;
        }

        return signature.Contains("id", StringComparison.Ordinal)
            || signature.Contains("count", StringComparison.Ordinal)
            || signature.Contains("number", StringComparison.Ordinal)
            || signature.Contains("qty", StringComparison.Ordinal)
            || signature.Contains("int", StringComparison.Ordinal)
            || signature.Contains("decimal", StringComparison.Ordinal)
            || signature.Contains("double", StringComparison.Ordinal)
            || signature.Contains("float", StringComparison.Ordinal)
            || TryParseModernDataGridNumber(value, out _);
    }

    private static string BuildModernDataGridRatingStars(string text)
    {
        if (!TryParseModernDataGridNumber(text, out var value))
            value = 4;

        var filled = (int)Math.Round(Math.Clamp(value, 0, 5), MidpointRounding.AwayFromZero);
        return string.Concat(Enumerable.Range(0, 5).Select(index => index < filled ? "★" : "☆"));
    }

    private static string GetCycledPreviewValue(int rowIndex, IReadOnlyList<string> values)
    {
        if (values.Count == 0)
            return string.Empty;

        var normalizedIndex = Math.Abs(rowIndex) % values.Count;
        return values[normalizedIndex];
    }

    private static Color BlendColor(Color from, Color to, double amount)
    {
        var mix = Math.Clamp(amount, 0, 1);
        return Color.FromArgb(
            (byte)Math.Round(from.A + ((to.A - from.A) * mix)),
            (byte)Math.Round(from.R + ((to.R - from.R) * mix)),
            (byte)Math.Round(from.G + ((to.G - from.G) * mix)),
            (byte)Math.Round(from.B + ((to.B - from.B) * mix)));
    }

    private Control? TryCreateImageControl(DesignControlModel model)
    {
        var bitmap = TryLoadBitmap(model.ImageSource);
        if (bitmap is null)
            return null;

        return new Image
        {
            Width = model.Width,
            Height = model.Height,
            Source = bitmap,
            Stretch = ParseStretch(model.Stretch),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            IsHitTestVisible = false
        };
    }

    private Bitmap? TryLoadBitmap(string? source)
    {
        if (string.IsNullOrWhiteSpace(source))
            return null;

        if (_imageCache.TryGetValue(source, out var cached))
            return cached;

        try
        {
            Bitmap bitmap;

            if (source.StartsWith("avares://", StringComparison.OrdinalIgnoreCase))
            {
                using var stream = AssetLoader.Open(new Uri(source));
                bitmap = new Bitmap(stream);
            }
            else if (Uri.TryCreate(source, UriKind.Absolute, out var absoluteUri) && absoluteUri.IsFile && File.Exists(absoluteUri.LocalPath))
            {
                using var stream = File.OpenRead(absoluteUri.LocalPath);
                bitmap = new Bitmap(stream);
            }
            else if (System.IO.Path.IsPathRooted(source) && File.Exists(source))
            {
                using var stream = File.OpenRead(source);
                bitmap = new Bitmap(stream);
            }
            else
            {
                _imageCache[source] = null;
                return null;
            }

            _imageCache[source] = bitmap;
            return bitmap;
        }
        catch
        {
            _imageCache[source] = null;
            return null;
        }
    }

    private TextBlock CreatePreviewText(
        string text,
        DesignControlModel model,
        string foreground,
        HorizontalAlignment horizontalAlignment,
        VerticalAlignment verticalAlignment)
    {
        var foregroundBrush = ParseBrush(foreground, "#0F172A");
        VM.AddInteractionTrace(
            "RENDER_CONTROL_FOREGROUND",
            $"control={model.Name}:{model.Id}; type={model.Type}; foreground={foreground}; actualBrush={DescribeBrush(foregroundBrush)}",
            GetFocusedElementDebugName(),
            CaptureViewInteractionState());
        return new TextBlock
        {
            Text = text,
            Foreground = foregroundBrush,
            FontFamily = new FontFamily(model.FontFamily),
            FontSize = model.FontSize,
            FontWeight = ParseFontWeight(model.FontWeight),
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = horizontalAlignment,
            VerticalAlignment = verticalAlignment
        };
    }

    private static Thickness UniformThickness(double value)
    {
        return new Thickness(Math.Max(0, value));
    }

    private static Thickness GetDataGridCellContentPadding(double requestedPadding, double rowHeight, double fontSize)
    {
        var requested = Math.Max(0, requestedPadding);
        if (requested <= 0)
            return new Thickness(0);

        var horizontal = Math.Min(requested, 10);
        var estimatedTextHeight = Math.Max(8, fontSize);
        var safeVertical = Math.Floor((Math.Max(18, rowHeight) - estimatedTextHeight - 4) / 2);
        var verticalLimit = Math.Max(1, Math.Min(4, safeVertical));
        var vertical = Math.Min(requested, verticalLimit);
        return new Thickness(horizontal, vertical);
    }

    private static CornerRadius UniformCornerRadius(double value)
    {
        return new CornerRadius(Math.Max(0, value));
    }

    private static IBrush ParseBrush(string? value, string fallback)
    {
        try
        {
            return Brush.Parse(string.IsNullOrWhiteSpace(value) ? fallback : value);
        }
        catch
        {
            return Brush.Parse(fallback);
        }
    }

    private static Color ParseColor(string? value, string fallback)
    {
        try
        {
            return Color.Parse(string.IsNullOrWhiteSpace(value) ? fallback : value);
        }
        catch
        {
            return Color.Parse(fallback);
        }
    }

    private static IBrush ContrastBrush(Color color)
    {
        var luminance = ((0.2126 * color.R) + (0.7152 * color.G) + (0.0722 * color.B)) / 255d;
        return luminance > 0.6 ? Brushes.Black : Brushes.White;
    }

    private static bool IsDarkColor(Color color)
    {
        var luminance = ((0.2126 * color.R) + (0.7152 * color.G) + (0.0722 * color.B)) / 255d;
        return luminance < 0.45;
    }

    private static FontWeight ParseFontWeight(string? value)
    {
        return value?.Trim().ToLowerInvariant() switch
        {
            "thin" => FontWeight.Thin,
            "light" => FontWeight.Light,
            "medium" => FontWeight.Medium,
            "semibold" => FontWeight.SemiBold,
            "bold" => FontWeight.Bold,
            "black" => FontWeight.Black,
            _ => FontWeight.Normal
        };
    }

    private static Stretch ParseStretch(string? value)
    {
        return value?.Trim().ToLowerInvariant() switch
        {
            "fill" => Stretch.Fill,
            "uniformtofill" => Stretch.UniformToFill,
            "none" => Stretch.None,
            _ => Stretch.Uniform
        };
    }

    private void OpenControlContextMenuRequest(string controlId, string documentId, string sessionId)
    {
        if (VM.DocumentSessionId == sessionId) OpenCurrentControlContextMenu(controlId, documentId);
    }

    private void OpenCurrentControlContextMenu(string controlId, string documentId)
    {
        // A selection render is timer-coalesced. Opening before that render leaves
        // the Popup owned by a shell that the pending tick will detach and close.
        // Complete already scheduled work once; do not delay/retry popup creation.
        if (VM.ActiveDocumentId != documentId || VM.GetControl(controlId) is null) return;
        if (_isDesignerRenderScheduled && _scheduledDesignerRenderSessionId == VM.DocumentSessionId)
            RenderDesigner();
        // Selection/render can retire a shell while a routed context request is in
        // flight. Resolve the active shell, never attach a popup to the old visual.
        if (VM.ActiveDocumentId != documentId || VM.GetControl(controlId) is not { } model
            || !_wrapperByControlId.TryGetValue(controlId, out var target)
            || target.GetVisualRoot() is null) return;
        var menu = target.ContextMenu ??= CreateControlContextMenu(model);
        if (!menu.IsOpen) menu.Open(target);
    }

    private ContextMenu CreateControlContextMenu(DesignControlModel model)
    {
        using var profileStage = LayoutDropProfile.Stage("CreateContextMenus");
        LayoutDropProfile.Count("ContextMenusCreated");
        MenuItem CreateCommandItem(EditorCommandId commandId, string? fallbackHeader = null)
        {
            var command = VM.GetEditorCommand(commandId);
            var header = fallbackHeader ?? command?.Title ?? commandId.ToString();
            if (command is not null && !string.IsNullOrWhiteSpace(command.Shortcut))
                header = $"{header}\t{command.Shortcut}";

            var item = new MenuItem
            {
                Header = header,
                Command = command
            };
            ToolTip.SetTip(item, command?.Hint);
            return item;
        }

        var duplicateItem = CreateCommandItem(EditorCommandId.Duplicate, "Дублировать");
        var lockItem = CreateCommandItem(EditorCommandId.Lock, "Заблокировать");
        var unlockItem = CreateCommandItem(EditorCommandId.Unlock, "Разблокировать");
        var deleteItem = CreateCommandItem(EditorCommandId.Delete, "Удалить");
        var alignLeftItem = CreateCommandItem(EditorCommandId.AlignLeft, "По левому краю");
        var alignTopItem = CreateCommandItem(EditorCommandId.AlignTop, "По верхнему краю");
        var alignRightItem = CreateCommandItem(EditorCommandId.AlignRight, "По правому краю");
        var alignCenterItem = CreateCommandItem(EditorCommandId.AlignCenter, "По центру");
        var alignBottomItem = CreateCommandItem(EditorCommandId.AlignBottom, "По нижнему краю");

        var alignMiddleItem = new MenuItem
        {
            Header = "По середине",
            Command = VM.AlignSelectionMiddleCommand
        };

        var distributeHorizontalItem = CreateCommandItem(EditorCommandId.DistributeHorizontal, "Распределить по горизонтали");
        var distributeVerticalItem = CreateCommandItem(EditorCommandId.DistributeVertical, "Распределить по вертикали");

        var matchWidthItem = new MenuItem
        {
            Header = "Одинаковая ширина",
            Command = VM.MatchSelectionWidthCommand
        };

        var matchHeightItem = new MenuItem
        {
            Header = "Одинаковая высота",
            Command = VM.MatchSelectionHeightCommand
        };

        var matchSizeItem = new MenuItem
        {
            Header = "Одинаковый размер",
            Command = VM.MatchSelectionSizeCommand
        };

        var copyStyleItem = new MenuItem
        {
            Header = "Копировать стиль",
            Command = VM.CopyStyleCommand
        };

        var pasteStyleItem = new MenuItem
        {
            Header = "Вставить стиль",
            Command = VM.PasteStyleCommand
        };

        var bringToFrontItem = CreateCommandItem(EditorCommandId.BringToFront, "На передний план");
        var sendToBackItem = CreateCommandItem(EditorCommandId.SendToBack, "На задний план");

        var wrapInContainerItem = new MenuItem
        {
            Header = "Обернуть в контейнер"
        };
        wrapInContainerItem.Click += (_, _) => VM.WrapSelectionInContainer();

        var alignMenu = new MenuItem
        {
            Header = "Выровнять",
            ItemsSource = new object[]
            {
                alignLeftItem,
                alignTopItem,
                alignRightItem,
                alignBottomItem,
                alignCenterItem,
                alignMiddleItem
            }
        };

        var distributeMenu = new MenuItem
        {
            Header = "Распределить",
            ItemsSource = new object[]
            {
                distributeHorizontalItem,
                distributeVerticalItem
            }
        };

        var sizeMenu = new MenuItem
        {
            Header = "Размер",
            ItemsSource = new object[]
            {
                matchWidthItem,
                matchHeightItem,
                matchSizeItem
            }
        };

        var styleMenu = new MenuItem
        {
            Header = "Стиль",
            ItemsSource = new object[]
            {
                copyStyleItem,
                pasteStyleItem
            }
        };

        var menuItems = new List<object>();
        if (VM.SupportsText(model))
        {
            var editableProperty = GetInlineCanvasEditableProperty(model);
            var editTextItem = new MenuItem
            {
                Header = $"Изменить: {GetInlineCanvasPropertyTitle(model, editableProperty)}",
                IsEnabled = !model.IsLocked
            };
            editTextItem.Click += (_, _) => OpenInlineCanvasEditor(model, editableProperty);
            menuItems.Add(editTextItem);
            menuItems.Add(new Separator());
        }

        menuItems.Add(duplicateItem);
        menuItems.Add(lockItem);
        menuItems.Add(unlockItem);
        menuItems.Add(deleteItem);
        menuItems.Add(new Separator());
        menuItems.Add(alignMenu);
        menuItems.Add(distributeMenu);
        menuItems.Add(sizeMenu);
        menuItems.Add(styleMenu);
        menuItems.Add(bringToFrontItem);
        menuItems.Add(sendToBackItem);
        menuItems.Add(new Separator());
        menuItems.Add(wrapInContainerItem);

        var contextMenu = new ContextMenu();
        contextMenu.Placement = PlacementMode.Pointer;
        contextMenu.ItemsSource = menuItems;

        contextMenu.Opened += (_, _) =>
        {
            VM.RefreshEditorCommands();
            var selectedRootCount = VM.GetVisibleEditableSelectedRootControls().Count;
            var canArrange = selectedRootCount > 1;
            var canDistribute = selectedRootCount > 2;
            lockItem.IsEnabled = VM.CanLockSelected;
            unlockItem.IsEnabled = VM.CanUnlockSelected;
            alignMenu.IsEnabled = canArrange;
            alignLeftItem.IsEnabled = canArrange;
            alignTopItem.IsEnabled = canArrange;
            alignRightItem.IsEnabled = canArrange;
            alignBottomItem.IsEnabled = canArrange;
            alignCenterItem.IsEnabled = canArrange;
            alignMiddleItem.IsEnabled = canArrange;
            distributeMenu.IsEnabled = canDistribute;
            distributeHorizontalItem.IsEnabled = canDistribute;
            distributeVerticalItem.IsEnabled = canDistribute;
            sizeMenu.IsEnabled = canArrange;
            matchWidthItem.IsEnabled = canArrange;
            matchHeightItem.IsEnabled = canArrange;
            matchSizeItem.IsEnabled = canArrange;
            copyStyleItem.IsEnabled = VM.CanCopyStyle;
            pasteStyleItem.IsEnabled = VM.CanPasteStyle;
            wrapInContainerItem.IsEnabled = VM.CanWrapSelectionInContainer();
        };

        return contextMenu;
    }

    private async void BeginInlineCanvasInteraction(DesignControlModel model)
    {
        if (VM.IsUserPreviewMode)
            return;

        if (model.IsLocked)
            return;

        if (model.Type == DesignerControlTypes.Image)
        {
            CloseInlineCanvasEditor(commitChanges: true);
            await PickImageForControlAsync(model);
            return;
        }

        if (!VM.SupportsText(model))
            return;

        var propertyName = GetInlineCanvasEditableProperty(model);
        OpenInlineCanvasEditor(model, propertyName);
    }

    private void OpenInlineCanvasEditor(DesignControlModel model, string propertyName)
    {
        if (!VM.CanEditAxamlProperty(model, propertyName))
            return;
        CloseInlineCanvasEditor(commitChanges: true);

        if (!ReferenceEquals(VM.SelectedControl, model))
            VM.SelectSingleControl(model);

        var frame = GetInlineCanvasEditorFrame(model, propertyName);
        var isMultiline = model.Type is DesignerControlTypes.TextBlock or DesignerControlTypes.Border;
        var editor = new TextBox
        {
            Width = frame.Width,
            Height = frame.Height,
            MinWidth = Math.Min(120, frame.Width),
            MinHeight = 30,
            Text = GetInlineCanvasText(model, propertyName),
            AcceptsReturn = isMultiline,
            TextWrapping = isMultiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
            FontFamily = new FontFamily(model.FontFamily),
            FontSize = Math.Max(11, model.FontSize),
            FontWeight = ParseFontWeight(model.FontWeight),
            Background = new SolidColorBrush(Color.Parse("#FFFFFF")),
            Foreground = ParseBrush(model.Foreground, "#0F172A"),
            BorderBrush = new SolidColorBrush(Color.Parse("#2563EB")),
            BorderThickness = new Thickness(2),
            Padding = new Thickness(8, 6),
            Tag = model,
            Watermark = propertyName == nameof(DesignControlModel.PlaceholderText) ? "Введите placeholder..." : "Введите текст..."
        };

        editor.Watermark = $"Введите {GetInlineCanvasPropertyTitle(model, propertyName).ToLowerInvariant()}...";
        editor.KeyDown += InlineCanvasEditor_KeyDown;
        editor.LostFocus += InlineCanvasEditor_LostFocus;

        _inlineCanvasEditor = editor;
        _inlineCanvasEditingModel = model;
        _inlineCanvasEditingProperty = propertyName;

        Canvas.SetLeft(editor, frame.X);
        Canvas.SetTop(editor, frame.Y);
        DesignSurfaceHost.Children.Add(editor);
        editor.Focus();
        editor.SelectAll();
    }

    private void InlineCanvasEditor_KeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not TextBox textBox || !ReferenceEquals(textBox, _inlineCanvasEditor))
            return;

        var isMultiline = textBox.AcceptsReturn;
        if (e.Key == Key.Escape)
        {
            CloseInlineCanvasEditor(commitChanges: false);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter && (!isMultiline || e.KeyModifiers.HasFlag(KeyModifiers.Control)))
        {
            CloseInlineCanvasEditor(commitChanges: true);
            e.Handled = true;
        }
    }

    private void InlineCanvasEditor_LostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is not TextBox textBox || !ReferenceEquals(textBox, _inlineCanvasEditor))
            return;

        CloseInlineCanvasEditor(commitChanges: true);
    }

    private void CloseInlineCanvasEditor(bool commitChanges)
    {
        if (_isClosingInlineCanvasEditor || _inlineCanvasEditor is null)
            return;

        _isClosingInlineCanvasEditor = true;
        try
        {
            var editor = _inlineCanvasEditor;
            var model = _inlineCanvasEditingModel;
            var propertyName = _inlineCanvasEditingProperty;
            var text = editor.Text ?? string.Empty;

            editor.KeyDown -= InlineCanvasEditor_KeyDown;
            editor.LostFocus -= InlineCanvasEditor_LostFocus;

            if (DesignSurfaceHost.Children.Contains(editor))
                DesignSurfaceHost.Children.Remove(editor);

            _inlineCanvasEditor = null;
            _inlineCanvasEditingModel = null;
            _inlineCanvasEditingProperty = null;

            if (commitChanges && model is not null && !string.IsNullOrWhiteSpace(propertyName))
            {
                ApplyInlineCanvasTextValue(model, propertyName, text);
                RefreshFromPropertyPanel();
                VM.StatusText = $"Изменено поле «{GetInlineCanvasPropertyTitle(model, propertyName)}» у {model.Name}.";
                VM.StatusText = propertyName == nameof(DesignControlModel.PlaceholderText)
                    ? $"Изменен placeholder у {model.Name}."
                    : $"Изменен текст у {model.Name}.";
            }
        }
        finally
        {
            _isClosingInlineCanvasEditor = false;
        }
    }

    private void ApplyInlineCanvasTextValue(DesignControlModel model, string propertyName, string value)
    {
        switch (propertyName)
        {
            case nameof(DesignControlModel.PlaceholderText):
                model.PlaceholderText = value;
                break;
            default:
                model.Text = value;
                break;
        }
    }

    private static string GetInlineCanvasEditableProperty(DesignControlModel model)
    {
        if (model.Type == DesignerControlTypes.TextBox && string.IsNullOrWhiteSpace(model.Text))
            return nameof(DesignControlModel.PlaceholderText);

        return nameof(DesignControlModel.Text);
    }

    private static string GetInlineCanvasText(DesignControlModel model, string propertyName)
    {
        return propertyName == nameof(DesignControlModel.PlaceholderText)
            ? model.PlaceholderText
            : model.Text;
    }

    private string GetInlineCanvasPropertyTitle(DesignControlModel model, string propertyName)
    {
        var fallback = propertyName == nameof(DesignControlModel.PlaceholderText)
            ? "placeholder"
            : "текст";

        return VM.GetPropertyDisplayTitle(model, propertyName, fallback);
    }

    private (double X, double Y, double Width, double Height) GetInlineCanvasEditorFrame(DesignControlModel model, string propertyName)
    {
        var absolute = VM.GetAbsolutePosition(model);
        var inset = 0d;
        var minHeight = Math.Max(32, model.FontSize + 18);

        switch (model.Type)
        {
            case DesignerControlTypes.TextBox:
            case DesignerControlTypes.Border:
                inset = Math.Max(0, model.Padding);
                break;
            case DesignerControlTypes.CheckBox:
                inset = 28;
                break;
        }

        var x = absolute.X + inset;
        var y = DesignPreviewChromeHeight + absolute.Y + (model.Type == DesignerControlTypes.Border ? inset : 0);
        var width = Math.Max(96, model.Width - (inset * 2));
        var height = model.Type is DesignerControlTypes.TextBlock or DesignerControlTypes.Border
            ? Math.Max(minHeight, model.Height - (propertyName == nameof(DesignControlModel.PlaceholderText) ? 0 : inset * 2))
            : Math.Max(minHeight, model.Height - (propertyName == nameof(DesignControlModel.PlaceholderText) ? 0 : inset));

        return (x, y, width, height);
    }

    private async Task PickImageForControlAsync(DesignControlModel model)
    {
        if (!ReferenceEquals(VM.SelectedControl, model))
            VM.SelectSingleControl(model);

        var selectedPath = await PickImagePathAsync();
        if (string.IsNullOrWhiteSpace(selectedPath))
            return;

        model.ImageSource = selectedPath;
        VM.StatusText = $"Изображение для {model.Name} обновлено.";
    }

    private async Task<string?> PickImagePathAsync()
    {
        try
        {
            VM.LogWorkspace(WorkspaceLogLevel.Info, MainWindowViewModel.OutputCategoryDiagnostics, "HOST_FILE_PICKER_REQUEST", "operation=PickImage");
            var files = await _hostServices.FilePicker.OpenFilesAsync(new DesignerOpenFilePickerOptions(
                "Выберите изображение",
                new[] { ImageFileType }));
            var path = files.FirstOrDefault()?.LocalPath;
            VM.LogWorkspace(WorkspaceLogLevel.Info, MainWindowViewModel.OutputCategoryDiagnostics, "HOST_FILE_PICKER_RESULT", $"operation=PickImage; selected={!string.IsNullOrWhiteSpace(path)}");
            return path;
        }
        catch (Exception ex)
        {
            VM.StatusText = $"Ошибка выбора изображения: {ex.Message}";
            return null;
        }
    }

    private async Task ImportProjectAssetAsync()
    {
        var path = await PickImagePathAsync();
        if (string.IsNullOrWhiteSpace(path))
            return;

        VM.RegisterProjectAsset(path);
        VM.ShowWorkspaceToast(WorkspaceToastLevel.Success, "Asset imported", System.IO.Path.GetFileName(path));
        await SaveAppSettingsNowAsync();
    }

    private void ProjectExplorerItem_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not Control { DataContext: ProjectExplorerItemModel item })
            return;

        if (item.CanOpen)
            VM.OpenProjectExplorerItemCommand.Execute(item);
        else if (item.IsFolder)
            item.IsExpanded = !item.IsExpanded;

        e.Handled = true;
    }

    private void ProjectExplorerTree_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || VM.SelectedProjectExplorerItem is null)
            return;

        VM.OpenProjectExplorerItemCommand.Execute(VM.SelectedProjectExplorerItem);
        e.Handled = true;
    }

    private void Control_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (VM.IsUserPreviewMode || _isPanningViewport)
        {
            VM.TraceDocumentDebug("DRAG_START_REJECTED", $"reason=previewOrPan; preview={VM.IsUserPreviewMode}; panning={_isPanningViewport}; activeDocument={VM.ActiveDocumentId}; canvas={VM.CanvasRenderedDocumentId}", toOutput: true, warning: true);
            return;
        }

        if (sender is not Border border || border.Tag is not DesignControlModel model)
        {
            VM.TraceDocumentDebug("DRAG_START_REJECTED", $"reason=invalidSender; sender={sender?.GetType().Name ?? "-"}; activeDocument={VM.ActiveDocumentId}; canvas={VM.CanvasRenderedDocumentId}", toOutput: true, warning: true);
            return;
        }

        if (_designerInteractionMode != DesignerInteractionMode.None || e.Handled) return;

        var pointerProperties = e.GetCurrentPoint(border).Properties;
        var wrapperKnown = _wrapperByControlId.ContainsKey(model.Id);
        VM.TraceDocumentDebug(
            "DRAG_START_ATTEMPT",
            $"control={model.Name}:{model.Id}; activeDocument={VM.ActiveDocumentId}; canvas={VM.CanvasRenderedDocumentId}; session={VM.DocumentSessionId}; " +
            $"selected={VM.SelectedControl?.Name ?? "-"}:{VM.SelectedControl?.Id ?? "-"}; wrapperKnown={wrapperKnown}; " +
            $"flags=drag:{_isDragging}, resizing:{_isResizing}, designResize:{_isResizingDesignSurface}, marquee:{_isMarqueeSelecting}, propertyEditor:{VM.IsPropertyEditorFocused}; " +
            $"buttons=left:{pointerProperties.IsLeftButtonPressed}, right:{pointerProperties.IsRightButtonPressed}; locked={model.IsLocked}",
            toOutput: true);
        DumpInteractionState($"BeforeDragStart:{model.Name}:{model.Id}");

        if (pointerProperties.IsRightButtonPressed)
        {
            if (_inlineCanvasEditor is not null)
                CloseInlineCanvasEditor(commitChanges: true);

            if (!VM.IsControlSelected(model))
                VM.SelectSingleControl(model);

            _pendingContextMenuControlId = model.Id;
            _contextMenuPointer = e.Pointer;
            e.Pointer.Capture(DesignerCanvas);
            e.Handled = true;
            return;
        }

        _pendingContextMenuControlId = string.Empty;

        if (_inlineCanvasEditor is not null && !ReferenceEquals(_inlineCanvasEditingModel, model))
            CloseInlineCanvasEditor(commitChanges: true);

        if (!pointerProperties.IsLeftButtonPressed)
        {
            VM.TraceDocumentDebug("DRAG_START_REJECTED", $"reason=not-left-button; control={model.Name}:{model.Id}; activeDocument={VM.ActiveDocumentId}; canvas={VM.CanvasRenderedDocumentId}", toOutput: true, warning: true);
            return;
        }

        if (model.IsLocked)
        {
            VM.TraceDocumentDebug("DRAG_START_REJECTED", $"reason=locked; control={model.Name}:{model.Id}; activeDocument={VM.ActiveDocumentId}; canvas={VM.CanvasRenderedDocumentId}", toOutput: true, warning: true);
            e.Handled = true;
            return;
        }

        if (e.ClickCount >= 2)
        {
            BeginInlineCanvasInteraction(model);
            e.Handled = true;
            return;
        }

        ClearGuideOverlay();
        ClearSelectionOverlay();

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            // Ctrl+клик не начинает drag сразу, а меняет состав мультивыделения.
            VM.ToggleControlSelection(model);
            RenderDesigner();
            e.Handled = true;
            return;
        }

        if (VM.UsesNativeLayout && !(VM.IsAbsoluteLayoutParent(model.ParentId) && VM.HasMultipleSelection && VM.IsControlSelected(model)))
        {
            BeginGridControlInteraction(model, e);
            e.Handled = true;
            return;
        }

        _isDragging = true;
        _dragGestureSessionId = VM.DocumentSessionId;

        if (VM.IsControlSelected(model) && VM.HasMultipleSelection)
            VM.SelectControls(VM.GetSelectedControls(), model);
        else
            VM.SelectSingleControl(model);

        _dragSelectionRoots.Clear();
        _dragSelectionRoots.AddRange(VM.GetEditableSelectedRootControls().Where(VM.CanDragAxamlControl));
        if (_dragSelectionRoots.Count == 0)
        {
            VM.TraceDocumentDebug(
                "DRAG_START_REJECTED",
                $"reason=no-editable-selected-roots; control={model.Name}:{model.Id}; selected={VM.SelectedControl?.Name ?? "-"}:{VM.SelectedControl?.Id ?? "-"}; activeDocument={VM.ActiveDocumentId}; canvas={VM.CanvasRenderedDocumentId}; session={VM.DocumentSessionId}",
                toOutput: true,
                warning: true);
            _isDragging = false;
            _dragGestureSessionId = string.Empty;
            _draggedBorder = null;
            _draggedModel = null;
            _dragSelectionRoots.Clear();
            _dragRootStartPositions.Clear();
            e.Handled = true;
            return;
        }

        _dragRootStartPositions.Clear();

        foreach (var root in _dragSelectionRoots)
            _dragRootStartPositions[root.Id] = new Point(root.X, root.Y);

        BuildSnapCandidateSnapshot(_dragSelectionRoots);
        _draggedBorder = border;
        _draggedModel = model;
        _dragStartPointerPosition = GetDesignCanvasPosition(e);
        VM.BeginInspectorInteraction($"CanvasDrag:{model.Name}:{model.Id}");
        VM.BeginUndoBatch();
        VM.BeginPropertyGridLiveGesture();

        CaptureDesignerInteraction(DesignerInteractionMode.MovingControl, e, border, model.Id);
        VM.TraceDocumentDebug(
            "DRAG_START_ACCEPTED",
            $"control={model.Name}:{model.Id}; roots={_dragSelectionRoots.Count}; activeDocument={VM.ActiveDocumentId}; canvas={VM.CanvasRenderedDocumentId}; session={_dragGestureSessionId}",
            toOutput: true);
        DumpInteractionState($"AfterDragStartAccepted:{model.Name}:{model.Id}");
        e.Handled = true;
    }

    private void Control_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (VM.IsUserPreviewMode || _isPanningViewport)
            return;

        if (!_isDragging || _draggedBorder is null || _draggedModel is null || _dragSelectionRoots.Count == 0)
            return;
        if (!DesignerPointerCanContinue(e)) return;
        if (!string.Equals(_dragGestureSessionId, VM.DocumentSessionId, StringComparison.Ordinal))
        {
            VM.TraceDocumentDebug("Drag rejected", $"reason=sessionMismatch; dragSession={_dragGestureSessionId}; currentSession={VM.DocumentSessionId}", toOutput: true, warning: true);
            _isDragging = false;
            _dragGestureSessionId = string.Empty;
            _draggedBorder = null;
            _draggedModel = null;
            _dragSelectionRoots.Clear();
            _dragRootStartPositions.Clear();
            ClearGuideOverlay();
            VM.EndInspectorInteraction("CanvasDrag:sessionMismatch");
            return;
        }

        // Во время drag двигаем не все выделенные элементы подряд,
        // а только корневые, чтобы дочерние не смещались дважды через родителя.
        var position = GetDesignCanvasPosition(e);
        var dx = position.X - _dragStartPointerPosition.X;
        var dy = position.Y - _dragStartPointerPosition.Y;
        var keyModifiers = e.KeyModifiers;

        if(VM.IsAxamlRoundTripDocument)
        {
            // Structural drag is a visual preview. Escape/capture loss must not
            // leave literal Canvas edits in the document before the drop commits.
            foreach(var root in _dragSelectionRoots)
                if(_wrapperByControlId.TryGetValue(root.Id,out var shell)&&VM.AxamlLayoutBounds.TryGetValue(root.Id,out var frame))
                {Canvas.SetLeft(shell,frame.X+dx);Canvas.SetTop(shell,frame.Y+dy);}
            ClearGuideOverlay();
            if (_dragSelectionRoots.Count == 1)
            {
                var target = FindSourceMoveTarget(position, _dragSelectionRoots[0]);
                if (SourceDropRestriction(target, position) is { } reason) VM.StatusText = reason;
                else RenderLayoutDropHint(target, position);
            }
            e.Handled = true;
            return;
        }

        foreach (var root in _dragSelectionRoots)
        {
            if (!_dragRootStartPositions.TryGetValue(root.Id, out var start))
                continue;

            if (!VM.IsAbsoluteLayoutParent(root.ParentId))
                continue;

            root.X = ApplyGridSnap(start.X + dx, keyModifiers);
            root.Y = ApplyGridSnap(start.Y + dy, keyModifiers);
            VM.ClampControlToSurface(root);

            if (_wrapperByControlId.TryGetValue(root.Id, out var wrapper))
            {
                Canvas.SetLeft(wrapper, root.X);
                Canvas.SetTop(wrapper, root.Y);
            }
        }

        if (_dragSelectionRoots.Count == 1)
        {
            var active = _dragSelectionRoots[0];
            if (!VM.IsAbsoluteLayoutParent(active.ParentId))
            {
                ClearGuideOverlay();
                RenderLayoutDropHint(VM.GetControl(active.ParentId), position);
            }
            else if (ShouldUseControlSnap(keyModifiers))
                UpdateDragGuides(active);
            else
                ClearGuideOverlay();

            if (_wrapperByControlId.TryGetValue(active.Id, out var wrapper))
            {
                Canvas.SetLeft(wrapper, active.X);
                Canvas.SetTop(wrapper, active.Y);
            }
        }
        else
        {
            ClearGuideOverlay();
            RenderSelectionBounds(_dragSelectionRoots);
        }

        e.Handled = true;
    }

    private void Control_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (VM.IsUserPreviewMode || _isPanningViewport)
            return;

        if (sender is Border releasedBorder
            && releasedBorder.Tag is DesignControlModel releasedModel
            && string.Equals(_pendingContextMenuControlId, releasedModel.Id, StringComparison.OrdinalIgnoreCase))
        {
            _pendingContextMenuControlId = string.Empty;
            e.Pointer.Capture(null);
            ClearGuideOverlay();
            _isDragging = false;
            _dragGestureSessionId = string.Empty;
            _draggedBorder = null;
            _draggedModel = null;
            _dragSelectionRoots.Clear();
            _dragRootStartPositions.Clear();
            ClearSnapCandidateSnapshot();
            VM.EndPropertyGridLiveGesture();

            var contextDocumentId = VM.ActiveDocumentId;
            var contextSessionId = VM.DocumentSessionId;
            Dispatcher.UIThread.Post(() => OpenControlContextMenuRequest(releasedModel.Id, contextDocumentId, contextSessionId), DispatcherPriority.Input);

            e.Handled = true;
            return;
        }

        if (!_isDragging || !ReferenceEquals(sender, _draggedBorder) || !ReferenceEquals(e.Pointer, _designerPointer)) return;
        if (e.GetCurrentPoint(DesignerCanvas).Properties.IsLeftButtonPressed) return;
        _pendingContextMenuControlId = string.Empty;
        FinishDesignerInteraction("released", e);

        if (!string.Equals(_dragGestureSessionId, VM.DocumentSessionId, StringComparison.Ordinal))
        {
            VM.TraceDocumentDebug("Drag release rejected", $"reason=sessionMismatch; dragSession={_dragGestureSessionId}; currentSession={VM.DocumentSessionId}", toOutput: true, warning: true);
            _isDragging = false;
            _dragGestureSessionId = string.Empty;
            _draggedBorder = null;
            _draggedModel = null;
            _dragSelectionRoots.Clear();
            _dragRootStartPositions.Clear();
            ClearSnapCandidateSnapshot();
            ClearGuideOverlay();
            VM.EndInspectorInteraction("CanvasDrag:releaseSessionMismatch");
            e.Handled = true;
            return;
        }

        if (_dragSelectionRoots.Count == 1)
        {
            var draggedRoot = _dragSelectionRoots[0];
            var releasePosition = GetDesignCanvasPosition(e);
            var absolutePosition = VM.IsAbsoluteLayoutParent(draggedRoot.ParentId)
                ? VM.GetAbsolutePosition(draggedRoot)
                : (X: releasePosition.X - draggedRoot.Width / 2, Y: releasePosition.Y - draggedRoot.Height / 2);
            if (VM.IsAxamlRoundTripDocument)
            {
                var sourceTarget = FindSourceMoveTarget(releasePosition, draggedRoot);
                if (SourceDropRestriction(sourceTarget, releasePosition) is { } reason)
                    VM.StatusText = reason;
                else
                {
                    var targetMode = VM.GetLayoutModeForParent(sourceTarget?.Id);
                    var origin = VM.GetAbsolutePosition(draggedRoot);
                    var delta = releasePosition - _dragStartPointerPosition;
                    var destination = DesignerLayoutModes.IsAbsolute(targetMode)
                        ? new Point(origin.X + delta.X, origin.Y + delta.Y) : releasePosition;
                    VM.ReparentControl(draggedRoot, sourceTarget?.Id, destination.X, destination.Y);
                }
            }
            else
            {
                var targetContainer = VM.FindDeepestContainerAt(releasePosition.X, releasePosition.Y);
                if (targetContainer?.Id == draggedRoot.Id)
                    targetContainer = VM.GetControl(targetContainer.ParentId);

                VM.ReparentControl(draggedRoot, targetContainer?.Id, absolutePosition.X, absolutePosition.Y);
            }
        }

        var committedRootCount = _dragSelectionRoots.Count;
        _isDragging = false;
        _dragGestureSessionId = string.Empty;
        ClearGuideOverlay();
        _draggedBorder = null;
        _draggedModel = null;
        _dragSelectionRoots.Clear();
        _dragRootStartPositions.Clear();
        ClearSnapCandidateSnapshot();
        VM.EndPropertyGridLiveGesture();
        VM.EndInspectorInteraction("CanvasDrag:released");
        VM.CommitUndoBatch();
        VM.TraceDocumentDebug("Drag committed", $"roots={committedRootCount}; session={VM.DocumentSessionId}", toOutput: false);
        RenderDesigner();
        e.Handled = true;
    }

    private void ResizeHandle_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (VM.IsUserPreviewMode || _isPanningViewport)
            return;

        if (sender is not Border border || border.Tag is not DesignControlModel model)
            return;

        if (e.Handled || _designerInteractionMode != DesignerInteractionMode.None || !e.GetCurrentPoint(border).Properties.IsLeftButtonPressed) return;

        if (model.IsLocked || !VM.CanResizeAxamlControl(model))
            return;

        // При старте ресайза запоминаем исходный размер, а дальше считаем дельту мыши.
        _isResizing = true;
        ClearSelectionOverlay();
        _resizeGestureSessionId = VM.DocumentSessionId;
        _resizingModel = model;
        _resizeStart = GetDesignCanvasPosition(e);
        _startWidth = model.Width;
        _startHeight = model.Height;
        if (VM.UsesNativeLayout)
        {
            var measured = GetAbsoluteBounds(model);
            _startWidth = measured.Width; _startHeight = measured.Height;
        }
        if (VM.IsAxamlRoundTripDocument && VM.AxamlLayoutBounds.TryGetValue(model.Id, out var bounds))
        {
            _startWidth = bounds.Width;
            _startHeight = bounds.Height;
        }
        BuildSnapCandidateSnapshot(new[] { model });
        VM.BeginInspectorInteraction($"CanvasResize:{model.Name}:{model.Id}");
        VM.BeginUndoBatch();
        VM.BeginPropertyGridLiveGesture();

        CaptureDesignerInteraction(DesignerInteractionMode.ResizingControl, e, border, model.Id);
        e.Handled = true;
    }

    private void ResizeHandle_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (VM.IsUserPreviewMode || _isPanningViewport)
            return;

        if (!_isResizing || _resizingModel is null)
            return;
        if (!DesignerPointerCanContinue(e)) return;
        if (!string.Equals(_resizeGestureSessionId, VM.DocumentSessionId, StringComparison.Ordinal))
        {
            _isResizing = false;
            _resizeGestureSessionId = string.Empty;
            _resizingModel = null;
            ClearSnapCandidateSnapshot();
            ClearGuideOverlay();
            VM.EndInspectorInteraction("CanvasResize:sessionMismatch");
            return;
        }

        // Ограничиваем размер пределами текущего контейнера,
        // чтобы элемент нельзя было "растянуть" за границы формы или родителя.
        var position = GetDesignCanvasPosition(e);
        var dx = position.X - _resizeStart.X;
        var dy = position.Y - _resizeStart.Y;

        var parent = VM.GetControl(_resizingModel.ParentId);
        var containerWidth = parent?.Width ?? VM.PreviewFormWidth;
        var containerHeight = parent?.Height ?? VM.PreviewFormHeight;
        if (VM.IsAxamlRoundTripDocument && parent is not null && VM.AxamlLayoutBounds.TryGetValue(parent.Id, out var parentBounds))
        {
            containerWidth = parentBounds.Width;
            containerHeight = parentBounds.Height;
        }
        var maxWidth = Math.Max(_resizingModel.MinimumDesignerWidth, containerWidth - _resizingModel.X);
        var maxHeight = Math.Max(_resizingModel.MinimumDesignerHeight, containerHeight - _resizingModel.Y);

        var keyModifiers = e.KeyModifiers;
        if (VM.UsesNativeLayout) _resizingModel.WidthMode = _resizingModel.HeightMode = "Fixed";
        _resizingModel.Width = Math.Clamp(ApplyGridSnap(_startWidth + dx, keyModifiers), 40, maxWidth);
        _resizingModel.Height = Math.Clamp(ApplyGridSnap(_startHeight + dy, keyModifiers), 24, maxHeight);

        if (ShouldUseControlSnap(keyModifiers))
            UpdateResizeGuides(_resizingModel);
        else
        {
            ClearGuideOverlay();
            if (VM.IsDistanceHintsEnabled)
                RenderResizeSizeHint(_resizingModel);
        }
    }

    private void ResizeHandle_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (VM.IsUserPreviewMode || _isPanningViewport)
            return;

        if (!_isResizing || !ReferenceEquals(e.Pointer, _designerPointer)) return;
        if (e.GetCurrentPoint(DesignerCanvas).Properties.IsLeftButtonPressed) return;
        FinishDesignerInteraction("released", e);
        if (!string.Equals(_resizeGestureSessionId, VM.DocumentSessionId, StringComparison.Ordinal))
        {
            _isResizing = false;
            _resizeGestureSessionId = string.Empty;
            _resizingModel = null;
            e.Pointer.Capture(null);
            ClearSnapCandidateSnapshot();
            ClearGuideOverlay();
            VM.EndInspectorInteraction("CanvasResize:releaseSessionMismatch");
            e.Handled = true;
            return;
        }

        if (_resizingModel is not null)
        {
            var parent = VM.GetControl(_resizingModel.ParentId);
            var containerWidth = parent?.Width ?? VM.PreviewFormWidth;
            var containerHeight = parent?.Height ?? VM.PreviewFormHeight;
            _resizingModel.Width = Math.Clamp(ApplyGridSnap(_resizingModel.Width, e.KeyModifiers), _resizingModel.MinimumDesignerWidth, Math.Max(_resizingModel.MinimumDesignerWidth, containerWidth - _resizingModel.X));
            _resizingModel.Height = Math.Clamp(ApplyGridSnap(_resizingModel.Height, e.KeyModifiers), _resizingModel.MinimumDesignerHeight, Math.Max(_resizingModel.MinimumDesignerHeight, containerHeight - _resizingModel.Y));
        }

        _isResizing = false;
        _resizeGestureSessionId = string.Empty;
        _resizingModel = null;
        ClearSnapCandidateSnapshot();
        e.Pointer.Capture(null);
        ClearGuideOverlay();
        VM.EndPropertyGridLiveGesture();
        VM.EndInspectorInteraction("CanvasResize:released");
        VM.CommitUndoBatch();
        RenderDesigner();
    }

    private void DesignResizeHandle_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (VM.IsUserPreviewMode || _isPanningViewport)
            return;

        if (e.Handled || _designerInteractionMode != DesignerInteractionMode.None || !e.GetCurrentPoint(DesignResizeHandle).Properties.IsLeftButtonPressed) return;
        _isResizingDesignSurface = true;
        _resizeGestureSessionId = VM.DocumentSessionId;
        _designResizeStart = GetDesignHostPosition(e);
        _designStartWidth = VM.DesignWidth;
        _designStartHeight = VM.DesignHeight;
        VM.BeginUndoBatch();

        CaptureDesignerInteraction(DesignerInteractionMode.ResizingSurface, e, DesignResizeHandle);

        e.Handled = true;
    }

    private void DesignResizeHandle_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (VM.IsUserPreviewMode || _isPanningViewport)
            return;

        if (!_isResizingDesignSurface)
            return;
        if (!DesignerPointerCanContinue(e)) return;
        if (!string.Equals(_resizeGestureSessionId, VM.DocumentSessionId, StringComparison.Ordinal))
        {
            _isResizingDesignSurface = false;
            _resizeGestureSessionId = string.Empty;
            return;
        }

        var current = GetDesignHostPosition(e);
        var dx = current.X - _designResizeStart.X;
        var dy = current.Y - _designResizeStart.Y;

        VM.DesignWidth = Math.Max(300, _designStartWidth + dx);
        VM.DesignHeight = Math.Max(200, _designStartHeight + dy);
    }

    private void DesignResizeHandle_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (VM.IsUserPreviewMode || _isPanningViewport)
            return;

        if (!_isResizingDesignSurface || !ReferenceEquals(e.Pointer, _designerPointer)) return;
        if (e.GetCurrentPoint(DesignerCanvas).Properties.IsLeftButtonPressed) return;
        FinishDesignerInteraction("released", e);
        if (!string.Equals(_resizeGestureSessionId, VM.DocumentSessionId, StringComparison.Ordinal))
        {
            _isResizingDesignSurface = false;
            _resizeGestureSessionId = string.Empty;
            e.Pointer.Capture(null);
            e.Handled = true;
            return;
        }

        VM.DesignWidth = Math.Max(300, VM.Snap(VM.DesignWidth));
        VM.DesignHeight = Math.Max(200, VM.Snap(VM.DesignHeight));

        _isResizingDesignSurface = false;
        _resizeGestureSessionId = string.Empty;
        e.Pointer.Capture(null);
        VM.CommitUndoBatch();
        RenderDesigner();
    }

    private void LeftDockSplitter_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        BeginDockPanelResize(sender, e, DockPanelResizeKind.Left);
    }

    private void LeftDockSplitter_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isResizingLeftDockPanel)
            return;

        var current = e.GetPosition(this);
        VM.LeftDockPanelWidth = Math.Clamp(_dockPanelResizeStartSize + current.X - _dockPanelResizeStart.X, 220, 420);
        e.Handled = true;
    }

    private void RightDockSplitter_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        BeginDockPanelResize(sender, e, DockPanelResizeKind.Right);
    }

    private void RightDockSplitter_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isResizingRightDockPanel)
            return;

        var current = e.GetPosition(this);
        VM.RightDockPanelWidth = Math.Clamp(_dockPanelResizeStartSize + _dockPanelResizeStart.X - current.X, 260, 560);
        e.Handled = true;
    }

    private void BeginDockPanelResize(object? sender, PointerPressedEventArgs e, DockPanelResizeKind kind)
    {
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed)
            return;

        _isResizingLeftDockPanel = kind == DockPanelResizeKind.Left;
        _isResizingRightDockPanel = kind == DockPanelResizeKind.Right;
        _dockPanelResizeStart = e.GetPosition(this);
        _dockPanelResizeStartSize = kind == DockPanelResizeKind.Left
            ? VM.LeftDockPanelWidth
            : VM.RightDockPanelWidth;

        if (sender is InputElement element)
            e.Pointer.Capture(element);

        e.Handled = true;
    }

    private void DockSplitter_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isResizingLeftDockPanel && !_isResizingRightDockPanel)
            return;

        _isResizingLeftDockPanel = false;
        _isResizingRightDockPanel = false;
        e.Pointer.Capture(null);
        ScheduleSettingsSave();
        e.Handled = true;
    }

    private void DockSplitter_PointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _isResizingLeftDockPanel = false;
        _isResizingRightDockPanel = false;
        ScheduleSettingsSave();
    }

    private void DiagnosticsPaneResizeHandle_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!VM.IsDiagnosticsPaneExpanded)
            return;

        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed)
            return;

        _isResizingDiagnosticsPane = true;
        _diagnosticsPaneResizeStart = e.GetPosition(this);
        _diagnosticsPaneResizeStartHeight = VM.DiagnosticsPaneHeight;

        if (sender is InputElement element)
            e.Pointer.Capture(element);

        e.Handled = true;
    }

    private void DiagnosticsPaneResizeHandle_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isResizingDiagnosticsPane)
            return;

        var current = e.GetPosition(this);
        var delta = _diagnosticsPaneResizeStart.Y - current.Y;
        var maxHeight = Math.Max(140, Bounds.Height - 180);
        VM.BottomDockPanelHeight = Math.Clamp(_diagnosticsPaneResizeStartHeight + delta, 140, maxHeight);
        e.Handled = true;
    }

    private void DiagnosticsPaneResizeHandle_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isResizingDiagnosticsPane)
            return;

        _isResizingDiagnosticsPane = false;
        e.Pointer.Capture(null);
        ScheduleSettingsSave();
        e.Handled = true;
    }

    private void DiagnosticsPaneResizeHandle_PointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _isResizingDiagnosticsPane = false;
        ScheduleSettingsSave();
    }

    private enum DockPanelResizeKind
    {
        Left,
        Right
    }

    private void RefreshFromPropertyPanel()
    {
        if (_isApplyingTextChanges || VM.SelectedControl is null)
            return;

        VM.ClampControlToSurface(VM.SelectedControl);
    }

    private void MiniMapCanvas_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel || !MiniMapHost.IsVisible)
            return;

        var point = e.GetCurrentPoint(MiniMapCanvas);
        if (!point.Properties.IsLeftButtonPressed)
            return;

        var position = e.GetPosition(MiniMapCanvas);
        if (_miniMapViewportBounds.Contains(position))
        {
            _isMiniMapDraggingViewport = true;
            _miniMapDragOffset = position - _miniMapViewportBounds.Position;
            e.Pointer.Capture(MiniMapCanvas);
        }
        else
        {
            NavigateViewportToMiniMapPoint(position);
        }

        e.Handled = true;
    }

    private void MiniMapCanvas_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isMiniMapDraggingViewport)
            return;

        var position = e.GetPosition(MiniMapCanvas);
        MoveViewportToMiniMapTopLeft(new Point(
            position.X - _miniMapDragOffset.X,
            position.Y - _miniMapDragOffset.Y));
        e.Handled = true;
    }

    private void MiniMapCanvas_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isMiniMapDraggingViewport)
            return;

        _isMiniMapDraggingViewport = false;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    private void ZoomOutButton_Click(object? sender, RoutedEventArgs e)
    {
        SetSurfaceZoom(GetAdjacentSurfaceZoom(zoomIn: false));
    }

    private void ResetZoomButton_Click(object? sender, RoutedEventArgs e)
    {
        SetSurfaceZoom(1.0);
    }

    private void ZoomInButton_Click(object? sender, RoutedEventArgs e)
    {
        SetSurfaceZoom(GetAdjacentSurfaceZoom(zoomIn: true));
    }

    private void ZoomPresetComboBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingZoomPresetSelection || sender is not ComboBox comboBox)
            return;

        var value = ParseZoomPercent(comboBox.SelectedItem);
        if (value.HasValue)
            SetSurfaceZoom(value.Value);
    }

    private IReadOnlyList<DesignControlModel> GetSelectionTargets(string propertyName, bool rootsOnly = false)
    {
        var targets = rootsOnly ? VM.GetSelectedRootControls() : VM.GetSelectedControls();
        return targets
            .Where(control => VM.SupportsProperty(control, propertyName))
            .ToList();
    }

    private async void LaunchPreviewButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        await LaunchPreviewAsync();
    }

    private void OpenHelpButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        OpenHelpWindow();
    }

    private void OpenSettingsButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        OpenSettingsWindow();
    }

    private void OpenSqlSettingsButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        OpenSettingsWindow("sql");
    }

    private void OpenSettingsWindow(string initialSectionId = "general")
    {
        if (_settingsWindow is { IsVisible: true })
        {
            if (_settingsWindow.DataContext is SettingsWindowViewModel settingsViewModel)
                settingsViewModel.SelectSection(initialSectionId);

            _settingsWindow.Activate();
            VM.TraceDocumentDebug(
                "SETTINGS_WINDOW_OPENED",
                $"reuse=true; section={initialSectionId}; action=activate-existing",
                toOutput: false);
            return;
        }

        var settingsWindow = new SettingsWindow(VM, SaveAppSettingsNowAsync, _appSettingsService.SettingsFilePath, initialSectionId);
        settingsWindow.Closed += SettingsWindow_Closed;
        _settingsWindow = settingsWindow;
        settingsWindow.Show(this);
        settingsWindow.Activate();
        VM.TraceDocumentDebug(
            "SETTINGS_WINDOW_OPENED",
            $"reuse=false; section={initialSectionId}; action=create-window",
            toOutput: false);
    }

    private void OpenHelpWindow()
    {
        if (_helpWindow is { IsVisible: true })
        {
            _helpWindow.Activate();
            VM.TraceDocumentDebug("HELP_WINDOW_OPENED", "reuse=true; action=activate-existing", toOutput: false);
            return;
        }

        var helpWindow = new HelpWindow();
        helpWindow.Closed += HelpWindow_Closed;
        _helpWindow = helpWindow;
        helpWindow.Show(this);
        helpWindow.Activate();
        VM.TraceDocumentDebug("HELP_WINDOW_OPENED", "reuse=false; action=create-window; version=Alpha 3.0", toOutput: false);

        if (DataContext is MainWindowViewModel viewModel)
            viewModel.StatusText = "Открыта подробная справка по конструктору форм.";
    }

    private void SettingsWindow_Closed(object? sender, EventArgs e)
    {
        if (sender is SettingsWindow settingsWindow)
            settingsWindow.Closed -= SettingsWindow_Closed;

        if (ReferenceEquals(_settingsWindow, sender))
            _settingsWindow = null;
    }

    private async Task LaunchPreviewAsync()
    {
        if (VM.IsBusy)
            return;

        try
        {
            VM.BeginBusy("Подготавливаем предпросмотр", "Собираем окно запуска и визуальные элементы формы.");
            await Task.Delay(160);

            if (_launchPreviewWindow is not null)
            {
                _launchPreviewWindow.Close();
                _launchPreviewWindow = null;
            }

            Debug.WriteLine($"AXAML_PREVIEW_REQUESTED document={VM.ActiveDocumentName}:{VM.ActiveDocumentId}; setting={VM.UseExportedAxamlPreview}");
            PreviewWindow previewWindow;
            var mode = VM.ResolvePreviewMode();
            if (mode.PreviewMode == "AXAML")
            {
                try
                {
                    var exportedPreview = VM.GenerateExportedAxamlPreviewSnapshot();
                    previewWindow = new PreviewWindow(exportedPreview, VM.Registry, VM.ShowPreviewRuntimeBadge);
                }
                catch (Exception ex)
                {
                    previewWindow = new PreviewWindow(new ExportedAxamlPreviewModel
                    {
                        ProjectId = mode.ProjectId, ActiveFormId = mode.FormId, SourceKind = mode.SourceKind,
                        Document = VM.CreatePreviewDocumentSnapshot(), ProjectForms = VM.CreatePreviewProjectFormsSnapshot(),
                        GenerationFailure = "Не удалось сформировать AXAML Preview (" + ex.GetType().Name + ").",
                        FallbackToLegacyPreviewOnError = VM.FallbackToLegacyPreviewOnAxamlError,
                        ShowGeneratedAxamlOnError = VM.ShowGeneratedAxamlOnPreviewError
                    }, VM.Registry, VM.ShowPreviewRuntimeBadge);
                }
            }
            else
            {
                var snapshot = VM.CreatePreviewDocumentSnapshot();
                var projectForms = VM.CreatePreviewProjectFormsSnapshot();
                previewWindow = new PreviewWindow(snapshot, VM.Registry, projectForms, VM.ActiveFormDocument?.Id ?? string.Empty, VM.ShowPreviewRuntimeBadge);
            }

            previewWindow.DataGridDiagnosticEmitted += (_, diagnostic) => VM.LogWorkspace(
                diagnostic.Event.EndsWith("FAILED", StringComparison.Ordinal) ? WorkspaceLogLevel.Error : WorkspaceLogLevel.Info,
                "DataGrid Preview", diagnostic.Event, System.Text.Json.JsonSerializer.Serialize(diagnostic));
            if (VM.ActiveAxamlSourceDocument is { } importedSource) previewWindow.SetImportedSourceContext(importedSource);
            foreach (var diagnostic in previewWindow.LifecycleDiagnostics) LogPreviewLifecycleDiagnostic(previewWindow, diagnostic);
            previewWindow.LifecycleDiagnosticEmitted += LogPreviewLifecycleDiagnostic;
            previewWindow.BuildDiagnosticEmitted += LogPreviewBuildDiagnostic;
            previewWindow.ModeDiagnosticEmitted += LogPreviewModeDiagnostic;
            previewWindow.Closed += LaunchPreviewWindow_Closed;
            _launchPreviewWindow = previewWindow;
            previewWindow.Show();
            VM.EndBusy("Открыт предпросмотр запуска.");
        }
        catch (Exception ex)
        {
            VM.EndBusy();
            VM.StatusText = $"Ошибка открытия предпросмотра: {ex.Message}";
        }
    }

    private async Task EnsureInteractivePreviewDataAsync()
    {
        var previewSources = GetActiveBindingSources()
            .Where(PreviewRowsLoader.CanLoad)
            .DistinctBy(DataSourceIdentity.BuildKey)
            .ToList();

        foreach (var source in previewSources)
            await LoadPreviewRowsForSourceAsync(source, force: false);
    }

    private async Task LoadPreviewRowsForSourceAsync(BindingSourceModel source, bool force)
    {
        var sourceKey = DataSourceIdentity.BuildKey(source);
        var signature = PreviewRowsLoader.BuildSignature(source);
        if (_sqlPreviewRowsLoading.Contains(sourceKey))
            return;

        if (!force
            && _previewRowsBySourceKey.TryGetValue(sourceKey, out var cached)
            && string.Equals(cached.Signature, signature, StringComparison.Ordinal))
        {
            Debug.WriteLine($"DATAGRID_PREVIEW_CACHE_HIT sourceKey={sourceKey}; rows={cached.Rows.Count}");
            VM.TraceDocumentDebug(
                "PREVIEW_DATA_CACHE_HIT",
                $"key={sourceKey}; mode={source.PreviewRowsDataKind}; rows={cached.Rows.Count}",
                toOutput: false);
            return;
        }

        _sqlPreviewRowsLoading.Add(sourceKey);
        try
        {
            var result = await PreviewRowsLoader.LoadRowsAsync(source);
            _previewRowsBySourceKey[sourceKey] = (signature, result.Rows);
            InvalidateNativePreviewContent();
            var rowsAppliedEvent = result.IsRealData
                ? "DATAGRID_PREVIEW_REAL_ROWS_APPLIED"
                : result.DataKind is "SampleRows" or "DemoData"
                    ? "DATAGRID_PREVIEW_SAMPLE_ROWS_USED"
                    : "DATAGRID_PREVIEW_EMPTY_ROWS_APPLIED";
            VM.TraceDocumentDebug(
                rowsAppliedEvent,
                $"sourceKey={sourceKey}; grid={VM.SelectedControl?.Name ?? "-"}; rows={result.Rows.Count}; dataKind={result.DataKind}; reason={result.Reason}",
                toOutput: false);
            VM.TraceDocumentDebug(
                "DATAGRID_PREVIEW_ROWS_LOADED",
                $"sourceKey={sourceKey}; display={DataSourceIdentity.BuildDisplayName(source)}; rows={result.Rows.Count}; dataKind={result.DataKind}",
                toOutput: false);
            if (!result.IsRealData
                && DataSourceIdentity.IsDatabase(source.SourceKind)
                && SqlPreviewDataLoader.CanLoad(source)
                && source.UseRealPreviewRowsIfAvailable)
            {
                VM.TraceDocumentDebug(
                    "PREVIEW_DATAGRID_UNEXPECTED_DEMO_FALLBACK",
                    $"grid={VM.SelectedControl?.Name ?? "-"}; sourceKind={source.SourceKind}; sourceConfigured=true; reason={result.Reason}",
                    toOutput: true,
                    warning: true);
            }
        }
        catch (Exception ex)
        {
            _previewRowsBySourceKey.Remove(sourceKey);
            InvalidateNativePreviewContent();
            source.PreviewRowsDataKind = "SchemaOnly";
            source.PreviewRowsStatus = $"Реальные данные не загружены. Причина: {ex.Message}";
            Debug.WriteLine($"DATAGRID_PREVIEW_CACHE_INVALIDATED sourceKey={sourceKey}; reason=load-failed");
            VM.TraceDocumentDebug(
                "PREVIEW_DATA_CACHE_INVALIDATED",
                $"key={sourceKey}; reason=load-failed",
                toOutput: false,
                warning: true);
            VM.TraceDocumentDebug(
                DataSourceIdentity.IsDatabase(source.SourceKind) ? "PREVIEW_SQL_ROWS_LOAD_FAILED" : "DLL_TABLE_REAL_ROWS_LOAD_FAILED",
                $"sourceKey={sourceKey}; reason={ex.Message}",
                toOutput: true,
                warning: true);
        }
        finally
        {
            _sqlPreviewRowsLoading.Remove(sourceKey);
            VM.UpdatePreviewRowsCount(_previewRowsBySourceKey.Values.Sum(item => item.Rows.Count));
        }
    }

    private async void RefreshBindingPreviewRowsButton_Click(object? sender, RoutedEventArgs e)
    {
        var source = VM.SelectedBindingSourceForControl ?? VM.SelectedBindingSource;
        if (source is null)
            return;

        await LoadPreviewRowsForSourceAsync(source, force: true);
        RenderDesigner();
    }

    private IReadOnlyList<Dictionary<string, string>> GetCachedInteractivePreviewRows(string? bindingSourceId)
    {
        var source = GetActiveBindingSource(bindingSourceId);
        if (source is null)
            return Array.Empty<Dictionary<string, string>>();

        var sourceKey = DataSourceIdentity.BuildKey(source);
        if (_previewRowsBySourceKey.TryGetValue(sourceKey, out var cached))
        {
            var signature = PreviewRowsLoader.BuildSignature(source);
            if (string.Equals(cached.Signature, signature, StringComparison.Ordinal))
                return cached.Rows;

            _previewRowsBySourceKey.Remove(sourceKey);
            VM.TraceDocumentDebug(
                "PREVIEW_DATA_CACHE_INVALIDATED",
                $"key={sourceKey}; reason=source-signature-changed",
                toOutput: false);
        }

        SchedulePreviewRowsLoad(source);
        return Array.Empty<Dictionary<string, string>>();
    }

    private System.Collections.IEnumerable? ResolvePreviewBindingItems(string bindingSourceId)
    {
        var source = GetActiveBindingSource(bindingSourceId);
        if (source is null)
            return null;

        var sourceKey = DataSourceIdentity.BuildKey(source);
        if (_previewRowsBySourceKey.TryGetValue(sourceKey, out var cached) && cached.Rows.Count > 0)
            return BindingPreviewItemsBuilder.ConvertRows(cached.Rows);

        SchedulePreviewRowsLoad(source);
        if (ShouldSuppressSyntheticRowsForPreview(source))
            return Array.Empty<Dictionary<string, object?>>();

        return BindingPreviewItemsBuilder.BuildSampleItems(source);
    }

    private void SchedulePreviewRowsLoad(BindingSourceModel source)
    {
        if (!PreviewRowsLoader.CanLoad(source))
            return;

        var sourceKey = DataSourceIdentity.BuildKey(source);
        if (_sqlPreviewRowsLoading.Contains(sourceKey))
            return;

        Dispatcher.UIThread.Post(async () =>
        {
            await LoadPreviewRowsForSourceAsync(source, force: false);
            RenderDesigner();
        }, DispatcherPriority.Background);
    }

    private static bool ShouldSuppressSyntheticRowsForPreview(BindingSourceModel? source)
    {
        return PreviewRowsLoader.ShouldSuppressSyntheticRows(source);
    }

    private void TraceDataGridPreviewDataMode(
        DesignControlModel control,
        BindingSourceModel? source,
        int rowCount,
        bool usesLoadedRows,
        bool suppressed)
    {
        if (source is null)
            return;

        var mode = usesLoadedRows
            ? string.Equals(source.PreviewRowsDataKind, "RealData", StringComparison.OrdinalIgnoreCase)
                ? DataSourceIdentity.IsDatabase(source.SourceKind)
                    ? PreviewRowsLoader.DataModeRealSqlData
                    : PreviewRowsLoader.DataModeRealDllData
                : PreviewRowsLoader.DataModeDemoData
            : PreviewRowsLoader.ResolveDataMode(source);

        if (!usesLoadedRows && string.Equals(mode, PreviewRowsLoader.DataModeDemoData, StringComparison.Ordinal))
        {
            source.PreviewRowsDataKind = PreviewRowsLoader.DataModeDemoData;
            source.PreviewRowsStatus = "Demo data: real source is not configured or preview fallback is enabled.";
        }
        else if (suppressed)
        {
            source.PreviewRowsDataKind = mode;
            source.PreviewRowsStatus = string.Equals(mode, PreviewRowsLoader.DataModeRealSqlData, StringComparison.Ordinal)
                ? "Preview data: loading real SQL rows. Demo rows are suppressed for this source."
                : "Preview rows are empty because source is schema-only or demo rows are disabled.";
        }

        VM.TraceDocumentDebug(
            "DATAGRID_PREVIEW_DATA_MODE",
            $"grid={control.Name}; mode={mode}; rows={rowCount}; sourceConfigured={PreviewRowsLoader.CanLoad(source)}; explicitDemo={DataGridRuntimeDataModeResolver.IsExplicitDemoEnabled(source)}",
            toOutput: false);
        VM.TraceDocumentDebug(
            "PREVIEW_DATAGRID_DATA_MODE",
            $"grid={control.Name}; form={VM.ActiveDocumentName}; mode={mode}; sourceKind={source.SourceKind}; sourceKey={DataSourceIdentity.BuildKey(source)}; hasConnectionString={!string.IsNullOrWhiteSpace(source.SourceConnectionString)}; hasQuery={!string.IsNullOrWhiteSpace(source.SourceQuery) || !string.IsNullOrWhiteSpace(source.SourceTableName)}; rows={rowCount}",
            toOutput: false);
        if (!usesLoadedRows
            && !suppressed
            && DataSourceIdentity.IsDatabase(source.SourceKind)
            && SqlPreviewDataLoader.CanLoad(source)
            && source.UseRealPreviewRowsIfAvailable)
        {
            VM.TraceDocumentDebug(
                "PREVIEW_DATAGRID_UNEXPECTED_DEMO_FALLBACK",
                $"grid={control.Name}; sourceKind={source.SourceKind}; sourceConfigured=true; reason=synthetic rows would be used before SQL preview rows loaded",
                toOutput: true,
                warning: true);
        }
    }

    private void LaunchPreviewWindow_Closed(object? sender, EventArgs e)
    {
        if (sender is PreviewWindow previewWindow)
            previewWindow.Closed -= LaunchPreviewWindow_Closed;

        if (ReferenceEquals(_launchPreviewWindow, sender))
            _launchPreviewWindow = null;
    }

    private void LogPreviewLifecycleDiagnostic(object? sender, PreviewLifecycleDiagnostic diagnostic)
    {
        VM.LogWorkspace(WorkspaceLogLevel.Info, "Preview lifecycle", diagnostic.Event, System.Text.Json.JsonSerializer.Serialize(diagnostic));
        if (diagnostic.Event == "PREVIEW_LIFECYCLE_DISPOSED" && sender is PreviewWindow preview)
        {
            preview.LifecycleDiagnosticEmitted -= LogPreviewLifecycleDiagnostic;
            preview.BuildDiagnosticEmitted -= LogPreviewBuildDiagnostic;
            preview.ModeDiagnosticEmitted -= LogPreviewModeDiagnostic;
        }
    }

    private void LogPreviewBuildDiagnostic(object? sender, PreviewControlDiagnostic diagnostic)
    {
        VM.LogWorkspace(WorkspaceLogLevel.Info, MainWindowViewModel.OutputCategoryDiagnostics, diagnostic.Event,
            System.Text.Json.JsonSerializer.Serialize(diagnostic));
        if (diagnostic.Event != "PREVIEW_BUILD_SUMMARY" || sender is not PreviewWindow preview) return;
        var source = "Preview " + diagnostic.FormId + "/" + diagnostic.PreviewMode;
        foreach (var previous in VM.Diagnostics.Where(d => d.Source == source).ToArray()) VM.Diagnostics.Remove(previous);
        if (preview.BuildIssues.Count > 0)
            VM.Diagnostics.Add(new DocumentDiagnosticModel { Source = source, Category = "Preview", Severity = DocumentDiagnosticSeverity.Warning,
                Message = $"Preview: {preview.BuildIssues.Count} проблем. " + string.Join(" ", preview.BuildIssues.Take(6).Select(d => d.Message)),
                Recommendation = "Откройте диагностику Preview; проверьте layout и зависимости компонентов." });
    }

    private void LogPreviewModeDiagnostic(object? sender, PreviewModeDiagnostic diagnostic) => VM.LogWorkspace(
        diagnostic.Event == "AXAML_PREVIEW_FAILED" ? WorkspaceLogLevel.Warning : WorkspaceLogLevel.Info,
        MainWindowViewModel.OutputCategoryDiagnostics, diagnostic.Event, System.Text.Json.JsonSerializer.Serialize(diagnostic));

    private void HelpWindow_Closed(object? sender, EventArgs e)
    {
        if (sender is HelpWindow helpWindow)
            helpWindow.Closed -= HelpWindow_Closed;

        if (ReferenceEquals(_helpWindow, sender))
            _helpWindow = null;

        VM.TraceDocumentDebug("HELP_WINDOW_CLOSED", "source=MainWindow", toOutput: false);
    }

    private void ApplyStringPropertyToSelection(string propertyName, string value)
    {
        foreach (var control in GetSelectionTargets(propertyName))
        {
            switch (propertyName)
            {
                case nameof(DesignControlModel.Text):
                    control.Text = value;
                    break;
                case nameof(DesignControlModel.PlaceholderText):
                    control.PlaceholderText = value;
                    break;
                case nameof(DesignControlModel.ImageSource):
                    control.ImageSource = value;
                    break;
                case nameof(DesignControlModel.Background):
                    control.Background = value;
                    break;
                case nameof(DesignControlModel.Foreground):
                    control.Foreground = value;
                    break;
                case nameof(DesignControlModel.BorderBrush):
                    control.BorderBrush = value;
                    break;
                case nameof(DesignControlModel.DataGridGlowColor):
                    control.DataGridGlowColor = value;
                    break;
                case nameof(DesignControlModel.DataGridHeaderBackground):
                    control.DataGridHeaderBackground = value;
                    break;
                case nameof(DesignControlModel.DataGridHeaderForeground):
                    control.DataGridHeaderForeground = value;
                    break;
                case nameof(DesignControlModel.DataGridRowBackground):
                    control.DataGridRowBackground = value;
                    break;
                case nameof(DesignControlModel.DataGridAlternateRowBackground):
                    control.DataGridAlternateRowBackground = value;
                    break;
                case nameof(DesignControlModel.DataGridRowForeground):
                    control.DataGridRowForeground = value;
                    break;
                case nameof(DesignControlModel.DataGridHoverRowBackground):
                    control.DataGridHoverRowBackground = value;
                    break;
                case nameof(DesignControlModel.DataGridSelectedRowBackground):
                    control.DataGridSelectedRowBackground = value;
                    break;
                case nameof(DesignControlModel.DataGridSelectedRowForeground):
                    control.DataGridSelectedRowForeground = value;
                    break;
                case nameof(DesignControlModel.DataGridGridLineBrush):
                    control.DataGridGridLineBrush = value;
                    break;
                case nameof(DesignControlModel.DataGridOuterBorderBrush):
                    control.DataGridOuterBorderBrush = value;
                    break;
                case nameof(DesignControlModel.DataGridTextAlignment):
                    control.DataGridTextAlignment = DesignControlModel.NormalizeDataGridTextAlignment(value);
                    break;
                case nameof(DesignControlModel.DataGridHeaderFontWeight):
                    control.DataGridHeaderFontWeight = value;
                    break;
                case nameof(DesignControlModel.DataGridRowFontWeight):
                    control.DataGridRowFontWeight = value;
                    break;
                case nameof(DesignControlModel.FontFamily):
                    control.FontFamily = value;
                    break;
                case nameof(DesignControlModel.FontWeight):
                    control.FontWeight = value;
                    break;
                case nameof(DesignControlModel.Stretch):
                    control.Stretch = value;
                    break;
                case nameof(DesignControlModel.LayoutOrientation):
                    control.LayoutOrientation = value;
                    break;
            }
        }
    }

    private void ApplyDoublePropertyToSelection(string propertyName, double value)
    {
        foreach (var control in GetSelectionTargets(propertyName))
        {
            switch (propertyName)
            {
                case nameof(DesignControlModel.X):
                    control.X = Math.Max(0, value);
                    break;
                case nameof(DesignControlModel.Y):
                    control.Y = Math.Max(0, value);
                    break;
                case nameof(DesignControlModel.Width):
                    control.Width = Math.Max(control.MinimumDesignerWidth, value);
                    break;
                case nameof(DesignControlModel.Height):
                    control.Height = Math.Max(control.MinimumDesignerHeight, value);
                    break;
                case nameof(DesignControlModel.Opacity):
                    control.Opacity = Math.Clamp(value, 0, 1);
                    break;
                case nameof(DesignControlModel.BorderThickness):
                    control.BorderThickness = Math.Max(0, value);
                    break;
                case nameof(DesignControlModel.CornerRadius):
                    control.CornerRadius = Math.Max(0, value);
                    break;
                case nameof(DesignControlModel.FontSize):
                    control.FontSize = Math.Max(8, value);
                    break;
                case nameof(DesignControlModel.Padding):
                    control.Padding = Math.Max(0, value);
                    break;
                case nameof(DesignControlModel.DataGridHeaderFontSize):
                    control.DataGridHeaderFontSize = Math.Max(8, value);
                    break;
                case nameof(DesignControlModel.DataGridRowFontSize):
                    control.DataGridRowFontSize = Math.Max(8, value);
                    break;
                case nameof(DesignControlModel.DataGridHeaderHeight):
                    control.DataGridHeaderHeight = Math.Max(24, value);
                    break;
                case nameof(DesignControlModel.DataGridRowHeight):
                    control.DataGridRowHeight = Math.Max(18, value);
                    break;
                case nameof(DesignControlModel.DataGridCellPadding):
                    control.DataGridCellPadding = Math.Max(0, value);
                    break;
                case nameof(DesignControlModel.LayoutSpacing):
                    control.LayoutSpacing = Math.Max(0, value);
                    break;
            }

            VM.ClampControlToSurface(control);
        }
    }

    private void ApplyIntPropertyToSelection(string propertyName, int value)
    {
        foreach (var control in GetSelectionTargets(propertyName))
        {
            switch (propertyName)
            {
                case nameof(DesignControlModel.Columns):
                    control.Columns = Math.Max(1, value);
                    break;
                case nameof(DesignControlModel.Rows):
                    control.Rows = Math.Max(1, value);
                    break;
            }
        }
    }

    private void ApplyBoolPropertyToSelection(string propertyName, bool value)
    {
        foreach (var control in GetSelectionTargets(propertyName))
        {
            switch (propertyName)
            {
                case nameof(DesignControlModel.IsVisible):
                    control.IsVisible = value;
                    break;
                case nameof(DesignControlModel.IsLocked):
                    control.IsLocked = value;
                    break;
                case nameof(DesignControlModel.AutoGenerateColumns):
                    control.AutoGenerateColumns = value;
                    break;
                case nameof(DesignControlModel.DataGridShowHeader):
                    control.DataGridShowHeader = value;
                    break;
                case nameof(DesignControlModel.DataGridShowRowLines):
                    control.DataGridShowRowLines = value;
                    break;
                case nameof(DesignControlModel.DataGridShowColumnLines):
                    control.DataGridShowColumnLines = value;
                    break;
                case nameof(DesignControlModel.DataGridShowAlternatingRows):
                    control.DataGridShowAlternatingRows = value;
                    break;
                case nameof(DesignControlModel.ShowFilterRow):
                    control.ShowFilterRow = value;
                    break;
                case nameof(DesignControlModel.ShowGroupPanel):
                    control.ShowGroupPanel = value;
                    break;
                case nameof(DesignControlModel.AllowGrouping):
                    control.AllowGrouping = value;
                    break;
                case nameof(DesignControlModel.ShowFooter):
                    control.ShowFooter = value;
                    break;
            }
        }
    }

    private static bool TryParseDouble(string? text, out double value)
    {
        return double.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out value)
            || double.TryParse(text, NumberStyles.Any, CultureInfo.CurrentCulture, out value);
    }

    private static bool TryParseInt(string? text, out int value)
    {
        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value)
            || int.TryParse(text, NumberStyles.Integer, CultureInfo.CurrentCulture, out value);
    }

    private void RefreshPropertiesTabContentVisual(MainWindowViewModel viewModel, string reason)
    {
        using var profileStage = LayoutDropProfile.Stage("InspectorVisualRefresh");
        var rowsCount = viewModel.PropertyGridCategories.Sum(category => category.Rows.Count);
        var visualChildrenBefore = PropertyGridTableHost?.GetVisualChildren().Count() ?? 0;
        var hasHostContent = PropertyGridTableHost?.IsVisible == true && rowsCount > 0;

        viewModel.AddInteractionTrace(
            "PROPERTIES_TAB_REFRESH_REQUESTED",
            $"reason={reason}; selected={viewModel.SelectedControl?.Name ?? "-"}:{viewModel.SelectedControl?.Id ?? "-"}:{viewModel.SelectedControl?.Type ?? "-"}; rows={rowsCount}; activeTab={viewModel.RightInspectorSelectedIndex}; inspectorDocumentId={viewModel.PropertyGridContextDocumentId}; inspectorControlId={viewModel.PropertyGridContextControlId}; visualChildrenBefore={visualChildrenBefore}",
            GetFocusedElementDebugName(),
            CaptureViewInteractionState());

        PropertyGridTableHost?.InvalidateMeasure();
        PropertyGridTableHost?.InvalidateVisual();
        PropertyGridCategoriesItemsControl?.InvalidateMeasure();
        PropertyGridCategoriesItemsControl?.InvalidateVisual();

        Dispatcher.UIThread.Post(() =>
        {
            var visualChildrenAfter = PropertyGridTableHost?.GetVisualChildren().Count() ?? 0;
            if (rowsCount > 0 && viewModel.RightInspectorSelectedIndex == 0 && !hasHostContent)
            {
                viewModel.AddInteractionTrace(
                    "PROPERTIES_TAB_EMPTY_AFTER_REBUILD",
                    $"reason={reason}; selected={viewModel.SelectedControl?.Name ?? "-"}:{viewModel.SelectedControl?.Id ?? "-"}; rows={rowsCount}; activeTab={viewModel.RightInspectorSelectedIndex}; visualChildren={visualChildrenAfter}",
                    GetFocusedElementDebugName(),
                    CaptureViewInteractionState());
            }

            viewModel.AddInteractionTrace(
                "PROPERTIES_TAB_CONTENT_REBUILT",
                $"reason={reason}; rows={rowsCount}; visualChildren={visualChildrenAfter}; hasContent={PropertyGridTableHost?.IsVisible == true}",
                GetFocusedElementDebugName(),
                CaptureViewInteractionState());
        }, DispatcherPriority.Background);
    }

    private bool IsSimpleInspectorTextEditing =>
        SimpleInspectorNameTextBox?.IsFocused == true
        || SimpleInspectorTextTextBox?.IsFocused == true
        || SimpleInspectorXTextBox?.IsFocused == true
        || SimpleInspectorYTextBox?.IsFocused == true
        || SimpleInspectorWidthTextBox?.IsFocused == true
        || SimpleInspectorHeightTextBox?.IsFocused == true
        || SimpleInspectorBackgroundTextBox?.IsFocused == true
        || SimpleInspectorForegroundTextBox?.IsFocused == true
        || SimpleInspectorBorderBrushTextBox?.IsFocused == true
        || SimpleInspectorBorderThicknessTextBox?.IsFocused == true
        || SimpleInspectorCornerRadiusTextBox?.IsFocused == true
        || SimpleInspectorOpacityTextBox?.IsFocused == true
        || SimpleInspectorFontSizeTextBox?.IsFocused == true
        || SimpleInspectorFontWeightTextBox?.IsFocused == true
        || SimpleInspectorHorizontalAlignmentTextBox?.IsFocused == true
        || SimpleInspectorVerticalAlignmentTextBox?.IsFocused == true
        || SimpleInspectorMarginTextBox?.IsFocused == true
        || SimpleInspectorPaddingTextBox?.IsFocused == true;

    private void RefreshSimpleInspectorFields(bool force)
    {
        using var profileStage=LayoutDropProfile.Stage("RefreshSimpleInspector");
        var details =
            $"force={force}; textEditing={IsSimpleInspectorTextEditing}; " +
            $"activeDocument={VM.ActiveDocumentId}; selected={VM.SelectedControl?.Name ?? "-"}:{VM.SelectedControl?.Id ?? "-"}";
        Debug.WriteLine($"[InspectorInput] REFRESH_SIMPLE_INSPECTOR; {details}; focused={GetFocusedElementDebugName()}; {CaptureViewInteractionState()}");
        VM.AddInteractionTrace("REFRESH_SIMPLE_INSPECTOR", details, GetFocusedElementDebugName(), CaptureViewInteractionState());

        if (IsSimpleInspectorTextEditing)
        {
            VM.AddInteractionTrace(
                "REFRESH_SIMPLE_INSPECTOR_SUPPRESSED_DURING_TEXT_EDIT",
                details,
                GetFocusedElementDebugName(),
                CaptureViewInteractionState());
            return;
        }

        _simpleInspectorEditContexts.Clear();
        var control = VM.SelectedControl;
        var hasControl = control is not null;

        SimpleInspectorNameTextBox.Text = control?.Name ?? "";
        SimpleInspectorTextTextBox.Text = control?.Text ?? "";
        SimpleInspectorXTextBox.Text = control?.X.ToString(CultureInfo.InvariantCulture) ?? "";
        SimpleInspectorYTextBox.Text = control?.Y.ToString(CultureInfo.InvariantCulture) ?? "";
        SimpleInspectorWidthTextBox.Text = control?.Width.ToString(CultureInfo.InvariantCulture) ?? "";
        SimpleInspectorHeightTextBox.Text = control?.Height.ToString(CultureInfo.InvariantCulture) ?? "";
        SimpleInspectorIsVisibleCheckBox.IsChecked = control?.IsVisible == true;
        SimpleInspectorIsLockedCheckBox.IsChecked = control?.IsLocked == true;
        SimpleInspectorBackgroundTextBox.Text = control?.Background ?? "";
        SimpleInspectorForegroundTextBox.Text = control?.Foreground ?? "";
        SimpleInspectorBorderBrushTextBox.Text = control?.BorderBrush ?? "";
        SimpleInspectorBorderThicknessTextBox.Text = control?.BorderThickness.ToString(CultureInfo.InvariantCulture) ?? "";
        SimpleInspectorCornerRadiusTextBox.Text = control?.CornerRadius.ToString(CultureInfo.InvariantCulture) ?? "";
        SimpleInspectorOpacityTextBox.Text = control?.Opacity.ToString(CultureInfo.InvariantCulture) ?? "";
        SimpleInspectorFontSizeTextBox.Text = control?.FontSize.ToString(CultureInfo.InvariantCulture) ?? "";
        SimpleInspectorFontWeightTextBox.Text = control?.FontWeight ?? "";
        SimpleInspectorHorizontalAlignmentTextBox.Text = control?.HorizontalAlignment ?? "";
        SimpleInspectorVerticalAlignmentTextBox.Text = control?.VerticalAlignment ?? "";
        SimpleInspectorMarginTextBox.Text = control?.Margin ?? "";
        SimpleInspectorPaddingTextBox.Text = control?.Padding.ToString(CultureInfo.InvariantCulture) ?? "";

        SimpleInspectorNameTextBox.IsEnabled = hasControl;
        SimpleInspectorTextTextBox.IsEnabled = hasControl;
        SimpleInspectorXTextBox.IsEnabled = hasControl;
        SimpleInspectorYTextBox.IsEnabled = hasControl;
        SimpleInspectorWidthTextBox.IsEnabled = hasControl;
        SimpleInspectorHeightTextBox.IsEnabled = hasControl;
        SimpleInspectorIsVisibleCheckBox.IsEnabled = hasControl;
        SimpleInspectorIsLockedCheckBox.IsEnabled = hasControl;
        SimpleInspectorBackgroundTextBox.IsEnabled = hasControl;
        SimpleInspectorForegroundTextBox.IsEnabled = hasControl;
        SimpleInspectorBorderBrushTextBox.IsEnabled = hasControl;
        SimpleInspectorBorderThicknessTextBox.IsEnabled = hasControl;
        SimpleInspectorCornerRadiusTextBox.IsEnabled = hasControl;
        SimpleInspectorOpacityTextBox.IsEnabled = hasControl;
        SimpleInspectorFontSizeTextBox.IsEnabled = hasControl;
        SimpleInspectorFontWeightTextBox.IsEnabled = hasControl;
        SimpleInspectorHorizontalAlignmentTextBox.IsEnabled = hasControl;
        SimpleInspectorVerticalAlignmentTextBox.IsEnabled = hasControl;
        SimpleInspectorMarginTextBox.IsEnabled = hasControl;
        SimpleInspectorPaddingTextBox.IsEnabled = hasControl;
    }

    private void SimpleInspectorTextBox_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        TraceInspectorInput("SIMPLE_INSPECTOR_TEXTBOX_POINTER_PRESSED", sender, e);
    }

    private void SimpleInspectorTextBox_GotFocus(object? sender, GotFocusEventArgs e)
    {
        TraceInspectorInput("SIMPLE_INSPECTOR_TEXTBOX_GOT_FOCUS", sender, e);
        if (sender is not TextBox textBox || textBox.Tag is not string propertyName || VM.SelectedControl is null)
            return;

        VM.BeginInspectorInteraction(
            $"SimpleInspectorText:{VM.ActiveDocumentId}/{VM.SelectedControl.Id}/{propertyName}",
            logToOutput: false,
            dumpState: false);
        _simpleInspectorEditContexts[textBox] = new SimpleInspectorEditContext(
            VM.SelectedControl.Id,
            propertyName,
            textBox.Text ?? string.Empty);
        VM.TraceDocumentDebug(
            "SIMPLE_INSPECTOR_EDIT_BEGIN",
            $"property={propertyName}; active={VM.ActiveDocumentId}; selected={VM.SelectedControl.Name}:{VM.SelectedControl.Id}; text={textBox.Text ?? ""}",
            toOutput: false);
    }

    private void SimpleInspectorTextBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not TextBox textBox)
            return;

        if (e.Key == Key.Enter)
        {
            CommitSimpleInspectorTextBox(textBox);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            ResetSimpleInspectorTextBox(textBox);
            VM.EndInspectorInteraction("SimpleInspectorTextCancel", logToOutput: false, dumpState: false);
            e.Handled = true;
        }
    }

    private void SimpleInspectorTextBox_LostFocus(object? sender, RoutedEventArgs e)
    {
        TraceInspectorInput("SIMPLE_INSPECTOR_TEXTBOX_LOST_FOCUS", sender, e);
        if (sender is TextBox textBox)
            CommitSimpleInspectorTextBox(textBox);
    }

    private void CommitSimpleInspectorTextBox(TextBox textBox)
    {
        var context = _simpleInspectorEditContexts.TryGetValue(textBox, out var captured)
            ? captured
            : textBox.Tag is string fallbackProperty && VM.SelectedControl is not null
                ? new SimpleInspectorEditContext(VM.SelectedControl.Id, fallbackProperty, textBox.Text ?? string.Empty)
                : null;
        var interactionEndReason = context is null
            ? "SimpleInspectorText"
            : $"SimpleInspectorText:{VM.ActiveDocumentId}/{context.ControlId}/{context.PropertyName}";
        try
        {
        if (context is null)
        {
            VM.TraceDocumentDebug(
                "SIMPLE_INSPECTOR_EDIT_REJECTED",
                $"reason=missing-target; tag={textBox.Tag}; selected={VM.SelectedControl?.Name ?? "-"}:{VM.SelectedControl?.Id ?? "-"}",
                toOutput: true,
                warning: true);
            return;
        }

        var propertyName = context.PropertyName;
        var target = VM.GetControl(context.ControlId);
        if (target is null)
        {
            VM.TraceDocumentDebug(
                "SIMPLE_INSPECTOR_EDIT_REJECTED",
                $"reason=target-not-in-active-document; property={propertyName}; capturedControl={context.ControlId}; active={VM.ActiveDocumentId}; selected={VM.SelectedControl?.Name ?? "-"}:{VM.SelectedControl?.Id ?? "-"}",
                toOutput: true,
                warning: true);
            return;
        }

        var value = textBox.Text ?? string.Empty;
        var referenceEqualsSelected = ReferenceEquals(VM.SelectedControl, target);
        VM.TraceDocumentDebug(
            "SIMPLE_INSPECTOR_EDIT_ATTEMPT",
            $"property={propertyName}; old={GetSimpleInspectorTargetValue(target, propertyName)}; new={value}; active={VM.ActiveDocumentId}; target={target.Name}:{target.Id}; selected={VM.SelectedControl?.Name ?? "-"}:{VM.SelectedControl?.Id ?? "-"}; referenceEqualsSelected={referenceEqualsSelected}",
            toOutput: false);

        switch (propertyName)
        {
            case nameof(DesignControlModel.Name):
                if (string.IsNullOrWhiteSpace(value))
                {
                    VM.StatusText = "Name cannot be empty.";
                    ResetSimpleInspectorTextBox(textBox);
                    return;
                }

                target.Name = value.Trim();
                break;
            case nameof(DesignControlModel.Text):
                target.Text = value;
                break;
            case nameof(DesignControlModel.Background):
                target.Background = string.IsNullOrWhiteSpace(value) ? GetColorFallback(propertyName) : value.Trim();
                break;
            case nameof(DesignControlModel.Foreground):
                target.Foreground = string.IsNullOrWhiteSpace(value) ? GetColorFallback(propertyName) : value.Trim();
                break;
            case nameof(DesignControlModel.BorderBrush):
                target.BorderBrush = string.IsNullOrWhiteSpace(value) ? GetColorFallback(propertyName) : value.Trim();
                break;
            case nameof(DesignControlModel.FontWeight):
                target.FontWeight = string.IsNullOrWhiteSpace(value) ? "Normal" : value.Trim();
                break;
            case nameof(DesignControlModel.HorizontalAlignment):
                target.HorizontalAlignment = value;
                break;
            case nameof(DesignControlModel.VerticalAlignment):
                target.VerticalAlignment = value;
                break;
            case nameof(DesignControlModel.Margin):
                target.Margin = value;
                break;
            case nameof(DesignControlModel.X):
            case nameof(DesignControlModel.Y):
            case nameof(DesignControlModel.Width):
            case nameof(DesignControlModel.Height):
            case nameof(DesignControlModel.Opacity):
            case nameof(DesignControlModel.BorderThickness):
            case nameof(DesignControlModel.CornerRadius):
            case nameof(DesignControlModel.FontSize):
            case nameof(DesignControlModel.Padding):
                if (!TryParseDouble(value, out var number))
                {
                    VM.StatusText = $"Invalid number for {propertyName}: {value}";
                    ResetSimpleInspectorTextBox(textBox);
                    return;
                }

                ApplySimpleInspectorDouble(target, propertyName, number);
                VM.ClampControlToSurface(target);
                break;
            default:
                VM.TraceDocumentDebug(
                    "SIMPLE_INSPECTOR_EDIT_REJECTED",
                    $"reason=unsupported-property; property={propertyName}; target={target.Name}:{target.Id}",
                    toOutput: true,
                    warning: true);
                return;
        }

        RefreshFromPropertyPanel();
        VM.TraceDocumentDebug(
            "SIMPLE_INSPECTOR_EDIT_ACCEPTED",
            $"property={propertyName}; value={GetSimpleInspectorTargetValue(target, propertyName)}; active={VM.ActiveDocumentId}; target={target.Name}:{target.Id}; referenceEqualsSelected={ReferenceEquals(VM.SelectedControl, target)}",
            toOutput: false);
        }
        finally
        {
        _simpleInspectorEditContexts.Remove(textBox);
            VM.EndInspectorInteraction(interactionEndReason, logToOutput: false, dumpState: false);
        }
        RefreshSimpleInspectorFields(force: false);
    }

    private void ResetSimpleInspectorTextBox(TextBox textBox)
    {
        var context = _simpleInspectorEditContexts.TryGetValue(textBox, out var captured)
            ? captured
            : null;
        var target = context is not null ? VM.GetControl(context.ControlId) : VM.SelectedControl;
        if (target is null || textBox.Tag is not string propertyName)
            return;

        textBox.Text = propertyName switch
        {
            nameof(DesignControlModel.Name) => target.Name,
            nameof(DesignControlModel.Text) => target.Text,
            nameof(DesignControlModel.X) => target.X.ToString(CultureInfo.InvariantCulture),
            nameof(DesignControlModel.Y) => target.Y.ToString(CultureInfo.InvariantCulture),
            nameof(DesignControlModel.Width) => target.Width.ToString(CultureInfo.InvariantCulture),
            nameof(DesignControlModel.Height) => target.Height.ToString(CultureInfo.InvariantCulture),
            nameof(DesignControlModel.Background) => target.Background,
            nameof(DesignControlModel.Foreground) => target.Foreground,
            nameof(DesignControlModel.BorderBrush) => target.BorderBrush,
            nameof(DesignControlModel.BorderThickness) => target.BorderThickness.ToString(CultureInfo.InvariantCulture),
            nameof(DesignControlModel.CornerRadius) => target.CornerRadius.ToString(CultureInfo.InvariantCulture),
            nameof(DesignControlModel.Opacity) => target.Opacity.ToString(CultureInfo.InvariantCulture),
            nameof(DesignControlModel.FontSize) => target.FontSize.ToString(CultureInfo.InvariantCulture),
            nameof(DesignControlModel.FontWeight) => target.FontWeight,
            nameof(DesignControlModel.HorizontalAlignment) => target.HorizontalAlignment,
            nameof(DesignControlModel.VerticalAlignment) => target.VerticalAlignment,
            nameof(DesignControlModel.Margin) => target.Margin,
            nameof(DesignControlModel.Padding) => target.Padding.ToString(CultureInfo.InvariantCulture),
            _ => textBox.Text
        };
    }

    private static string DescribeBrush(IBrush brush)
    {
        return brush is ISolidColorBrush solid
            ? solid.Color.ToString()
            : brush.ToString() ?? brush.GetType().Name;
    }

    private static string GetSimpleInspectorTargetValue(DesignControlModel target, string propertyName)
    {
        return propertyName switch
        {
            nameof(DesignControlModel.Name) => target.Name,
            nameof(DesignControlModel.Text) => target.Text,
            nameof(DesignControlModel.X) => target.X.ToString(CultureInfo.InvariantCulture),
            nameof(DesignControlModel.Y) => target.Y.ToString(CultureInfo.InvariantCulture),
            nameof(DesignControlModel.Width) => target.Width.ToString(CultureInfo.InvariantCulture),
            nameof(DesignControlModel.Height) => target.Height.ToString(CultureInfo.InvariantCulture),
            nameof(DesignControlModel.Background) => target.Background,
            nameof(DesignControlModel.Foreground) => target.Foreground,
            nameof(DesignControlModel.BorderBrush) => target.BorderBrush,
            nameof(DesignControlModel.BorderThickness) => target.BorderThickness.ToString(CultureInfo.InvariantCulture),
            nameof(DesignControlModel.CornerRadius) => target.CornerRadius.ToString(CultureInfo.InvariantCulture),
            nameof(DesignControlModel.Opacity) => target.Opacity.ToString(CultureInfo.InvariantCulture),
            nameof(DesignControlModel.FontSize) => target.FontSize.ToString(CultureInfo.InvariantCulture),
            nameof(DesignControlModel.FontWeight) => target.FontWeight,
            nameof(DesignControlModel.HorizontalAlignment) => target.HorizontalAlignment,
            nameof(DesignControlModel.VerticalAlignment) => target.VerticalAlignment,
            nameof(DesignControlModel.Margin) => target.Margin,
            nameof(DesignControlModel.Padding) => target.Padding.ToString(CultureInfo.InvariantCulture),
            _ => ""
        };
    }

    private static void ApplySimpleInspectorDouble(DesignControlModel target, string propertyName, double number)
    {
        switch (propertyName)
        {
            case nameof(DesignControlModel.X):
                target.X = Math.Max(0, number);
                break;
            case nameof(DesignControlModel.Y):
                target.Y = Math.Max(0, number);
                break;
            case nameof(DesignControlModel.Width):
                target.Width = Math.Max(target.MinimumDesignerWidth, number);
                break;
            case nameof(DesignControlModel.Height):
                target.Height = Math.Max(target.MinimumDesignerHeight, number);
                break;
            case nameof(DesignControlModel.Opacity):
                target.Opacity = Math.Clamp(number, 0, 1);
                break;
            case nameof(DesignControlModel.BorderThickness):
                target.BorderThickness = Math.Max(0, number);
                break;
            case nameof(DesignControlModel.CornerRadius):
                target.CornerRadius = Math.Max(0, number);
                break;
            case nameof(DesignControlModel.FontSize):
                target.FontSize = Math.Max(8, number);
                break;
            case nameof(DesignControlModel.Padding):
                target.Padding = Math.Max(0, number);
                break;
        }
    }

    private void SimpleInspectorCheckBox_Click(object? sender, RoutedEventArgs e)
    {
        if (VM.SelectedControl is null || sender is not CheckBox checkBox || checkBox.Tag is not string propertyName)
        {
            VM.TraceDocumentDebug(
                "SIMPLE_INSPECTOR_BOOL_REJECTED",
                $"reason=missing-target; tag={(sender as CheckBox)?.Tag}; selected={VM.SelectedControl?.Name ?? "-"}:{VM.SelectedControl?.Id ?? "-"}",
                toOutput: true,
                warning: true);
            return;
        }

        ApplyBoolPropertyToSelection(propertyName, checkBox.IsChecked == true);
        RefreshFromPropertyPanel();
        VM.TraceDocumentDebug(
            "SIMPLE_INSPECTOR_BOOL_ACCEPTED",
            $"property={propertyName}; value={checkBox.IsChecked == true}; active={VM.ActiveDocumentId}; selected={VM.SelectedControl.Name}:{VM.SelectedControl.Id}",
            toOutput: false);
    }

    private async void SimpleInspectorColorButton_Click(object? sender, RoutedEventArgs e)
    {
        if (VM.SelectedControl is null || sender is not Button button || button.Tag is not string propertyName)
        {
            VM.TraceDocumentDebug(
                "SIMPLE_INSPECTOR_COLOR_REJECTED",
                $"reason=missing-target; tag={(sender as Button)?.Tag}; selected={VM.SelectedControl?.Name ?? "-"}:{VM.SelectedControl?.Id ?? "-"}",
                toOutput: true,
                warning: true);
            return;
        }

        var target = VM.SelectedControl;
        var initialValue = GetCurrentColorValue(propertyName) ?? GetColorFallback(propertyName);
        VM.TraceDocumentDebug(
            "SIMPLE_INSPECTOR_COLOR_ATTEMPT",
            $"property={propertyName}; active={VM.ActiveDocumentId}; selected={target.Name}:{target.Id}",
            toOutput: false);
        VM.BeginInspectorInteraction(
            $"SimpleInspectorColor:{VM.ActiveDocumentId}/{target.Id}/{propertyName}",
            logToOutput: false,
            dumpState: false);

        try
        {
            var selectedColor = await ShowColorPickerFlyoutAsync(button, propertyName, initialValue);
            if (string.IsNullOrWhiteSpace(selectedColor))
            {
                VM.AddInteractionTrace("COLOR_DIALOG_REJECTED", $"property={propertyName}; source=SimpleInspector", GetFocusedElementDebugName(), CaptureViewInteractionState());
                return;
            }

            var oldValue = GetColorValue(target, propertyName) ?? initialValue;
            VM.AddInteractionTrace(
                "COLOR_DIALOG_APPLY_ATTEMPT",
                $"property={propertyName}; old={oldValue}; new={selectedColor}; selected={VM.SelectedControl?.Name ?? "-"}:{VM.SelectedControl?.Id ?? "-"}; activeDocument={VM.ActiveDocumentId}",
                GetFocusedElementDebugName(),
                CaptureViewInteractionState());
            var applied = ApplyColorValue(propertyName, selectedColor);
            RefreshFromPropertyPanel();
            RefreshSimpleInspectorFields(force: false);
            VM.AddInteractionTrace(
                applied ? "COLOR_PROPERTY_APPLIED" : "COLOR_PROPERTY_APPLY_SKIPPED",
                applied
                    ? $"property={propertyName}; value={selectedColor}; modelUpdated={string.Equals(GetColorValue(target, propertyName), selectedColor, StringComparison.OrdinalIgnoreCase)}; previewInvalidated=true"
                    : $"property={propertyName}; value={selectedColor}; reason=apply-returned-false",
                GetFocusedElementDebugName(),
                CaptureViewInteractionState());
            VM.TraceDocumentDebug(
                "SIMPLE_INSPECTOR_COLOR_ACCEPTED",
                $"property={propertyName}; value={selectedColor}; active={VM.ActiveDocumentId}; selected={VM.SelectedControl?.Name ?? "-"}:{VM.SelectedControl?.Id ?? "-"}",
                toOutput: false);
        }
        finally
        {
            VM.EndInspectorInteraction(
                $"SimpleInspectorColor:{VM.ActiveDocumentId}/{target.Id}/{propertyName}",
                logToOutput: false,
                dumpState: false);
        }
    }

    private string? GetCurrentColorValue(string propertyName)
    {
        if (propertyName == nameof(MainWindowViewModel.SurfaceBackground))
            return VM.SurfaceBackground;

        if (VM.SelectedControl is null)
            return null;

        if (VM.IsSelectedCustomDescriptorProperty(propertyName))
            return VM.GetSelectedCustomPropertyString(propertyName);

        return propertyName switch
        {
            nameof(DesignControlModel.Background) => VM.SelectedControl.Background,
            nameof(DesignControlModel.Foreground) => VM.SelectedControl.Foreground,
            nameof(DesignControlModel.BorderBrush) => VM.SelectedControl.BorderBrush,
            nameof(DesignControlModel.DataGridGlowColor) => VM.SelectedControl.DataGridGlowColor,
            nameof(DesignControlModel.DataGridHeaderBackground) => VM.SelectedControl.DataGridHeaderBackground,
            nameof(DesignControlModel.DataGridHeaderForeground) => VM.SelectedControl.DataGridHeaderForeground,
            nameof(DesignControlModel.DataGridRowBackground) => VM.SelectedControl.DataGridRowBackground,
            nameof(DesignControlModel.DataGridAlternateRowBackground) => VM.SelectedControl.DataGridAlternateRowBackground,
            nameof(DesignControlModel.DataGridRowForeground) => VM.SelectedControl.DataGridRowForeground,
            nameof(DesignControlModel.DataGridHoverRowBackground) => VM.SelectedControl.DataGridHoverRowBackground,
            nameof(DesignControlModel.DataGridSelectedRowBackground) => VM.SelectedControl.DataGridSelectedRowBackground,
            nameof(DesignControlModel.DataGridSelectedRowForeground) => VM.SelectedControl.DataGridSelectedRowForeground,
            nameof(DesignControlModel.DataGridGridLineBrush) => VM.SelectedControl.DataGridGridLineBrush,
            nameof(DesignControlModel.DataGridOuterBorderBrush) => VM.SelectedControl.DataGridOuterBorderBrush,
            _ => null
        };
    }

    private string GetColorFallback(string propertyName)
    {
        if (VM.IsSelectedCustomDescriptorProperty(propertyName))
            return VM.GetSelectedCustomPropertyColorFallback(propertyName);

        return propertyName switch
        {
            nameof(MainWindowViewModel.SurfaceBackground) => "#FFFFFF",
            nameof(DesignControlModel.Background) => "#FFFFFF",
            nameof(DesignControlModel.Foreground) => "#0F172A",
            nameof(DesignControlModel.BorderBrush) => "#94A3B8",
            nameof(DesignControlModel.DataGridGlowColor) => "#60A5FA",
            nameof(DesignControlModel.DataGridHeaderBackground) => "#E2E8F0",
            nameof(DesignControlModel.DataGridHeaderForeground) => "#0F172A",
            nameof(DesignControlModel.DataGridRowBackground) => "#FFFFFF",
            nameof(DesignControlModel.DataGridAlternateRowBackground) => "#F8FAFC",
            nameof(DesignControlModel.DataGridRowForeground) => "#0F172A",
            nameof(DesignControlModel.DataGridHoverRowBackground) => "#EFF6FF",
            nameof(DesignControlModel.DataGridSelectedRowBackground) => "#DBEAFE",
            nameof(DesignControlModel.DataGridSelectedRowForeground) => "#0F172A",
            nameof(DesignControlModel.DataGridGridLineBrush) => "#D7E2EE",
            nameof(DesignControlModel.DataGridOuterBorderBrush) => "#60A5FA",
            _ => "#FFFFFF"
        };
    }

    private string? GetColorValue(DesignControlModel control, string propertyName)
    {
        return propertyName switch
        {
            nameof(DesignControlModel.Background) => control.Background,
            nameof(DesignControlModel.Foreground) => control.Foreground,
            nameof(DesignControlModel.BorderBrush) => control.BorderBrush,
            nameof(DesignControlModel.DataGridGlowColor) => control.DataGridGlowColor,
            nameof(DesignControlModel.DataGridHeaderBackground) => control.DataGridHeaderBackground,
            nameof(DesignControlModel.DataGridHeaderForeground) => control.DataGridHeaderForeground,
            nameof(DesignControlModel.DataGridRowBackground) => control.DataGridRowBackground,
            nameof(DesignControlModel.DataGridAlternateRowBackground) => control.DataGridAlternateRowBackground,
            nameof(DesignControlModel.DataGridRowForeground) => control.DataGridRowForeground,
            nameof(DesignControlModel.DataGridHoverRowBackground) => control.DataGridHoverRowBackground,
            nameof(DesignControlModel.DataGridSelectedRowBackground) => control.DataGridSelectedRowBackground,
            nameof(DesignControlModel.DataGridSelectedRowForeground) => control.DataGridSelectedRowForeground,
            nameof(DesignControlModel.DataGridGridLineBrush) => control.DataGridGridLineBrush,
            nameof(DesignControlModel.DataGridOuterBorderBrush) => control.DataGridOuterBorderBrush,
            _ => null
        };
    }

    private bool ApplyColorValue(string propertyName, string value)
    {
        if (propertyName == nameof(MainWindowViewModel.SurfaceBackground))
        {
            VM.SurfaceBackground = value;
            return true;
        }

        if (VM.IsSelectedCustomDescriptorProperty(propertyName))
        {
            var descriptor = VM.GetDescriptor(VM.SelectedControl?.Type)
                .Properties
                .FirstOrDefault(property => string.Equals(property.Key, propertyName, StringComparison.OrdinalIgnoreCase)
                    && string.IsNullOrWhiteSpace(property.BuiltInPropertyName));

            if (descriptor is not null)
            {
                VM.SetDescriptorCustomPropertyFromString(descriptor, value);
                return true;
            }

            VM.AddInteractionTrace(
                "COLOR_PROPERTY_APPLY_SKIPPED",
                $"property={propertyName}; reason=missing-custom-descriptor; selected={VM.SelectedControl?.Name ?? "-"}:{VM.SelectedControl?.Id ?? "-"}",
                GetFocusedElementDebugName(),
                CaptureViewInteractionState());
            return false;
        }

        var targets = GetSelectionTargets(propertyName).ToList();
        if (targets.Count == 0)
        {
            VM.AddInteractionTrace(
                "COLOR_PROPERTY_APPLY_SKIPPED",
                $"property={propertyName}; reason=unsupported-or-no-selection; selected={VM.SelectedControl?.Name ?? "-"}:{VM.SelectedControl?.Id ?? "-"}; type={VM.SelectedControl?.Type ?? "-"}",
                GetFocusedElementDebugName(),
                CaptureViewInteractionState());
            return false;
        }

        ApplyStringPropertyToSelection(propertyName, value);
        return targets.Any(target => string.Equals(GetColorValue(target, propertyName), value, StringComparison.OrdinalIgnoreCase));
    }

    private static string FormatSolidColor(Color color)
    {
        return $"#{color.R:X2}{color.G:X2}{color.B:X2}";
    }

    private Task<string?> ShowColorPickerFlyoutAsync(Control target, string propertyName, string initialValue)
    {
        var completion = new TaskCompletionSource<string?>();
        var colorView = new ColorView
        {
            Color = ParseColor(initialValue, GetColorFallback(propertyName)),
            IsAlphaEnabled = false,
            IsAlphaVisible = false,
            IsHexInputVisible = true,
            Width = 360,
            Margin = new Thickness(0, 0, 0, 12)
        };

        var applyButton = new Button
        {
            Content = "Применить",
            MinWidth = 96,
            IsDefault = true
        };

        var cancelButton = new Button
        {
            Content = "Cancel",
            MinWidth = 96,
            IsCancel = true
        };

        var flyout = new Flyout
        {
            Placement = PlacementMode.BottomEdgeAlignedLeft,
            ShowMode = FlyoutShowMode.Standard
        };

        var isCompleted = false;

        void Complete(string? value)
        {
            if (isCompleted)
                return;

            isCompleted = true;
            completion.TrySetResult(value);
            flyout.Hide();
        }

        applyButton.Click += (_, _) => Complete(FormatSolidColor(colorView.Color));
        cancelButton.Click += (_, _) => Complete(null);
        flyout.Closed += (_, _) => Complete(null);

        flyout.Content = new Border
        {
            Padding = new Thickness(16),
            Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.Parse("#CBD5E1")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Child = new Grid
            {
                RowDefinitions = new RowDefinitions("Auto,*,Auto"),
                Children =
                {
                    new StackPanel
                    {
                        Spacing = 4,
                        Children =
                        {
                            new TextBlock
                            {
                                Text = propertyName,
                                FontWeight = FontWeight.SemiBold,
                                FontSize = 14
                            },
                            new TextBlock
                            {
                                Text = "Select color and press Apply.",
                                Foreground = Brushes.SlateGray,
                                FontSize = 12
                            }
                        }
                    },
                    new Border
                    {
                        [Grid.RowProperty] = 1,
                        Margin = new Thickness(0, 12, 0, 12),
                        Child = colorView
                    },
                    new StackPanel
                    {
                        [Grid.RowProperty] = 2,
                        Orientation = Orientation.Horizontal,
                        Spacing = 8,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Children = { cancelButton, applyButton }
                    }
                }
            }
        };

        var selected = VM.SelectedControl;
        var openDetails = $"property={propertyName}; target={selected?.Name ?? "-"}:{selected?.Id ?? "-"}; type={selected?.Type ?? "-"}; old={initialValue}; source={DescribeInputElement(target)}";
        Debug.WriteLine($"[InspectorInput] COLOR_PICKER_OPENED; {openDetails}; focused={GetFocusedElementDebugName()}");
        VM.AddInteractionTrace("COLOR_DIALOG_OPENED", openDetails, GetFocusedElementDebugName(), CaptureViewInteractionState());

        flyout.ShowAt(target);
        return completion.Task.ContinueWith(task =>
        {
            var result = task.Result;
            var closeEvent = string.IsNullOrWhiteSpace(result)
                ? "COLOR_DIALOG_REJECTED"
                : "COLOR_DIALOG_CLOSED";
            Dispatcher.UIThread.Post(() =>
            {
                VM.AddInteractionTrace(closeEvent, $"property={propertyName}; result={result ?? "-"}; host=Flyout", GetFocusedElementDebugName(), CaptureViewInteractionState());
            });
            return result;
        });
    }

    private void SelectedNumericTextBox_TextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_isApplyingTextChanges || VM.SelectedControl is null || sender is not TextBox textBox || textBox.Tag is not string propertyName)
            return;

        if (!textBox.IsFocused)
            return;

        if (!TryParseDouble(textBox.Text, out var value))
            return;

        if (propertyName is nameof(DesignControlModel.X) or nameof(DesignControlModel.Y))
        {
            switch (propertyName)
            {
                case nameof(DesignControlModel.X):
                    VM.SelectedControl.X = Math.Max(0, value);
                    break;
                case nameof(DesignControlModel.Y):
                    VM.SelectedControl.Y = Math.Max(0, value);
                    break;
            }

            VM.ClampControlToSurface(VM.SelectedControl);
        }
        else
        {
            ApplyDoublePropertyToSelection(propertyName, value);
        }

        RefreshFromPropertyPanel();
    }

    private void SelectedIntegerTextBox_TextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_isApplyingTextChanges || VM.SelectedControl is null || sender is not TextBox textBox || textBox.Tag is not string propertyName)
            return;

        if (!textBox.IsFocused)
            return;

        if (!TryParseInt(textBox.Text, out var value))
            return;

        ApplyIntPropertyToSelection(propertyName, value);

        RefreshFromPropertyPanel();
    }

    private void SelectedTextPropertyTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_isApplyingTextChanges || VM.SelectedControl is null || sender is not TextBox textBox || textBox.Tag is not string propertyName)
            return;

        if (!textBox.IsFocused)
            return;

        var value = textBox.Text ?? string.Empty;
        ApplyStringPropertyToSelection(propertyName, value);
        RefreshFromPropertyPanel();
    }

    private void SelectedComboBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_isApplyingTextChanges || VM.SelectedControl is null || sender is not ComboBox comboBox || comboBox.Tag is not string propertyName)
            return;

        if (!comboBox.IsKeyboardFocusWithin && !comboBox.IsDropDownOpen)
            return;

        if (comboBox.SelectedItem is not string value)
            return;

        ApplyStringPropertyToSelection(propertyName, value);
        RefreshFromPropertyPanel();
    }

    private void SelectedCheckBox_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_isApplyingTextChanges || VM.SelectedControl is null || sender is not CheckBox checkBox || checkBox.Tag is not string propertyName)
            return;

        ApplyBoolPropertyToSelection(propertyName, checkBox.IsChecked == true);
        RefreshFromPropertyPanel();
    }

    private void PropertyGridFavoriteButton_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: PropertyGridRowViewModel row })
            return;

        VM.LogWorkspace(
            WorkspaceLogLevel.Info,
            MainWindowViewModel.OutputCategoryDiagnostics,
            "PROPERTY_FAVORITE_CLICK",
            $"property={row.Key}; control={row.ContextControlName}; document={row.ContextDocumentId}");
    }

    private async void PropertyGridColorButton_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.DataContext is not PropertyGridRowViewModel row)
            return;

        TraceInspectorInput("COLOR_BUTTON_CLICKED", sender, e);
        var reason = $"PropertyGridColor:{row.ContextDocumentId}/{row.ContextControlId}/{row.Key}";
        VM.BeginInspectorInteraction(reason, logToOutput: false, dumpState: false);
        try
        {
            TraceInspectorInput("COLOR_PICKER_OPEN_REQUEST", sender, e);
            var selectedColor = await ShowColorPickerFlyoutAsync(button, row.Key, row.Value);
            if (string.IsNullOrWhiteSpace(selectedColor))
            {
                TraceInspectorInput("COLOR_PICKER_CANCELLED", sender, e);
                return;
            }

            VM.CommitPropertyGridEdit(row, selectedColor);
            RefreshFromPropertyPanel();
            TraceInspectorInput("COLOR_PICKER_COMMITTED", sender, e);
        }
        finally
        {
            VM.EndInspectorInteraction(reason, logToOutput: false, dumpState: false);
        }
    }

    private void LogicComboBox_DropDownOpened(object? sender, EventArgs e)
    {
        TraceInspectorInput("LOGIC_COMBO_DROPDOWN_OPENED", sender, e);
        VM.BeginInspectorInteraction("LogicCombo", logToOutput: false, dumpState: false);
    }

    private void LogicComboBox_DropDownClosed(object? sender, EventArgs e)
    {
        TraceInspectorInput("LOGIC_COMBO_DROPDOWN_CLOSED", sender, e);
        VM.EndInspectorInteraction("LogicCombo", logToOutput: false, dumpState: false);
    }

    private void LogicEditor_GotFocus(object? sender, GotFocusEventArgs e)
    {
        TraceInspectorInput("LOGIC_EDITOR_TEXT_GOT_FOCUS", sender, e);
        VM.BeginInspectorInteraction("LogicEditorText", logToOutput: false, dumpState: false);
    }

    private void LogicEditor_LostFocus(object? sender, RoutedEventArgs e)
    {
        TraceInspectorInput("LOGIC_EDITOR_TEXT_LOST_FOCUS", sender, e);
        VM.EndInspectorInteraction("LogicEditorText", logToOutput: false, dumpState: false);
    }

    private void PropertyGridResetButton_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: PropertyGridRowViewModel row })
            return;

        VM.ResetPropertyGridProperty(row);
        RefreshFromPropertyPanel();
    }

    private void PropertyGridActionButton_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: PropertyGridRowViewModel row })
            return;

        if (row.Key == "ListBox.Refresh")
        {
            _standardListBoxRows.Clear(); RenderDesigner(); return;
        }
        if (row.Key is "Items" or StandardItemsProperties.MenuKey or "ContextMenu.Items")
        {
            OpenStandardItemsEditor(row.Key);
            return;
        }

        if (row.Key == MainWindowViewModel.SourceDataGridColumnsKey || string.Equals(row.Key, "Columns", StringComparison.OrdinalIgnoreCase))
        {
            OpenDataGridColumnEditorButton_Click(sender, e);
            return;
        }

        VM.StatusText = $"Action editor is not available for {row.Label}.";
    }

    private void SurfaceNumericTextBox_TextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_isApplyingTextChanges || sender is not TextBox textBox || textBox.Tag is not string propertyName)
            return;

        switch (propertyName)
        {
            case nameof(MainWindowViewModel.DesignWidth):
                if (TryParseDouble(textBox.Text, out var width))
                    VM.DesignWidth = Math.Max(300, width);
                break;

            case nameof(MainWindowViewModel.DesignHeight):
                if (TryParseDouble(textBox.Text, out var height))
                    VM.DesignHeight = Math.Max(200, height);
                break;

            case nameof(MainWindowViewModel.SnapStep):
                if (TryParseInt(textBox.Text, out var snap))
                    VM.SnapStep = Math.Max(1, snap);
                break;

            case nameof(MainWindowViewModel.SnapThreshold):
                if (TryParseInt(textBox.Text, out var threshold))
                    VM.SnapThreshold = Math.Clamp(threshold, 1, 40);
                break;

            case nameof(MainWindowViewModel.SurfaceLayoutSpacing):
                if (TryParseDouble(textBox.Text, out var spacing))
                    VM.SurfaceLayoutSpacing = Math.Max(0, spacing);
                break;

            case nameof(MainWindowViewModel.SurfaceLayoutColumns):
                if (TryParseInt(textBox.Text, out var columns))
                    VM.SurfaceLayoutColumns = Math.Max(1, columns);
                break;

            case nameof(MainWindowViewModel.SurfaceLayoutRows):
                if (TryParseInt(textBox.Text, out var rows))
                    VM.SurfaceLayoutRows = Math.Max(1, rows);
                break;
        }
    }

    private void AddBindingSourceButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        VM.AddBindingSource();
    }

    private void AddSqlBindingSourceButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        VM.AddSqlBindingSource();
    }

    private async void ImportBindingSourcesFromAssemblyButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        try
        {
            VM.LogWorkspace(WorkspaceLogLevel.Info, MainWindowViewModel.OutputCategoryDiagnostics, "HOST_FILE_PICKER_REQUEST", "operation=ImportBindingSourceAssembly");
            var files = await _hostServices.FilePicker.OpenFilesAsync(new DesignerOpenFilePickerOptions(
                "Импортировать BindingSource из сборки",
                new[] { AssemblyFileType }));
            var localPath = files.FirstOrDefault()?.LocalPath;
            if (string.IsNullOrWhiteSpace(localPath))
                return;

            VM.LogWorkspace(WorkspaceLogLevel.Info, MainWindowViewModel.OutputCategoryDiagnostics, "HOST_FILE_PICKER_RESULT", "operation=ImportBindingSourceAssembly; selected=true");

            VM.BeginBusy("Импортируем BindingSource", "Читаем типы из выбранной сборки и подготавливаем источники данных.");
            await Task.Delay(120);
            var importedCount = await VM.ImportBindingSourcesFromAssemblyAsync(localPath);
            VM.EndBusy();
            if (importedCount > 0)
                VM.StatusText = $"Импортировано источников: {importedCount} из {System.IO.Path.GetFileName(localPath)}";
        }
        catch (Exception ex)
        {
            VM.EndBusy();
            VM.StatusText = $"Ошибка импорта сборки: {ex.Message}";
        }
    }

    private void ShowImportedDllDetailsButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Avalonia.Controls.Control { Tag: ImportedDllInfoModel dll })
            VM.ShowImportedDllDetails(dll);
    }

    private async void CopyImportedDllPathButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Avalonia.Controls.Control { Tag: ImportedDllInfoModel dll })
            await CopyTextToClipboardAsync(dll.AssemblyPath, $"DLL path copied: {dll.FileName}");
    }

    private async void ReloadImportedDllButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Avalonia.Controls.Control { Tag: ImportedDllInfoModel dll })
        {
            try
            {
                VM.BeginBusy("Перезагружаем DLL", $"Читаем metadata из {dll.FileName}.");
                await VM.ReloadImportedDllAsync(dll);
            }
            finally
            {
                VM.EndBusy();
            }
        }
    }

    private void RemoveImportedDllButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Avalonia.Controls.Control { Tag: ImportedDllInfoModel dll })
            VM.RemoveImportedDll(dll);
    }

    private async void InstallPluginButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        try
        {
            VM.LogWorkspace(WorkspaceLogLevel.Info, MainWindowViewModel.OutputCategoryDiagnostics, "HOST_FILE_PICKER_REQUEST", "operation=InstallPlugin");
            var files = await _hostServices.FilePicker.OpenFilesAsync(new DesignerOpenFilePickerOptions(
                "Установить plugin DLL",
                new[] { AssemblyFileType }));
            var localPath = files.FirstOrDefault()?.LocalPath;
            if (string.IsNullOrWhiteSpace(localPath))
                return;

            VM.LogWorkspace(WorkspaceLogLevel.Info, MainWindowViewModel.OutputCategoryDiagnostics, "HOST_FILE_PICKER_RESULT", "operation=InstallPlugin; selected=true");

            VM.BeginBusy("Устанавливаем plugin", "Копируем DLL в папку Plugins и подключаем новые контролы к конструктору.");
            await Task.Delay(120);

            var installFolder = InstallPluginPackage(localPath);
            var loader = new PluginLoader(new TraceDesignerLogger());
            loader.LoadFromFolder(installFolder, VM.Registry);
            VM.RefreshRegistryBackedCollections();
            VM.EndBusy();

            VM.StatusText = $"Plugin установлен: {System.IO.Path.GetFileName(localPath)}";
        }
        catch (Exception ex)
        {
            VM.EndBusy();
            VM.StatusText = $"Ошибка установки plugin: {ex.Message}";
        }
    }

    private string InstallPluginPackage(string pluginAssemblyPath)
    {
        var sourceAssemblyPath = System.IO.Path.GetFullPath(pluginAssemblyPath);
        var sourceFolder = System.IO.Path.GetDirectoryName(sourceAssemblyPath)
            ?? throw new InvalidOperationException("Не удалось определить папку выбранной DLL.");

        var pluginsRoot = _hostServices.Paths.PluginDirectory;
        _hostServices.FileSystem.CreateDirectory(pluginsRoot);
        VM.LogWorkspace(WorkspaceLogLevel.Info, MainWindowViewModel.OutputCategoryDiagnostics, "HOST_PATH_RESOLVED", "path=PluginDirectory");

        var sourceFolderFull = System.IO.Path.GetFullPath(sourceFolder).TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
        var pluginsRootFull = System.IO.Path.GetFullPath(pluginsRoot).TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);

        if (sourceFolderFull.StartsWith(pluginsRootFull, StringComparison.OrdinalIgnoreCase))
            return sourceFolderFull;

        var targetFolder = System.IO.Path.Combine(pluginsRoot, System.IO.Path.GetFileNameWithoutExtension(sourceAssemblyPath));
        Directory.CreateDirectory(targetFolder);

        foreach (var file in GetPluginPackageFiles(sourceFolderFull, sourceAssemblyPath))
        {
            var destination = System.IO.Path.Combine(targetFolder, System.IO.Path.GetFileName(file));
            File.Copy(file, destination, overwrite: true);
        }

        return targetFolder;
    }

    private IEnumerable<string> GetPluginPackageFiles(string sourceFolder, string selectedAssemblyPath)
    {
        var selectedAssemblyName = System.IO.Path.GetFileNameWithoutExtension(selectedAssemblyPath);
        var isHostOutputFolder = string.Equals(
            sourceFolder.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar),
            System.IO.Path.GetFullPath(_hostServices.Paths.ApplicationBaseDirectory).TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);

        var files = Directory.GetFiles(sourceFolder)
            .Where(ShouldCopyPluginArtifact)
            .ToList();

        if (!isHostOutputFolder)
            return files;

        return files.Where(file =>
            string.Equals(System.IO.Path.GetFileNameWithoutExtension(file), selectedAssemblyName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(System.IO.Path.GetFileName(file), System.IO.Path.GetFileName(selectedAssemblyPath), StringComparison.OrdinalIgnoreCase));
    }

    private static bool ShouldCopyPluginArtifact(string filePath)
    {
        var extension = System.IO.Path.GetExtension(filePath);
        return extension.Equals(".dll", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".json", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".pdb", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".xml", StringComparison.OrdinalIgnoreCase);
    }

    private async void RefreshBindingSourceFromDatabaseButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        try
        {
            VM.BeginBusy("Подключаемся к БД", "Читаем схему таблицы и подготавливаем поля для BindingSource.");
            await Task.Delay(120);
            await VM.RefreshSelectedBindingSourceFromDatabaseAsync();
            VM.EndBusy();
        }
        catch (Exception ex)
        {
            VM.EndBusy();
            VM.StatusText = $"Ошибка подключения к БД: {ex.Message}";
        }
    }

    private void ClearBindingSourceQueryButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        VM.ClearSelectedBindingSourceQuery();
    }

    private async void RemoveBindingSourceButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var editor = VM;
        var document = editor.ActiveDocumentId;
        if (editor.SelectedBindingSource is not { } source) return;
        var dependents = editor.Controls.Where(c => c.BindingSourceId == source.Id).Select(c => c.NameOrFallback()).ToArray();
        if (dependents.Length > 0)
        {
            var remove = new Button { Content = "Удалить источник" };
            var cancel = new Button { Content = "Отмена" };
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { remove, cancel } };
            var note = new TextBlock { Text = "Компоненты потеряют ссылку на источник. Выражения Binding сохранятся.", TextWrapping = TextWrapping.Wrap };
            var items = new ListBox { ItemsSource = dependents, MaxHeight = 260 };
            var dialog = new Window
            {
                Title = "Удаление источника «" + source.Name + "»", Width = 470, SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = new StackPanel { Margin = new Thickness(18), Spacing = 10, Children = { note, items, actions } }
            };
            remove.Click += (_, _) => dialog.Close(true);
            cancel.Click += (_, _) => dialog.Close(false);
            if (!await dialog.ShowDialog<bool>(this)) return;
        }
        if (ReferenceEquals(VM, editor) && editor.ActiveDocumentId == document && ReferenceEquals(editor.SelectedBindingSource, source))
            editor.RemoveSelectedBindingSource();
    }

    private void AddBindingFieldButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        VM.AddBindingField();
    }

    private void RemoveBindingFieldButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not Button button || button.DataContext is not BindingFieldModel field)
            return;

        VM.RemoveBindingField(field);
    }

    private void SetSelectedGridColumnWidthPresetButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not Button button
            || button.DataContext is not BindingFieldModel field
            || button.Tag is not string preset
            || string.IsNullOrWhiteSpace(preset))
        {
            return;
        }

        VM.BeginUndoBatch();
        try
        {
            field.Width = preset;
            VM.StatusText = $"Ширина колонки «{field.Header}» установлена: {preset}";
        }
        finally
        {
            VM.CommitUndoBatch();
        }
    }

    private void MakeSelectedGridColumnsEqualWidthButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var columns = VM.SelectedGridColumnsForControl;
        if (columns.Count == 0)
            return;

        VM.BeginUndoBatch();
        try
        {
            foreach (var field in columns.Where(static field => field.IsVisible))
                field.Width = "*";

            VM.StatusText = "Для всех видимых колонок установлена одинаковая ширина";
        }
        finally
        {
            VM.CommitUndoBatch();
        }
    }

    private void OpenDataGridColumnEditorButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (VM.SelectedControl is { } sourceGrid && VM.IsSourceDataGrid(sourceGrid))
        {
            new DataGridColumnEditorWindow(VM, sourceGrid, VM.SourceDataGridColumnFields(sourceGrid)).Show(this);
            return;
        }
        if (VM.SelectedControl is null || !VM.CanEditDataBinding)
        {
            VM.StatusText = "Выберите DataGrid, чтобы открыть редактор колонок";
            return;
        }

        VM.TraceDocumentDebug(
            "DATA_MODE_OPEN_COLUMN_EDITOR_REQUESTED",
            $"grid={VM.SelectedControl.NameOrFallback()}; form={VM.ActiveDocumentName}; sourceKey={DataSourceIdentity.BuildKey(VM.SelectedBindingSourceForControl)}",
            toOutput: false);
        var editor = new DataGridColumnEditorWindow(
            VM,
            VM.SelectedControl,
            VM.SelectedBindingSourceForControl);
        editor.Show(this);
    }

    private async void OpenDocumentButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (UsesHostDocumentBuffer) { ReloadHostDocument(); return; }
        LogStartupEvent("COMMAND_EXECUTION_STARTED", "command=Open; scope=operation");
        try
        {
            if (!await EnsureUnsavedChangesHandledAsync())
                return;
            VM.LogWorkspace(WorkspaceLogLevel.Info, MainWindowViewModel.OutputCategoryDiagnostics, "HOST_FILE_PICKER_REQUEST", "operation=OpenDocument");
            var files = await _hostServices.FilePicker.OpenFilesAsync(new DesignerOpenFilePickerOptions(
                "Открыть документ конструктора",
                new[] { DesignerDocumentFileType }));

            var file = files.FirstOrDefault();
            if (file is null)
                return;

            await using var stream = await file.OpenReadAsync();
            using var reader = new StreamReader(stream);
            var json = await reader.ReadToEndAsync();
            var localPath = file.LocalPath ?? file.Name;
            VM.LoadDocumentJson(json, localPath);
            VM.AddOrUpdateRecentFile(localPath);
            if (TryDeleteCurrentRecoveryDraft())
                VM.AutosaveStatusText = "Черновик очищен после открытия документа.";
            VM.StatusText = $"Открыт документ: {file.Name}";
            VM.LogWorkspace(WorkspaceLogLevel.Success, MainWindowViewModel.OutputCategoryGeneral, "File opened.", localPath);
            VM.ShowWorkspaceToast(WorkspaceToastLevel.Success, "File opened", file.Name);
            VM.LogWorkspace(WorkspaceLogLevel.Info, MainWindowViewModel.OutputCategoryDiagnostics, "HOST_FILE_PICKER_RESULT", "operation=OpenDocument; selected=true");
            await SaveAppSettingsNowAsync();
        }
        catch (Exception ex)
        {
            VM.StatusText = $"Ошибка открытия: {ex.Message}";
            VM.LogWorkspace(WorkspaceLogLevel.Error, MainWindowViewModel.OutputCategoryGeneral, "Open failed.", ex.ToString());
            VM.ShowWorkspaceToast(WorkspaceToastLevel.Error, "Open failed", ex.Message, isPersistent: true);
        }
        finally { LogStartupEvent("COMMAND_EXECUTION_FINISHED", "command=Open; scope=operation"); }
    }

    private async void OpenAxamlDocumentButton_Click(object? sender, RoutedEventArgs e) => await OpenAxamlDocumentAsync(false);

    private async void OpenAxamlProjectButton_Click(object? sender, RoutedEventArgs e) => await OpenAxamlDocumentAsync(true);

    private async Task OpenAxamlDocumentAsync(bool withProject)
    {
        if (UsesHostDocumentBuffer) { ReloadHostDocument(); return; }
        if (!await EnsureUnsavedChangesHandledAsync())
            return;

        try
        {
            var session = VM.ActiveSession;
            var revision = session.Revision;
            VM.LogWorkspace(WorkspaceLogLevel.Info, MainWindowViewModel.OutputCategoryDiagnostics, "HOST_FILE_PICKER_REQUEST", "operation=OpenAxamlDocument");
            var files = await _hostServices.FilePicker.OpenFilesAsync(new DesignerOpenFilePickerOptions(
                "Открыть AXAML (Experimental)",
                new[] { AxamlDocumentFileType }));
            var file = files.FirstOrDefault();
            if (file is null)
                return;

            var source = await ReadAxamlSourceAsync(file);
            var localPath = file.LocalPath ?? file.Name;
            AxamlTypeRecognition? recognition = null;
            if (withProject)
            {
                var projects = await _hostServices.FilePicker.OpenFilesAsync(new DesignerOpenFilePickerOptions(
                    "Выберите файл проекта", new[] { DesignerFileTypeFilter.Create("Проект C#", "*.csproj") }));
                if (projects.FirstOrDefault()?.LocalPath is not { } projectPath) return;
                var outputs = await _hostServices.FilePicker.OpenFilesAsync(new DesignerOpenFilePickerOptions(
                    "Выберите DLL нужной конфигурации .NET 8", new[] { AssemblyFileType }, InitialDirectory: System.IO.Path.GetDirectoryName(projectPath)));
                if (outputs.FirstOrDefault()?.LocalPath is not { } targetPath) return;
                var context = new ProjectAssemblyContext(projectPath, targetPath, "", "", "net8.0", "obj/project.assets.json");
                recognition = await Task.Run(() =>
                {
                    var catalog = ProjectAssemblyDiscovery.Discover(context);
                    _ = catalog.ProjectControls.Count;
                    return catalog;
                });
            }
            if (_attachedViewModel == null || !ReferenceEquals(session, VM.ActiveSession) || session.Revision != revision)
                return;
            var result = new AxamlImportService().Import(source.Text, localPath, recognition: recognition);
            result.RoundTripDocument.SetTextEncoding(source.Encoding);
            VM.LoadAxamlImportedDocument(result, localPath);
            if (recognition is { Diagnostics.Count: > 0 }) VM.StatusText = recognition.Diagnostics[0];
            if (TryDeleteCurrentRecoveryDraft())
                VM.AutosaveStatusText = "Черновик очищен после открытия AXAML.";
            VM.ShowWorkspaceToast(WorkspaceToastLevel.Info, "AXAML Import — Experimental", file.Name);
            VM.LogWorkspace(WorkspaceLogLevel.Info, MainWindowViewModel.OutputCategoryDiagnostics, "HOST_FILE_PICKER_RESULT", "operation=OpenAxamlDocument; selected=true");
        }
        catch (Exception ex)
        {
            VM.StatusText = $"Ошибка AXAML Import: {ex.Message}";
            VM.LogWorkspace(WorkspaceLogLevel.Error, MainWindowViewModel.OutputCategoryDiagnostics, "AXAML_IMPORT_FAILED", ex.ToString());
            VM.ShowWorkspaceToast(WorkspaceToastLevel.Error, "AXAML Import failed", ex.Message, isPersistent: true);
        }
    }

    private async void OpenRecentFileButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (UsesHostDocumentBuffer) { ReloadHostDocument(); return; }
        if (sender is not Button { Tag: RecentFileModel recentFile })
            return;

        if (!await EnsureUnsavedChangesHandledAsync())
            return;

        if (!_hostServices.FileSystem.FileExists(recentFile.FilePath))
        {
            var unavailableWindow = new RecentFileUnavailableWindow(recentFile.FilePath);
            var decision = await unavailableWindow.ShowDialog<RecentFileUnavailableDialogResult>(this);
            if (decision == RecentFileUnavailableDialogResult.Remove)
            {
                VM.RemoveRecentFile(recentFile);
                await SaveAppSettingsNowAsync();
            }

            VM.StatusText = $"Recent file недоступен: {recentFile.FilePath}";
            return;
        }

        try
        {
            await LoadStandaloneDocumentAsync(recentFile.FilePath);
            VM.AddOrUpdateRecentFile(recentFile.FilePath);
            if (TryDeleteCurrentRecoveryDraft())
                VM.AutosaveStatusText = "Черновик очищен после открытия документа.";
            VM.StatusText = $"Открыт документ: {System.IO.Path.GetFileName(recentFile.FilePath)}";
            VM.LogWorkspace(WorkspaceLogLevel.Success, MainWindowViewModel.OutputCategoryGeneral, "Recent file opened.", recentFile.FilePath);
            VM.ShowWorkspaceToast(WorkspaceToastLevel.Success, "Recent opened", recentFile.Title);
            await SaveAppSettingsNowAsync();
        }
        catch (Exception ex)
        {
            VM.StatusText = $"Ошибка открытия recent file: {ex.Message}";
            VM.LogWorkspace(WorkspaceLogLevel.Error, MainWindowViewModel.OutputCategoryGeneral, "Recent open failed.", ex.Message);
            VM.ShowWorkspaceToast(WorkspaceToastLevel.Error, "Recent open failed", ex.Message, isPersistent: true);
        }
    }

    private async void RemoveRecentFileButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not Button { Tag: RecentFileModel recentFile })
            return;

        VM.RemoveRecentFile(recentFile);
        VM.LogWorkspace(WorkspaceLogLevel.Info, MainWindowViewModel.OutputCategoryGeneral, $"Removed recent file: {recentFile.FilePath}");
        await SaveAppSettingsNowAsync();
    }

    private async void ToggleRecentPinButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not Button { Tag: RecentFileModel recentFile })
            return;

        VM.ToggleRecentFilePinned(recentFile);
        await SaveAppSettingsNowAsync();
    }

    private async void RestoreBackupButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (UsesHostDocumentBuffer) { ReloadHostDocument(); return; }
        if (string.IsNullOrWhiteSpace(VM.CurrentDocumentPath))
        {
            VM.StatusText = "Backup доступен после сохранения документа в файл.";
            return;
        }

        var backups = _documentBackupService.ListBackups(VM.CurrentDocumentPath);
        if (backups.Count == 0)
        {
            VM.StatusText = "Для текущего документа backup ещё не создавался.";
            return;
        }

        if (!await EnsureUnsavedChangesHandledAsync())
            return;

        var dialog = new BackupRestoreWindow(VM.CurrentDocumentPath, backups);
        var backup = await dialog.ShowDialog<BackupFileModel?>(this);
        if (backup is null)
            return;

        try
        {
            var json = await File.ReadAllTextAsync(backup.FilePath);
            VM.LoadDocumentJson(json, VM.CurrentDocumentPath, markAsSaved: false);
            VM.StatusText = $"Восстановлен backup: {backup.DisplayName}";
            VM.AutosaveStatusText = "Backup открыт как несохранённое состояние.";
        }
        catch (Exception ex)
        {
            VM.StatusText = $"Ошибка восстановления backup: {ex.Message}";
        }
    }

    private async void NewDocumentButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (UsesHostDocumentBuffer) { ReloadHostDocument(); return; }
        LogStartupEvent("COMMAND_EXECUTION_STARTED", "command=New; scope=operation");
        try
        {
            if (!await EnsureUnsavedChangesHandledAsync())
                return;
            VM.NewDocumentCommand.Execute(null);
            if (TryDeleteCurrentRecoveryDraft())
                VM.AutosaveStatusText = "Черновик очищен для нового документа.";
            await SaveAppSettingsNowAsync();
        }
        catch (Exception ex)
        {
            LogStartupEvent("COMMAND_EXECUTION_FAILED", $"command=New; exception={ex}", WorkspaceLogLevel.Error);
            VM.ShowWorkspaceToast(WorkspaceToastLevel.Error, "New project failed", ex.Message, isPersistent: true);
        }
        finally { LogStartupEvent("COMMAND_EXECUTION_FINISHED", "command=New; scope=operation"); }
    }

    private async void CopyGeneratedXamlButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        VM.GenerateXamlCommand.Execute(null);
        await CopyTextToClipboardAsync(VM.GeneratedXaml, "XAML скопирован. Если в подсказке указан NuGet, установите его в новом проекте.");
    }

    private async void CopyGeneratedCSharpButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        VM.GenerateXamlCommand.Execute(null);
        await CopyTextToClipboardAsync(VM.GeneratedCSharp, "C# скопирован. Проверьте namespace формы в новом проекте.");
    }

    private async void CopyMainWindowXamlButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        await CopyExportForTargetAsync(MainWindowViewModel.ExportTargetMainWindow, copyXaml: true);
    }

    private async void CopyMainWindowCSharpButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        await CopyExportForTargetAsync(MainWindowViewModel.ExportTargetMainWindow, copyXaml: false);
    }

    private async void CopyFormWindowXamlButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        await CopyExportForTargetAsync(MainWindowViewModel.ExportTargetGeneratedWindow, copyXaml: true);
    }

    private async void CopyFormWindowCSharpButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        await CopyExportForTargetAsync(MainWindowViewModel.ExportTargetGeneratedWindow, copyXaml: false);
    }

    private async Task CopyExportForTargetAsync(string exportTarget, bool copyXaml)
    {
        VM.ExportTarget = exportTarget;
        VM.GenerateXamlCommand.Execute(null);
        var targetName = exportTarget == MainWindowViewModel.ExportTargetMainWindow
            ? "MainWindow"
            : "Form1Window";
        await CopyTextToClipboardAsync(
            copyXaml ? VM.GeneratedXaml : VM.GeneratedCSharp,
            copyXaml
                ? $"{targetName}.axaml скопирован."
                : $"{targetName}.axaml.cs скопирован.");
    }

    private async Task CopyTextToClipboardAsync(string text, string successStatus)
    {
        try
        {
            VM.LogWorkspace(WorkspaceLogLevel.Info, MainWindowViewModel.OutputCategoryDiagnostics, "HOST_CLIPBOARD_WRITE", "operation=SetText");
            await _hostServices.Clipboard.SetTextAsync(text);
            VM.StatusText = successStatus;
            _hostServices.Notifications.Publish(new DesignerNotification(
                DesignerNotificationSeverity.Success,
                "Clipboard updated",
                successStatus));
        }
        catch (Exception ex)
        {
            VM.StatusText = "Буфер обмена недоступен в этом окружении.";
            VM.LogWorkspace(WorkspaceLogLevel.Warning, MainWindowViewModel.OutputCategoryDiagnostics, "HOST_CLIPBOARD_WRITE_FAILED", ex.Message);
            _hostServices.Notifications.Publish(new DesignerNotification(
                DesignerNotificationSeverity.Warning,
                "Clipboard unavailable",
                VM.StatusText,
                ex.Message));
        }
    }

    private async void CopyInteractionTraceButton_Click(object? sender, RoutedEventArgs e)
    {
        await CopyTextToClipboardAsync(
            VM.BuildInteractionTraceText(),
            $"Interaction Trace copied: {VM.InteractionTraceEntries.Count} events.");
    }

    private Task<bool> EnsureUnsavedChangesHandledAsync() => ConfirmDocumentChangeAsync(forReload: false);

    protected async Task<bool> ConfirmDocumentChangeAsync(bool forReload)
    {
        // Showing a modal first would move focus and commit the draft before Cancel.
        if (UsesHostDocumentBuffer && !CanLeaveHostEditor()) return false;
        if (DataContext is not MainWindowViewModel || !HasChangesToConfirm())
            return true;

        var scope = CaptureDocumentSaveScope();
        var revision = scope.Session.Revision;
        var before = forReload || UsesHostDocumentBuffer ? VM.CaptureLiveDocumentSnapshot() : null;
        VM.LogWorkspace(WorkspaceLogLevel.Info, MainWindowViewModel.OutputCategoryDiagnostics, "HOST_DIALOG_REQUEST", "kind=UnsavedChanges");
        var decision = await _hostServices.Dialogs.ShowAsync(new DesignerDialogRequest(
            DesignerDialogKind.UnsavedChanges,
            "Несохраненные изменения",
            VM.CurrentDocumentDisplayName));
        VM.LogWorkspace(WorkspaceLogLevel.Info, MainWindowViewModel.OutputCategoryDiagnostics, "HOST_DIALOG_RESULT", $"kind=UnsavedChanges; result={decision}");
        if (!IsSaveWorkspaceCurrent(scope)) return false;
        if (before is not null && (!IsSaveDocumentCurrent(scope) || scope.Session.Revision != revision ||
            before != VM.CaptureLiveDocumentSnapshot()))
            return false;
        return decision switch
        {
            DesignerDialogResult.Save => await SaveCurrentDocumentAsync() && IsSaveWorkspaceCurrent(scope) && !VM.HasUnsavedWorkspaceChanges,
            DesignerDialogResult.Discard => true,
            _ => false
        };
    }

    private async void SaveDocumentButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        await SaveCurrentDocumentAsync();
    }

    private async void SaveDocumentAsButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (UsesHostDocumentBuffer) { await SaveHostDocumentAsAsync(); return; }
        if (VM.IsAxamlRoundTripDocument)
            await SaveAxamlDocumentAsAsync();
        else
            await SaveDocumentAsAsync();
    }

    private async Task<bool> SaveCurrentDocumentAsync()
    {
        if (UsesHostDocumentBuffer)
            return await ApplyHostDocumentAsync();
        if (VM.IsAxamlRoundTripDocument)
        {
            if (string.IsNullOrWhiteSpace(VM.CurrentDocumentPath))
                return await SaveAxamlDocumentAsAsync();

            return await SaveAxamlDocumentToPathAsync(VM.CurrentDocumentPath);
        }

        if (string.IsNullOrWhiteSpace(VM.CurrentDocumentPath))
            return await SaveDocumentAsAsync();

        return await SaveDocumentToPathAsync(VM.CurrentDocumentPath);
    }

    private async Task<bool> SaveDocumentAsAsync()
    {
        try
        {
            VM.LogWorkspace(WorkspaceLogLevel.Info, MainWindowViewModel.OutputCategoryDiagnostics, "HOST_FILE_PICKER_REQUEST", "operation=SaveDocument");
            var file = await _hostServices.FilePicker.SaveFileAsync(new DesignerSaveFilePickerOptions(
                "Сохранить документ конструктора",
                string.IsNullOrWhiteSpace(VM.CurrentDocumentPath)
                    ? "form-designer.formdesigner.json"
                    : System.IO.Path.GetFileName(VM.CurrentDocumentPath),
                "json",
                new[] { DesignerDocumentFileType }));

            if (file is null)
                return false;

            VM.LogWorkspace(WorkspaceLogLevel.Info, MainWindowViewModel.OutputCategoryDiagnostics, "HOST_FILE_PICKER_RESULT", "operation=SaveDocument; selected=true");
            return await SaveDocumentToHostFileAsync(file);
        }
        catch (Exception ex)
        {
            VM.StatusText = $"Ошибка сохранения: {ex.Message}";
            return false;
        }
    }

    private async Task<bool> SaveAxamlDocumentAsAsync()
    {
        try
        {
            VM.LogWorkspace(WorkspaceLogLevel.Info, MainWindowViewModel.OutputCategoryDiagnostics, "HOST_FILE_PICKER_REQUEST", "operation=SaveAxamlDocument");
            var file = await _hostServices.FilePicker.SaveFileAsync(new DesignerSaveFilePickerOptions(
                "Сохранить AXAML (Experimental)",
                string.IsNullOrWhiteSpace(VM.CurrentDocumentPath) ? "MainWindow.axaml" : System.IO.Path.GetFileName(VM.CurrentDocumentPath),
                "axaml",
                new[] { AxamlDocumentFileType }));
            if (file is null)
                return false;

            VM.LogWorkspace(WorkspaceLogLevel.Info, MainWindowViewModel.OutputCategoryDiagnostics, "HOST_FILE_PICKER_RESULT", "operation=SaveAxamlDocument; selected=true");
            return await SaveAxamlDocumentToHostFileAsync(file);
        }
        catch (Exception ex)
        {
            VM.StatusText = $"Ошибка сохранения AXAML: {ex.Message}";
            return false;
        }
    }

    private async Task<bool> SaveAxamlDocumentToPathAsync(string path)
    {
        if (!BeginDocumentSave()) return false;
        try
        {
            var scope = CaptureDocumentSaveScope();
            var document = VM.CreatePreviewDocumentSnapshot();
            var snapshot = VM.ActiveSession.CurrentSnapshot;
            var encoding = VM.GetActiveAxamlTextEncoding();
            var currentText = _hostServices.FileSystem.FileExists(path)
                ? await _hostServices.FileSystem.ReadAllTextAsync(path)
                : null;
            if (!IsSaveDocumentCurrent(scope))
            { VM.StatusText = "Документ изменился во время чтения AXAML. Сохранение отменено; файл не изменён."; return false; }
            var patch = VM.CreateAxamlSnapshotPatch(document, currentText);
            if (patch.ExternalChangeDetected)
            {
                VM.StatusText = "AXAML был изменён вне Designer. Сохранение отменено: перезагрузите файл или сравните изменения.";
                VM.LogWorkspace(WorkspaceLogLevel.Warning, MainWindowViewModel.OutputCategoryDiagnostics, "AXAML_EXTERNAL_CHANGE_DETECTED", path);
                VM.ShowWorkspaceToast(WorkspaceToastLevel.Warning, "AXAML changed externally", "Сохранение отменено. Откройте файл повторно и сравните изменения.", isPersistent: true);
                return false;
            }
            if (!patch.CanApply)
                throw new InvalidOperationException("Designer не может безопасно применить AXAML patch.");

            var backup = await _documentBackupService.TryCreateBackupAsync(path);
            if (!IsSaveDocumentCurrent(scope))
            { VM.StatusText = "Активный AXAML изменился. Сохранение отменено; исходный файл не изменён."; return false; }
            await _hostServices.FileSystem.WriteAllTextAtomicallyAsync(path, patch.PatchedText, encoding);
            if (IsSaveDocumentCurrent(scope))
            {
                VM.MarkAxamlRoundTripSaved(path, patch.PatchedText, snapshot);
                if (CanClearSavedDraft()) TryDeleteCurrentRecoveryDraft();
                VM.AutosaveStatusText = backup is null ? "Записана выбранная ревизия AXAML." : $"AXAML сохранён. Backup: {backup.DisplayName}";
            }
            VM.LogWorkspace(WorkspaceLogLevel.Success, MainWindowViewModel.OutputCategoryDiagnostics, "AXAML_PATCH_APPLIED", $"path={path}; edits={patch.Edits.Count}");
            VM.ShowWorkspaceToast(WorkspaceToastLevel.Success, "AXAML saved", System.IO.Path.GetFileName(path));
            await SaveAppSettingsNowAsync();
            return true;
        }
        catch (Exception ex)
        {
            VM.StatusText = $"Ошибка сохранения AXAML: {ex.Message}";
            VM.LogWorkspace(WorkspaceLogLevel.Error, MainWindowViewModel.OutputCategoryDiagnostics, "AXAML_SAVE_FAILED", ex.ToString());
            VM.ShowWorkspaceToast(WorkspaceToastLevel.Error, "AXAML save failed", ex.Message, isPersistent: true);
            return false;
        }
        finally { _documentSaveInProgress = false; }
    }

    private async Task<bool> SaveAxamlDocumentToHostFileAsync(IDesignerHostFile file)
    {
        if (!string.IsNullOrWhiteSpace(file.LocalPath))
            return await SaveAxamlDocumentToPathAsync(file.LocalPath);

        if (!BeginDocumentSave()) return false;
        try
        {
            var scope = CaptureDocumentSaveScope();
            var encoding = VM.GetActiveAxamlTextEncoding();
            var patch = VM.CreateActiveAxamlPatch();
            var snapshot = VM.ActiveSession.CurrentSnapshot;
            if (!patch.CanApply)
                throw new InvalidOperationException("Designer не может безопасно применить AXAML patch.");

            await using var stream = await file.OpenWriteAsync();
            if (stream.CanSeek)
            {
                stream.SetLength(0);
                stream.Seek(0, SeekOrigin.Begin);
            }

            await using var writer = new StreamWriter(stream, encoding, leaveOpen: false);
            await writer.WriteAsync(patch.PatchedText);
            await writer.FlushAsync();
            if (IsSaveDocumentCurrent(scope)) VM.MarkAxamlRoundTripSaved(file.Name, patch.PatchedText, snapshot);
            VM.ShowWorkspaceToast(WorkspaceToastLevel.Success, "AXAML saved", file.Name);
            return true;
        }
        catch (Exception ex)
        {
            VM.StatusText = $"Ошибка сохранения AXAML: {ex.Message}";
            VM.LogWorkspace(WorkspaceLogLevel.Error, MainWindowViewModel.OutputCategoryDiagnostics, "AXAML_SAVE_FAILED", ex.ToString());
            return false;
        }
        finally { _documentSaveInProgress = false; }
    }

    private static async Task<(string Text, Encoding Encoding)> ReadAxamlSourceAsync(IDesignerHostFile file)
    {
        await using var stream = await file.OpenReadAsync();
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var text = await reader.ReadToEndAsync();
        return (text, reader.CurrentEncoding);
    }

    private async Task<bool> SaveDocumentToPathAsync(string path)
    {
        if (!BeginDocumentSave()) return false;
        try
        {
            var scope = CaptureDocumentSaveScope();
            var json = VM.ExportDocumentJson();
            var backup = await _documentBackupService.TryCreateBackupAsync(path);
            await _hostServices.FileSystem.WriteAllTextAtomicallyAsync(path, json);
            if (IsSaveWorkspaceCurrent(scope))
            {
                _pendingAutosave?.Cancel();
                VM.MarkWorkspaceSaved(path, json);
                VM.AddOrUpdateRecentFile(path);
                if (CanClearSavedDraft()) TryDeleteCurrentRecoveryDraft();
                VM.AutosaveStatusText = backup is null ? "Записана выбранная ревизия проекта." : $"Проект сохранён. Backup: {backup.DisplayName}";
            }
            VM.LogWorkspace(WorkspaceLogLevel.Success, MainWindowViewModel.OutputCategoryGeneral, "File saved.", path);
            VM.ShowWorkspaceToast(WorkspaceToastLevel.Success, "File saved", System.IO.Path.GetFileName(path));
            await SaveAppSettingsNowAsync();
            return true;
        }
        catch (Exception ex)
        {
            VM.StatusText = $"Ошибка сохранения: {ex.Message}";
            VM.LogWorkspace(WorkspaceLogLevel.Error, MainWindowViewModel.OutputCategoryGeneral, "Save failed.", ex.Message);
            VM.ShowWorkspaceToast(WorkspaceToastLevel.Error, "Save failed", ex.Message, isPersistent: true);
            return false;
        }
        finally { _documentSaveInProgress = false; }
    }

    private async Task<bool> SaveDocumentToHostFileAsync(IDesignerHostFile file)
    {
        if (!string.IsNullOrWhiteSpace(file.LocalPath)) return await SaveDocumentToPathAsync(file.LocalPath);
        if (!BeginDocumentSave()) return false;
        try
        {
            var scope = CaptureDocumentSaveScope();
            var json = VM.ExportDocumentJson();

            await using var stream = await file.OpenWriteAsync();
            if (stream.CanSeek)
            {
                stream.SetLength(0);
                stream.Seek(0, SeekOrigin.Begin);
            }

            using var writer = new StreamWriter(stream);
            await writer.WriteAsync(json);
            await writer.FlushAsync();

            if (IsSaveWorkspaceCurrent(scope))
            {
                _pendingAutosave?.Cancel();
                VM.MarkWorkspaceSaved(file.Name, json);
                if (CanClearSavedDraft()) TryDeleteCurrentRecoveryDraft();
                VM.AutosaveStatusText = "Записана выбранная ревизия проекта.";
            }
            VM.LogWorkspace(WorkspaceLogLevel.Success, MainWindowViewModel.OutputCategoryGeneral, "File saved.", file.Name);
            VM.ShowWorkspaceToast(WorkspaceToastLevel.Success, "File saved", file.Name);
            await SaveAppSettingsNowAsync();
            return true;
        }
        catch (Exception ex)
        {
            VM.StatusText = $"Ошибка сохранения: {ex.Message}";
            VM.LogWorkspace(WorkspaceLogLevel.Error, MainWindowViewModel.OutputCategoryGeneral, "Save failed.", ex.Message);
            VM.ShowWorkspaceToast(WorkspaceToastLevel.Error, "Save failed", ex.Message, isPersistent: true);
            return false;
        }
        finally { _documentSaveInProgress = false; }
    }

    private async void BrowseImageButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (!GetSelectionTargets(nameof(DesignControlModel.ImageSource)).Any())
            return;

        var selectedPath = await PickImagePathAsync();
        if (string.IsNullOrWhiteSpace(selectedPath))
            return;

        ApplyStringPropertyToSelection(nameof(DesignControlModel.ImageSource), selectedPath);
        VM.StatusText = $"Выбрано изображение: {System.IO.Path.GetFileName(selectedPath)}";
    }

    private async void OpenColorPickerButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string propertyName)
            return;

        // Все цветовые кнопки работают через один обработчик:
        // имя редактируемого свойства передается в Tag самой кнопки.
        if (propertyName != nameof(MainWindowViewModel.SurfaceBackground) && VM.SelectedControl is null)
            return;

        var initialValue = GetCurrentColorValue(propertyName);
        if (string.IsNullOrWhiteSpace(initialValue))
            return;

        var selectedColor = await ShowColorPickerFlyoutAsync(button, propertyName, initialValue);
        if (string.IsNullOrWhiteSpace(selectedColor))
            return;

        ApplyColorValue(propertyName, selectedColor);
        RefreshFromPropertyPanel();
    }

    private void ApplyColorPresetButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        // Color presets are hidden in the current UI; the handler remains only for legacy XAML compatibility.
    }

    private void ApplySurfaceVisualPresetButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        // Surface presets are hidden in the current UI; the handler remains only for legacy XAML compatibility.
    }

    private void ApplyControlVisualPresetButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (VM.SelectedControl is null || sender is not Button button || button.Tag is not string tag)
            return;

        var parts = tag.Split(':', 2, StringSplitOptions.TrimEntries);
        if (parts.Length != 2)
            return;

        var controlType = parts[0];
        var presetKey = parts[1];
        var targets = GetSelectedControlsByType(controlType);
        if (targets.Count == 0)
            return;

        foreach (var control in targets)
        {
            switch (controlType)
            {
                case "Button":
                    ApplyButtonVisualPreset(control, presetKey);
                    break;

                case "DataGrid":
                    ApplyDataGridVisualPreset(control, presetKey);
                    break;
            }
        }

        VM.StatusText = targets.Count == 1
            ? $"Применен пресет {button.Content} к {targets[0].Name}"
            : $"Применен пресет {button.Content} к элементам: {targets.Count}";
    }

    private IReadOnlyList<DesignControlModel> GetSelectedControlsByType(string controlType)
    {
        var selected = VM.GetSelectedControls()
            .Where(control => string.Equals(control.Type, controlType, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (selected.Count > 0)
            return selected;

        return VM.SelectedControl is not null && string.Equals(VM.SelectedControl.Type, controlType, StringComparison.OrdinalIgnoreCase)
            ? new[] { VM.SelectedControl }
            : Array.Empty<DesignControlModel>();
    }

    private static void ApplyButtonVisualPreset(DesignControlModel control, string presetKey)
    {
        control.FontWeight = "SemiBold";
        control.Padding = Math.Max(10, control.Padding);
        control.BorderThickness = Math.Max(1, control.BorderThickness);

        switch (presetKey)
        {
            case "Classic":
                control.Background = "#2563EB";
                control.Foreground = "#FFFFFF";
                control.BorderBrush = "#1D4ED8";
                control.CornerRadius = 8;
                break;

            case "DeepBlue":
                control.Background = "#153E75";
                control.Foreground = "#F8FAFC";
                control.BorderBrush = "#60A5FA";
                control.CornerRadius = 12;
                break;

            case "Glass":
                control.Background = "linear-gradient(135deg, #FFFFFF 0%, #DBEAFE 56%, #93C5FD 100%)";
                control.Foreground = "#0F172A";
                control.BorderBrush = "#BFDBFE";
                control.CornerRadius = 14;
                break;

            case "Night":
                control.Background = "#1E293B";
                control.Foreground = "#F8FAFC";
                control.BorderBrush = "#475569";
                control.CornerRadius = 10;
                break;

            case "Emerald":
                control.Background = "#0F766E";
                control.Foreground = "#ECFEFF";
                control.BorderBrush = "#14B8A6";
                control.CornerRadius = 12;
                break;
        }
    }

    private static void ApplyDataGridVisualPreset(DesignControlModel control, string presetKey)
    {
        control.BorderThickness = Math.Max(1, control.BorderThickness);
        control.DataGridShowHeader = true;
        control.DataGridRowFontWeight = "Normal";
        control.DataGridHeaderFontWeight = "SemiBold";

        switch (presetKey)
        {
            case "Classic":
                control.Background = "#FFFFFF";
                control.Foreground = "#0F172A";
                control.BorderBrush = "#94A3B8";
                control.DataGridGlowColor = "#94A3B8";
                control.DataGridHeaderBackground = "#E2E8F0";
                control.DataGridHeaderForeground = "#0F172A";
                control.DataGridRowForeground = "#0F172A";
                control.DataGridHoverRowBackground = "#F1F5F9";
                control.DataGridSelectedRowBackground = "#CBD5E1";
                control.DataGridSelectedRowForeground = "#0F172A";
                control.DataGridGridLineBrush = "#CBD5E1";
                control.DataGridOuterBorderBrush = "#94A3B8";
                control.DataGridRowBackground = "#FFFFFF";
                control.DataGridAlternateRowBackground = "#F8FAFC";
                control.DataGridShowAlternatingRows = true;
                control.DataGridShowRowLines = true;
                control.DataGridShowColumnLines = true;
                control.DataGridHeaderHeight = 40;
                control.DataGridRowHeight = 32;
                control.DataGridCellPadding = 10;
                control.DataGridHeaderFontSize = 13;
                control.DataGridRowFontSize = 13;
                control.CornerRadius = 8;
                break;

            case "GlowLight":
            case "LightBlue":
                control.Background = "#EFF6FF";
                control.Foreground = "#0F172A";
                control.BorderBrush = "#3B82F6";
                control.DataGridGlowColor = "#3B82F6";
                control.DataGridHeaderBackground = "#DBEAFE";
                control.DataGridHeaderForeground = "#1E3A8A";
                control.DataGridRowForeground = "#0F172A";
                control.DataGridHoverRowBackground = "#E0F2FE";
                control.DataGridSelectedRowBackground = "#BFDBFE";
                control.DataGridSelectedRowForeground = "#0F172A";
                control.DataGridGridLineBrush = "#BFDBFE";
                control.DataGridOuterBorderBrush = "#3B82F6";
                control.DataGridRowBackground = "#FFFFFF";
                control.DataGridAlternateRowBackground = "#F8FBFF";
                control.DataGridShowAlternatingRows = true;
                control.DataGridShowRowLines = true;
                control.DataGridShowColumnLines = true;
                control.DataGridHeaderHeight = 44;
                control.DataGridRowHeight = 36;
                control.DataGridCellPadding = 12;
                control.DataGridHeaderFontSize = 13;
                control.DataGridRowFontSize = 13;
                control.CornerRadius = 16;
                break;

            case "GlowDark":
            case "DarkHeader":
                control.Background = "#FFFFFF";
                control.Foreground = "#0F172A";
                control.BorderBrush = "#1E293B";
                control.DataGridGlowColor = "#38BDF8";
                control.DataGridHeaderBackground = "#0F172A";
                control.DataGridHeaderForeground = "#F8FAFC";
                control.DataGridRowForeground = "#0F172A";
                control.DataGridHoverRowBackground = "#EFF6FF";
                control.DataGridSelectedRowBackground = "#DBEAFE";
                control.DataGridSelectedRowForeground = "#0F172A";
                control.DataGridGridLineBrush = "#CBD5E1";
                control.DataGridOuterBorderBrush = "#1E293B";
                control.DataGridRowBackground = "#FFFFFF";
                control.DataGridAlternateRowBackground = "#F8FAFC";
                control.DataGridShowAlternatingRows = true;
                control.DataGridShowRowLines = true;
                control.DataGridShowColumnLines = true;
                control.DataGridHeaderHeight = 44;
                control.DataGridRowHeight = 34;
                control.DataGridCellPadding = 12;
                control.DataGridHeaderFontSize = 13;
                control.DataGridRowFontSize = 13;
                control.CornerRadius = 12;
                break;

            case "Compact":
                control.Background = "#FFFFFF";
                control.Foreground = "#0F172A";
                control.BorderBrush = "#CBD5E1";
                control.DataGridGlowColor = "#64748B";
                control.DataGridHeaderBackground = "#F1F5F9";
                control.DataGridHeaderForeground = "#0F172A";
                control.DataGridRowForeground = "#0F172A";
                control.DataGridHoverRowBackground = "#F8FAFC";
                control.DataGridSelectedRowBackground = "#E0F2FE";
                control.DataGridSelectedRowForeground = "#0F172A";
                control.DataGridGridLineBrush = "#E2E8F0";
                control.DataGridOuterBorderBrush = "#CBD5E1";
                control.DataGridRowBackground = "#FFFFFF";
                control.DataGridAlternateRowBackground = "#FFFFFF";
                control.DataGridShowAlternatingRows = false;
                control.DataGridShowRowLines = true;
                control.DataGridShowColumnLines = true;
                control.DataGridHeaderHeight = 32;
                control.DataGridRowHeight = 26;
                control.DataGridCellPadding = 6;
                control.DataGridHeaderFontSize = 12;
                control.DataGridRowFontSize = 12;
                control.CornerRadius = 6;
                break;

            case "Comfortable":
                control.Background = "#F8FAFF";
                control.Foreground = "#1E1B4B";
                control.BorderBrush = "#818CF8";
                control.DataGridGlowColor = "#818CF8";
                control.DataGridHeaderBackground = "#EEF2FF";
                control.DataGridHeaderForeground = "#312E81";
                control.DataGridRowForeground = "#1E1B4B";
                control.DataGridHoverRowBackground = "#E0E7FF";
                control.DataGridSelectedRowBackground = "#C7D2FE";
                control.DataGridSelectedRowForeground = "#1E1B4B";
                control.DataGridGridLineBrush = "#DDE6F5";
                control.DataGridOuterBorderBrush = "#818CF8";
                control.DataGridRowBackground = "#FFFFFF";
                control.DataGridAlternateRowBackground = "#F8FAFF";
                control.DataGridShowAlternatingRows = true;
                control.DataGridShowRowLines = true;
                control.DataGridShowColumnLines = true;
                control.DataGridHeaderHeight = 52;
                control.DataGridRowHeight = 44;
                control.DataGridCellPadding = 16;
                control.DataGridHeaderFontSize = 14;
                control.DataGridRowFontSize = 14;
                control.CornerRadius = 18;
                break;

            case "Enterprise":
                control.Background = "#F8FAFC";
                control.Foreground = "#0F172A";
                control.BorderBrush = "#475569";
                control.DataGridGlowColor = "#2563EB";
                control.DataGridHeaderBackground = "#334155";
                control.DataGridHeaderForeground = "#F8FAFC";
                control.DataGridRowForeground = "#0F172A";
                control.DataGridHoverRowBackground = "#E2E8F0";
                control.DataGridSelectedRowBackground = "#CBD5E1";
                control.DataGridSelectedRowForeground = "#0F172A";
                control.DataGridGridLineBrush = "#94A3B8";
                control.DataGridOuterBorderBrush = "#475569";
                control.DataGridRowBackground = "#FFFFFF";
                control.DataGridAlternateRowBackground = "#F1F5F9";
                control.DataGridShowAlternatingRows = true;
                control.DataGridShowRowLines = true;
                control.DataGridShowColumnLines = true;
                control.DataGridHeaderHeight = 42;
                control.DataGridRowHeight = 34;
                control.DataGridCellPadding = 10;
                control.DataGridHeaderFontSize = 13;
                control.DataGridRowFontSize = 13;
                control.CornerRadius = 4;
                break;

            case "Minimal":
                control.Background = "#FFFFFF";
                control.Foreground = "#111827";
                control.BorderBrush = "#E5E7EB";
                control.DataGridGlowColor = "#94A3B8";
                control.DataGridHeaderBackground = "#FFFFFF";
                control.DataGridHeaderForeground = "#334155";
                control.DataGridRowForeground = "#111827";
                control.DataGridHoverRowBackground = "#FAFAFA";
                control.DataGridSelectedRowBackground = "#EEF2FF";
                control.DataGridSelectedRowForeground = "#111827";
                control.DataGridGridLineBrush = "#EEF2F7";
                control.DataGridOuterBorderBrush = "#E5E7EB";
                control.DataGridRowBackground = "#FFFFFF";
                control.DataGridAlternateRowBackground = "#FFFFFF";
                control.DataGridShowAlternatingRows = false;
                control.DataGridShowRowLines = true;
                control.DataGridShowColumnLines = false;
                control.DataGridHeaderHeight = 38;
                control.DataGridRowHeight = 34;
                control.DataGridCellPadding = 10;
                control.DataGridHeaderFontSize = 12;
                control.DataGridRowFontSize = 13;
                control.CornerRadius = 8;
                break;
        }
    }

    private void ApplySampleImageButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (GetSelectionTargets(nameof(DesignControlModel.ImageSource)).Count == 0)
            return;

        ApplyStringPropertyToSelection(nameof(DesignControlModel.ImageSource), "avares://FormDesigner/Assets/avalonia-logo.ico");
    }
}


