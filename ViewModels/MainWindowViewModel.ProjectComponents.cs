using CommunityToolkit.Mvvm.Input;
using FormDesigner.DesignerSystem.AxamlRoundTrip;
using FormDesigner.DesignerSystem.Hosting;
using FormDesigner.Models;
using FormDesigner.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace FormDesigner.ViewModels;

public partial class MainWindowViewModel
{
    private AxamlTypeRecognition? _standaloneUiCatalog;
    private AxamlTypeRecognition? _toolboxAxamlCatalog;
    private long _standaloneUiCatalogRevision;
    public ObservableCollection<string> ImportedUiLibraries { get; } = new();
    public bool CanOpenAxamlProject => _hostServices is StandaloneDesignerHostServices;
    public bool CanManageImportedUiLibraries => CanOpenAxamlProject && !IsAxamlRoundTripDocument;
    private AxamlTypeRecognition? ActiveUiCatalog => ActiveAxamlSourceDocument?.Recognition ?? _standaloneUiCatalog;

    internal static bool IsProjectToolboxId(string type) => type.StartsWith("project-ui:", StringComparison.Ordinal);
    private ProjectControlDescriptor? FindToolboxProjectComponent(string id) =>
        IsProjectToolboxId(id) ? ActiveUiCatalog?.ProjectControls.FirstOrDefault(c => c.Id == id) : null;

    public bool CanInsertAxamlToolboxItem(string type) => AxamlStructuralPolicy.CanInsertToolboxItem(type)
        || ActiveAxamlSourceDocument is { } source && (AxamlStructuralPolicy.CanCreate(type, source.Recognition)
            || FindToolboxProjectComponent(type)?.CanInsert == true);

    private void AddProjectToolboxItems(Dictionary<string, ToolboxGroupModel> groups)
    {
        _toolboxAxamlCatalog = ActiveAxamlSourceDocument?.Recognition;
        if (IsTemplateDraft || ActiveUiCatalog is not { } catalog) return;
        var query = ToolboxSearchText?.Trim() ?? "";

        foreach (var component in catalog.ProjectControls.Where(c => c.Kind != "Window"))
        {
            var identity = component.Identity;
            var title = component.Source switch
            {
                ComponentAssemblySource.Project => "Компоненты проекта",
                ComponentAssemblySource.ProjectReference => "Компоненты зависимых проектов",
                ComponentAssemblySource.Package or ComponentAssemblySource.RuntimeReference => "Сторонние библиотеки",
                _ => "Импортированные DLL"
            };
            if (query.Length > 0 && !identity.FullName.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !identity.AssemblyName.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !component.Kind.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !title.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
            if (!groups.TryGetValue(title, out var group))
            {
                group = new ToolboxGroupModel(title, component.Source.ToString(), "DLL", 100 + (int)component.Source);
                groups.Add(title, group);
            }

            var item = new ToolboxItem
            {
                Title = identity.Name,
                Type = component.Id,
                TypeLabel = identity.AssemblyName,
                Category = component.Kind,
                Description = identity.FullName + " · " + identity.AssemblyName + "\n" + title + " · " + component.Kind
                    + (component.AssemblyVersion is { } version ? " · " + version : "")
                    + (component.PackageIdentity is { } package ? "\nNuGet · " + package : "")
                    + (catalog.RuntimeContext is not null && AxamlTypeRecognition.IsProjectDependency(component.Source) && identity.HasPublicDefaultConstructor
                        ? "\nНативный снимок размещённого компонента требует разрешения." : "\nМетаданные доступны для просмотра."),
                ProviderId = group.ProviderId,
                ProviderBadge = "DLL",
                ProjectInsertionAvailable = component.CanInsert && IsAxamlRoundTripDocument
            };
            ToolboxItems.Add(item);
            group.Items.Add(item);
        }
    }

    public bool TryBeginProjectToolboxDrag(ToolboxItem item)
    {
        if (!IsProjectToolboxId(item.Type) || item.ProjectInsertionAvailable) return true;
        var catalog = ActiveUiCatalog;
        if (catalog != null && FindToolboxProjectComponent(item.Type) is { } component)
            StatusText = item.Description + "\n" + string.Join(", ", catalog.GetProperties(component.Identity).Take(12));
        return false;
    }

    private AxamlSourceReference? SelectedProjectSource =>
        SelectedControl != null && ActiveAxamlSourceDocument?.SourceMap.TryGet(SelectedControl.Id, out var reference) == true
        && reference.ProjectComponent != null ? reference : null;

    private IEnumerable<PropertyGridRowViewModel> ProjectComponentRows(AxamlSourceReference reference, DesignControlModel control)
    {
        var source = ActiveAxamlSourceDocument!;
        var identity = reference.ProjectComponent!.Identity;
        yield return CreateReadOnlyRow(PropertyGridCategoryCommon, "ProjectComponent", "Тип", identity.FullName,
            identity.AssemblyName + " · Нативный снимок запрашивается отдельно.");
        var editedAttributes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in AxamlRoundTripPropertyMap.PropertiesFor(reference.PropertyType))
        {
            if (!reference.Capability.CanEditProperty(property.Key)) continue;
            var attribute = property.ResolveExistingAttribute(reference.Element);
            if (attribute == null) continue;
            editedAttributes.Add(attribute.Name);
            yield return CreateTextRow(PropertyGridCategoryLayout, property.Key, attribute.Name, property.Read(control),
                "Локальное значение AXAML. Изменение проверяется и сохраняется точечным patch.",
                value => property.TryWrite(control, value));
        }
        foreach (var attribute in reference.Element.Attributes.Where(a => !editedAttributes.Contains(a.Name)))
        {
            var value = attribute.Value;
            var row = CreateReadOnlyRow(PropertyGridCategoryCommon, "ProjectAttribute." + attribute.Name, attribute.Name, value,
                "Исходный AXAML · " + ClassifySourceExpression(value));
            yield return row;
        }
        foreach (var property in source.Recognition.GetProperties(identity))
            yield return CreateReadOnlyRow(PropertyGridCategoryAdvanced, "ProjectMetadata." + property, property, "",
                "Метаданные сборки · значения экземпляра недоступны.");
    }

    [RelayCommand]
    private async Task ImportUiLibrariesAsync()
    {
        if (!CanManageImportedUiLibraries) return;
        var revision = _standaloneUiCatalogRevision;
        var files = await _hostServices.FilePicker.OpenFilesAsync(new DesignerOpenFilePickerOptions(
            "Метаданные визуальных компонентов", new[] { new DesignerFileTypeFilter("Сборка .NET", new[] { "dll" }) }));
        if (!CanManageImportedUiLibraries || revision != _standaloneUiCatalogRevision || files.Count == 0) return;
        await RefreshUiCatalogAsync(ImportedUiLibraries.Concat(files.Select(f => f.LocalPath).OfType<string>())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    [RelayCommand]
    private Task RefreshUiLibrariesAsync() => RefreshUiCatalogAsync(ImportedUiLibraries.ToArray());

    [RelayCommand]
    private Task RemoveUiLibraryAsync(string? path) => RefreshUiCatalogAsync(ImportedUiLibraries
        .Where(file => !string.Equals(file, path, StringComparison.OrdinalIgnoreCase)).ToArray());

    private async Task RefreshUiCatalogAsync(string[] paths)
    {
        var revision = ++_standaloneUiCatalogRevision;
        var catalog = await Task.Run(() =>
        {
            var result = new AxamlTypeRecognition();
            foreach (var file in paths)
                try { result.InspectAssembly(file); }
                catch (Exception error) when (ProjectAssemblyDiscovery.IsReadError(error))
                { result.Diagnostics.Add(Path.GetFileName(file) + " · " + error.Message); }
            _ = result.ProjectControls.Count;
            return result;
        });
        if (revision != _standaloneUiCatalogRevision || !CanManageImportedUiLibraries) return;
        _standaloneUiCatalog = catalog;
        ImportedUiLibraries.Clear();
        foreach (var path in paths) ImportedUiLibraries.Add(path);
        RefreshToolboxItemsFromRegistry();
        StatusText = catalog.Diagnostics.Count == 0 ? $"Обнаружено визуальных типов в DLL: {catalog.ProjectControls.Count}."
            : string.Join(Environment.NewLine, catalog.Diagnostics);
    }

    private void ClearStandaloneUiLibraries()
    {
        _standaloneUiCatalogRevision++;
        if (_standaloneUiCatalog == null) return;
        _standaloneUiCatalog = null;
        ImportedUiLibraries.Clear();
        RefreshToolboxItemsFromRegistry();
    }
}
