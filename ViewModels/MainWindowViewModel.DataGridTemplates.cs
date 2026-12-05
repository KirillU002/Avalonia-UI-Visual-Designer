using Avalonia.Controls.Templates;
using FormDesigner.DesignerSystem.Metadata;
using FormDesigner.Models;
using FormDesigner.PluginContracts;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;

namespace FormDesigner.ViewModels;

public partial class MainWindowViewModel
{
    private IReadOnlyList<BindingEditorValue> DataGridSelectedRowPaths(string targetId)
    {
        if (IsTemplateDraft || IsAxamlRoundTripDocument || !ShouldExportRealDataGrid) return Array.Empty<BindingEditorValue>();
        var names = Controls.ToLookup(GetExportControlName, StringComparer.Ordinal);
        var paths = new List<BindingEditorValue>();
        foreach (var grid in Controls.Where(c => c.Id != targetId && c.Type == DesignerControlTypes.DataGrid))
        {
            var name = GetExportControlName(grid);
            if (names[name].Count() != 1 || GetBindingSource(grid.BindingSourceId) is not { } source) continue;
            var context = GetCrudGenerationContext(source);
            foreach (var field in (context?.Fields ?? source.Fields.ToList()).Where(f => f.CanRead))
            {
                var path = "SelectedItem." + (context is null ? field.Path : GetGeneratedRowPropertyName(field));
                var binding = new BindingEditorValue(path, "OneWay", ElementName: name);
                if (PropertyExpressions.TryBinding(binding, out _, out _)) paths.Add(binding);
            }
        }
        return paths;
    }

    private static string DataGridColumnBindingAttribute(BindingFieldModel field, string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        if (field.ColumnKind is null && field.ColumnBindingMode is null && field.ColumnFallbackValue is null)
            return $" Binding=\"{{Binding {EscapeXml(path)}}}\"";
        var binding = new BindingEditorValue(path, field.ColumnBindingMode ?? "Default", FallbackValue: field.ColumnFallbackValue,
            TargetNullValue: field.NullText.Length == 0 ? null : field.NullText,
            StringFormat: field.FormatString.Length == 0 ? null : field.FormatString);
        if (!PropertyExpressions.TryBinding(binding, out var markup, out var error))
            throw new InvalidOperationException($"Колонка «{field.Header}». {error}");
        return $" Binding=\"{EscapeXml(markup)}\"";
    }

    private bool SupportsTemplateDescriptor(string type) => IsDataGridCellDraft
        ? ItemTemplateDesign.SupportsCellDescriptor(type) : ItemTemplateDesign.SupportsDescriptor(type);

    public MainWindowViewModel OpenDataGridCellTemplate(ItemTemplateDesign? template, IReadOnlyList<BindingFieldModel> schema)
    {
        if (IsBusy || HasImportedStyleScope || IsTemplateDraft) throw new InvalidOperationException("Этот документ недоступен для визуального редактирования шаблона.");
        template ??= new();
        template.Validate("DataGrid", isCell: true);
        return CreateTemplateDraft(_registry, template, _formAppearance, schema.Select(f => f.Clone()).ToArray());
    }

    public ItemTemplateDesign CaptureDataGridCellTemplate()
    {
        if (!IsDataGridCellDraft) throw new InvalidOperationException("Сначала откройте шаблон ячейки.");
        var doc = CreatePreviewDocumentSnapshot();
        var template = new ItemTemplateDesign { Controls = doc.Controls, Rows = doc.SurfaceGridRowDefinitions, Columns = doc.SurfaceGridColumnDefinitions };
        template.Validate("DataGrid", isCell: true);
        BuildItemTemplate();
        return template;
    }

    internal static IDataTemplate CompileDataGridCellTemplate(IDesignerRegistry registry, ItemTemplateDesign template,
        FormAppearance? appearance, bool dictionaryRows)
    {
        var markup = GenerateItemTemplate(registry, "DataGrid", template, appearance, isCell: true);
        if (dictionaryRows) RewriteCellBindings(markup, path => "[" + path + "]");
        return CompileTemplateProjection(markup, appearance);
    }

    private void AppendAuthoredCellTemplate(System.Text.StringBuilder output, string property, ItemTemplateDesign? template,
        CrudGenerationContext? context, int indentation)
    {
        if (template is null) return;
        var markup = GenerateItemTemplate(_registry, "DataGrid", template, _formAppearance, isCell: true);
        if (context is not null)
        {
            var fields = context.Fields.ToDictionary(f => f.Path, GetGeneratedRowPropertyName, StringComparer.Ordinal);
            RewriteCellBindings(markup, path => fields.TryGetValue(path, out var generated)
                ? generated : throw new InvalidOperationException($"Шаблон колонки DataGrid содержит путь «{path}», отсутствующий в схеме строки."));
        }
        // Serialize in the same default namespace as the generated Window. The
        // runtime AXAML loader requires namespace declarations on the root only.
        var scope = new XElement(Av + "Window", new XAttribute("xmlns", Av.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "x", Xaml.NamespaceName),
            new XElement(Av + ("DataGridTemplateColumn." + property), markup));
        var serialized = scope.ToString(SaveOptions.DisableFormatting | SaveOptions.OmitDuplicateNamespaces);
        output.Append(Indent(indentation)).AppendLine(serialized[(serialized.IndexOf('>') + 1)..^"</Window>".Length]);
    }

    private static void RewriteCellBindings(XElement template, Func<string, string> map)
    {
        foreach (var attribute in template.Descendants().Attributes())
        {
            if (!PropertyExpressions.TryParseBinding(attribute.Value, out var binding) || binding.Path is "" or "."
                || binding.ElementName.Length != 0 || binding.RelativeSource.Length != 0) continue;
            var path = map(binding.Path);
            if (path == binding.Path) continue;
            if (!PropertyExpressions.TryBinding(binding with { Path = "_" }, out var serialized, out var error))
                throw new InvalidOperationException(error);
            // Legacy Preview binds to a Dictionary. Accept the path only from the
            // restricted authoring grammar and substitute the indexer in the reviewed Binding.
            if (path.StartsWith('[') && binding.Path.Contains('['))
                throw new InvalidOperationException("Индексы в Binding шаблона доступны в AXAML Preview и приложении, когда их предоставляет runtime-тип строки.");
            attribute.Value = "{Binding Path=" + path + serialized["{Binding Path=_".Length..];
        }
    }
}
