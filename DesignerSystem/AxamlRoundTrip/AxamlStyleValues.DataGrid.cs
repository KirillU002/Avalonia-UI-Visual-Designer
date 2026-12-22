using Avalonia.Controls;
using FormDesigner.DesignerSystem.Metadata;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Xml;

namespace FormDesigner.DesignerSystem.AxamlRoundTrip;

public sealed partial class AxamlStyleValues
{
    // Candidates belong to this exact syntax tree. They never enter the document
    // snapshot until the user supplies a value in the Columns dialog.
    internal Dictionary<string, StyleSourceValue> MissingColumnAttributes { get; } = new(StringComparer.Ordinal);
    internal Dictionary<AxamlElementSyntax, AxamlColumnOrder> ColumnOrders { get; } = new();
    private static readonly string[] OptionalColumnProperties = { "Header", "Width", "IsReadOnly", "IsVisible" };

    internal static string? DataGridName(AxamlElementSyntax element) =>
        PropertyExpressionProjection.XamlAttribute(element, "Name") ?? element.GetAttributeValue("Name");

    private void ReadDataGridColumnValues(AxamlSyntaxDocument syntax, IReadOnlyDictionary<AxamlElementSyntax, AxamlColumnOrigins>? columnOwners)
    {
        var namedGrids = AxamlImportStructureReport.Descendants(syntax.Root)
            .Where(node => node.LocalName == "DataGrid" && (node.NamespaceUri.Length != 0 || node.LegacyUnqualified)
                && AxamlTypeRecognition.FrameworkType(node.NamespaceUri, "DataGrid") == typeof(DataGrid))
            .Select(node => (Node: node, Name: DataGridName(node)))
            .Where(candidate => !string.IsNullOrEmpty(candidate.Name))
            .GroupBy(candidate => candidate.Name, StringComparer.Ordinal);
        foreach (var owner in namedGrids.Where(group => group.Count() == 1))
        {
            var grid = owner.Single().Node;
            var slots = grid.Children.Where(node => node.LocalName == "DataGrid.Columns" &&
                (node.NamespaceUri.Length != 0 || node.LegacyUnqualified) &&
                AxamlTypeRecognition.FrameworkType(node.NamespaceUri, "DataGrid") == typeof(DataGrid)).ToArray();
            if (slots.Length != 1) continue;
            var order = new AxamlColumnOrder(slots[0], owner.Key!, columnOwners?.GetValueOrDefault(grid));
            ColumnOrders.Add(grid, order);
            for (var index = 0; index < slots[0].Children.Count; index++)
            {
                var column = slots[0].Children[index];
                if (column.NamespaceUri.Length == 0 && !column.LegacyUnqualified) continue;
                var type = AxamlTypeRecognition.FrameworkType(column.NamespaceUri, column.LocalName);
                if (type != typeof(DataGridTextColumn) && type != typeof(DataGridCheckBoxColumn)
                    && type != typeof(DataGridTemplateColumn)) continue;
                var prefix = $"column/{order.Origins.Owner}/{order.Origins.Ids[index]}/";
                var label = $"Колонка {index + 1} · ";
                foreach (var attribute in column.Attributes)
                {
                    if (attribute.Name == "Binding" && HasCompiledBindingContext(column)) continue;
                    if (!TryReadReversibleScalar(attribute.Value, attribute.Quote, out var value) ||
                        !TryReadDataGridColumnValue(attribute.Name, value, out _)) continue;
                    Fields.Add(new(prefix + attribute.Name, label + attribute.Name,
                        value, attribute.ValueSpan, attribute.Quote, null, null, attribute.Name, DataGridOwner: owner.Key)
                        { ColumnAttributeSpan = attribute.FullSpan });
                }
                if (type == typeof(DataGridTemplateColumn)) continue;
                var last = column.Attributes.LastOrDefault();
                var start = last?.FullSpan.End ?? column.OpeningTagSpan.Start + 1 + column.Name.Length;
                foreach (var property in OptionalColumnProperties)
                {
                    // Opaque expressions and property elements already occupy the property.
                    if (AxamlControlMetadata.HasSourceValue(column, property) ||
                        column.Attributes.Any(a => AxamlSyntaxDocument.GetLocalName(a.Name) == property)) continue;
                    var id = prefix + property;
                    MissingColumnAttributes.Add(id, new(id, label + property, "", new(start, 0), last?.Quote ?? '"',
                        null, null, property, DataGridOwner: owner.Key));
                }
            }
        }
    }

    private void ApplyColumnOrders(AxamlRoundTripDocument source, Dictionary<string, string> values,
        List<AxamlTextEdit> edits, HashSet<string> unknown)
    {
        if (ColumnOrders.Count == 0) return;
        foreach (var reference in source.SourceMap.Controls)
        {
            if (!ColumnOrders.TryGetValue(reference.Element, out var columns)) continue;
            var key = AxamlColumnOrder.HistoryKey(reference.ControlId);
            if (unknown.Remove(key) || source.HasColumnOrigins)
                columns.ApplyOrder(source.OriginalText, values.GetValueOrDefault(key), edits);
        }
    }

    private static void ValidateColumnLiteral(StyleSourceValue field, string value)
    {
        if (!TryReadDataGridColumnValue(field.Property!, value, out _))
            throw new InvalidOperationException(field.Label + " — недопустимое значение.");
        try { XmlConvert.VerifyXmlChars(value); }
        catch (XmlException ex) { throw new InvalidOperationException(field.Label + " — недопустимый символ XML.", ex); }
    }

    private void AppendColumnInsertions(Dictionary<string, string> values, List<AxamlTextEdit> edits)
    {
        if (MissingColumnAttributes.Count == 0) return;
        // VS requires distinct offsets. Keep the order of the draft across successive ACKs.
        var insertions = new Dictionary<int, StringBuilder>();
        foreach (var (id, value) in values)
        {
            if (!MissingColumnAttributes.TryGetValue(id, out var field)) continue;
            ValidateColumnLiteral(field, value);
            var escaped = Encode(value, field.Quote);
            if (!TryReadReversibleScalar(escaped, field.Quote, out var decoded) || decoded != value)
                throw new InvalidOperationException(field.Label + " — значение невозможно точно восстановить после Undo.");
            if (!insertions.TryGetValue(field.Span.Start, out var text))
                insertions.Add(field.Span.Start, text = new StringBuilder());
            text.Append(' ').Append(field.Property).Append('=').Append(field.Quote).Append(escaped).Append(field.Quote);
        }
        foreach (var (start, text) in insertions) edits.Add(new(start, 0, text.ToString()));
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
