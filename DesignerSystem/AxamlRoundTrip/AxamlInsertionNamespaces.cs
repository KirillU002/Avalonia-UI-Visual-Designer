using System;
using System.Collections.Generic;
using System.Linq;
using System.Security;

namespace FormDesigner.DesignerSystem.AxamlRoundTrip;

internal sealed record AxamlInsertionUndo(IReadOnlyList<AxamlTextEdit> Edits, AxamlInsertionUndo? Previous,
    IReadOnlyDictionary<string, int>? RestoredStarts = null)
{
    // Keep the inverse of an insertion valid after a scalar patch inside
    // the inserted fragment. Its original replacement (including '/>' and
    // indentation) stays byte-for-byte identical. Never stretch an inverse
    // over edits outside its proven bounds.
    internal AxamlInsertionUndo? Rebase(IReadOnlyList<AxamlTextEdit> changes)
    {
        var chain = new Stack<AxamlTextEdit[]>();
        AxamlInsertionUndo? step = this;
        while (changes.Count > 0)
        {
            if (step == null || step.RestoredStarts != null) return null;
            var earlier = new List<AxamlTextEdit>();
            foreach (var change in changes)
            {
                if (step.Edits.Any(s => s.Start < change.Start && change.Start < s.End && change.End <= s.End)) continue;
                if (step.Edits.Any(s => s.Start < change.End && change.Start < s.End)) return null;
                // Editing an earlier sibling shifts the newer insertion. Map
                // the same change into the document before that insertion.
                var shift = step.Edits.Where(s => s.End <= change.Start).Sum(s => s.NewText.Length - s.Length);
                earlier.Add(change with { Start = change.Start + shift });
            }
            chain.Push(step.Edits.Select(span => span with
            {
                Start = span.Start + changes.Where(c => c.End <= span.Start).Sum(c => c.NewText.Length - c.Length),
                Length = span.Length + changes.Where(c => c.Start > span.Start && c.Start < span.End && c.End <= span.End)
                    .Sum(c => c.NewText.Length - c.Length)
            }).ToArray());
            changes = earlier;
            step = step.Previous;
        }
        while (chain.TryPop(out var edits)) step = new(edits, step);
        return step;
    }
}

internal sealed class AxamlInsertionNamespaces(AxamlRoundTripDocument source)
{
    internal const string XamlUri = "http://schemas.microsoft.com/winfx/2006/xaml";
    internal Dictionary<string, string> Added { get; } = new(StringComparer.Ordinal);
    private HashSet<string>? _reserved;

    internal string PrefixFor(AxamlElementSyntax destination, string preferred, string uri, Func<string, bool>? compatible = null)
    {
        var scope = AxamlStructuralPolicy.Namespaces(destination);
        foreach (var declaration in Added)
            scope.TryAdd(declaration.Key, declaration.Value);
        foreach (var declaration in scope)
            if (declaration.Key.StartsWith("xmlns:", StringComparison.Ordinal)
                && (compatible?.Invoke(declaration.Value) ?? declaration.Value == uri))
                return declaration.Key["xmlns:".Length..];

        _reserved ??= AxamlImportStructureReport.Descendants(source.Syntax.Root).SelectMany(element => element.Attributes)
            .Select(attribute => attribute.Name).Where(name => name.StartsWith("xmlns:", StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);
        var prefix = preferred;
        for (var suffix = 2; ; suffix++)
        {
            var name = "xmlns:" + prefix;
            if (!_reserved.Contains(name) && !Added.ContainsKey(name)
                && (!source.GeneratedNamespaces.TryGetValue(name, out var previous) || previous == uri)
                && !source.OriginalText.Contains(prefix + ":", StringComparison.Ordinal))
            {
                Added.Add(name, uri);
                return prefix;
            }
            prefix = preferred + suffix;
        }
    }

    internal string XamlPrefix()
    {
        // A simultaneous Header edit can free a previously occupied spelling.
        // Prefer our earlier alias on Undo, subject to the same collision checks.
        var previous = source.GeneratedNamespaces.FirstOrDefault(pair => pair.Value == XamlUri).Key;
        return PrefixFor(source.Syntax.Root, previous?["xmlns:".Length..] ?? "x", XamlUri);
    }

    internal AxamlTextEdit? Declaration => Added.Count == 0 ? null :
        new(source.Syntax.Root.OpeningTagSpan.Start + source.Syntax.Root.Name.Length + 1, 0,
            string.Concat(Added.Select(p => $" {p.Key}=\"{SecurityElement.Escape(p.Value)}\"")));

    // Both the standalone style edits and the full patch must declare the
    // generated prefix exactly once, and keep it until the last use is gone.
    internal void CompleteScalarEdits(List<AxamlTextEdit> edits)
    {
        if (Declaration is { } declaration) edits.Add(declaration);
        if (edits.Count == 0 || source.GeneratedNamespaces.Count == 0) return;
        var patched = AxamlPatchWriter.ApplyEdits(source.OriginalText, edits);
        edits.AddRange(RemoveUnused(patched));
    }

    internal void RestoreMissing(AxamlElementSyntax archived, AxamlElementSyntax destination, string fragment)
    {
        var scope = AxamlStructuralPolicy.Namespaces(destination);
        foreach (var (name, uri) in AxamlStructuralPolicy.Namespaces(archived))
        {
            if (!source.GeneratedNamespaces.TryGetValue(name, out var generated) || generated != uri ||
                scope.ContainsKey(name) || Added.ContainsKey(name) ||
                !fragment.Contains(name["xmlns:".Length..] + ":", StringComparison.Ordinal))
                continue;
            Added.Add(name, uri);
        }
    }

    internal IEnumerable<AxamlTextEdit> RemoveUnused(string patchedText)
    {
        foreach (var (name, uri) in source.GeneratedNamespaces)
        {
            if (source.Syntax.Root.FindAttribute(name) is not { } attribute || attribute.Value != uri ||
                patchedText.Contains(name["xmlns:".Length..] + ":", StringComparison.Ordinal))
                continue;
            // The writer generated exactly one space before the declaration.
            var start = attribute.FullSpan.Start;
            if (source.OriginalText[start - 1] == ' ') start--;
            yield return new(start, attribute.FullSpan.End - start, string.Empty);
        }
    }
}
