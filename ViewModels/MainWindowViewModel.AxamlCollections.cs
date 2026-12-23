using FormDesigner.DesignerSystem.AxamlRoundTrip;
using FormDesigner.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace FormDesigner.ViewModels;
public partial class MainWindowViewModel
{
    internal const string SourceDataGridColumnsKey = "DataGrid.Columns";

    internal bool IsSourceDataGrid(DesignControlModel? control) => control is not null && IsAxamlRoundTripDocument && AxamlSourceType(control) == "DataGrid";
    internal string ImportedCollectionKind(DesignControlModel control,string property)=>IsAxamlRoundTripDocument&&property=="Items"
        ? AxamlStructuralPolicy.CollectionItemType(AxamlSourceType(control)) ?? "" : "";
    private static string ImportedCollectionCaption(string kind) =>
        kind is "TabItem" or "MenuItem" or "TreeViewItem" ? "Header" : "Content";
    internal CollectionItemsContract ReadImportedCollection(DesignControlModel owner,string kind)=>new(){Items=GetChildControls(owner.Id).OrderBy(c=>c.StackOrder)
        .Select(c=>new StandardMenuItem{Id=c.Id,Kind=kind,Name=c.Name,Text=AxamlControlMetadata.Find(kind)!.LiteralProperties.First(p=>p.Key==ImportedCollectionCaption(kind)).Read(c),
            IsEnabled=!c.CustomProperties.Any(p=>p.Key=="IsEnabled"&&p.ValueJson=="false")}).ToList()};
    private bool WriteImportedCollection(CollectionEditorSession session,CollectionItemsContract data)
    {
        if(!session.IsCurrent||GetControl(session.OwnerId)is not {} owner||!GetAxamlStructuralCapability(owner.Id).CanEditCollection)return false;
        if(data.Items.Any(i=>i.Kind!=session.ItemKind||i.Children.Count>0))throw new FormatException("Импортированная коллекция поддерживает только простые Items.");
        var candidate=AxamlCandidate();var desired=data.Items.Select(i=>i.Id).ToHashSet();
        candidate.Controls.RemoveAll(c=>c.ParentId==owner.Id&&!desired.Contains(c.Id));
        var baseline=_axamlBufferSource??_activeAxamlRoundTripDocument!;
        var newIds=new List<string>();
        for(var i=0;i<data.Items.Count;i++)
        {
            var item=data.Items[i];var file=candidate.Controls.FirstOrDefault(c=>c.Id==item.Id);
            if(file is null)
            {
                var model=CreateDefaultControl("Group");model.Id=item.Id;model.ParentId=owner.Id;
                model.ChildLayoutMode=AxamlControlMetadata.Find(session.ItemKind)!.ContainerKind != AxamlContainerKind.None ? DesignerLayoutModes.Absolute : "";
                model.Name=GetUniqueAxamlControlName(session.ItemKind);model.Text=item.Text;
                file=ToControlFileModel(model);candidate.Controls.Add(file);
                baseline.PendingTypes[item.Id]=session.ItemKind;newIds.Add(item.Id);
            }
            else
            {
                if(item.Name.Length>0)file.Name=item.Name;
                var runtime=FromControlFileModel(file);var content=AxamlRoundTripPropertyMap.PropertiesFor(session.ItemKind).First(p=>p.Key==ImportedCollectionCaption(session.ItemKind));
                if(content.Read(runtime)!=item.Text)
                {
                    if(!content.TryWrite(runtime,item.Text))throw new FormatException("Content не является безопасным literal.");
                    var updated=ToControlFileModel(runtime);
                    file.Text=updated.Text;file.CustomProperties=updated.CustomProperties;
                }
            }
            file.StackOrder=i;
            if(file.CustomProperties.FirstOrDefault(p=>p.Key=="IsEnabled")is {} enabled)enabled.ValueJson=item.IsEnabled?"true":"false";
            else if(!item.IsEnabled)file.CustomProperties.Add(new(){Key="IsEnabled",ValueJson="false"});
        }
        var committed=CommitAxamlStructure(candidate,owner.Id);
        if(!committed){foreach(var id in newIds)baseline.PendingTypes.Remove(id);throw new FormatException(StatusText);}
        return true;
    }
    private IEnumerable<PropertyGridRowViewModel> ImportedCollectionRows(DesignControlModel control)
    {
        if (IsSourceDataGrid(control))
        {
            var documentId = ActiveDocumentId;
            yield return CreateActionRow(PropertyGridCategoryData, SourceDataGridColumnsKey, "Columns", "",
                "Источник данных и колонки исходного AXAML.", "Изменить колонки…", PropertyGridEditorKind.ColumnCollection);
            foreach (var field in SourceColumnInspectorFields(control))
                yield return CreateTextRow(PropertyGridCategoryData, field.Id, field.Label, field.Value,
                    "Точечное изменение поддерживаемого свойства колонки AXAML.", value => SaveSourceStyleValue(documentId, field, value));
        }
        if(ImportedCollectionKind(control,"Items").Length==0)yield break;
        var reason=CollectionReadOnlyReason(control,"Items");
        yield return reason.Length==0?CreateActionRow(PropertyGridCategoryData,"Items","Items","",
            "Точечное добавление, удаление и перемещение простых элементов Items.", "Изменить коллекцию…")
            :CreateReadOnlyRow(PropertyGridCategoryData,"Items","Items","Source collection",reason);
    }

    private IEnumerable<StyleSourceValue> SourceColumnInspectorFields(DesignControlModel grid)
    {
        if (_activeAxamlRoundTripDocument is not { } source || !source.SourceMap.TryGet(grid.Id, out var reference) ||
            AxamlStyleValues.DataGridName(reference.Element) != grid.Name)
            return Array.Empty<StyleSourceValue>();
        return source.StyleCatalog.Fields.Where(field => field.DataGridOwner == grid.Name);
    }

    internal AxamlColumnOrder? SourceDataGridColumnOrder(DesignControlModel grid)
    {
        if (!IsSourceDataGrid(grid) || _activeAxamlRoundTripDocument is not { } source ||
            !source.SourceMap.TryGet(grid.Id, out var reference) ||
            AxamlStyleValues.DataGridName(reference.Element) != grid.Name || !source.CapabilityReport.CanSafelyPatch)
            return null;
        return source.StyleCatalog.ColumnOrders.GetValueOrDefault(reference.Element);
    }

    internal IReadOnlyList<StyleSourceValue> SourceDataGridColumnFields(DesignControlModel grid)
    {
        if (SourceDataGridColumnOrder(grid) == null) return Array.Empty<StyleSourceValue>();
        var catalog = _activeAxamlRoundTripDocument!.StyleCatalog;
        return catalog.Fields.Concat(catalog.MissingColumnAttributes.Values)
            .Where(f => f.DataGridOwner == grid.Name).OrderBy(f => f.Span.Start).ToArray();
    }

    internal void SaveSourceDataGridColumns(string documentId, DesignControlModel grid, IReadOnlyList<(StyleSourceValue Field, string Value)> changes)
        => SaveSourceDataGridColumnDraft(documentId, grid, SourceDataGridColumnOrder(grid), null, changes);

    internal void SaveSourceDataGridColumnDraft(string documentId, DesignControlModel grid, AxamlColumnOrder? original,
        IReadOnlyList<string>? order, IReadOnlyList<(StyleSourceValue Field, string Value)> changes,
        IReadOnlyList<StyleSourceValue>? unbind = null, AxamlRowCollection? collection = null)
    {
        // Validate the captured syntax revision even for a move without scalar edits.
        if (ActiveDocumentId != documentId || IsBusy || !Controls.Contains(grid) || original == null
            || !ReferenceEquals(original, SourceDataGridColumnOrder(grid)))
            throw new InvalidOperationException("Исходный DataGrid изменился. Откройте редактор колонок заново.");
        var current = SourceDataGridColumnFields(grid).ToHashSet(ReferenceEqualityComparer.Instance);
        var draft = new HashSet<string>(StringComparer.Ordinal);
        var removed = new HashSet<string>(StringComparer.Ordinal);
        if (order != null)
        {
            foreach (var id in original.Origins.Ids.Except(order))
            {
                if (original.DeleteBlockReason(id) is { } reason) throw new InvalidOperationException(reason);
                removed.Add($"column/{original.Origins.Owner}/{id}/");
            }
            foreach (var id in order.Except(original.Origins.Ids))
            {
                if (!original.CanAppend || !AxamlColumnOrder.IsAdded(id))
                    throw new InvalidOperationException("Нельзя добавить колонку в исходный DataGrid.");
                foreach (var field in AxamlStyleValues.DraftFields(original, id)) draft.Add(field.Id);
            }
        }
        bool IsRemoved(string key) => removed.Count > 0 && removed.Contains(key[..(key.LastIndexOf('/') + 1)]);
        if (changes.Any(change => IsRemoved(change.Field.Id) || !current.Contains(change.Field) && !draft.Contains(change.Field.Id)))
            throw new InvalidOperationException("Исходный DataGrid изменился. Откройте редактор колонок заново.");
        unbind ??= Array.Empty<StyleSourceValue>();
        if (unbind.Any(field => !current.Contains(field) || !field.CanRemoveBinding || IsRemoved(field.Id) ||
            changes.Any(change => change.Field.Id == field.Id)))
            throw new InvalidOperationException("Привязка изменилась или требует ручного редактирования в AXAML.");
        var orderChanged = order != null && !original.Origins.Ids.SequenceEqual(order);
        if (collection != null && !original.ItemsSource.Choices.Any(c => ReferenceEquals(c, collection)))
            throw new InvalidOperationException("Список коллекций изменился. Откройте редактор повторно.");
        if (collection != null && collection.Name == original.ItemsSource.Path) collection = null;
        if (collection == null && !orderChanged && changes.Count == 0 && unbind.Count == 0) return;
        var candidate = CreateDocumentFileModel();
        // Preserve the order of surviving attributes. Dictionary.Remove and
        // subsequent insertions could reuse a Binding slot for a later Width.
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var detach = unbind.Select(field => field.Id).ToHashSet(StringComparer.Ordinal);
        var rebind = changes.Where(c => c.Field.Property == "Binding" && c.Field.ColumnAttributeSpan == null)
            .Select(c => c.Field).ToArray();
        var clearMarkers = rebind.Select(field => field.RemovalKey).ToHashSet(StringComparer.Ordinal);
        foreach (var (key, value) in candidate.StyleSourceValues ?? new())
        {
            if (IsRemoved(key) || detach.Contains(key) || clearMarkers.Contains(key)) continue;
            values.Add(key, value);
        }
        foreach (var field in unbind)
        {
            if (candidate.StyleSourceValues?.ContainsKey(field.Id) != true)
                throw new InvalidOperationException("Исходная привязка больше не доступна.");
            // Absence of a key alone must never delete a user attribute.
            if (field.OriginalBinding != null) values[field.RemovalKey] = "1";
        }
        foreach (var (field, value) in changes)
        {
            // Validate against the live dialog even when the last ACK still
            // has an existing binding and would accept a wider expression.
            if (field.IsNewSourceBinding) AxamlStyleValues.ValidateColumnLiteral(field, value, fromEditor: true);
            values[field.Id] = value;
        }
        foreach (var (field, _) in changes)
            original.ValidateRowBinding(field, values, collection?.Schema);
        if (collection != null)
        {
            original.ValidateSourceChange(collection.Schema, order ?? original.Origins.Ids, values, detach);
            AxamlGridItemsSource.Set(candidate.Controls.Single(c => c.Id == grid.Id),
                _activeAxamlRoundTripDocument!.SourceMap.ByControlId[grid.Id], collection.Name);
        }
        // Re-entering a removed binding before its ACK must recover its
        // previous place in the saved snapshot, even between generated fields.
        if (rebind.Length > 0 && _axamlBufferSource is { } buffer && !string.IsNullOrEmpty(_savedSnapshot) &&
            rebind.Any(field => buffer.StyleCatalog.Fields.Any(old => old.Id == field.Id)) &&
            JsonSerializer.Deserialize<DesignerDocumentFileModel>(_savedSnapshot, JsonOptions)?.StyleSourceValues is { } saved)
        {
            var ordered = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var key in saved.Keys)
                if (values.TryGetValue(key, out var value)) ordered.Add(key, value);
            foreach (var pair in values) ordered.TryAdd(pair.Key, pair.Value);
            values = ordered;
        }
        candidate.StyleSourceValues = values;
        if (orderChanged)
        {
            original.WriteOrder(candidate.StyleSourceValues, grid.Id, order!);
            // Compare against the open projection, not the last ACK. A preceding
            // unsent edit may already have made the two columns byte-identical.
            if (AxamlStyleValues.Edits(_activeAxamlRoundTripDocument!, candidate).Count == 0)
                throw new InvalidOperationException("Колонки совпадают в AXAML. Измените свойства, чтобы различать их.");
        }
        if (candidate.StyleSourceValues.Count == 0) candidate.StyleSourceValues = null;
        CommitSourceColumnChanges(candidate);
    }

    private void CommitSourceColumnChanges(DesignerDocumentFileModel candidate)
    {
        // The non-modal Columns window may belong to a different grid.
        // Preserve selection and replace inline callbacks bound to the old syntax.
        if (!CommitAxamlStructure(candidate, null)) throw new InvalidOperationException(StatusText);
        if (IsSourceDataGrid(SelectedControl)) RebuildPropertyGrid("DataGridColumns");
    }
}
