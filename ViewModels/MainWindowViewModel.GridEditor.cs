using Avalonia.Controls;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FormDesigner.DesignerSystem.AxamlRoundTrip;
using FormDesigner.Models;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace FormDesigner.ViewModels;

public partial class MainWindowViewModel
{
    public IReadOnlyDictionary<string, AxamlLayoutProjection.GridMeasurement> NativeGridMeasurements { get; set; }
        = new Dictionary<string, AxamlLayoutProjection.GridMeasurement>();
    public ObservableCollection<string> GridLengthKinds { get; } = new() { "Auto", "Star", "Pixel" };
    public bool CanEditGridRows => CanEditGridAxis(true, GetActiveLayoutHost());
    public bool CanEditGridColumns => CanEditGridAxis(false, GetActiveLayoutHost());
    public bool CanEditGridDefinitions => CanEditGridRows || CanEditGridColumns;
    public bool IsGridDefinitionReadOnly => IsAxamlRoundTripDocument && (!CanEditGridRows || !CanEditGridColumns);
    public string ActiveGridEditorId => GetActiveLayoutHost()?.Id ?? "";
    internal bool TryGetGridEditorMeasurement(string id, out AxamlLayoutProjection.GridMeasurement grid)
    {
        if (UsesNativeLayout) return NativeGridMeasurements.TryGetValue(id, out grid!);
        grid = null!;
        return _activeAxamlRoundTripDocument?.MeasuredGridTracks.TryGetValue(id, out grid!) == true
            && AxamlLayoutBounds.TryGetValue(id, out var bounds) && bounds.Width > 0 && bounds.Height > 0;
    }
    public bool HasPendingGridRemoval => _pendingGridRemoval is not null;
    [ObservableProperty] private string gridRemovalWarning = "";
    [ObservableProperty] private bool selectedGridTrackIsRow = true;
    [ObservableProperty] private bool showGridEditorGuides = true;
    partial void OnSelectedLayoutGridRowChanged(LayoutDefinitionEditorItem? value) { if (!_isSyncingLayoutDefinitionEditor && value is not null) SelectedGridTrackIsRow = true; }
    partial void OnSelectedLayoutGridColumnChanged(LayoutDefinitionEditorItem? value) { if (!_isSyncingLayoutDefinitionEditor && value is not null) SelectedGridTrackIsRow = false; }
    private string _gridEditorContext = "";
    private GridRemoval? _pendingGridRemoval;
    private GridTrackResize? _gridTrackResize;
    private sealed record GridRemoval(string Context, bool Rows, int Index, string Signature);
    private sealed record GridTrackResize(string Context, bool Rows, int Index, string Original,
        List<LayoutDefinitionToken> Definitions, double FirstSize, double SecondSize)
    {
        public List<LayoutDefinitionToken> Preview { get; set; } = Definitions.ToList();
    }
    private string GridEditorContext => DocumentSessionId + ":" + ActiveGridEditorId;

    private void ResetGridEditorTransientState()
    {
        CancelGridTrackRemoval(); FinishGridTrackResize(false); _gridEditorContext = "";
        NativeGridMeasurements = new Dictionary<string, AxamlLayoutProjection.GridMeasurement>();
        NativeGridMeasurementKey = "";
        NativeContainerMeasurements = new Dictionary<string, AxamlLayoutProjection.ContainerMeasurement>();
        NativeVisualHits = Array.Empty<AxamlLayoutProjection.LayoutVisualHit>();
        _nativeContainerGeometry = new Dictionary<string, string>();
        _nativeContainerDropKeys = new Dictionary<string, string>(); _nativeGeometryFingerprint = "";
    }

    internal void BeginGridEditorUndoBatch()
    {
        using var profileStage=FormDesigner.Services.LayoutDropProfile.Stage("CreateUndoTransaction");
        // Explicit structure/definition commands must not coalesce with earlier typing.
        if (_undoBatchDepth == 0) RegisterHistorySnapshot();
        _lastHistoryMutationUtc = DateTime.MinValue;
        BeginUndoBatch();
    }
    internal void CommitGridEditorUndoBatch()
    {
        CommitUndoBatch();
        if (_undoBatchDepth == 0) _lastHistoryMutationUtc = DateTime.MinValue;
    }

    private bool CanEditGridAxis(bool rows, DesignControlModel? host)
    {
        if (_activeAxamlRoundTripDocument is not { } source) return true;
        if (!source.CapabilityReport.CanSafelyPatch || HasMultipleSelection || host is null || host.IsLocked
            || !source.SourceMap.TryGet(host.Id, out var reference)
            || AxamlTypeRecognition.FrameworkType(reference.Element.NamespaceUri, reference.Element.LocalName) != typeof(Grid))
            return false;
        var key = rows ? nameof(host.GridRowDefinitions) : nameof(host.GridColumnDefinitions);
        var sourceName = rows ? "RowDefinitions" : "ColumnDefinitions";
        return CanWriteGridSourceAttribute(reference.Element, sourceName)
            && reference.Capability.CanEditProperty(key) && !reference.ExpressionValues.ContainsKey(key);
    }

    private static bool CanWriteGridSourceAttribute(AxamlElementSyntax element, string name)
    {
        var defaultNamespace = AxamlStructuralPolicy.Namespaces(element).GetValueOrDefault("xmlns", "");
        return defaultNamespace is "" or AxamlTypeRecognition.FrameworkUri
            && !element.Attributes.Any(attribute => attribute.Name.Contains(':')
                && AxamlSyntaxDocument.GetLocalName(attribute.Name) == name);
    }

    private bool EnsureGridEditable(bool rows, DesignControlModel? host)
    {
        if (CanEditGridAxis(rows, host)) return true;
        StatusText = "Эту ось Grid можно редактировать при однозначном локальном списке Auto, Pixel или Star. Property elements и выражения сохраняются в AXAML.";
        return false;
    }

    public void SelectGridTrack(bool rows, int index)
    {
        SelectedGridTrackIsRow = rows;
        if (rows) SelectedLayoutGridRow = LayoutGridRows.ElementAtOrDefault(index);
        else SelectedLayoutGridColumn = LayoutGridColumns.ElementAtOrDefault(index);
    }

    [RelayCommand] private void InsertGridRowBefore() => InsertGridTrack(true, SelectedLayoutGridRow?.Index ?? 0);
    [RelayCommand] private void InsertGridRowAfter() => InsertGridTrack(true, (SelectedLayoutGridRow?.Index ?? 0) + 1);
    [RelayCommand] private void InsertGridColumnBefore() => InsertGridTrack(false, SelectedLayoutGridColumn?.Index ?? 0);
    [RelayCommand] private void InsertGridColumnAfter() => InsertGridTrack(false, (SelectedLayoutGridColumn?.Index ?? 0) + 1);

    public void InsertGridTrack(bool rows, int index)
    {
        if (!EnsureGridEditable(rows, GetActiveLayoutHost())) return;
        CancelGridTrackRemoval();
        if (MutateGridDefinitions(rows, definitions =>
        {
            index = Math.Clamp(index, 0, definitions.Count);
            definitions.Insert(index, LayoutDefinitionToken.Star(1));
        }, (range, _) => range.Start >= index ? range with { Start = range.Start + 1 }
            : range.Start + range.Span > index ? range with { Span = range.Span + 1 } : range))
            SelectGridTrack(rows, index);
    }

    private string GridRemovalSignature(bool rows) => GetActiveLayoutMode() + ":" + CountGridDefinitions(rows ? GetActiveLayoutRows() : GetActiveLayoutColumns(), rows ? GetActiveGridRowDefinitions() : GetActiveGridColumnDefinitions()) + ":" + (rows ? GetActiveGridRowDefinitions() : GetActiveGridColumnDefinitions())
        + ":" + string.Join(";", GetActiveLayoutChildren().Select(c => $"{c.Id}:{(rows ? c.GridRow : c.GridColumn)}:{(rows ? c.GridRowSpan : c.GridColumnSpan)}"));

    private void RequestGridTrackRemoval(bool rows, LayoutDefinitionEditorItem? item)
    {
        if (item is null || !EnsureGridEditable(rows, GetActiveLayoutHost())) return;
        var definitions = ReadGridTracks(rows);
        if (definitions.Count <= 1) { StatusText = "Последнюю строку или колонку удалить нельзя: Grid сохраняет ячейку 0/0."; return; }
        var index = Math.Clamp(item.Index, 0, definitions.Count - 1);
        var occupied = GetActiveLayoutChildren().Count(c =>
        {
            var start = Math.Clamp(rows ? c.GridRow : c.GridColumn, 0, definitions.Count - 1);
            var span = Math.Max(1, rows ? c.GridRowSpan : c.GridColumnSpan);
            return start <= index && start + span > index;
        });
        if (occupied == 0) { RemoveGridTrack(rows, index); return; }
        _pendingGridRemoval = new(GridEditorContext, rows, index, GridRemovalSignature(rows));
        GridRemovalWarning = $"{(rows ? "Строка" : "Колонка")} {index} затрагивает элементов: {occupied}. Перенести их в следующую ячейку (для последней — в предыдущую), уменьшить spans и удалить definition? Контролы будут сохранены.";
        OnPropertyChanged(nameof(HasPendingGridRemoval));
        StatusText = "Удаление требует выбора: перенести контролы или отменить. См. Grid Editor.";
    }

    [RelayCommand]
    private void ConfirmGridTrackRemoval()
    {
        var pending = _pendingGridRemoval;
        CancelGridTrackRemoval();
        if (pending is null || !EnsureGridEditable(pending.Rows, GetActiveLayoutHost())) return;
        if (pending.Context != GridEditorContext || pending.Signature != GridRemovalSignature(pending.Rows))
        { StatusText = "Структура Grid изменилась. Повторите удаление для актуальной строки или колонки."; return; }
        RemoveGridTrack(pending.Rows, pending.Index);
    }

    [RelayCommand]
    private void CancelGridTrackRemoval()
    {
        _pendingGridRemoval = null; GridRemovalWarning = "";
        OnPropertyChanged(nameof(HasPendingGridRemoval));
    }

    private void RemoveGridTrack(bool rows, int index)
    {
        CancelGridTrackRemoval();
        if (MutateGridDefinitions(rows, definitions => definitions.RemoveAt(index), (range, count) =>
        {
            var start = Math.Clamp(range.Start > index ? range.Start - 1 : range.Start, 0, count - 1);
            var span = range.Start <= index && range.Start + range.Span > index ? range.Span - 1 : range.Span;
            return range with { Start = start, Span = Math.Clamp(span, 1, count - start) };
        }))
            SelectGridTrack(rows, Math.Max(0, index - 1));
    }

    private static void SetGridRange(DesignControlModel child, bool rows, int start, int span)
    {
        if (rows) { child.GridRow = start; child.GridRowSpan = span; }
        else { child.GridColumn = start; child.GridColumnSpan = span; }
    }

    private readonly record struct GridRange(string Id, int Start, int Span);

    private List<LayoutDefinitionToken> ReadGridTracks(bool rows) => ParseLayoutDefinitions(
        rows ? GetActiveGridRowDefinitions() : GetActiveGridColumnDefinitions(),
        IsAxamlRoundTripDocument ? 1 : rows ? GetActiveLayoutRows() : GetActiveLayoutColumns(),
        UsesNativeLayout || IsAxamlRoundTripDocument);

    private IEnumerable<GridRange> ReadGridRanges(bool rows, int count) => GetActiveLayoutChildren().Select(child =>
    {
        var start = Math.Clamp(rows ? child.GridRow : child.GridColumn, 0, count - 1);
        var span = Math.Clamp(rows ? child.GridRowSpan : child.GridColumnSpan, 1, count - start);
        return new GridRange(child.Id, start, span);
    });

    private bool CommitSourceGridAxis(DesignControlModel host, bool rows, string text, int count,
        IReadOnlyList<GridRange> ranges, bool changesTrackOrder = false)
    {
        var source = _activeAxamlRoundTripDocument!;
        var reference = source.SourceMap.ByControlId[host.Id];
        var definitionKey = rows ? nameof(host.GridRowDefinitions) : nameof(host.GridColumnDefinitions);
        var indexKey = rows ? nameof(host.GridRow) : nameof(host.GridColumn);
        var spanKey = rows ? nameof(host.GridRowSpan) : nameof(host.GridColumnSpan);
        if (changesTrackOrder || count != ReadGridTracks(rows).Count)
        {
            var container = AxamlStructuralPolicy.Host(reference.Element);
            var children = source.SourceMap.Controls.Where(r => r.ParentId == host.Id).ToDictionary(r => r.Element);
            if (container is null || container.Children.Where(e => !AxamlImportStructureReport.IsPropertyElement(e))
                .Any(e => !children.TryGetValue(e, out var child) || child.Element.LocalName == "GridSplitter"
                    || !CanRemap(child, indexKey) || !CanRemap(child, spanKey)))
            {
                StatusText = "Порядок и число треков сохранены. Для операции нужны однозначные дочерние ячейки без выражений и GridSplitter.";
                return false;
            }
        }

        var candidate = AxamlCandidate();
        var files = candidate.Controls.ToDictionary(c => c.Id);
        var grid = files[host.Id];
        if (rows) grid.GridRowDefinitions = text;
        else grid.GridColumnDefinitions = text;
        RememberGridLiteral(reference, definitionKey);
        foreach (var range in ranges)
        {
            var child = files[range.Id];
            var childSource = source.SourceMap.ByControlId[range.Id];
            if (range.Start != (rows ? child.GridRow : child.GridColumn)) RememberGridLiteral(childSource, indexKey);
            if (range.Span != (rows ? child.GridRowSpan : child.GridColumnSpan)) RememberGridLiteral(childSource, spanKey);
            if (rows) { child.GridRow = range.Start; child.GridRowSpan = range.Span; }
            else { child.GridColumn = range.Start; child.GridColumnSpan = range.Span; }
        }

        if (!CommitAxamlStructure(candidate, SelectedControl?.Id)) return false;
        RebuildLayoutDefinitionEditor();
        RebuildPropertyGrid("SourceGridDefinitions");
        return true;

        static bool CanRemap(AxamlSourceReference child, string key) =>
            child.Capability.CanEditProperty(key) && !child.ExpressionValues.ContainsKey(key)
            && !child.PropertyElements.ContainsKey(key)
            && CanWriteGridSourceAttribute(child.Element, key.Insert("Grid".Length, "."));
    }

    private void RememberGridLiteral(AxamlSourceReference reference, string key)
    {
        var baseline = _axamlBufferSource ?? _activeAxamlRoundTripDocument!;
        var original = baseline.SourceMap.TryGet(reference.ControlId, out var acknowledged) ? acknowledged : reference;
        var property = AxamlRoundTripPropertyMap.PropertiesFor(original.PropertyType).First(p => p.Key == key);
        if (!original.SnapshotValues.TryGetValue(key, out var value)) return;
        original.GridEditOrigins ??= new(StringComparer.Ordinal);
        original.GridEditOrigins.TryAdd(key, (value, property.ResolveExistingAttribute(original.Element)?.Value));
    }

    private void MoveGridTrackSafely(bool rows, LayoutDefinitionEditorItem item, int direction)
    {
        if (!EnsureGridEditable(rows, GetActiveLayoutHost())) return;
        var definitions = ReadGridTracks(rows);
        var index = item.Index; var target = index + direction;
        if (index < 0 || index >= definitions.Count || target < 0 || target >= definitions.Count) return;
        var ranges = ReadGridRanges(rows, definitions.Count).Select(range =>
        {
            var mapped = Enumerable.Range(range.Start, range.Span).Select(i => i == index ? target : i == target ? index : i).OrderBy(i => i).ToArray();
            return (Range: range with { Start = mapped[0] }, Contiguous: mapped[^1] - mapped[0] + 1 == range.Span);
        }).ToArray();
        if (ranges.Any(r => !r.Contiguous)) { StatusText = "Перестановка разорвёт span на несмежные ячейки. Сначала измените span через Inspector."; return; }
        var byControl = ranges.ToDictionary(r => r.Range.Id, r => r.Range);
        if (MutateGridDefinitions(rows, list => (list[index], list[target]) = (list[target], list[index]),
            (range, _) => byControl[range.Id]))
            SelectGridTrack(rows, target);
    }

    private void SetGridDefinitionText(bool rows, string value, DesignControlModel? host)
    {
        if (!EnsureGridEditable(rows, host)) return;
        value = string.IsNullOrWhiteSpace(value) ? "*" : value;
        try
        {
            var count = rows ? RowDefinitions.Parse(value).Count : ColumnDefinitions.Parse(value).Count;
            if (count == 0) throw new FormatException();
            var children = GetChildControls(host?.Id).ToArray();
            if (children.Any(c => (rows ? c.GridRow : c.GridColumn) >= count || (rows ? c.GridRow : c.GridColumn) + Math.Max(1, rows ? c.GridRowSpan : c.GridColumnSpan) > count))
            { StatusText = "Definitions исключают ячейки с контролами или spans. Удалите их через Grid Editor с явным переносом."; return; }
            if (IsAxamlRoundTripDocument)
            {
                CommitSourceGridAxis(host!, rows, value, count, []);
                return;
            }
            BeginGridEditorUndoBatch();
            try
            {
                if (host is null)
                { if (rows) { SurfaceGridRowDefinitions = value; SurfaceLayoutRows = count; } else { SurfaceGridColumnDefinitions = value; SurfaceLayoutColumns = count; } }
                else if (rows) { host.GridRowDefinitions = value; host.Rows = count; }
                else { host.GridColumnDefinitions = value; host.Columns = count; }
                RebuildLayoutDefinitionEditor(); RebuildPropertyGrid("GridDefinitionsText"); NotifyDesignerStateChanged();
            }
            finally { CommitGridEditorUndoBatch(); }
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        { StatusText = "Некорректные определения Grid. Используйте Auto, *, 2* или размер в пикселях."; }
    }

    public bool BeginGridTrackResize(bool rows, int index, double firstSize, double secondSize)
    {
        if (!(UsesNativeLayout || IsAxamlRoundTripDocument) || !IsActiveLayoutGrid || _gridTrackResize is not null
            || !EnsureGridEditable(rows, GetActiveLayoutHost())) return false;
        var original = rows ? GetActiveGridRowDefinitions() : GetActiveGridColumnDefinitions();
        var definitions = ReadGridTracks(rows);
        if (index < 0 || index + 1 >= definitions.Count) return false;
        var first = definitions[index]; var second = definitions[index + 1];
        if (first.Kind != "Fixed" && !(first.Kind == "Star" && second.Kind == "Star" && first.Value > 0 && second.Value > 0 && firstSize + secondSize > 0))
        { StatusText = "Resize: Pixel меняет размер; соседние Star меняют пропорции. Для Auto или смешанной пары используйте GridLength editor."; return false; }
        _gridTrackResize = new(GridEditorContext, rows, index, original, definitions, firstSize, secondSize);
        return true;
    }

    public double UpdateGridTrackResize(double delta)
    {
        if (_gridTrackResize is not { } gesture || !double.IsFinite(delta)) return 0;
        var list = gesture.Definitions.ToList(); var first = list[gesture.Index];
        if (first.Kind == "Fixed")
        {
            delta = Math.Max(-first.Value, delta);
            list[gesture.Index] = new("Fixed", first.Value + delta);
        }
        else
        {
            var totalWeight = first.Value + list[gesture.Index + 1].Value;
            var extent = gesture.FirstSize + gesture.SecondSize;
            var originalRatio = first.Value / totalWeight;
            var ratio = Math.Clamp(originalRatio + delta / extent, 0.001, 0.999);
            delta = (ratio - originalRatio) * extent;
            var firstWeight = ratio * totalWeight;
            list[gesture.Index] = new("Star", firstWeight); list[gesture.Index + 1] = new("Star", totalWeight - firstWeight);
        }
        gesture.Preview = list;
        return delta;
    }

    public void ApplyGridTrackResizePreview(AxamlLayoutProjection.JsonLayoutTree tree)
    {
        if (_gridTrackResize is not { } gesture || gesture.Context != GridEditorContext
            || !tree.GridPanels.TryGetValue(ActiveGridEditorId, out var grid)) return;
        var text = string.Join(",", gesture.Preview.Select(t => t.ToXaml(true)));
        if (gesture.Rows) grid.RowDefinitions = RowDefinitions.Parse(text);
        else grid.ColumnDefinitions = ColumnDefinitions.Parse(text);
    }

    public void FinishGridTrackResize(bool commit)
    {
        var gesture = _gridTrackResize; _gridTrackResize = null;
        if (!commit || gesture is null || gesture.Context != GridEditorContext || !IsActiveLayoutGrid
            || !EnsureGridEditable(gesture.Rows, GetActiveLayoutHost()) || gesture.Definitions.SequenceEqual(gesture.Preview)) return;
        if ((gesture.Rows ? GetActiveGridRowDefinitions() : GetActiveGridColumnDefinitions()) != gesture.Original)
        { StatusText = "Definitions изменились во время resize. Жест отменён."; return; }
        MutateGridDefinitions(gesture.Rows, list => { list.Clear(); list.AddRange(gesture.Preview); });
    }
}
