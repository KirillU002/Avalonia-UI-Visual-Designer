using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;

namespace FormDesigner.DesignerSystem.AxamlRoundTrip;

// Capabilities over the existing syntax/source map, never a second parser.
public static class AxamlStructuralPolicy
{
    public static bool IsPanel(string type) => type is "Grid" or "Canvas" or "StackPanel" or "DockPanel" or "WrapPanel";
    public static bool IsCollection(string type) => CollectionItemType(type) != null;
    internal static string? CollectionItemType(string type) => type switch
    {
        "ComboBox" => "ComboBoxItem",
        "ListBox" => "ListBoxItem",
        "TabControl" => "TabItem",
        "TabStrip" => "TabStripItem",
        "Menu" => "MenuItem",
        "TreeView" => "TreeViewItem",
        _ => null
    };
    internal static bool IsCollectionChild(string type) =>
        type is "ComboBoxItem" or "ListBoxItem" or "TabItem" or "TabStripItem" or "MenuItem" or "TreeViewItem";
    internal static bool IsSingleChildHost(string type) => type is "Border" or "ContentControl" or "Viewbox"
        or "ScrollViewer" or "LayoutTransformControl" or "Expander" or "TransitioningContentControl";
    public static bool CanInsertToolboxItem(string type) => CanCreate(type == "Group" ? "Canvas" : type);
    internal static bool CanCreate(string type, AxamlTypeRecognition recognition) =>
        CanCreate(type) || type == "GridSplitter" ||
        type == "DataGrid" && recognition.ProjectFrameworkAssemblies.Contains("Avalonia.Controls.DataGrid");

    public static bool CanCreate(string type) => type is "Button" or "TextBox" or "TextBlock" or "CheckBox" or "Border" or "StackPanel" or "Grid" or "Canvas"
        or "ComboBoxItem" or "ListBoxItem" or "WrapPanel" or "UniformGrid" or "Label" or "ToggleButton" or "Separator"
        or "RadioButton" or "ToggleSwitch" or "NumericUpDown" or "Slider" or "ProgressBar"
        or "Calendar" or "CalendarDatePicker" or "DatePicker" or "TimePicker" or "MaskedTextBox" or "SelectableTextBlock"
        or "Rectangle" or "Ellipse" or "Line" or "Polygon" or "Polyline" or "Path" or "PathIcon" or "Arc" or "Sector"
        or "HyperlinkButton" or "RepeatButton" or "ScrollViewer" or "Expander" or "Viewbox"
        or "ReversibleStackPanel" or "LayoutTransformControl" or "TransitioningContentControl"
        or "ContentControl" or "ButtonSpinner"
        or "Carousel" or "ComboBox" or "ItemsControl" or "Menu" or "TabControl" or "TabStrip" or "TreeView" or "ListBox"
        or "AccessText" or "ScrollBar" or "Image" or "DropDownButton" or "SplitButton"
        or "TabItem" or "TabStripItem" or "MenuItem" or "TreeViewItem";

    internal const string GridSplitterPlacementHint =
        "Перетащите GridSplitter на фиксированную строку или столбец Grid между двумя явно заданными треками.";

    internal static bool IsGridSplitterTrack(AxamlElementSyntax? parent, string direction, int index, int span)
    {
        if (parent is null || AxamlTypeRecognition.FrameworkType(parent.NamespaceUri, parent.LocalName) != typeof(Grid)
            || index < 1 || span != 1)
            return false;

        // This contract uses a compact, local track definition, where the design surface
        // and runtime agree on the track indexes. Styles or opaque property elements
        // cannot supply track sizes for this placement.
        var property = direction == "Columns" ? "ColumnDefinitions" : "RowDefinitions";
        var text = parent.GetAttributeValue(property);
        if (string.IsNullOrWhiteSpace(text) || text.TrimStart().StartsWith('{') ||
            parent.Children.Any(child => child.LocalName == "Grid." + property))
            return false;
        try
        {
            if (direction == "Columns")
            {
                var columns = ColumnDefinitions.Parse(text);
                return index < columns.Count - 1 && columns[index].Width.IsAbsolute && columns[index].Width.Value > 0;
            }
            if (direction == "Rows")
            {
                var rows = RowDefinitions.Parse(text);
                return index < rows.Count - 1 && rows[index].Height.IsAbsolute && rows[index].Height.Value > 0;
            }
            return false;
        }
        catch (FormatException) { return false; }
    }
    public static AxamlElementSyntax? Host(AxamlElementSyntax parent)
    {
        var metadata=AxamlControlMetadata.Find(parent.LocalName);
        if (metadata is null) return null;
        var wrappers=parent.Children.Where(metadata.IsChildProperty).ToArray();
        return wrappers.Length==0 ? parent : wrappers.Length==1 && !parent.Children.Any(c=>!AxamlImportStructureReport.IsPropertyElement(c)) ? wrappers[0] : null;
    }
    public static AxamlStructuralCapability Inspect(AxamlRoundTripDocument document, string? id)
    {
        var element=string.IsNullOrEmpty(id) ? document.SourceMap.CanvasElement
            : document.SourceMap.TryGet(id,out var reference) ? reference.Element : null;
        if(element is null || !document.CapabilityReport.CanSafelyPatch) return Denied("Нет однозначного source mapping поддерживаемого контейнера.");
        var parent=element.Parent;
        if(parent is not null && AxamlImportStructureReport.IsPropertyElement(parent)) parent=parent.Parent;
        var host=Host(element);
        var collection=IsCollection(element.LocalName);
        var singleChild = IsSingleChildHost(element.LocalName);
        var supported=(IsPanel(element.LocalName)||collection||singleChild) &&
            (string.IsNullOrEmpty(id) || document.SourceMap.ByControlId[id].ProjectComponent == null);
        var conflicting=collection && new[]{"ItemsSource","Items","ItemTemplate","SelectedItem","SelectedValue"}.Any(k=>AxamlControlMetadata.HasSourceValue(element,k)
            && !(k=="Items" && element.Children.Any(c=>AxamlControlMetadata.Find(element.LocalName)!.IsChildProperty(c))));
        var mapped=document.SourceMap.Controls.Select(r=>r.Element).ToHashSet();
        var unknown=host is not null && host.Children.Any(c=>!AxamlImportStructureReport.IsPropertyElement(c)&&!mapped.Contains(c));
        var simpleItems = !collection || host is not null && host.Children.Where(c=>!AxamlImportStructureReport.IsPropertyElement(c))
            .All(c=>c.LocalName==CollectionItemType(element.LocalName) && c.Children.Count==0 &&
                string.IsNullOrWhiteSpace(host.IsSelfClosing ? "" : document.OriginalText[c.ContentStart..(c.IsSelfClosing ? c.ContentStart : c.EndTagSpan.Start)]));
        var text=host is null||host.IsSelfClosing?"":document.OriginalText.Substring(host.ContentStart,host.EndTagSpan.Start-host.ContentStart);
        // Text/CDATA and processing instructions have ambiguous ownership; comments stay at their original slots.
        var residual=host is null?"":text;
        if(host is not null && !host.IsSelfClosing)
            foreach(var child in host.Children.OrderByDescending(c=>c.ElementSpan.Start)) residual=residual.Remove(child.ElementSpan.Start-host.ContentStart,child.ElementSpan.Length);
        residual=System.Text.RegularExpressions.Regex.Replace(residual,@"<!--[\s\S]*?-->","");
        var reservedChild = singleChild && (host is null ||
            host.Children.Any(c => !AxamlImportStructureReport.IsPropertyElement(c)) ||
            element.Attributes.Any(a => a.Name == AxamlControlMetadata.Find(element.LocalName)?.ChildProperty ||
                a.Name.EndsWith("." + AxamlControlMetadata.Find(element.LocalName)?.ChildProperty, StringComparison.Ordinal)));
        // A property wrapper can introduce a different namespace or inherited value context.
        var opaqueSingleChildWrapper = singleChild && host is not null && host != element && host.Attributes.Count > 0;
        var add=supported&&host is not null&&!conflicting&&!unknown&&!reservedChild&&!opaqueSingleChildWrapper&&simpleItems&&string.IsNullOrWhiteSpace(residual)
            && !element.Attributes.Any(a=>a.Name is "Children" or "Content");
        var parentCollection=parent is not null&&IsCollection(parent.LocalName);
        var parentReference=parent is null?null:document.SourceMap.Controls.FirstOrDefault(r=>ReferenceEquals(r.Element,parent));
        var parentEditable=parentReference is not null?Inspect(document,parentReference.ControlId).CanAddChild
            :parent is not null&&ReferenceEquals(parent,document.SourceMap.CanvasElement)&&Inspect(document,null).CanAddChild;
        var removable=!string.IsNullOrEmpty(id)&&parent is not null
            && (IsPanel(parent.LocalName)||parentCollection||IsSingleChildHost(parent.LocalName)) && (!parentCollection||parentEditable);
        var reason=add?"":conflicting?"ItemsSource/Selection/Template управляет коллекцией; локальное структурное редактирование запрещено."
            :reservedChild?"Контейнер принимает только один Child или Content.":"Неподдерживаемое или неоднозначное содержимое; исходный XML сохранён.";
        return new(add,removable,removable&&parentEditable,removable&&!parentCollection,add,add&&collection,removable&&parentEditable,removable,reason);
    }
    private static AxamlStructuralCapability Denied(string reason)=>new(false,false,false,false,false,false,false,false,reason);
    internal static Dictionary<string,string> Namespaces(AxamlElementSyntax element)
    {
        var scope=new Dictionary<string,string>(StringComparer.Ordinal);
        for(var e=element;e is not null;e=e.Parent)
            foreach(var a in e.Attributes.Where(a=>a.Name=="xmlns"||a.Name.StartsWith("xmlns:",StringComparison.Ordinal)))scope.TryAdd(a.Name,a.Value);
        return scope;
    }
    internal static bool CompatibleNamespaceScope(AxamlElementSyntax element,AxamlElementSyntax target,
        IReadOnlyDictionary<string,string>? rootAdditions = null)
    {
        var destination=Namespaces(target);
        if (rootAdditions != null)
            foreach (var addition in rootAdditions) destination.TryAdd(addition.Key, addition.Value);
        string? Inherited(AxamlElementSyntax? e,string key){for(;e is not null;e=e.Parent)if(e.GetAttributeValue(key)is {} v)return v;return null;}
        foreach(var key in new[]{"xml:space"})
            if(element.FindAttribute(key)is null&&Inherited(element.Parent,key)!=Inherited(target,key))return false;
        string? Directive(AxamlElementSyntax e,string key)=>e.Attributes.FirstOrDefault(a=>
        {
            var colon=a.Name.IndexOf(':');
            return colon>0&&a.Name[(colon+1)..]==key&&Namespaces(e).GetValueOrDefault("xmlns:"+a.Name[..colon])=="http://schemas.microsoft.com/winfx/2006/xaml";
        })?.Value;
        string? InheritedDirective(AxamlElementSyntax? e,string key){for(;e is not null;e=e.Parent)if(Directive(e,key)is {} value)return value;return null;}
        foreach(var key in new[]{"DataType","CompileBindings"})
            if(Directive(element,key)is null&&InheritedDirective(element.Parent,key)!=InheritedDirective(target,key))return false;
        // A declaration on the moved element travels with it; ancestor aliases must retain meaning.
        return element.Parent is null || Namespaces(element.Parent).All(p=>element.FindAttribute(p.Key)is not null
            || destination.TryGetValue(p.Key,out var value)&&value==p.Value);
    }
}
