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
                // After ACK the generated local directive is already visible.
                // Its provenance belongs to the initial slot, not the current index.
                var originalSlot = order.Original(idInSource);
                var bindingScope = added ? order.BindingScope : originalSlot?.MissingBindingScope ?? ColumnBindingScope.Blocked;
                var originalBinding = originalSlot?.OriginalBinding;
                var canBind = bindingScope != ColumnBindingScope.Blocked || originalBinding != null;
                // Do not offer a state change when the binding itself is
                // protected (compiled, opaque, or unsafe to introduce).
                var canEditState = type == typeof(DataGridCheckBoxColumn) && canBind && !OtherAssignment(column, "IsThreeState");
                var prefix = $"column/{order.Origins.Owner}/{idInSource}/";
                var label = $"Колонка {index + 1} · ";
                foreach (var attribute in column.Attributes)
                {
                    if (attribute.Name == "IsThreeState" && !canEditState) continue;
                    if (attribute.Name == "Binding" && CompileBindings(column) == true) continue;
                    if (!TryReadReversibleScalar(attribute.Value, attribute.Quote, out var value) ||
                        !TryReadDataGridColumnValue(attribute.Name, value, out var parsed)) continue;
                    var span = attribute.FullSpan;
                    var isBinding = attribute.Name == "Binding";
                    var generatedBinding = isBinding && bindingScope != ColumnBindingScope.Blocked;
                    if (isBinding && originalBinding != null)
                    {
                        var anchor = originalBinding.Anchor(column);
                        if (anchor > attribute.ValueSpan.Start || !syntax.Text.AsSpan(anchor, attribute.ValueSpan.Start - anchor)
                            .SequenceEqual(originalBinding.Prefix))
                            throw new InvalidOperationException("Изменилась запись Binding. Проверьте AXAML.");
                        span = new(anchor, span.End - anchor);
                    }
                    if (generatedBinding && bindingScope == ColumnBindingScope.NeedsDirective)
                    {
                        var directive = column.Attributes.Single(a => a.Name.EndsWith(":CompileBindings", StringComparison.Ordinal)
                            && syntax.Root.GetAttributeValue("xmlns:" + a.Name.Split(':')[0]) == XamlNs);
                        var scope = directive.Name + "=\"False\" ";
                        if (!syntax.Text.AsSpan(column.OpeningTagSpan.Start, span.Start - column.OpeningTagSpan.Start)
                            .EndsWith(scope, StringComparison.Ordinal))
                            throw new InvalidOperationException("Область действия привязки колонки изменилась. Откройте AXAML заново.");
                        span = new(span.Start - scope.Length, span.Length + scope.Length);
                    }
                    Fields.Add(new(prefix + attribute.Name, label + attribute.Name,
                        value, attribute.ValueSpan, attribute.Quote, null, null, attribute.Name, DataGridOwner: owner.Key)
                        { ColumnAttributeSpan = span, IsNewSourceBinding = !added && generatedBinding,
                            OriginalBinding = isBinding ? originalBinding : null,
                            CanRemoveBinding = isBinding && (generatedBinding || originalBinding != null) && IsSimpleBinding(parsed),
                            IsAddedColumnProperty = added || generatedBinding ||
                            originalSlot is { Segment: >= 0 } &&
                            !originalSlot.Attributes.Any(a => a.Name == attribute.Name) });
                }
                if (type == typeof(DataGridTemplateColumn)) continue;
                var last = column.Attributes.LastOrDefault();
                var start = last?.FullSpan.End ?? column.OpeningTagSpan.Start + 1 + column.Name.Length;
                foreach (var property in ColumnProperties(canBind, canEditState))
                {
                    // Opaque expressions and property elements already occupy the property.
                    if (AxamlControlMetadata.HasSourceValue(column, property) ||
                        column.Attributes.Any(a => AxamlSyntaxDocument.GetLocalName(a.Name) == property)) continue;
                    var id = prefix + property;
                    var restore = property == "Binding" ? originalBinding : null;
                    MissingColumnAttributes.Add(id, new(id, label + property, "", new(restore?.Anchor(column) ?? start, 0),
                        restore?.Quote ?? originalSlot?.Attributes.LastOrDefault()?.Quote ?? last?.Quote ?? '"',
                        null, null, property, DataGridOwner: owner.Key)
                        { OriginalBinding = restore,
                            NeedsBindingDirective = property == "Binding" && bindingScope == ColumnBindingScope.NeedsDirective,
                            IsNewSourceBinding = !added && property == "Binding" });
                }
            }
        }
    }

    internal static bool OtherAssignment(AxamlElementSyntax element, string property) =>
        element.Attributes.Any(a => a.Name != property && !a.Name.StartsWith("xmlns:", StringComparison.Ordinal) &&
            (AxamlSyntaxDocument.GetLocalName(a.Name) == property || a.Name.EndsWith("." + property, StringComparison.Ordinal))) ||
        element.Children.Any(c => c.LocalName == property || c.LocalName.EndsWith("." + property, StringComparison.Ordinal));

    internal static AxamlColumnBinding? ReadOriginalBinding(AxamlSyntaxDocument syntax, AxamlElementSyntax column)
    {
        if (column.FindAttribute("Binding") is not { } attr || NewColumnBindingScope(column) == ColumnBindingScope.Blocked ||
            column.Attributes.Any(a => a.Name != "Binding" &&
                (AxamlSyntaxDocument.GetLocalName(a.Name) == "Binding" || a.Name.EndsWith(".Binding", StringComparison.Ordinal))) ||
            column.Children.Any(c => c.LocalName == "Binding" || c.LocalName.EndsWith(".Binding", StringComparison.Ordinal)) ||
            !TryReadReversibleScalar(attr.Value, attr.Quote, out var value) ||
            !TryReadDataGridColumnValue("Binding", value, out var parsed) || !IsSimpleBinding(parsed)) return null;
        var previous = column.Attributes.LastOrDefault(a => a.FullSpan.End <= attr.FullSpan.Start);
        var start = previous?.FullSpan.End ?? column.OpeningTagSpan.Start + 1 + column.Name.Length;
        if (!syntax.Text.AsSpan(start, attr.FullSpan.Start - start).IsWhiteSpace()) return null;
        return new(previous?.Name, syntax.Text[start..attr.ValueSpan.Start], attr.Quote);
    }

    internal static string? ColumnDeletionReason(AxamlSyntaxDocument syntax, AxamlElementSyntax column)
    {
        if (!column.IsSelfClosing && !syntax.Text.AsSpan(column.ContentStart, column.EndTagSpan.Start - column.ContentStart).IsWhiteSpace())
            return "Внутри колонки есть содержимое. Удалите её вручную в AXAML.";
        foreach (var attribute in column.Attributes)
        {
            // Older versions could emit a column-local declaration.
            if (attribute.Name.StartsWith("xmlns:", StringComparison.Ordinal) && attribute.Value == XamlNs &&
                column.GetAttributeValue(attribute.Name[6..] + ":CompileBindings") == "False") continue;
            if (attribute.Name.EndsWith(":CompileBindings", StringComparison.Ordinal) &&
                PropertyExpressionProjection.XamlAttribute(column, "CompileBindings") == attribute.Value &&
                string.Equals(attribute.Value, "False", StringComparison.OrdinalIgnoreCase) &&
                AxamlStructuralPolicy.Namespaces(column).GetValueOrDefault("xmlns:" + attribute.Name.Split(':')[0]) == XamlNs) continue;
            if (attribute.Name == "IsThreeState" && column.LocalName != nameof(DataGridCheckBoxColumn) ||
                attribute.Name == "Binding" && CompileBindings(column) == true ||
                !TryReadReversibleScalar(attribute.Value, attribute.Quote, out var value) ||
                !TryReadDataGridColumnValue(attribute.Name, value, out _))
                return $"Свойство {attribute.Name} требует проверки в AXAML перед удалением.";
        }
        return null;
    }

    private void ApplyColumnOrders(AxamlRoundTripDocument source, Dictionary<string, string> values,
        List<AxamlTextEdit> edits, HashSet<string> unknown, AxamlInsertionNamespaces namespaces)
    {
        if (ColumnOrders.Count == 0) return;
        foreach (var reference in source.SourceMap.Controls)
        {
            if (!ColumnOrders.TryGetValue(reference.Element, out var columns)) continue;
            var key = AxamlColumnOrder.HistoryKey(reference.ControlId);
            if (unknown.Remove(key) || source.HasColumnOrigins)
                columns.ApplyOrder(source.Syntax, values.GetValueOrDefault(key), edits,
                    id => CreateColumn(columns, id, values, unknown, namespaces));
        }
    }

    private static IEnumerable<string> ColumnProperties(bool binding, bool checkBox)
    {
        foreach (var name in OptionalColumnProperties) yield return name;
        if (checkBox) yield return "IsThreeState";
        if (binding) yield return "Binding";
    }

    internal static IEnumerable<StyleSourceValue> DraftFields(AxamlColumnOrder columns, string id)
    {
        var prefix = $"column/{columns.Origins.Owner}/{id}/";
        foreach (var property in ColumnProperties(columns.CanAddBinding, AxamlColumnOrder.TypeName(id) == nameof(DataGridCheckBoxColumn)))
            yield return new(prefix + property, property, "", default, '"', null, null, property,
                DataGridOwner: columns.Origins.Owner)
                { NeedsBindingDirective = property == "Binding" && columns.BindingScope == ColumnBindingScope.NeedsDirective };
    }

    private static string CreateColumn(AxamlColumnOrder columns, string id,
        Dictionary<string, string> values, HashSet<string> unknown, AxamlInsertionNamespaces namespaces)
    {
        if (!AxamlColumnOrder.IsAdded(id))
            return RestoreOriginalColumn(columns, id, values, unknown, namespaces);
        var tag = new StringBuilder("<").Append(columns.QualifiedName(id));
        var fields = DraftFields(columns, id).ToDictionary(f => f.Id);
        // Use the snapshot's insertion order, including properties supplied
        // after the initial append but before its acknowledgement.
        foreach (var (key, value) in values)
        {
            if (!fields.TryGetValue(key, out var field)) continue;
            if (!unknown.Remove(key)) throw new InvalidOperationException("Неоднозначный ключ новой колонки.");
            AppendColumnAttribute(tag, field, value, namespaces);
        }
        return tag.Append(" />").ToString();
    }

    // After an ACK the live syntax has no node for a deleted column. Restore
    // its original lexemes with just the scalar changes from the requested
    // snapshot (which can predate an earlier property edit).
    private static string RestoreOriginalColumn(AxamlColumnOrder columns, string id,
        Dictionary<string, string> values, HashSet<string> unknown, AxamlInsertionNamespaces namespaces)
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
            if (property == "Binding:removed" && slot.OriginalBinding is { } binding &&
                !values.ContainsKey(prefix + "Binding") && unknown.Remove(key))
            {
                var original = slot.Attributes.Single(a => a.Name == "Binding");
                var start = original.ValueSpan.Start - binding.Prefix.Length;
                changes.Add(new(start - slot.Start, original.FullSpan.End - start, ""));
                continue;
            }
            var attr = slot.Attributes.SingleOrDefault(a => a.Name == property);
            var insertedBinding = attr == null && property == "Binding" && slot.MissingBindingScope != ColumnBindingScope.Blocked;
            if (!unknown.Remove(key) || attr == null && !insertedBinding && !OptionalColumnProperties.Contains(property) &&
                !(property == "IsThreeState" && slot.CheckBox))
                throw new InvalidOperationException("Неоднозначное свойство восстанавливаемой колонки.");
            var quote = attr?.Quote ?? slot.Attributes.LastOrDefault()?.Quote ?? '"';
            var field = new StyleSourceValue(key, property, "", default, quote, null, null, property)
                { NeedsBindingDirective = insertedBinding && slot.MissingBindingScope == ColumnBindingScope.NeedsDirective,
                    IsNewSourceBinding = insertedBinding };
            if (attr == null) AppendColumnAttribute(appended, field, value, namespaces);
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

    private static bool IsSimpleBinding(object? parsed) => parsed is BindingEditorValue
    {
        Path: not ("" or "."), Mode: "Default" or "OneWay" or "OneTime" or "TwoWay",
        FallbackValue: null, TargetNullValue: null, StringFormat: null, UpdateSourceTrigger: "Default"
    };

    internal static bool TrySimpleColumnBinding(string text, out BindingEditorValue binding)
    {
        binding = new();
        if (!TryReadDataGridColumnValue("Binding", text, out var value) ||
            value is not BindingEditorValue parsed || !IsSimpleBinding(parsed)) return false;
        binding = parsed;
        return true;
    }

    // Work on a validated draft only. Neither Path nor Mode can contain a
    // comma in this grammar. Preserve positional paths, argument order,
    // explicit Default and separators instead of serializing the attribute.
    internal static bool TryEditColumnBinding(string original, string path, string? mode, out string text)
    {
        text = original;
        if (mode == null || path != path.Trim() || path.Any(c => !char.IsAscii(c))) return false;
        var target = new BindingEditorValue(path, mode);
        if (!IsSimpleBinding(target) || !PropertyExpressions.TryBinding(target, out var formatted, out _)) return false;
        if (original.Length == 0) text = formatted;
        else
        {
            if (!TrySimpleColumnBinding(original, out var initial)) return false;
            if (initial == target) return true;
            var edits = new List<AxamlTextEdit>();
            var hasMode = false;
            var start = "{Binding".Length;
            var end = original.Length - 1;
            while (start < end)
            {
                var comma = original.IndexOf(',', start, end - start);
                var stop = comma < 0 ? end : comma;
                var equal = original.IndexOf('=', start, stop - start);
                var key = equal < 0 ? "Path" : original[start..equal].Trim();
                if (key == "Mode") hasMode = true;
                if (key is "Path" or "Mode")
                {
                    var valueStart = equal < 0 ? start : equal + 1;
                    var token = original.AsSpan(valueStart, stop - valueStart).TrimEnd();
                    var literal = token.TrimStart();
                    var next = key == "Path" ? path : mode;
                    if (!literal.SequenceEqual(next))
                        edits.Add(new(valueStart + token.Length - literal.Length, literal.Length, next));
                }
                start = stop + 1;
            }
            if (!hasMode && mode != "Default")
                edits.Add(new(original.AsSpan(0, end).TrimEnd().Length, 0, ", Mode=" + mode));
            text = AxamlPatchWriter.ApplyEdits(original, edits);
        }
        return TrySimpleColumnBinding(text, out var check) && check == target;
    }

    internal static void ValidateColumnLiteral(StyleSourceValue field, string value, bool fromEditor = false)
    {
        if (!TryReadDataGridColumnValue(field.Property!, value, out var parsed))
            throw new InvalidOperationException(field.Label + " — недопустимое значение.");
        // A missing user attribute is a new entry in the dialog. Undo may
        // instead be restoring a previously accepted edit with options.
        if (field.IsNewSourceBinding && (fromEditor || field.OriginalBinding == null) && !IsSimpleBinding(parsed))
            throw new InvalidOperationException("Укажите путь и при необходимости Mode, например {Binding Title, Mode=TwoWay}.");
        try { XmlConvert.VerifyXmlChars(value); }
        catch (XmlException ex) { throw new InvalidOperationException(field.Label + " — недопустимый символ XML.", ex); }
    }

    private void AppendColumnInsertions(Dictionary<string, string> values, List<AxamlTextEdit> edits,
        AxamlInsertionNamespaces namespaces, HashSet<string> unknown)
    {
        if (MissingColumnAttributes.Count == 0) return;
        // A removed source attribute may be absent from the ACK, but still
        // explicitly absent in the requested history snapshot.
        foreach (var missing in MissingColumnAttributes.Values)
            if (missing.OriginalBinding != null && !values.ContainsKey(missing.Id)) unknown.Remove(missing.RemovalKey);

        // Generated attributes follow snapshot order. Undo may need to put a
        // Binding back before a Width that was added later and is still live.
        var bindingOffsets = new Dictionary<string, int>(StringComparer.Ordinal);
        if (values.Keys.Any(id => MissingColumnAttributes.TryGetValue(id, out var field) &&
            field.Property == "Binding" && field.OriginalBinding == null))
        {
            var generated = Fields.Where(f => f.IsAddedColumnProperty).ToDictionary(f => f.Id);
            var next = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var key in values.Keys.Reverse())
            {
                if (!key.StartsWith("column/", StringComparison.Ordinal)) continue;
                var prefix = key[..(key.LastIndexOf('/') + 1)];
                if (generated.TryGetValue(key, out var live) && live.ColumnAttributeSpan is { } span)
                    next[prefix] = span.Start - 1;
                else if (key == prefix + "Binding" && next.TryGetValue(prefix, out var before))
                    bindingOffsets[key] = before;
            }
        }
        // VS requires distinct offsets. Keep the order of the draft across successive ACKs.
        var insertions = new Dictionary<int, StringBuilder>();
        foreach (var (id, value) in values)
        {
            if (!MissingColumnAttributes.TryGetValue(id, out var field)) continue;
            var start = field.OriginalBinding == null ? bindingOffsets.GetValueOrDefault(id, field.Span.Start) : field.Span.Start;
            if (!insertions.TryGetValue(start, out var text))
                insertions.Add(start, text = new StringBuilder());
            AppendColumnAttribute(text, field, value, namespaces);
        }
        foreach (var (start, text) in insertions)
        {
            // Undo of remove-Binding + add-Width can replace a generated
            // attribute at exactly the binding anchor. VS needs one change.
            var index = edits.FindIndex(e => e.Start == start && e.NewText.Length == 0);
            if (index >= 0) edits[index] = edits[index] with { NewText = text.ToString() };
            else edits.Add(new(start, 0, text.ToString()));
        }
    }

    private static void AppendColumnAttribute(StringBuilder text, StyleSourceValue field, string value, AxamlInsertionNamespaces namespaces)
    {
        ValidateColumnLiteral(field, value);
        var escaped = Encode(value, field.Quote);
        if (!TryReadReversibleScalar(escaped, field.Quote, out var decoded) || decoded != value)
            throw new InvalidOperationException(field.Label + " — значение невозможно точно восстановить после Undo.");
        if (field.OriginalBinding is { } original)
        {
            text.Insert(0, original.Prefix + escaped + original.Quote);
            return;
        }
        text.Append(' ');
        if (field.NeedsBindingDirective)
            text.Append(namespaces.XamlPrefix()).Append(":CompileBindings=\"False\" ");
        text.Append(field.Property).Append('=').Append(field.Quote).Append(escaped).Append(field.Quote);
    }

    internal static ColumnBindingScope MissingColumnBindingScope(AxamlElementSyntax column)
    {
        if (AxamlControlMetadata.HasSourceValue(column, "Binding") ||
            column.Attributes.Any(a => AxamlSyntaxDocument.GetLocalName(a.Name) == "Binding") ||
            column.Children.Any(c => c.LocalName == "Binding")) return ColumnBindingScope.Blocked;
        var scope = NewColumnBindingScope(column);
        if (scope != ColumnBindingScope.NeedsDirective) return scope;

        // A directive would affect every expression and descendant here.
        // Only introduce one on a simple column with known literal values.
        if (column.Children.Count != 0) return ColumnBindingScope.Blocked;
        foreach (var attribute in column.Attributes)
        {
            if (!TryReadReversibleScalar(attribute.Value, attribute.Quote, out var value)) return ColumnBindingScope.Blocked;
            if ((attribute.Name == "Name" || attribute.Name.EndsWith(":Name", StringComparison.Ordinal) &&
                PropertyExpressionProjection.XamlAttribute(column, "Name") == value) && !value.TrimStart().StartsWith('{')) continue;
            if (attribute.Name == "IsThreeState" && column.LocalName != nameof(DataGridCheckBoxColumn) ||
                !TryReadDataGridColumnValue(attribute.Name, value, out _)) return ColumnBindingScope.Blocked;
        }
        return scope;
    }

    // A project may compile bindings by default even if the AXAML has no
    // directive. Scope a new reflection binding to just this column.
    internal static ColumnBindingScope NewColumnBindingScope(AxamlElementSyntax slot)
    {
        var namespaces = AxamlStructuralPolicy.Namespaces(slot);
        if (namespaces.GetValueOrDefault("xmlns") != AvaloniaNs && !slot.LegacyUnqualified) return ColumnBindingScope.Blocked;
        // NameGenerator accepts declarations only on the root (AXN0002).
        // Never introduce a prefix through a locally shadowed namespace.
        for (var node = slot; node.Parent != null; node = node.Parent)
            if (node.Attributes.Any(a => a.Name == "xmlns" || a.Name.StartsWith("xmlns:", StringComparison.Ordinal)))
                return ColumnBindingScope.Blocked;
        return CompileBindings(slot) switch
        {
            true => ColumnBindingScope.Blocked,
            false => ColumnBindingScope.Inherited,
            null => ColumnBindingScope.NeedsDirective
        };
    }

    private static bool? CompileBindings(AxamlElementSyntax element)
    {
        for (AxamlElementSyntax? current = element; current is not null; current = current.Parent)
        {
            if (PropertyExpressionProjection.XamlAttribute(current, "CompileBindings") is { } value)
                return !string.Equals(value, "False", StringComparison.OrdinalIgnoreCase);
            // An unrecognized alias (including an escaped namespace URI) is
            // insufficient evidence that reflection bindings may be enabled.
            if (current.Attributes.Any(a => a.Name.EndsWith(":CompileBindings", StringComparison.Ordinal))) return true;
        }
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
        if (name is "CanUserSort" or "CanUserResize" or "CanUserReorder" or "IsReadOnly" or "IsVisible" or "IsThreeState"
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
