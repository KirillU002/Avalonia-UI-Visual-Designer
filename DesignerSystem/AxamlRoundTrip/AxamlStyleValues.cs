using FormDesigner.DesignerSystem.Metadata;
using FormDesigner.Models;
using System;
using System.Collections.Generic;
using System.Linq;

namespace FormDesigner.DesignerSystem.AxamlRoundTrip;

public sealed record StyleSourceValue(string Id, string Label, string Value, AxamlTextSpan Span, char Quote,
    FormResource? Resource, string? Target, string? Property, string? TemplateOwner = null, string? DataGridOwner = null)
{
    // An existing Header="" also has an empty value span.
    internal AxamlTextSpan? ColumnAttributeSpan { get; init; }
    internal bool IsAddedColumnProperty { get; init; }
    internal bool IsNewSourceBinding { get; init; }
    internal bool NeedsBindingDirective { get; init; }
    internal AxamlColumnBinding? OriginalBinding { get; init; }
    internal bool CanRemoveBinding { get; init; }
    internal string RemovalKey => Id + ":removed";
}

// Only direct Window declarations participate. Paths are local to the fixed Styles/Resources
// slot, independent of offsets and of insertions/reorders in the visual tree.
public sealed partial class AxamlStyleValues
{
    public FormAppearance Sheet { get; } = new();
    public List<StyleSourceValue> Fields { get; } = new();
    public List<string> Notices { get; } = new();

    private const string AvaloniaNs = "https://github.com/avaloniaui";
    private const string XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static bool Is(AxamlElementSyntax node,string name) => node.NamespaceUri == AvaloniaNs && node.LocalName == name;
    // Source history stores logical scalar values. A field is writable only when the
    // same encoder can reproduce its original XML lexeme, including after an ACK.
    private static string Encode(string value, char quote)
    {
        var escaped = value.Replace("&","&amp;").Replace("<","&lt;").Replace(">","&gt;");
        return quote switch { '\'' => escaped.Replace("'","&apos;"), '"' => escaped.Replace("\"","&quot;"), _ => escaped };
    }

    private static bool TryReadReversibleScalar(string raw, char quote, out string value)
    {
        value = raw.Replace("&lt;","<").Replace("&gt;",">").Replace("&quot;","\"")
            .Replace("&apos;","'").Replace("&amp;","&");
        return !raw.AsSpan().ContainsAny('\r','\n','\t') && Encode(value,quote) == raw;
    }

    public static AxamlStyleValues Read(AxamlSyntaxDocument syntax) => Read(syntax, null);

    internal static AxamlStyleValues Read(AxamlSyntaxDocument syntax, IReadOnlyDictionary<AxamlElementSyntax, AxamlColumnOrigins>? columnOwners,
        AxamlTypeRecognition? recognition = null)
    {
        var result = new AxamlStyleValues();
        var root = syntax.Root;
        var application = Is(root, "Application");
        if (!application && !Is(root,"Window"))
        {
            if (root.LocalName is "UserControl" or "Window" && AxamlControlMetadata.IsFrameworkNamespace(root))
                result.ReadDataGridColumnValues(syntax, columnOwners, recognition);
            return result;
        }
        var resourcesSlot = application ? "Application.Resources" : "Window.Resources";
        foreach (var group in root.Children.Where(n => Is(n,resourcesSlot) || Is(n,"Window.Styles")).GroupBy(n => n.LocalName))
        {
            if (group.Count() != 1) result.Notices.Add(group.Key + " — неоднозначная область.");
        }
        var resources = root.Children.Where(n => Is(n,resourcesSlot)).ToArray();
        if (resources.Length == 1)
        {
            var entries = resources[0].Children;
            if (entries.Count == 1 && Is(entries[0],"ResourceDictionary")) entries = entries[0].Children;
            foreach (var node in entries)
            {
                if (Is(node,"ResourceDictionary.ThemeDictionaries"))
                {
                    var uniqueVariants = result.UniqueKeys(node);
                    foreach (var variant in node.Children)
                    {
                        var name = PropertyExpressionProjection.XamlAttribute(variant,"Key");
                        if (!Is(variant,"ResourceDictionary") || name is not ("Default" or "Light" or "Dark"))
                        {
                            result.Notices.Add("Window.Resources · " + (name ?? variant.Name) + " — неподдерживаемый тематический словарь, только чтение.");
                            continue;
                        }
                        if (!uniqueVariants.Contains(name))
                        {
                            result.Notices.Add("Window.Resources · " + name + " — повторяющийся ключ варианта темы, только чтение.");
                            continue;
                        }
                        foreach (var item in variant.Children) result.ReadResource(syntax,item,name);
                    }
                }
                else result.ReadResource(syntax,node,"");
            }
        }
        // An opaque sibling with the same key also makes lookup ambiguous.
        var styles = root.Children.Where(n => Is(n,"Window.Styles")).ToArray();
        if (styles.Length == 1)
        {
            for (var i = 0; i < styles[0].Children.Count; i++)
                result.ReadStyle(syntax,styles[0].Children[i],i);
        }
        if (!application)
        {
            result.ReadItemTemplateValues(syntax);
            result.ReadDataGridColumnValues(syntax, columnOwners, recognition);
        }
        var ambiguous = result.Fields.GroupBy(f => f.Id).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        result.Fields.RemoveAll(f => ambiguous.Contains(f.Id));
        if (ambiguous.Count != 0) result.Notices.Add("Повторяющиеся ключи доступны только для чтения.");
        return result;
    }

    private readonly Dictionary<AxamlElementSyntax,HashSet<string>> _uniqueKeys = new();
    private HashSet<string> UniqueKeys(AxamlElementSyntax parent)
    {
        if (_uniqueKeys.TryGetValue(parent,out var keys)) return keys;
        keys = new HashSet<string>(StringComparer.Ordinal);
        var duplicates = new HashSet<string>(StringComparer.Ordinal);
        foreach (var child in parent.Children)
            if (PropertyExpressionProjection.XamlAttribute(child,"Key") is {} key && !keys.Add(key)) duplicates.Add(key);
        keys.ExceptWith(duplicates);
        _uniqueKeys.Add(parent,keys);
        return keys;
    }

    private void ReadResource(AxamlSyntaxDocument syntax,AxamlElementSyntax node,string variant)
    {
        var key = PropertyExpressionProjection.XamlAttribute(node,"Key");
        if (key is not null && !UniqueKeys(node.Parent!).Contains(key))
        {
            Notices.Add(key + " — неоднозначный ключ, только чтение.");
            return;
        }
        var type = node.LocalName;
        var scope = variant.Length == 0 ? "Window" : variant;
        var id = "resource/" + variant + "/" + key;
        if (node.Children.Count != 0 || key is null || !FormStyleAuthoring.ResourceTypes.Contains(type)
            || node.NamespaceUri != (type is "String" or "Double" ? XamlNs : AvaloniaNs)
            || node.Attributes.Count(a => a.Name.EndsWith(":Key",StringComparison.Ordinal)) != 1
            || node.Attributes.Any(a => a.Name != "xmlns" && !a.Name.StartsWith("xmlns:",StringComparison.Ordinal)
                && !a.Name.EndsWith(":Key",StringComparison.Ordinal) && !(type == "SolidColorBrush" && a.Name == "Color")))
        {
            Notices.Add(scope + " · " + node.LocalName + " " + key + " — только чтение");
            return;
        }
        var attr = type == "SolidColorBrush" ? node.FindAttribute("Color") : null;
        if (attr is null && node.IsSelfClosing)
        {
            Notices.Add(scope + " · " + key + " — у самозакрывающегося элемента нет исходного диапазона значения, только чтение.");
            return;
        }
        var span = attr?.ValueSpan ?? new AxamlTextSpan(node.ContentStart,node.EndTagSpan.Start-node.ContentStart);
        var raw = syntax.Text.Substring(span.Start,span.Length);
        if (raw.Contains('<'))
        {
            Notices.Add(scope + " · " + key + " — значение содержит XML-разметку, только чтение.");
            return;
        }
        if (!TryReadReversibleScalar(raw,attr?.Quote ?? '\0',out var value))
        {
            Notices.Add(scope+" · "+key+" — исходная запись XML требует точного сохранения, только чтение.");
            return;
        }
        var item = new FormResource(key,type,value,variant);
        try { FormStyleAuthoring.ResourceValue(item); }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or ArgumentException or OverflowException) { Notices.Add(scope+" · "+key+" — сложное значение"); return; }
        Sheet.Resources.Add(item);
        Fields.Add(new(id,scope+" · "+key+" ("+type+")",item.Value,span,attr?.Quote ?? '\0',item,null,null));
    }

    private static bool UsesAvaloniaSelectorNamespace(AxamlElementSyntax node)
    {
        for (var scope = node; scope != null; scope = scope.Parent)
            if (scope.GetAttributeValue("xmlns") is {} uri)
                return uri == AvaloniaNs;
        return false;
    }

    private void ReadStyle(AxamlSyntaxDocument syntax,AxamlElementSyntax node,int index)
    {
        var selector = node.GetAttributeValue("Selector") ?? "";
        var target = FormStyleAuthoring.Targets.FirstOrDefault(t => selector == t || selector.StartsWith(t+".",StringComparison.Ordinal) || selector.StartsWith(t+"#",StringComparison.Ordinal));
        if (selector.StartsWith('#'))
        {
            var matches = PropertyExpressionProjection.Descendants(syntax.Root).Where(n => n.NamespaceUri == AvaloniaNs &&
                (PropertyExpressionProjection.XamlAttribute(n,"Name") ?? n.GetAttributeValue("Name")) == selector[1..]).Take(2).ToArray();
            if (matches.Length == 1 && FormStyleAuthoring.Targets.Contains(matches[0].LocalName)) target = matches[0].LocalName;
        }
        var pending = new List<StyleSourceValue>();
        try
        {
            if (!Is(node,"Style") || node.Attributes.Count != 1 || target is null || !UsesAvaloniaSelectorNamespace(node)) throw new InvalidOperationException();
            FormStyleAuthoring.SelectorSuffix(target,selector);
            var style = new FormStyle(target,selector,new());
            foreach (var child in node.Children)
            {
                if (!Is(child,"Setter") || child.Children.Count != 0 || child.Attributes.Count != 2 ||
                    child.FindAttribute("Property") is not {} p || child.FindAttribute("Value") is not {} attr) throw new InvalidOperationException();
                var key = p.Value.StartsWith(target+".",StringComparison.Ordinal) ? p.Value[(target.Length+1)..] : p.Value;
                if (!TryReadReversibleScalar(attr.Value,attr.Quote,out var value))
                {
                    Notices.Add(selector+" · "+key+" — исходная запись XML требует точного сохранения, только чтение.");
                    return;
                }
                var setter = new FormStyleSetter(key,value);
                FormStyleAuthoring.CheckSetter(Sheet,target,setter);
                pending.Add(new("setter/"+index+"/"+selector+"/"+style.Setters.Count+"/"+key,selector+" · "+key,setter.Value,attr.ValueSpan,attr.Quote,null,target,key));
                style.Setters.Add(setter);
            }
            Sheet.Styles.Add(style);
            Fields.AddRange(pending);
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or ArgumentException or OverflowException)
        { Notices.Add(node.Name+" "+selector+" — селектор или содержимое доступны только для чтения."); }
    }

    public static List<AxamlTextEdit> Edits(AxamlRoundTripDocument source, DesignerDocumentFileModel document)
    {
        var namespaces = new AxamlInsertionNamespaces(source);
        var edits = Edits(source, document, null, namespaces);
        namespaces.CompleteScalarEdits(edits);
        return edits;
    }

    internal static List<AxamlTextEdit> Edits(AxamlRoundTripDocument source, DesignerDocumentFileModel document,
        Dictionary<string, AxamlTextEdit>? restoredColumns, AxamlInsertionNamespaces namespaces)
    {
        var edits = new List<AxamlTextEdit>();
        var values = document.StyleSourceValues;
        if (values is null && source.GeneratedColumnAttributes.Count == 0 && !source.HasColumnOrigins &&
            (restoredColumns == null || !source.RemovedSources.Values.Any(a => a.InsertedColumns != null))) return edits;
        values ??= new();
        var catalog = source.StyleCatalog;
        var unknown = values.Keys.Except(catalog.Fields.Select(f => f.Id)).ToHashSet(StringComparer.Ordinal);
        foreach (var field in catalog.Fields)
        {
            if (!values.TryGetValue(field.Id,out var value))
            {
                if (field.OriginalBinding != null && unknown.Remove(field.RemovalKey))
                {
                    // The dialog already checked the live expression. Across
                    // multiple Redos the ACK can still contain an older edit.
                    if (values[field.RemovalKey] != "1" || field.ColumnAttributeSpan is not { } binding)
                        throw new InvalidOperationException("Нельзя безопасно убрать эту привязку.");
                    edits.Add(new(binding.Start, binding.Length, ""));
                }
                else if (source.GeneratedColumnAttributes.Contains(field.Id))
                {
                    if (field.ColumnAttributeSpan is not { } span || span.Start < 1 || source.OriginalText[span.Start - 1] != ' ')
                        throw new InvalidOperationException("Не удалось восстановить исходную запись колонки DataGrid.");
                    edits.Add(new(span.Start - 1, span.Length + 1, ""));
                }
                continue;
            }
            if (value == field.Value) continue;
            if (field.Resource is {} r)
            {
                var updated = r with { Value = value };
                FormStyleAuthoring.ResourceValue(updated);
                var candidate = catalog.Sheet.Copy();
                candidate.Resources[candidate.Resources.IndexOf(r)] = updated;
                foreach (var style in candidate.Styles)
                    foreach (var setter in style.Setters)
                        if (PropertyExpressions.TryResource(setter.Value,PropertyExpressions.Classify(setter.Value),out var key) && key == r.Key)
                            FormStyleAuthoring.CheckSetter(candidate,style.Target,setter);
            }
            else if (field.DataGridOwner != null)
            {
                ValidateColumnLiteral(field, value);
            }
            else if (field.TemplateOwner != null)
            {
                if (!CanEditTemplateValue(field.Target!, field.Property!, value))
                    throw new InvalidOperationException("Недопустимое значение свойства ItemTemplate.");
            }
            else FormStyleAuthoring.CheckSetter(catalog.Sheet,field.Target!,new(field.Property!,value));
            var escaped = Encode(value,field.Quote);
            if (!TryReadReversibleScalar(escaped,field.Quote,out var decoded) || decoded != value)
                throw new InvalidOperationException("Изменение невозможно точно восстановить после Undo.");
            edits.Add(new(field.Span.Start,field.Span.Length,escaped));
        }
        catalog.AppendColumnInsertions(values, edits, namespaces, unknown);
        catalog.ApplyColumnOrders(source, values, edits, unknown, namespaces);
        if (restoredColumns != null)
        {
            // These offsets refer to the archived fragment, never to the VS
            // buffer. Only Plan for the same ControlId may consume them.
            foreach (var control in document.Controls)
            {
                if (!source.RemovedSources.TryGetValue(control.Id, out var archive) ||
                    archive.InsertedColumns is not { } columns || source.SourceMap.ByControlId.ContainsKey(control.Id)) continue;
                var key = AxamlColumnOrder.HistoryKey(control.Id);
                unknown.Remove(key);
                var edit = columns.RestoreInsertedBody(archive, values.GetValueOrDefault(key),
                    id => CreateColumn(columns, id, values, unknown, namespaces));
                if (edit != null) restoredColumns.Add(control.Id, edit);
            }
        }
        if (unknown.Any(id => !catalog.MissingColumnAttributes.ContainsKey(id) && !IsArchivedColumnField(id, source)) ||
            catalog.Fields.Select(f=>f.Id).Distinct().Count()!=catalog.Fields.Count)
            throw new InvalidOperationException("Неоднозначное соответствие исходному стилю или ресурсу.");
        return edits;
    }

    private static bool IsArchivedColumnField(string id, AxamlRoundTripDocument source)
    {
        if (!id.StartsWith("column/", StringComparison.Ordinal)) return false;
        var owner = id.Split('/').ElementAtOrDefault(1);
        return source.RemovedSources.Values.Any(archived => archived.InsertedColumns == null &&
            archived.Reference.Element.LocalName == "DataGrid" &&
            (PropertyExpressionProjection.XamlAttribute(archived.Reference.Element, "Name") ??
             archived.Reference.Element.GetAttributeValue("Name")) == owner);
    }
}
