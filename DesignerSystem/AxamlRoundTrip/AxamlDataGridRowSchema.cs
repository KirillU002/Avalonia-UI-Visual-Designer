using FormDesigner.DesignerSystem.Metadata;
using System;
using System.Collections.Generic;
using System.Linq;

namespace FormDesigner.DesignerSystem.AxamlRoundTrip;

// This is evidence from the current project's PE snapshot, never a runtime
// DataContext. An unknown path is still available for manual authoring.
internal sealed record AxamlDataGridRowSchema(string Notice, IReadOnlyList<AxamlRowProperty> Fields)
{
    internal static AxamlDataGridRowSchema Unknown(string reason) => new(reason, Array.Empty<AxamlRowProperty>());

    internal static bool Compatible(AxamlRowProperty field, bool checkBox) =>
        field.AssemblyName == "System.Private.CoreLib" && (checkBox
            ? field.TypeName is "System.Boolean" or "System.Nullable<System.Boolean>"
            : field.TypeName is "System.String" or "System.Byte" or "System.Int16" or "System.Int32" or "System.Int64"
                or "System.Single" or "System.Double" or "System.Decimal" or "System.DateTime");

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
    internal AxamlDataGridRowSchema DataGridRowSchema(AxamlElementSyntax grid)
    {
        if (grid.FindAttribute("ItemsSource") is not { } items ||
            !AxamlStyleValues.TrySimpleColumnBinding(items.Value, out var binding) ||
            grid.Attributes.Any(a => a.Name != "ItemsSource" && (a.Name.EndsWith(".ItemsSource", StringComparison.Ordinal) ||
                AxamlSyntaxDocument.GetLocalName(a.Name) == "ItemsSource")) ||
            grid.Children.Any(c => c.LocalName.EndsWith(".ItemsSource", StringComparison.Ordinal)))
            return AxamlDataGridRowSchema.Unknown("Для подсказок нужен простой Binding в ItemsSource таблицы.");

        AxamlTypeIdentity? model = null;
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
            if (matches is [var match]) model = ProjectType(match.AssemblyName, match.FullName);
            break;
        }
        if (model == null)
            return AxamlDataGridRowSchema.Unknown("Тип контекста не подтверждён. Проверьте x:DataType и сборку проекта.");

        var segments = binding.Path.Split('.');
        for (var i = 0; i < segments.Length; i++)
        {
            var property = model == null ? null : ReadableProperties(model).FirstOrDefault(p => p.Name == segments[i]);
            model = property == null ? null : i == segments.Length - 1
                ? ProjectType(property.ItemAssemblyName, property.ItemTypeName)
                : ProjectType(property.AssemblyName, property.TypeName);
            if (model == null)
                return AxamlDataGridRowSchema.Unknown($"Тип строки для {binding.Path} не подтверждён метаданными проекта.");
        }
        // A setter on a boxed struct mutates only the box. Even a successful
        // DataGrid.CommitEdit does not write the value back into the collection.
        var valueRow = model.BaseType == "System.ValueType";
        var fields = ReadableProperties(model).Where(p => PropertyExpressions.TryBinding(new(p.Name), out _, out _))
            .Select(p => valueRow ? p with { CanWrite = false } : p)
            .OrderBy(p => p.Name, StringComparer.Ordinal).ToArray();
        var notice = $"{binding.Path} · {model.FullName} ({model.AssemblyName})";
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
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<(string, string)>();
        for (AxamlTypeIdentity? current = type; current != null && visited.Add((current.AssemblyName, current.FullName));
            current = current.HasTopLevelBase ? ProjectType(current.BaseAssemblyName, current.BaseType) : null)
        {
            foreach (var group in current.RowProperties.GroupBy(p => p.Name, StringComparer.Ordinal))
                if (seen.Add(group.Key) && group.Take(2).ToArray() is [{ CanRead: true } field])
                    yield return field;
        }
    }
}
