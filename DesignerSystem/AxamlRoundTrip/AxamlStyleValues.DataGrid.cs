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

    private void ReadDataGridColumnValues(AxamlSyntaxDocument syntax, IReadOnlyDictionary<AxamlElementSyntax, AxamlColumnOrigins>? columnOwners,
        AxamlTypeRecognition? recognition)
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
            // A foreign, duplicate or attribute-based Columns is not an empty slot.
            var slots = grid.Children.Where(node => node.LocalName.EndsWith(".Columns", StringComparison.Ordinal)).ToArray();
            if (slots.Length > 1 || grid.Attributes.Any(a => !a.Name.StartsWith("xmlns:", StringComparison.Ordinal) &&
                (AxamlSyntaxDocument.GetLocalName(a.Name) == "Columns" || a.Name.EndsWith(".Columns", StringComparison.Ordinal)))) continue;
            var slot = slots.SingleOrDefault();
            if (slot != null && (slot.LocalName != "DataGrid.Columns" ||
                slot.NamespaceUri.Length == 0 && !slot.LegacyUnqualified ||
                AxamlTypeRecognition.FrameworkType(slot.NamespaceUri, "DataGrid") != typeof(DataGrid))) continue;
            var order = new AxamlColumnOrder(syntax, grid, slot, owner.Key!, columnOwners?.GetValueOrDefault(grid), recognition);
            ColumnOrders.Add(grid, order);
            for (var index = 0; index < order.Elements.Count; index++)
            {
                var column = order.Elements[index];
                if (column.NamespaceUri.Length == 0 && !column.LegacyUnqualified) continue;
                var type = AxamlTypeRecognition.FrameworkType(column.NamespaceUri, column.LocalName);
                if (type != typeof(DataGridTextColumn) && type != typeof(DataGridCheckBoxColumn)
                    && type != typeof(DataGridTemplateColumn)) continue;
                var idInSource = order.Origins.Ids[index];
                var added = AxamlColumnOrder.IsAdded(idInSource);
                var prefix = $"column/{order.Origins.Owner}/{idInSource}/";
                var label = $"Колонка {index + 1} · ";
                foreach (var attribute in column.Attributes)
                {
                    if (attribute.Name == "Binding" && CompileBindings(column) == true) continue;
                    if (!TryReadReversibleScalar(attribute.Value, attribute.Quote, out var value) ||
                        !TryReadDataGridColumnValue(attribute.Name, value, out _)) continue;
                    var span = attribute.FullSpan;
                    if (added && attribute.Name == "Binding" && order.BindingScope is { Length: > 0 } scope &&
                        syntax.Text.AsSpan(column.OpeningTagSpan.Start, span.Start - column.OpeningTagSpan.Start)
                            .EndsWith(scope, StringComparison.Ordinal))
                        span = new(span.Start - scope.Length, span.Length + scope.Length);
                    Fields.Add(new(prefix + attribute.Name, label + attribute.Name,
                        value, attribute.ValueSpan, attribute.Quote, null, null, attribute.Name, DataGridOwner: owner.Key)
                        { ColumnAttributeSpan = span, IsAddedColumnProperty = added ||
                            order.Original(idInSource) is { Tag: not null } original &&
                            !original.Attributes.Any(a => a.Name == attribute.Name) });
                }
                if (type == typeof(DataGridTemplateColumn)) continue;
                var last = column.Attributes.LastOrDefault();
                var start = last?.FullSpan.End ?? column.OpeningTagSpan.Start + 1 + column.Name.Length;
                foreach (var property in ColumnProperties(added && order.CanAddBinding))
                {
                    // Opaque expressions and property elements already occupy the property.
                    if (AxamlControlMetadata.HasSourceValue(column, property) ||
                        column.Attributes.Any(a => AxamlSyntaxDocument.GetLocalName(a.Name) == property)) continue;
                    var id = prefix + property;
                    MissingColumnAttributes.Add(id, new(id, label + property, "", new(start, 0), last?.Quote ?? '"',
                        null, null, property, DataGridOwner: owner.Key)
                        { BindingScope = property == "Binding" ? order.BindingScope! : "" });
                }
            }
        }
    }

    internal static string? ColumnDeletionReason(AxamlSyntaxDocument syntax, AxamlElementSyntax column)
    {
        if (!column.IsSelfClosing && !syntax.Text.AsSpan(column.ContentStart, column.EndTagSpan.Start - column.ContentStart).IsWhiteSpace())
            return "Внутри колонки есть содержимое. Удалите её вручную в AXAML.";
        foreach (var attribute in column.Attributes)
        {
            // The append editor declares the XAML prefix locally when the
            // parent does not provide one. It must still be removable on reopen.
            if (attribute.Name.StartsWith("xmlns:", StringComparison.Ordinal) && attribute.Value == XamlNs &&
                column.GetAttributeValue(attribute.Name[6..] + ":CompileBindings") == "False") continue;
            if (attribute.Name.EndsWith(":CompileBindings", StringComparison.Ordinal) &&
                PropertyExpressionProjection.XamlAttribute(column, "CompileBindings") == attribute.Value &&
                string.Equals(attribute.Value, "False", StringComparison.OrdinalIgnoreCase) &&
                AxamlStructuralPolicy.Namespaces(column).GetValueOrDefault("xmlns:" + attribute.Name.Split(':')[0]) == XamlNs) continue;
            if (attribute.Name == "Binding" && CompileBindings(column) == true ||
                !TryReadReversibleScalar(attribute.Value, attribute.Quote, out var value) ||
                !TryReadDataGridColumnValue(attribute.Name, value, out _))
                return $"Свойство {attribute.Name} требует проверки в AXAML перед удалением.";
        }
        return null;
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
                columns.ApplyOrder(source.Syntax, values.GetValueOrDefault(key), edits,
                    id => CreateColumn(columns, id, values, unknown));
        }
    }

    private static IEnumerable<string> ColumnProperties(bool binding) =>
        binding ? OptionalColumnProperties.Append("Binding") : OptionalColumnProperties;

    internal static IEnumerable<StyleSourceValue> DraftFields(AxamlColumnOrder columns, string id)
    {
        var prefix = $"column/{columns.Origins.Owner}/{id}/";
        foreach (var property in ColumnProperties(columns.CanAddBinding))
            yield return new(prefix + property, property, "", default, '"', null, null, property,
                DataGridOwner: columns.Origins.Owner)
                { BindingScope = property == "Binding" ? columns.BindingScope! : "" };
    }

    private static string CreateColumn(AxamlColumnOrder columns, string id,
        Dictionary<string, string> values, HashSet<string> unknown)
    {
        if (!AxamlColumnOrder.IsAdded(id))
            return RestoreOriginalColumn(columns, id, values, unknown);
        var tag = new StringBuilder("<").Append(columns.QualifiedName(id));
        var fields = DraftFields(columns, id).ToDictionary(f => f.Id);
        // Use the snapshot's insertion order, including properties supplied
        // after the initial append but before its acknowledgement.
        foreach (var (key, value) in values)
        {
            if (!fields.TryGetValue(key, out var field)) continue;
            if (!unknown.Remove(key)) throw new InvalidOperationException("Неоднозначный ключ новой колонки.");
            AppendColumnAttribute(tag, field, value);
        }
        return tag.Append(" />").ToString();
    }

    // After an ACK the live syntax has no node for a deleted column. Restore
    // its original lexemes with just the scalar changes from the requested
    // snapshot (which can predate an earlier property edit).
    private static string RestoreOriginalColumn(AxamlColumnOrder columns, string id,
        Dictionary<string, string> values, HashSet<string> unknown)
    {
        if (columns.Original(id) is not { Tag: { } tag } slot)
            throw new InvalidOperationException("Не удалось восстановить исходную колонку DataGrid.");
        var prefix = $"column/{columns.Origins.Owner}/{id}/";
        var changes = new List<AxamlTextEdit>();
        var appended = new StringBuilder();
        foreach (var (key, value) in values)
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var property = key[prefix.Length..];
            var attr = slot.Attributes.SingleOrDefault(a => a.Name == property);
            if (!unknown.Remove(key) || attr == null && !OptionalColumnProperties.Contains(property))
                throw new InvalidOperationException("Неоднозначное свойство восстанавливаемой колонки.");
            var quote = attr?.Quote ?? slot.Attributes.LastOrDefault()?.Quote ?? '"';
            var field = new StyleSourceValue(key, property, "", default, quote, null, null, property);
            if (attr == null) AppendColumnAttribute(appended, field, value);
            else
            {
                ValidateColumnLiteral(field, value);
                var encoded = Encode(value, quote);
                if (!TryReadReversibleScalar(encoded, quote, out var decoded) || decoded != value)
                    throw new InvalidOperationException("Значение колонки не допускает точного восстановления.");
                if (attr.Value != encoded)
                    changes.Add(new(attr.ValueSpan.Start - slot.Start, attr.ValueSpan.Length, encoded));
            }
        }
        if (appended.Length > 0) changes.Add(new(slot.AttributeEnd - slot.Start, 0, appended.ToString()));
        return AxamlPatchWriter.ApplyEdits(tag, changes);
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
            if (!insertions.TryGetValue(field.Span.Start, out var text))
                insertions.Add(field.Span.Start, text = new StringBuilder());
            AppendColumnAttribute(text, field, value);
        }
        foreach (var (start, text) in insertions) edits.Add(new(start, 0, text.ToString()));
    }

    private static void AppendColumnAttribute(StringBuilder text, StyleSourceValue field, string value)
    {
        ValidateColumnLiteral(field, value);
        var escaped = Encode(value, field.Quote);
        if (!TryReadReversibleScalar(escaped, field.Quote, out var decoded) || decoded != value)
            throw new InvalidOperationException(field.Label + " — значение невозможно точно восстановить после Undo.");
        text.Append(' ').Append(field.BindingScope).Append(field.Property).Append('=').Append(field.Quote).Append(escaped).Append(field.Quote);
    }

    // A project may compile bindings by default even if the AXAML has no
    // directive. Scope a new reflection binding to just its generated column.
    internal static string? NewColumnBindingScope(AxamlElementSyntax slot)
    {
        var namespaces = AxamlStructuralPolicy.Namespaces(slot);
        if (namespaces.GetValueOrDefault("xmlns") != AvaloniaNs && !slot.LegacyUnqualified) return null;
        if (CompileBindings(slot) is { } compiled) return compiled ? null : "";
        var alias = namespaces.FirstOrDefault(pair => pair.Value == XamlNs && pair.Key.StartsWith("xmlns:", StringComparison.Ordinal)).Key;
        if (alias != null) return alias[6..] + ":CompileBindings=\"False\" ";
        var prefix = "x";
        for (var n = 1; namespaces.ContainsKey("xmlns:" + prefix); n++) prefix = "x" + n.ToString(CultureInfo.InvariantCulture);
        return $"xmlns:{prefix}=\"{XamlNs}\" {prefix}:CompileBindings=\"False\" ";
    }

    private static bool? CompileBindings(AxamlElementSyntax element)
    {
        for (AxamlElementSyntax? current = element; current is not null; current = current.Parent)
            if (PropertyExpressionProjection.XamlAttribute(current, "CompileBindings") is { } value)
                return !string.Equals(value, "False", StringComparison.OrdinalIgnoreCase);
        return null;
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
