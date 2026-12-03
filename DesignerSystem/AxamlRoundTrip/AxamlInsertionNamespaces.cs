using System;
using System.Collections.Generic;
using System.Linq;
using System.Security;

namespace FormDesigner.DesignerSystem.AxamlRoundTrip;

internal sealed record AxamlInsertionUndo(IReadOnlyList<AxamlTextEdit> Edits, AxamlInsertionUndo? Previous,
    IReadOnlyDictionary<string, int>? RestoredStarts = null);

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

    internal string DeclarationText => string.Concat(Added.Select(p => $" {p.Key}=\"{SecurityElement.Escape(p.Value)}\""));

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

    internal IEnumerable<AxamlTextEdit> RemoveUnused(AxamlSyntaxDocument syntax)
    {
        foreach (var (name, uri) in source.GeneratedNamespaces)
        {
            if (source.Syntax.Root.FindAttribute(name) is not { } attribute || attribute.Value != uri ||
                syntax.Text.Contains(name["xmlns:".Length..] + ":", StringComparison.Ordinal))
                continue;
            // The writer generated exactly one space before the declaration.
            var start = attribute.FullSpan.Start;
            if (source.OriginalText[start - 1] == ' ') start--;
            yield return new(start, attribute.FullSpan.End - start, string.Empty);
        }
    }
}
