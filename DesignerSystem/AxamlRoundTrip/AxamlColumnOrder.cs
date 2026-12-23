using Avalonia.Controls;
using FormDesigner.DesignerSystem.Metadata;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace FormDesigner.DesignerSystem.AxamlRoundTrip;

// Original columns (including opaque ones) keep their source ordinals. A new
// column needs a fresh identity even after Undo branches at the same ordinal.
// A non-null BlockPrefix records that the entire property element was created
// by this session, including precisely the whitespace introduced before it.
// Physical slots keep comments and whitespace at their original offsets relative
// to adjacent slots. A deleted tag leaves a hole, not a renumbered sibling.
internal sealed record AxamlColumnSlot(int Gap, int Segment, string? ProtectedReason, ColumnBindingScope MissingBindingScope,
    AxamlColumnBinding? OriginalBinding, string? Tag, int Start, int AttributeEnd, AxamlAttributeSyntax[] Attributes, bool CheckBox);

// Keep the separator, spelling of the assignment and quote even for a
// column with opaque neighbours that cannot itself be deleted.
internal sealed record AxamlColumnBinding(string? PreviousAttribute, string Prefix, char Quote)
{
    internal int Anchor(AxamlElementSyntax column) => PreviousAttribute == null
        ? column.OpeningTagSpan.Start + 1 + column.Name.Length
        : column.FindAttribute(PreviousAttribute)?.FullSpan.End
            ?? throw new InvalidOperationException("Не найден исходный атрибут перед Binding.");
}

internal enum ColumnBindingScope { Blocked, Inherited, NeedsDirective }

internal sealed record AxamlColumnOrigins(string Owner, string[] Slots, AxamlColumnSlot[] Originals,
    int LastSegment, string Separator, bool WasSelfClosing, string? BlockPrefix)
{
    internal int OriginalCount => Originals.Length;
    internal string[] Ids { get; } = Slots.Where(id => id != AxamlColumnOrder.Hole).ToArray();
}

internal sealed class AxamlColumnOrder
{
    internal const string Hole = "-";
    private readonly AxamlElementSyntax _container;
    private readonly string? _deleteGuard;
    private readonly Lazy<AxamlDataGridRowSchema> _rowSchema;
    internal AxamlDataGridRowSchema RowSchema => _rowSchema.Value;
    private readonly Lazy<AxamlGridItemsSource> _itemsSource;
    internal AxamlGridItemsSource ItemsSource => _itemsSource.Value;
    internal AxamlColumnOrigins Origins { get; }
    internal IReadOnlyList<AxamlElementSyntax> Elements { get; }
    internal bool NeedsBlock => _container.LocalName == "DataGrid";
    internal string? AppendBlockReason { get; }
    internal bool CanAppend => AppendBlockReason == null;
    internal ColumnBindingScope BindingScope { get; }
    internal bool CanAddBinding => BindingScope != ColumnBindingScope.Blocked;
    internal bool ReadOnlyGrid { get; }

    internal void ValidateRowBinding(StyleSourceValue field, IReadOnlyDictionary<string, string> values,
        AxamlDataGridRowSchema? selected = null)
    {
        // The text box can also edit existing bindings with options such as
        // FallbackValue. Check the final pair, independent of attribute order.
        if (field.Property is not ("Binding" or "IsThreeState")) return;
        var prefix = field.Id[..(field.Id.LastIndexOf('/') + 1)];
        if (!values.TryGetValue(prefix + "Binding", out var value) ||
            !AxamlStyleValues.TryReadDataGridColumnValue("Binding", value, out var parsed) ||
            parsed is not BindingEditorValue binding) return;
        var id = field.Id.Split('/')[2];
        var index = Array.IndexOf(Origins.Ids, id);
        if (!IsAdded(id) && index < 0) throw new InvalidOperationException("Состав колонок изменился.");
        var type = IsAdded(id) ? TypeName(id) : Elements[index].LocalName;
        if (type is not ("DataGridTextColumn" or "DataGridCheckBoxColumn")) return;
        ValidateBinding(selected ?? RowSchema, binding, type, index < 0 ? null : Elements[index], values, prefix);
    }

    private static void ValidateBinding(AxamlDataGridRowSchema schema, BindingEditorValue binding, string type,
        AxamlElementSyntax? element, IReadOnlyDictionary<string, string> values, string prefix)
    {
        var checkBox = type == nameof(DataGridCheckBoxColumn);
        if (schema.Error(binding.Path, binding.Mode, checkBox) is { } error)
            throw new InvalidOperationException(error);
        if (!checkBox || schema.ThreeStateFor(binding.Path) is not { } required) return;
        var state = values.GetValueOrDefault(prefix + "IsThreeState");
        if (element != null && (AxamlStyleValues.OtherAssignment(element, "IsThreeState") ||
            state == null && element.FindAttribute("IsThreeState") != null))
            throw new InvalidOperationException("Режим IsThreeState задан выражением или в разметке. Проверьте колонку в AXAML.");
        if (!bool.TryParse(state ?? "False", out var actual) || actual != required)
            throw new InvalidOperationException($"Для поля {binding.Path} нужен IsThreeState={required}. Откройте редактор колонок.");
    }

    // A source change also affects unchanged columns. Inspect the final draft,
    // including new IDs, before committing either the selection or the columns.
    internal void ValidateSourceChange(AxamlDataGridRowSchema schema, IReadOnlyList<string> ids,
        IReadOnlyDictionary<string, string> values, ISet<string> unbound)
    {
        if (!CanAppend) throw new InvalidOperationException(AppendBlockReason);
        foreach (var id in ids)
        {
            var index = Array.IndexOf(Origins.Ids, id);
            var element = index < 0 ? null : Elements[index];
            var type = element?.LocalName ?? TypeName(id);
            var key = $"column/{Origins.Owner}/{id}/Binding";
            if (element != null && (AxamlTypeRecognition.FrameworkType(element.NamespaceUri, type) is not { } native ||
                native != typeof(DataGridTextColumn) && native != typeof(DataGridCheckBoxColumn) ||
                element.Children.Count != 0 || element.Attributes.Any(a => a.Name.EndsWith(":DataType", StringComparison.Ordinal)) ||
                element.Attributes.Any(a => a.Name != "Binding" &&
                    (AxamlSyntaxDocument.GetLocalName(a.Name) == "Binding" || a.Name.EndsWith(".Binding", StringComparison.Ordinal))) ||
                element.FindAttribute("Binding") != null && !values.ContainsKey(key) && !unbound.Contains(key)))
                throw new InvalidOperationException("Сначала проверьте шаблоны и нестандартные привязки колонок в AXAML.");
            var sortPath = values.GetValueOrDefault($"column/{Origins.Owner}/{id}/SortMemberPath") ??
                element?.GetAttributeValue("SortMemberPath");
            if (!string.IsNullOrEmpty(sortPath) && !schema.Fields.Any(f => f.Name == sortPath))
                throw new InvalidOperationException("Поле сортировки не подтверждено для выбранной коллекции.");
            if (!values.TryGetValue(key, out var expression)) continue;
            if (!AxamlStyleValues.TrySimpleColumnBinding(expression, out var binding) ||
                !schema.Fields.Any(f => f.Name == binding.Path))
                throw new InvalidOperationException("Не удалось подтвердить привязку колонки для выбранной коллекции. Проверьте путь к полю.");
            ValidateBinding(schema, binding, type, element, values, $"column/{Origins.Owner}/{id}/");
        }
    }

    internal static string NewId(bool checkBox) => (checkBox ? "C" : "T") + Guid.NewGuid().ToString("N");
    internal static bool IsAdded(string id) => id.Length == 33 && id[0] is 'C' or 'T' && Guid.TryParseExact(id.AsSpan(1), "N", out _);
    internal static string TypeName(string id) => id[0] == 'C' ? nameof(DataGridCheckBoxColumn) : nameof(DataGridTextColumn);
    private static string[] OriginalIds(int count) =>
        Enumerable.Range(0, count).Select(i => i.ToString(CultureInfo.InvariantCulture)).ToArray();

    internal AxamlColumnOrder(AxamlSyntaxDocument syntax, AxamlElementSyntax grid, AxamlElementSyntax? slot,
        string owner, AxamlColumnOrigins? origins, AxamlTypeRecognition? recognition)
    {
        _container = slot ?? grid;
        ReadOnlyGrid = AxamlControlMetadata.HasSourceValue(grid, "IsReadOnly") &&
            !string.Equals(grid.GetAttributeValue("IsReadOnly"), "False", StringComparison.OrdinalIgnoreCase);
        _itemsSource = new(() => AxamlGridItemsSource.Inspect(grid, recognition));
        _rowSchema = new(() => recognition?.DataGridRowSchema(grid) ??
            AxamlDataGridRowSchema.Unknown("Метаданные проекта недоступны."));
        // XamlX rejects attributes on property elements (AXN0002), even xmlns="".
        // Keep the entire spelling untouched instead of silently moving namespaces.
        var opaqueSlot = slot is { Attributes.Count: > 0 };
        Elements = slot == null || opaqueSlot ? Array.Empty<AxamlElementSyntax>() : slot.Children;
        if (origins != null && origins.Ids.Length != Elements.Count) throw new InvalidOperationException("Состав колонок DataGrid изменился.");
        var hasDisplayIndex = Elements.Any(c => AxamlControlMetadata.HasSourceValue(c, "DisplayIndex"));
        var uri = _container.NamespaceUri;
        if (opaqueSlot)
            AppendBlockReason = "Атрибуты на DataGrid.Columns не поддерживаются компилятором AXAML (AXN0002). Проверьте этот блок в исходном файле.";
        else if (hasDisplayIndex)
            AppendBlockReason = "Порядок задан через DisplayIndex. Добавляйте и перемещайте колонки в AXAML.";
        else if (!AllowsExplicitColumns(grid))
            AppendBlockReason = "Автогенерация колонок включена или задана выражением. Для добавления вручную задайте AutoGenerateColumns=\"False\" в AXAML.";
        else if (recognition == null || recognition.Resolve(uri, nameof(DataGrid))?.FrameworkType != typeof(DataGrid) ||
            recognition.Resolve(uri, nameof(DataGridTextColumn))?.FrameworkType != typeof(DataGridTextColumn) ||
            recognition.Resolve(uri, nameof(DataGridCheckBoxColumn))?.FrameworkType != typeof(DataGridCheckBoxColumn))
            AppendBlockReason = "Не удалось однозначно определить типы колонок DataGrid в этом пространстве имён.";
        BindingScope = AxamlStyleValues.NewColumnBindingScope(_container);
        _deleteGuard = AppendBlockReason;
        if (AxamlControlMetadata.HasSourceValue(grid, "FrozenColumnCount") && grid.GetAttributeValue("FrozenColumnCount") != "0")
            _deleteGuard = "Сначала проверьте число закреплённых колонок в AXAML.";
        var originals = origins?.Originals ?? new AxamlColumnSlot[Elements.Count];
        var cursor = _container.ContentStart;
        var segment = 0;
        for (var i = 0; i < Elements.Count; i++)
        {
            var column = Elements[i];
            var type = AxamlTypeRecognition.FrameworkType(column.NamespaceUri, column.LocalName);
            if (origins != null && IsAdded(origins.Ids[i]) && (column.LocalName != TypeName(origins.Ids[i]) || column.NamespaceUri != uri))
                throw new InvalidOperationException("Тип добавленной колонки не соответствует подтверждённому AXAML.");
            if (origins != null) continue;
            var barrier = hasDisplayIndex || column.NamespaceUri.Length == 0 && !column.LegacyUnqualified ||
                type != typeof(DataGridTextColumn) && type != typeof(DataGridCheckBoxColumn);
            var reason = barrier ? "Шаблон, неизвестный тип или заданный DisplayIndex. Редактируйте в AXAML."
                : AxamlStyleValues.ColumnDeletionReason(syntax, column);
            var span = column.ElementSpan;
            originals[i] = new(span.Start - cursor, barrier ? -1 : segment, reason,
                !barrier ? AxamlStyleValues.MissingColumnBindingScope(column) : ColumnBindingScope.Blocked,
                !barrier ? AxamlStyleValues.ReadOriginalBinding(syntax, column) : null,
                reason == null ? syntax.Text.Substring(span.Start, span.Length) : null, span.Start,
                column.Attributes.LastOrDefault()?.FullSpan.End ?? span.Start + 1 + column.Name.Length,
                !barrier ? column.Attributes.ToArray() : Array.Empty<AxamlAttributeSyntax>(), type == typeof(DataGridCheckBoxColumn));
            if (barrier) segment++;
            cursor = span.End;
        }
        var prefix = slot == null ? BlockPrefix(syntax, grid) : null;
        Origins = origins ?? new(owner, OriginalIds(Elements.Count), originals, segment,
            Separator(syntax, prefix), _container.IsSelfClosing, prefix);
    }

    private static bool AllowsExplicitColumns(AxamlElementSyntax grid)
    {
        const string key = nameof(DataGrid.AutoGenerateColumns);
        if (grid.Children.Any(c => c.LocalName.EndsWith("." + key, StringComparison.Ordinal))) return false;
        foreach (var attribute in grid.Attributes)
        {
            if (attribute.Name.StartsWith("xmlns:", StringComparison.Ordinal)) continue;
            if (attribute.Name == key)
            {
                if (!bool.TryParse(attribute.Value, out var enabled) || enabled) return false;
            }
            else if (attribute.Name.EndsWith("." + key, StringComparison.Ordinal) ||
                AxamlSyntaxDocument.GetLocalName(attribute.Name) == key) return false;
        }
        return true;
    }

    private static string BlockPrefix(AxamlSyntaxDocument syntax, AxamlElementSyntax grid) =>
        !grid.IsSelfClosing && syntax.Text.AsSpan(grid.ContentStart, grid.EndTagSpan.Start - grid.ContentStart).Contains('\n')
            ? syntax.NewLine + AxamlSyntaxDocument.GetLineIndent(syntax.Text, grid.OpeningTagSpan.Start) + syntax.IndentUnit
            : "";

    internal AxamlColumnSlot? Original(string id) =>
        int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index >= 0 &&
        index < Origins.OriginalCount && index.ToString(CultureInfo.InvariantCulture) == id ? Origins.Originals[index] : null;

    internal string? DeleteBlockReason(string id)
    {
        if (_deleteGuard != null || IsAdded(id)) return _deleteGuard;
        return Original(id) is { } original ? original.ProtectedReason : "Не удалось определить исходную колонку.";
    }

    private int Segment(string id) => IsAdded(id) ? Origins.LastSegment : Original(id)?.Segment ?? -1;

    internal bool CanMove(int from, int to, IReadOnlyList<string> order) =>
        from >= 0 && from < order.Count && to >= 0 && to < order.Count &&
        Math.Abs(to - from) == 1 && Segment(order[from]) >= 0 && Segment(order[from]) == Segment(order[to]);

    // Like other imported AXAML values, this key belongs only to the session's
    // Undo snapshots. Neither the order nor the IDs are serialized into AXAML.
    internal static string HistoryKey(string controlId) => "column-order/" + controlId;

    internal void WriteOrder(Dictionary<string, string> values, string controlId, IReadOnlyList<string> ids)
    {
        var key = HistoryKey(controlId);
        // Deleting an addition that was moved ahead of an original can
        // return the entire collection to its initial order and indentation.
        if (ids.SequenceEqual(OriginalIds(Origins.OriginalCount)))
        {
            values.Remove(key);
            return;
        }
        var retained = ids.ToHashSet(StringComparer.Ordinal);
        var slots = new List<string>();
        var next = 0;
        foreach (var old in Origins.Slots.Take(Origins.OriginalCount))
            slots.Add(retained.Contains(old) ? ids[next++] : Hole);
        slots.AddRange(ids.Skip(next));
        values[key] = string.Join(",", slots);
    }

    internal AxamlColumnOrigins ReadOrder(string? encoded)
    {
        var originals = OriginalIds(Origins.OriginalCount);
        var slots = encoded?.Split(',') ?? originals;
        var unique = slots.Where(id => id != Hole).ToHashSet(StringComparer.Ordinal);
        if (slots.Length < originals.Length || slots.Skip(originals.Length).Contains(Hole) ||
            unique.Count != slots.Count(id => id != Hole) ||
            unique.Any(id => IsAdded(id) ? !CanAppend : Original(id) == null) ||
            originals.Except(unique).Any(id => DeleteBlockReason(id) != null))
            throw new InvalidOperationException("Состав колонок DataGrid изменился. Откройте редактор повторно.");
        for (var i = 0; i < slots.Length; i++)
        {
            if (i < originals.Length && slots[i] == originals[i]) continue;
            var segment = i < originals.Length ? Origins.Originals[i].Segment : Origins.LastSegment;
            if (segment < 0 || slots[i] != Hole && segment != Segment(slots[i]))
                throw new InvalidOperationException("Нельзя перемещать колонки через защищённые элементы DataGrid.Columns.");
        }
        return new(Origins.Owner, slots, Origins.Originals, Origins.LastSegment, Origins.Separator,
            Origins.WasSelfClosing, Origins.BlockPrefix);
    }

    internal void ApplyOrder(AxamlSyntaxDocument syntax, string? encoded, List<AxamlTextEdit> edits,
        Func<string, string> createColumn)
    {
        var source = syntax.Text;
        var target = ReadOrder(encoded).Slots;
        var current = Origins.Slots;
        if (target.SequenceEqual(current)) return;

        // Walk physical positions, including previously deleted elements. Only
        // tags participate in edits. Text between original tags belongs to the user.
        var spans = new AxamlTextSpan[current.Length];
        var cursor = _container.ContentStart;
        var index = 0;
        var fragments = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < current.Length; i++)
        {
            if (i < Origins.OriginalCount) cursor += Origins.Originals[i].Gap;
            if (current[i] == Hole)
            {
                spans[i] = new(cursor, 0);
                continue;
            }
            var span = spans[i] = Elements[index++].ElementSpan;
            if (i < Origins.OriginalCount && span.Start != cursor)
                throw new InvalidOperationException("Смещение исходной колонки DataGrid изменилось.");
            cursor = span.End;
            if (i < target.Length && target[i] == current[i]) continue;
            var local = new List<AxamlTextEdit>();
            for (var j = edits.Count - 1; j >= 0; j--)
            {
                var edit = edits[j];
                if (edit.Start < span.Start || edit.End > span.End) continue;
                local.Add(new(edit.Start - span.Start, edit.Length, edit.NewText));
                edits.RemoveAt(j);
            }
            fragments[current[i]] = AxamlPatchWriter.ApplyEdits(source.Substring(span.Start, span.Length), local);
        }

        // Adjacent holes may reopen at the very same offset. VS accepts a
        // single replacement there, in document order.
        var pending = new List<AxamlTextEdit>();
        void Replace(AxamlTextSpan span, string text)
        {
            if (source.AsSpan(span.Start, span.Length).SequenceEqual(text)) return;
            if (pending.Count > 0 && pending[^1].Start == span.Start && pending[^1].Length == 0)
                pending[^1] = new(span.Start, span.Length, pending[^1].NewText + text);
            else pending.Add(new(span.Start, span.Length, text));
        }
        var append = new StringBuilder();
        for (var i = 0; i < target.Length; i++)
        {
            if (i < current.Length && target[i] == current[i]) continue;
            var text = target[i] == Hole ? "" : fragments.TryGetValue(target[i], out var fragment)
                ? fragment : createColumn(target[i]);
            if (i >= current.Length) append.Append(Origins.Separator).Append(text);
            else Replace(spans[i], text);
        }

        // Only generated suffix slots own the preceding separator. Never
        // trim original indentation, including whitespace next to an empty slot.
        if (append.Length > 0)
        {
            if (NeedsBlock)
            {
                var prefix = Origins.BlockPrefix ?? throw new InvalidOperationException("Исходный блок DataGrid.Columns изменился.");
                WrapBlock(append, _container.Name, prefix);
            }
            if (_container.IsSelfClosing)
                pending.Add(new(_container.ContentStart - 2, 2, $">{append}</{_container.Name}>"));
            else
            {
                var end = _container.EndTagSpan.Start;
                var start = NeedsBlock && Origins.BlockPrefix == "" ? end : Math.Max(cursor, AfterContent(source, end));
                Replace(new(start, 0), append.ToString());
            }
        }
        else if (target.Length < current.Length)
        {
            if (target.Length == 0 && Origins.BlockPrefix != null)
                pending.Add(RemoveGeneratedBlock(source, Origins.BlockPrefix));
            else if (Origins.WasSelfClosing && target.Length == 0)
                pending.Add(new(_container.ContentStart - 1, _container.ElementSpan.End - _container.ContentStart + 1, "/>"));
            else
            {
                var start = spans[target.Length].Start - Origins.Separator.Length;
                var end = start;
                for (var i = target.Length; i < spans.Length; i++)
                {
                    if (end < _container.ContentStart || spans[i].Start != end + Origins.Separator.Length ||
                        !source.AsSpan(end, Origins.Separator.Length).SequenceEqual(Origins.Separator))
                        throw new InvalidOperationException("Разделитель добавленных колонок DataGrid изменился.");
                    end = spans[i].End;
                }
                Replace(new(start, end - start), "");
            }
        }
        // A late ACK may have deleted the other of two adjacent identical
        // tags. Keep the new IDs in the projection without sending VS a
        // replace-with-self or a delete/insert pair with no textual effect.
        for (var i = 0; i < pending.Count;)
        {
            var first = i++;
            while (i < pending.Count && pending[i].Start == pending[i - 1].End) i++;
            var start = pending[first].Start;
            var length = pending[i - 1].End - start;
            var offset = 0;
            for (var j = first; j < i; j++)
            {
                var part = pending[j].NewText;
                if (offset + part.Length > length || !source.AsSpan(start + offset, part.Length).SequenceEqual(part))
                {
                    offset = -1;
                    break;
                }
                offset += part.Length;
            }
            if (offset != length)
                for (var j = first; j < i; j++) edits.Add(pending[j]);
        }
    }

    private static void WrapBlock(StringBuilder body, string gridName, string prefix)
    {
        var name = gridName + ".Columns";
        body.Insert(0, prefix + "<" + name + ">").Append(prefix).Append("</").Append(name).Append('>');
    }

    // Only a Toolbox owner that started as '/>' can own this entire compact
    // subtree. Reject any other children, property elements or interleaved XML.
    internal bool OwnsInsertedBody(AxamlElementSyntax grid)
    {
        if (Origins is not { WasSelfClosing: true, OriginalCount: 0, BlockPrefix: "" }) return false;
        if (grid.IsSelfClosing) return NeedsBlock && _container == grid && Elements.Count == 0;
        if (_container.Parent != grid || grid.Children.Count != 1 || _container.Name != grid.Name + ".Columns" ||
            _container.Attributes.Count != 0 || _container.ElementSpan.Start != grid.ContentStart ||
            _container.ElementSpan.End != grid.EndTagSpan.Start || !Origins.Ids.All(IsAdded)) return false;
        var cursor = _container.ContentStart;
        foreach (var column in Elements)
        {
            if (!column.IsSelfClosing || column.ElementSpan.Start != cursor) return false;
            cursor = column.ElementSpan.End;
        }
        return cursor == _container.EndTagSpan.Start;
    }

    // A pending insertion or Redo may have been archived at a different
    // revision than the requested snapshot. Keep the actual owner start tag.
    internal AxamlTextEdit? RestoreInsertedBody(AxamlArchivedSource archive, string? encoded, Func<string, string> createColumn)
    {
        var grid = archive.Reference.Element;
        if (!OwnsInsertedBody(grid)) throw new InvalidOperationException("Содержимое вставленного DataGrid изменилось.");
        var ids = ReadOrder(encoded).Ids;
        var body = new StringBuilder();
        foreach (var id in ids) body.Append(createColumn(id));
        if (ids.Length == 0) body.Append("/>");
        else
        {
            WrapBlock(body, grid.Name, "");
            body.Insert(0, '>').Append("</").Append(grid.Name).Append('>');
        }
        var start = grid.ContentStart - (grid.IsSelfClosing ? 2 : 1);
        var length = grid.ElementSpan.End - start;
        var text = body.ToString();
        return archive.Text.AsSpan(start, length).SequenceEqual(text) ? null : new(start, length, text);
    }

    private AxamlTextEdit RemoveGeneratedBlock(string source, string prefix)
    {
        var grid = _container.Parent;
        var span = _container.ElementSpan;
        var start = span.Start - prefix.Length;
        if (grid == null || _container.Name != grid.Name + ".Columns" || start < grid.ContentStart ||
            !source.AsSpan(start, prefix.Length).SequenceEqual(prefix) || !Origins.Ids.All(IsAdded))
            throw new InvalidOperationException("Не удалось подтвердить границы добавленного блока DataGrid.Columns.");
        if (!Origins.WasSelfClosing) return new(start, span.End - start, "");
        if (grid.Children.Count != 1 || start != grid.ContentStart || span.End != grid.EndTagSpan.Start)
            throw new InvalidOperationException("Внутри DataGrid есть другие данные. Свернуть тег без потерь нельзя.");
        return new(grid.ContentStart - 1, grid.ElementSpan.End - grid.ContentStart + 1, "/>");
    }

    private int AfterContent(string source, int end)
    {
        while (end > _container.ContentStart && source[end - 1] is ' ' or '\t' or '\n' or '\r') end--;
        return end;
    }

    private string Separator(AxamlSyntaxDocument syntax, string? blockPrefix)
    {
        var text = syntax.Text;
        if (NeedsBlock)
            return blockPrefix is { Length: > 0 } prefix ? prefix + syntax.IndentUnit : "";
        if (_container.IsSelfClosing || !text.AsSpan(_container.ContentStart, _container.EndTagSpan.Start - _container.ContentStart).Contains('\n'))
            return "";
        var indent = Elements.Count == 0
            ? AxamlSyntaxDocument.GetLineIndent(text, _container.OpeningTagSpan.Start) + syntax.IndentUnit
            : AxamlSyntaxDocument.GetLineIndent(text, Elements[^1].ElementSpan.Start);
        return syntax.NewLine + indent;
    }

    internal string QualifiedName(string id) => _container.Name[..^_container.LocalName.Length] + TypeName(id);
}
