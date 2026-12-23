using Avalonia.Controls;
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
internal sealed record AxamlColumnOrigins(string Owner, string[] Ids, int OriginalCount, bool WasSelfClosing, string? BlockPrefix);

internal sealed class AxamlColumnOrder
{
    private readonly int[] _segments;
    private readonly AxamlElementSyntax _container;
    private readonly int _lastSegment;
    internal AxamlColumnOrigins Origins { get; }
    internal IReadOnlyList<AxamlElementSyntax> Elements { get; }
    internal bool NeedsBlock => _container.LocalName == "DataGrid";
    internal string? AppendBlockReason { get; }
    internal bool CanAppend => AppendBlockReason == null;
    internal string? BindingScope { get; }
    internal bool CanAddBinding => BindingScope != null;

    internal static string NewId(bool checkBox) => (checkBox ? "C" : "T") + Guid.NewGuid().ToString("N");
    internal static bool IsAdded(string id) => id.Length == 33 && id[0] is 'C' or 'T' && Guid.TryParseExact(id.AsSpan(1), "N", out _);
    internal static string TypeName(string id) => id[0] == 'C' ? nameof(DataGridCheckBoxColumn) : nameof(DataGridTextColumn);
    private static string[] OriginalIds(int count) =>
        Enumerable.Range(0, count).Select(i => i.ToString(CultureInfo.InvariantCulture)).ToArray();

    internal AxamlColumnOrder(AxamlSyntaxDocument syntax, AxamlElementSyntax grid, AxamlElementSyntax? slot,
        string owner, AxamlColumnOrigins? origins, AxamlTypeRecognition? recognition)
    {
        _container = slot ?? grid;
        // XamlX rejects attributes on property elements (AXN0002), even xmlns="".
        // Keep the entire spelling untouched instead of silently moving namespaces.
        var opaqueSlot = slot is { Attributes.Count: > 0 };
        Elements = slot == null || opaqueSlot ? Array.Empty<AxamlElementSyntax>() : slot.Children;
        Origins = origins ?? new(owner, OriginalIds(Elements.Count), Elements.Count, _container.IsSelfClosing,
            slot == null ? BlockPrefix(syntax, grid) : null);
        if (Origins.Ids.Length != Elements.Count) throw new InvalidOperationException("Состав колонок DataGrid изменился.");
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
        _segments = new int[Elements.Count];
        var segment = 0;
        for (var i = 0; i < Elements.Count; i++)
        {
            var column = Elements[i];
            var type = AxamlTypeRecognition.FrameworkType(column.NamespaceUri, column.LocalName);
            if (IsAdded(Origins.Ids[i]) && (column.LocalName != TypeName(Origins.Ids[i]) || column.NamespaceUri != uri))
                throw new InvalidOperationException("Тип добавленной колонки не соответствует подтверждённому AXAML.");
            if (hasDisplayIndex || column.NamespaceUri.Length == 0 && !column.LegacyUnqualified ||
                type != typeof(DataGridTextColumn) && type != typeof(DataGridCheckBoxColumn))
            {
                _segments[i] = -1;
                segment++;
            }
            else _segments[i] = segment;
        }
        _lastSegment = segment;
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

    private int Segment(int position) => position < _segments.Length ? _segments[position] : _lastSegment;

    internal bool CanMove(int from, int to, int count) => from >= 0 && from < count && to >= 0 && to < count &&
        Math.Abs(to - from) == 1 && Segment(from) >= 0 && Segment(from) == Segment(to);

    // Like other imported AXAML values, this key belongs only to the session's
    // Undo snapshots. Neither the order nor the IDs are serialized into AXAML.
    internal static string HistoryKey(string controlId) => "column-order/" + controlId;

    internal void WriteOrder(Dictionary<string, string> values, string controlId, IReadOnlyList<string> ids)
    {
        var key = HistoryKey(controlId);
        if (ids.SequenceEqual(OriginalIds(Origins.OriginalCount))) values.Remove(key);
        else values[key] = string.Join(",", ids);
    }

    internal AxamlColumnOrigins ReadOrder(string? encoded)
    {
        var originals = OriginalIds(Origins.OriginalCount);
        var ids = encoded?.Split(',') ?? originals;
        var unique = ids.ToHashSet(StringComparer.Ordinal);
        if (unique.Count != ids.Length || !unique.IsSupersetOf(originals) ||
            ids.Count(IsAdded) != ids.Length - originals.Length || ids.Length > originals.Length && !CanAppend)
            throw new InvalidOperationException("Состав колонок DataGrid изменился. Откройте редактор повторно.");
        var positions = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < Origins.Ids.Length; i++) positions.Add(Origins.Ids[i], i);
        for (var i = 0; i < ids.Length; i++)
        {
            var from = positions.GetValueOrDefault(ids[i], -1);
            if (from == i) continue;
            var segment = Segment(i);
            if (segment < 0 || segment != (from < 0 ? _lastSegment : _segments[from]))
                throw new InvalidOperationException("Нельзя перемещать колонки через защищённые элементы DataGrid.Columns.");
        }
        return Origins with { Ids = ids };
    }

    internal void ApplyOrder(AxamlSyntaxDocument syntax, string? encoded, List<AxamlTextEdit> edits,
        Func<string, string> createColumn)
    {
        var source = syntax.Text;
        var target = ReadOrder(encoded).Ids;
        if (target.SequenceEqual(Origins.Ids)) return;

        // Fold literal edits into the original column before moving it. Replacing
        // just the element spans keeps comments, CRLF and indentation between slots.
        var fragments = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < Elements.Count; i++)
        {
            if (i < target.Length && target[i] == Origins.Ids[i]) continue;
            var span = Elements[i].ElementSpan;
            var local = new List<AxamlTextEdit>();
            for (var j = edits.Count - 1; j >= 0; j--)
            {
                var edit = edits[j];
                if (edit.Start < span.Start || edit.End > span.End) continue;
                local.Add(new(edit.Start - span.Start, edit.Length, edit.NewText));
                edits.RemoveAt(j);
            }
            fragments[Origins.Ids[i]] = AxamlPatchWriter.ApplyEdits(source.Substring(span.Start, span.Length), local);
        }
        var append = new StringBuilder();
        var separator = Separator(syntax);
        for (var i = 0; i < target.Length; i++)
        {
            if (i < Elements.Count && target[i] == Origins.Ids[i]) continue;
            if (!fragments.TryGetValue(target[i], out var text))
            {
                if (!IsAdded(target[i])) throw new InvalidOperationException("Не найдена исходная колонка DataGrid.");
                text = createColumn(target[i]);
            }
            if (i >= Elements.Count)
            {
                append.Append(separator).Append(text);
                continue;
            }
            var span = Elements[i].ElementSpan;
            if (source.AsSpan(span.Start, span.Length).SequenceEqual(text)) continue;
            edits.Add(new(span.Start, span.Length, text));
        }

        // The extra slots are always a suffix, even if a later move exchanged
        // their contents with original columns. Never remove an original slot.
        if (append.Length > 0)
        {
            if (NeedsBlock)
            {
                var prefix = Origins.BlockPrefix ?? throw new InvalidOperationException("Исходный блок DataGrid.Columns изменился.");
                WrapBlock(append, _container.Name, prefix);
            }
            if (_container.IsSelfClosing)
                edits.Add(new(_container.ContentStart - 2, 2, $">{append}</{_container.Name}>"));
            else
            {
                var end = _container.EndTagSpan.Start;
                var start = NeedsBlock && Origins.BlockPrefix == "" ? end : AfterContent(source, end);
                edits.Add(new(start, 0, append.ToString()));
            }
        }
        else if (target.Length < Elements.Count)
        {
            if (target.Length == 0 && Origins.BlockPrefix != null)
                edits.Add(RemoveGeneratedBlock(source, Origins.BlockPrefix));
            else if (Origins.WasSelfClosing && target.Length == 0)
                edits.Add(new(_container.ContentStart - 1, _container.ElementSpan.End - _container.ContentStart + 1, "/>"));
            else
            {
                var start = AfterContent(source, Elements[target.Length].ElementSpan.Start);
                edits.Add(new(start, Elements[^1].ElementSpan.End - start, ""));
            }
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

    private string Separator(AxamlSyntaxDocument syntax)
    {
        var text = syntax.Text;
        if (NeedsBlock)
            return Origins.BlockPrefix is { Length: > 0 } prefix ? prefix + syntax.IndentUnit : "";
        if (_container.IsSelfClosing || !text.AsSpan(_container.ContentStart, _container.EndTagSpan.Start - _container.ContentStart).Contains('\n'))
            return "";
        var indent = Elements.Count == 0
            ? AxamlSyntaxDocument.GetLineIndent(text, _container.OpeningTagSpan.Start) + syntax.IndentUnit
            : AxamlSyntaxDocument.GetLineIndent(text, Elements[^1].ElementSpan.Start);
        return syntax.NewLine + indent;
    }

    internal string QualifiedName(string id) => _container.Name[..^_container.LocalName.Length] + TypeName(id);
}
