using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Threading;
using Avalonia.LogicalTree;
using FormDesigner.DesignerSystem.Binding;
using FormDesigner.DesignerSystem.Metadata;
using FormDesigner.Models;
using FormDesigner.Services;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace FormDesigner.Views;

public partial class PreviewWindow
{
    private readonly List<DataGridPreviewDiagnostic> _dataGridDiagnostics = new();
    private readonly long _dataGridPreviewStarted = Stopwatch.GetTimestamp();
    private int _databasePreviewGeneration;
    private int _databasePreviewCompletedGeneration = -1;
    private bool DatabasePreviewReady => !_databasePreviewClosed && _databasePreviewCompletedGeneration == _databasePreviewGeneration;
    public IReadOnlyList<DataGridPreviewDiagnostic> DataGridDiagnostics => _dataGridDiagnostics;
    public event EventHandler<DataGridPreviewDiagnostic>? DataGridDiagnosticEmitted;

    private string PreviewControlName(DesignerControlFileModel control) =>
        _exportedAxamlPreview is not null && _exportedAxamlPreview.StandardControlNames.TryGetValue(control.Id, out var name) ? name : control.Name;

    // Generated bindings target DTO properties. Preview shares the dictionary row
    // contract with Legacy Preview. Adapt only the in-memory preview and its templates.
    private static string PrepareDataGridPreviewAxaml(string axaml)
    {
        var document = XDocument.Parse(axaml, LoadOptions.PreserveWhitespace);
        foreach (var grid in document.Descendants().Where(e => e.Name.LocalName == "DataGrid"))
        foreach (var columns in grid.Elements().Where(e => e.Name.LocalName == "DataGrid.Columns"))
        foreach (var attribute in columns.Descendants().Attributes())
        {
            if (PropertyExpressions.TryParseBinding(attribute.Value, out var binding)
                && binding.ElementName.Length == 0 && binding.RelativeSource.Length == 0 && IsSimplePath(binding.Path))
                attribute.Value = WithPreviewPath(binding, "[" + binding.Path + "]");
            else
            {
                var match = Regex.Match(attribute.Value, @"^\{Binding\s+(?<path>[\p{L}_][\p{L}\p{N}_]*)(?<options>\s*(?:,[^}]*)?)\}$", RegexOptions.CultureInvariant);
                if (match.Success) attribute.Value = "{Binding [" + match.Groups["path"].Value + "]" + match.Groups["options"].Value + "}";
            }
        }
        var gridNames = document.Descendants().Where(e => e.Name.LocalName == "DataGrid")
            .Select(e => (string?)e.Attribute("Name") ?? (string?)e.Attribute(XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml")))
            .Where(name => name is not null).ToHashSet(StringComparer.Ordinal);
        foreach (var attribute in document.Descendants().Attributes())
            if (PropertyExpressions.TryParseBinding(attribute.Value, out var binding) && gridNames.Contains(binding.ElementName)
                && binding.Path.StartsWith("SelectedItem.", StringComparison.Ordinal) && IsSimplePath(binding.Path["SelectedItem.".Length..]))
                attribute.Value = WithPreviewPath(binding, "SelectedItem[" + binding.Path["SelectedItem.".Length..] + "]");
        return document.ToString(SaveOptions.DisableFormatting);

        static bool IsSimplePath(string path) => Regex.IsMatch(path, @"^[\p{L}_][\p{L}\p{N}_]*$", RegexOptions.CultureInvariant);
        static string WithPreviewPath(BindingEditorValue binding, string path) =>
            PropertyExpressions.TryBinding(binding with { Path = "_" }, out var markup, out _)
                ? "{Binding Path=" + path + markup["{Binding Path=_".Length..] : "";
    }

    private IEnumerable<DesignerControlFileModel> PreviewDataGrids => _document.Controls.Where(c => c.Type == DesignerControlTypes.DataGrid);

    // Per-window column projections and per-render row objects. Old documents
    // without local columns or an explicit owner keep their original data paths.
    private readonly Dictionary<string, List<BindingFieldFileModel>> _gridColumnsByControl = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<BindingFieldFileModel>> _gridFieldsBySource = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ObservableCollection<Dictionary<string, string>>> _gridRowsBySource = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, string>> _legacyGridSelection = new(StringComparer.Ordinal);

    private void PrepareGridColumns()
    {
        _runtimeDataGridHeaderDrag = null;
        _legacyGridSelection.Clear();
        _gridRowsBySource.Clear();
        _gridFieldsBySource.Clear();
        _gridColumnsByControl.Clear();
        foreach (var group in PreviewDataGrids.GroupBy(c => c.BindingSourceId))
        {
            if (GetBindingSource(group.Key) is not { } source) continue;
            var hasOwner = !string.IsNullOrWhiteSpace(source.CrudOwnerGridId) && group.Any(c => c.Id == source.CrudOwnerGridId);
            if (!source.IndependentGridFilters && !hasOwner && !group.Any(c => c.DataGridColumns != null)) continue;
            var visible = new HashSet<string>(StringComparer.Ordinal);
            foreach (var grid in group)
            {
                // Legacy grouping mutates the displayed columns. Keep it local
                // even when a grid has reverted to the source's default layout.
                var fields = grid.DataGridColumns == null
                    ? source.Fields.Select(f => f.ForDisplay())
                    : DataGridColumnLayout.Resolve(grid, source);
                var columns = OrderBindingFieldsForDisplay(fields).ToList();
                _gridColumnsByControl[grid.Id] = columns;
                visible.UnionWith(columns.Where(f => f.IsVisible).Select(f => f.Path));
            }
            // A local layout may show a normally hidden field. Use the original
            // schema for sample values, never a grid-specific header or order.
            _gridFieldsBySource[source.Id] = OrderBindingFieldsForDisplay(source.Fields)
                .Where(f => f.IsVisible || visible.Contains(f.Path))
                .Select(f =>
                {
                    if (f.IsVisible) return f;
                    var copy = f.ForDisplay();
                    copy.IsVisible = true;
                    return copy;
                }).ToList();
        }
    }

    private IEnumerable<BindingFieldFileModel> GetGridColumns(DesignerControlFileModel grid) =>
        _gridColumnsByControl.TryGetValue(grid.Id, out var columns) ? columns : GetBindingFields(grid.BindingSourceId);

    private bool HasVisibleGridColumns(DesignerControlFileModel grid, BindingSourceFileModel? source) =>
        (_gridColumnsByControl.GetValueOrDefault(grid.Id) ?? source?.Fields)?.Any(f => f.IsVisible && !string.IsNullOrWhiteSpace(f.Path)) == true;

    private BindingSourceModel CreateGridLoadSource(BindingSourceFileModel source)
    {
        var model = CreateRuntimeBindingSourceModel(source);
        if (_gridFieldsBySource.TryGetValue(source.Id, out var fields))
        {
            var paths = fields.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
            foreach (var field in model.Fields)
                if (paths.Contains(field.Path)) field.IsVisible = true;
        }
        return model;
    }

    private DataGridRuntimeDataModeResolution ResolveDataGridPreviewMode(BindingSourceFileModel source)
    {
        if (_gridFieldsBySource.ContainsKey(source.Id) && !DataSourceIdentity.IsDatabase(source.SourceKind)
            && !source.Fields.Any(f => f.IsVisible && !string.IsNullOrWhiteSpace(f.Path)))
            return DataGridRuntimeDataModeResolver.Resolve(CreateGridLoadSource(source), _exportedAxamlPreview?.IncludeDemoData ?? false);
        if (!DataSourceIdentity.IsDatabase(source.SourceKind)) return DataGridRuntimeDataModeResolver.Resolve(source, _exportedAxamlPreview?.IncludeDemoData ?? false);
        return source.UseRealPreviewRowsIfAvailable && source.PreviewRowMode != BindingSourceModel.PreviewRowModeSchemaOnly && SqlPreviewDataLoader.CanLoad(source)
            ? new(DataGridRuntimeDataMode.Sql, "preview-database-source", true, false)
            : new(DataGridRuntimeDataMode.Empty, "preview-database-not-configured", false, false);
    }

    private void TraceDataGrid(string code, DesignerControlFileModel control, int loaded = 0, DataGrid? grid = null, string details = "")
    {
        if (code == "DATAGRID_QUERY_FAILED")
            ReportPreviewFailure(control, "BindingFailed", $"Не удалось загрузить данные компонента {control.Name}. Подробности показаны в сообщении подключения.", code: "PREVIEW_BINDING_FAILED");
        var source = GetBindingSource(control.BindingSourceId);
        var record = new DataGridPreviewDiagnostic(code, string.IsNullOrEmpty(_currentFormId) ? "standalone-preview" : _currentFormId,
            control.Id, control.BindingSourceId, source?.SourceKind ?? "None",
            source is null ? "None" : !source.UseRealPreviewRowsIfAvailable || source.PreviewRowMode == BindingSourceModel.PreviewRowModeSchemaOnly || !HasVisibleGridColumns(control, source) ? "SchemaOnly" : !string.IsNullOrWhiteSpace(source.SourceQuery) ? "Query" : !string.IsNullOrWhiteSpace(source.SourceTableName) ? "Table" : "Static",
            loaded, grid?.ItemsSource?.Cast<object>().Count() ?? 0, grid?.DataContext?.GetType().FullName ?? "None",
            _exportedAxamlPreview is null ? "Legacy" : "AXAML", (long)Stopwatch.GetElapsedTime(_dataGridPreviewStarted).TotalMilliseconds, details);
        _dataGridDiagnostics.Add(record);
        Debug.WriteLine(code + " " + JsonSerializer.Serialize(record));
        DataGridDiagnosticEmitted?.Invoke(this, record);
    }

    private void TraceSourceGrids(string code, string sourceId, int loaded = 0, string details = "")
    {
        foreach (var control in PreviewDataGrids.Where(c => c.BindingSourceId == sourceId)) TraceDataGrid(code, control, loaded, details: details);
    }

    private void AttachDataGridPreviewContext(DataGrid grid, DesignerControlFileModel control, int loaded)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (grid.Name != PreviewControlName(control)) grid.Name = PreviewControlName(control);
        var rows = grid.ItemsSource ?? Array.Empty<object>();
        grid.DataContext = new DataGridPreviewContext(rows);
        TraceDataGrid("DATAGRID_DATACONTEXT_ASSIGNED", control, loaded, grid);
        grid.Bind(DataGrid.ItemsSourceProperty, new Binding(nameof(DataGridPreviewContext.Rows)));
        TraceDataGrid("DATAGRID_ITEMSSOURCE_ASSIGNED", control, loaded, grid);
        Dispatcher.UIThread.Post(() =>
        {
            if (!_databasePreviewClosed) TraceDataGrid("DATAGRID_PREVIEW_RENDERED", control, loaded, grid);
        }, DispatcherPriority.Loaded);
    }

    private Control EmptyRuntimeDataGrid(DesignerControlFileModel control, string status)
    {
        var grid = new DataGrid { Width = control.Width, Height = control.Height, AutoGenerateColumns = false, ItemsSource = Array.Empty<object>(), IsReadOnly = true };
        grid.ColumnHeaderHeight = Math.Max(24, control.DataGridHeaderHeight);
        DataGridVisualStyle.Create(CreateRuntimeControlModel(control)).Apply(grid);
        ToolTip.SetTip(grid, status);
        AttachDataGridPreviewContext(grid, control, 0);
        return grid;
    }

    private void WireAxamlDataGridView(DataGrid grid, DesignerControlFileModel control, BindingSourceFileModel source, ObservableCollection<Dictionary<string, string>> rows)
    {
        var names = _exportedAxamlPreview?.DataGridFieldPaths.GetValueOrDefault(source.Id);
        var fields = GetGridColumns(control).Where(f => f.IsVisible).Select(f => new BindingFieldFileModel
        {
            Path = names is not null && names.TryGetValue(f.Path, out var name) ? name : f.Path,
            Header = f.Header, TypeName = f.TypeName, AllowFilter = f.AllowFilter
        }).ToList();
        for (var index = 0; index < Math.Min(fields.Count, grid.Columns.Count); index++)
            grid.Columns[index].CustomSortComparer = new PreviewDictionaryDataGridSortComparer(fields[index]);
        if (!control.ShowFilterRow || grid.Parent is not Control host) return;
        var generation = _previewBuildGeneration;
        var original = rows.ToList();
        var filters = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var textBox in host.GetLogicalDescendants().OfType<TextBox>().Where(t => t.Watermark?.StartsWith("Фильтр: ", StringComparison.Ordinal) == true))
        {
            if (textBox.Parent is not Border border) continue;
            if (source.IndependentGridFilters && (border.Parent is not Grid filterRow ||
                !ReferenceEquals(filterRow.Parent, host) || Grid.GetRow(filterRow) != Grid.GetRow(grid) - 1)) continue;
            var index = Grid.GetColumn(border);
            if (index >= fields.Count) continue;
            var field = fields[index];
            textBox.TextChanged += (_, _) =>
            {
                if (_databasePreviewClosed || generation != _previewBuildGeneration) return;
                filters[field.Path] = textBox.Text ?? "";
                var filtered = ApplyPreviewWindowFilter(original, fields, filters, control.FilterMode);
                if (source.IndependentGridFilters)
                    UpdateFilteredRows(grid, rows, filtered);
                else
                {
                    rows.Clear();
                    foreach (var row in filtered) rows.Add(row);
                }
                TraceDataGrid("DATAGRID_ITEMSSOURCE_ASSIGNED", control, original.Count, grid, "filter-changed");
            };
        }
    }

    // Both lists are subsequences of the same stable source (or group) order.
    // Change only membership, retaining the actual row even for duplicate values.
    private static void UpdateFilteredRows(DataGrid grid, ObservableCollection<Dictionary<string, string>> visible,
        IReadOnlyList<Dictionary<string, string>> filtered, DataGridCollectionView? groupedView = null)
    {
        var matches = new HashSet<Dictionary<string, string>>(filtered, ReferenceEqualityComparer.Instance);
        var selected = grid.SelectedItem is Dictionary<string, string> row && matches.Contains(row) ? row : null;
        for (var i = visible.Count - 1; i >= 0; i--)
            if (!matches.Contains(visible[i])) visible.RemoveAt(i);
        for (var i = 0; i < filtered.Count; i++)
            if (i == visible.Count || !ReferenceEquals(visible[i], filtered[i])) visible.Insert(i, filtered[i]);
        groupedView?.Refresh();
        if (!ReferenceEquals(grid.SelectedItem, selected)) grid.SelectedItem = selected;
    }

    private void ShowDataGridSourceError(string sourceId, string message)
    {
        if (_databasePreviewClosed) return;
        DatabaseErrorBanner.IsVisible = true;
        DatabaseErrorText.Text += message + " ";
        TraceSourceGrids("DATAGRID_QUERY_FAILED", sourceId, details: message);
        TraceSourceGrids("DATAGRID_PREVIEW_FAILED", sourceId, details: message);
    }

    public sealed class DataGridPreviewContext
    {
        public DataGridPreviewContext(IEnumerable rows) => Rows = rows;
        public IEnumerable Rows { get; }
    }
}
