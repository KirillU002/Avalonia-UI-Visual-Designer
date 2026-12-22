using Avalonia.Controls;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace FormDesigner.DesignerSystem.AxamlRoundTrip;

// Each ID is the original child ordinal of this particular DataGrid.Columns.
// Include opaque children in the numbering. They remain fixed in their slots.
internal sealed record AxamlColumnOrigins(string Owner, int[] Ids);

internal sealed class AxamlColumnOrder
{
    private readonly int[] _segments;
    internal AxamlColumnOrigins Origins { get; }
    internal IReadOnlyList<AxamlElementSyntax> Elements { get; }
    internal bool HasDisplayIndex { get; }

    internal AxamlColumnOrder(AxamlElementSyntax slot, string owner, AxamlColumnOrigins? origins)
    {
        Elements = slot.Children;
        Origins = origins ?? new(owner, Enumerable.Range(0, Elements.Count).ToArray());
        if (Origins.Ids.Length != Elements.Count) throw new InvalidOperationException("Состав колонок DataGrid изменился.");
        HasDisplayIndex = Elements.Any(c => AxamlControlMetadata.HasSourceValue(c, "DisplayIndex"));
        _segments = new int[Elements.Count];
        var segment = 0;
        for (var i = 0; i < Elements.Count; i++)
        {
            var column = Elements[i];
            var type = AxamlTypeRecognition.FrameworkType(column.NamespaceUri, column.LocalName);
            if (HasDisplayIndex || column.NamespaceUri.Length == 0 && !column.LegacyUnqualified ||
                type != typeof(DataGridTextColumn) && type != typeof(DataGridCheckBoxColumn))
            {
                _segments[i] = -1;
                segment++;
            }
            else _segments[i] = segment;
        }
    }

    internal bool CanMove(int from, int to) => from >= 0 && from < Elements.Count && to >= 0 && to < Elements.Count &&
        Math.Abs(to - from) == 1 && _segments[from] >= 0 && _segments[from] == _segments[to];

    // Like other imported AXAML values, this key belongs only to the session's
    // Undo snapshots. Neither the order nor the IDs are serialized into AXAML.
    internal static string HistoryKey(string controlId) => "column-order/" + controlId;

    internal static void WriteOrder(Dictionary<string, string> values, string controlId, IReadOnlyList<int> ids)
    {
        var key = HistoryKey(controlId);
        if (ids.SequenceEqual(Enumerable.Range(0, ids.Count))) values.Remove(key);
        else values[key] = string.Join(",", ids.Select(id => id.ToString(CultureInfo.InvariantCulture)));
    }

    internal int[] ReadOrder(string? encoded)
    {
        var ids = encoded == null ? Enumerable.Range(0, Elements.Count).ToArray()
            : encoded.Split(',').Select(s => int.Parse(s, NumberStyles.None, CultureInfo.InvariantCulture)).ToArray();
        if (ids.Length != Elements.Count || ids.Any(id => id < 0 || id >= ids.Length) || ids.Distinct().Count() != ids.Length)
            throw new InvalidOperationException("Состав колонок DataGrid изменился. Откройте редактор повторно.");
        var positions = new int[ids.Length];
        for (var i = 0; i < ids.Length; i++) positions[Origins.Ids[i]] = i;
        for (var i = 0; i < ids.Length; i++)
            if (positions[ids[i]] != i && (_segments[i] < 0 || _segments[i] != _segments[positions[ids[i]]]))
                throw new InvalidOperationException("Нельзя перемещать колонки через защищённые элементы DataGrid.Columns.");
        return ids;
    }

    internal void ApplyOrder(string source, string? encoded, List<AxamlTextEdit> edits)
    {
        var target = ReadOrder(encoded);
        if (target.SequenceEqual(Origins.Ids)) return;

        // Fold literal edits into the original column before moving it. Replacing
        // just the element spans keeps comments, CRLF and indentation between slots.
        var fragments = new string[target.Length];
        for (var i = 0; i < target.Length; i++)
        {
            if (target[i] == Origins.Ids[i]) continue;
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
        for (var i = 0; i < target.Length; i++)
        {
            if (target[i] == Origins.Ids[i]) continue;
            var span = Elements[i].ElementSpan;
            var text = fragments[target[i]];
            if (source.AsSpan(span.Start, span.Length).SequenceEqual(text)) continue;
            edits.Add(new(span.Start, span.Length, text));
        }
    }
}
