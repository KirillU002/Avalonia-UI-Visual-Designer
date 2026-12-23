using Avalonia.Controls;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace FormDesigner.DesignerSystem.AxamlRoundTrip;

// Original columns (including opaque ones) keep their source ordinals. A new
// column needs a fresh identity even after Undo branches at the same ordinal.
internal sealed record AxamlColumnOrigins(string Owner, string[] Ids, int OriginalCount, bool WasSelfClosing);

internal sealed class AxamlColumnOrder
{
    private readonly int[] _segments;
    private readonly AxamlElementSyntax _slot;
    private readonly int _lastSegment;
    internal AxamlColumnOrigins Origins { get; }
    internal IReadOnlyList<AxamlElementSyntax> Elements { get; }
    internal bool HasDisplayIndex { get; }
    internal bool CanAppend { get; }
    internal string? BindingScope { get; }
    internal bool CanAddBinding => BindingScope != null;

    internal static string NewId(bool checkBox) => (checkBox ? "C" : "T") + Guid.NewGuid().ToString("N");
    internal static bool IsAdded(string id) => id.Length == 33 && id[0] is 'C' or 'T' && Guid.TryParseExact(id.AsSpan(1), "N", out _);
    internal static string TypeName(string id) => id[0] == 'C' ? nameof(DataGridCheckBoxColumn) : nameof(DataGridTextColumn);
    private static string[] OriginalIds(int count) =>
        Enumerable.Range(0, count).Select(i => i.ToString(CultureInfo.InvariantCulture)).ToArray();

    internal AxamlColumnOrder(AxamlElementSyntax slot, string owner, AxamlColumnOrigins? origins, AxamlTypeRecognition? recognition)
    {
        _slot = slot;
        Elements = slot.Children;
        Origins = origins ?? new(owner, OriginalIds(Elements.Count), Elements.Count, slot.IsSelfClosing);
        if (Origins.Ids.Length != Elements.Count) throw new InvalidOperationException("Состав колонок DataGrid изменился.");
        HasDisplayIndex = Elements.Any(c => AxamlControlMetadata.HasSourceValue(c, "DisplayIndex"));
        CanAppend = !HasDisplayIndex && recognition != null &&
            recognition.Resolve(slot.NamespaceUri, nameof(DataGrid))?.FrameworkType == typeof(DataGrid) &&
            recognition.Resolve(slot.NamespaceUri, nameof(DataGridTextColumn))?.FrameworkType == typeof(DataGridTextColumn) &&
            recognition.Resolve(slot.NamespaceUri, nameof(DataGridCheckBoxColumn))?.FrameworkType == typeof(DataGridCheckBoxColumn);
        BindingScope = AxamlStyleValues.NewColumnBindingScope(slot);
        _segments = new int[Elements.Count];
        var segment = 0;
        for (var i = 0; i < Elements.Count; i++)
        {
            var column = Elements[i];
            var type = AxamlTypeRecognition.FrameworkType(column.NamespaceUri, column.LocalName);
            if (IsAdded(Origins.Ids[i]) && (column.LocalName != TypeName(Origins.Ids[i]) || column.NamespaceUri != slot.NamespaceUri))
                throw new InvalidOperationException("Тип добавленной колонки не соответствует подтверждённому AXAML.");
            if (HasDisplayIndex || column.NamespaceUri.Length == 0 && !column.LegacyUnqualified ||
                type != typeof(DataGridTextColumn) && type != typeof(DataGridCheckBoxColumn))
            {
                _segments[i] = -1;
                segment++;
            }
            else _segments[i] = segment;
        }
        _lastSegment = segment;
    }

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
            if (_slot.IsSelfClosing)
                edits.Add(new(_slot.ContentStart - 2, 2, $">{append}</{_slot.Name}>"));
            else
                edits.Add(new(AfterContent(source, _slot.EndTagSpan.Start), 0, append.ToString()));
        }
        else if (target.Length < Elements.Count)
        {
            if (Origins.WasSelfClosing && target.Length == 0)
                edits.Add(new(_slot.ContentStart - 1, _slot.ElementSpan.End - _slot.ContentStart + 1, "/>"));
            else
            {
                var start = AfterContent(source, Elements[target.Length].ElementSpan.Start);
                edits.Add(new(start, Elements[^1].ElementSpan.End - start, ""));
            }
        }
    }

    private int AfterContent(string source, int end)
    {
        while (end > _slot.ContentStart && source[end - 1] is ' ' or '\t' or '\n' or '\r') end--;
        return end;
    }

    private string Separator(AxamlSyntaxDocument syntax)
    {
        var text = syntax.Text;
        if (_slot.IsSelfClosing || !text.AsSpan(_slot.ContentStart, _slot.EndTagSpan.Start - _slot.ContentStart).Contains('\n'))
            return "";
        var indent = Elements.Count == 0
            ? AxamlSyntaxDocument.GetLineIndent(text, _slot.OpeningTagSpan.Start) + syntax.IndentUnit
            : AxamlSyntaxDocument.GetLineIndent(text, Elements[^1].ElementSpan.Start);
        return syntax.NewLine + indent;
    }

    internal string QualifiedName(string id) => _slot.Name[..^_slot.LocalName.Length] + TypeName(id);
}
