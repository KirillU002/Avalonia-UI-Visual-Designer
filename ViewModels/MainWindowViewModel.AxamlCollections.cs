using FormDesigner.DesignerSystem.AxamlRoundTrip;
using FormDesigner.Models;
using System;
using System.Collections.Generic;
using System.Linq;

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
                "Добавление, удаление, порядок и свойства колонок исходного AXAML.", "Изменить колонки…", PropertyGridEditorKind.ColumnCollection);
            foreach (var field in StyleFields.Where(field => field.DataGridOwner == control.Name))
                yield return CreateTextRow(PropertyGridCategoryData, field.Id, field.Label, field.Value,
                    "Точечное изменение поддерживаемого свойства колонки AXAML.", value => SaveSourceStyleValue(documentId, field, value));
        }
        if(ImportedCollectionKind(control,"Items").Length==0)yield break;
        var reason=CollectionReadOnlyReason(control,"Items");
        yield return reason.Length==0?CreateActionRow(PropertyGridCategoryData,"Items","Items","",
            "Точечное добавление, удаление и перемещение простых элементов Items.", "Изменить коллекцию…")
            :CreateReadOnlyRow(PropertyGridCategoryData,"Items","Items","Source collection",reason);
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
        IReadOnlyList<string>? order, IReadOnlyList<(StyleSourceValue Field, string Value)> changes)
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
        var orderChanged = order != null && !original.Origins.Ids.SequenceEqual(order);
        if (!orderChanged && changes.Count == 0) return;
        var candidate = CreateDocumentFileModel();
        candidate.StyleSourceValues = new(candidate.StyleSourceValues ?? new());
        foreach (var key in candidate.StyleSourceValues.Keys.Where(IsRemoved).ToArray())
            candidate.StyleSourceValues.Remove(key);
        foreach (var (field, value) in changes) candidate.StyleSourceValues[field.Id] = value;
        if (orderChanged)
        {
            original.WriteOrder(candidate.StyleSourceValues, grid.Id, order!);
            // Compare against the open projection, not the last ACK. A preceding
            // unsent edit may already have made the two columns byte-identical.
            if (AxamlStyleValues.Edits(_activeAxamlRoundTripDocument!, candidate).Count == 0)
                throw new InvalidOperationException("Колонки совпадают в AXAML. Измените свойства, чтобы различать их.");
        }
        if (candidate.StyleSourceValues.Count == 0) candidate.StyleSourceValues = null;
        if (!CommitAxamlStructure(candidate, grid.Id)) throw new InvalidOperationException(StatusText);
    }
}
