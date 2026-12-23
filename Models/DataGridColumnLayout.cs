using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace FormDesigner.Models;

// These properties describe the shared data, even when a grid has its own layout.
internal interface IGridFieldSchema
{
    string Path { get; }
    string TypeName { get; set; }
    string SampleValue { get; set; }
    string DbType { get; set; }
    bool IsPrimaryKey { get; set; }
    bool IsNullable { get; set; }
    bool CanRead { get; set; }
    bool CanWrite { get; set; }
    bool AllowSort { get; set; }
    bool IsSortable { get; set; }
    bool AllowFilter { get; set; }
    string? ColumnBindingMode { get; }
    bool IsVisible { get; }
    string SortDirection { get; set; }
    int SortOrder { get; set; }
    int GroupOrder { get; set; }
}

// Optional, per control. A field path is independent of column order, caption
// and the C# identifier assigned by the export pipeline.
public sealed record DataGridInitialSort(string Path, string Direction)
{
    internal bool IsAvailable<T>(IEnumerable<T>? schema, IEnumerable<T>? layout) where T : IGridFieldSchema
    {
        if (schema == null || string.IsNullOrWhiteSpace(Path) ||
            Direction is not (BindingFieldModel.SortDirectionAscending or BindingFieldModel.SortDirectionDescending))
            return false;
        var matches = schema.Where(f => f.Path == Path).Take(2).ToList();
        if (matches.Count != 1 || !CanSort(matches[0])) return false;
        if (layout == null) return matches[0].IsVisible;
        var columns = layout.Where(c => c.Path == Path).Take(2).ToList();
        return columns.Count == 1 && columns[0].IsVisible;
    }

    internal static bool CanSort(IGridFieldSchema field) =>
        field.CanRead && field.AllowSort && field.IsSortable &&
        field.TypeName?.Trim().TrimEnd('?') is "string" or "bool" or "int" or "long" or "short" or
            "double" or "float" or "decimal" or "DateTime" or "DateTimeOffset";

    internal string Error(string name) =>
        $"Таблица «{name}». Поле «{Path}» недоступно для начальной сортировки. Выберите другое поле или отключите сортировку.";
}

internal static class DataGridColumnLayout
{
    internal static BindingFieldModel Copy(BindingFieldModel field)
    {
        static ItemTemplateDesign? CloneTemplate(ItemTemplateDesign? value) => value == null ? null :
            JsonSerializer.Deserialize<ItemTemplateDesign>(JsonSerializer.Serialize(value));
        var copy = field.Clone();
        copy.CellTemplate = CloneTemplate(field.CellTemplate);
        copy.CellEditingTemplate = CloneTemplate(field.CellEditingTemplate);
        return copy;
    }

    internal static IEnumerable<BindingFieldModel> Resolve(DesignControlModel grid, BindingSourceModel source) =>
        grid.DataGridColumns is { } layout && grid.Type == DesignerControlTypes.DataGrid && grid.BindingSourceId == source.Id
            ? Merge(layout, source.Fields, f => f.Clone()) : source.Fields;

    internal static IEnumerable<BindingFieldFileModel> Resolve(DesignerControlFileModel grid, BindingSourceFileModel source) =>
        grid.DataGridColumns is { } layout && grid.Type == DesignerControlTypes.DataGrid && grid.BindingSourceId == source.Id
            ? Merge(layout, source.Fields, f => f.ForDisplay()) : source.Fields;

    // Join by the original field path, never by position, caption or generated DTO name.
    // Keep an orphan in the draft for repair; never silently redirect it to another field.
    private static IEnumerable<T> Merge<T>(IEnumerable<T> columns, IEnumerable<T> schema, Func<T, T> copy)
        where T : IGridFieldSchema
    {
        var fields = schema.ToLookup(f => f.Path, StringComparer.Ordinal);
        foreach (var column in columns)
        {
            var next = copy(column);
            var candidates = fields[column.Path];
            if (candidates.Count() == 1)
            {
                var field = candidates.Single();
                next.TypeName = field.TypeName;
                next.SampleValue = field.SampleValue;
                next.DbType = field.DbType;
                next.IsPrimaryKey = field.IsPrimaryKey;
                next.IsNullable = field.IsNullable;
                next.CanRead = field.CanRead;
                next.CanWrite = field.CanWrite;
                next.AllowSort = field.AllowSort;
                next.IsSortable = field.IsSortable;
                next.AllowFilter = field.AllowFilter;
                next.SortDirection = field.SortDirection;
                next.SortOrder = field.SortOrder;
                next.GroupOrder = field.GroupOrder;
            }
            else next.CanRead = next.CanWrite = false;
            yield return next;
        }
    }

    internal static bool MatchesSchema(IEnumerable<BindingFieldModel> columns, BindingSourceModel source) =>
        MatchesSchema(columns, source.Fields);

    private static bool MatchesSchema<T>(IEnumerable<T> columns, IEnumerable<T> schema) where T : IGridFieldSchema
    {
        var fields = schema.ToLookup(f => f.Path, StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        return columns.All(c => !string.IsNullOrWhiteSpace(c.Path) && used.Add(c.Path) && fields[c.Path].Count() == 1);
    }

    // Schema refresh can happen after the editor has closed. Recheck before
    // publishing a folder or ZIP, including layouts on inactive forms.
    internal static void ValidateExport<T>(string name, List<T> columns, IEnumerable<T>? schema) where T : IGridFieldSchema
    {
        if (schema == null || !columns.Any(c => c.IsVisible) || !MatchesSchema(columns, schema))
            throw new InvalidOperationException($"Таблица «{name}». Проверьте видимость колонок и пути полей источника.");
        var fields = schema.ToLookup(f => f.Path, StringComparer.Ordinal);
        foreach (var column in columns.Where(c => c.IsVisible))
        {
            var field = fields[column.Path].Single();
            if (!field.CanRead || (!field.CanWrite && column.ColumnBindingMode == "TwoWay"))
                throw new InvalidOperationException($"Таблица «{name}». Проверьте права доступа и режим привязки поля «{field.Path}».");
        }
    }
}
