using FormDesigner.DesignerSystem.Metadata;
using System;
using System.Collections.Generic;
using System.Linq;

namespace FormDesigner.DesignerSystem.AxamlRoundTrip;

internal sealed record AxamlRowCollection(string Name, string TypeName, AxamlDataGridRowSchema Schema);

// This is evidence from the current project's PE snapshot, never a runtime
// DataContext. An unknown path is still available for manual authoring.
internal sealed record AxamlDataGridRowSchema(string Notice, IReadOnlyList<AxamlRowProperty> Fields)
{
    internal static AxamlDataGridRowSchema Unknown(string reason) => new(reason, Array.Empty<AxamlRowProperty>());

    // Unknown metadata must not change an authored checkbox setting.
    internal static bool? ThreeState(AxamlRowProperty? field) => field switch
    {
        { AssemblyName: "System.Private.CoreLib", TypeName: "System.Boolean" } => false,
        { AssemblyName: "System.Private.CoreLib", TypeName: "System.Nullable<System.Boolean>" } => true,
        _ => null
    };

    internal bool? ThreeStateFor(string path) => ThreeState(Fields.FirstOrDefault(f => f.Name == path));

    internal static bool Compatible(AxamlRowProperty field, bool checkBox) => checkBox
        ? ThreeState(field).HasValue
        : field.AssemblyName == "System.Private.CoreLib" && field.TypeName is
            "System.String" or "System.Byte" or "System.Int16" or "System.Int32" or "System.Int64"
            or "System.Single" or "System.Double" or "System.Decimal" or "System.DateTime";

    // Conversion from typed values to text is useful for display. Do not
    // promise conversion of edited strings back to arbitrary CLR types.
    internal static bool CanWrite(AxamlRowProperty field, bool checkBox) =>
        Compatible(field, checkBox) && field.CanWrite && (checkBox || field.TypeName == "System.String");

    internal string? Error(string path, string? mode, bool checkBox)
    {
        var field = Fields.FirstOrDefault(f => f.Name == path);
        if (field == null) return null;
        if (!Compatible(field, checkBox))
            return $"Поле {path} ({field.TypeName}) несовместимо с этой колонкой.";
        if (!CanWrite(field, checkBox) && mode is not ("OneWay" or "OneTime"))
            return $"Для {path} доступно только чтение. Выберите OneWay или OneTime.";
        return null;
    }
}

public sealed partial class AxamlTypeRecognition
{
    internal IReadOnlyList<AxamlRowCollection> DataGridCollections(AxamlElementSyntax grid)
    {
        // A new unprefixed {Binding} must resolve to Avalonia, including when
        // the DataGrid itself is prefixed. Never introduce a namespace here.
        if (grid.LocalName != "DataGrid" || !AxamlControlMetadata.IsFrameworkNamespace(grid) ||
            AxamlStructuralPolicy.Namespaces(grid).GetValueOrDefault("xmlns") != FrameworkUri)
            return Array.Empty<AxamlRowCollection>();
        for (var node = grid; node.Parent != null; node = node.Parent)
            if (node.Attributes.Any(a => a.Name == "xmlns" || a.Name.StartsWith("xmlns:", StringComparison.Ordinal)))
                return Array.Empty<AxamlRowCollection>();

        if (DataGridModel(grid) is not { } model) return Array.Empty<AxamlRowCollection>();
        var choices = new List<AxamlRowCollection>();
        foreach (var property in ReadableProperties(model))
        {
            // Only the PE decoder's supported collection signatures carry an
            // item identity. A collection getter is enough, even without a setter.
            if (property.ItemTypeName == null || !IsBindingMember(property.Name) ||
                ProjectType(property.ItemAssemblyName, property.ItemTypeName) is not { } row) continue;
            var schema = RowSchema(property.Name, row);
            if (schema.Fields.Any(f => AxamlDataGridRowSchema.Compatible(f, false) || AxamlDataGridRowSchema.Compatible(f, true)))
                choices.Add(new(property.Name, property.TypeName, schema));
        }
        return choices.OrderBy(c => c.Name, StringComparer.Ordinal).ToArray();
    }

    internal AxamlDataGridRowSchema DataGridRowSchema(AxamlElementSyntax grid)
    {
        if (grid.FindAttribute("ItemsSource") is not { } items ||
            !AxamlStyleValues.TrySimpleColumnBinding(items.Value, out var binding) ||
            grid.Attributes.Any(a => a.Name != "ItemsSource" && (a.Name.EndsWith(".ItemsSource", StringComparison.Ordinal) ||
                AxamlSyntaxDocument.GetLocalName(a.Name) == "ItemsSource")) ||
            grid.Children.Any(c => c.LocalName.EndsWith(".ItemsSource", StringComparison.Ordinal)))
            return AxamlDataGridRowSchema.Unknown("Для подсказок нужен простой Binding в ItemsSource таблицы.");

        var model = DataGridModel(grid);
        if (model == null)
            return AxamlDataGridRowSchema.Unknown("Тип контекста не подтверждён. Проверьте x:DataType и сборку проекта.");

        var segments = binding.Path.Split('.');
        for (var i = 0; i < segments.Length; i++)
        {
            var property = ReadableProperties(model).FirstOrDefault(p => p.Name == segments[i]);
            model = property == null ? null : i == segments.Length - 1
                ? ProjectType(property.ItemAssemblyName, property.ItemTypeName)
                : ProjectType(property.AssemblyName, property.TypeName);
            if (model == null)
                return AxamlDataGridRowSchema.Unknown($"Тип строки для {binding.Path} не подтверждён метаданными проекта.");
        }
        return RowSchema(binding.Path, model);
    }

    private AxamlTypeIdentity? DataGridModel(AxamlElementSyntax grid)
    {
        for (AxamlElementSyntax? node = grid; node != null; node = node.Parent)
        {
            if (AxamlControlMetadata.HasSourceValue(node, "DataContext") ||
                node.Attributes.Any(a => a.Name.EndsWith(":DataContext", StringComparison.Ordinal)) ||
                node.LocalName is "DataTemplate" or "ControlTemplate" or "ItemsPanelTemplate") break;
            var directives = node.Attributes.Where(a => a.Name.EndsWith(":DataType", StringComparison.Ordinal)).ToArray();
            if (directives.Length == 0) continue;
            if (directives.Length != 1 || PropertyExpressionProjection.XamlAttribute(node, "DataType") is not { } name) break;
            var parts = name.Split(':');
            if (parts.Length != 2 || parts.Any(string.IsNullOrEmpty)) break;
            var uri = AxamlStructuralPolicy.Namespaces(node).GetValueOrDefault("xmlns:" + parts[0]);
            if (uri == null) break;
            // Do not probe plugins or load assemblies when opening fx.
            var matches = _libraries.Values.Where(l => IsProjectDependency(l.Source))
                .SelectMany(l => l.Types[parts[1]]).Where(t => Matches(t, uri, _projectAssembly)).Take(2).ToArray();
            return matches is [var match] ? ProjectType(match.AssemblyName, match.FullName) : null;
        }
        return null;
    }

    // The path codec also accepts nested paths and indexers, neither of
    // which should be inferred from a single name in arbitrary metadata.
    private static bool IsBindingMember(string name) =>
        name.Length != 0 && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') &&
        PropertyExpressions.TryBinding(new(name), out _, out _);

    private AxamlDataGridRowSchema RowSchema(string path, AxamlTypeIdentity model)
    {
        // A setter on a boxed struct mutates only the box. Even a successful
        // DataGrid.CommitEdit does not write the value back into the collection.
        var valueRow = model.BaseType == "System.ValueType";
        var fields = ReadableProperties(model).Where(p => IsBindingMember(p.Name))
            .Select(p => valueRow ? p with { CanWrite = false } : p)
            .OrderBy(p => p.Name, StringComparer.Ordinal).ToArray();
        var notice = $"{path} · {model.FullName} ({model.AssemblyName})";
        return new(valueRow ? notice + " Строка-структура доступна только для чтения." : notice, fields);
    }

    private AxamlTypeIdentity? ProjectType(string? assembly, string? fullName)
    {
        if (string.IsNullOrEmpty(assembly) || string.IsNullOrEmpty(fullName)) return null;
        var matches = _libraries.Values.Where(l => IsProjectDependency(l.Source) &&
            string.Equals(l.Name, assembly, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches is not [var library]) return null;
        var name = fullName[(fullName.LastIndexOf('.') + 1)..];
        return library.Types[name].Where(t => t.FullName == fullName).Take(2).ToArray() is [var type] ? type : null;
    }

    private IEnumerable<AxamlRowProperty> ReadableProperties(AxamlTypeIdentity type)
    {
        var properties = new Dictionary<string, AxamlRowProperty?>(StringComparer.Ordinal);
        var visited = new HashSet<(string, string)>();
        for (AxamlTypeIdentity? current = type; current != null && visited.Add((current.AssemblyName, current.FullName));
            current = current.HasTopLevelBase ? ProjectType(current.BaseAssemblyName, current.BaseType) : null)
        {
            foreach (var group in current.RowProperties.GroupBy(p => p.Name, StringComparer.Ordinal))
            {
                // A hidden member with a different signature can bind differently
                // in compiled and reflection modes. Accept matching overrides only.
                var member = group.Take(2).ToArray() is [{ CanRead: true } field] ? field : null;
                if (!properties.TryAdd(group.Key, member) && properties[group.Key] != member)
                    properties[group.Key] = null;
            }
        }
        return properties.Values.OfType<AxamlRowProperty>();
    }
}
