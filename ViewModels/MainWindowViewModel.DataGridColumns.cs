using FormDesigner.Models;
using FormDesigner.DesignerSystem.Binding;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;

namespace FormDesigner.ViewModels;

public partial class MainWindowViewModel
{
    internal bool UsesLocalGridColumns(DesignControlModel grid) =>
        !IsAxamlRoundTripDocument && grid.Type == DesignerControlTypes.DataGrid && !string.IsNullOrEmpty(grid.BindingSourceId) &&
        (grid.DataGridColumns != null || GetBindingSource(grid.BindingSourceId) is { CrudOwnerGridId: not null } or { IndependentGridFilters: true } ||
            Controls.Any(other => other.Id != grid.Id &&
            other.Type == DesignerControlTypes.DataGrid && other.BindingSourceId == grid.BindingSourceId));

    // Only the implicit policy follows document order. Explicit ownership
    // survives renames, reordering and reverting all column layouts.
    private bool UsesSourceSelection(DesignControlModel grid)
    {
        var source = GetBindingSource(grid.BindingSourceId);
        if (source?.CrudOwnerGridId is { } owner)
            return owner.Length != 0 && owner == grid.Id;
        var peers = GridsForSource(grid.BindingSourceId);
        return peers.FirstOrDefault()?.Id == grid.Id ||
            (source?.IndependentGridFilters != true && !peers.Any(c => c.DataGridColumns != null || c.InitialSort != null));
    }

    internal IEnumerable<DesignControlModel> GridsForSource(string sourceId) =>
        Controls.Where(c => c.Type == DesignerControlTypes.DataGrid && c.BindingSourceId == sourceId);

    private void CheckRemovedGridOwner(string gridId, string sourceId)
    {
        var source = GetBindingSource(sourceId);
        if (source?.CrudOwnerGridId == null) return;
        var remaining = GridsForSource(sourceId).ToList();
        if (remaining.Count == 0) source.CrudOwnerGridId = null;
        else if (source.CrudOwnerGridId == gridId && remaining.All(g => g.Id != gridId))
            source.CrudOwnerGridId = string.Empty;
    }

    private static BindingSourceFileModel CopyGridSource(BindingSourceModel source, List<DesignControlModel> selection)
    {
        var file = ToBindingSourceFileModel(source);
        if (file.CrudOwnerGridId is { Length: > 0 } id && !selection.Any(c => c.Id == id && c.BindingSourceId == source.Id))
            file.CrudOwnerGridId = string.Empty;
        return file;
    }

    private static void RemapGridOwners(IEnumerable<BindingSourceModel> newSources,
        IReadOnlyDictionary<string, DesignControlModel> copies)
    {
        foreach (var source in newSources)
            if (source.CrudOwnerGridId is { Length: > 0 } owner)
                source.CrudOwnerGridId = copies.TryGetValue(owner, out var copy) && copy.BindingSourceId == source.Id &&
                    copy.Type == DesignerControlTypes.DataGrid ? copy.Id : string.Empty;
    }

    internal IReadOnlyList<BindingFieldModel> GetGridColumns(DesignControlModel grid)
    {
        var source = GetBindingSource(grid.BindingSourceId);
        if (source == null) return Array.Empty<BindingFieldModel>();
        return OrderBindingFieldsForDisplay(DataGridColumnLayout.Resolve(grid, source)).ToList();
    }

    private void EnsureLocalGridColumnsExportable()
    {
        static void ValidateOwner(string sourceName, string? owner, IEnumerable<string> ids)
        {
            if (owner != null && ids.Any() && (owner.Length == 0 || ids.Count(id => id == owner) != 1))
                throw new InvalidOperationException($"Для источника «{sourceName}» заново выберите основную таблицу в редакторе колонок.");
        }
        foreach (var source in BindingSources.Where(s => s.CrudOwnerGridId != null))
            ValidateOwner(source.Name, source.CrudOwnerGridId, GridsForSource(source.Id).Select(g => g.Id));
        foreach (var grid in Controls.Where(c => c.Type == DesignerControlTypes.DataGrid && c.InitialSort != null))
        {
            var source = GetBindingSource(grid.BindingSourceId);
            ValidateInitialSort(grid.Name, grid.InitialSort!, source?.Fields, grid.DataGridColumns, source?.SourceKind);
        }
        foreach (var grid in Controls.Where(c => c.Type == DesignerControlTypes.DataGrid && c.DataGridColumns != null))
            DataGridColumnLayout.ValidateExport(grid.Name, grid.DataGridColumns!, GetBindingSource(grid.BindingSourceId)?.Fields);
        foreach (var form in CurrentProject.Forms.Where(f => f.Id != ActiveDocumentId))
        {
            foreach (var grid in form.Document.Controls.Where(c => c.Type == DesignerControlTypes.DataGrid && c.InitialSort != null))
            {
                var source = form.Document.BindingSources.FirstOrDefault(s => s.Id == grid.BindingSourceId);
                ValidateInitialSort(grid.Name, grid.InitialSort!, source?.Fields, grid.DataGridColumns, source?.SourceKind);
            }
            foreach (var source in form.Document.BindingSources.Where(s => s.CrudOwnerGridId != null))
                ValidateOwner(source.Name, source.CrudOwnerGridId, form.Document.Controls
                    .Where(c => c.Type == DesignerControlTypes.DataGrid && c.BindingSourceId == source.Id).Select(c => c.Id));
            foreach (var grid in form.Document.Controls.Where(c => c.Type == DesignerControlTypes.DataGrid && c.DataGridColumns != null))
                DataGridColumnLayout.ValidateExport(grid.Name, grid.DataGridColumns!,
                    form.Document.BindingSources.FirstOrDefault(s => s.Id == grid.BindingSourceId)?.Fields);
        }
    }

    internal static void ValidateInitialSort<T>(string name, DataGridInitialSort sort, IEnumerable<T>? fields,
        IEnumerable<T>? columns, string? sourceKind) where T : IGridFieldSchema
    {
        if (!sort.IsAvailable(fields, columns))
            throw new InvalidOperationException(sort.Error(name));
        if (DataSourceIdentity.IsPostgreSql(sourceKind)) return;
        var properties = fields!.ToLookup(f => SanitizeIdentifier(f.Path, "Field"), StringComparer.OrdinalIgnoreCase);
        if (sort.Keys().Any(key => properties[SanitizeIdentifier(key.Path, "Field")].Count() != 1))
            throw new InvalidOperationException(sort.Error(name));
    }

    internal void CommitLocalGridColumns(DesignControlModel grid, List<BindingFieldModel> columns)
    {
        var source = GetBindingSource(grid.BindingSourceId);
        if (grid.InitialSort is { } sort && !sort.IsAvailable(source?.Fields, columns))
        {
            StatusText = sort.Error(grid.Name);
            OnPropertyChanged(nameof(SelectedGridColumnsForControl));
            return;
        }
        CommitGridConfiguration(grid, columns, false, source?.CrudOwnerGridId, grid.InitialSort);
    }

    internal void CommitInitialSort(DesignControlModel grid, DataGridInitialSort? sort)
    {
        if (grid.InitialSort == sort) return;
        BeginGridEditorUndoBatch();
        try { grid.InitialSort = sort; }
        finally { CommitGridEditorUndoBatch(); }
    }

    internal void CommitGridConfiguration(DesignControlModel grid, List<BindingFieldModel>? columns,
        bool reset, string? ownerId, DataGridInitialSort? initialSort, bool? independentFilters = null)
    {
        if (!Controls.Contains(grid) || !UsesLocalGridColumns(grid) || GetBindingSource(grid.BindingSourceId) is not { } source ||
            columns != null && (!columns.Any(c => c.IsVisible) || !DataGridColumnLayout.MatchesSchema(columns, source)))
            throw new InvalidOperationException("Проверьте поля и видимость колонок выбранной таблицы.");
        if (ownerId != source.CrudOwnerGridId && ownerId != null &&
            (ownerId.Length == 0 || GridsForSource(source.Id).Count(g => g.Id == ownerId) != 1))
            throw new InvalidOperationException("Основная таблица изменилась. Выберите её заново.");
        if (initialSort != null)
            ValidateInitialSort(grid.Name, initialSort, source.Fields, reset ? null : columns ?? grid.DataGridColumns, source.SourceKind);
        if (grid.InitialSort == initialSort && columns == null && (!reset || grid.DataGridColumns == null) && source.CrudOwnerGridId == ownerId &&
            (independentFilters == null || independentFilters == source.IndependentGridFilters)) return;

        BeginGridEditorUndoBatch();
        try
        {
            if (reset) grid.DataGridColumns = null;
            else if (columns != null)
            {
                grid.DataGridColumns = columns;
                grid.AutoGenerateColumns = false;
            }
            grid.InitialSort = initialSort;
            source.CrudOwnerGridId = ownerId;
            if (independentFilters.HasValue) source.IndependentGridFilters = independentFilters.Value;
        }
        finally { CommitGridEditorUndoBatch(); }
    }

    // "Fields" in the Data tab restores the whole schema for just this grid.
    // Keep the user's existing order and put the missing fields at the end.
    private void PrepareLocalGridColumns(DesignControlModel grid, BindingSourceModel source)
    {
        if (grid.BindingSourceId != source.Id || source.Fields.Count == 0 ||
            !DataGridColumnLayout.MatchesSchema(source.Fields, source))
        {
            StatusText = "Проверьте схему источника. Нужны поля с уникальными путями.";
            return;
        }
        var columns = GetGridColumns(grid).Select(DataGridColumnLayout.Copy).ToList();
        var paths = columns.Select(c => c.Path).ToHashSet(StringComparer.Ordinal);
        columns.AddRange(source.Fields.Where(f => !paths.Contains(f.Path)).Select(DataGridColumnLayout.Copy));
        for (var index = 0; index < columns.Count; index++)
        {
            var column = columns[index];
            column.IsVisible = true;
            column.VisibleIndex = index;
            if (string.IsNullOrWhiteSpace(column.Header)) column.Header = column.Path;
            if (string.IsNullOrWhiteSpace(column.Width)) column.Width = "*";
        }
        try
        {
            DataGridColumnLayout.ValidateExport(grid.Name, columns, source.Fields);
            CommitLocalGridColumns(grid, columns);
            StatusText = $"Колонки таблицы «{grid.Name}» подготовлены из источника «{source.Name}».";
        }
        catch (InvalidOperationException ex) { StatusText = ex.Message; }
    }

    internal void SetGridColumnWidth(DesignControlModel grid, BindingFieldModel field, string width)
    {
        if (!Controls.Contains(grid) || GetBindingSource(grid.BindingSourceId) is not { } source) return;
        if (!UsesLocalGridColumns(grid))
        {
            if (source.Fields.Contains(field)) field.Width = width;
            return;
        }
        var columns = DataGridColumnLayout.Resolve(grid, source).Select(DataGridColumnLayout.Copy).ToList();
        if (!DataGridColumnLayout.MatchesSchema(columns, source) || !columns.Any(c => c.IsVisible)) return;
        if (columns.SingleOrDefault(c => c.Path == field.Path) is not { } target || target.Width == width) return;
        target.Width = width;
        CommitLocalGridColumns(grid, columns);
    }

    // The Data tab also edits field properties directly through two-way bindings.
    // Its rows must not point into the shared schema or an old selection.
    private IReadOnlyList<BindingFieldModel> EditableGridColumns(DesignControlModel grid, BindingSourceModel source)
    {
        if (!UsesLocalGridColumns(grid)) return GetGridColumns(grid);
        var original = grid.DataGridColumns;
        var rows = DataGridColumnLayout.Resolve(grid, source).Select(DataGridColumnLayout.Copy).ToList();
        foreach (var row in rows) row.PropertyChanged += Changed;
        return OrderBindingFieldsForDisplay(rows).ToList();

        void Changed(object? sender, PropertyChangedEventArgs args)
        {
            if (_isApplyingDocument || SelectedControl != grid || !ReferenceEquals(grid.DataGridColumns, original) ||
                !ReferenceEquals(GetBindingSource(grid.BindingSourceId), source) || !UsesLocalGridColumns(grid)) return;
            if (args.PropertyName is nameof(BindingFieldModel.IsGrouped) or nameof(BindingFieldModel.GroupOrder)) return;
            if (!DataGridColumnLayout.MatchesSchema(rows, source) || !rows.Any(c => c.IsVisible))
            {
                StatusText = "Проверьте пути полей и оставьте хотя бы одну видимую колонку.";
                OnPropertyChanged(nameof(SelectedGridColumnsForControl));
                return;
            }
            // The equal-width action can change several rows in one outer Undo batch.
            original = rows.Select(DataGridColumnLayout.Copy).ToList();
            CommitLocalGridColumns(grid, original);
        }
    }
}
