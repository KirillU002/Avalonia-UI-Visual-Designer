using FormDesigner.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace FormDesigner.ViewModels;

public partial class MainWindowViewModel
{
    // One plan for AXAML, the generated VM and runtime diagnostics. The model
    // stores the sort keys and filter mode. Filter text belongs to the running window.
    private sealed record GridFilterColumn(string Path, string Property, string Filter);
    private sealed record GridSort(string Property, bool Descending, bool IsText);
    private sealed record GridFilterView(string Name, string Mode, bool OwnsSelection, List<GridFilterColumn> Columns,
        IReadOnlyList<GridSort> Sorts, string? LocalSelection);

    private void PlanGridFilters(List<CrudGenerationContext> contexts)
    {
        var sortedSources = Controls.Where(g => g.Type == DesignerControlTypes.DataGrid && g.InitialSort != null)
            .Select(g => g.BindingSourceId).ToHashSet(StringComparer.Ordinal);
        if (sortedSources.Count == 0 && !contexts.Any(c => c.Source.IndependentGridFilters)) return;
        var used = contexts.SelectMany(c => new[] { c.CollectionPropertyName, c.ViewCollectionPropertyName,
            c.CurrentItemPropertyName, c.SelectedItemPropertyName, c.SearchTextPropertyName })
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var context in contexts.Where(c => c.Source.IndependentGridFilters || sortedSources.Contains(c.Source.Id)))
        {
            foreach (var grid in GridsForSource(context.Source.Id).OrderBy(g => g.Id, StringComparer.Ordinal))
            {
                var name = EnsureUniqueGeneratedIdentifier("Grid" + SanitizeIdentifier(grid.Name, "Data") + "Rows", used);
                var columns = new List<GridFilterColumn>();
                if (grid.ShowFilterRow && context.Source.IndependentGridFilters)
                {
                    foreach (var field in GetGridColumns(grid).Where(CanFilterBindingField).DistinctBy(f => f.Path))
                    {
                        var mapped = context.Fields.FirstOrDefault(f => f.Path == field.Path);
                        if (mapped == null) continue;
                        var property = GetGeneratedRowPropertyName(mapped);
                        var filter = EnsureUniqueGeneratedIdentifier(name + property + "Filter", used);
                        columns.Add(new(field.Path, property, filter));
                    }
                }
                var sorts = new List<GridSort>();
                if (grid.InitialSort is { } sort && sort.IsAvailable(context.Source.Fields, grid.DataGridColumns))
                {
                    foreach (var key in sort.Keys())
                    {
                        var mapped = context.Fields.FirstOrDefault(f => f.Path == key.Path);
                        if (mapped == null)
                        {
                            // Never generate a partial order while a stale layout is being repaired.
                            sorts.Clear();
                            break;
                        }
                        sorts.Add(new(GetGeneratedRowPropertyName(mapped),
                            key.Direction == BindingFieldModel.SortDirectionDescending, NormalizeCSharpType(mapped.TypeName) == "string"));
                    }
                }
                var owner = UsesSourceSelection(grid);
                var local = !owner && sorts.Count > 0 ? EnsureUniqueGeneratedIdentifier("Selected" + name, used) : null;
                context.GridViews[grid.Id] = new(name, DesignControlModel.NormalizeDataGridFilterMode(grid.FilterMode),
                    owner, columns, sorts, local);
            }
        }
    }

    private static string GridItemsPath(CrudGenerationContext context, DesignControlModel grid) =>
        context.GridViews.GetValueOrDefault(grid.Id)?.Name ?? context.ViewCollectionPropertyName;

    private static string? GridFilterPath(CrudGenerationContext? context, DesignControlModel grid, BindingFieldModel field)
    {
        if (context == null || !field.AllowFilter) return null;
        if (context.Source.IndependentGridFilters && context.GridViews.TryGetValue(grid.Id, out var view))
            return view.Columns.FirstOrDefault(c => c.Path == field.Path)?.Filter;
        // Use the same DTO mapping as the sort key, including quoted database identifiers.
        var mapped = context.Fields.FirstOrDefault(f => f.Path == field.Path);
        return mapped == null ? null : GetColumnFilterPropertyName(context, mapped);
    }

    private void AppendGridViews(StringBuilder sb, CrudGenerationContext context, IReadOnlyList<BindingFieldModel> sharedFilters)
    {
        if (context.GridViews.Count == 0) return;
        var row = context.ItemTypeName;
        sb.AppendLine($"    private bool syncing{row}Selection;");
        sb.AppendLine($"    private bool lost{row}Selection;");
        foreach (var view in context.GridViews.Values)
        {
            sb.AppendLine($"    public ObservableCollection<{row}> {view.Name} {{ get; }} = new();");
            if (view.LocalSelection != null)
                sb.AppendLine($"    [ObservableProperty] private {row}? {ToCamelCase(view.LocalSelection)};");
            foreach (var column in view.Columns)
            {
                sb.AppendLine($"    [ObservableProperty] private string {ToCamelCase(column.Filter)} = string.Empty;");
                sb.AppendLine($"    partial void On{column.Filter}Changed(string value) => Refresh{view.Name}();");
            }

            var conditions = view.Columns.Select(c =>
                $"(string.IsNullOrWhiteSpace({c.Filter}) || MatchesColumnFilter(item.{c.Property}, {c.Filter}.Trim(), \"{view.Mode}\"))");
            sb.AppendLine($"    private bool Matches{view.Name}({row} item) =>");
            sb.AppendLine("        " + (view.Columns.Count == 0 ? "true" : string.Join(" &&\n        ", conditions)) + ";");
            sb.AppendLine($"    private void Refresh{view.Name}()");
            sb.AppendLine("    {");
            var query = $"{context.CollectionPropertyName}.Where(Matches{row}Search).Where(Matches{view.Name})";
            for (var index = 0; index < view.Sorts.Count; index++)
            {
                var sort = view.Sorts[index];
                var method = index == 0 ? "OrderBy" : "ThenBy";
                if (sort.Descending) method += "Descending";
                var comparer = sort.IsText ? ", StringComparer.OrdinalIgnoreCase" : "";
                query += $".{method}(item => item.{sort.Property}{comparer})";
            }
            if (view.LocalSelection is { } local)
            {
                sb.AppendLine($"        var selected = {local};");
                sb.AppendLine($"        SyncGridRows({view.Name}, {query});");
                sb.AppendLine($"        {local} = selected != null && {view.Name}.Contains(selected) ? selected : null;");
            }
            else if (!view.OwnsSelection)
                sb.AppendLine($"        SyncGridRows({view.Name}, {query});");
            else
            {
                // Inserting/removing rows can cause the native grid to report a
                // temporary selection. Never use that callback as a CRUD target.
                var selection = context.SelectedItemPropertyName;
                sb.AppendLine($$"""
                        var selected = {{selection}};
                        syncing{{row}}Selection = true;
                        try
                        {
                            if (selected != null && !CanEdit{{row}}(selected))
                            {
                                lost{{row}}Selection = true;
                                selected = null;
                                {{selection}} = null;
                            }
                            SyncGridRows({{view.Name}}, {{query}});
                            {{selection}} = selected;
                        }
                        finally { syncing{{row}}Selection = false; }
                """);
            }
            sb.AppendLine("    }");
        }

        // Test the live object and predicates, even if a pending cell edit
        // has not yet reached the dispatcher callback that refreshes the UI.
        var owner = context.GridViews.Values.FirstOrDefault(view => view.OwnsSelection);
        sb.AppendLine($"    private bool CanEdit{row}({row} item) =>");
        sb.AppendLine(owner == null ? "        false;" :
            $"        {context.CollectionPropertyName}.Contains(item) && Matches{row}Search(item) && Matches{owner.Name}(item);");
        sb.AppendLine($"    private bool Matches{row}Search({row} item) =>");
        var mode = GetSourceFilterMode(context.Source.Id);
        foreach (var field in sharedFilters)
        {
            var filter = GetColumnFilterPropertyName(context, field);
            sb.AppendLine($"        (string.IsNullOrWhiteSpace({filter}) || MatchesColumnFilter(item.{GetGeneratedRowPropertyName(field)}, {filter}, \"{mode}\")) &&");
        }
        sb.AppendLine($"        (string.IsNullOrWhiteSpace({context.SearchTextPropertyName}) || {BuildSearchPredicate(context)});");
        sb.AppendLine();
    }

    private static void AppendGridFilterHelpers(StringBuilder sb) => sb.AppendLine("""
            // Keep the backing DTOs and avoid collection resets during filtering.
            private static void SyncGridRows<T>(ObservableCollection<T> target, IEnumerable<T> rows) where T : class
            {
                var wanted = rows.ToList();
                if (target.SequenceEqual(wanted)) return;
                var visible = new HashSet<T>(wanted, ReferenceEqualityComparer.Instance);
                for (var i = target.Count - 1; i >= 0; --i)
                    if (!visible.Contains(target[i])) target.RemoveAt(i);

                var remaining = new HashSet<T>(target, ReferenceEqualityComparer.Instance);
                for (var i = 0; i < wanted.Count; ++i)
                {
                    if (i < target.Count && ReferenceEquals(target[i], wanted[i])) continue;
                    // A source Move should not temporarily duplicate a row in a grid.
                    if (remaining.Contains(wanted[i]))
                    {
                        for (var j = i + 1; j < target.Count; ++j)
                            if (ReferenceEquals(target[j], wanted[i])) { target.RemoveAt(j); break; }
                    }
                    target.Insert(i, wanted[i]);
                }
                while (target.Count > wanted.Count) target.RemoveAt(target.Count - 1);
            }

            private static void ObserveGridRows<T>(ObservableCollection<T> rows, Action refresh)
                where T : class, System.ComponentModel.INotifyPropertyChanged
            {
                // A cell setter can fire inside DataGrid.CommitEdit. Wait for the
                // edit to finish, and merge consecutive changes from CopyFrom.
                bool pending = false;
                void QueueRefresh()
                {
                    if (pending) return;
                    pending = true;
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        pending = false;
                        refresh();
                    });
                }

                void Changed(object? sender, System.ComponentModel.PropertyChangedEventArgs args) => QueueRefresh();
                var observed = new HashSet<T>();
                void Attach(T row)
                {
                    if (observed.Add(row)) row.PropertyChanged += Changed;
                }
                foreach (var row in rows) Attach(row);
                rows.CollectionChanged += (_, change) =>
                {
                    if (change.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
                    {
                        foreach (var row in observed) row.PropertyChanged -= Changed;
                        observed.Clear();
                        foreach (var row in rows) Attach(row);
                    }
                    else
                    {
                        if (change.OldItems != null)
                            foreach (T row in change.OldItems)
                                if (!rows.Contains(row) && observed.Remove(row)) row.PropertyChanged -= Changed;
                        if (change.NewItems != null)
                            foreach (T row in change.NewItems) Attach(row);
                    }
                    QueueRefresh();
                };
            }

        """);
}
