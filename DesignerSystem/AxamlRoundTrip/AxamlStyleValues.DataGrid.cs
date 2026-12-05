using Avalonia.Controls;
using FormDesigner.DesignerSystem.Metadata;
using System;
using System.Globalization;
using System.Linq;

namespace FormDesigner.DesignerSystem.AxamlRoundTrip;

public sealed partial class AxamlStyleValues
{
    private void ReadDataGridColumnValues(AxamlSyntaxDocument syntax)
    {
        var namedGrids = AxamlImportStructureReport.Descendants(syntax.Root)
            .Where(node => node.LocalName == "DataGrid" && AxamlTypeRecognition.FrameworkType(node.NamespaceUri, "DataGrid") == typeof(DataGrid))
            .Select(node => (Node: node, Name: PropertyExpressionProjection.XamlAttribute(node,"Name") ?? node.GetAttributeValue("Name")))
            .Where(candidate => !string.IsNullOrEmpty(candidate.Name))
            .GroupBy(candidate => candidate.Name, StringComparer.Ordinal);
        foreach (var owner in namedGrids.Where(group => group.Count() == 1))
        {
            var slots = owner.Single().Node.Children.Where(node => node.LocalName == "DataGrid.Columns" &&
                AxamlTypeRecognition.FrameworkType(node.NamespaceUri, "DataGrid") == typeof(DataGrid)).ToArray();
            if (slots.Length != 1) continue;
            for (var index = 0; index < slots[0].Children.Count; index++)
            {
                var column = slots[0].Children[index];
                var type = AxamlTypeRecognition.FrameworkType(column.NamespaceUri, column.LocalName);
                if (type != typeof(DataGridTextColumn) && type != typeof(DataGridCheckBoxColumn)
                    && type != typeof(DataGridTemplateColumn)) continue;
                foreach (var attribute in column.Attributes)
                {
                    if (attribute.Name == "Binding" && HasCompiledBindingContext(column)) continue;
                    if (!TryReadReversibleScalar(attribute.Value, attribute.Quote, out var value) ||
                        !TryReadDataGridColumnValue(attribute.Name, value, out _)) continue;
                    Fields.Add(new($"column/{owner.Key}/{index}/{attribute.Name}", $"Колонка {index + 1} · {attribute.Name}",
                        value, attribute.ValueSpan, attribute.Quote, null, null, attribute.Name, DataGridOwner: owner.Key));
                }
            }
        }
    }

    private static bool HasCompiledBindingContext(AxamlElementSyntax element)
    {
        for (AxamlElementSyntax? current = element; current is not null; current = current.Parent)
            if (PropertyExpressionProjection.XamlAttribute(current, "CompileBindings") is { } value)
                return !string.Equals(value, "False", StringComparison.OrdinalIgnoreCase);
        return false;
    }

    internal static bool TryReadDataGridColumnValue(string name, string text, out object? value)
    {
        value = null;
        if (name == "Binding" && PropertyExpressions.TryParseBinding(text, out var binding)
            && binding.ConverterKey.Length == 0 && binding.ElementName.Length == 0 && binding.RelativeSource.Length == 0
            && !text.Contains("{x:Null}", StringComparison.Ordinal))
        { value = binding; return true; }
        if (text.Length > 1024 || text.TrimStart().StartsWith('{')) return false;
        if (name is "Header" or "SortMemberPath") { value = text; return true; }
        if (name is "CanUserSort" or "CanUserResize" or "CanUserReorder" or "IsReadOnly" or "IsVisible"
            && bool.TryParse(text, out var flag)) { value = flag; return true; }
        if (name is "MinWidth" or "MaxWidth" && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var extent)
            && double.IsFinite(extent) && extent >= 0 && extent <= 1e6)
        { value = extent; return true; }
        if (name != "Width") return false;
        if (text == "Auto") { value = DataGridLength.Auto; return true; }
        if (text == "SizeToCells") { value = DataGridLength.SizeToCells; return true; }
        if (text == "SizeToHeader") { value = DataGridLength.SizeToHeader; return true; }
        var star = text.EndsWith('*');
        var number = star ? text[..^1] : text;
        if (star && number.Length == 0) number = "1";
        if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var size) ||
            !double.IsFinite(size) || size < 0 || size > 1e6)
            return false;
        value = new DataGridLength(size, star ? DataGridLengthUnitType.Star : DataGridLengthUnitType.Pixel);
        return true;
    }
}
