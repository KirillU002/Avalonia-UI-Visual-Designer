using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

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

public sealed record DataGridSortKey(string Path, string Direction);

// Keep the single-key 8C.18 JSON unchanged. The order of the optional
// remaining keys defines their priority independently of the column order.
public sealed record DataGridInitialSort(string Path, string Direction)
{
    private readonly IReadOnlyList<DataGridSortKey>? _thenBy;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<DataGridSortKey>? ThenBy
    {
        get => _thenBy;
        init => _thenBy = value is { Count: > 0 }
            ? Array.AsReadOnly(value.Select(k => k ?? throw new JsonException("Пустой ключ сортировки DataGrid.")).ToArray())
            : null;
    }

    public static DataGridInitialSort? FromKeys(IEnumerable<DataGridSortKey> keys)
    {
        var ordered = keys.ToArray();
        return ordered.Length == 0 ? null : new(ordered[0].Path, ordered[0].Direction) { ThenBy = ordered[1..] };
    }

    public IEnumerable<DataGridSortKey> Keys()
    {
        yield return new(Path, Direction);
        if (ThenBy != null)
            foreach (var key in ThenBy) yield return key;
    }

    // History and stale-editor detection must compare values after deserialization.
    public bool Equals(DataGridInitialSort? other) => ReferenceEquals(this, other) ||
        other != null && Path == other.Path && Direction == other.Direction &&
        (ThenBy == other.ThenBy || ThenBy != null && other.ThenBy != null && ThenBy.SequenceEqual(other.ThenBy));

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Path);
        hash.Add(Direction);
        if (ThenBy != null)
            foreach (var key in ThenBy) hash.Add(key);
        return hash.ToHashCode();
    }

    internal bool IsAvailable<T>(IEnumerable<T>? schema, IEnumerable<T>? layout) where T : IGridFieldSchema
    {
        if (schema == null) return false;
        var fields = schema.ToLookup(f => f.Path, StringComparer.Ordinal);
        var columns = layout?.ToLookup(c => c.Path, StringComparer.Ordinal) ?? fields;
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in Keys())
        {
            if (string.IsNullOrWhiteSpace(key.Path) || !used.Add(key.Path) ||
                key.Direction is not (BindingFieldModel.SortDirectionAscending or BindingFieldModel.SortDirectionDescending))
                return false;
            var matches = fields[key.Path];
            var visible = columns[key.Path];
            if (matches.Count() != 1 || !CanSort(matches.Single()) || visible.Count() != 1 || !visible.Single().IsVisible)
                return false;
        }
        return true;
    }

    internal static bool CanSort(IGridFieldSchema field) =>
        field.CanRead && field.AllowSort && field.IsSortable &&
        field.TypeName?.Trim().TrimEnd('?') is "string" or "bool" or "int" or "long" or "short" or
            "double" or "float" or "decimal" or "DateTime" or "DateTimeOffset";

    internal string Error(string name) =>
        $"Таблица «{name}». Проверьте поля и направления начальной сортировки ({string.Join(", ", Keys().Select(k => k.Path))}). Замените недоступные или повторяющиеся поля либо отключите сортировку.";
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
