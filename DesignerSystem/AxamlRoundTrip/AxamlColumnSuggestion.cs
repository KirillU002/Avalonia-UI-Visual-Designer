using FormDesigner.DesignerSystem.Metadata;
using System;
using System.Collections.Generic;
using System.Linq;

namespace FormDesigner.DesignerSystem.AxamlRoundTrip;

// A suggestion has no column identity until the user applies the entire draft.
internal sealed record AxamlColumnSuggestion(AxamlRowProperty Field, bool CheckBox, bool Writable, string Binding)
{
    internal static IEnumerable<AxamlColumnSuggestion> From(AxamlDataGridRowSchema schema, bool readOnly)
    {
        foreach (var field in schema.Fields)
        {
            // A two-state checkbox cannot round-trip null.
            var checkBox = field.TypeName == "System.Boolean";
            if (!AxamlDataGridRowSchema.Compatible(field, checkBox)) continue;
            var writable = !readOnly && AxamlDataGridRowSchema.CanWrite(field, checkBox);
            if (AxamlStyleValues.TryEditColumnBinding("", field.Name, writable ? "TwoWay" : "OneWay", out var expression))
                yield return new(field, checkBox, writable, expression);
        }
    }

    // Only direct column bindings reserve paths. A DataTemplate can have its
    // own DataContext. Never infer a binding from its content or a header.
    internal static HashSet<string>? BoundPaths(AxamlColumnOrder columns, IReadOnlyList<string> order,
        IReadOnlyDictionary<string, string> draftBindings)
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        var retained = order.ToHashSet(StringComparer.Ordinal);
        for (var i = 0; i < columns.Elements.Count; i++)
        {
            var id = columns.Origins.Ids[i];
            if (!retained.Contains(id)) continue;
            var element = columns.Elements[i];
            if (element.Children.Any(c => c.LocalName == "Binding" || c.LocalName.EndsWith(".Binding", StringComparison.Ordinal)) ||
                element.Attributes.Any(a => a.Name != "Binding" && !a.Name.StartsWith("xmlns:", StringComparison.Ordinal) &&
                    (AxamlSyntaxDocument.GetLocalName(a.Name) == "Binding" || a.Name.EndsWith(".Binding", StringComparison.Ordinal))))
                return null;
            // Bindings outside the editable projection (including compiled
            // scopes) still occupy a path. Fail closed on opaque expressions.
            if (!draftBindings.ContainsKey(id) && element.GetAttributeValue("Binding") is { } expression &&
                !Reserve(expression)) return null;
        }
        foreach (var expression in draftBindings.Values)
            if (expression.Length != 0 && !Reserve(expression)) return null;
        return paths;

        bool Reserve(string expression)
        {
            if (!PropertyExpressions.TryParseBinding(expression, out var binding)) return false;
            // A binding to a named element or relative source is not a
            // reference to the same-named property of the row.
            if (binding.ElementName.Length == 0 && binding.RelativeSource.Length == 0)
                paths.Add(binding.Path);
            return true;
        }
    }

    internal void Append(AxamlColumnOrder columns, List<string> order, List<(StyleSourceValue Field, string Value)> changes)
    {
        var id = AxamlColumnOrder.NewId(CheckBox);
        order.Add(id);
        foreach (var field in AxamlStyleValues.DraftFields(columns, id))
        {
            if (field.Property == "Header") changes.Add((field, Field.Name));
            if (field.Property == "Binding") changes.Add((field, Binding));
            if (field.Property == "IsReadOnly" && !Writable) changes.Add((field, "True"));
        }
    }
}
